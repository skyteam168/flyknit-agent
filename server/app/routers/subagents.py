"""子代理登记（审计 A-03）：员工端报每个子代理的结果数字，后台看明细。规则在 services/subagent_service.py。"""

from __future__ import annotations

from fastapi import APIRouter, Depends, Query
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_device
from ..models import Device
from ..services import subagent_service as svc

client_router = APIRouter(prefix="/api/v1/client/subagents", tags=["subagents"])
admin_router = APIRouter(prefix="/api/v1/admin/subagents", tags=["subagents"], dependencies=[Depends(require_admin)])


class SubagentIn(BaseModel):
    """只有数字和状态。任务说明、回答不在这里，多带的字段一律丢掉。"""

    id: str = Field(min_length=1, max_length=64)
    conversation_id: str = Field(default="", max_length=64)
    run_id: str = Field(default="", max_length=64)
    context: str = Field(default="", max_length=8)
    read_only: bool = True
    status: str = Field(max_length=16)
    error_code: str = Field(default="", max_length=64)
    tool_calls: int = 0
    tool_failures: int = 0
    prompt_tokens: int = 0
    completion_tokens: int = 0
    token_cap: int = 0
    duration_ms: int = 0


@client_router.post("")
async def report(data: SubagentIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    return {"recorded": await svc.record(session, device, data.model_dump())}


@admin_router.get("")
async def recent(days: int = Query(30, ge=1, le=365), limit: int = Query(200, ge=1, le=1000),
                 status: str = Query("", max_length=16), session: AsyncSession = Depends(get_session)):
    return await svc.recent(session, days, limit, status)
