"""
行业套件（docs/skill-market.md「行业套件」）：随服务端发布的电商 / 外贸 / 设计三套技能 + 套件模板。

- **不自动导入**：启动时不碰（和内置技能不同），IT 在后台「技能套件 → 导入行业套件」点了才导入，保持向后兼容。
- 导入 = 把套件用到的技能放进公司技能库（来源「行业套件」）+ 建套件（可选只给某些部门）。
  已有的同名技能：来源也是「行业套件」且版本更旧的升级，其余（IT 自己上传的、改过的）不动；
  已有的同编号套件不动（IT 可能改过里面的技能和范围），只报告「已有」。
- 套件里引用的内置技能（比如图片处理）从公司技能库里找，IT 删掉了就不放进套件，并在结果里说明。
- 员工端看得到什么照旧走 skill_market.client_suites：套件的部门范围 + 每个技能自己的使用范围。
"""

from __future__ import annotations

import json
from functools import lru_cache
from pathlib import Path
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import SkillPackage, SkillSuite
from . import config_events, skill_market

ROOT = Path(__file__).resolve().parents[1] / "industry_suites"
ORIGIN = "行业套件"


@lru_cache(maxsize=1)
def templates() -> list[dict[str, Any]]:
    data = json.loads((ROOT / "suites.json").read_text("utf-8"))
    return data["suites"]


def _folder(name: str) -> Path | None:
    folder = ROOT / "skills" / name
    return folder if (folder / "SKILL.md").is_file() else None


async def overview(session: AsyncSession) -> list[dict[str, Any]]:
    """后台看：每个行业套件里有哪些技能、公司技能库里有没有、套件建过没有。"""
    names = {n for t in templates() for n in t["skills"]}
    rows = {r.name: r for r in (await session.scalars(select(SkillPackage).where(SkillPackage.name.in_(names)))).all()}
    suite_ids = set((await session.scalars(select(SkillSuite.id))).all())
    out = []
    for t in templates():
        skills = []
        for n in t["skills"]:
            row = rows.get(n)
            skills.append({"name": n, "bundled": _folder(n) is not None, "in_library": row is not None,
                           "origin": row.origin if row else "", "version": row.version if row else ""})
        out.append({"id": t["id"], "name": t["name"], "description": t["description"], "theme": t["theme"],
                    "icon": t["icon"], "skills": skills, "installed": t["id"] in suite_ids})
    return out


async def import_suites(session: AsyncSession, ids: list[str], departments: list[str]) -> dict[str, Any]:
    """导入选中的行业套件。返回导入 / 升级的技能、新建的套件、跳过的套件和缺的技能。"""
    by_id = {t["id"]: t for t in templates()}
    unknown = [i for i in ids if i not in by_id]
    if unknown:
        raise ValueError(f"没有这个行业套件：{'、'.join(unknown)}")
    imported: list[str] = []
    created: list[str] = []
    existed: list[str] = []
    missing: dict[str, list[str]] = {}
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
    if imported or created:
        config_events.bump()
    return {"imported_skills": imported, "created_suites": created, "existing_suites": existed, "missing_skills": missing}
