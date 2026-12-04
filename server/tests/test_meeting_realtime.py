"""
录音纪要的实时转写中转（docs/meeting-minutes.md）：开关默认关、没配模型、设备鉴权、
两套上游协议（任务式 paraformer / fun-asr，会话式 qwen3-asr-flash-realtime）的请求和结果翻译、
每天时长上限、用量按秒记、审计。上游用假的 WebSocket，不连百炼。
"""

import asyncio
import base64
import json

import pytest
from fastapi.testclient import TestClient

from app.config import get_settings
from app.main import app
from app.services import asr_realtime
from conftest import ADMIN

DS = "https://dashscope.aliyuncs.com/compatible-mode/v1"


class FakeUpstream:
    """假的百炼 WebSocket：记下发来的东西，按协议回事件。"""

    def __init__(self, url: str, headers: dict, script):
        self.url, self.headers, self.script = url, headers, script
        self.sent: list = []
        self.inbox: asyncio.Queue = asyncio.Queue()
        self.closed = False

    async def send(self, data):
        self.sent.append(data)
        for reply in self.script(self, data):
            await self.inbox.put(reply)

    async def recv(self):
        item = await self.inbox.get()
        if item is None:
            raise ConnectionError("closed")
        return item

    async def close(self):
        self.closed = True
        await self.inbox.put(None)


def task_script(up, data):
    """任务式：run-task → task-started；每收一块音频回一个临时结果，第二块时定稿；finish-task → task-finished。"""
    if isinstance(data, bytes):
        n = sum(1 for x in up.sent if isinstance(x, bytes))
        done = n == 2
        yield json.dumps({"header": {"event": "result-generated"}, "payload": {"output": {"sentence": {
            "text": "今天开会" if not done else "今天开会讨论排产。", "begin_time": 0, "end_time": 1800 if done else None,
            "sentence_end": done, **({"speaker_id": 1} if done else {})}}}})
        return
    msg = json.loads(data)
    action = msg["header"]["action"]
    if action == "run-task":
        yield json.dumps({"header": {"event": "task-started", "task_id": msg["header"]["task_id"]}})
    elif action == "finish-task":
        yield json.dumps({"header": {"event": "task-finished"}})


def realtime_script(up, data):
    msg = json.loads(data)
    kind = msg["type"]
    if kind == "session.update":
        yield json.dumps({"type": "session.updated"})
    elif kind == "input_audio_buffer.append":
        n = sum(1 for x in up.sent if '"input_audio_buffer.append"' in x)
        if n == 1:
            yield json.dumps({"type": "input_audio_buffer.speech_started", "audio_start_ms": 120})
            yield json.dumps({"type": "conversation.item.input_audio_transcription.text", "text": "Xin chào", "stash": " mọi"})
        if n == 2:
            yield json.dumps({"type": "input_audio_buffer.speech_stopped", "audio_end_ms": 2100})
            yield json.dumps({"type": "conversation.item.input_audio_transcription.completed", "transcript": "Xin chào mọi người."})
    elif kind == "session.finish":
        yield json.dumps({"type": "session.finished"})


@pytest.fixture
def tc(tmp_path):
    get_settings().database_url = f"sqlite+aiosqlite:///{tmp_path / 'test.db'}"
    get_settings().data_dir = str(tmp_path / "data")
    with TestClient(app) as c:
        yield c


@pytest.fixture
def fake(monkeypatch):
    made: list[FakeUpstream] = []
    holder = {"script": task_script}

    async def connect(url, headers):
        up = FakeUpstream(url, headers, holder["script"])
        made.append(up)
        return up

    monkeypatch.setattr(asr_realtime, "CONNECT", connect)
    return made, holder


def _device(tc):
    r = tc.post("/api/v1/devices/register", json={"enrollment_key": "test-enroll", "machine_name": "PC-001", "user_name": "nguyen"})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['token']}"}


def _setup(tc, model="fun-asr-realtime", on=True, minutes=None, extra=None):
    p = tc.post("/api/v1/admin/providers", headers=ADMIN, json={"name": "百炼", "base_url": DS, "api_key": "sk-ds-123456"}).json()
    body = {"provider_id": p["id"], "name": "实时识别", "model": model}
    if extra:
        body["extra_body"] = extra
    m = tc.post("/api/v1/admin/models", headers=ADMIN, json=body).json()
    assert tc.put("/api/v1/admin/routes/asr_realtime", headers=ADMIN, json={"model_id": m["id"]}).status_code == 200
    values = {"meeting_minutes": on}
    if minutes:
        values["meeting_daily_minutes"] = minutes
    assert tc.put("/api/v1/admin/security", headers=ADMIN, json={"values": values, "locks": {}}).status_code == 200


