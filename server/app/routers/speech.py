"""语音转文字。客户端录好音直接把音频字节 POST 上来，由服务端去调上游。

放在服务端而不是客户端的理由：
  - 上游密钥不下发到每台工厂机；
  - 用量和配额沿用现有那套；
  - 热词（机台号、工序名）集中维护，改一次全厂生效。
"""

import asyncio
import json
import logging

from fastapi import APIRouter, Depends, File, Form, Request, UploadFile, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse, Response
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from sqlalchemy import select

from ..crypto import hash_token
from ..db import get_session, get_sessionmaker
from ..deps import require_device
from ..models import AuditLog, Device
from ..services import asr, asr_realtime, device_security, dlp, dlp_store, mobile_meeting, model_router, settings_store, tts, usage_store

log = logging.getLogger("flyknit.speech")
router = APIRouter(prefix="/api/v1", tags=["speech"])

# 客户端录的是 16kHz 单声道 WAV，别的格式也收，交给上游判断
ALLOWED_FORMATS = {"wav", "mp3", "m4a", "aac", "ogg", "opus", "flac", "amr", "webm"}


def _error(status: int, message: str, retryable: bool = False) -> JSONResponse:
    return JSONResponse({"error": {"message": message, "retryable": retryable}}, status_code=status)


async def build_target(session: AsyncSession) -> asr.AsrTarget:
    """从数据库里的模型配置拼出一个 ASR 上游。地址、模型名、密钥都不在代码里。"""
    targets = await model_router.resolve(session, "asr")
    t = targets[0]
    extra = t.extra_body or {}
    hotwords = extra.get("hotwords")
    if isinstance(hotwords, str):
        hotwords = [w for w in (p.strip() for p in hotwords.replace("，", ",").split(",")) if w]
    return asr.AsrTarget(
        model=t.upstream_model,
        # model_router 给的是 /chat/completions，这里要的是服务根地址
        base_url=t.url[: -len("/chat/completions")] if t.url.endswith("/chat/completions") else t.url,
        api_key=t.api_key,
        transport=str(extra.get("asr_transport") or "auto"),
        language=extra.get("asr_language") or None,
        vocabulary_id=extra.get("asr_vocabulary_id") or None,
        hotwords=list(hotwords or []),
        display_name=t.display_name,
    )


@router.post("/speech/transcribe")
async def transcribe(
    request: Request,
    audio: UploadFile = File(...),
    audio_format: str = Form("wav"),
    language: str = Form(""),
    device: Device = Depends(require_device),
    session: AsyncSession = Depends(get_session),
):
    fmt = (audio_format or "").lower().lstrip(".")
    if fmt not in ALLOWED_FORMATS:
        return _error(400, f"不支持的音频格式：{audio_format}")

    data = await audio.read()
    if not data:
        return _error(400, "没有收到录音内容")
    if len(data) > asr.MAX_AUDIO_BYTES:
        return _error(413, "录音太长了，请分段说")

    try:
        target = await build_target(session)
    except model_router.NoRouteError:
        return _error(503, "还没有配置语音识别模型，请联系 IT 在后台的「语音转文字」场景里指定一个")

    # 单次请求里的语言优先于全局配置（界面语言是越南语时就按越南语识别）
    if language:
        target.language = language
    # 后台维护的全厂热词表（机台号、工序名…），和模型配置里的合并
    shared = (await settings_store.get_value(session, "asr", {})).get("hotwords") or []
    if isinstance(shared, str):
        shared = [w for w in (p.strip() for p in shared.replace("，", ",").split(",")) if w]
    if shared:
        target.hotwords = list(dict.fromkeys([*target.hotwords, *shared]))

    try:
        result = await asr.transcribe(request.app.state.http, target, data, fmt)
    except asr.AsrError as exc:
        return _error(502, str(exc), exc.retryable)
    except Exception:  # noqa: BLE001
        log.exception("语音识别异常 device=%s", device.id)
        return _error(502, "语音识别出错了，请再说一次", True)

    # 语音按时长计费而不是 token，所以只记调用次数，不往 token 统计里灌数
    try:
        await usage_store.record_request(session, device.id, "asr")
    except Exception:  # noqa: BLE001
        log.warning("记录语音用量失败 device=%s", device.id, exc_info=True)

    log.info(
        "转写完成 device=%s 字节=%s 时长=%ss 通道=%s",
        device.id, len(data), result.duration_seconds, result.transport,
    )
    return {
        "text": result.text,
        "language": result.language,
        "duration_seconds": result.duration_seconds,
        "transport": result.transport,
        "model": target.display_name,
    }


