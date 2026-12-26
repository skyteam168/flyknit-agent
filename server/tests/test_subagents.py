"""子代理登记（审计 A-03）：开关在服务端查、只存数字不存正文、重复上报按最后一次、后台能看、只有管理端能看。"""

from __future__ import annotations

import pytest
from sqlalchemy import select

from app.db import get_sessionmaker
from app.models import SubagentRun

from conftest import ADMIN

pytestmark = pytest.mark.asyncio(loop_scope="function")


def _run(ref="sa_1", status="completed", **kw):
    return {"id": ref, "conversation_id": "c1", "run_id": "r1", "context": "fork", "read_only": True, "status": status,
            "tool_calls": 7, "tool_failures": 1, "prompt_tokens": 30000, "completion_tokens": 2000, "token_cap": 200000,
            "duration_ms": 41000, **kw}


async def _on(client, on=True):
    r = await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"subagents": on}, "locks": {}})
    assert r.status_code == 200, r.text


async def _rows():
    async with get_sessionmaker()() as s:
        return (await s.scalars(select(SubagentRun).order_by(SubagentRun.id))).all()


async def test_not_recorded_while_subagents_switch_is_off(client, device_headers):
    r = await client.post("/api/v1/client/subagents", headers=device_headers, json=_run())
    assert r.status_code == 200 and r.json() == {"recorded": False}
    assert await _rows() == []


async def test_records_numbers_only_and_last_report_wins(client, device_headers):
    await _on(client)
    # 员工端就算多带了任务说明 / 回答，服务端也不收
    r = await client.post("/api/v1/client/subagents", headers=device_headers,
                          json=_run(status="partial", task="把九月的日报汇总一下", report="汇总如下……"))
    assert r.json() == {"recorded": True}
    r = await client.post("/api/v1/client/subagents", headers=device_headers, json=_run(status="completed", tool_calls=9))
    assert r.json() == {"recorded": True}
    rows = await _rows()
    assert len(rows) == 1
    row = rows[0]
    assert (row.status, row.tool_calls, row.prompt_tokens + row.completion_tokens, row.context) == ("completed", 9, 32000, "fork")
    assert not any("日报" in str(getattr(row, c.name)) or "汇总" in str(getattr(row, c.name)) for c in SubagentRun.__table__.columns)

    # 状态不认识的不记；token 乱报截到上限
    assert (await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_2", status="weird"))).json() == {"recorded": False}
    await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_3", status="failed", prompt_tokens=10**12, context="other"))
    rows = await _rows()
    assert len(rows) == 2 and rows[1].prompt_tokens == 50_000_000 and rows[1].context == ""


async def test_switch_turned_off_stops_recording(client, device_headers):
    await _on(client)
    assert (await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_a"))).json()["recorded"] is True
    await _on(client, False)
    assert (await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_b"))).json()["recorded"] is False
    assert [r.run_ref for r in await _rows()] == ["sa_a"]


async def test_admin_sees_recent_runs_with_totals(client, device_headers):
    await _on(client)
    await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_1"))
    await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_2", status="timed_out", prompt_tokens=1000, completion_tokens=0))
    # 员工端令牌看不了
    assert (await client.get("/api/v1/admin/subagents", headers=device_headers)).status_code in (401, 403)
    r = await client.get("/api/v1/admin/subagents", headers=ADMIN)
    assert r.status_code == 200
    body = r.json()
    assert [i["id"] for i in body["items"]] == ["sa_2", "sa_1"]
    assert body["items"][0]["machine_name"] and "task" not in body["items"][0]
    assert body["summary"] == {"runs": 2, "tokens": 33000,
                               "by_status": {"completed": {"runs": 1, "tokens": 32000}, "timed_out": {"runs": 1, "tokens": 1000}}}
    r = await client.get("/api/v1/admin/subagents", headers=ADMIN, params={"status": "timed_out"})
    assert [i["id"] for i in r.json()["items"]] == ["sa_2"]


async def test_housekeeping_purges_old_runs_with_audit_retention(client, device_headers):
    from datetime import datetime, timedelta, timezone

    from app.services import housekeeping

    await _on(client)
    await client.post("/api/v1/client/subagents", headers=device_headers, json=_run("sa_old"))
    async with get_sessionmaker()() as s:
        row = (await s.scalars(select(SubagentRun))).one()
        row.created_at = datetime.now(timezone.utc) - timedelta(days=400)
        await s.commit()
        removed = await housekeeping.purge(s, {"audit_days": 180})
    assert removed["subagents"] == 1 and await _rows() == []
