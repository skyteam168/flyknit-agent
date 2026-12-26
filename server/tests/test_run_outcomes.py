"""效果排行（docs/run-outcomes.md）：上报、评价、排行、隐私。"""

from __future__ import annotations

import pytest
from sqlalchemy import select

from app.db import get_sessionmaker
from app.models import Expert, RunOutcome, SkillPackage, Team

from conftest import ADMIN

pytestmark = pytest.mark.asyncio(loop_scope="function")


async def _register(client, name):
    r = await client.post("/api/v1/devices/register", json={"enrollment_key": "test-enroll", "machine_name": name, "user_name": "u"})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['token']}"}


async def _seed():
    async with get_sessionmaker()() as s:
        s.add_all([
            Expert(id="excel_pro", name="Excel 高手"),
            Team(id="t_month", name="月度经营分析团", source="it"),
            Team(id="t_mine", name="我自己的小团", source="personal"),
            SkillPackage(name="office-excel-report"),
            SkillPackage(name="weekly-report"),
        ])
        await s.commit()


async def _on(client):
    r = await client.put("/api/v1/admin/outcomes/settings", headers=ADMIN, json={"enabled": True})
    assert r.status_code == 200 and r.json()["enabled"] is True


def _run(mid, stop="Completed", **kw):
    return {"message_id": mid, "stop_reason": stop, "steps": 4, "tool_calls": 6, "tokens": 12000, **kw}


async def _rows():
    async with get_sessionmaker()() as s:
        return (await s.scalars(select(RunOutcome).order_by(RunOutcome.id))).all()


async def test_off_by_default_stores_nothing(client, device_headers):
    r = await client.get("/api/v1/client/outcomes/settings", headers=device_headers)
    assert r.json()["enabled"] is False
    r = await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m1"))
    assert r.status_code == 200 and r.json() == {"recorded": False}
    r = await client.post("/api/v1/client/outcomes/m1/rating", headers=device_headers, json={"rating": -1, "reason": "wrong"})
    assert r.json() == {"recorded": False}
    assert await _rows() == []


async def test_admin_only(client, device_headers):
    assert (await client.get("/api/v1/admin/outcomes/board", headers=device_headers)).status_code in (401, 403)
    assert (await client.put("/api/v1/admin/outcomes/settings", headers=device_headers, json={"enabled": True})).status_code in (401, 403)
    assert (await client.post("/api/v1/client/outcomes", json=_run("m1"))).status_code == 401


async def test_only_known_items_are_kept(client, device_headers):
    """员工自己学会的技能、个人团队、不存在的专家不留名字。"""
    await _seed()
    await _on(client)
    r = await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run(
        "m1", expert_id="nobody", team_id="t_mine", skills=["office-excel-report", "我的私人技能", "../etc", "weekly-report"]))
    assert r.json() == {"recorded": True}
    row = (await _rows())[0]
    assert row.expert_id == "" and row.team_id == "" and row.skills == ["office-excel-report", "weekly-report"]

    await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m2", expert_id="excel_pro", team_id="t_month", stop="Weird"))
    row = (await _rows())[1]
    assert (row.expert_id, row.team_id, row.stop_reason) == ("excel_pro", "t_month", "Other")


async def test_same_run_reported_twice_counts_once(client, device_headers):
    await _seed()
    await _on(client)
    await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m1", stop="Budget"))
    await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m1", stop="Completed"))
    rows = await _rows()
    assert len(rows) == 1 and rows[0].stop_reason == "Completed"


async def test_rating_only_own_run_and_comment_masked(client, device_headers):
    await _seed()
    await _on(client)
    other = await _register(client, "PC-002")
    await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m1"))
    # 别的电脑评不了这一轮
    r = await client.post("/api/v1/client/outcomes/m1/rating", headers=other, json={"rating": -1, "reason": "wrong"})
    assert r.json() == {"recorded": False}
    r = await client.post("/api/v1/client/outcomes/m1/rating", headers=device_headers,
                          json={"rating": -1, "reason": "wrong", "comment": "数字不对  请打 13812345678 找我"})
    assert r.json() == {"recorded": True}
    row = (await _rows())[0]
    assert row.rating == -1 and row.reason == "wrong"
    assert "13812345678" not in row.comment and "数字不对 请打" in row.comment
    # 改成 👍：原因和一句话清掉；不认识的原因不存
    await client.post("/api/v1/client/outcomes/m1/rating", headers=device_headers, json={"rating": 1, "reason": "wrong", "comment": "x"})
    row = (await _rows())[0]
    assert (row.rating, row.reason, row.comment) == (1, "", "")
    await client.post("/api/v1/client/outcomes/m1/rating", headers=device_headers, json={"rating": -1, "reason": "hack"})
    assert (await _rows())[0].reason == ""
    assert (await client.post("/api/v1/client/outcomes/m1/rating", headers=device_headers, json={"rating": 5})).status_code == 422