# ---------- 文字转语音（朗读回答，docs/read-aloud.md） ----------


async def build_tts_target(session: AsyncSession) -> tts.TtsTarget:
    """「朗读」场景（tts）配的模型。音色、language_type、语速等写在模型配置的 extra_body 里。"""
    return tts_target_from((await model_router.resolve(session, "tts"))[0])


def tts_target_from(t) -> tts.TtsTarget:
    """网关的模型目标 → 朗读目标（后台「测试」朗读模型也用这个，和员工端走的完全一样）。"""
    extra = t.extra_body or {}

    def table(key: str) -> dict[str, str]:
        value = extra.get(key)
        return {str(k): str(v) for k, v in value.items() if v} if isinstance(value, dict) else {}

    return tts.TtsTarget(
        model=t.upstream_model,
        base_url=t.url.rsplit("/chat/completions", 1)[0],
        api_key=t.api_key,
        display_name=t.display_name,
        api=str(extra.get("tts_api") or "auto"),
        voices=table("tts_voices"),
        language_types=table("tts_language_types"),
        parameters=extra.get("tts_parameters") if isinstance(extra.get("tts_parameters"), dict) else None,
        extra_input=extra.get("tts_input") if isinstance(extra.get("tts_input"), dict) else None,
    )


def _tts_error(status: int, message: str, kind: str) -> JSONResponse:
    return JSONResponse({"error": {"message": message, "kind": kind, "retryable": kind == "busy"}}, status_code=status)


