"""效果排行（docs/run-outcomes.md）：员工端上报每轮办事的结果和评价，后台按技能 / 专家 / 团队排行。规则在 services/run_outcome_service.py。"""

from __future__ import annotations

from fastapi import APIRouter, Depends, HTTPException, Query, status
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_device
from ..models import Device
from ..services import config_events, run_outcome_service as svc

client_router = APIRouter(prefix="/api/v1/client/outcomes", tags=["run-outcomes"])
admin_router = APIRouter(prefix="/api/v1/admin/outcomes", tags=["run-outcomes"], dependencies=[Depends(require_admin)])


class OutcomeIn(BaseModel):
    message_id: str = Field(min_length=1, max_length=64)
    expert_id: str = Field(default="", max_length=40)
    team_id: str = Field(default="", max_length=40)
    skills: list[str] = Field(default_factory=list, max_length=50)
    stop_reason: str = Field(default="", max_length=24)
    #: 停在 Budget 时：true = token 用完，false = 连续几轮没进展；老员工端不带（None）
    budget_by_tokens: bool | None = None
    steps: int = 0
    tool_calls: int = 0
    tokens: int = 0


class RatingIn(BaseModel):
    rating: int = Field(ge=-1, le=1)
    reason: str = Field(default="", max_length=20)
    comment: str = Field(default="", max_length=500)


class SettingsIn(BaseModel):
    enabled: bool


@client_router.get("/settings")
async def client_settings(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端据此决定要不要上报、点踩时要不要问原因。"""
    conf = await svc.get_conf(session)
    return {"enabled": bool(conf["enabled"]), "reasons": list(svc.REASONS)}


@client_router.post("")
async def report(data: OutcomeIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    return {"recorded": await svc.record(session, device, data.model_dump())}


@client_router.post("/{message_id}/rating")
async def rate(message_id: str, data: RatingIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    return {"recorded": await svc.rate(session, device, message_id, data.rating, data.reason, data.comment)}


@admin_router.get("/settings")
async def get_settings_(session: AsyncSession = Depends(get_session)):
    return await svc.get_conf(session)


@admin_router.put("/settings")
async def put_settings(data: SettingsIn, session: AsyncSession = Depends(get_session)):
    conf = await svc.set_conf(session, data.enabled)
    config_events.bump()
    return conf


@admin_router.get("/board")
async def board(kind: str = Query("skill"), days: int = Query(30, ge=1, le=365), session: AsyncSession = Depends(get_session)):
    try:
        return await svc.board(session, kind, days)
    except ValueError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
