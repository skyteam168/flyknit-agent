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


async def test_missing_package_file_is_repaired_on_reimport(client, device_headers, tmp_path):
    """数据库搬到新服务器、data 目录没拷过来：记录还在、zip 不在。后台标出来，再导入（或重启）时用随服务端发布的补上。"""
    from app.config import get_settings
    from app.db import get_sessionmaker
    from app.models import SkillPackage
    from app.services import skill_library, skill_market

    root = _builtin(tmp_path, "1.0.0")
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == ["demo-tool"]
        row = await s.get(SkillPackage, "demo-tool")
        row.origin, row.category, row.required = "上传", "writing", True  # IT 改过：平时不覆盖
        await s.commit()
    zip_path = skill_library.storage_dir(Path(get_settings().data_dir)) / "demo-tool.zip"
    zip_path.unlink()

    listed = {x["name"]: x for x in (await client.get("/api/v1/admin/skills", headers=ADMIN)).json()}
    assert listed["demo-tool"]["file_missing"] is True
    r = await client.get("/api/v1/client/skills/demo-tool/download", headers=device_headers)
    assert r.status_code == 404 and "技能包文件丢失" in r.json()["detail"]

    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == ["demo-tool"]  # 文件不在：不管来源、版本都补
        row = await s.get(SkillPackage, "demo-tool")
        assert row.origin == "内置" and row.category == "writing" and row.required  # IT 设的分类、必装照旧
    assert zip_path.exists()
    assert (await client.get("/api/v1/client/skills/demo-tool/download", headers=device_headers)).status_code == 200
    listed = {x["name"]: x for x in (await client.get("/api/v1/admin/skills", headers=ADMIN)).json()}
    assert listed["demo-tool"]["file_missing"] is False
    async with get_sessionmaker()() as s:
        assert await skill_market.seed_builtin(s, root) == []  # 补好之后：照旧不重复


async def test_industry_overview_flags_missing_files_and_reimport_repairs(client, device_headers):
    """行业套件导入过、技能包文件丢了：导入对话框不再显示「已全部导入」，再导入一次把文件补上。"""
    from app.config import get_settings
    from app.services import skill_library

    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["office"]})
    assert r.status_code == 200, r.text
    office = next(t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json() if t["id"] == "office")
    assert office["installed"] and not office["needs_repair"]
    name = office["skills"][0]["name"]
    zip_path = skill_library.storage_dir(Path(get_settings().data_dir)) / f"{name}.zip"
    zip_path.unlink()

    office = next(t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json() if t["id"] == "office")
    assert office["needs_repair"] and next(k for k in office["skills"] if k["name"] == name)["file_missing"]
    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["office"]})
    assert r.status_code == 200 and name in r.json()["imported_skills"]
    assert zip_path.exists()
    assert (await client.get(f"/api/v1/client/skills/{name}/download", headers=device_headers)).status_code == 200
    office = next(t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json() if t["id"] == "office")
    assert not office["needs_repair"]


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


