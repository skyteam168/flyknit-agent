"""
「后台整理」场景（docs/architecture.md 场景表）：压缩、复盘、整理记忆、看门狗、调度这类员工看不到结果的调用，
IT 配了便宜模型就走那里；没配、带工具 / 图片、太长塞不进那个模型时照原来的路由走。正常对话不受影响。
"""

import json

import httpx
import respx

from tests.conftest import ADMIN, setup_models

CHEAP = "http://cheap.local/v1"


async def _cheap_model(client, context_length: int = 32768) -> int:
    p = (await client.post("/api/v1/admin/providers", headers=ADMIN,
                           json={"name": "便宜", "base_url": CHEAP, "api_key": "sk-cheap-123456"})).json()
    m = (await client.post("/api/v1/admin/models", headers=ADMIN,
                           json={"provider_id": p["id"], "name": "Qwen-Flash", "model": "qwen-flash", "context_length": context_length})).json()
    r = await client.put("/api/v1/admin/routes/background", headers=ADMIN, json={"model_id": m["id"]})
    assert r.status_code == 200, r.text
    return m["id"]


def _ok(content: str = "摘要") -> httpx.Response:
    return httpx.Response(200, json={"choices": [{"message": {"content": content}}], "usage": {"prompt_tokens": 10, "completion_tokens": 5}})


async def _send(client, headers, purpose: str | None, *, model_id: int | None = None, tools: bool = False, text: str = "把下面的对话压缩成摘要"):
    body: dict = {"model": "agent", "stream": False, "messages": [{"role": "user", "content": text}]}
    if purpose:
        body["flyknit_purpose"] = purpose
    if model_id:
        body["flyknit_model_id"] = model_id
    if tools:
        body["tools"] = [{"type": "function", "function": {"name": "read_file", "parameters": {"type": "object"}}}]
    return await client.post("/api/v1/chat/completions", headers=headers, json=body)


@respx.mock
async def test_background_calls_use_the_cheap_model_when_configured(client, device_headers):
    m1, _ = await setup_models(client)
    primary = respx.post("http://primary.local/v1/chat/completions").mock(return_value=_ok())
    cheap = respx.post(f"{CHEAP}/chat/completions").mock(return_value=_ok())

    # 没配「后台整理」：照原来的路由（主模型）
    assert (await _send(client, device_headers, "compact")).status_code == 200
    assert primary.call_count == 1 and cheap.call_count == 0

    await _cheap_model(client)
    for purpose in ("compact", "session_memory", "reflect", "memory", "watchdog", "router"):
        r = await _send(client, device_headers, purpose, model_id=m1["id"])  # 员工选的主模型也不占
        assert r.status_code == 200, purpose
    assert cheap.call_count == 6
    assert json.loads(cheap.calls[0].request.content)["model"] == "qwen-flash"

    # 正常对话、员工看得到结果的（优化输入、顺便问一句）、标题（有自己的场景）：照旧
    before = primary.call_count
    for purpose in (None, "turn", "enhance", "sidechat"):
        assert (await _send(client, device_headers, purpose)).status_code == 200
    assert primary.call_count == before + 4 and cheap.call_count == 6

    # 用量按「后台整理」记，后台看得出省了多少
    import sqlalchemy as sa

    from app.db import get_sessionmaker
    from app.models import UsageDaily

    async with get_sessionmaker()() as s:
        scenes = set((await s.scalars(sa.select(UsageDaily.scene))).all())
    assert "background" in scenes


@respx.mock
async def test_falls_back_when_request_has_tools_or_does_not_fit(client, device_headers):
    await setup_models(client)
    primary = respx.post("http://primary.local/v1/chat/completions").mock(return_value=_ok())
    cheap = respx.post(f"{CHEAP}/chat/completions").mock(return_value=_ok())
    await _cheap_model(client, context_length=8192)

    # 带工具：便宜模型未必会调工具
    assert (await _send(client, device_headers, "reflect", tools=True)).status_code == 200
    # 太长：塞不进便宜模型的上下文，宁可用主模型，也不能把压缩做坏
    assert (await _send(client, device_headers, "compact", text="很长的对话" * 4000)).status_code == 200
    assert cheap.call_count == 0 and primary.call_count == 2
    # 短的照常走便宜模型
    assert (await _send(client, device_headers, "compact")).status_code == 200
    assert cheap.call_count == 1


async def test_route_list_includes_background(client):
    scenes = [r["scene"] for r in (await client.get("/api/v1/admin/routes", headers=ADMIN)).json()]
    assert "background" in scenes


def test_estimate_tokens_is_conservative():
    from app.services.model_router import estimate_tokens

    assert estimate_tokens({"messages": [{"role": "user", "content": "一" * 1000}], "max_tokens": 100}) == 600
    assert estimate_tokens({"messages": [{"role": "user", "content": [{"type": "text", "text": "ab" * 50}]}]}) == 50 + 2048
