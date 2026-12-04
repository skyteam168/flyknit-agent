"""
手机录音纪要（docs/meeting-minutes.md「手机录音」）：开关跟着绑定电脑的「录音纪要」、分段上传与拼接、
转写队列（上游换成假的）、电脑领走后服务端删录音、纪要回传手机、每天时长与电脑共用、鉴权隔离、
文件转写的上游请求格式（假的百炼 HTTP）。
"""

import io
import json
import time
import wave
from datetime import timedelta

import httpx
import pytest
from fastapi.testclient import TestClient

from app.config import get_settings
from app.main import app
from app.services import asr, mobile_hub
from app.services import mobile_meeting as mm
from conftest import ADMIN

DS = "https://dashscope.aliyuncs.com/compatible-mode/v1"


@pytest.fixture
def tc(tmp_path):
    get_settings().database_url = f"sqlite+aiosqlite:///{tmp_path / 'test.db'}"
    get_settings().data_dir = str(tmp_path / "data")
    mobile_hub.hub.__init__()
    with TestClient(app) as c:
        yield c


@pytest.fixture
def fake_asr(monkeypatch):
    calls = []

    async def fake(client, target, path, fmt, parameters=None, **_):
        with wave.open(path, "rb") as w:
            calls.append({"model": target.model, "language": target.language, "params": parameters,
                          "seconds": w.getnframes() // w.getframerate(), "fmt": fmt})
        return asr.LongResult(segments=[
            {"begin": 0, "end": 900, "text": "今天讨论排产。", "speaker": 0},
            {"begin": 1000, "end": 1900, "text": "下周一换线。", "speaker": 1},
        ], duration_seconds=2)

    monkeypatch.setattr(asr, "transcribe_long", fake)
    return calls


def _wav(seconds: float = 1.0, rate: int = 16000) -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(b"\x01\x00" * int(rate * seconds))
    return buf.getvalue()


def _pc(tc, name="PC-001") -> dict:
    r = tc.post("/api/v1/devices/register", json={"enrollment_key": "test-enroll", "machine_name": name, "user_name": "nguyen"})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['token']}"}


def _pair(tc, pc: dict, name="PDA-01", install_id="") -> dict:
    code = tc.post("/api/v1/client/mobile/pair-code", headers=pc).json()["code"]
    r = tc.post("/api/v1/mobile/pair", json={"code": code, "name": name, "install_id": install_id})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['token']}"}


def _setup(tc, on=True, minutes=None, extra=None):
    assert tc.put("/api/v1/admin/mobile", headers=ADMIN, json={"enabled": True}).status_code == 200
    p = tc.post("/api/v1/admin/providers", headers=ADMIN, json={"name": "百炼", "base_url": DS, "api_key": "sk-ds-123456"}).json()
    body = {"provider_id": p["id"], "name": "会议录音转写", "model": "paraformer-v2"}
    if extra:
        body["extra_body"] = extra
    m = tc.post("/api/v1/admin/models", headers=ADMIN, json=body).json()
    assert tc.put("/api/v1/admin/routes/asr_file", headers=ADMIN, json={"model_id": m["id"]}).status_code == 200
    values = {"meeting_minutes": on}
    if minutes:
        values["meeting_daily_minutes"] = minutes
    assert tc.put("/api/v1/admin/security", headers=ADMIN, json={"values": values, "locks": {}}).status_code == 200


def _upload(tc, phone, mid, index, data=None):
    return tc.post(f"/api/v1/mobile/meetings/{mid}/parts/{index}", headers=phone,
                  files={"audio": ("p.wav", data if data is not None else _wav(), "audio/wav")})


def _wait(tc, phone, mid, status, timeout=5.0):
    end = time.time() + timeout
    while time.time() < end:
        row = tc.get(f"/api/v1/mobile/meetings/{mid}", headers=phone).json()
        if row["status"] == status:
            return row
        time.sleep(0.05)
    raise AssertionError(f"等不到 {status}：{row}")


def _record(tc, phone, parts=2, title="周会", template="production"):
    r = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": title, "template": template, "language": "vi-VN"})
    assert r.status_code == 200, r.text
    mid = r.json()["id"]
    for i in range(parts):
        assert _upload(tc, phone, mid, i).status_code == 200
    r = tc.post(f"/api/v1/mobile/meetings/{mid}/finish", headers=phone, json={"parts": parts})
    assert r.status_code == 200, r.text
    return mid


