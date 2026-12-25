"""
跨电脑同步（docs/roaming.md）。

员工端：/api/v1/client/roaming —— 拉这个人的个人资产、传一项、删一项。开关关着或没认出是谁时 enabled=false，写接口 403。
后台：/api/v1/admin/roaming —— 看一台电脑和哪些电脑算同一个人、手动关联 / 解除 / 恢复自动认人。
"""

from __future__ import annotations

import logging
from datetime import datetime

from fastapi import APIRouter, Depends, HTTPException, Request, Response, status
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_device
from ..models import Device
from ..services import config_events, roaming_chat_service, roaming_file_service, roaming_service
from ..services.roaming_chat_service import ChatConflict
from ..services.roaming_service import RoamingError

log = logging.getLogger("flyknit.roaming")

client_router = APIRouter(prefix="/api/v1/client/roaming", tags=["roaming"])
admin_router = APIRouter(prefix="/api/v1/admin/roaming", tags=["roaming"], dependencies=[Depends(require_admin)])


class RoamingDeviceOut(BaseModel):
    id: int
    machine_name: str
    user_name: str
    last_seen: datetime | None = None


class RoamingAssetOut(BaseModel):
    kind: str
    name: str
    data: str = ""
    digest: str = ""
    deleted: bool = False
    updated_at: datetime | None = None


class RoamingStateOut(BaseModel):
    enabled: bool
    #: 这台电脑能不能同步长期记忆（roaming_memory 也开着）；false 时 items 里没有记忆
    memory: bool = False
    #: 这台电脑能不能同步对话记录（roaming_chats 也开着），对话走 /chats
    chats: bool = False
    #: 这台电脑能不能同步模板（roaming_templates 也开着）；false 时 items 里没有模板
    templates: bool = False
    #: 同一个人的其它电脑（也打开了同步的）
    devices: list[RoamingDeviceOut] = []
    items: list[RoamingAssetOut] = []


class RoamingAssetIn(BaseModel):
    kind: str = Field(max_length=20)
    name: str = Field(max_length=100)
    data: str = Field(default="", max_length=roaming_service.MAX_DATA * 2)


def _dev(d: Device) -> RoamingDeviceOut:
    return RoamingDeviceOut(id=d.id, machine_name=d.machine_name, user_name=d.user_name, last_seen=d.last_seen)


async def _person(session: AsyncSession, device: Device) -> str:
    person = await roaming_service.person_of(session, device)
    if not person:
        raise HTTPException(status.HTTP_403_FORBIDDEN, "这台电脑没有打开跨电脑同步")
    return person


class ChatIndexItem(BaseModel):
    id: str
    digest: str = ""
    deleted: bool = False
    updated_at: datetime | None = None


class ChatIndexOut(BaseModel):
    enabled: bool
    items: list[ChatIndexItem] = []


class ChatOut(BaseModel):
    id: str
    data: str = ""
    digest: str = ""
    deleted: bool = False


class ChatIn(BaseModel):
    data: str = Field(max_length=roaming_chat_service.MAX_CHAT_BYTES * 2)
    #: 员工端上次同步时服务端那份的摘要；新对话 / 墓碑上重建为空
    base: str = Field(default="", max_length=64)


async def _chat_person(session: AsyncSession, device: Device) -> str:
    person = await roaming_service.person_of(session, device)
    if not person or not await roaming_chat_service.enabled(session, device):
        raise HTTPException(status.HTTP_403_FORBIDDEN, "这台电脑没有打开同步对话记录")
    return person


