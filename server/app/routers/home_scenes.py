"""
首页场景卡片（docs/home-scenes.md）。

- 管理端 /api/v1/admin/home-scenes：总开关（默认关）、增删改、导入内置模板；
- 员工端 /api/v1/client/home/scenes：这台电脑能看到的卡片（总开关关着时 enabled=false、不给卡片），
  点卡片后报一次「用了」，用来算「本部门 N 人在用」。

卡片只是一段提示词和展示信息，不带任何权限；范围在服务端执行（item_scope）。
"""

from __future__ import annotations

import logging

from fastapi import APIRouter, Depends, HTTPException, status
from pydantic import BaseModel, Field
from sqlalchemy import delete, func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import admin_name, require_admin, require_device
from ..models import Device, Expert, HomeScene, HomeSceneUse
from ..services import config_events, home_scene_service as svc
from ..services.home_scene_templates import TEMPLATES

log = logging.getLogger("flyknit.home_scenes")
admin_router = APIRouter(prefix="/api/v1/admin/home-scenes", tags=["home-scenes"], dependencies=[Depends(require_admin)])
client_router = APIRouter(prefix="/api/v1/client/home", tags=["home-scenes"])


class SceneText(BaseModel):
    title: str = Field(default="", max_length=40)
    description: str = Field(default="", max_length=120)
    prompt: str = Field(default="", max_length=4000)
    needs: str = Field(default="", max_length=40)


class SceneIn(BaseModel):
    category: str = "office"
    kind: str = "prompt"
    expert_id: str = Field(default="", max_length=40)
    icon: str = "doc"
    tone: str = "indigo"
    title: str = Field(min_length=1, max_length=40)
    description: str = Field(default="", max_length=120)
    prompt: str = Field(min_length=1, max_length=4000)
    needs: str = Field(default="", max_length=40)
    i18n: dict[str, SceneText] = Field(default_factory=dict)
    quick: bool = False
    enabled: bool = True
    sort_order: int = 0
    scope_departments: list[str] = Field(default_factory=list)
    scope_devices: list[int] = Field(default_factory=list)


class SceneAdminOut(BaseModel):
    id: str
    category: str
    kind: str
    expert_id: str = ""
    icon: str
    tone: str
    title: str
    description: str
    prompt: str
    needs: str
    i18n: dict
    quick: bool
    enabled: bool
    sort_order: int
    scope_departments: list[str]
    scope_devices: list[int]
    template: str
    author: str
    uses_30d: int = 0
    created_at: str
    updated_at: str


class SettingsIn(BaseModel):
    enabled: bool | None = None
    weekly_report: bool | None = None
    workflow_hints: bool | None = None
    personal_assets: bool | None = None


class ImportIn(BaseModel):
    ids: list[str] = Field(default_factory=list)


def _apply(scene: HomeScene, body: SceneIn) -> None:
    scene.category = svc.pick(body.category, svc.CATEGORIES, "other")
    scene.kind = svc.pick(body.kind, svc.KINDS, "prompt")
    scene.expert_id = body.expert_id.strip()
    scene.icon = svc.pick(body.icon, svc.ICONS, "doc")
    scene.tone = svc.pick(body.tone, svc.TONES, "indigo")
    scene.title = body.title.strip()
    scene.description = body.description.strip()
    scene.prompt = body.prompt.strip()
    scene.needs = body.needs.strip()
    scene.i18n = svc.clean_i18n({k: v.model_dump() for k, v in body.i18n.items()})
    scene.quick = body.quick
    scene.enabled = body.enabled
    scene.sort_order = body.sort_order
    scene.scope_departments = [d.strip() for d in body.scope_departments if d.strip()]
    scene.scope_devices = sorted(set(body.scope_devices))
    if not scene.title or not scene.prompt:
        raise HTTPException(422, "标题和提示词不能为空")


def _out(scene: HomeScene, uses: int = 0) -> SceneAdminOut:
    return SceneAdminOut(
        id=scene.id, category=scene.category, kind=scene.kind, expert_id=scene.expert_id or "", icon=scene.icon, tone=scene.tone,
        title=scene.title, description=scene.description, prompt=scene.prompt, needs=scene.needs,
        i18n=svc.clean_i18n(scene.i18n), quick=bool(scene.quick), enabled=bool(scene.enabled),
        sort_order=scene.sort_order or 0,
        scope_departments=list(scene.scope_departments or []),
        scope_devices=[int(x) for x in (scene.scope_devices or [])],
        template=scene.template or "", author=scene.author or "", uses_30d=uses,
        created_at=scene.created_at.isoformat() if scene.created_at else "",
        updated_at=scene.updated_at.isoformat() if scene.updated_at else "",
    )


async def _check_expert(session: AsyncSession, body: SceneIn) -> None:
    if body.expert_id.strip() and await session.get(Expert, body.expert_id.strip()) is None:
        raise HTTPException(422, "没有这位专家")


