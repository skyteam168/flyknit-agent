"""
手机录音纪要（docs/meeting-minutes.md「手机录音」）。

车间开会不一定有电脑，用绑定的手机录：

  手机分段录 WAV（每段约 10 分钟，边录边传）
    → 服务端收齐后拼成一段 → 「录音文件转写」（asr_file 场景）按句转成文字
    → 绑定的电脑来领：下载录音和转写，在电脑上建一场会、出纪要（和电脑上录的会同一套）
    → 电脑把纪要回传，手机上能看

为什么转写放服务端：模型密钥只在服务端；一小时的录音只有文件转写收得下，实时识别要按真实时间送。
录音和转写只在这里中转：电脑领走后立刻删，没人领的 7 天后清掉；留下的只有标题、状态和纪要。
用量记在绑定的那台电脑上，和电脑上录音纪要共用每天的转写时长（安全中心 meeting_daily_minutes）。
"""

from __future__ import annotations

import asyncio
import json
import logging
import shutil
import wave
from datetime import datetime, timedelta, timezone
from pathlib import Path

import httpx
from sqlalchemy import func, select, update
from sqlalchemy.ext.asyncio import AsyncSession, async_sessionmaker

from ..config import get_settings
from ..models import AuditLog, Device, MobileMeeting
from . import asr, device_security, model_router, usage_store

log = logging.getLogger("flyknit.mobile_meeting")

SCENE = "asr_file"
#: 和电脑端 MeetingTemplates 一致；认不出的按 general
TEMPLATES = ("general", "production", "quality", "customer", "training", "interview")
LANGUAGES = ("zh-CN", "vi-VN", "en-US")
#: 一段最大：16kHz 单声道 16 位 10 分钟约 19 MB，留余量
PART_MAX_BYTES = 40 * 1024 * 1024
MAX_PARTS = 40
#: 一场最长 4 小时
MAX_SECONDS = 4 * 3600
#: 没传完的（手机中途断了）留 1 天；转好没人领的留 7 天
STALE_UPLOAD = timedelta(days=1)
KEEP_UNCLAIMED = timedelta(days=7)
TICK_SECONDS = 30

#: 转写队列的唤醒信号：在 run_forever 里按当前事件循环建（测试里每个用例一个循环）
_wake: asyncio.Event | None = None


class MeetingError(Exception):
    """能直接给员工看的中文原因。"""


def _now() -> datetime:
    return datetime.now(timezone.utc)


def _aware(t: datetime | None) -> datetime | None:
    return t.replace(tzinfo=timezone.utc) if t is not None and t.tzinfo is None else t


def root() -> Path:
    return Path(get_settings().data_dir) / "mobile_meetings"


def folder(meeting_id: int) -> Path:
    return root() / str(int(meeting_id))


def part_path(meeting_id: int, index: int) -> Path:
    return folder(meeting_id) / f"part-{int(index):03d}.wav"


def audio_path(meeting_id: int) -> Path:
    return folder(meeting_id) / "audio.wav"


def drop_files(meeting_id: int) -> None:
    shutil.rmtree(folder(meeting_id), ignore_errors=True)


def wake() -> None:
    if _wake is not None:
        _wake.set()


# ---------------------------------------------------------------- 开关与额度


def _setting(security: dict, key: str, default):
    item = security.get(key)
    value = item.get("value") if isinstance(item, dict) else item
    return default if value is None else value


async def build_target(session: AsyncSession) -> tuple[asr.AsrTarget, dict]:
    """「录音文件转写」场景配的模型，和 extra_body.file_parameters（并进上游请求的 parameters）。"""
    t = (await model_router.resolve(session, SCENE))[0]
    extra = t.extra_body or {}
    params = extra.get("file_parameters") if isinstance(extra.get("file_parameters"), dict) else {}
    target = asr.AsrTarget(
        model=t.upstream_model,
        base_url=t.url[: -len("/chat/completions")] if t.url.endswith("/chat/completions") else t.url,
        api_key=t.api_key,
        transport="filetrans",
        vocabulary_id=extra.get("asr_vocabulary_id") or None,
        display_name=t.display_name,
    )
    return target, dict(params)


async def used_seconds(session: AsyncSession, device_id: int) -> int:
    """今天电脑上实时转写 + 手机录音文件转写，一共用了多少秒（两个场景的「次数」都记秒数）。"""
    return (await usage_store.requests_today(session, device_id, "asr_realtime")
            + await usage_store.requests_today(session, device_id, SCENE))


