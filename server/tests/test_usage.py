import json
"""Token 用量统计与每日配额。"""

import httpx
import respx
from conftest import ADMIN, setup_models

from app.services import usage_store

STREAM = (
    b'data: {"choices":[{"delta":{"content":"\\u597d"}}]}\n\n'
    b'data: {"choices":[],"usage":{"prompt_tokens":1200,"completion_tokens":300,"total_tokens":1500}}\n\n'
    b"data: [DONE]\n\n"
)


def test_scanner_reads_usage_from_a_split_stream():
    scanner = usage_store.StreamUsageScanner()
    # 分片可能切在一行中间
    for i in range(0, len(STREAM), 7):
        scanner.feed(STREAM[i : i + 7])
    scanner.finish()
    assert (scanner.prompt, scanner.completion) == (1200, 300)


def test_scanner_does_not_double_count_repeated_usage():
    scanner = usage_store.StreamUsageScanner()
    scanner.feed(STREAM)
    scanner.feed(STREAM)
    scanner.finish()
    assert (scanner.prompt, scanner.completion) == (1200, 300)


def test_extract_usage_from_non_streaming_body():
    assert usage_store.extract_usage(b'{"usage":{"prompt_tokens":10,"completion_tokens":5}}') == (10, 5)
    assert usage_store.extract_usage(b"not json") == (0, 0)
    assert usage_store.extract_usage(b'{"choices":[]}') == (0, 0)


@respx.mock
async def test_streaming_usage_is_recorded_per_scene(client, device_headers):
    await setup_models(client)
    respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, content=STREAM, headers={"content-type": "text/event-stream"})
    )

    for scene in ("agent", "translate"):
        r = await client.post(
            "/api/v1/chat/completions",
            headers=device_headers,
            json={"model": scene, "stream": True, "messages": [{"role": "user", "content": "hi"}]},
        )
        assert r.status_code == 200
        await r.aread()

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert usage["today_tokens"] == 3000
    assert {s["scene"]: s["total"] for s in usage["by_scene"]} == {"agent": 1500, "translate": 1500}
    assert {s["scene"]: s["requests"] for s in usage["by_scene"]} == {"agent": 1, "translate": 1}
    assert usage["daily_limit"] == 0  # 默认不限制
    assert usage["exceeded"] is False
    assert usage["contact_email"] == "jamesyang@shenzhougroup.com"

    # 管理后台能看到每台电脑的汇总
    rows = (await client.get("/api/v1/admin/usage", headers=ADMIN)).json()
    assert rows[0]["tokens"] == 3000
    assert rows[0]["machine_name"] == "PC-001"


@respx.mock
async def test_scheduled_and_channel_runs_get_their_own_scene(client, device_headers):
    """定时任务、钉钉/企业微信发起的运行单独统计；选模型照旧按 agent。不认识的发起方忽略。"""
    await setup_models(client)
    route = respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, content=STREAM, headers={"content-type": "text/event-stream"})
    )
    for source in ("schedule", "channel", "hacker", None):
        body = {"scene": "agent", "stream": True, "messages": [{"role": "user", "content": "hi"}]}
        if source:
            body["flyknit_source"] = source
        r = await client.post("/api/v1/chat/completions", headers=device_headers, json=body)
        assert r.status_code == 200
        await r.aread()
    # 上游收不到这个字段
    assert all("flyknit_source" not in json.loads(c.request.content) for c in route.calls)

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert {s["scene"]: s["total"] for s in usage["by_scene"]} == {"schedule": 1500, "channel": 1500, "agent": 3000}
    dashboard = (await client.get("/api/v1/admin/dashboard", headers=ADMIN)).json()
    assert {s["scene"] for s in dashboard["scenes_today"]} == {"schedule", "channel", "agent"}


@respx.mock
async def test_non_streaming_usage_is_recorded(client, device_headers):
    await setup_models(client)
    respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "ok"}}], "usage": {"prompt_tokens": 40, "completion_tokens": 10}})
    )
    await client.post("/api/v1/chat/completions", headers=device_headers,
                      json={"model": "chat", "messages": [{"role": "user", "content": "hi"}]})

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert usage["today_tokens"] == 50


