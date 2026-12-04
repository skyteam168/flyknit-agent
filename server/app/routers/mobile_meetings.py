"""
手机录音纪要的接口（流程见 services/mobile_meeting.py、docs/meeting-minutes.md「手机录音」）。

  /api/v1/mobile/meetings…          手机：能不能录、建一场、分段上传、传完、列表、看纪要、重试、删
  /api/v1/client/mobile-meetings…   绑定的电脑：领转好的会、下载录音、回报已存好、回传纪要
"""

from __future__ import annotations

import logging

from fastapi import APIRouter, Depends, File, HTTPException, Request, UploadFile
from fastapi.responses import FileResponse
from pydantic import BaseModel, Field
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from .. import db
from ..db import get_session
from ..deps import require_device
from ..models import AuditLog, Device, MobileDevice, MobileMeeting
from ..services import mobile_meeting as mm
from ..services.channel_hub import hub as channels
from ..services.mobile_hub import hub as phones
from .mobile import _computer_online, require_mobile

log = logging.getLogger("flyknit.mobile_meetings")

router = APIRouter(prefix="/api/v1/mobile/meetings", tags=["mobile"])
client_router = APIRouter(prefix="/api/v1/client/mobile-meetings", tags=["mobile"])

#: 纪要最长（Markdown 字符数）
MAX_SUMMARY = 100_000


async def notify(row: MobileMeeting) -> None:
    """状态变了：推给绑这台电脑的手机；转好了叫电脑来领（电脑的通道长轮询会被唤醒）。"""
    try:
        async with db.get_sessionmaker()() as session:
            ids = (await session.scalars(select(MobileDevice.id).where(MobileDevice.device_id == row.device_id))).all()
        event = {"type": "meeting.changed", "meeting": _json(mm.out(row))}
        for mid in set(ids) | {row.mobile_id}:
            await phones.send(mid, event)
    except Exception:  # noqa: BLE001  手机没连着不要紧，打开 App 时会重新拉列表
        log.debug("推手机失败 meeting=%s", row.id, exc_info=True)
    if row.status == "ready":
        channels.notify(row.device_id)


def _json(d: dict) -> dict:
    return {k: (v.isoformat() if hasattr(v, "isoformat") else v) for k, v in d.items()}


def _bad(exc: mm.MeetingError) -> HTTPException:
    return HTTPException(400, str(exc))


async def _mine(session: AsyncSession, meeting_id: int, mobile: MobileDevice) -> MobileMeeting:
    """
    手机能看、能管的会：按绑定的电脑算，不按是哪部手机录的。
    手机没有自己的身份（继承那台电脑那位员工），以前换了手机或重新扫码后旧的会就看不到了。
    """
    row = await session.get(MobileMeeting, meeting_id)
    if row is None or row.device_id != mobile.device_id:
        raise HTTPException(404, "没有这场会")
    return row


# =====================================================================
# 手机
# =====================================================================


@router.get("/status")
async def meeting_status(ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                         session: AsyncSession = Depends(get_session)):
    """能不能录（看绑定电脑的安全设置）、今天还能转写多久、电脑在不在。"""
    _, device = ctx
    st = await mm.state(session, device)
    return {**st, "computer_online": _computer_online(device)}


class CreateIn(BaseModel):
    title: str = Field(default="", max_length=200)
    template: str = Field(default="general", max_length=20)
    language: str = Field(default="zh-CN", max_length=10)


@router.post("")
async def create_meeting(data: CreateIn, ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                         session: AsyncSession = Depends(get_session)):
    """开始录：先建一场，之后每录满一段传一段。"""
    mobile, device = ctx
    try:
        st = await mm.ensure_allowed(session, device)
    except mm.MeetingError as exc:
        raise _bad(exc) from exc
    if st["left_seconds"] <= 0:
        raise HTTPException(429, f"今天的录音转写时长用完了（每天 {st['daily_minutes']} 分钟）")
    row = MobileMeeting(
        mobile_id=mobile.id, device_id=device.id, title=mm.clean_title(data.title),
        template=data.template if data.template in mm.TEMPLATES else "general",
        language=data.language if data.language in mm.LANGUAGES else "zh-CN",
    )
    session.add(row)
    await session.commit()
    return _json(mm.out(row))


@router.post("/{meeting_id}/parts/{index}")
async def upload_part(meeting_id: int, index: int, request: Request, audio: UploadFile = File(...),
                      ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                      session: AsyncSession = Depends(get_session)):
    """传一段（WAV）。同一段重传会覆盖，网络断了可以放心重试。"""
    mobile, _ = ctx
    row = await _mine(session, meeting_id, mobile)
    if row.status != "recording":
        raise HTTPException(409, "这场会已经交过了")
    if not 0 <= index < mm.MAX_PARTS:
        raise HTTPException(400, "录音分段太多了")
    path = mm.part_path(row.id, index)
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".upload")
    size = 0
    try:
        with tmp.open("wb") as fh:
            while chunk := await audio.read(1024 * 1024):
                size += len(chunk)
                if size > mm.PART_MAX_BYTES:
                    raise HTTPException(413, "这一段录音太大了")
                fh.write(chunk)
        if size == 0:
            raise HTTPException(400, "没有收到录音内容")
        try:
            mm.check_part(tmp)
        except mm.MeetingError as exc:
            raise _bad(exc) from exc
        tmp.replace(path)
    finally:
        tmp.unlink(missing_ok=True)
    row.parts = max(row.parts, index + 1)
    row.updated_at = mm._now()
    await session.commit()
    return {"ok": True, "index": index, "size": size}


class FinishIn(BaseModel):
    parts: int = Field(ge=1, le=mm.MAX_PARTS)
    title: str | None = Field(default=None, max_length=200)