async def test_industry_suites_import_on_demand(client, device_headers):
    """行业套件：启动不自动导入；IT 点了才导入技能 + 建套件（可只给某部门）；再导入不覆盖 IT 改过的。"""
    r = await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)
    assert r.status_code == 200
    overview = {t["id"]: t for t in r.json()}
    assert set(overview) == {"ecommerce", "foreign-trade", "design", "office", "dev", "data", "hr-admin", "finance", "legal",
                            "project-quality", "manufacturing", "education", "content"}
    assert not any(t["installed"] for t in overview.values())  # 没点导入之前什么都没有
    assert all(s["bundled"] for s in overview["foreign-trade"]["skills"])
    assert (await client.get("/api/v1/admin/skill-suites", headers=ADMIN)).json() == []

    # 共享 token 之外没有管理身份不能导入
    assert (await client.post("/api/v1/admin/skill-suites/industry/import", json={"ids": ["design"]})).status_code in (401, 403)
    bad = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["games"]})
    assert bad.status_code == 400

    # 外贸套件只给「外贸部」；这台测试电脑不在外贸部，员工端看不到
    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN,
                          json={"ids": ["foreign-trade"], "scope_departments": ["外贸部"]})
    assert r.status_code == 200, r.text
    res = r.json()
    assert res["created_suites"] == ["foreign-trade"] and "trade-documents" in res["imported_skills"]
    skills = {s["name"]: s for s in (await client.get("/api/v1/admin/skills", headers=ADMIN)).json()}
    assert skills["trade-documents"]["origin"] == "行业套件" and skills["trade-documents"]["category"] == "office"
    assert (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json() == []

    # 设计套件引用内置的图片处理技能：测试里没导入内置技能，就不放进套件并说明
    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["design"]})
    res = r.json()
    assert res["missing_skills"] == {"design": ["image-processing"]}
    suites = {s["id"]: s for s in (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json()}
    assert "image-processing" not in suites["design"]["skills"] and "design-poster" in suites["design"]["skills"]
    r = await client.get("/api/v1/client/skills/design-poster/download", headers=device_headers)
    assert r.status_code == 200 and "design-poster/SKILL.md" in zipfile.ZipFile(io.BytesIO(r.content)).namelist()

    # IT 改过套件和技能：再导入不覆盖，只报告已有
    body = {"id": "design", "name": "美工", "description": "", "theme": "rose", "icon": "palette", "skills": ["design-poster"]}
    assert (await client.put("/api/v1/admin/skill-suites/design", headers=ADMIN, json=body)).status_code == 200
    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["design", "ecommerce"]})
    res = r.json()
    assert res["existing_suites"] == ["design"] and res["created_suites"] == ["ecommerce"]
    assert "design-poster" not in res["imported_skills"]  # 已经是最新版本
    suite = next(s for s in (await client.get("/api/v1/admin/skill-suites", headers=ADMIN)).json() if s["id"] == "design")
    assert suite["name"] == "美工" and suite["skills"] == ["design-poster"]
    overview = {t["id"]: t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json()}
    assert {i for i, t in overview.items() if t["installed"]} == {"foreign-trade", "design", "ecommerce"}  # 只导入了三个行业的


async def test_industry_experts_import(client, device_headers):
    """行业专家：接口默认不建（老调用方不受影响）；选了才建，发布后员工端按部门看得到；草稿员工端看不到；
    已有同编号的（IT 改过）不覆盖；专家不带任何放宽权限的字段，优先技能只填库里有的。"""
    from test_departments import assign, department, register

    url = "/api/v1/admin/skill-suites/industry/import"
    r = await client.post(url, headers=ADMIN, json={"ids": ["ecommerce"]})
    assert r.json()["created_experts"] == [] and (await client.get("/api/v1/admin/experts", headers=ADMIN)).json() == []
    assert (await client.post(url, headers=ADMIN, json={"ids": ["design"], "experts": "all"})).status_code == 422

    await department(client, "外贸部")
    trade_id, trade = await register(client, "PC-TRADE")
    await assign(client, trade_id, "外贸部")
    r = await client.post(url, headers=ADMIN, json={"ids": ["foreign-trade"], "scope_departments": ["外贸部"], "experts": "publish"})
    assert r.status_code == 200, r.text
    assert r.json()["created_experts"] == ["trade-sales"]
    mine = [e["id"] for e in (await client.get("/api/v1/client/experts", headers=trade)).json()]
    assert mine == ["trade-sales"]
    assert (await client.get("/api/v1/client/experts", headers=device_headers)).json() == []  # 不在外贸部
    expert = next(e for e in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json() if e["id"] == "trade-sales")
    assert expert["status"] == "published" and expert["version"] == 1 and expert["author"] == "行业套件"
    assert expert["disallowed_tools"] == [] and expert["mcp_servers"] == [] and expert["model_id"] is None
    assert expert["read_only"] is False and "trade-documents" in expert["preferred_skills"]
    versions = (await client.get("/api/v1/admin/experts/trade-sales/versions", headers=ADMIN)).json()
    assert [v["note"] for v in versions] == ["导入行业套件"]

    # 设计：只建草稿，员工端看不到；内置的图片处理技能库里没有，就不写进优先技能
    r = await client.post(url, headers=ADMIN, json={"ids": ["design"], "experts": "draft"})
    assert r.json()["created_experts"] == ["design-artist"]
    design = next(e for e in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json() if e["id"] == "design-artist")
    assert design["status"] == "draft" and "image-processing" not in design["preferred_skills"]
    assert "design-poster" in design["preferred_skills"]
    assert (await client.get("/api/v1/client/experts", headers=device_headers)).json() == []

    # IT 改过的专家：再导入不覆盖，只报告已有；电商套件早就建过，这次只补专家
    body = {**expert, "name": "老王（外贸）"}
    assert (await client.put("/api/v1/admin/experts/trade-sales", headers=ADMIN, json=body)).status_code == 200
    r = await client.post(url, headers=ADMIN, json={"ids": ["foreign-trade", "ecommerce"], "experts": "publish"})
    res = r.json()
    assert res["existing_experts"] == ["trade-sales"] and res["created_experts"] == ["ecom-operator"]
    assert res["existing_suites"] == ["foreign-trade", "ecommerce"]
    names = {e["id"]: e["name"] for e in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json()}
    assert names["trade-sales"] == "老王（外贸）"
    overview = {t["id"]: t["expert"] for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json()}
    assert overview["design"] == {"id": "design-artist", "name": "设计美工专家", "avatar": "🎨",
                                  "tagline": overview["design"]["tagline"], "exists": True, "status": "draft"}