def test_off_until_meeting_minutes_and_model(tc):
    pc = _pc(tc)
    assert tc.put("/api/v1/admin/mobile", headers=ADMIN, json={"enabled": True}).status_code == 200
    phone = _pair(tc, pc)
    st = tc.get("/api/v1/mobile/meetings/status", headers=phone).json()
    assert st["enabled"] is False and st["configured"] is False
    r = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": "x"})
    assert r.status_code == 400 and "录音纪要" in r.json()["detail"]
    # 开了录音纪要、没配文件转写模型：照样不能录
    tc.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"meeting_minutes": True}, "locks": {}})
    r = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": "x"})
    assert r.status_code == 400 and "录音文件转写" in r.json()["detail"]


def test_full_flow_phone_to_pc_and_back(tc, fake_asr):
    pc = _pc(tc)
    _setup(tc, extra={"file_parameters": {"diarization_enabled": True}})
    phone = _pair(tc, pc)
    st = tc.get("/api/v1/mobile/meetings/status", headers=phone).json()
    assert st["enabled"] and st["configured"] and st["left_seconds"] == 240 * 60

    mid = _record(tc, phone)
    row = _wait(tc, phone, mid, "ready")
    assert row["duration_seconds"] == 2 and row["title"] == "周会" and row["has_summary"] is False
    # 两段拼成一段交给上游；语言、模型参数带过去
    assert fake_asr == [{"model": "paraformer-v2", "language": "vi", "params": {"diarization_enabled": True},
                         "seconds": 2, "fmt": "wav"}]

    # 电脑的通道长轮询带着「有几场等领」
    poll = tc.get("/api/v1/client/channels/messages?wait=0", headers=pc).json()
    assert poll["meetings"] == 1
    items = tc.get("/api/v1/client/mobile-meetings", headers=pc).json()
    assert len(items) == 1 and items[0]["phone"] == "PDA-01" and items[0]["template"] == "production"
    assert items[0]["segments"][1] == {"begin": 1000, "end": 1900, "text": "下周一换线。", "speaker": 1}
    audio = tc.get(f"/api/v1/client/mobile-meetings/{mid}/audio", headers=pc)
    assert audio.status_code == 200
    with wave.open(io.BytesIO(audio.content), "rb") as w:
        assert w.getnframes() == 32000 and w.getframerate() == 16000

    # 纪要没领之前不能回传
    assert tc.put(f"/api/v1/client/mobile-meetings/{mid}/summary", headers=pc, json={"summary": "x"}).status_code == 409
    r = tc.post(f"/api/v1/client/mobile-meetings/{mid}/delivered", headers=pc, json={"local_id": "m_abc"})
    assert r.status_code == 200
    # 领走后服务端不留录音和转写
    assert not mm.folder(mid).exists()
    assert tc.get(f"/api/v1/client/mobile-meetings/{mid}/audio", headers=pc).status_code == 404
    assert tc.get("/api/v1/client/mobile-meetings", headers=pc).json() == []
    assert tc.get("/api/v1/client/channels/messages?wait=0", headers=pc).json()["meetings"] == 0

    r = tc.put(f"/api/v1/client/mobile-meetings/{mid}/summary", headers=pc, json={"summary": "## 要点\n- 下周一换线", "title": "排产周会"})
    assert r.status_code == 200
    row = tc.get(f"/api/v1/mobile/meetings/{mid}", headers=phone).json()
    assert row["status"] == "delivered" and row["summary"].startswith("## 要点") and row["title"] == "排产周会"
    assert tc.get("/api/v1/mobile/meetings", headers=phone).json()[0]["has_summary"] is True

    # 用量记在电脑上（秒数），和电脑上的实时转写共用每天的时长
    st = tc.get("/api/v1/mobile/meetings/status", headers=phone).json()
    assert st["used_seconds"] == 2
    assert tc.get("/api/v1/speech/meeting-status", headers=pc).json()["used_seconds"] == 2
    logs = tc.get("/api/v1/admin/audit?limit=50", headers=ADMIN).json()
    items = logs["items"] if isinstance(logs, dict) else logs
    tools = [x["tool_name"] for x in items]
    assert "meeting.mobile_upload" in tools and "meeting.transcribe_file" in tools
    # 审计里不记转写内容
    assert "排产" not in json.dumps(items, ensure_ascii=False)


