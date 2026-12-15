"""
技能广场（docs/skill-market.md）：技能分类、技能套件、内置技能。

- 分类：固定的几类，IT 在后台给公司技能库里的技能选；没选的员工端按名字和说明自动归类。
- 套件：IT 把几个技能打成一包，员工一键全部安装。下发时只留这台电脑看得到的技能（范围照旧按技能自己的算），
  一个都看不到的套件不下发。
- 内置技能：随服务端发布的技能（app/builtin_skills/），启动时导入公司技能库；IT 改过的不覆盖。
"""

from __future__ import annotations

import io
import logging
import re
import zipfile
from pathlib import Path
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..models import Device, SkillPackage, SkillSuite
from . import item_scope, plugin_scope, skill_library

log = logging.getLogger("flyknit.skill_market")

#: 分类（键给员工端翻译用，值是后台显示的中文）
CATEGORIES: dict[str, str] = {
    "office": "Office 办公",
    "data": "数据分析",
    "writing": "写作文案",
    "design": "图片设计",
    "research": "资讯研究",
    "production": "生产管理",
    "dev": "开发编程",
    "other": "其他",
}

#: 套件封面配色
THEMES = ("indigo", "teal", "amber", "rose", "sky", "violet", "emerald", "slate")
ICONS = ("package", "briefcase", "factory", "chart", "pen", "palette", "code", "search", "users", "truck", "shield", "book")

BUILTIN_DIR = Path(__file__).resolve().parents[1] / "builtin_skills"
BUILTIN_ORIGIN = "内置"
SUITE_ID = re.compile(r"^[a-z0-9][a-z0-9-]{1,39}$")


def clean_category(value: str | None) -> str:
    value = (value or "").strip()
    if value and value not in CATEGORIES:
        raise ValueError(f"不认识的分类：{value}")
    return value


def suite_out(row: SkillSuite) -> dict[str, Any]:
    return {"id": row.id, "name": row.name, "description": row.description, "theme": row.theme, "icon": row.icon,
            "skills": list(row.skills or []), "sort": row.sort, "enabled": row.enabled,
            "scope_departments": list(row.scope_departments or [])}


async def client_suites(session: AsyncSession, device: Device) -> list[dict[str, Any]]:
    """这台电脑看得到的套件：部门范围对得上，且只留它能装的技能；一个都装不了的不下发。"""
    rows = (await session.scalars(select(SkillSuite).where(SkillSuite.enabled.is_(True))
                                  .order_by(SkillSuite.sort, SkillSuite.name))).all()
    if not rows:
        return []
    visible_plugins = await plugin_scope.visible_ids(session, device)
    skills = (await session.scalars(select(SkillPackage).where(SkillPackage.enabled.is_(True)))).all()
    can_install = {s.name for s in skills if item_scope.visible(s, device, visible_plugins)}
    out = []
    for row in rows:
        depts = list(row.scope_departments or [])
        if depts and (device.department or "") not in depts:
            continue
        names = [n for n in (row.skills or []) if n in can_install]
        if names:
            out.append({"id": row.id, "name": row.name, "description": row.description, "theme": row.theme,
                        "icon": row.icon, "skills": names})
    return out


# ---------- 内置技能 ----------

def _zip_dir(root: Path) -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as out:
        for path in sorted(root.rglob("*")):
            if path.is_file() and "__pycache__" not in path.parts:
                out.write(path, f"{root.name}/{path.relative_to(root).as_posix()}")
    return buffer.getvalue()


def _version_tuple(v: str) -> tuple[int, ...]:
    return tuple(int(x) for x in re.findall(r"\d+", v or "")) or (0,)


async def import_folder(session: AsyncSession, folder: Path, origin: str, skip: set[str] | None = None) -> str | None:
    """
    把一个技能文件夹导入公司技能库（不提交）：没有的新建；同来源的旧版本升级；
    别的来源（IT 上传 / 改过）或版本不更新的不动。返回导入 / 升级了的名字，没动返回 None。

    例外：库里有这条记录、但服务器上的技能包文件不在了（数据库是从别的机器搬来的、data 目录没跟着拷，
    或者换了磁盘 / 容器），员工端下载会报「技能包文件丢失」。这时不管来源和版本都用随服务端发布的这份补上，
    否则「已经导入过」会一直挡着、怎么导入都修不好。
    """
    try:
        parsed = skill_library.parse_packages(_zip_dir(folder))[0]
    except skill_library.SkillError as exc:
        log.error("技能 %s 不合法：%s", folder.name, exc)
        return None
    if parsed.name in (skip or set()):
        return None
    meta, _ = skill_library.split_frontmatter((folder / "SKILL.md").read_text("utf-8"))
    existing = await session.get(SkillPackage, parsed.name)
    storage = skill_library.storage_dir(Path(get_settings().data_dir))
    path = storage / f"{parsed.name}.zip"
    repair = existing is not None and not path.exists()
    if existing is not None and not repair and (existing.origin != origin
                                                or _version_tuple(existing.version) >= _version_tuple(parsed.version)):
        return None
    if repair:
        log.warning("技能 %s 的技能包文件不在了（%s），用随服务端发布的版本补上", parsed.name, path)
        existing.origin = origin
    path.write_bytes(parsed.data)
    row = existing or SkillPackage(name=parsed.name, origin=origin)
    row.description, row.version, row.author = parsed.description, parsed.version, parsed.author
    row.size, row.file_count = len(parsed.data), len(parsed.files)
    if not row.category:
        row.category = meta.get("category", "") if meta.get("category", "") in CATEGORIES else ""
    if existing is None:
        session.add(row)
    await session.flush()
    return parsed.name


async def seed_builtin(session: AsyncSession, root: Path | None = None) -> list[str]:
    """
    把随服务端发布的技能导入公司技能库。新的导入；内置的旧版本升级；IT 删了的不会再加回来（记在设置里），
    IT 改过（来源不再是「内置」）的不动。返回这次导入 / 升级了的名字。
    """
    from . import settings_store

    root = root or BUILTIN_DIR
    if not root.is_dir():
        return []
    removed = set((await settings_store.get_value(session, "builtin_skills_removed", {"names": []})).get("names") or [])
    done: list[str] = []
    for folder in sorted(p for p in root.iterdir() if p.is_dir() and (p / "SKILL.md").is_file()):
        name = await import_folder(session, folder, BUILTIN_ORIGIN, skip=removed)
        if name:
            done.append(name)
    if done:
        await session.commit()
        log.info("内置技能已导入 / 升级：%s", "、".join(done))
    return done


async def note_removed(session: AsyncSession, name: str) -> None:
    """IT 删了一个内置技能：记下来，以后启动不再加回来。"""
    from . import settings_store

    value = await settings_store.get_value(session, "builtin_skills_removed", {"names": []})
    names = set(value.get("names") or [])
    if name not in names:
        names.add(name)
        await settings_store.set_value(session, "builtin_skills_removed", {"names": sorted(names)})