async def test_industry_import_creates_home_scenes_linked_to_experts(client):
    """导入行业套件时可顺带建首页卡片：范围和套件一样、关联本行业专家；默认不建；已导入过的模板不动。"""
    from test_departments import assign, department, register

    url = "/api/v1/admin/skill-suites/industry/import"
    r = await client.post(url, headers=ADMIN, json={"ids": ["design"]})
    assert r.json()["created_scenes"] == [] and (await client.get("/api/v1/admin/home-scenes", headers=ADMIN)).json() == []

    # 通用的「导入内置场景」先导入过「换背景」：行业导入时不动它，只报告已有
    assert (await client.post("/api/v1/admin/home-scenes/import", headers=ADMIN, json={"ids": ["swap-background"]})).status_code == 200

    await department(client, "外贸部")
    trade_id, trade = await register(client, "PC-TRADE-IND")
    await assign(client, trade_id, "外贸部")
    _, other = await register(client, "PC-OTHER-IND")
    r = await client.post(url, headers=ADMIN, json={"ids": ["foreign-trade", "design"], "scope_departments": ["外贸部"],
                                                     "experts": "publish", "scenes": True})
    res = r.json()
    assert res["created_scenes"] == ["cold-email", "inquiry-reply", "proforma", "event-poster", "multi-size"]
    assert res["existing_scenes"] == ["swap-background"] and res["home_scenes_enabled"] is False
    cards = {s["template"]: s for s in (await client.get("/api/v1/admin/home-scenes", headers=ADMIN)).json()}
    assert cards["proforma"]["expert_id"] == "trade-sales" and cards["proforma"]["kind"] == "expert"
    assert cards["proforma"]["scope_departments"] == ["外贸部"] and cards["proforma"]["i18n"]["vi"]["title"]
    assert cards["swap-background"]["expert_id"] == ""  # 原来那张没被改

    assert (await client.put("/api/v1/admin/home-scenes/settings", headers=ADMIN, json={"enabled": True})).status_code == 200
    mine = {s["id"]: s for s in (await client.get("/api/v1/client/home/scenes", headers=trade)).json()["scenes"]}
    assert mine[cards["proforma"]["id"]]["expert_id"] == "trade-sales"
    assert mine[cards["event-poster"]["id"]]["expert_id"] == "design-artist"
    theirs = (await client.get("/api/v1/client/home/scenes", headers=other)).json()["scenes"]
    assert [s["title"] for s in theirs] == [cards["swap-background"]["title"]]  # 外贸部的卡片别的部门看不到

    overview = {t["id"]: t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json()}
    assert [s["exists"] for s in overview["foreign-trade"]["scenes"]] == [True, True, True]
    assert [s["exists"] for s in overview["ecommerce"]["scenes"]] == [False, False, False]
    r = await client.post(url, headers=ADMIN, json={"ids": ["foreign-trade"], "scenes": True})
    assert r.json()["created_scenes"] == [] and r.json()["existing_scenes"] == ["cold-email", "inquiry-reply", "proforma"]


