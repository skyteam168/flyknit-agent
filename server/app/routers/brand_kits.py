"""
品牌素材库（docs/brand-kits.md）。

- 管理端 /api/v1/admin/brand-kits：总开关（默认关）、增删改、上传 / 删除素材文件、预览文件；
- 员工端 /api/v1/client/brand：这台电脑能用的素材（总开关关着时 enabled=false），
  /api/v1/client/brand/{kit}/assets/{asset}：下载文件，范围外或总开关关着都 404。

素材只是参考资料，不带任何权限；范围在服务端执行（item_scope）。
"""

from __future__ import annotations

import logging

from fastapi import APIRouter, Depends, File, Form, HTTPException, UploadFile, status
from fastapi.responses import FileResponse
from pydantic import BaseModel, Field
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import admin_name, require_admin, require_device
from ..models import BrandKit, Device
from ..services import brand_kit_service as svc
from ..services import config_events

log = logging.getLogger("flyknit.brand_kits")
admin_router = APIRouter(prefix="/api/v1/admin/brand-kits", tags=["brand-kits"], dependencies=[Depends(require_admin)])
client_router = APIRouter(prefix="/api/v1/client/brand", tags=["brand-kits"])

#: 文件下载的安全头：SVG 也不能当页面执行
_FILE_HEADERS = {"X-Content-Type-Options": "nosniff", "Content-Security-Policy": "default-src 'none'; style-src 'unsafe-inline'; sandbox",
                 "Cache-Control": "private, max-age=300"}


class ColorIn(BaseModel):
    name: str = ""
    hex: str = ""
    usage: str = ""


class FontIn(BaseModel):
    name: str = ""
    usage: str = ""
    fallback: str = ""


class KitIn(BaseModel):
    id: str = Field(default="", max_length=40)
    name: str = Field(min_length=1, max_length=60)
    description: str = Field(default="", max_length=300)
    colors: list[ColorIn] = Field(default_factory=list, max_length=svc.MAX_COLORS)
    fonts: list[FontIn] = Field(default_factory=list, max_length=svc.MAX_FONTS)
    guidelines: str = Field(default="", max_length=svc.MAX_GUIDELINES)
    enabled: bool = True
    sort_order: int = 0
    scope_departments: list[str] = Field(default_factory=list)
    scope_devices: list[int] = Field(default_factory=list)


class SettingsIn(BaseModel):
    enabled: bool


def _apply(kit: BrandKit, body: KitIn) -> None:
    try:
        kit.colors = svc.clean_colors([c.model_dump() for c in body.colors])
        kit.fonts = svc.clean_fonts([f.model_dump() for f in body.fonts])
        kit.guidelines = svc.clean_guidelines(body.guidelines)
    except svc.BrandError as exc:
        raise HTTPException(422, str(exc)) from exc
    kit.name = body.name.strip()
    kit.description = body.description.strip()
    kit.enabled = body.enabled
    kit.sort_order = body.sort_order
    kit.scope_departments = [d.strip() for d in body.scope_departments if d.strip()]
    kit.scope_devices = sorted(set(body.scope_devices))
    if not kit.name:
        raise HTTPException(422, "名称不能为空")


async def _get(session: AsyncSession, kit_id: str) -> BrandKit:
    kit = await session.get(BrandKit, kit_id) if svc.valid_id(kit_id) else None
    if kit is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这套品牌素材")
    return kit


# ---------- 管理端 ----------


@admin_router.get("/settings")
async def admin_settings(session: AsyncSession = Depends(get_session)):
    return await svc.get_settings_value(session)


@admin_router.put("/settings")
async def admin_set_settings(body: SettingsIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    out = await svc.set_settings_value(session, body.enabled)  # set_value 里已经推「配置变了」
    log.info("品牌素材库总开关：%s by %s", "开" if body.enabled else "关", who)
    return out


@admin_router.get("")
async def admin_list(session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(BrandKit).order_by(BrandKit.sort_order, BrandKit.name))).all()
    return [svc.admin_out(k) for k in rows]


@admin_router.post("", status_code=201)
async def admin_create(body: KitIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    kit_id = body.id.strip().lower() or svc.new_id()
    if not svc.valid_id(kit_id):
        raise HTTPException(422, "编号只能用小写字母、数字、- 和 _")
    if await session.get(BrandKit, kit_id) is not None:
        raise HTTPException(409, "这个编号已经有了")
    kit = BrandKit(id=kit_id, author=who, assets=[])
    _apply(kit, body)
    session.add(kit)
    await session.commit()
    config_events.bump()
    return svc.admin_out(kit)


@admin_router.put("/{kit_id}")
async def admin_update(kit_id: str, body: KitIn, session: AsyncSession = Depends(get_session)):
    kit = await _get(session, kit_id)
    _apply(kit, body)
    await session.commit()
    config_events.bump()
    return svc.admin_out(kit)


@admin_router.delete("/{kit_id}", status_code=204)
async def admin_delete(kit_id: str, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    kit = await _get(session, kit_id)
    await session.delete(kit)
    await session.commit()
    svc.remove_files(kit_id)
    config_events.bump()
    log.info("删除品牌素材 %s by %s", kit_id, who)


@admin_router.post("/{kit_id}/assets", status_code=201)
async def admin_upload(kit_id: str, file: UploadFile = File(...), name: str = Form(""), kind: str = Form("logo"),
                       session: AsyncSession = Depends(get_session)):
    kit = await _get(session, kit_id)
    data = await file.read(svc.MAX_ASSET_BYTES + 1)
    try:
        asset = svc.add_asset(kit, name or (file.filename or "").rsplit(".", 1)[0], kind, data)
    except svc.BrandError as exc:
        raise HTTPException(422, str(exc)) from exc
    await session.commit()
    config_events.bump()
    return svc.asset_out(asset)


@admin_router.delete("/{kit_id}/assets/{asset_id}", status_code=204)
async def admin_remove_asset(kit_id: str, asset_id: str, session: AsyncSession = Depends(get_session)):
    kit = await _get(session, kit_id)
    if not svc.remove_asset(kit, asset_id):
        raise HTTPException(404, "没有这个文件")
    await session.commit()
    config_events.bump()


@admin_router.get("/{kit_id}/assets/{asset_id}")
async def admin_asset(kit_id: str, asset_id: str, session: AsyncSession = Depends(get_session)):
    kit = await _get(session, kit_id)
    path = svc.asset_path(kit, asset_id)
    if path is None:
        raise HTTPException(404, "没有这个文件")
    mime = next(a["mime"] for a in kit.assets if a["id"] == asset_id)
    return FileResponse(path, media_type=mime, headers=_FILE_HEADERS)


# ---------- 员工端 ----------


@client_router.get("")
async def client_brand(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    return await svc.client_view(session, device)


@client_router.get("/{kit_id}/assets/{asset_id}")
async def client_asset(kit_id: str, asset_id: str, device: Device = Depends(require_device),
                       session: AsyncSession = Depends(get_session)):
    """范围外、停用、总开关关着、文件不存在，一律 404（不告诉员工端这套素材存不存在）。"""
    if not (await svc.get_settings_value(session))["enabled"]:
        raise HTTPException(404, "没有这个文件")
    kit = next((k for k in await svc.visible_kits(session, device) if k.id == kit_id), None)
    path = svc.asset_path(kit, asset_id) if kit else None
    if kit is None or path is None:
        raise HTTPException(404, "没有这个文件")
    mime = next(a["mime"] for a in kit.assets if a["id"] == asset_id)
    return FileResponse(path, media_type=mime, headers=_FILE_HEADERS)
