"""内置专家库（docs/expert-library.md）：启动不自动导入；IT 点了才建；已有的不覆盖；专家只收紧不放宽；
专家团导入成 IT 团队，成员必须已发布；新建的只给选中的部门，员工端按范围由服务端过滤。"""

import json
from pathlib import Path

import pytest

from conftest import ADMIN
from test_departments import assign, department, register
from test_teams import teams_on


URL = "/api/v1/admin/experts/library"
ROOT = Path(__file__).resolve().parents[1] / "app"


def test_library_data_is_well_formed():
    """数据文件自洽：专家字段合法、编号不和行业专家冲突；团 2～8 位成员、队长不在成员里、都引用库里的专家；
    优先技能都在随服务端发布的技能里；工具限制只用已有的工具类别。"""
    from app.schemas import EXPERT_ID_PATTERN, ExpertFields, TeamAdminIn
    from app.services import expert_registry
    import re

    lib = json.loads((ROOT / "expert_library" / "experts.json").read_text("utf-8"))
    industry = {e["id"] for e in json.loads((ROOT / "industry_suites" / "experts.json").read_text("utf-8"))["experts"]}
    bundled = {p.name for p in (ROOT / "industry_suites" / "skills").iterdir()} | {"image-processing"}
    ids = set()
    for e in lib["experts"]:
        assert re.match(EXPERT_ID_PATTERN, e["id"]) and e["id"] not in industry and e["id"] not in ids
        ids.add(e["id"])
        assert e["category"] in lib["categories"]
        ExpertFields.model_validate({k: v for k, v in e.items() if k != "id"})
        assert set(e.get("preferred_skills", [])) <= bundled, e["id"]
        assert not e.get("mcp_servers") and e.get("model_id") is None
        assert 3 <= len(e["examples"]) <= expert_registry.MAX_EXAMPLES and len(e["tags"]) <= expert_registry.MAX_TAGS
    assert {e["category"] for e in lib["experts"]} == set(lib["categories"])
    for t in lib["teams"]:
        members = [m["expert"] for m in t["members"]]
        assert set(members) <= ids and t["leader"] in ids and t["leader"] not in members
        TeamAdminIn.model_validate({"name": t["name"], "description": t["description"], "icon": t["icon"],
                                    "leader_note": t["leader_note"], "members": [{"expert_id": m} for m in members],
                                    "disabled_tools": t.get("disabled_tools", []), "examples": t["examples"]})
        assert t["icon"] in {"team", "truck", "chart", "search", "clip", "gear"}


@pytest.mark.asyncio
async def test_library_import_on_demand(client, device_headers):
    r = await client.get(URL, headers=ADMIN)
    assert r.status_code == 200
    data = r.json()
    assert len(data["experts"]) >= 30 and len(data["teams"]) >= 10
    assert not any(e["exists"] for e in data["experts"]) and not any(t["exists"] for t in data["teams"])
    assert (await client.get("/api/v1/admin/experts", headers=ADMIN)).json() == []  # 启动时什么都没建

    # 没有管理身份不能看也不能导入；乱填的编号、空选择、错误方式都拒收
    assert (await client.get(URL)).status_code in (401, 403)
    assert (await client.post(f"{URL}/import", json={"experts": ["lib-office-excel"]})).status_code in (401, 403)
    assert (await client.post(f"{URL}/import", headers=ADMIN, json={"experts": ["nobody"]})).status_code == 400
    assert (await client.post(f"{URL}/import", headers=ADMIN, json={})).status_code == 400
    assert (await client.post(f"{URL}/import", headers=ADMIN, json={"experts": ["lib-office-excel"], "mode": "all"})).status_code == 422

    r = await client.post(f"{URL}/import", headers=ADMIN, json={"experts": ["lib-office-excel", "lib-dev-reviewer"]})
    assert r.status_code == 200, r.text
    assert r.json()["created_experts"] == ["lib-office-excel", "lib-dev-reviewer"]
    rows = {e["id"]: e for e in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json()}
    excel = rows["lib-office-excel"]
    assert excel["status"] == "published" and excel["author"] == "专家库" and excel["mcp_servers"] == []
    # 测试库里没有导入技能：优先技能一个都不填（只填库里有的）
    assert excel["preferred_skills"] == []
    assert rows["lib-dev-reviewer"]["read_only"] is True  # 只读专家原样带过来（只收紧）
    versions = (await client.get("/api/v1/admin/experts/lib-office-excel/versions", headers=ADMIN)).json()
    assert [v["note"] for v in versions] == ["导入专家库"]
    mine = {e["id"] for e in (await client.get("/api/v1/client/experts", headers=device_headers)).json()}
    assert mine == {"lib-office-excel", "lib-dev-reviewer"}

    # IT 改过的专家不覆盖
    body = {k: v for k, v in excel.items() if k in {"name", "avatar", "tagline", "category", "instructions", "examples"}}
    assert (await client.put("/api/v1/admin/experts/lib-office-excel", headers=ADMIN, json={**body, "name": "表格小王"})).status_code == 200
    r = await client.post(f"{URL}/import", headers=ADMIN, json={"experts": ["lib-office-excel"]})
    assert r.json()["existing_experts"] == ["lib-office-excel"] and r.json()["created_experts"] == []
    names = {e["id"]: e["name"] for e in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json()}
    assert names["lib-office-excel"] == "表格小王"


