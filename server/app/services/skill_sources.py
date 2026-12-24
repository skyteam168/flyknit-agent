"""
推荐技能来源：后台「导入技能 → 推荐来源」里列出的公开技能库（官方和知名的社区仓库）。

为什么要有：以前从链接导入要 IT 自己知道 GitHub 地址，一个仓库还会**全部**导进来；
这里给一份现成的清单，点开先列出里面有哪些技能，IT 勾选了才导入，导入后默认先停用、看过再打开下发。

- 清单在 app/skill_sources.json，随服务端发布，只是地址和说明，不带技能本体；
- 浏览和导入都走技能库原来那套下载和检查（skill_library：路径穿越、可执行文件、体积、数量）；
- subdir 指仓库里的某个目录（例如一个插件目录），只看这个目录下面的技能。
"""

from __future__ import annotations

import io
import json
import zipfile
from functools import lru_cache
from pathlib import Path
from typing import Any

from . import skill_library

FILE = Path(__file__).resolve().parent.parent / "skill_sources.json"
#: 带这些后缀的文件说明技能要在员工电脑上跑脚本（要装对应的运行环境），浏览时标出来
SCRIPT_SUFFIXES = (".py", ".js", ".mjs", ".ts", ".sh", ".ps1", ".bat", ".cmd", ".vbs")


@lru_cache(maxsize=1)
def sources() -> list[dict[str, Any]]:
    return json.loads(FILE.read_text("utf-8"))["sources"]


def only_subdir(data: bytes, subdir: str) -> bytes:
    """
    只留下 zip 里某个目录下面的文件（GitHub 下载的 zip 外面包一层「仓库名-分支/」，也认）。
    技能库原来的 filter_subdir 只认「子目录就是一个技能」，指到插件目录时会把整个仓库的技能都导进来。
    """
    sub = subdir.strip().strip("/")
    if not sub:
        return data
    if any(p in ("", ".", "..") for p in sub.split("/")):
        raise skill_library.SkillError("子目录不合法")
    try:
        zf = zipfile.ZipFile(io.BytesIO(data))
    except zipfile.BadZipFile as exc:
        raise skill_library.SkillError("不是合法的 zip 文件") from exc
    with zf:
        members = skill_library._safe_members(zf)
        names = [m.filename.replace("\\", "/") for m in members]
        first = names[0].split("/", 1)[0] + "/"
        top = first if all(n.startswith(first) for n in names) else ""
        prefix = f"{top}{sub}/"
        buffer = io.BytesIO()
        kept = 0
        with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as out:
            for n, m in zip(names, members):
                if n.startswith(prefix):
                    out.writestr(n[len(top):], zf.read(m))
                    kept += 1
    if not kept:
        raise skill_library.SkillError(f"仓库里没有 {sub} 这个目录")
    return buffer.getvalue()


def parse(data: bytes, subdir: str) -> list[skill_library.ParsedSkill]:
    return skill_library.parse_packages(only_subdir(data, subdir))


def describe(skills: list[skill_library.ParsedSkill], library: dict[str, str]) -> list[dict[str, Any]]:
    """浏览结果：每个技能的名字、说明、文件数、带不带脚本、库里是不是已经有同名的（library：名字 → 来源）。"""
    return [{
        "name": s.name,
        "description": s.description[:500],
        "version": s.version,
        "file_count": len(s.files),
        "scripts": sorted({Path(f).suffix.lower() for f in s.files if f.lower().endswith(SCRIPT_SUFFIXES)}),
        "exists": s.name in library,
        "existing_origin": library.get(s.name, ""),
    } for s in skills]
