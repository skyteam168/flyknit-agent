"""
朗读（docs/read-aloud.md）：tts 场景，百炼 qwen3-tts（multimodal-generation）/ cosyvoice、qwen-audio（SpeechSynthesizer）/
OpenAI 兼容三种接口；服务端下载音频交给员工端；没配模型、没配这种语言的音色、含受保护信息时告诉员工端改用本机语音。
"""

import json

import httpx
import respx

from tests.conftest import ADMIN

DS = "https://dashscope.aliyuncs.com"
WAV = b"RIFF\x00\x00\x00\x00WAVEfmt " + b"0" * 64
MP3 = b"ID3" + b"1" * 64


async def _setup(client, model="qwen3-tts-flash", base=f"{DS}/compatible-mode/v1", extra=None):
    p = (await client.post("/api/v1/admin/providers", headers=ADMIN, json={"name": "百炼", "base_url": base, "api_key": "sk-ds-123456"})).json()
    body = {"provider_id": p["id"], "name": "朗读", "model": model}
    if extra:
        body["extra_body"] = extra
    m = (await client.post("/api/v1/admin/models", headers=ADMIN, json=body)).json()
    assert (await client.put("/api/v1/admin/routes/tts", headers=ADMIN, json={"model_id": m["id"]})).status_code == 200


async def _say(client, headers, text="今天的产量是 1200 双。", language="zh-CN"):
    return await client.post("/api/v1/speech/synthesize", headers=headers, json={"text": text, "language": language})


async def test_not_configured_tells_client_to_use_local_voice(client, device_headers):
    status = (await client.get("/api/v1/speech/tts-status", headers=device_headers)).json()
    assert status == {"enabled": False, "languages": []}
    r = await _say(client, device_headers)
    assert r.status_code == 503 and r.json()["error"]["kind"] == "not_configured"


async def test_requires_device(client):
    assert (await client.post("/api/v1/speech/synthesize", json={"text": "你好"})).status_code == 401


@respx.mock
async def test_qwen3_tts_protocol_downloads_audio(client, device_headers):
    await _setup(client)
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"finish_reason": "stop", "audio": {"url": "https://oss.example/a.wav", "id": "a1", "expires_at": 1}},
        "usage": {"characters": 12}, "request_id": "r1"}))
    respx.get("https://oss.example/a.wav").mock(return_value=httpx.Response(200, content=WAV, headers={"content-type": "audio/wav"}))

    status = (await client.get("/api/v1/speech/tts-status", headers=device_headers)).json()
    # qwen3-tts-flash 默认只有中文、英文的音色；越南语要 IT 换模型配音色
    assert status["enabled"] and status["languages"] == ["zh", "en"]

    r = await _say(client, device_headers)
    assert r.status_code == 200, r.text
    assert r.content == WAV and r.headers["content-type"].startswith("audio/wav")
    sent = json.loads(route.calls[0].request.content)
    assert sent == {"model": "qwen3-tts-flash", "input": {"text": "今天的产量是 1200 双。", "voice": "Cherry", "language_type": "Chinese"}}
    assert route.calls[0].request.headers["authorization"] == "Bearer sk-ds-123456"

    # 越南语没有音色：员工端改用本机语音
    r = await _say(client, device_headers, text="Xin chào", language="vi-VN")
    assert r.status_code == 422 and r.json()["error"]["kind"] == "unsupported_language"


@respx.mock
async def test_speech_synthesizer_protocol_with_configured_voices(client, device_headers):
    await _setup(client, model="cosyvoice-v3-flash", extra={
        "tts_voices": {"zh": "longanyang", "vi": "voice-vi"}, "tts_input": {"format": "mp3"}, "tts_parameters": {"rate": 1.1}})
    route = respx.post(f"{DS}/api/v1/services/audio/tts/SpeechSynthesizer").mock(return_value=httpx.Response(200, json={
        "output": {"audio": {"url": "https://oss.example/b.mp3"}}, "request_id": "r2"}))
    respx.get("https://oss.example/b.mp3").mock(return_value=httpx.Response(200, content=MP3, headers={"content-type": "application/octet-stream"}))

    r = await _say(client, device_headers, text="Xin chào", language="vi-VN")
    assert r.status_code == 200, r.text
    assert r.content == MP3 and r.headers["content-type"] == "audio/mpeg"
    sent = json.loads(route.calls[0].request.content)
    assert sent == {"model": "cosyvoice-v3-flash", "input": {"format": "mp3", "text": "Xin chào", "voice": "voice-vi"},
                    "parameters": {"rate": 1.1}}
    status = (await client.get("/api/v1/speech/tts-status", headers=device_headers)).json()
    assert status["languages"] == ["zh", "vi"]


