"""
内置专家库（docs/expert-library.md）：随服务端发布的一批通用专家和专家团（团队），IT 在后台「专家 → 导入专家库」挑着导入。

- **不自动导入**：启动时不碰，IT 点了才建，保持向后兼容；接口和后台都只有管理端能用。
- 专家：写名片、工作方式、知识、示例、优先技能（只填公司技能库里有的）；部分专家带 read_only / disallowed_tools，
  都是收紧，不放宽任何权限（专家只做减法，确认、审计照旧）。已有同编号的专家（IT 建过 / 改过）不动，只报告。
- 专家团：导入成普通的 IT 团队（source=it），按使用范围下发；成员和队长都要是**已发布**的专家，
  有一位没发布（只建了草稿、被下线）就不建这个团，报告原因。已有同名的 IT 团队不动。
  选了专家团会顺带导入它用到的专家（不然团建不起来）。团队模式开没开照旧由安全中心「团队」决定。
- 使用范围：新建的专家和专家团只给选中的部门（空 = 全公司），员工端照旧在服务端按范围过滤。
"""

from __future__ import annotations

import json
import secrets
from functools import lru_cache
from pathlib import Path
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Expert, SkillPackage, Team
from . import config_events
from .industry_suite_service import _create_expert

ROOT = Path(__file__).resolve().parents[1] / "expert_library"
ORIGIN = "专家库"
MODES = ("publish", "draft")


@lru_cache(maxsize=1)
def library() -> dict[str, Any]:
    return json.loads((ROOT / "experts.json").read_text("utf-8"))


def experts() -> dict[str, dict[str, Any]]:
    return {e["id"]: e for e in library()["experts"]}


def teams() -> dict[str, dict[str, Any]]:
    return {t["key"]: t for t in library()["teams"]}


def team_experts(t: dict[str, Any]) -> list[str]:
    """这个团用到的专家：队长（可以没有）+ 成员，按顺序。"""
    ids = [t["leader"]] if t.get("leader") else []
    return ids + [m["expert"] for m in t["members"]]


async def _it_team_names(session: AsyncSession) -> set[str]:
    rows = await session.scalars(select(Team.name).where(Team.source == "it", Team.dissolved_at.is_(None)))
    return set(rows.all())


async def overview(session: AsyncSession) -> dict[str, Any]:
    """后台看：专家库里有哪些专家和专家团，公司里有没有（专家按编号、团按同名 IT 团队）。"""
    lib = experts()
    rows = {e.id: e for e in (await session.scalars(select(Expert).where(Expert.id.in_(list(lib))))).all()}
    names = await _it_team_names(session)
    out_experts = []
    for e in lib.values():
        row = rows.get(e["id"])
        out_experts.append({
            "id": e["id"], "name": e["name"], "avatar": e["avatar"], "tagline": e["tagline"], "category": e["category"],
            "tags": e.get("tags", []), "read_only": bool(e.get("read_only")), "examples": e.get("examples", [])[:3],
            "exists": row is not None, "status": row.status if row else "",
        })
    out_teams = [{
        "key": t["key"], "name": t["name"], "icon": t["icon"], "description": t["description"],
        "leader": t.get("leader", ""), "members": [{"expert": m["expert"], "note": m.get("note", "")} for m in t["members"]],
        "examples": t.get("examples", []), "exists": t["name"] in names,
    } for t in teams().values()]
    return {"categories": library()["categories"], "experts": out_experts, "teams": out_teams}


async def import_library(session: AsyncSession, expert_ids: list[str], team_keys: list[str], mode: str,
                         departments: list[str], who: str) -> dict[str, Any]:
    """导入选中的专家和专家团。返回新建 / 已有的专家，新建 / 已有 / 没建成的专家团。"""
    lib, tlib = experts(), teams()
    unknown = [i for i in expert_ids if i not in lib] + [k for k in team_keys if k not in tlib]
    if unknown:
        raise ValueError(f"专家库里没有：{'、'.join(unknown)}")
    if mode not in MODES:
        raise ValueError("专家导入方式不对")
    picked_teams = list(dict.fromkeys(team_keys))
    wanted = list(dict.fromkeys(list(expert_ids) + [i for k in picked_teams for i in team_experts(tlib[k])]))
    skills = set((await session.scalars(select(SkillPackage.name))).all())
    created, existing = [], []
    for eid in wanted:
        if await _create_expert(session, lib[eid], skills, departments, publish=mode == "publish", who=who,
                                origin=ORIGIN, note="导入专家库"):
            created.append(eid)
        else:
            existing.append(eid)

    created_teams, existing_teams, skipped_teams = [], [], {}
    names = await _it_team_names(session)
    for key in picked_teams:
        t = tlib[key]
        if t["name"] in names:
            existing_teams.append(key)
            continue
        ids = team_experts(t)
        rows = {e.id: e for e in (await session.scalars(select(Expert).where(Expert.id.in_(ids)))).all()}
        not_ready = [lib[i]["name"] for i in ids if i not in rows or rows[i].status != "published"]
        if not_ready:
            skipped_teams[key] = f"这些专家还没发布：{'、'.join(not_ready)}"
            continue
        session.add(Team(
            id="tm_" + secrets.token_hex(8), name=t["name"], description=t["description"], icon=t["icon"],
            leader_note=t.get("leader_note", ""), members=[{"expert_id": m["expert"], "note": m.get("note", "")} for m in t["members"]],
            model_id=None, disabled_tools=list(t.get("disabled_tools", [])), read_only=bool(t.get("read_only")),
            source="it", owner_device_id=None, owner_name="IT", department="",
            scope_departments=list(departments), scope_devices=[],
            leader_expert_id=t.get("leader", ""), examples=list(t.get("examples", []))[:5],
        ))
        names.add(t["name"])
        created_teams.append(key)
    await session.commit()
    if created_teams or (created and mode == "publish"):
        config_events.bump()
    return {"created_experts": created, "existing_experts": existing,
            "created_teams": created_teams, "existing_teams": existing_teams, "skipped_teams": skipped_teams}