@respx.mock
async def test_requests_are_rejected_once_the_daily_quota_is_used_up(client, device_headers):
    await setup_models(client)
    route = respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "ok"}}], "usage": {"prompt_tokens": 900, "completion_tokens": 200}})
    )
    await client.put("/api/v1/admin/quota", headers=ADMIN, json={"daily_tokens": 1000, "contact_phone": "7815"})

    first = await client.post("/api/v1/chat/completions", headers=device_headers,
                              json={"model": "chat", "messages": [{"role": "user", "content": "hi"}]})
    assert first.status_code == 200  # 第一次还没超

    second = await client.post("/api/v1/chat/completions", headers=device_headers,
                               json={"model": "chat", "messages": [{"role": "user", "content": "hi"}]})
    assert second.status_code == 429
    error = second.json()["error"]
    assert error["type"] == "quota_exceeded"
    assert "jamesyang@shenzhougroup.com" in error["message"]
    assert "7815" in error["message"]
    assert route.call_count == 1  # 超额后不再请求上游

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert usage["exceeded"] is True
    assert usage["remaining"] == 0

    # 管理员提高额度后恢复
    await client.put("/api/v1/admin/quota", headers=ADMIN, json={"daily_tokens": 100000})
    third = await client.post("/api/v1/chat/completions", headers=device_headers,
                              json={"model": "chat", "messages": [{"role": "user", "content": "hi"}]})
    assert third.status_code == 200


@respx.mock
async def test_one_machine_can_get_its_own_daily_limit(client, device_headers):
    """事情多的人单独调高，基本不用的调低；没单独设置的跟全局走。"""
    await setup_models(client)
    respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "ok"}}], "usage": {"prompt_tokens": 900, "completion_tokens": 200}})
    )
    ask = {"model": "chat", "messages": [{"role": "user", "content": "hi"}]}
    await client.put("/api/v1/admin/quota", headers=ADMIN, json={"daily_tokens": 1000})

    # 还没用过的电脑也在列表里，才能提前给它调额度
    rows = (await client.get("/api/v1/admin/usage", headers=ADMIN)).json()
    me = next(r for r in rows if r["machine_name"] == "PC-001")
    assert (me["tokens"], me["daily_tokens"], me["daily_limit"]) == (0, None, 1000)

    # 单独调高：全局 1000 已经超了，这台照样能用
    r = await client.put(f"/api/v1/admin/devices/{me['device_id']}/quota", headers=ADMIN, json={"daily_tokens": 5000})
    assert r.status_code == 200, r.text
    assert (r.json()["daily_tokens"], r.json()["daily_limit"]) == (5000, 5000)
    for _ in range(2):
        assert (await client.post("/api/v1/chat/completions", headers=device_headers, json=ask)).status_code == 200
    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert (usage["daily_limit"], usage["remaining"]) == (5000, 2800)

    # 单独调低：立刻生效，提示里写的是这台自己的上限
    await client.put(f"/api/v1/admin/devices/{me['device_id']}/quota", headers=ADMIN, json={"daily_tokens": 2000})
    blocked = await client.post("/api/v1/chat/completions", headers=device_headers, json=ask)
    assert blocked.status_code == 429
    assert "2,200/2,000" in blocked.json()["error"]["message"]

    # 0 表示这台不限制
    await client.put(f"/api/v1/admin/devices/{me['device_id']}/quota", headers=ADMIN, json={"daily_tokens": 0})
    assert (await client.post("/api/v1/chat/completions", headers=device_headers, json=ask)).status_code == 200

    # null 恢复跟全局（1000，今天早超了）
    r = await client.put(f"/api/v1/admin/devices/{me['device_id']}/quota", headers=ADMIN, json={"daily_tokens": None})
    assert (r.json()["daily_tokens"], r.json()["daily_limit"]) == (None, 1000)
    assert (await client.post("/api/v1/chat/completions", headers=device_headers, json=ask)).status_code == 429

    assert (await client.put(f"/api/v1/admin/devices/{me['device_id']}/quota", headers=ADMIN, json={"daily_tokens": -5})).status_code == 422
    assert (await client.put("/api/v1/admin/devices/99999/quota", headers=ADMIN, json={"daily_tokens": 5})).status_code == 404


