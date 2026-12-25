"""
跨电脑同步（docs/roaming.md）。

员工端：/api/v1/client/roaming —— 拉这个人的个人资产、传一项、删一项。开关关着或没认出是谁时 enabled=false，写接口 403。
后台：/api/v1/admin/roaming —— 看一台电脑和哪些电脑算同一个人、手动关联 / 解除 / 恢复自动认人。
"""

from __future__ import annotations

import logging
from datetime import datetime

from fastapi import APIRouter, Depends, HTTPException, status
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_device
from ..models import Device
from ..services import config_events, roaming_service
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
    return RoamingStateOut(
        enabled=True, memory=memory, devices=[_dev(d) for d in others],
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