PCM = b"\x01\x00" * 16000  # 1 秒


def _run(tc, headers, language="zh-CN", chunks=2):
    out = []
    with tc.websocket_connect("/api/v1/speech/realtime", headers=headers) as ws:
        ws.send_json({"type": "start", "language": language})
        out.append(ws.receive_json())
        if out[0]["type"] != "ready":
            return out
        for _ in range(chunks):
            ws.send_bytes(PCM)
        ws.send_json({"type": "stop"})
        while True:
            msg = ws.receive_json()
            out.append(msg)
            if msg["type"] == "closed":
                break
    return out


def test_disabled_and_not_configured(tc, fake):
    h = _device(tc)
    status = tc.get("/api/v1/speech/meeting-status", headers=h).json()
    assert status["enabled"] is False and status["configured"] is False
    with tc.websocket_connect("/api/v1/speech/realtime", headers=h) as ws:
        assert ws.receive_json()["kind"] == "disabled"
    assert tc.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"meeting_minutes": True}, "locks": {}}).status_code == 200
    with tc.websocket_connect("/api/v1/speech/realtime", headers=h) as ws:
        assert ws.receive_json()["kind"] == "not_configured"
    assert not fake[0]


def test_requires_device(tc, fake):
    from starlette.websockets import WebSocketDisconnect

    with pytest.raises(WebSocketDisconnect):
        with tc.websocket_connect("/api/v1/speech/realtime") as ws:
            ws.receive_json()


def test_task_protocol_relays_partial_and_final(tc, fake):
    made, _ = fake
    h = _device(tc)
    _setup(tc, extra={"asr_vocabulary_id": "vocab-1"})
    out = _run(tc, h)
    assert [m["type"] for m in out] == ["ready", "partial", "final", "closed"]
    assert out[1]["text"] == "今天开会"
    # 说话人编号透传（模型支持说话人分离时）
    assert out[2] == {"type": "final", "text": "今天开会讨论排产。", "begin": 0, "end": 1800, "speaker": 1}
    assert out[3]["seconds"] == 2

    up = made[0]
    assert up.url == "wss://dashscope.aliyuncs.com/api-ws/v1/inference"
    assert up.headers["Authorization"] == "Bearer sk-ds-123456"
    run = json.loads(up.sent[0])
    assert run["header"]["action"] == "run-task" and run["header"]["streaming"] == "duplex"
    assert run["payload"]["task_group"] == "audio" and run["payload"]["function"] == "recognition"
    assert run["payload"]["model"] == "fun-asr-realtime"
    assert run["payload"]["parameters"] == {"format": "pcm", "sample_rate": 16000, "language_hints": ["zh"], "vocabulary_id": "vocab-1"}
    assert sum(1 for x in up.sent if isinstance(x, bytes)) == 2
    assert json.loads(up.sent[-1])["header"]["action"] == "finish-task"

    status = tc.get("/api/v1/speech/meeting-status", headers=h).json()
    assert status["used_seconds"] == 2 and status["left_seconds"] == 240 * 60 - 2
    rows = tc.get("/api/v1/admin/audit", headers=ADMIN).json()
    assert any(r["tool_name"] == "meeting.transcribe" and r["status"] == "ok" for r in rows)


def test_realtime_protocol_for_qwen_asr(tc, fake):
    made, holder = fake
    holder["script"] = realtime_script
    h = _device(tc)
    _setup(tc, model="qwen3-asr-flash-realtime")
    out = _run(tc, h, language="vi-VN")
    assert [m["type"] for m in out] == ["ready", "partial", "final", "closed"]
    assert out[1]["text"] == "Xin chào mọi" and out[1]["begin"] == 120
    assert out[2] == {"type": "final", "text": "Xin chào mọi người.", "begin": 120, "end": 2100}

    up = made[0]
    assert up.url == "wss://dashscope.aliyuncs.com/api-ws/v1/realtime?model=qwen3-asr-flash-realtime"
    session = json.loads(up.sent[0])
    assert session["type"] == "session.update"
    assert session["session"]["input_audio_transcription"] == {"language": "vi"}
    assert session["session"]["turn_detection"]["type"] == "server_vad"
    append = json.loads(up.sent[1])
    assert append["type"] == "input_audio_buffer.append" and base64.b64decode(append["audio"]) == PCM
    assert json.loads(up.sent[-1])["type"] == "session.finish"