def test_parts_are_checked_and_isolated(tc, fake_asr):
    pc = _pc(tc)
    _setup(tc)
    phone = _pair(tc, pc)
    other_pc = _pc(tc, "PC-002")
    other_phone = _pair(tc, other_pc, "PDA-02")
    mid = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": "a"}).json()["id"]
    assert _upload(tc, phone, mid, 0, b"not a wav").status_code == 400
    assert _upload(tc, other_phone, mid, 0).status_code == 404
    assert _upload(tc, phone, mid, mm.MAX_PARTS).status_code == 400
    assert _upload(tc, phone, mid, 1).status_code == 200
    # 第 1 段没传：交不了，补上以后能交
    r = tc.post(f"/api/v1/mobile/meetings/{mid}/finish", headers=phone, json={"parts": 2})
    assert r.status_code == 400 and "第 1 段" in r.json()["detail"]
    # 采样率不一致的段拼不了
    assert _upload(tc, phone, mid, 0, _wav(rate=8000)).status_code == 200
    r = tc.post(f"/api/v1/mobile/meetings/{mid}/finish", headers=phone, json={"parts": 2})
    assert r.status_code == 400 and "不一致" in r.json()["detail"]
    assert _upload(tc, phone, mid, 0).status_code == 200
    assert tc.post(f"/api/v1/mobile/meetings/{mid}/finish", headers=phone, json={"parts": 2}).status_code == 200
    assert _upload(tc, phone, mid, 0).status_code == 409
    _wait(tc, phone, mid, "ready")
    # 别的电脑看不到、下载不了、不能冒领
    assert tc.get("/api/v1/client/mobile-meetings", headers=other_pc).json() == []
    assert tc.get(f"/api/v1/client/mobile-meetings/{mid}/audio", headers=other_pc).status_code == 404
    assert tc.post(f"/api/v1/client/mobile-meetings/{mid}/delivered", headers=other_pc, json={"local_id": "x"}).status_code == 404
    assert tc.get(f"/api/v1/mobile/meetings/{mid}", headers=other_phone).status_code == 404
    assert tc.get("/api/v1/mobile/meetings", headers=other_phone).json() == []
    # 手机令牌不能当电脑令牌用
    assert tc.get("/api/v1/client/mobile-meetings", headers=phone).status_code == 401
    # 手机删自己的
    assert tc.delete(f"/api/v1/mobile/meetings/{mid}", headers=phone).status_code == 200
    assert not mm.folder(mid).exists()


def test_rescanning_keeps_the_phone_and_its_meetings(tc, fake_asr):
    """同一部手机重新扫码：沿用原来那一行，只换令牌，录过的会都还在；换一部手机绑同一台电脑也看得到。"""
    pc = _pc(tc)
    _setup(tc)
    phone = _pair(tc, pc, install_id="inst-aaaa")
    me = tc.get("/api/v1/mobile/me", headers=phone).json()
    mid = _record(tc, phone, parts=1)
    _wait(tc, phone, mid, "ready")

    again = _pair(tc, pc, name="PDA-01 新名字", install_id="inst-aaaa")
    assert tc.get("/api/v1/mobile/me", headers=again).json()["id"] == me["id"]
    # 旧令牌作废
    assert tc.get("/api/v1/mobile/me", headers=phone).status_code == 401
    assert [m["id"] for m in tc.get("/api/v1/mobile/meetings", headers=again).json()] == [mid]
    phones = tc.get("/api/v1/client/mobile", headers=pc).json()["phones"]
    assert [p["name"] for p in phones] == ["PDA-01 新名字"]

    # 老版本 App（不报安装编号）、另一部手机：新的一行，但会是按电脑算的，照样看得到
    other = _pair(tc, pc, name="PDA-02")
    assert tc.get("/api/v1/mobile/me", headers=other).json()["id"] != me["id"]
    assert [m["id"] for m in tc.get("/api/v1/mobile/meetings", headers=other).json()] == [mid]
    assert tc.get(f"/api/v1/mobile/meetings/{mid}", headers=other).status_code == 200
    # 别的电脑的手机即使碰巧报了同一个安装编号，也不会沿用这台电脑的那一行
    other_pc = _pc(tc, "PC-002")
    stranger = _pair(tc, other_pc, install_id="inst-aaaa")
    assert tc.get("/api/v1/mobile/meetings", headers=stranger).json() == []
    assert tc.get("/api/v1/mobile/me", headers=again).status_code == 200


def test_daily_limit_shared_with_pc(tc, fake_asr):
    pc = _pc(tc)
    _setup(tc, minutes=10)
    phone = _pair(tc, pc)
    from app import db
    from app.services import usage_store

    async def burn(seconds):
        async with db.get_sessionmaker()() as s:
            await usage_store.record_requests(s, 1, "asr_realtime", seconds)

    # 电脑上实时转写用掉 10 分钟差 1 秒：手机还能开始录，但 2 秒的录音转不了
    tc.portal.call(burn, 10 * 60 - 1)
    mid = _record(tc, phone)
    row = _wait(tc, phone, mid, "failed")
    assert "转写时长不够" in row["error"] and fake_asr == []
    # 录音还在：可以重试（额度还是不够，照样失败）
    assert tc.post(f"/api/v1/mobile/meetings/{mid}/retry", headers=phone).status_code == 200
    _wait(tc, phone, mid, "failed")
    # 用完了：开始录就拒绝
    tc.portal.call(burn, 1)
    r = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": "b"})
    assert r.status_code == 429