@respx.mock
async def test_openai_compatible(client, device_headers):
    await _setup(client, model="tts-1", base="https://tts.internal/v1", extra={"tts_voices": {"zh": "alloy", "en": "alloy"}})
    route = respx.post("https://tts.internal/v1/audio/speech").mock(return_value=httpx.Response(200, content=MP3, headers={"content-type": "audio/mpeg"}))
    r = await _say(client, device_headers, text="Hello", language="en-US")
    assert r.status_code == 200 and r.content == MP3
    assert json.loads(route.calls[0].request.content) == {"model": "tts-1", "input": "Hello", "voice": "alloy", "response_format": "mp3"}


@respx.mock
async def test_upstream_errors_are_explained(client, device_headers):
    await _setup(client)
    respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(429, json={
        "code": "Throttling.RateQuota", "message": "Requests rate limit exceeded"}))
    r = await _say(client, device_headers)
    assert r.status_code == 429
    err = r.json()["error"]
    assert err["kind"] == "busy" and err["retryable"] and "太忙" in err["message"]


async def test_too_long_and_empty_text(client, device_headers):
    await _setup(client)
    assert (await _say(client, device_headers, text="字" * 501)).status_code == 413
    assert (await _say(client, device_headers, text="   ")).status_code == 400


@respx.mock
async def test_protected_content_never_leaves(client, device_headers):
    """回答里有被网关还原回来的手机号、姓名……这一段不发给语音服务，员工端用本机语音念。"""
    await _setup(client)
    assert (await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"dlp_enabled": True}, "locks": {}})).status_code == 200
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"audio": {"url": "https://oss.example/a.wav"}}}))
    respx.get("https://oss.example/a.wav").mock(return_value=httpx.Response(200, content=WAV))

    r = await _say(client, device_headers, text="请联系张经理，电话 13812345678。")
    assert r.status_code == 422 and r.json()["error"]["kind"] == "protected"
    assert not route.called
    # 没有受保护信息的照常走线上
    assert (await _say(client, device_headers)).status_code == 200


@respx.mock
async def test_usage_is_counted(client, device_headers):
    await _setup(client)
    respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"audio": {"url": "https://oss.example/a.wav"}}}))
    respx.get("https://oss.example/a.wav").mock(return_value=httpx.Response(200, content=WAV))
    assert (await _say(client, device_headers)).status_code == 200
    from app import db
    from app.services import usage_store

    async with db.get_sessionmaker()() as s:
        device_id = (await s.execute(__import__("sqlalchemy").text("select id from devices limit 1"))).scalar()
        assert await usage_store.requests_today(s, device_id, "tts") == 1


async def _model_id(client):
    return (await client.get("/api/v1/admin/models", headers=ADMIN)).json()[-1]["id"]


@respx.mock
async def test_admin_test_button_really_synthesizes(client):
    """后台「测试」朗读模型：按员工端的路子真的念一句，不发对话请求（对话请求测 TTS 模型没有意义）。"""
    await _setup(client)
    chat = respx.post(f"{DS}/compatible-mode/v1/chat/completions").mock(return_value=httpx.Response(200, json={}))
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"audio": {"url": "https://oss.example/a.wav"}}}))
    respx.get("https://oss.example/a.wav").mock(return_value=httpx.Response(200, content=WAV))
    r = (await client.post(f"/api/v1/admin/models/{await _model_id(client)}/test", headers=ADMIN)).json()
    assert r["ok"] and r["kind"] == "tts" and r["languages"] == ["zh", "en"]
    assert r["mime"] == "audio/wav" and r["audio"]
    assert route.called and not chat.called


@respx.mock
async def test_admin_test_explains_why_employees_get_the_computer_voice(client):
    # cosyvoice 没有默认音色：员工端一直用电脑自带的声音，测试要直接说出来
    await _setup(client, model="cosyvoice-v2")
    r = (await client.post(f"/api/v1/admin/models/{await _model_id(client)}/test", headers=ADMIN)).json()
    assert not r["ok"] and "tts_voices" in r["error"]

    # 上游报错（比如没开通）：原话交给 IT
    await _setup(client, extra={"tts_voices": {"zh": "Cherry"}})
    respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(403, json={
        "code": "Model.AccessDenied", "message": "denied"}))
    r = (await client.post(f"/api/v1/admin/models/{await _model_id(client)}/test", headers=ADMIN)).json()
    assert not r["ok"] and "没有开通" in r["error"]