async def test_board_ranks_by_skill_expert_team(client, device_headers):
    await _seed()
    await _on(client)
    other = await _register(client, "PC-002")
    excel = ["office-excel-report"]
    runs = [
        (device_headers, _run("a1", skills=excel, expert_id="excel_pro", steps=2), 1, ""),
        (device_headers, _run("a2", skills=excel, expert_id="excel_pro", steps=4), -1, "wrong"),
        (other, _run("a3", skills=excel, stop="MaxSteps", steps=30), -1, "slow"),
        (other, _run("a4", skills=["weekly-report"], team_id="t_month", steps=8), 0, ""),
    ]
    for headers, run, rating, reason in runs:
        await client.post("/api/v1/client/outcomes", headers=headers, json=run)
        if rating:
            await client.post(f"/api/v1/client/outcomes/{run['message_id']}/rating", headers=headers,
                              json={"rating": rating, "reason": reason, "comment": "表头错位" if reason == "wrong" else ""})

    board = (await client.get("/api/v1/admin/outcomes/board?kind=skill&days=30", headers=ADMIN)).json()
    assert board["baseline"]["runs"] == 4
    top = board["items"][0]
    assert top["id"] == "office-excel-report" and top["runs"] == 3 and top["users"] == 2
    # 成功 = 做完且没点踩：只有 a1
    assert top["success_rate"] == pytest.approx(1 / 3, abs=0.001)
    assert top["avg_steps"] == 12.0 and top["up"] == 1 and top["down"] == 2 and top["unfinished"] == 1
    assert {x["code"]: x["count"] for x in top["reasons"]} == {"wrong": 1, "slow": 1}
    assert top["comments"] == [{"text": "表头错位", "reason": "结果不对", "day": top["comments"][0]["day"]}]

    experts = (await client.get("/api/v1/admin/outcomes/board?kind=expert", headers=ADMIN)).json()["items"]
    assert [(e["id"], e["name"], e["runs"]) for e in experts] == [("excel_pro", "Excel 高手", 2)]
    teams = (await client.get("/api/v1/admin/outcomes/board?kind=team", headers=ADMIN)).json()["items"]
    assert [(t["name"], t["success_rate"]) for t in teams] == [("月度经营分析团", 1.0)]
    assert (await client.get("/api/v1/admin/outcomes/board?kind=bad", headers=ADMIN)).status_code == 400


async def test_budget_stops_are_split_into_tokens_and_no_progress(client, device_headers):
    """审计 R-06：停在预算的分开记 token 用完 / 连续几轮没进展；老员工端不带字段，记 Budget（分不清，不猜）。"""
    await _seed()
    await _on(client)
    for mid, kw in (("m1", {"budget_by_tokens": True}), ("m2", {"budget_by_tokens": False}), ("m3", {}),
                    ("m4", {"budget_by_tokens": True})):
        r = await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run(mid, stop="Budget", skills=["weekly-report"], **kw))
        assert r.json() == {"recorded": True}
    # 别的停止原因带了这个字段也不影响
    await client.post("/api/v1/client/outcomes", headers=device_headers, json=_run("m5", stop="Completed", budget_by_tokens=True))
    assert [r.stop_reason for r in await _rows()] == ["BudgetTokens", "BudgetStalled", "Budget", "BudgetTokens", "Completed"]

    board = (await client.get("/api/v1/admin/outcomes/board?kind=skill", headers=ADMIN)).json()
    base = board["baseline"]
    assert (base["budget_tokens"], base["budget_stalled"], base["budget_unknown"], base["unfinished"]) == (2, 1, 1, 4)
    item = next(i for i in board["items"] if i["id"] == "weekly-report")
    assert (item["budget_tokens"], item["budget_stalled"], item["budget_unknown"]) == (2, 1, 1)
