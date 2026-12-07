"""首页场景卡片（docs/home-scenes.md）：校验、导入内置模板、员工端列表、「本部门 N 人在用」。

总开关在 settings 表的 home_scenes（默认关）：关着时员工端照旧显示原来的「试试这些」。
同一份设置里还有两个独立开关（默认都关，docs/personal-insights.md）：weekly_report 个人周报、
workflow_hints 做完后提示「存成快捷指令 / 每周自动做」；personal_assets「我的」页面和存为我的模板（docs/personal-assets.md）。
数据都在员工电脑本机，服务端只管开不开。
范围在服务端执行（item_scope）：员工端拿不到范围外卡片的任何内容。
"""

from __future__ import annotations

import re
import secrets
from datetime import datetime, timedelta, timezone

from sqlalchemy import func, select
from sqlalchemy.exc import IntegrityError
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device, Expert, HomeScene, HomeSceneUse
from . import item_scope, plugin_scope, settings_store
from .department_store import key as dept_key
from .home_scene_templates import TEMPLATES

SETTINGS_KEY = "home_scenes"
DEFAULT_SETTINGS = {"enabled": False, "weekly_report": False, "workflow_hints": False, "personal_assets": False}
FLAGS = ("enabled", "weekly_report", "workflow_hints", "personal_assets")

CATEGORIES = ("office", "write", "design", "shop", "trade", "factory", "other")
CATEGORY_LABELS = {
    "office": "通用办公", "write": "文稿创作", "design": "设计", "shop": "电商",
    "trade": "外贸", "factory": "生产", "other": "其他",
}
KINDS = ("prompt", "skill", "expert", "suite", "schedule")
KIND_LABELS = {"prompt": "提示词", "skill": "技能", "expert": "专家", "suite": "套件", "schedule": "定时"}
ICONS = ("doc", "chart", "slides", "list", "search", "folder", "pen", "image", "layers", "cart", "mail", "globe", "cal", "pie", "factory", "clock", "video", "sparkle")
TONES = ("indigo", "teal", "amber", "rose")
LANGS = ("vi", "en")
TEXT_FIELDS = {"title": 40, "description": 120, "prompt": 4000, "needs": 40}

#: 「新」标签：上架多少天内
NEW_DAYS = 14
#: 「本部门 N 人在用」统计最近多少天
USAGE_DAYS = 30
#: 每台电脑最多几个快捷按钮
MAX_QUICK = 3

_ID = re.compile(r"^[a-z0-9][a-z0-9_-]{1,39}$")


def _now() -> datetime:
    return datetime.now(timezone.utc)


def _aware(dt: datetime | None) -> datetime | None:
    if dt is None:
        return None
    return dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)


async def get_settings(session: AsyncSession) -> dict:
    value = await settings_store.get_value(session, SETTINGS_KEY, DEFAULT_SETTINGS)
    return {k: bool(value.get(k, False)) for k in FLAGS}


async def set_settings(session: AsyncSession, enabled: bool | None = None, **flags: bool | None) -> dict:
    """只改传了的开关（老后台只传 enabled，不能把别的冲掉）。"""
    current = await get_settings(session)
    changes = {"enabled": enabled, **flags}
    for k, v in changes.items():
        if k in FLAGS and v is not None:
            current[k] = bool(v)
    await settings_store.set_value(session, SETTINGS_KEY, current)
    return current


def usage_since() -> str:
    """「最近 30 天」的起始日（YYYY-MM-DD，和 HomeSceneUse.day 比较）。"""
    return (_now() - timedelta(days=USAGE_DAYS)).strftime("%Y-%m-%d")


def new_id() -> str:
    return "hs_" + secrets.token_hex(6)


def valid_id(value: str) -> bool:
    return bool(_ID.match(value))


def clean_i18n(raw: dict | None) -> dict:
    """只留 vi / en 和四个文字字段，裁到长度上限；空的语言整段不存。"""
    out: dict = {}
    for lang in LANGS:
        part = (raw or {}).get(lang) or {}
        if not isinstance(part, dict):
            continue
        texts = {f: str(part.get(f) or "").strip()[:limit] for f, limit in TEXT_FIELDS.items()}
        if any(texts.values()):
            out[lang] = texts
    return out


def pick(value: str, allowed: tuple[str, ...], default: str) -> str:
    return value if value in allowed else default