async def test_quota_defaults_and_update(client):
    quota = (await client.get("/api/v1/admin/quota", headers=ADMIN)).json()
    assert quota == {
        "daily_tokens": 0,
        "contact_name": "IT 管理员",
        "contact_email": "jamesyang@shenzhougroup.com",
        "contact_phone": "7815",
        "cached_discount": False,   # 默认关：照旧按原始用量算
    }
    updated = (await client.put("/api/v1/admin/quota", headers=ADMIN, json={"daily_tokens": 500000})).json()
    assert updated["daily_tokens"] == 500000
    assert updated["contact_phone"] == "7815"  # 没传的字段保持不变


async def test_audit_records_the_scene(client, device_headers):
    await client.post(
        "/api/v1/audit",
        headers=device_headers,
        json={"items": [{
            "conversation_id": "c1", "tool_name": "run_shell", "arguments": "{}", "scene": "agent",
            "risk": "blocked", "decision": "blocked", "status": "skipped", "summary": "rm -rf /",
        }]},
    )
    rows = (await client.get("/api/v1/admin/audit", headers=ADMIN)).json()
    assert rows[0]["scene"] == "agent"
    assert rows[0]["decision"] == "blocked"


def test_cached_tokens_are_read_from_every_provider_style():
    assert usage_store.extract_cached(b'{"usage":{"prompt_tokens":100,"prompt_tokens_details":{"cached_tokens":80}}}') == 80
    assert usage_store.extract_cached(b'{"usage":{"prompt_tokens":100,"prompt_cache_hit_tokens":64}}') == 64
    assert usage_store.extract_cached({"usage": {"cache_read_input_tokens": 10}}) == 10
    assert usage_store.extract_cached(b'{"usage":{"prompt_tokens":100}}') == 0
    assert usage_store.extract_cached(b"not json") == 0

    scanner = usage_store.StreamUsageScanner()
    scanner.feed(b'data: {"choices":[]}\n')
    scanner.feed(b'data: {"usage":{"prompt_tokens":50,"completion_tokens":5,"prompt_cache_hit_tokens":40}}\n')
    scanner.finish()
    assert (scanner.prompt, scanner.completion, scanner.cached) == (50, 5, 40)


async def test_usage_tells_when_the_daily_quota_resets(client, device_headers):
    """员工端的额度圆环要显示「几点重置」：明天 0 点，和服务端算「今天」用同一个时区（UTC+8）。"""
    from datetime import datetime, timedelta, timezone

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    at = datetime.fromisoformat(usage["resets_at"])
    tz8 = timezone(timedelta(hours=8))
    local = at.astimezone(tz8)
    assert (local.hour, local.minute, local.second) == (0, 0, 0)
    assert local.date().isoformat() > usage["day"]  # 是「明天」0 点
    assert timedelta(0) < at - datetime.now(timezone.utc) <= timedelta(days=1)
    # 和服务端的「今天」对得上
    assert local.date() - timedelta(days=1) == datetime.fromisoformat(usage["day"]).date()


@respx.mock
async def test_usage_is_split_by_purpose(client, device_headers):
    """客户端标明用途（压缩、复盘、标题……）：按用途分开统计；不带的算正常对话，认不出的算 other。
    只是统计：场景统计、配额照旧，上游也收不到这个字段。"""
    await setup_models(client)
    route = respx.post("http://primary.local/v1/chat/completions").mock(
        return_value=httpx.Response(200, content=STREAM, headers={"content-type": "text/event-stream"})
    )
    for purpose in (None, "compact", "reflect", "reflect", "<script>"):
        body = {"scene": "agent", "stream": True, "messages": [{"role": "user", "content": "hi"}]}
        if purpose:
            body["flyknit_purpose"] = purpose
        r = await client.post("/api/v1/chat/completions", headers=device_headers, json=body)
        assert r.status_code == 200
        await r.aread()
    assert all("flyknit_purpose" not in json.loads(c.request.content) for c in route.calls)

    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert {s["scene"]: s["total"] for s in usage["by_scene"]} == {"agent": 7500}

    dashboard = (await client.get("/api/v1/admin/dashboard", headers=ADMIN)).json()
    by_purpose = {p["purpose"]: p for p in dashboard["purposes"]}
    assert {k: v["tokens"] for k, v in by_purpose.items()} == {"turn": 1500, "compact": 1500, "reflect": 3000, "other": 1500}
    assert by_purpose["reflect"]["requests"] == 2
    assert by_purpose["reflect"]["today_tokens"] == 3000
    assert dashboard["purposes"][0]["purpose"] == "reflect"  # 按用量从大到小


