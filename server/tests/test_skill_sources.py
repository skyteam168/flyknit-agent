"""推荐技能来源：清单合法、浏览只看不导、只导入勾选的、只看来源指定的目录、导入后先停用；推荐套件标记。"""

import io
import zipfile

import httpx
import respx

from app.services import industry_suite_service, skill_market, skill_sources


def skill_md(name: str, desc: str = "说明") -> str:
    return f"---\nname: {name}\ndescription: {desc}\n---\n\n# {name}\n"


def make_zip(files: dict[str, str]) -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as zf:
        for name, content in files.items():
            zf.writestr(name, content)
    return buffer.getvalue()


# 模拟官方插件目录：一个仓库里好几个插件，制造业插件只是其中一个目录
REPO = make_zip({
    "claude-plugins-official-main/plugins/claude-for-manufacturing/skills/ncr-writeup/SKILL.md": skill_md("ncr-writeup", "写不合格品报告"),
    "claude-plugins-official-main/plugins/claude-for-manufacturing/skills/daily-production-report/SKILL.md": skill_md("daily-production-report"),
    "claude-plugins-official-main/plugins/claude-for-manufacturing/skills/daily-production-report/scripts/sum.py": "print(1)",
    "claude-plugins-official-main/plugins/other/skills/unrelated/SKILL.md": skill_md("unrelated"),
    "claude-plugins-official-main/skills/top-level/SKILL.md": skill_md("top-level"),
})
URL = "https://codeload.github.com/anthropics/claude-plugins-official/zip/HEAD"


def test_source_list_is_valid():
    ids = set()
    for s in skill_sources.sources():
        assert s["id"] not in ids
        ids.add(s["id"])
        # 只收 GitHub 仓库链接：下载走 codeload，和「从链接导入」同一条路
        assert s["url"].startswith("https://github.com/") and s["url"].count("/") == 4
        assert ".." not in s.get("subdir", "") and not s.get("subdir", "").startswith("/")
        assert s["category"] in skill_market.CATEGORIES
        assert s["name"] and s["description"] and s["publisher"] and s["license"]


def test_only_subdir_keeps_one_folder():
    skills = skill_sources.parse(REPO, "plugins/claude-for-manufacturing")
    assert sorted(s.name for s in skills) == ["daily-production-report", "ncr-writeup"]
    # 不指定目录 = 整个仓库
    assert len(skill_sources.parse(REPO, "")) == 4


def test_only_subdir_rejects_missing_and_escaping_paths():
    import pytest

    from app.services.skill_library import SkillError

    with pytest.raises(SkillError):
        skill_sources.only_subdir(REPO, "plugins/nope")
    with pytest.raises(SkillError):
        skill_sources.only_subdir(REPO, "plugins/../skills")


async def test_list_sources_needs_admin(client, admin_headers):
    assert (await client.get("/api/v1/admin/skills/sources")).status_code in (401, 403)
    r = await client.get("/api/v1/admin/skills/sources", headers=admin_headers)
    assert r.status_code == 200
    assert any(s["id"] == "anthropic-manufacturing" for s in r.json())


@respx.mock
async def test_browse_lists_without_importing(client, admin_headers):
    respx.get(URL).mock(return_value=httpx.Response(200, content=REPO))
    r = await client.post("/api/v1/admin/skills/sources/browse", headers=admin_headers, json={"source": "anthropic-manufacturing"})
    assert r.status_code == 200
    skills = {s["name"]: s for s in r.json()["skills"]}
    assert set(skills) == {"daily-production-report", "ncr-writeup"}
    assert skills["daily-production-report"]["scripts"] == [".py"]
    assert skills["ncr-writeup"]["scripts"] == []
    assert not skills["ncr-writeup"]["exists"]
    # 只是看看：库里还是空的
    assert (await client.get("/api/v1/admin/skills", headers=admin_headers)).json() == []


async def test_browse_unknown_source_404(client, admin_headers):
    r = await client.post("/api/v1/admin/skills/sources/browse", headers=admin_headers, json={"source": "nope"})
    assert r.status_code == 404


@respx.mock
async def test_import_picked_skills_disabled_until_reviewed(client, admin_headers, device_headers):
    respx.get(URL).mock(return_value=httpx.Response(200, content=REPO))
    r = await client.post("/api/v1/admin/skills/import", headers=admin_headers, json={
        "source": "anthropic-manufacturing", "names": ["ncr-writeup"], "enabled": False, "required": True,
    })
    assert r.status_code == 200
    assert r.json()["imported"] == ["ncr-writeup"]

    [row] = (await client.get("/api/v1/admin/skills", headers=admin_headers)).json()
    assert row["enabled"] is False
    assert row["required"] is False  # 停用的不能必装
    assert row["category"] == "production"  # 按来源归类
    assert row["origin"].endswith("/tree/HEAD/plugins/claude-for-manufacturing")
    # 停用的不下发
    assert (await client.get("/api/v1/client/skills", headers=device_headers)).json() == []

    # 浏览时标出库里已经有了
    again = await client.post("/api/v1/admin/skills/sources/browse", headers=admin_headers, json={"source": "anthropic-manufacturing"})
    marked = {s["name"]: s["exists"] for s in again.json()["skills"]}
    assert marked == {"ncr-writeup": True, "daily-production-report": False}

    # IT 看过后打开：员工端才看得到
    await client.patch("/api/v1/admin/skills/ncr-writeup", headers=admin_headers, json={"enabled": True})
    assert [s["name"] for s in (await client.get("/api/v1/client/skills", headers=device_headers)).json()] == ["ncr-writeup"]


@respx.mock
async def test_import_with_no_matching_names_is_400(client, admin_headers):
    respx.get(URL).mock(return_value=httpx.Response(200, content=REPO))
    r = await client.post("/api/v1/admin/skills/import", headers=admin_headers,
                          json={"source": "anthropic-manufacturing", "names": ["unrelated"]})
    assert r.status_code == 400


async def test_import_without_url_or_source_is_400(client, admin_headers):
    r = await client.post("/api/v1/admin/skills/import", headers=admin_headers, json={})
    assert r.status_code == 400


def test_recommended_suites_exist_and_are_bundled():
    recommended = [t for t in industry_suite_service.templates() if t.get("recommended")]
    assert {t["id"] for t in recommended} == {"office", "data", "manufacturing", "project-quality", "hr-admin"}


async def test_overview_reports_recommended(client, admin_headers):
    r = await client.get("/api/v1/admin/skill-suites/industry", headers=admin_headers)
    flags = {t["id"]: t["recommended"] for t in r.json()}
    assert flags["office"] is True and flags["ecommerce"] is False
