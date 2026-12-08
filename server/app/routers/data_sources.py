"""
业务数据库连接器（docs/data-sources.md）：后台登记数据源；员工端经 MCP（Streamable HTTP）查询。

规则都在 services/data_source_service.py，这里只做接口。
"""

from __future__ import annotations

import json
from datetime import datetime

from fastapi import APIRouter, Depends, Header, HTTPException, Request, status
from fastapi.responses import JSONResponse, Response
from pydantic import BaseModel, Field
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..crypto import encrypt
from ..db import get_session
from ..deps import require_admin
from ..models import DataSource, McpVendor
from ..services import config_events, data_source_service as svc, item_scope

admin_router = APIRouter(prefix="/api/v1/admin/data-sources", tags=["data-sources"], dependencies=[Depends(require_admin)])
mcp_router = APIRouter(prefix="/api/v1/mcp/data", tags=["data-sources"])


class DataSourceIn(BaseModel):
    id: str = ""
    name: str = Field(min_length=1, max_length=100)
    description: str = Field(default="", max_length=300)
    detail: str = Field(default="", max_length=20000)
    kind: str = "postgres"
    host: str = Field(default="", max_length=255)
    port: int = 0
    database: str = Field(default="", max_length=128)
    username: str = Field(default="", max_length=128)
    #: 只写：空 = 不改原来的密码
    password: str = Field(default="", max_length=500)
    default_schema: str = Field(default="", max_length=128)
    allowed_objects: list[str] = Field(default_factory=list, max_length=500)
    max_rows: int = 200
    timeout_seconds: int = 15
    use_tls: bool = False
    examples: list[str] = Field(default_factory=list)
    enabled: bool = True
    scope_departments: list[str] = Field(default_factory=list)
    scope_devices: list[int] = Field(default_factory=list)


class DataSourceOut(BaseModel):
    id: str
    name: str
    description: str
    detail: str
    kind: str
    host: str
    port: int
    database: str
    username: str
    has_password: bool
    default_schema: str
    allowed_objects: list[str]
    max_rows: int
    timeout_seconds: int
    use_tls: bool
    examples: list[str]
    enabled: bool
    scope_departments: list[str]
    scope_devices: list[int]
    vendor_id: str
    updated_at: datetime | None


class SettingsIn(BaseModel):
    enabled: bool


def _out(s: DataSource) -> DataSourceOut:
    return DataSourceOut(
        id=s.id, name=s.name, description=s.description or "", detail=s.detail or "", kind=s.kind, host=s.host,
        port=s.port or 0, database=s.database, username=s.username, has_password=bool(s.password_enc),
        default_schema=s.default_schema or "", allowed_objects=list(s.allowed_objects or []), max_rows=s.max_rows,
        timeout_seconds=s.timeout_seconds, use_tls=bool(s.use_tls), examples=list(s.examples or []), enabled=bool(s.enabled),
        scope_departments=list(s.scope_departments or []), scope_devices=[int(d) for d in (s.scope_devices or [])],
        vendor_id=svc.vendor_id(s.id), updated_at=s.updated_at,
    )


def _apply(s: DataSource, data: DataSourceIn) -> None:
    for name in ("name", "description", "detail", "kind", "host", "port", "database", "username", "default_schema",
                 "max_rows", "timeout_seconds", "use_tls", "enabled"):
        value = getattr(data, name)
        setattr(s, name, value.strip() if isinstance(value, str) and name != "detail" else value)
    s.allowed_objects = list(dict.fromkeys(o.strip() for o in data.allowed_objects if o.strip()))
    s.examples = [e.strip() for e in data.examples if e.strip()][:8]
    s.scope_departments = [d.strip() for d in data.scope_departments if d.strip()]
    s.scope_devices = list(dict.fromkeys(data.scope_devices))
    if data.password:
        s.password_enc = encrypt(data.password)


def _validate(data: DataSourceIn, creating: bool) -> None:
    try:
        svc.validate(data.model_dump(), creating)
    except ValueError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc


# ---------- 后台 ----------
@admin_router.get("/settings")
async def get_settings_(session: AsyncSession = Depends(get_session)):
    return await svc.get_conf(session)