# ---------- 员工端 ----------
@client_router.get("", response_model=RoamingStateOut)
async def state(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await roaming_service.person_of(session, device)
    if not person:
        return RoamingStateOut(enabled=False)
    others = (await roaming_service.same_person(session, device))[1:]
    items = await roaming_service.list_assets(session, person)
    memory = await roaming_service.memory_enabled(session, device)
    if not memory:
        items = [r for r in items if r.kind != roaming_service.MEMORY]
    templates = await roaming_file_service.enabled(session, device)
    if not templates:
        items = [r for r in items if r.kind != roaming_service.TEMPLATE]
    return RoamingStateOut(
        enabled=True, memory=memory, chats=await roaming_chat_service.enabled(session, device), templates=templates,
        devices=[_dev(d) for d in others],
        items=[RoamingAssetOut(**roaming_service.asset_out(r)) for r in items],
    )


@client_router.put("/items", response_model=RoamingAssetOut)
async def put_item(data: RoamingAssetIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _person(session, device)
    try:
        row = await roaming_service.put_asset(session, device, person, data.kind, data.name.strip(), data.data)
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    return RoamingAssetOut(**roaming_service.asset_out(row))


@client_router.delete("/items/{kind}/{name}", status_code=204)
async def delete_item(kind: str, name: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _person(session, device)
    try:
        await roaming_service.delete_asset(session, device, person, kind, name)
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc


# ---------- 模板文件（第四期） ----------
async def _template_person(session: AsyncSession, device: Device) -> str:
    person = await roaming_service.person_of(session, device)
    if not person or not await roaming_file_service.enabled(session, device):
        raise HTTPException(status.HTTP_403_FORBIDDEN, "这台电脑没有打开同步模板")
    return person


@client_router.put("/files/{sha256}", status_code=204)
async def put_file(sha256: str, request: Request, device: Device = Depends(require_device),
                   session: AsyncSession = Depends(get_session)):
    """传一个模板文件（请求体就是文件内容）。先传文件，再写模板那一项。"""
    person = await _template_person(session, device)
    limit = roaming_file_service.MAX_FILE_BYTES
    if int(request.headers.get("content-length") or 0) > limit:
        raise HTTPException(status.HTTP_413_CONTENT_TOO_LARGE, f"文件超过 {limit // 1024 // 1024}MB，不同步")
    chunks: list[bytes] = []
    size = 0
    async for chunk in request.stream():
        size += len(chunk)
        if size > limit:
            raise HTTPException(status.HTTP_413_CONTENT_TOO_LARGE, f"文件超过 {limit // 1024 // 1024}MB，不同步")
        chunks.append(chunk)
    try:
        await roaming_file_service.put_file(session, device, person, sha256.lower(), b"".join(chunks))
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    return Response(status_code=204)


@client_router.head("/files/{sha256}")
async def has_file(sha256: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """服务器上有没有这个文件（员工端只改了模板名字时不用再传一遍文件）。"""
    person = await _template_person(session, device)
    try:
        row = await roaming_file_service.find(session, person, sha256.lower())
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    if row is None or not roaming_file_service.has_blob(row):
        raise HTTPException(status.HTTP_404_NOT_FOUND, "服务器上没有这个文件")
    return Response(status_code=200)


@client_router.get("/files/{sha256}")
async def get_file(sha256: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _template_person(session, device)
    try:
        content = await roaming_file_service.read_file(session, person, sha256.lower())
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    if content is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "服务器上没有这个文件")
    return Response(content=content, media_type="application/octet-stream")


# ---------- 后台 ----------
class PersonOut(BaseModel):
    person_key: str
    manual: bool
    #: 自动认人的依据（域账号）；本机账号为空
    auto_key: str
    devices: list[RoamingDeviceOut]


class LinkIn(BaseModel):
    other_id: int


async def _device(session: AsyncSession, device_id: int) -> Device:
    d = await session.get(Device, device_id)
    if d is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "设备不存在")
    return d


async def _person_out(session: AsyncSession, d: Device) -> PersonOut:
    group = await roaming_service.group(session, d)
    return PersonOut(person_key=d.person_key, manual=d.person_manual, auto_key=roaming_service.auto_key(d),
                     devices=[_dev(x) for x in group[1:]])


@admin_router.get("/devices/{device_id}", response_model=PersonOut)
async def person(device_id: int, session: AsyncSession = Depends(get_session)):
    return await _person_out(session, await _device(session, device_id))


@admin_router.post("/devices/{device_id}/link", response_model=PersonOut)
async def link(device_id: int, data: LinkIn, session: AsyncSession = Depends(get_session)):
    a = await _device(session, device_id)
    b = await _device(session, data.other_id)
    try:
        await roaming_service.link(session, a, b)
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    await session.commit()
    config_events.bump()
    return await _person_out(session, a)


@admin_router.post("/devices/{device_id}/unlink", response_model=PersonOut)
async def unlink(device_id: int, session: AsyncSession = Depends(get_session)):
    d = await _device(session, device_id)
    await roaming_service.unlink(session, d)
    await session.commit()
    config_events.bump()
    return await _person_out(session, d)


@admin_router.post("/devices/{device_id}/auto", response_model=PersonOut)
async def auto(device_id: int, session: AsyncSession = Depends(get_session)):
    d = await _device(session, device_id)
    roaming_service.reset(d)
    await session.commit()
    config_events.bump()
    return await _person_out(session, d)


# ---------- 员工端：对话记录（第三期） ----------
@client_router.get("/chats", response_model=ChatIndexOut)
async def chat_index(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await roaming_service.person_of(session, device)
    if not person or not await roaming_chat_service.enabled(session, device):
        return ChatIndexOut(enabled=False)
    rows = await roaming_chat_service.index(session, person)
    return ChatIndexOut(enabled=True, items=[ChatIndexItem(**roaming_chat_service.index_out(r)) for r in rows])


@client_router.get("/chats/{chat_id}", response_model=ChatOut)
async def chat_get(chat_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _chat_person(session, device)
    try:
        found = await roaming_chat_service.get(session, person, chat_id)
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    if found is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个对话")
    row, data = found
    return ChatOut(id=row.chat_id, data=data, digest=row.digest, deleted=row.deleted)


@client_router.put("/chats/{chat_id}", response_model=ChatIndexItem)
async def chat_put(chat_id: str, body: ChatIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _chat_person(session, device)
    try:
        row = await roaming_chat_service.put(session, device, person, chat_id, body.data, body.base)
    except ChatConflict as exc:
        raise HTTPException(status.HTTP_409_CONFLICT, {"message": "另一台电脑刚改过这个对话", "digest": exc.digest}) from exc
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    return ChatIndexItem(**roaming_chat_service.index_out(row))


@client_router.delete("/chats/{chat_id}", status_code=status.HTTP_204_NO_CONTENT)
async def chat_delete(chat_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    person = await _chat_person(session, device)
    try:
        await roaming_chat_service.delete(session, device, person, chat_id)
    except RoamingError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