@router.post("/{meeting_id}/finish")
async def finish_meeting(meeting_id: int, data: FinishIn, ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                         session: AsyncSession = Depends(get_session)):
    mobile, device = ctx
    row = await _mine(session, meeting_id, mobile)
    if data.title is not None and data.title.strip():
        row.title = mm.clean_title(data.title)
    try:
        await mm.finish(session, row, device, data.parts)
    except mm.MeetingError as exc:
        raise _bad(exc) from exc
    session.add(AuditLog(
        device_id=device.id, machine_name=device.machine_name, user_name=device.user_name,
        tool_name="meeting.mobile_upload", arguments=f'{{"meeting": {row.id}, "seconds": {row.duration_seconds}}}',
        scene=mm.SCENE, risk="auto", decision="auto", status="ok", actor="mobile",
        summary=f"手机录音上传 {row.duration_seconds} 秒",
    ))
    await session.commit()
    return _json(mm.out(row))


@router.get("")
async def list_meetings(ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                        session: AsyncSession = Depends(get_session)):
    mobile, _ = ctx
    rows = (await session.scalars(select(MobileMeeting).where(MobileMeeting.device_id == mobile.device_id)
                                  .order_by(MobileMeeting.id.desc()).limit(50))).all()
    return [_json(mm.out(r)) for r in rows]


@router.get("/{meeting_id}")
async def get_meeting(meeting_id: int, ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                      session: AsyncSession = Depends(get_session)):
    mobile, _ = ctx
    row = await _mine(session, meeting_id, mobile)
    return {**_json(mm.out(row)), "summary": row.summary}


@router.post("/{meeting_id}/retry")
async def retry_meeting(meeting_id: int, ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                        session: AsyncSession = Depends(get_session)):
    """转写失败（额度不够、上游出错）：录音还在就重新排队。"""
    mobile, device = ctx
    row = await _mine(session, meeting_id, mobile)
    if row.status != "failed" or not mm.audio_path(row.id).exists():
        raise HTTPException(409, "这场会不能重试（录音已经不在了，请重新录）")
    try:
        await mm.ensure_allowed(session, device)
    except mm.MeetingError as exc:
        raise _bad(exc) from exc
    row.status, row.error, row.updated_at = "queued", "", mm._now()
    await session.commit()
    mm.wake()
    return _json(mm.out(row))


@router.delete("/{meeting_id}")
async def delete_meeting(meeting_id: int, ctx: tuple[MobileDevice, Device] = Depends(require_mobile),
                         session: AsyncSession = Depends(get_session)):
    """删服务端这份（录音、转写、纪要）。电脑已经领走的那份不受影响。转写中不能删。"""
    mobile, _ = ctx
    row = await _mine(session, meeting_id, mobile)
    if row.status == "transcribing":
        raise HTTPException(409, "正在转写，等转完再删")
    mm.drop_files(row.id)
    await session.delete(row)
    await session.commit()
    return {"ok": True}


# =====================================================================
# 绑定的电脑
# =====================================================================


async def _device_row(session: AsyncSession, meeting_id: int, device: Device) -> MobileMeeting:
    row = await session.get(MobileMeeting, meeting_id)
    if row is None or row.device_id != device.id:
        raise HTTPException(404, "没有这场会")
    return row


@client_router.get("")
async def pending_meetings(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """转好了、等这台电脑领的会（带转写）。"""
    rows = (await session.scalars(select(MobileMeeting).where(
        MobileMeeting.device_id == device.id, MobileMeeting.status == "ready").order_by(MobileMeeting.id))).all()
    out = []
    for r in rows:
        phone = await session.get(MobileDevice, r.mobile_id)
        out.append({**_json(mm.out(r)), "phone": phone.name if phone else "", "segments": mm.take_segments(r)})
    return out


@client_router.get("/{meeting_id}/audio")
async def meeting_audio(meeting_id: int, device: Device = Depends(require_device),
                        session: AsyncSession = Depends(get_session)):
    row = await _device_row(session, meeting_id, device)
    path = mm.audio_path(row.id)
    if row.status != "ready" or not path.exists():
        raise HTTPException(404, "录音不在了")
    return FileResponse(path, media_type="audio/wav", filename=f"meeting-{row.id}.wav")


class DeliveredIn(BaseModel):
    local_id: str = Field(min_length=1, max_length=64)


@client_router.post("/{meeting_id}/delivered")
async def meeting_delivered(meeting_id: int, data: DeliveredIn, device: Device = Depends(require_device),
                            session: AsyncSession = Depends(get_session)):
    """电脑存好了录音和转写：服务端这份删掉。"""
    row = await _device_row(session, meeting_id, device)
    if row.status == "delivered":
        return {"ok": True}
    if row.status != "ready":
        raise HTTPException(409, "这场会还没转写好")
    await mm.delivered(session, row, data.local_id)
    await notify(row)
    return {"ok": True}


class SummaryIn(BaseModel):
    summary: str = Field(default="", max_length=MAX_SUMMARY)
    title: str | None = Field(default=None, max_length=200)


@client_router.put("/{meeting_id}/summary")
async def meeting_summary(meeting_id: int, data: SummaryIn, device: Device = Depends(require_device),
                          session: AsyncSession = Depends(get_session)):
    """电脑整理好（或员工改过）的纪要，回传给手机看。"""
    row = await _device_row(session, meeting_id, device)
    if row.status != "delivered":
        raise HTTPException(409, "这场会电脑还没领")
    row.summary = data.summary
    if data.title is not None and data.title.strip():
        row.title = mm.clean_title(data.title)
    row.updated_at = mm._now()
    await session.commit()
    await notify(row)
    return {"ok": True}
