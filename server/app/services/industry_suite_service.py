"""
行业套件（docs/skill-market.md「行业套件」）：随服务端发布的十三套技能 + 套件模板（电商 / 外贸 / 设计带行业专家，其余不带；通用专家和专家团在 expert_library_service）。

- **不自动导入**：启动时不碰（和内置技能不同），IT 在后台「技能套件 → 导入行业套件」点了才导入，保持向后兼容。
- 导入 = 把套件用到的技能放进公司技能库（来源「行业套件」）+ 建套件（可选只给某些部门）。
  已有的同名技能：来源也是「行业套件」且版本更旧的升级，其余（IT 自己上传的、改过的）不动；
  已有的同编号套件不动（IT 可能改过里面的技能和范围），只报告「已有」。
- 套件里引用的内置技能（比如图片处理）从公司技能库里找，IT 删掉了就不放进套件，并在结果里说明。
- 员工端看得到什么照旧走 skill_market.client_suites：套件的部门范围 + 每个技能自己的使用范围。
- 每个行业还带一位**行业专家**（experts.json）：导入时可选「建好并发布」「只建草稿」「不建」（接口默认不建，向后兼容）。
  专家只写名片、工作方式、知识、示例、优先技能（只填库里有的）；不填 disallowed_tools / mcp_servers / 模型，
  专家本来就只能收紧不能放宽（确认、审计照旧）；使用范围和套件一样。已有同编号的专家（IT 建过 / 改过）不动，只报告。
- 还可以顺带建**首页场景卡片**（suites.json 的 scenes，引用内置首页模板，三语齐全）：范围和套件一样，
  这个行业的专家在库里就关联上（员工点卡片直接进专家对话，看不到专家时退回普通卡片，见 home_scene_service）。
  已经导入过的同一模板（不管谁导入的）不动，只报告；首页场景总开关照旧由 IT 在「首页场景」里开。
"""

from __future__ import annotations

import json
from datetime import datetime, timezone
from functools import lru_cache
from pathlib import Path
from typing import Any

from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Expert, ExpertVersion, HomeScene, SkillPackage, SkillSuite
from ..schemas import ExpertFields
from ..config import get_settings
from . import config_events, expert_registry, home_scene_service, skill_library, skill_market
from .home_scene_templates import TEMPLATES as HOME_TEMPLATES

ROOT = Path(__file__).resolve().parents[1] / "industry_suites"
ORIGIN = "行业套件"
#: 导入时专家怎么处理
EXPERT_MODES = ("publish", "draft", "skip")


@lru_cache(maxsize=1)
def templates() -> list[dict[str, Any]]:
    data = json.loads((ROOT / "suites.json").read_text("utf-8"))
    return data["suites"]


@lru_cache(maxsize=1)
def expert_templates() -> dict[str, dict[str, Any]]:
    """套件编号 → 这个行业的专家模板。"""
    data = json.loads((ROOT / "experts.json").read_text("utf-8"))
    return {e["suite"]: e for e in data["experts"]}


def _expert_fields(t: dict[str, Any], library: set[str], origin: str = ORIGIN) -> ExpertFields:
    body = {k: v for k, v in t.items() if k not in ("id", "suite")}
    body["preferred_skills"] = [n for n in t.get("preferred_skills", []) if n in library]
    body["author"] = origin
    return ExpertFields.model_validate(body)


def _folder(name: str) -> Path | None:
    folder = ROOT / "skills" / name
    return folder if (folder / "SKILL.md").is_file() else None


async def overview(session: AsyncSession) -> list[dict[str, Any]]:
    """后台看：每个行业套件里有哪些技能、公司技能库里有没有、套件建过没有。"""
    names = {n for t in templates() for n in t["skills"]}
    rows = {r.name: r for r in (await session.scalars(select(SkillPackage).where(SkillPackage.name.in_(names)))).all()}
    suite_ids = set((await session.scalars(select(SkillSuite.id))).all())
    experts = expert_templates()
    home_titles = {h["id"]: h["zh"]["title"] for h in HOME_TEMPLATES}
    imported_scenes = set((await session.scalars(select(HomeScene.template).where(HomeScene.template != ""))).all())
    existing = {e.id: e for e in (await session.scalars(
        select(Expert).where(Expert.id.in_([e["id"] for e in experts.values()])))).all()}
    storage = skill_library.storage_dir(Path(get_settings().data_dir))
    out = []
    for t in templates():
        skills = []
        for n in t["skills"]:
            row = rows.get(n)
            skills.append({"name": n, "bundled": _folder(n) is not None, "in_library": row is not None,
                           "origin": row.origin if row else "", "version": row.version if row else "",
                           # 记录在、技能包文件不在（数据库搬了、data 目录没拷）：再导入一次会补上
                           "file_missing": row is not None and not (storage / f"{n}.zip").exists()})
        repair = any(x["file_missing"] and x["bundled"] for x in skills)
        out.append({"id": t["id"], "name": t["name"], "description": t["description"], "theme": t["theme"],
                    "icon": t["icon"], "recommended": bool(t.get("recommended")), "skills": skills, "installed": t["id"] in suite_ids, "needs_repair": repair,
                    "expert": _expert_overview(experts.get(t["id"]), existing),
                    "scenes": [{"id": i, "title": home_titles[i], "exists": i in imported_scenes}
                               for i in t.get("scenes", []) if i in home_titles]})
    return out


