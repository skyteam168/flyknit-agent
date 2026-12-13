"""
员工自己添加的连接器（docs/user-connectors.md）。

员工端：/api/v1/client/mcp/mine —— 列出、添加、修改、删除自己的，在 MCP 官方目录里搜。
  每个接口都先查安全中心 user_connectors（这台电脑最终生效的值），没打开一律 403；列表接口回 enabled=false。
后台：/api/v1/admin/mcp/user-connectors —— 看各台电脑自己加了什么、删掉、一键收进公司目录（收进来先是停用，IT 设好范围再上架）。
"""

from __future__ import annotations

import logging
import re

from fastapi import APIRouter, Depends, HTTPException, Query, Request, status
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_device
from ..models import DataSource, Device, McpVendor, UserMcpConnector
from ..schemas import (
    McpVendorOut,
    RegistryDraftIn,
    RegistryItemOut,
    UserConnectorAdminOut,
    UserConnectorAdoptIn,
    UserConnectorIn,
    UserConnectorListOut,
    UserConnectorOut,
)
from ..services import config_events, data_source_service, mcp_catalog
from ..services import user_connector_service as svc
from ..services.user_connector_service import UserConnectorError

log = logging.getLogger("flyknit.mcp.user")

client_router = APIRouter(prefix="/api/v1/client/mcp/mine", tags=["mcp"])
admin_router = APIRouter(prefix="/api/v1/admin/mcp/user-connectors", tags=["mcp"], dependencies=[Depends(require_admin)])


def _out(row: UserMcpConnector) -> UserConnectorOut:
    return UserConnectorOut(
        id=row.id, name=row.name, description=row.description, icon=row.icon, category=row.category,
        homepage=row.homepage, transport=row.transport, url=row.url, headers=row.headers or {},
        auth=row.auth, fields=row.fields or [], source=row.source, registry_name=row.registry_name,
        created_at=row.created_at, updated_at=row.updated_at,
    )


async def _require_enabled(session: AsyncSession, device: Device) -> None:
    if not await svc.enabled(session, device):
        raise HTTPException(status.HTTP_403_FORBIDDEN, "IT 没有给这台电脑打开「自己添加连接器」")


def _bad(exc: UserConnectorError) -> HTTPException:
    return HTTPException(status.HTTP_400_BAD_REQUEST, str(exc))