async def test_office_suite_imports_without_an_expert(client, device_headers):
    """通用办公套件：没有专家，选了「建专家」也不建；首页卡片照常建，不关联专家（还是普通卡片）。技能都教 AI 用 create_document 出文件。"""
    from app.services import industry_suite_service

    url = "/api/v1/admin/skill-suites/industry/import"
    overview = {t["id"]: t for t in (await client.get("/api/v1/admin/skill-suites/industry", headers=ADMIN)).json()}
    assert overview["office"]["expert"] is None and len(overview["office"]["skills"]) == 10
    r = await client.post(url, headers=ADMIN, json={"ids": ["office"], "experts": "publish", "scenes": True})
    assert r.status_code == 200, r.text
    res = r.json()
    assert res["created_suites"] == ["office"] and res["created_experts"] == [] and res["existing_experts"] == []
    assert res["missing_skills"] == {} and len(res["imported_skills"]) == 10
    assert res["created_scenes"] == ["weekly-report", "excel-insight", "outline-to-ppt", "meeting-minutes", "official-notice"]
    cards = (await client.get("/api/v1/admin/home-scenes", headers=ADMIN)).json()
    assert all(c["expert_id"] == "" and c["kind"] != "expert" for c in cards)
    suites = {s["id"]: s for s in (await client.get("/api/v1/client/skill-suites", headers=device_headers)).json()}
    assert "office-ppt-deck" in suites["office"]["skills"]  # 没设部门 = 全公司
    office = next(t for t in industry_suite_service.templates() if t["id"] == "office")
    for name in office["skills"]:
        text = (industry_suite_service.ROOT / "skills" / name / "SKILL.md").read_text("utf-8")
        assert name.startswith("office-") and ("create_document" in text or name == "office-email")


def test_industry_expert_templates_are_valid():
    """专家模板：编号合法、字段过得了后台的校验、标签 / 示例不超上限、优先技能都在本套件里、不带放宽权限的字段。"""
    import re

    from app.schemas import EXPERT_ID_PATTERN
    from app.services import expert_registry, industry_suite_service

    suites = {t["id"]: t for t in industry_suite_service.templates()}
    experts = industry_suite_service.expert_templates()
    # 电商 / 外贸 / 设计各带一位行业专家；通用办公和后来加的套件不带（通用专家在专家库里，见 test_expert_library）
    assert set(experts) == {"ecommerce", "foreign-trade", "design"}
    for sid, t in experts.items():
        assert re.fullmatch(EXPERT_ID_PATTERN, t["id"])
        assert not {"disallowed_tools", "mcp_servers", "model_id", "read_only", "helper", "allow_direct", "allow_delegate"} & set(t)
        fields = industry_suite_service._expert_fields(t, set(suites[sid]["skills"]))
        assert fields.preferred_skills == t["preferred_skills"] and set(fields.preferred_skills) <= set(suites[sid]["skills"])
        assert len(t["tags"]) <= expert_registry.MAX_TAGS and len(t["examples"]) <= expert_registry.MAX_EXAMPLES
        assert fields.instructions.strip() and len(fields.tagline) <= 200
    from app.services.home_scene_templates import TEMPLATES

    home = {h["id"]: h for h in TEMPLATES}
    cats = {"ecommerce": {"shop"}, "foreign-trade": {"trade"}, "design": {"design"}, "office": {"office", "write"}}
    for sid, t in suites.items():  # 首页卡片引用的内置模板都存在、分类对得上本行业；后加的套件不带首页卡片
        if sid in cats:
            assert t["scenes"] and all(home[i]["category"] in cats[sid] for i in t["scenes"])
        else:
            assert not t.get("scenes")


def test_industry_skill_packages_are_valid():
    """随服务端发布的行业技能都能通过技能包检查，套件里引用的技能都存在（自带或内置）。"""
    from app.services import industry_suite_service, skill_library, skill_market

    bundled = {p.name for p in (industry_suite_service.ROOT / "skills").iterdir() if p.is_dir()}
    builtin = {p.name for p in skill_market.BUILTIN_DIR.iterdir() if p.is_dir()}
    used = set()
    for t in industry_suite_service.templates():
        assert t["theme"] in skill_market.THEMES and t["icon"] in skill_market.ICONS
        assert skill_market.SUITE_ID.fullmatch(t["id"])
        used.update(t["skills"])
        assert set(t["skills"]) <= bundled | builtin
    assert bundled <= used  # 没有孤儿技能
    for name in bundled:
        parsed = skill_library.parse_packages(skill_market._zip_dir(industry_suite_service.ROOT / "skills" / name))[0]
        meta, _ = skill_library.split_frontmatter((industry_suite_service.ROOT / "skills" / name / "SKILL.md").read_text("utf-8"))
        assert parsed.name == name and meta.get("category") in skill_market.CATEGORIES