def test_purpose_is_whitelisted():
    assert usage_store.clean_purpose(None) == "turn"
    assert usage_store.clean_purpose("") == "turn"
    assert usage_store.clean_purpose("session_memory") == "session_memory"
    assert usage_store.clean_purpose("x" * 500) == "other"
    assert usage_store.clean_purpose(["compact"]) == "other"


def test_turn_context_is_not_archived_as_the_employees_words():
    """客户端附在用户消息后面的本轮参考资料（记忆、技能、当前时间）不是员工说的话：存档、联网搜索只取原话。"""
    from app.services import chat_archive, web_search

    block = '<turn-context note="系统附上的参考资料">\n<相关记忆>员工的手机号是 138…</相关记忆>\n当前时间：2026-11-08\n</turn-context>'
    text, _ = chat_archive.new_user_message([{"role": "user", "content": "把日报汇总一下\n\n" + block}])
    assert text == "把日报汇总一下"
    parts = [{"type": "text", "text": "查一下天气\n\n" + block}, {"type": "image_url", "image_url": {"url": "data:,"}}]
    text, attachments = chat_archive.new_user_message([{"role": "user", "content": parts}])
    assert (text, attachments) == ("查一下天气", 1)
    assert web_search.last_user_query([{"role": "user", "content": "越南今天的汇率\n\n" + block}]) == "越南今天的汇率"
    # 没有参考资料的消息原样不动
    assert chat_archive.strip_turn_context("普通的一句话") == "普通的一句话"


def test_cached_input_counts_a_tenth_only_when_discount_is_on():
    assert usage_store.counted(1000, 200, 800, False) == 1200
    assert usage_store.counted(1000, 200, 800, True) == 1000 - 720 + 200
    # 上游报的缓存比输入还多（不该发生）时不倒扣
    assert usage_store.counted(100, 0, 500, True) == 10


@respx.mock
async def test_the_cached_discount_switch_changes_what_the_daily_quota_counts(client, device_headers):
    """额度设置打开「缓存命中按一成计」后，长对话里大量命中缓存的输入不再按全价吃额度；关着时照旧。"""
    await setup_models(client)
    route = respx.post("http://primary.local/v1/chat/completions").mock(return_value=httpx.Response(
        200, json={"choices": [{"message": {"content": "ok"}}],
                   "usage": {"prompt_tokens": 1000, "completion_tokens": 100, "prompt_tokens_details": {"cached_tokens": 900}}}))
    await client.put("/api/v1/admin/quota", headers=ADMIN, json={"daily_tokens": 1500})

    async def ask():
        return await client.post("/api/v1/chat/completions", headers=device_headers,
                                 json={"model": "chat", "messages": [{"role": "user", "content": "hi"}]})

    assert (await ask()).status_code == 200
    assert (await ask()).status_code == 200      # 关着：用了 2200，下一次被拒
    assert (await ask()).status_code == 429
    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    assert usage["today_tokens"] == 2200 and usage["cached_discount"] is False

    r = await client.put("/api/v1/admin/quota", headers=ADMIN, json={"cached_discount": True})
    assert r.json()["cached_discount"] is True and r.json()["daily_tokens"] == 1500
    usage = (await client.get("/api/v1/client/usage", headers=device_headers)).json()
    # 每次计 1000 - 810 + 100 = 290，两次 580
    assert usage["today_tokens"] == 580 and usage["remaining"] == 920 and usage["cached_discount"] is True
    assert usage["by_scene"][0]["total"] == 2200          # 按场景的明细照旧是原始用量
    assert (await ask()).status_code == 200
    assert route.call_count == 3
    devices = (await client.get("/api/v1/admin/usage", headers=ADMIN)).json()
    assert next(d for d in devices if d["machine_name"] == "PC-001")["today_tokens"] == 870