async def _get(session: AsyncSession, scene_id: str) -> HomeScene:
    scene = await session.get(HomeScene, scene_id)
    if scene is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "场景不存在")
    return scene


# ---------- 管理端 ----------


@admin_router.get("/settings")
async def admin_settings(session: AsyncSession = Depends(get_session)):
    return await svc.get_settings(session)


@admin_router.put("/settings")
async def admin_set_settings(body: SettingsIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    # set_value 里已经推「配置变了」
    out = await svc.set_settings(session, body.enabled, weekly_report=body.weekly_report, workflow_hints=body.workflow_hints,
                                 personal_assets=body.personal_assets)
    log.info("首页设置：卡片 %s、个人周报 %s、流程提示 %s、个人资产 %s by %s",
             *("开" if out[k] else "关" for k in svc.FLAGS), who)
    return out


@admin_router.get("/meta")
async def admin_meta():
    return {
        "categories": [{"value": c, "label": svc.CATEGORY_LABELS[c]} for c in svc.CATEGORIES],
        "kinds": [{"value": k, "label": svc.KIND_LABELS[k]} for k in svc.KINDS],
        "icons": list(svc.ICONS),
        "tones": list(svc.TONES),
        "templates": [{"id": t["id"], "category": t["category"], "title": t["zh"]["title"]} for t in TEMPLATES],
    }


@admin_router.get("", response_model=list[SceneAdminOut])
async def admin_list(session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(HomeScene).order_by(HomeScene.sort_order, HomeScene.created_at))).all()
    day = svc.usage_since()
    uses = dict(
        (
            await session.execute(
                select(HomeSceneUse.scene_id, func.count(func.distinct(HomeSceneUse.device_id)))
                .where(HomeSceneUse.day >= day)
                .group_by(HomeSceneUse.scene_id)
            )
        ).all()
    )
    return [_out(r, int(uses.get(r.id, 0))) for r in rows]


@admin_router.post("", response_model=SceneAdminOut, status_code=201)
async def admin_create(body: SceneIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    await _check_expert(session, body)
    scene = HomeScene(id=svc.new_id(), author=who)
    _apply(scene, body)
    session.add(scene)
    await session.commit()
    config_events.bump()
    log.info("首页场景已创建：%s（%s）by %s", scene.id, scene.title, who)
    return _out(scene)


@admin_router.put("/{scene_id}", response_model=SceneAdminOut)
async def admin_update(scene_id: str, body: SceneIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    scene = await _get(session, scene_id)
    if body.expert_id.strip() != (scene.expert_id or ""):  # 关联的专家后来被删了也能照常改别的字段（员工端反正拿不到）
        await _check_expert(session, body)
    _apply(scene, body)
    await session.commit()
    config_events.bump()
    log.info("首页场景已修改：%s by %s", scene.id, who)
    return _out(scene)


@admin_router.delete("/{scene_id}", status_code=204)
async def admin_delete(scene_id: str, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    scene = await _get(session, scene_id)
    await session.delete(scene)
    await session.execute(delete(HomeSceneUse).where(HomeSceneUse.scene_id == scene_id))
    await session.commit()
    config_events.bump()
    log.info("首页场景已删除：%s by %s", scene_id, who)


@admin_router.post("/import", response_model=list[SceneAdminOut])
async def admin_import(body: ImportIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    added = await svc.import_templates(session, who, body.ids or None)
    await session.commit()
    if added:
        config_events.bump()
    log.info("导入内置首页场景 %d 条 by %s", len(added), who)
    return [_out(s) for s in added]


# ---------- 员工端 ----------


@client_router.get("/scenes")
async def client_scenes(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    settings = await svc.get_settings(session)
    flags = {k: settings[k] for k in ("weekly_report", "workflow_hints", "personal_assets")}
    if not settings["enabled"]:
        return {"enabled": False, "scenes": [], **flags}
    scenes = await svc.visible_scenes(session, device)
    users = await svc.department_users(session, device, [s.id for s in scenes])
    experts = await svc.visible_expert_ids(session, device) if any(s.expert_id for s in scenes) else set()
    return {"enabled": True, "scenes": [svc.client_view(s, users.get(s.id, 0), experts) for s in scenes], **flags}


@client_router.post("/scenes/{scene_id}/use", status_code=204)
async def client_use(scene_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """点了一张卡片：只记「哪台电脑哪天用过」，不记内容。总开关关着、范围外、停用的一律 404。"""
    settings = await svc.get_settings(session)
    scene = await session.get(HomeScene, scene_id)
    if not settings["enabled"] or scene is None or not scene.enabled or not svc.item_scope.in_scope(scene, device):
        raise HTTPException(status.HTTP_404_NOT_FOUND, "场景不存在")
    await svc.record_use(session, scene_id, device)
