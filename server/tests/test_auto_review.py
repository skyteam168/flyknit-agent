"""自动审核（AI 审核员）：开关默认关、锁定；guard 场景只给打开了开关的电脑用，没单独配模型时回退到任务模型。"""
import json

import httpx
import pytest
import respx

from app.services import security_settings as ss
from conftest import ADMIN, setup_models

pytestmark = pytest.mark.asyncio

GUARD = {
    "model": "guard",
    "stream": False,
    "flyknit_purpose": "guard",
    "messages": [{"role": "system", "content": "审核员"}, {"role": "user", "content": "这一步能不能做"}],
}


async def test_switch_defaults_off_and_locked(client, device_headers):
    item = next(s for s in ss.SETTINGS if s.key == "auto_review")
    assert item.default is False and item.locked is True
    config = (await client.get("/api/v1/client/config", headers=device_headers)).json()
    assert config["security"]["auto_review"] == {**config["security"]["auto_review"], "value": False, "locked": True}


@respx.mock
async def test_guard_scene_refused_while_switch_is_off(client, device_headers):
    await setup_models(client)
    upstream = respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "{\"verdict\":\"allow\"}"}}]}))
    r = await client.post("/api/v1/chat/completions", headers=device_headers, json=GUARD)
    assert r.status_code == 403
    assert r.json()["error"]["type"] == "auto_review_disabled"
    assert not upstream.called


@respx.mock
async def test_guard_scene_falls_back_to_the_agent_model_when_on(client, device_headers):
    await setup_models(client)
    r = await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"auto_review": True}, "locks": {}})
    assert r.status_code == 200
    upstream = respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "{\"verdict\":\"allow\"}"}}]}))
    r = await client.post("/api/v1/chat/completions", headers=device_headers, json=GUARD)
    assert r.status_code == 200, r.text
    assert json.loads(upstream.calls.last.request.content)["model"] == "qwen3.5-397b"


async def test_guard_requests_cannot_carry_tools(client, device_headers):
    await setup_models(client)
    await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"auto_review": True}, "locks": {}})
    body = {**GUARD, "tools": [{"type": "function", "function": {"name": "run_shell", "parameters": {}}}]}
    r = await client.post("/api/v1/chat/completions", headers=device_headers, json=body)
    assert r.status_code == 400


async def test_audit_accepts_reviewed_decisions(client, device_headers):
    r = await client.post("/api/v1/audit", headers=device_headers, json={"items": [{
        "conversation_id": "c1", "tool_name": "desktop_click", "arguments": "{}", "scene": "agent",
        "risk": "confirm", "decision": "reviewed", "status": "ok", "summary": "AI 审核员放行：员工要查单",
        "occurred_at": "2026-12-12T10:00:00+08:00",
    }]})
    assert r.status_code in (200, 201, 204), r.text
