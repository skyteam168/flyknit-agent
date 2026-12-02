"""
技能广场（docs/skill-market.md）：技能分类、套件（只下发这台电脑能装的技能）、内置技能导入
（新的导入、旧的升级、IT 改过或删过的不动）、内置的图片处理技能能装能用。
"""

import io
import zipfile
from pathlib import Path

import pytest
import sqlalchemy as sa

from tests.conftest import ADMIN

SKILL = """---
name: {name}
description: {desc}
version: 1.0.0
---
# {name}
"""


async def _upload(client, name, desc="测试技能"):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr(f"{name}/SKILL.md", SKILL.format(name=name, desc=desc))
    r = await client.post("/api/v1/admin/skills/upload", headers=ADMIN, files={"file": ("p.zip", buf.getvalue(), "application/zip")})
    assert r.status_code == 200, r.text


async def test_category_on_skills(client, device_headers):
    await _upload(client, "excel-report")
    r = await client.patch("/api/v1/admin/skills/excel-report", headers=ADMIN, json={"category": "office"})
    assert r.status_code == 200 and r.json()["category"] == "office"
    assert (await client.patch("/api/v1/admin/skills/excel-report", headers=ADMIN, json={"category": "games"})).status_code == 400
    skills = (await client.get("/api/v1/client/skills", headers=device_headers)).json()
    assert [s["category"] for s in skills if s["name"] == "excel-report"] == ["office"]
    meta = (await client.get("/api/v1/admin/skill-suites/meta", headers=ADMIN)).json()
    assert "office" in meta["categories"] and "indigo" in meta["themes"]


async def test_suites_crud_and_client_filtering(client, device_headers):
    for n in ("excel-report", "qc-weekly", "secret-skill"):
        await _upload(client, n)
    body = {"id": "qc", "name": "质检员", "description": "质检日常", "theme": "teal", "icon": "factory",
            "skills": ["excel-report", "qc-weekly", "secret-skill"], "sort": 1}
    r = await client.post("/api/v1/admin/skill-suites", headers=ADMIN, json=body)
    assert r.status_code == 201, r.text
    assert (await client.post("/api/v1/admin/skill-suites", headers=ADMIN, json=body)).status_code == 409
    bad = dict(body, id="x2", skills=["nope"])
    assert "没有：nope" in (await client.post("/api/v1/admin/skill-suites", headers=ADMIN, json=bad)).json()["detail"]
    assert (await client.post("/api/v1/admin/skill-suites", headers=ADMIN, json=dict(body, id="x3", theme="neon"))).status_code == 400

    # 有一个技能这台电脑看不到（只给别的电脑）：套件里不下发它
    from app.db import get_sessionmaker
    from app.models import SkillPackage

    async with get_sessionmaker()() as s:
        row = await s.get(SkillPackage, "secret-skill")
        row.scope_devices = [9999]
        await s.commit()
    suites = (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json()
    assert suites == [{"id": "qc", "name": "质检员", "description": "质检日常", "theme": "teal", "icon": "factory",
                       "skills": ["excel-report", "qc-weekly"]}]

    # 只给别的部门的套件、停用的套件、一个都装不了的套件：不下发
    await client.put("/api/v1/admin/skill-suites/qc", headers=ADMIN, json=dict(body, scope_departments=["设计部"]))
    assert (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json() == []
    await client.put("/api/v1/admin/skill-suites/qc", headers=ADMIN, json=dict(body, skills=["secret-skill"]))
    assert (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json() == []
    assert (await client.delete("/api/v1/admin/skill-suites/qc", headers=ADMIN)).status_code == 204
    assert (await client.get("/api/v1/admin/skill-suites", headers=ADMIN)).json() == []
    # 设备调不了管理接口
    assert (await client.get("/api/v1/admin/skill-suites", headers=device_headers)).status_code in (401, 403)


def _builtin(tmp: Path, version: str) -> Path:
    d = tmp / "builtin" / "demo-tool"
    d.mkdir(parents=True, exist_ok=True)
    (d / "SKILL.md").write_text(f"---\nname: demo-tool\ndescription: 演示\nversion: {version}\ncategory: data\n---\n# demo\n", "utf-8")
    return tmp / "builtin"


async def test_builtin_seed_import_upgrade_and_respect_it(client, tmp_path):
    from app.db import get_sessionmaker
    from app.models import SkillPackage
    from app.services import skill_market

    root = _builtin(tmp_path, "1.0.0")
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == ["demo-tool"]
        assert await skill_market.seed_builtin(s, root) == []  # 已经有了：不重复
        row = await s.get(SkillPackage, "demo-tool")
        assert row.origin == "内置" and row.category == "data" and row.version == "1.0.0"

    _builtin(tmp_path, "1.1.0")
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == ["demo-tool"]  # 新版本：升级
        assert (await s.get(SkillPackage, "demo-tool")).version == "1.1.0"

    # IT 改过（来源不是「内置」）：不覆盖
    async with get_sessionmaker()() as s:
        (await s.get(SkillPackage, "demo-tool")).origin = "上传"
        await s.commit()
    _builtin(tmp_path, "2.0.0")
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == []

    # IT 删了内置技能：以后不再加回来
    async with get_sessionmaker()() as s:
        (await s.get(SkillPackage, "demo-tool")).origin = "内置"
        await s.commit()
    assert (await client.delete("/api/v1/admin/skills/demo-tool", headers=ADMIN)).status_code == 204
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == []
        assert await s.get(SkillPackage, "demo-tool") is None


async def test_bundled_image_processing_skill(client, device_headers):
    """随服务端发布的「图片处理」技能：合法、带分类、员工端能看到能下载。"""
    from app.db import get_sessionmaker
    from app.services import skill_market

    async with get_sessionmaker()() as s:
        assert "image-processing" in await skill_market.seed_builtin(s)
    skills = (await client.get("/api/v1/client/skills", headers=device_headers)).json()
    item = next(s for s in skills if s["name"] == "image-processing")
    assert item["category"] == "design" and item["origin"] == "内置"
    r = await client.get("/api/v1/client/skills/image-processing/download", headers=device_headers)
    names = zipfile.ZipFile(io.BytesIO(r.content)).namelist()
    assert "image-processing/SKILL.md" in names and "image-processing/scripts/img.py" in names


def test_image_processing_script_works(tmp_path):
    """脚本本身：缩放补白、压缩到指定大小、拼图；原图不动。"""
    pytest.importorskip("PIL")
    import importlib.util

    from PIL import Image

    spec = importlib.util.spec_from_file_location("img", Path(__file__).resolve().parents[1] / "app/builtin_skills/image-processing/scripts/img.py")
    img = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(img)
    src = tmp_path / "in"
    src.mkdir()
    for i, size in enumerate([(1600, 1200), (900, 1400)]):
        Image.effect_noise(size, 80).convert("RGB").save(src / f"p{i}.jpg", quality=95)
    before = (src / "p0.jpg").read_bytes()

    img.main(["resize", str(src), "--size", "800x800", "--pad"])
    assert all(Image.open(p).size == (800, 800) for p in (src / "处理后").iterdir())
    img.main(["compress", str(src), "--max-kb", "60", "--out", str(tmp_path / "c")])
    assert all(p.stat().st_size <= 60 * 1024 for p in (tmp_path / "c").iterdir())
    img.main(["collage", str(src), "--cols", "2", "--cell", "200x200", "--gap", "10", "--output", str(tmp_path / "拼图.jpg")])
    assert Image.open(tmp_path / "拼图.jpg").size == (430, 220)
    assert (src / "p0.jpg").read_bytes() == before  # 原图不动
