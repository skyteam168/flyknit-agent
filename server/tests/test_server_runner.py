"""
服务端执行池（docs/server-runner-design.md）第一期：只接回归评测。

覆盖：开关和派发判断、员工电脑不领执行池的题、节点登记码一次性、节点令牌只能领 / 报、
短期令牌只认网关和审计、用量记在发起的设备、任务结束 / 节点停用后令牌作废、专家下发和可见范围。
"""

from datetime import timedelta

import httpx
import pytest
import respx
from sqlalchemy import select

from app.db import get_sessionmaker
from app.models import AuditLog, ChannelMessage, RunnerTaskToken, UsageDaily
from app.services import eval_service, runner_service
from conftest import ADMIN, setup_models
from test_instructions import device_id_of, dispatcher

CASES = [
    {"id": "yield", "prompt": "上周一车间的产量是多少？", "must_include": ["12480"]},
    {"id": "format", "prompt": "列出各车间产量表", "regex": r"\|\s*车间\s*\|"},
]


async def _switch(client, on: bool):
    r = await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"server_runner": on}, "locks": {}})
    assert r.status_code == 200, r.text


async def _node(client, ops, name="runner-1", max_parallel=2):
    r = await client.post("/api/v1/admin/runners", headers=ops, json={"name": name, "max_parallel": max_parallel})
    assert r.status_code == 201, r.text
    code = r.json()["register_code"]
    r = await client.post("/api/v1/runner/register", json={"code": code, "version": "1.0"})
    assert r.status_code == 200, r.text
    return r.json(), {"Authorization": f"Bearer {r.json()['token']}"}, code


async def _suite(client, ops, **extra):
    body = {"name": "执行池题集", "device_id": await device_id_of(client), "cases": CASES, "use_runner": True, **extra}
    r = await client.post("/api/v1/admin/evals", headers=ops, json=body)
    assert r.status_code == 201, r.text
    return r.json()


def test_dispatch_rules_are_decided_by_the_server():
    on = {"server_runner": {"value": True}}
    assert runner_service.may_dispatch("eval", on, "readonly", True) is None
    assert runner_service.may_dispatch("eval", on, "workspace", True) is None
    assert "回归评测" in runner_service.may_dispatch("mobile", on, "readonly", True)
    assert "unattended" not in runner_service.CHANNELS  # 第一期只有回归评测
    assert "打开" in runner_service.may_dispatch("eval", {"server_runner": {"value": False}}, "readonly", True)
    assert "打开" in runner_service.may_dispatch("eval", {}, "readonly", True)  # 没下发 = 关
    assert "权限" in runner_service.may_dispatch("eval", on, "full", True)
    assert "预演" in runner_service.may_dispatch("eval", on, "readonly", False)


async def test_switch_off_by_default_and_needs_a_registered_node(client, device_headers):
    ops = await dispatcher(client)
    suite = await _suite(client, ops)
    assert suite["use_runner"] is True and suite["runner_online"] is False
    r = await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    assert r.status_code == 409 and "服务端执行池" in r.json()["detail"]

    await _switch(client, True)
    r = await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    assert r.status_code == 409 and "执行节点" in r.json()["detail"]

    # 只拿了登记码、还没登记的节点不算
    assert (await client.post("/api/v1/admin/runners", headers=ops, json={"name": "n"})).status_code == 201
    r = await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    assert r.status_code == 409


async def test_only_dispatchers_manage_nodes_and_codes_are_single_use(client):
    viewer = await dispatcher(client, "it.view", can_dispatch=False)
    ops = await dispatcher(client)
    assert (await client.post("/api/v1/admin/runners", headers=viewer, json={"name": "x"})).status_code == 403
    assert (await client.post("/api/v1/admin/runners", headers=ADMIN, json={"name": "x"})).status_code in (401, 403)

    info, node_headers, code = await _node(client, ops)
    assert (await client.post("/api/v1/runner/register", json={"code": code})).status_code == 401  # 用过了
    assert (await client.post("/api/v1/runner/register", json={"code": "guess"})).status_code == 401
    listed = (await client.get("/api/v1/admin/runners", headers=viewer)).json()
    assert listed["items"][0]["registered"] and listed["items"][0]["online"] and "token" not in listed["items"][0]

    # 节点令牌不能当设备令牌用，设备令牌也领不了执行池的任务
    assert (await client.get("/api/v1/client/config", headers=node_headers)).status_code == 401
    assert (await client.post("/api/v1/chat/completions", headers=node_headers,
                              json={"model": "agent", "messages": []})).status_code == 401

    # 重新登记：旧令牌立刻作废
    r = await client.post(f"/api/v1/admin/runners/{info['node_id']}/code", headers=ops)
    assert r.status_code == 200 and r.json()["registered"] is False
    assert (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).status_code == 401
    r = await client.post("/api/v1/runner/register", json={"code": r.json()["register_code"]})
    assert r.status_code == 200