async def visible_expert_ids(session: AsyncSession, device: Device) -> set[str]:
    """这台电脑看得到的已发布专家（和 /api/v1/client/experts 同一套过滤）。卡片关联的专家不在里面就不告诉员工端。"""
    rows = (await session.scalars(select(Expert).where(Expert.status == "published"))).all()
    plugins = await plugin_scope.visible_ids(session, device)
    return {e.id for e in rows if item_scope.visible(e, device, plugins)}


def from_template(t: dict, who: str, order: int) -> HomeScene:
    zh = t["zh"]
    return HomeScene(
        id=new_id(),
        template=t["id"],
        category=t["category"],
        kind=t["kind"],
        icon=t["icon"],
        tone=t["tone"],
        title=zh["title"],
        description=zh["description"],
        prompt=zh["prompt"],
        needs=zh["needs"],
        i18n=clean_i18n({"vi": t["vi"], "en": t["en"]}),
        quick=False,
        enabled=True,
        sort_order=order,
        scope_departments=[],
        scope_devices=[],
        author=who,
    )


async def import_templates(session: AsyncSession, who: str, ids: list[str] | None = None) -> list[HomeScene]:
    """把还没导入过的内置模板复制进来（ids 为空 = 全部）。返回新加的。"""
    have = set((await session.scalars(select(HomeScene.template).where(HomeScene.template != ""))).all())
    top = (await session.scalar(select(func.max(HomeScene.sort_order)))) or 0
    added: list[HomeScene] = []
    for t in TEMPLATES:
        if t["id"] in have or (ids and t["id"] not in ids):
            continue
        top += 10
        scene = from_template(t, who, top)
        session.add(scene)
        added.append(scene)
    return added


async def visible_scenes(session: AsyncSession, device: Device) -> list[HomeScene]:
    rows = (
        await session.scalars(
            select(HomeScene).where(HomeScene.enabled.is_(True)).order_by(HomeScene.sort_order, HomeScene.created_at)
        )
    ).all()
    return [r for r in rows if item_scope.in_scope(r, device)]


async def department_users(session: AsyncSession, device: Device, scene_ids: list[str]) -> dict[str, int]:
    """最近 30 天、和这台电脑同部门的电脑里，用过每张卡片的有几台（按电脑去重）。没填部门的电脑不统计，返回空。"""
    dept = dept_key(device.department)
    if not dept or not scene_ids:
        return {}
    devices = (await session.execute(select(Device.id, Device.department).where(Device.disabled.is_(False)))).all()
    same = [d_id for d_id, d_dept in devices if dept_key(d_dept) == dept]
    if not same:
        return {}
    since = usage_since()
    rows = (
        await session.execute(
            select(HomeSceneUse.scene_id, func.count(func.distinct(HomeSceneUse.device_id)))
            .where(
                HomeSceneUse.scene_id.in_(scene_ids),
                HomeSceneUse.device_id.in_(same),
                HomeSceneUse.day >= since,
            )
            .group_by(HomeSceneUse.scene_id)
        )
    ).all()
    return {scene_id: int(n) for scene_id, n in rows}


def client_view(scene: HomeScene, users: int, experts: set[str] | None = None) -> dict:
    """experts：这台电脑看得到的专家。卡片关联的专家不在里面时 expert_id 给空，形态退回「提示词」。"""
    created = _aware(scene.created_at) or _now()
    expert = scene.expert_id if scene.expert_id and scene.expert_id in (experts or set()) else ""
    kind = scene.kind if expert or scene.kind != "expert" or not scene.expert_id else "prompt"
    return {
        "id": scene.id,
        "category": scene.category,
        "kind": kind,
        "expert_id": expert,
        "icon": scene.icon,
        "tone": scene.tone,
        "title": scene.title,
        "description": scene.description,
        "prompt": scene.prompt,
        "needs": scene.needs,
        "i18n": clean_i18n(scene.i18n),
        "quick": bool(scene.quick),
        "is_new": created >= _now() - timedelta(days=NEW_DAYS),
        "department_users": users,
    }


async def record_use(session: AsyncSession, scene_id: str, device: Device) -> None:
    day = _now().strftime("%Y-%m-%d")
    row = await session.scalar(
        select(HomeSceneUse).where(
            HomeSceneUse.scene_id == scene_id, HomeSceneUse.device_id == device.id, HomeSceneUse.day == day
        )
    )
    if row is None:
        session.add(HomeSceneUse(scene_id=scene_id, device_id=device.id, day=day, count=1))
    else:
        row.count = (row.count or 0) + 1
    try:
        await session.commit()
    except IntegrityError:
        # 同一台电脑同一天连点两下、两个请求同时插入：另一个已经记上了，这次不用再记（只统计「用过」）
        await session.rollback()