@pytest.mark.asyncio
async def test_library_imports_skills_into_preferred_when_available(client):
    """技能库里有的技能才写进优先技能：先导入数据分析套件，再导入数据分析师。"""
    r = await client.post("/api/v1/admin/skill-suites/industry/import", headers=ADMIN, json={"ids": ["data"]})
    assert r.status_code == 200, r.text
    await client.post(f"{URL}/import", headers=ADMIN, json={"experts": ["lib-data-analyst"]})
    e = next(x for x in (await client.get("/api/v1/admin/experts", headers=ADMIN)).json() if x["id"] == "lib-data-analyst")
    assert "data-explore" in e["preferred_skills"] and "office-excel-report" in e["preferred_skills"]


@pytest.mark.asyncio
async def test_library_teams_are_it_teams_scoped_to_departments(client, device_headers):
    """专家团：顺带导入用到的专家；建成 IT 团队，只给选中部门；同名的不重复建；草稿专家组不成团。"""
    await department(client, "品质部")
    q_id, q = await register(client, "PC-QA")
    await assign(client, q_id, "品质部")
    await teams_on(client)

    # 只建草稿：专家建了但没发布，团建不成，说明原因
    r = await client.post(f"{URL}/import", headers=ADMIN, json={"teams": ["contract-risk"], "mode": "draft"})
    res = r.json()
    assert set(res["created_experts"]) == {"lib-legal-counsel", "lib-legal-compliance", "lib-data-finance"}
    assert res["created_teams"] == [] and "还没发布" in res["skipped_teams"]["contract-risk"]
    assert (await client.get("/api/v1/admin/teams", headers=ADMIN)).json() == []

    r = await client.post(f"{URL}/import", headers=ADMIN, json={"teams": ["quality-8d"], "scope_departments": ["品质部"]})
    res = r.json()
    assert res["created_teams"] == ["quality-8d"]
    assert set(res["created_experts"]) == {"lib-qa-engineer", "lib-eng-process", "lib-eng-equipment", "lib-adv-footwear", "lib-data-analyst"}
    team = (await client.get("/api/v1/admin/teams", headers=ADMIN)).json()[0]
    assert team["name"] == "客诉 8D 攻关团" and team["source"] == "it" and team["scope_departments"] == ["品质部"]
    assert team["leader_expert_id"] == "lib-qa-engineer"
    assert [m["expert_id"] for m in team["members"]] == ["lib-eng-process", "lib-eng-equipment", "lib-adv-footwear", "lib-data-analyst"]
    assert all(m["available"] for m in team["members"])

    # 品质部的电脑看得到团和专家；不在品质部的看不到
    seen = [t["name"] for t in (await client.get("/api/v1/client/teams", headers=q)).json()]
    assert seen == ["客诉 8D 攻关团"]
    assert (await client.get("/api/v1/client/teams", headers=device_headers)).json() == []
    assert (await client.get("/api/v1/client/experts", headers=device_headers)).json() == []

    # 再导入：同名团不重复建，已有专家不动
    r = await client.post(f"{URL}/import", headers=ADMIN, json={"teams": ["quality-8d"]})
    assert r.json()["existing_teams"] == ["quality-8d"] and r.json()["created_experts"] == []
    assert len((await client.get("/api/v1/admin/teams", headers=ADMIN)).json()) == 1
    overview = {t["key"]: t for t in (await client.get(URL, headers=ADMIN)).json()["teams"]}
    assert overview["quality-8d"]["exists"] is True and overview["contract-risk"]["exists"] is False