def test_upstream_failure_can_retry(tc, monkeypatch):
    pc = _pc(tc)
    _setup(tc)
    phone = _pair(tc, pc)
    state = {"n": 0}

    async def flaky(client, target, path, fmt, parameters=None, **_):
        state["n"] += 1
        if state["n"] == 1:
            raise asr.AsrError("语音服务繁忙", retryable=True)
        return asr.LongResult(segments=[{"begin": 0, "end": 500, "text": "好", "speaker": None}], duration_seconds=2)

    monkeypatch.setattr(asr, "transcribe_long", flaky)
    mid = _record(tc, phone)
    row = _wait(tc, phone, mid, "failed")
    assert row["error"] == "语音服务繁忙"
    assert tc.post(f"/api/v1/mobile/meetings/{mid}/retry", headers=phone).status_code == 200
    _wait(tc, phone, mid, "ready")
    # 转好了的不能再重试
    assert tc.post(f"/api/v1/mobile/meetings/{mid}/retry", headers=phone).status_code == 409


def test_cleanup_drops_abandoned_uploads(tc, fake_asr):
    pc = _pc(tc)
    _setup(tc)
    phone = _pair(tc, pc)
    mid = tc.post("/api/v1/mobile/meetings", headers=phone, json={"title": "a"}).json()["id"]
    assert _upload(tc, phone, mid, 0).status_code == 200
    from app import db
    from app.models import MobileMeeting

    async def age_and_clean():
        async with db.get_sessionmaker()() as s:
            row = await s.get(MobileMeeting, mid)
            row.updated_at = mm._now() - timedelta(days=2)
            await s.commit()
            return await mm.cleanup(s)

    assert tc.portal.call(age_and_clean) == 1
    row = tc.get(f"/api/v1/mobile/meetings/{mid}", headers=phone).json()
    assert row["status"] == "failed" and "没传完" in row["error"]
    assert not mm.folder(mid).exists()


# ---------------------------------------------------------------- 上游请求格式


@pytest.mark.asyncio
async def test_transcribe_long_request_and_parse(tmp_path):
    path = tmp_path / "a.wav"
    path.write_bytes(_wav(2))
    seen: dict = {}

    def handler(req: httpx.Request) -> httpx.Response:
        url = str(req.url)
        if "/api/v1/uploads" in url:
            return httpx.Response(200, json={"data": {"upload_host": "https://oss.example/up", "upload_dir": "dir",
                                                      "policy": "p", "signature": "s", "oss_access_key_id": "ak"}})
        if url.startswith("https://oss.example/up"):
            seen["uploaded"] = len(req.content)
            return httpx.Response(200)
        if url.endswith("/api/v1/services/audio/asr/transcription"):
            seen["submit"] = json.loads(req.content)
            seen["headers"] = dict(req.headers)
            return httpx.Response(200, json={"output": {"task_id": "t1"}})
        if url.endswith("/api/v1/tasks/t1"):
            seen["polls"] = seen.get("polls", 0) + 1
            if seen["polls"] == 1:
                return httpx.Response(200, json={"output": {"task_status": "RUNNING"}})
            return httpx.Response(200, json={"output": {"task_status": "SUCCEEDED", "results": [
                {"subtask_status": "SUCCEEDED", "transcription_url": "https://result.example/r.json"}]},
                "usage": {"duration": 2}})
        if url == "https://result.example/r.json":
            return httpx.Response(200, json={"properties": {"original_duration_in_milliseconds": 2000}, "transcripts": [
                {"channel_id": 0, "sentences": [
                    {"begin_time": 1200, "end_time": 1900, "text": "第二句", "speaker_id": 1},
                    {"begin_time": 0, "end_time": 1000, "text": "第一句", "speaker_id": 0},
                    {"begin_time": 1950, "end_time": 1990, "text": "  "},
                ]}]})
        return httpx.Response(404)

    target = asr.AsrTarget(model="paraformer-v2", base_url=DS, api_key="k", language="vi", vocabulary_id="vocab-1")
    async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
        out = await asr.transcribe_long(client, target, str(path), "wav", {"diarization_enabled": True},
                                        poll_interval=0.01)
    assert seen["uploaded"] > 64000
    # paraformer / fun-asr 的录音文件识别收 file_urls（数组），不是 file_url
    assert seen["submit"]["model"] == "paraformer-v2"
    assert list(seen["submit"]["input"]) == ["file_urls"]
    assert seen["submit"]["input"]["file_urls"][0].startswith("oss://dir/flyknit-")
    assert seen["submit"]["parameters"] == {"channel_id": [0], "language_hints": ["vi"], "vocabulary_id": "vocab-1",
                                            "diarization_enabled": True}
    assert seen["headers"]["x-dashscope-ossresourceresolve"] == "enable"
    assert [s["text"] for s in out.segments] == ["第一句", "第二句"]
    assert out.segments[0] == {"begin": 0, "end": 1000, "text": "第一句", "speaker": 0}
    assert out.duration_seconds == 2


