"""运行环境包（docs/runtime-pack.md）：后台管理 + 员工端下载。"""

from __future__ import annotations

import logging

from fastapi import APIRouter, Depends, File, Form, HTTPException, UploadFile
from fastapi.responses import FileResponse
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import admin_name, require_admin, require_device
from ..models import Device
from ..services import config_events, runtime_pack

log = logging.getLogger("flyknit.runtimes")

router = APIRouter(prefix="/api/v1/admin/runtimes", tags=["runtimes"], dependencies=[Depends(require_admin)])
client_router = APIRouter(prefix="/api/v1/runtimes", tags=["runtimes"])


class SettingsIn(BaseModel):
    enabled: bool = False
    pip_index: str = Field(default="", max_length=300)
    npm_registry: str = Field(default="", max_length=300)


@router.get("")
async def get_runtimes(session: AsyncSession = Depends(get_session)):
    conf = await runtime_pack.get(session)
    return {**conf, "known": {k: {"title": v["title"], "hint": v["hint"]} for k, v in runtime_pack.KNOWN.items()},
            "max_mb": runtime_pack.MAX_BYTES // (1024 * 1024)}


@router.put("")
async def put_runtimes(body: SettingsIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    conf = await runtime_pack.get(session)
    try:
        conf.update(enabled=body.enabled, pip_index=runtime_pack.check_mirror(body.pip_index),
                    npm_registry=runtime_pack.check_mirror(body.npm_registry))
    except ValueError as e:
        raise HTTPException(400, str(e)) from e
    await runtime_pack.put(session, conf)
    config_events.bump()  # 员工端马上拉新配置
    log.info("运行环境：%s 设置 enabled=%s", who, body.enabled)
    return await get_runtimes(session)


@router.post("/upload")
async def upload_runtime(name: str = Form(...), version: str = Form(...), file: UploadFile = File(...),
                         session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    try:
        item = await runtime_pack.save_upload(session, name, version, file.filename or "", file.file, who)
    except ValueError as e:
        raise HTTPException(400, str(e)) from e
    config_events.bump()
    log.info("运行环境：%s 上传 %s %s（%d 字节，sha256 %s…）", who, name, item["version"], item["size"], item["sha256"][:12])
    return item


@router.delete("/{name}")
async def delete_runtime(name: str, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    if not await runtime_pack.remove(session, name):
        raise HTTPException(404, "没有这个运行环境")
    config_events.bump()
    log.info("运行环境：%s 删除 %s", who, name)
    return {"ok": True}


@client_router.get("/{name}/file")
async def download_runtime(name: str, _: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端下载（设备令牌）。总开关关着、没上传过都是 404。员工端下载后按清单里的 SHA-256 核对。"""
    path = runtime_pack.file_for(await runtime_pack.get(session), name)
    if path is None:
        raise HTTPException(404, "没有这个运行环境")
    return FileResponse(path, media_type="application/octet-stream", filename=path.name)