async def test_expired_register_code_is_refused(client):
    ops = await dispatcher(client)
    r = await client.post("/api/v1/admin/runners", headers=ops, json={"name": "late"})
    async with get_sessionmaker()() as s:
        from app.models import RunnerNode

        node = await s.get(RunnerNode, r.json()["id"])
        node.register_expires = runner_service._now() - timedelta(minutes=1)
        await s.commit()
    assert (await client.post("/api/v1/runner/register", json={"code": r.json()["register_code"]})).status_code == 401


@respx.mock
async def test_runner_takes_eval_cases_with_a_gateway_only_token(client, device_headers):
    await setup_models(client)
    respx.post("http://primary.local/v1/chat/completions").mock(return_value=httpx.Response(
        200, json={"choices": [{"message": {"content": "一车间 12480 件"}}], "usage": {"prompt_tokens": 100, "completion_tokens": 20}}))
    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops, max_parallel=1)
    suite = await _suite(client, ops)
    r = await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    assert r.status_code in (200, 201), r.text

    # 员工电脑（发起的设备）不领执行池的题
    assert (await client.get("/api/v1/client/channels/messages?wait=0", headers=device_headers)).json()["messages"] == []

    tasks = (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"]
    assert len(tasks) == 1  # 并发上限 1
    t = tasks[0]
    assert t["channel"] == "eval" and t["rehearsal"] is True and t["permission"] == "readonly"
    assert t["security"]["server_runner"]["value"] is True and "policy" in t and t["expert"] is None
    assert t["security"]["developer_tools"]["value"] is False and t["security"]["computer_use"]["value"] is False and t["security"]["computer_guide"]["value"] is False and t["security"]["computer_vision"]["value"] is False
    assert t["token"].startswith("fkt_")
    task_headers = {"Authorization": f"Bearer {t['token']}"}
    # 手上已有 1 个：再来领也领不到
    assert (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"] == []

    # 短期令牌：网关和审计认，别的接口一律不认
    r = await client.post("/api/v1/chat/completions", headers=task_headers,
                          json={"model": "agent", "stream": False, "messages": [{"role": "user", "content": "问"}]})
    assert r.status_code == 200, r.text
    for path in ("/api/v1/client/config", "/api/v1/client/experts", "/api/v1/client/channels/messages?wait=0"):
        assert (await client.get(path, headers=task_headers)).status_code == 401, path
    # 只能用办事类场景
    r = await client.post("/api/v1/chat/completions", headers=task_headers,
                          json={"model": "guard", "stream": False, "messages": [{"role": "user", "content": "问"}]})
    assert r.status_code == 403
    r = await client.post("/api/v1/audit", headers=task_headers, json={"items": [{
        "conversation_id": "x", "tool_name": "read_file", "arguments": "{}", "scene": "agent", "risk": "auto",
        "decision": "auto", "status": "ok", "summary": "", "actor": "main"}]})
    assert r.status_code == 204, r.text

    async with get_sessionmaker()() as s:
        did = await device_id_of(client)
        usage = (await s.scalars(select(UsageDaily).where(UsageDaily.device_id == did))).all()
        assert sum(u.prompt_tokens + u.completion_tokens for u in usage) == 120  # 记在发起的设备上
        assert {u.scene for u in usage} == {"runner"}
        audit = (await s.scalars(select(AuditLog))).all()
        assert audit[-1].actor == "runner" and audit[-1].device_id == did and audit[-1].task_id == f"runner-{t['id']}"

    # 回报：只有领走它的节点能报；报完短期令牌立刻作废
    r = await client.post(f"/api/v1/runner/tasks/{t['id']}/finish", headers=node_headers,
                          json={"status": "succeeded", "answer": "一车间上周产量 12480 件。"})
    assert r.json() == {"ok": True}
    await eval_service.wait_idle()
    assert (await client.post("/api/v1/chat/completions", headers=task_headers,
                              json={"model": "agent", "messages": [{"role": "user", "content": "再问"}]})).status_code == 401
    assert (await client.post(f"/api/v1/runner/tasks/{t['id']}/finish", headers=node_headers,
                              json={"status": "succeeded"})).json() == {"ok": False}

    t2 = (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"][0]
    await client.post(f"/api/v1/runner/tasks/{t2['id']}/finish", headers=node_headers,
                      json={"status": "succeeded", "answer": "| 车间 | 产量 |\n| --- | --- |"})
    await eval_service.wait_idle()
    run = (await client.get("/api/v1/admin/evals", headers=ops)).json()["items"][0]["last_run"]
    assert run["status"] == "done" and run["passed"] == 2


async def test_other_nodes_cannot_finish_and_disabling_revokes(client, device_headers):
    ops = await dispatcher(client)
    await _switch(client, True)
    a, a_headers, _ = await _node(client, ops, "a")
    _, b_headers, _ = await _node(client, ops, "b")
    suite = await _suite(client, ops, cases=CASES[:1])
    await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    t = (await client.get("/api/v1/runner/tasks?wait=0", headers=a_headers)).json()["tasks"][0]
    assert (await client.post(f"/api/v1/runner/tasks/{t['id']}/finish", headers=b_headers,
                              json={"status": "succeeded", "answer": "12480"})).json() == {"ok": False}

    r = await client.patch(f"/api/v1/admin/runners/{a['node_id']}", headers=ops, json={"disabled": True})
    assert r.status_code == 200 and r.json()["disabled"] is True
    assert (await client.get("/api/v1/runner/tasks?wait=0", headers=a_headers)).status_code == 403
    assert (await client.post("/api/v1/chat/completions", headers={"Authorization": f"Bearer {t['token']}"},
                              json={"model": "agent", "messages": []})).status_code == 401
    async with get_sessionmaker()() as s:
        msg = await s.get(ChannelMessage, t["id"])
        assert msg.status == "failed" and "停用" in msg.error
        assert all(tok.revoked for tok in (await s.scalars(select(RunnerTaskToken))).all())


async def test_switch_turned_off_while_queued_fails_instead_of_handing_out(client, device_headers):
    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops)
    suite = await _suite(client, ops, cases=CASES[:1])
    await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    await _switch(client, False)
    assert (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"] == []
    async with get_sessionmaker()() as s:
        msg = (await s.scalars(select(ChannelMessage))).all()[-1]
        assert msg.status == "failed" and "打开" in msg.error


async def test_expired_task_token_is_refused(client, device_headers):
    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops)
    suite = await _suite(client, ops, cases=CASES[:1])
    await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    t = (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"][0]
    async with get_sessionmaker()() as s:
        tok = (await s.scalars(select(RunnerTaskToken))).one()
        tok.expires_at = runner_service._now() - timedelta(seconds=1)
        await s.commit()
    assert (await client.post("/api/v1/chat/completions", headers={"Authorization": f"Bearer {t['token']}"},
                              json={"model": "agent", "messages": []})).status_code == 401


async def test_expert_is_sent_only_when_the_source_device_can_see_it(client, device_headers):
    from app.models import Expert

    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops)
    async with get_sessionmaker()() as s:
        s.add(Expert(id="mes", name="MES 专家", status="published", published={"name": "MES 专家", "instructions": "只答产量"},
                     version=1, scope_departments=[]))
        s.add(Expert(id="hr", name="人事专家", status="published", published={"name": "人事专家", "instructions": "x"},
                     version=1, scope_departments=["人事部"]))
        await s.commit()
    for eid in ("mes", "hr"):
        suite = await _suite(client, ops, cases=CASES[:1], expert_id=eid, name=f"题集-{eid}")
        await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    tasks = (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"]
    assert [t["expert"]["id"] for t in tasks] == ["mes"]
    assert tasks[0]["expert"]["instructions"] == "只答产量"
    async with get_sessionmaker()() as s:
        failed = (await s.scalars(select(ChannelMessage).where(ChannelMessage.expert_id == "hr"))).one()
        assert failed.status == "failed" and "看不到" in failed.error


async def test_device_tasks_are_unaffected(client, device_headers):
    """没选执行池的题集照旧派给电脑，执行节点领不到。"""
    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops)
    suite = await _suite(client, ops, use_runner=False)
    await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    assert (await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"] == []
    assert len((await client.get("/api/v1/client/channels/messages?wait=0", headers=device_headers)).json()["messages"]) == 2


@pytest.mark.parametrize("pending_hours,expected", [(1, "pending"), (13, "expired")])
async def test_runner_queue_waits_longer_than_device_queue(client, device_headers, pending_hours, expected):
    from app.services.channel_hub import hub

    ops = await dispatcher(client)
    await _switch(client, True)
    await _node(client, ops)
    suite = await _suite(client, ops, cases=CASES[:1])
    await client.post(f"/api/v1/admin/evals/{suite['id']}/run", headers=ops, json={})
    async with get_sessionmaker()() as s:
        msg = (await s.scalars(select(ChannelMessage))).one()
        msg.created_at = runner_service._now() - timedelta(hours=pending_hours)
        await s.commit()
        await hub.expire(s)
        await s.refresh(msg)
        assert msg.status == expected


async def test_scheduled_run_goes_to_the_pool_even_when_the_pc_is_off(client, device_headers):
    """定时跑：发起的电脑没开（从没轮询过）也照样派给执行池——这正是执行池要解决的事。"""
    ops = await dispatcher(client)
    await _switch(client, True)
    _, node_headers, _ = await _node(client, ops)
    suite = await _suite(client, ops, cases=CASES[:1], schedule={"kind": "daily", "time": "02:00"})
    async with get_sessionmaker()() as s:
        from app.models import EvalSuite

        row = await s.get(EvalSuite, suite["id"])
        row.next_run_at = runner_service._now() - timedelta(minutes=1)
        await s.commit()
        started = await eval_service.tick(s)
    assert len(started) == 1
    assert len((await client.get("/api/v1/runner/tasks?wait=0", headers=node_headers)).json()["tasks"]) == 1