# ---------- 员工端 ----------
@client_router.get("", response_model=UserConnectorListOut)
async def list_mine(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    if not await svc.enabled(session, device):
        return UserConnectorListOut(enabled=False, max=svc.MAX_PER_DEVICE, items=[])
    return UserConnectorListOut(enabled=True, max=svc.MAX_PER_DEVICE, items=[_out(r) for r in await svc.list_mine(session, device)])


@client_router.post("", response_model=UserConnectorOut, status_code=201)
async def create_mine(data: UserConnectorIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    await _require_enabled(session, device)
    try:
        row = await svc.create(session, device, data.model_dump())
    except UserConnectorError as exc:
        raise _bad(exc) from exc
    return _out(row)


@client_router.put("/{connector_id}", response_model=UserConnectorOut)
async def update_mine(connector_id: str, data: UserConnectorIn, device: Device = Depends(require_device),
                      session: AsyncSession = Depends(get_session)):
    await _require_enabled(session, device)
    row = await svc.get_mine(session, device, connector_id)
    if row is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "连接器不存在")
    try:
        row = await svc.update(session, row, data.model_dump())
    except UserConnectorError as exc:
        raise _bad(exc) from exc
    return _out(row)


@client_router.delete("/{connector_id}", status_code=204)
async def delete_mine(connector_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    # 删除不查开关：IT 关掉以后员工也该能把自己加过的清掉
    row = await svc.get_mine(session, device, connector_id)
    if row is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "连接器不存在")
    await session.delete(row)
    await session.commit()
    log.info("电脑 %s 删掉了自己添加的连接器 %s", device.id, connector_id)


@client_router.get("/search", response_model=list[RegistryItemOut])
async def search_registry(request: Request, q: str = Query("", max_length=100), device: Device = Depends(require_device),
                          session: AsyncSession = Depends(get_session)):
    await _require_enabled(session, device)
    try:
        return await svc.search(request.app.state.http, q)
    except UserConnectorError as exc:
        raise HTTPException(status.HTTP_502_BAD_GATEWAY, str(exc)) from exc


@client_router.post("/registry", response_model=UserConnectorIn)
async def registry_draft(data: RegistryDraftIn, request: Request, device: Device = Depends(require_device),
                         session: AsyncSession = Depends(get_session)):
    """目录里选中的一项 → 添加表单的草稿（员工确认后再保存）。"""
    await _require_enabled(session, device)
    try:
        return await svc.draft_from_registry(request.app.state.http, data.name)
    except UserConnectorError as exc:
        raise _bad(exc) from exc


# ---------- 后台 ----------
@admin_router.get("", response_model=list[UserConnectorAdminOut])
async def admin_list(session: AsyncSession = Depends(get_session)):
    rows = await session.execute(
        select(UserMcpConnector, Device).join(Device, Device.id == UserMcpConnector.device_id).order_by(UserMcpConnector.created_at.desc())
    )
    return [
        UserConnectorAdminOut(**_out(c).model_dump(), device_id=d.id, machine_name=d.machine_name,
                              user_name=d.owner or d.user_name, department=d.department or "")
        for c, d in rows.all()
    ]


@admin_router.delete("/{connector_id}", status_code=204)
async def admin_delete(connector_id: str, session: AsyncSession = Depends(get_session)):
    row = await session.get(UserMcpConnector, connector_id)
    if row is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "连接器不存在")
    await session.delete(row)
    await session.commit()
    log.info("管理员删掉了电脑 %s 自己添加的连接器 %s", row.device_id, connector_id)
    config_events.bump()


@admin_router.post("/{connector_id}/adopt", response_model=McpVendorOut, status_code=201)
async def admin_adopt(connector_id: str, data: UserConnectorAdoptIn, session: AsyncSession = Depends(get_session)):
    """收进公司目录：照抄连接方式和填写项，先停用、范围为空，IT 在「连接器」里设好范围再上架。"""
    row = await session.get(UserMcpConnector, connector_id)
    if row is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "连接器不存在")
    new_id = (data.id or re.sub(r"-[0-9a-f]{4}$", "", row.id.removeprefix(svc.PREFIX))).strip().lower()
    if not mcp_catalog.VENDOR_ID.match(new_id) or new_id.startswith(svc.PREFIX):
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "标识只能用小写字母、数字、- 和 _，2~40 个字符，不能以 my- 开头")
    if await session.get(McpVendor, new_id) is not None:
        raise HTTPException(status.HTTP_409_CONFLICT, f"标识 {new_id} 已经被占用了，换一个")
    if new_id.startswith(data_source_service.VENDOR_PREFIX) and await session.get(DataSource, new_id[len(data_source_service.VENDOR_PREFIX):]):
        raise HTTPException(status.HTTP_409_CONFLICT, f"标识 {new_id} 已经被业务数据库连接器占用了，换一个")
    vendor = McpVendor(
        id=new_id, name=row.name, description=row.description, icon=row.icon, category=row.category,
        homepage=row.homepage, transport=row.transport, url=row.url, headers=row.headers or {},
        auth=row.auth, fields=row.fields or [], preset_enc="", enabled=False, source_type="global",
        args=[], env={}, oauth={}, examples=[], readonly_tools=[],
    )
    session.add(vendor)
    await session.commit()
    log.info("管理员把电脑 %s 自己添加的连接器 %s 收进公司目录，标识 %s（停用）", row.device_id, row.id, new_id)
    from .mcp import _admin_out  # 避免循环导入：mcp 路由不依赖这里
    return _admin_out(vendor)