def _load(path: str, mod: str):
    import importlib.util

    spec = importlib.util.spec_from_file_location(mod, Path(__file__).resolve().parents[1] / path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_image_sizes_presets_and_smart_crop(tmp_path):
    """一张图出多个平台尺寸：尺寸对、亚马逊补白底不丢内容、智能裁剪跟着画面内容走。"""
    pytest.importorskip("PIL")
    from PIL import Image, ImageDraw

    img = _load("app/builtin_skills/image-processing/scripts/img.py", "img_sizes")
    src = tmp_path / "in"
    src.mkdir()
    pic = Image.new("RGB", (1600, 800), (240, 240, 240))
    pic.paste(Image.effect_noise((300, 300), 120).convert("RGB"), (1200, 250))  # 商品在右边
    pic.save(src / "p.png")

    img.main(["sizes", str(src / "p.png"), "--presets", "taobao,amazon,douyin", "--size", "1200x800", "--out", str(tmp_path / "o")])
    out = tmp_path / "o"
    assert Image.open(out / "taobao/p.png").size == (800, 800)
    assert Image.open(out / "douyin/p.png").size == (1080, 1920)
    assert Image.open(out / "1200x800/p.png").size == (1200, 800)
    amazon = Image.open(out / "amazon/p.png").convert("RGB")
    assert amazon.size == (2000, 2000) and amazon.getpixel((5, 5)) == (255, 255, 255)  # 补白底，不裁

    # 智能裁剪把右边的商品留在画面里（居中裁会裁掉）
    def busy(p):
        g = Image.open(p).convert("L")
        return sum(abs(g.getpixel((x, y)) - 240) > 30 for x in range(0, g.width, 8) for y in range(0, g.height, 8))

    assert busy(out / "taobao/p.png") > 400
    img.main(["sizes", str(src / "p.png"), "--presets", "taobao", "--mode", "center", "--out", str(tmp_path / "c")])
    assert busy(tmp_path / "c/taobao/p.png") < 50

    with pytest.raises(SystemExit):
        img.main(["sizes", str(src / "p.png"), "--presets", "myspace"])


def test_trade_documents_totals_and_excel(tmp_path, capsys):
    """外贸单证脚本：金额用十进制算、合计对、英文大写金额对、PL 不出价格、不覆盖同名文件。"""
    import json

    docs = _load("app/industry_suites/skills/trade-documents/scripts/trade_docs.py", "trade_docs")
    order = {"type": "pi", "number": "PI-1", "currency": "USD", "seller": {"name": "A"}, "buyer": {"name": "B"},
             "items": [{"description": "Upper", "qty": 1200, "unit_price": 3.85, "cartons": 24, "net_kg": 180, "gross_kg": 204, "cbm": 1.62},
                       {"description": "Insole", "qty": 3, "unit_price": "0.1", "cartons": 1, "net_kg": 0.5, "gross_kg": 1, "cbm": 0.01}]}
    src = tmp_path / "o.json"
    src.write_text(json.dumps(order), "utf-8")
    rows, total = docs.compute(order)
    assert str(total["amount"]) == "4620.30" and str(total["cbm"]) == "1.63" and total["cartons"] == 25
    assert docs.amount_words(total["amount"], "USD") == "SAY US DOLLARS FOUR THOUSAND SIX HUNDRED TWENTY AND CENTS THIRTY ONLY"
    assert docs.amount_words(docs.Decimal("1000000"), "EUR") == "SAY EUROS ONE MILLION ONLY"

    assert docs.main([str(src), "--check"]) is None and not list(tmp_path.glob("*.xlsx"))
    first = docs.main([str(src), "--format", "csv"])
    second = docs.main([str(src), "--format", "csv"])
    assert first.name == "PI-1.csv" and second.name == "PI-1-2.csv"
    assert "4620.00" in first.read_text("utf-8-sig")
    pl = docs.main([str(src), "--type", "pl", "--format", "csv"])
    assert pl.name == "PI-1-PL.csv" and "Unit Price" not in pl.read_text("utf-8-sig") and "25 CTNS" in pl.read_text("utf-8-sig")
    pytest.importorskip("openpyxl")
    import openpyxl

    x = docs.main([str(src)])
    cells = [c for row in openpyxl.load_workbook(x).active.iter_rows(values_only=True) for c in row if c is not None]
    assert "PROFORMA INVOICE" in cells and 4620.3 in cells