@router.get("/speech/tts-status")
async def tts_status(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端打开时问一次：配了就走线上朗读，没配就用电脑自带的语音（不用每段都试一次）。"""
    try:
        target = await build_tts_target(session)
    except model_router.NoRouteError:
        return {"enabled": False, "languages": []}
    langs = [lang for lang in ("zh", "en", "vi") if target.voice_for(lang)]
    return {"enabled": True, "model": target.display_name, "languages": langs}


class SynthesizeIn(BaseModel):
    text: str = Field(..., max_length=tts.MAX_TEXT * 2)
    language: str = Field("zh-CN", max_length=16)


@router.post("/speech/synthesize")
async def synthesize(
    body: SynthesizeIn,
    request: Request,
    device: Device = Depends(require_device),
    session: AsyncSession = Depends(get_session),
):
    try:
        target = await build_tts_target(session)
    except model_router.NoRouteError:
        return _tts_error(503, "还没有配置朗读模型，请联系 IT 在「模型路由」给「朗读」选一个模型", "not_configured")

    # 朗读的是 AI 的回答，里面可能有网关替员工还原回来的姓名、手机号、合约号……
    # 换成代号再念没有意义，所以有这类内容的这一段不发出去，员工端改用电脑自带的语音念（不出公司）
    policy = await dlp_store.policy_for(session, device)
    if policy.enabled:
        _masked, vault = dlp.protect_texts([body.text], policy)
        if vault.total:
            return _tts_error(422, "这段内容里有受保护的信息，改用电脑自带的语音朗读", "protected")

    try:
        audio = await tts.synthesize(request.app.state.http, target, body.text, body.language)
    except tts.TtsError as exc:
        return _tts_error(exc.status, exc.args[0], exc.kind)
    except Exception:  # noqa: BLE001
        log.exception("语音合成异常 device=%s", device.id)
        return _tts_error(502, "语音合成出错了，请再试一次", "busy")

    # 和语音识别一样只记次数（按字数计费，不往 token 统计里灌）
    try:
        await usage_store.record_request(session, device.id, "tts")
    except Exception:  # noqa: BLE001
        log.warning("记录朗读用量失败 device=%s", device.id, exc_info=True)
    log.info("朗读 device=%s 字数=%s 字节=%s 模型=%s", device.id, len(body.text), len(audio.data), target.display_name)
    return Response(content=audio.data, media_type=audio.mime, headers={"Cache-Control": "no-store"})


# ---------- 录音纪要：实时语音识别（docs/meeting-minutes.md） ----------


def _setting(security: dict, key: str, default):
    item = security.get(key)
    value = item.get("value") if isinstance(item, dict) else item
    return default if value is None else value


async def build_realtime_target(session: AsyncSession) -> asr_realtime.RealtimeTarget:
    """「实时语音识别」场景（asr_realtime）配的模型；热词沿用「语音转文字」页的全厂热词表。"""
    t = (await model_router.resolve(session, "asr_realtime"))[0]
    extra = t.extra_body or {}
    hotwords = extra.get("hotwords") or []
    if isinstance(hotwords, str):
        hotwords = [w for w in (p.strip() for p in hotwords.replace("，", ",").split(",")) if w]
    shared = (await settings_store.get_value(session, "asr", {})).get("hotwords") or []
    if isinstance(shared, str):
        shared = [w for w in (p.strip() for p in shared.replace("，", ",").split(",")) if w]
    return asr_realtime.RealtimeTarget(
        model=t.upstream_model,
        base_url=t.url.rsplit("/chat/completions", 1)[0],
        api_key=t.api_key,
        display_name=t.display_name,
        api=str(extra.get("realtime_api") or "auto"),
        vocabulary_id=extra.get("asr_vocabulary_id") or None,
        hotwords=list(dict.fromkeys([*hotwords, *shared])),
        parameters=extra.get("realtime_parameters") if isinstance(extra.get("realtime_parameters"), dict) else None,
    )


async def _meeting_state(session: AsyncSession, device: Device, switch: str = "meeting_minutes") -> dict:
    """录音纪要和语音对话共用：各自一个开关（switch），实时识别模型和每天的转写时长是同一份。"""
    security = await device_security.effective_for(session, device)
    enabled = bool(_setting(security, switch, False))
    limit = int(_setting(security, "meeting_daily_minutes", 240))
    configured = True
    try:
        await build_realtime_target(session)
    except model_router.NoRouteError:
        configured = False
    # 用量表里这个场景的「次数」记的是秒数（实时识别按时长计费）；手机录音的文件转写（asr_file）共用每天的时长
    used = await mobile_meeting.used_seconds(session, device.id)
    return {"enabled": enabled, "configured": configured, "daily_minutes": limit,
            "used_seconds": used, "left_seconds": max(0, limit * 60 - used)}


@router.get("/speech/voice-status")
async def voice_status(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端问：这台电脑能不能用语音对话（开关、实时识别模型、今天还能转写多久）。"""
    return await _meeting_state(session, device, "voice_chat")


@router.get("/speech/meeting-status")
async def meeting_status(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端问：这台电脑能不能用录音纪要、今天还能转写多久。"""
    return await _meeting_state(session, device)


async def _ws_device(ws: WebSocket) -> Device | None:
    auth = ws.headers.get("authorization") or ""
    token = auth[7:].strip() if auth.lower().startswith("bearer ") else ""
    if not token:
        return None
    async with get_sessionmaker()() as s:
        device = await s.scalar(select(Device).where(Device.token_hash == hash_token(token)))
        return None if device is None or device.disabled else device


@router.websocket("/speech/realtime")
async def realtime(ws: WebSocket):
    """
    录音纪要、语音对话（?purpose=voice）的实时转写。协议（员工端 ↔ 我们的服务端）：
    - 员工端先发 {"type":"start","language":"zh-CN"}，之后发二进制音频（16kHz 单声道 16 位 PCM，每块约 100 毫秒），
      说完发 {"type":"stop"}；
    - 服务端回 {"type":"ready"}、{"type":"partial"|"final","text","begin","end"}（毫秒，从这一段开始算）、
      {"type":"error","message","kind"}，最后 {"type":"closed","seconds"}。
    暂停 = 员工端发 stop 结束这一段；继续 = 再开一段（时间偏移员工端自己加）。
    """
    device = await _ws_device(ws)
    if device is None:
        await ws.close(code=4401)
        return
    await ws.accept()
    # 语音对话（docs/voice-chat.md）走同一条转写通道：开关看 voice_chat，时长和录音纪要共用
    voice = ws.query_params.get("purpose") == "voice"
    feature = "语音对话" if voice else "录音纪要"

    async def fail(message: str, kind: str) -> None:
        try:
            await ws.send_text(json.dumps({"type": "error", "message": message, "kind": kind}, ensure_ascii=False))
            await ws.close()
        except Exception:  # noqa: BLE001
            pass

    async with get_sessionmaker()() as s:
        device = await s.get(Device, device.id)
        state = await _meeting_state(s, device, "voice_chat" if voice else "meeting_minutes")
        if not state["enabled"]:
            await fail(f"{feature}还没有开放，请联系 IT 在安全中心打开", "disabled")
            return
        if not state["configured"]:
            await fail("还没有配置实时语音识别模型，请联系 IT 在「模型路由」给「实时语音识别」选一个模型", "not_configured")
            return
        if state["left_seconds"] <= 0:
            await fail(f"今天的录音转写时长用完了（每天 {state['daily_minutes']} 分钟），明天再来，或者联系 IT 调高", "quota_exceeded")
            return
        target = await build_realtime_target(s)

    try:
        first = json.loads(await asyncio.wait_for(ws.receive_text(), timeout=30))
    except (asyncio.TimeoutError, ValueError, WebSocketDisconnect, RuntimeError, KeyError):
        await fail("没有收到开始指令", "bad_request")
        return
    if first.get("type") != "start":
        await fail("没有收到开始指令", "bad_request")
        return

    upstream = asr_realtime.Upstream(target, str(first.get("language") or "zh-CN"))
    try:
        await upstream.start()
    except asr_realtime.RealtimeError as exc:
        await fail(exc.args[0], exc.kind)
        return

    budget = state["left_seconds"] * asr_realtime.BYTES_PER_SECOND
    sent = 0
    over_quota = False

    async def pump_in() -> None:
        nonlocal sent, over_quota
        try:
            while True:
                msg = await ws.receive()
                if msg.get("type") == "websocket.disconnect":
                    break
                if msg.get("bytes"):
                    data = msg["bytes"]
                    if sent + len(data) > budget:
                        over_quota = True
                        break
                    sent += len(data)
                    await upstream.send_audio(data)
                elif msg.get("text"):
                    try:
                        if json.loads(msg["text"]).get("type") == "stop":
                            break
                    except ValueError:
                        continue
        except (WebSocketDisconnect, RuntimeError):
            pass
        finally:
            await upstream.finish()

    async def pump_out() -> None:
        async for event in upstream.events():
            await ws.send_text(json.dumps(event, ensure_ascii=False))

    await ws.send_text(json.dumps({"type": "ready", "model": target.display_name}))
    reader = asyncio.create_task(pump_in())
    error: asr_realtime.RealtimeError | None = None
    try:
        await pump_out()
    except asr_realtime.RealtimeError as exc:
        error = exc
    except (WebSocketDisconnect, RuntimeError):
        pass
    finally:
        if not reader.done():
            reader.cancel()
            try:
                await reader
            except (asyncio.CancelledError, Exception):  # noqa: BLE001
                pass
        await upstream.close()

    seconds = sent // asr_realtime.BYTES_PER_SECOND
    async with get_sessionmaker()() as s:
        try:
            if seconds:
                await usage_store.record_requests(s, device.id, "asr_realtime", seconds)
            s.add(AuditLog(
                device_id=device.id, machine_name=device.machine_name, user_name=device.user_name,
                tool_name="voice.transcribe" if voice else "meeting.transcribe",
                arguments=json.dumps({"seconds": seconds, "model": target.display_name}),
                scene="asr_realtime", risk="auto", decision="auto", status="error" if error else "ok",
                summary=f"{feature}转写 {seconds} 秒" + (f"：{error.args[0]}" if error else ""),
            ))
            await s.commit()
        except Exception:  # noqa: BLE001
            log.warning("记录%s用量失败 device=%s", feature, device.id, exc_info=True)
    log.info("%s转写 device=%s 秒=%s 模型=%s 协议=%s", feature, device.id, seconds, target.display_name, upstream.protocol)

    try:
        if over_quota:
            await ws.send_text(json.dumps({"type": "error", "kind": "quota_exceeded",
                                           "message": f"今天的录音转写时长用完了（每天 {state['daily_minutes']} 分钟）"}, ensure_ascii=False))
        elif error:
            await ws.send_text(json.dumps({"type": "error", "message": error.args[0], "kind": error.kind}, ensure_ascii=False))
        await ws.send_text(json.dumps({"type": "closed", "seconds": seconds}))
        await ws.close()
    except Exception:  # noqa: BLE001
        pass