@admin_router.put("/settings")
async def put_settings(data: SettingsIn, session: AsyncSession = Depends(get_session)):
    conf = await svc.set_conf(session, data.enabled)
    config_events.bump()  # 员工端的连接器列表跟着变
    return conf


@admin_router.get("", response_model=list[DataSourceOut])
async def list_sources(session: AsyncSession = Depends(get_session)):
    rows = await session.scalars(select(DataSource).order_by(DataSource.name))
    return [_out(s) for s in rows.all()]


@admin_router.post("", response_model=DataSourceOut, status_code=201)
async def create_source(data: DataSourceIn, session: AsyncSession = Depends(get_session)):
    _validate(data, creating=True)
    if await session.get(DataSource, data.id) is not None:
        raise HTTPException(status.HTTP_409_CONFLICT, f"标识 {data.id} 已经被占用了，换一个")
    if await session.get(McpVendor, svc.vendor_id(data.id)) is not None:
        raise HTTPException(status.HTTP_409_CONFLICT, f"已经有一个叫 {svc.vendor_id(data.id)} 的连接器，换一个标识")
    s = DataSource(id=data.id)
    _apply(s, data)
    session.add(s)
    await session.commit()
    config_events.bump()
    return _out(s)


@admin_router.put("/{source_id}", response_model=DataSourceOut)
async def update_source(source_id: str, data: DataSourceIn, session: AsyncSession = Depends(get_session)):
    s = await session.get(DataSource, source_id)
    if s is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "数据源不存在")
    _validate(data, creating=False)
    _apply(s, data)
    await session.commit()
    config_events.bump()
    return _out(s)


@admin_router.delete("/{source_id}", status_code=204)
async def delete_source(source_id: str, session: AsyncSession = Depends(get_session)):
    s = await session.get(DataSource, source_id)
    if s is not None:
        await session.delete(s)
        await session.commit()
        config_events.bump()
    return Response(status_code=204)


@admin_router.post("/{source_id}/test")
async def test_source(source_id: str, session: AsyncSession = Depends(get_session)):
    """用保存好的设置连一次，列出名单里实际找得到的表 / 视图。"""
    s = await session.get(DataSource, source_id)
    if s is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "数据源不存在")
    try:
        return await svc.test_connection(s)
    except svc.DataSourceError as exc:
        return {"ok": False, "error": str(exc), "objects": [], "missing": []}


# ---------- 员工端（MCP，Streamable HTTP） ----------
async def _resolve(session: AsyncSession, source_id: str, authorization: str | None):
    """总开关、数据源、凭证、使用范围都要过；任何一项不满足都按「没有」处理，不说明原因。"""
    if not (await svc.get_conf(session)).get("enabled"):
        raise HTTPException(status.HTTP_404_NOT_FOUND, "Not Found")
    s = await session.get(DataSource, source_id)
    if s is None or not s.enabled:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "Not Found")
    token = (authorization or "").removeprefix("Bearer ").strip()
    device = await svc.device_for_token(session, token, source_id)
    if device is None:
        raise HTTPException(status.HTTP_401_UNAUTHORIZED, "访问凭证无效，请在员工端重新连接")
    if not item_scope.in_scope(s, device):
        raise HTTPException(status.HTTP_403_FORBIDDEN, "这台电脑不在这个数据源的使用范围里")
    return s, device


@mcp_router.post("/{source_id}")
async def mcp_endpoint(source_id: str, request: Request, authorization: str | None = Header(default=None),
                       session: AsyncSession = Depends(get_session)):
    s, device = await _resolve(session, source_id, authorization)
    try:
        body = json.loads(await request.body() or b"null")
    except ValueError:
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "不是 JSON"}}, status_code=400)
    if isinstance(body, list):
        replies = [r for m in body if isinstance(m, dict) and (r := await svc.handle_mcp(session, device, s, m)) is not None]
        return JSONResponse(replies) if replies else Response(status_code=202)
    if not isinstance(body, dict):
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": "请求格式不对"}}, status_code=400)
    reply = await svc.handle_mcp(session, device, s, body)
    return JSONResponse(reply) if reply is not None else Response(status_code=202)


@mcp_router.get("/{source_id}")
async def mcp_stream(source_id: str):
    # 没有服务端主动推送的消息，不开 SSE 长连接
    return Response(status_code=405, headers={"Allow": "POST"})