async def state(session: AsyncSession, device: Device) -> dict:
    security = await device_security.effective_for(session, device)
    enabled = bool(_setting(security, "meeting_minutes", False))
    limit = int(_setting(security, "meeting_daily_minutes", 240))
    configured = True
    try:
        await build_target(session)
    except model_router.NoRouteError:
        configured = False
    used = await used_seconds(session, device.id)
    return {"enabled": enabled, "configured": configured, "daily_minutes": limit,
            "used_seconds": used, "left_seconds": max(0, limit * 60 - used),
            "max_minutes": MAX_SECONDS // 60}


async def ensure_allowed(session: AsyncSession, device: Device) -> dict:
    st = await state(session, device)
    if not st["enabled"]:
        raise MeetingError("管理员没有给这台电脑开「录音纪要」")
    if not st["configured"]:
        raise MeetingError("还没有配置「录音文件转写」模型，请联系 IT")
    return st


# ---------------------------------------------------------------- 上传与拼接


def clean_title(title: str) -> str:
    return " ".join((title or "").split())[:100]


def check_part(path: Path) -> tuple[int, int, int, int]:
    """检查一段录音是不是能拼的 WAV：返回 (声道, 位宽, 采样率, 帧数)。"""
    try:
        with wave.open(str(path), "rb") as w:
            params = (w.getnchannels(), w.getsampwidth(), w.getframerate(), w.getnframes())
    except (wave.Error, EOFError) as exc:
        raise MeetingError("录音不是有效的 WAV 文件") from exc
    channels, width, rate, _ = params
    if channels not in (1, 2) or width != 2 or not 8000 <= rate <= 48000:
        raise MeetingError("录音格式不对（要 16 位 PCM WAV）")
    return params


def join_parts(meeting_id: int, parts: int) -> tuple[int, int]:
    """按顺序把分段拼成 audio.wav（不整段读进内存）。返回 (秒数, 字节数)；拼完删掉分段。"""
    if parts <= 0:
        raise MeetingError("没有收到录音")
    first = None
    for i in range(parts):
        p = part_path(meeting_id, i)
        if not p.exists():
            raise MeetingError(f"第 {i + 1} 段录音没传上来")
        params = check_part(p)
        if first is None:
            first = params
        elif params[:3] != first[:3]:
            raise MeetingError("几段录音的格式不一致")
    assert first is not None
    out = audio_path(meeting_id)
    tmp = out.with_suffix(".tmp")
    frames = 0
    with wave.open(str(tmp), "wb") as dst:
        dst.setnchannels(first[0])
        dst.setsampwidth(first[1])
        dst.setframerate(first[2])
        for i in range(parts):
            with wave.open(str(part_path(meeting_id, i)), "rb") as src:
                while chunk := src.readframes(64 * 1024):
                    dst.writeframes(chunk)
                frames += src.getnframes()
    tmp.replace(out)
    for i in range(parts):
        part_path(meeting_id, i).unlink(missing_ok=True)
    return frames // first[2], out.stat().st_size


async def finish(session: AsyncSession, row: MobileMeeting, device: Device, parts: int) -> MobileMeeting:
    """手机说传完了：拼起来、查时长，排进转写队列。"""
    if row.status != "recording":
        raise MeetingError("这场会已经交过了")
    await ensure_allowed(session, device)
    seconds, size = await asyncio.to_thread(join_parts, row.id, parts)
    if seconds < 1:
        raise MeetingError("录音太短了")
    if seconds > MAX_SECONDS:
        drop_files(row.id)
        row.status, row.error = "failed", f"录音超过 {MAX_SECONDS // 3600} 小时，没法转写"
    else:
        row.status, row.error = "queued", ""
    row.parts, row.duration_seconds, row.size_bytes, row.updated_at = parts, seconds, size, _now()
    await session.commit()
    wake()
    return row


# ---------------------------------------------------------------- 转写


async def _audit(session: AsyncSession, device: Device | None, tool: str, args: dict, ok: bool, summary: str) -> None:
    session.add(AuditLog(
        device_id=device.id if device else None, machine_name=device.machine_name if device else "",
        user_name=device.user_name if device else "", tool_name=tool,
        arguments=json.dumps(args, ensure_ascii=False), scene=SCENE, risk="auto", decision="auto",
        status="ok" if ok else "error", summary=summary, actor="mobile",
    ))


async def transcribe_one(sessionmaker: async_sessionmaker, http: httpx.AsyncClient, meeting_id: int,
                         notify=None) -> None:
    """转写一场。notify(row) 在状态变了以后调用（推手机、叫电脑来领）。"""
    async with sessionmaker() as session:
        row = await session.get(MobileMeeting, meeting_id)
        if row is None or row.status != "queued":
            return
        device = await session.get(Device, row.device_id)
        if device is None:
            return
        try:
            st = await ensure_allowed(session, device)
            if row.duration_seconds > st["left_seconds"]:
                raise MeetingError(f"今天的转写时长不够（还剩 {st['left_seconds'] // 60} 分钟，这场录音 "
                                   f"{(row.duration_seconds + 59) // 60} 分钟），明天再在手机上点「重试」")
            target, params = await build_target(session)
        except (MeetingError, model_router.NoRouteError) as exc:
            row.status, row.error, row.updated_at = "failed", str(exc) or "还没有配置「录音文件转写」模型", _now()
            await session.commit()
            if notify:
                await notify(row)
            return
        # 文件转写不收现拼的热词，要用得在上游注册词表（模型配置 asr_vocabulary_id）
        target.language = asr_short(row.language)
        row.status, row.updated_at = "transcribing", _now()
        await session.commit()
        if notify:
            await notify(row)

    path = audio_path(meeting_id)
    error = ""
    result: asr.LongResult | None = None
    try:
        if not path.exists():
            raise asr.AsrError("录音文件找不到了，请在手机上重新录")
        result = await asr.transcribe_long(http, target, str(path), "wav", params)
    except asr.AsrError as exc:
        error = str(exc)
    except Exception:  # noqa: BLE001
        log.exception("手机录音转写出错 meeting=%s", meeting_id)
        error = "转写出错了，请稍后在手机上点「重试」"

    async with sessionmaker() as session:
        row = await session.get(MobileMeeting, meeting_id)
        if row is None:
            return
        device = await session.get(Device, row.device_id)
        if result is not None and not result.segments:
            error = "录音里没有识别出说话内容"
        if error or result is None:
            row.status, row.error = "failed", error[:500]
        else:
            row.status, row.error, row.segments = "ready", "", result.segments
            if device is not None:
                await usage_store.record_requests(session, device.id, SCENE, row.duration_seconds)
        row.updated_at = _now()
        await _audit(session, device, "meeting.transcribe_file",
                     {"meeting": row.id, "seconds": row.duration_seconds, "model": target.display_name},
                     not error, f"手机录音转写 {row.duration_seconds} 秒" + (f"：{error}" if error else ""))
        await session.commit()
        log.info("手机录音转写 meeting=%s device=%s 秒=%s 结果=%s", row.id, row.device_id, row.duration_seconds,
                 row.status)
        if notify:
            await notify(row)


def asr_short(language: str) -> str:
    return (language or "zh").split("-")[0].lower()


# ---------------------------------------------------------------- 电脑领走 / 回传


async def pending_count(session: AsyncSession, device_id: int) -> int:
    """有几场转好了等这台电脑领（通道长轮询里带上，电脑看到大于 0 就来领）。"""
    return int(await session.scalar(select(func.count()).select_from(MobileMeeting).where(
        MobileMeeting.device_id == device_id, MobileMeeting.status == "ready")) or 0)


def take_segments(row: MobileMeeting) -> list[dict]:
    return [s for s in (row.segments or []) if isinstance(s, dict)]


async def delivered(session: AsyncSession, row: MobileMeeting, local_id: str) -> None:
    """电脑存好了：删录音、清转写，只留标题、状态、纪要。"""
    row.status, row.local_id, row.segments, row.updated_at = "delivered", local_id[:64], [], _now()
    await session.commit()
    drop_files(row.id)


# ---------------------------------------------------------------- 后台循环


async def cleanup(session: AsyncSession) -> int:
    """传了一半丢下的、转好没人领的：删录音。返回清掉几场。"""
    now = _now()
    rows = (await session.scalars(select(MobileMeeting).where(
        MobileMeeting.status.in_(("recording", "ready", "failed", "queued"))))).all()
    n = 0
    for r in rows:
        age = now - (_aware(r.updated_at) or now)
        if r.status == "recording" and age > STALE_UPLOAD:
            r.error = "录音没传完（手机断开超过一天），已清理"
        elif r.status in ("ready", "queued") and age > KEEP_UNCLAIMED:
            r.error = "7 天没有电脑来领，录音已清理"
        elif r.status == "failed" and age > KEEP_UNCLAIMED and folder(r.id).exists():
            pass  # 失败的留着原因，只删录音
        else:
            continue
        drop_files(r.id)
        r.status, r.segments = "failed", []
        n += 1
    if n:
        await session.commit()
    return n


async def run_forever(sessionmaker: async_sessionmaker, http: httpx.AsyncClient, notify=None) -> None:
    """一次转一场：录音转写本来就慢，一起转只会互相拖，还容易被上游限流。"""
    global _wake
    _wake = asyncio.Event()
    async with sessionmaker() as session:
        # 上次没转完就重启了：放回队列
        await session.execute(update(MobileMeeting).where(MobileMeeting.status == "transcribing")
                              .values(status="queued"))
        await session.commit()
    event = _wake
    while True:
        event.clear()  # 先清再查队列：查完到等待之间来的唤醒不会丢
        try:
            async with sessionmaker() as session:
                await cleanup(session)
                next_id = await session.scalar(select(MobileMeeting.id).where(MobileMeeting.status == "queued")
                                               .order_by(MobileMeeting.updated_at).limit(1))
            if next_id is not None:
                await transcribe_one(sessionmaker, http, next_id, notify)
                continue
        except asyncio.CancelledError:
            raise
        except Exception:  # noqa: BLE001  一场出错不能让队列停掉
            log.warning("手机录音转写队列出错", exc_info=True)
        try:
            await asyncio.wait_for(event.wait(), TICK_SECONDS)
        except asyncio.TimeoutError:
            pass


def out(row: MobileMeeting) -> dict:
    """给手机看的。"""
    return {
        "id": row.id, "title": row.title, "template": row.template, "language": row.language,
        "status": row.status, "error": row.error, "duration_seconds": row.duration_seconds,
        "has_summary": bool(row.summary), "created_at": _aware(row.created_at),
        "updated_at": _aware(row.updated_at),
    }