def _expert_overview(t: dict[str, Any] | None, existing: dict[str, Expert]) -> dict[str, Any] | None:
    if t is None:
        return None
    row = existing.get(t["id"])
    return {"id": t["id"], "name": t["name"], "avatar": t["avatar"], "tagline": t["tagline"],
            "exists": row is not None, "status": row.status if row else ""}


async def import_suites(session: AsyncSession, ids: list[str], departments: list[str],
                        experts: str = "skip", who: str = "", scenes: bool = False) -> dict[str, Any]:
    """导入选中的行业套件。返回导入 / 升级的技能、新建的套件、跳过的套件、缺的技能，以及新建 / 已有的专家。"""
    by_id = {t["id"]: t for t in templates()}
    unknown = [i for i in ids if i not in by_id]
    if unknown:
        raise ValueError(f"没有这个行业套件：{'、'.join(unknown)}")
    if experts not in EXPERT_MODES:
        raise ValueError("专家导入方式不对")
    imported: list[str] = []
    created: list[str] = []
    existed: list[str] = []
    missing: dict[str, list[str]] = {}
    created_experts: list[str] = []
    existing_experts: list[str] = []
    created_scenes: list[str] = []
    existing_scenes: list[str] = []
    for sid in dict.fromkeys(ids):
        t = by_id[sid]
        for name in t["skills"]:
            folder = _folder(name)
            if folder is not None and name not in imported:
                done = await skill_market.import_folder(session, folder, ORIGIN)
                if done:
                    imported.append(done)
        have = set((await session.scalars(select(SkillPackage.name).where(SkillPackage.name.in_(t["skills"])))).all())
        lacking = [n for n in t["skills"] if n not in have]
        if lacking:
            missing[sid] = lacking
        if experts != "skip" and (et := expert_templates().get(sid)):
            if await _create_expert(session, et, have, departments, publish=experts == "publish", who=who):
                created_experts.append(et["id"])
            else:
                existing_experts.append(et["id"])
        if scenes:
            made, had = await _create_scenes(session, t, departments, who)
            created_scenes += made
            existing_scenes += had
        if await session.get(SkillSuite, sid) is not None:
            existed.append(sid)
            continue
        skills = [n for n in t["skills"] if n in have]
        if not skills:
            continue
        sort = len((await session.scalars(select(SkillSuite.id))).all())
        session.add(SkillSuite(id=sid, name=t["name"], description=t["description"], theme=t["theme"], icon=t["icon"],
                               skills=skills, sort=sort, enabled=True, scope_departments=list(departments)))
        await session.flush()
        created.append(sid)
    await session.commit()
    if imported or created or created_scenes or (created_experts and experts == "publish"):
        config_events.bump()
    return {"imported_skills": imported, "created_suites": created, "existing_suites": existed, "missing_skills": missing,
            "created_experts": created_experts, "existing_experts": existing_experts,
            "created_scenes": created_scenes, "existing_scenes": existing_scenes,
            "home_scenes_enabled": (await home_scene_service.get_settings(session))["enabled"]}


async def _create_scenes(session: AsyncSession, t: dict[str, Any], departments: list[str], who: str) -> tuple[list[str], list[str]]:
    """建这个行业的首页卡片（按模板编号），关联本行业专家（库里有才关联）。已导入过的模板不动。返回（新建的、已有的）模板编号。"""
    by_id = {h["id"]: h for h in HOME_TEMPLATES}
    wanted = [i for i in t.get("scenes", []) if i in by_id]
    have = set((await session.scalars(select(HomeScene.template).where(HomeScene.template.in_(wanted)))).all()) if wanted else set()
    et = expert_templates().get(t["id"])
    expert = et["id"] if et and await session.get(Expert, et["id"]) is not None else ""
    top = (await session.scalar(select(func.max(HomeScene.sort_order)))) or 0
    made: list[str] = []
    for tid in wanted:
        if tid in have:
            continue
        top += 10
        scene = home_scene_service.from_template(by_id[tid], who, top)
        scene.scope_departments = list(departments)
        if expert:
            scene.expert_id, scene.kind = expert, "expert"
        session.add(scene)
        made.append(tid)
    await session.flush()
    return made, [i for i in wanted if i in have]


async def _create_expert(session: AsyncSession, t: dict[str, Any], library: set[str], departments: list[str],
                         publish: bool, who: str, origin: str = ORIGIN, note: str = "导入行业套件") -> bool:
    """建一位行业专家。已有同编号的不动（IT 可能改过），返回 False。和后台「新建 → 发布」走同一套字段和快照。"""
    if await session.get(Expert, t["id"]) is not None:
        return False
    e = Expert(id=t["id"], status="draft", version=0, published={}, updated_by=who,
               scope_departments=list(departments), scope_devices=[])
    expert_registry.apply(e, _expert_fields(t, library, origin))
    session.add(e)
    await session.flush()  # 先有专家这一行，再写版本（外键）
    if publish:
        snap = expert_registry.snapshot(e)
        now = datetime.now(timezone.utc)
        e.version, e.published, e.published_at, e.published_by, e.status = 1, snap, now, who, "published"
        session.add(ExpertVersion(expert_id=e.id, version=1, snapshot=snap, note=note, published_by=who, published_at=now))
        await session.flush()
    return True