def test_daily_limit_stops_the_stream(tc, fake):
    h = _device(tc)
    _setup(tc, minutes=10)
    from app import db
    from app.services import usage_store

    async def burn():
        async with db.get_sessionmaker()() as s:
            await usage_store.record_requests(s, 1, "asr_realtime", 10 * 60 - 1)
            await s.commit()

    tc.portal.call(burn)
    out = _run(tc, h, chunks=3)
    kinds = [m["type"] for m in out]
    assert "error" in kinds and out[kinds.index("error")]["kind"] == "quota_exceeded"
    # 还剩 1 秒：第一块（1 秒）照常转写，第二块超了就停
    assert out[-1]["type"] == "closed" and out[-1]["seconds"] == 1
    # 用完了：再开直接拒
    with tc.websocket_connect("/api/v1/speech/realtime", headers=h) as ws:
        assert ws.receive_json()["kind"] == "quota_exceeded"


def test_upstream_error_is_explained(tc, fake):
    made, holder = fake

    def failing(up, data):
        if not isinstance(data, bytes) and json.loads(data)["header"]["action"] == "run-task":
            yield json.dumps({"header": {"event": "task-failed", "error_code": "InvalidApiKey", "error_message": "bad key"}})

    holder["script"] = failing
    h = _device(tc)
    _setup(tc)
    with tc.websocket_connect("/api/v1/speech/realtime", headers=h) as ws:
        ws.send_json({"type": "start", "language": "zh-CN"})
        msg = ws.receive_json()
    assert msg["type"] == "error" and "密钥不对" in msg["message"]


def test_protocol_choice_by_model_name():
    t = lambda m, api="auto": asr_realtime.RealtimeTarget(model=m, base_url=DS, api_key="k", api=api).protocol()  # noqa: E731
    assert t("paraformer-realtime-v2") == "task"
    assert t("fun-asr-realtime") == "task"
    assert t("gummy-realtime-v1") == "task"
    assert t("qwen3-asr-flash-realtime") == "realtime"
    assert t("qwen3-livetranslate-flash-realtime") == "realtime"
    assert t("paraformer-realtime-v2", api="realtime") == "realtime"
    assert asr_realtime.RealtimeTarget(model="x", base_url="http://asr.internal/v1", api_key="").ws_root == "ws://asr.internal"


def test_voice_chat_has_its_own_switch_and_shares_the_daily_minutes(tc, fake):
    """语音对话（docs/voice-chat.md）走同一条转写通道：开关看 voice_chat（默认关），时长和录音纪要共用，审计分开记。"""
    made, _ = fake
    h = _device(tc)
    _setup(tc, minutes=10)  # 只开了录音纪要
    assert tc.get("/api/v1/speech/voice-status", headers=h).json()["enabled"] is False
    with tc.websocket_connect("/api/v1/speech/realtime?purpose=voice", headers=h) as ws:
        msg = ws.receive_json()
        assert msg["kind"] == "disabled" and "语音对话" in msg["message"]
    assert not made

    assert tc.put("/api/v1/admin/security", headers=ADMIN,
                  json={"values": {"voice_chat": True, "meeting_minutes": False, "meeting_daily_minutes": 10}, "locks": {}}).status_code == 200
    status = tc.get("/api/v1/speech/voice-status", headers=h).json()
    assert status["enabled"] is True and status["configured"] is True and status["left_seconds"] == 600
    # 录音纪要关了，语音对话不受影响；反过来也一样
    with tc.websocket_connect("/api/v1/speech/realtime", headers=h) as ws:
        assert ws.receive_json()["kind"] == "disabled"

    out = []
    with tc.websocket_connect("/api/v1/speech/realtime?purpose=voice", headers=h) as ws:
        ws.send_json({"type": "start", "language": "zh-CN"})
        out.append(ws.receive_json())
        ws.send_bytes(PCM)
        ws.send_bytes(PCM)
        ws.send_json({"type": "stop"})
        while out[-1]["type"] != "closed":
            out.append(ws.receive_json())
    assert [m["type"] for m in out] == ["ready", "partial", "final", "closed"]
    # 用的时长记在同一份里
    assert tc.get("/api/v1/speech/meeting-status", headers=h).json()["used_seconds"] == 2
    assert tc.get("/api/v1/speech/voice-status", headers=h).json()["left_seconds"] == 598
    items = tc.get("/api/v1/admin/audit", headers=ADMIN).json()
    assert any(x["tool_name"] == "voice.transcribe" and x["status"] == "ok" for x in items), [(x["tool_name"], x["summary"]) for x in items]
