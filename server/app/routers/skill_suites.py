"""技能广场（docs/skill-market.md）：分类、套件的后台管理和员工端下发。"""

from __future__ import annotations

from datetime import datetime, timezone
from typing import Literal

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import admin_name, require_admin, require_device
from ..models import Device, SkillPackage, SkillSuite
from ..services import config_events, industry_suite_service, skill_market

router = APIRouter(prefix="/api/v1/admin/skill-suites", tags=["skills"], dependencies=[Depends(require_admin)])
client_router = APIRouter(prefix="/api/v1/client", tags=["skills"])


class SuiteIn(BaseModel):
    id: str = Field(default="", max_length=40)
    name: str = Field(min_length=1, max_length=100)
    description: str = Field(default="", max_length=500)
    theme: str = "indigo"
    icon: str = "package"
    skills: list[str] = Field(default_factory=list, max_length=60)
    sort: int = 0
    enabled: bool = True
    scope_departments: list[str] = Field(default_factory=list)


async def _check(session: AsyncSession, body: SuiteIn) -> None:
    if body.theme not in skill_market.THEMES:
        raise HTTPException(400, "封面颜色不对")
    if body.icon not in skill_market.ICONS:
        raise HTTPException(400, "图标不对")
    if not body.skills:
        raise HTTPException(400, "套件里至少要有一个技能")
    have = set((await session.scalars(select(SkillPackage.name).where(SkillPackage.name.in_(body.skills)))).all())
    missing = [n for n in body.skills if n not in have]
    if missing:
        raise HTTPException(400, f"公司技能库里没有：{'、'.join(missing)}")


@router.get("/meta")
async def meta():
    """后台下拉框用：分类、封面颜色、图标。"""
    return {"categories": skill_market.CATEGORIES, "themes": list(skill_market.THEMES), "icons": list(skill_market.ICONS)}


class IndustryImportIn(BaseModel):
    ids: list[str] = Field(min_length=1, max_length=10)
    scope_departments: list[str] = Field(default_factory=list, max_length=200)
    #: 行业专家：publish 建好并发布、draft 只建草稿、skip 不建（默认，老调用方不受影响）
    experts: Literal["publish", "draft", "skip"] = "skip"
    #: 顺带建这个行业的首页场景卡片（关联本行业专家）。默认不建
    scenes: bool = False


@router.get("/industry")
async def industry_overview(session: AsyncSession = Depends(get_session)):
    """随服务端发布的行业套件（通用办公、电商、外贸、设计、编程、数据、人事、财务、法务、项目质量、生产、培训、内容）：有哪些技能、导入过没有。"""
    return await industry_suite_service.overview(session)


@router.post("/industry/import")
async def industry_import(body: IndustryImportIn, session: AsyncSession = Depends(get_session),
                          who: str = Depends(admin_name)):
    """IT 点「导入」才导入：技能进公司技能库，建套件（可只给某些部门），可选建行业专家。已有的不覆盖。"""
    try:
        return await industry_suite_service.import_suites(session, body.ids, [d.strip() for d in body.scope_departments if d.strip()],
                                                          experts=body.experts, who=who, scenes=body.scenes)
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from exc


@router.get("")
async def list_suites(session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(SkillSuite).order_by(SkillSuite.sort, SkillSuite.name))).all()
    return [skill_market.suite_out(r) for r in rows]


@router.post("", status_code=201)
async def create_suite(body: SuiteIn, session: AsyncSession = Depends(get_session)):
    await _check(session, body)
    sid = body.id.strip().lower() or f"suite-{int(datetime.now(timezone.utc).timestamp())}"
    if not skill_market.SUITE_ID.fullmatch(sid):
        raise HTTPException(400, "编号只能用小写字母、数字和 -")
    if await session.get(SkillSuite, sid) is not None:
        raise HTTPException(409, "这个编号已经有了")
    row = SkillSuite(id=sid, **body.model_dump(exclude={"id"}))
    session.add(row)
    await session.commit()
    config_events.bump()
    return skill_market.suite_out(row)


@router.put("/{suite_id}")
async def update_suite(suite_id: str, body: SuiteIn, session: AsyncSession = Depends(get_session)):
    row = await session.get(SkillSuite, suite_id)
    if row is None:
        raise HTTPException(404, "没有这个套件")
    await _check(session, body)
    for k, v in body.model_dump(exclude={"id"}).items():
        setattr(row, k, v)
    await session.commit()
    config_events.bump()
    return skill_market.suite_out(row)


@router.delete("/{suite_id}", status_code=204)
async def delete_suite(suite_id: str, session: AsyncSession = Depends(get_session)):
    row = await session.get(SkillSuite, suite_id)
    if row is None:
        raise HTTPException(404, "没有这个套件")
    await session.delete(row)
    await session.commit()
    config_events.bump()


@client_router.get("/skill-suites")
async def client_suites(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """这台电脑看得到的套件（只留它能装的技能）。"""
    return await skill_market.client_suites(session, device)