def _qwen_handler(seen: dict, fail: str = ""):
    def handler(req: httpx.Request) -> httpx.Response:
        url = str(req.url)
        if "/api/v1/uploads" in url:
            return httpx.Response(200, json={"data": {"upload_host": "https://oss.example/up", "upload_dir": "dir",
                                                      "policy": "p", "signature": "s", "oss_access_key_id": "ak"}})
        if url.startswith("https://oss.example/up"):
            return httpx.Response(200)
        if url.endswith("/api/v1/services/audio/asr/transcription"):
            seen["submit"] = json.loads(req.content)
            if fail:
                return httpx.Response(400, json={"code": "InvalidParameter", "message": fail})
            return httpx.Response(200, json={"output": {"task_id": "t2"}})
        if url.endswith("/api/v1/tasks/t2"):
            return httpx.Response(200, json={"output": {"task_status": "SUCCEEDED",
                                                        "result": {"transcription_url": "https://result.example/q.json"}}})
        if url == "https://result.example/q.json":
            return httpx.Response(200, json={"transcripts": [{"sentences": [{"begin_time": 0, "end_time": 900, "text": "好"}]}]})
        return httpx.Response(404)
    return handler


@pytest.mark.asyncio
@pytest.mark.parametrize("configured", ["qwen3-asr-flash", "qwen3-asr-flash-filetrans"])
async def test_transcribe_long_uses_qwen_filetrans(tmp_path, configured):
    """后台配成只收短音频的 qwen3-asr-flash 时换成 qwen3-asr-flash-filetrans；千问文件转写收 file_url（单个）。"""
    path = tmp_path / "a.wav"
    path.write_bytes(_wav(1))
    seen: dict = {}
    target = asr.AsrTarget(model=configured, base_url=DS, api_key="k", language="zh")
    async with httpx.AsyncClient(transport=httpx.MockTransport(_qwen_handler(seen))) as client:
        out = await asr.transcribe_long(client, target, str(path), "wav", poll_interval=0.01)
    assert seen["submit"]["model"] == "qwen3-asr-flash-filetrans"
    assert list(seen["submit"]["input"]) == ["file_url"]
    assert seen["submit"]["input"]["file_url"].startswith("oss://")
    assert "language_hints" not in seen["submit"]["parameters"]
    assert [s["text"] for s in out.segments] == ["好"]


def test_long_model_only_swaps_short_qwen():
    assert asr.long_model("qwen3-asr-flash") == "qwen3-asr-flash-filetrans"
    assert asr.long_model("qwen3-asr-flash-2025-09-08") == "qwen3-asr-flash-filetrans"
    assert asr.long_model("qwen3-asr-flash-realtime") == "qwen3-asr-flash-realtime"
    assert asr.long_model("fun-asr") == "fun-asr"
    assert asr.long_model("paraformer-v2") == "paraformer-v2"


@pytest.mark.asyncio
async def test_transcribe_long_url_error_says_which_models(tmp_path):
    path = tmp_path / "a.wav"
    path.write_bytes(_wav(1))
    target = asr.AsrTarget(model="sensevoice-v1", base_url=DS, api_key="k")
    async with httpx.AsyncClient(transport=httpx.MockTransport(_qwen_handler({}, fail="url error, please check url!"))) as client:
        with pytest.raises(asr.AsrError) as e:
            await asr.transcribe_long(client, target, str(path), "wav", poll_interval=0.01)
    assert "paraformer-v2" in str(e.value) and "qwen3-asr-flash-filetrans" in str(e.value)


def test_parse_sentences_falls_back_to_text():
    out = asr.parse_sentences({"transcripts": [{"text": "整段文字"}]})
    assert out.segments == [{"begin": 0, "end": 0, "text": "整段文字", "speaker": None}]
