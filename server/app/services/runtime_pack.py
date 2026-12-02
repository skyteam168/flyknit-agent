"""
运行环境包（docs/runtime-pack.md）：IT 上传便携版 Python / Node.js / Git，员工端自动下载到自己的用户目录、
加到 FlyknitBuddy 启动的命令的 PATH 最前面。

为什么：很多员工电脑没装 Python / Node，AI 写了脚本跑不了，只好换别的办法绕，结果又慢又不可靠；
Windows 自带的 python.exe 还是个「去应用商店安装」的空壳，AI 以为有、一跑就报错。

只存在服务器上（data_dir/runtimes/），员工端用设备令牌下载、按 SHA-256 核对。总开关默认关。
这里只管「有哪些、在哪下」；能不能运行脚本、装包照旧由员工端的命令分级和确认决定，运行环境不放宽任何规则。
"""

from __future__ import annotations

import hashlib
import re
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, BinaryIO

from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from . import settings_store

KEY = "runtime_pack"
MAX_BYTES = 300 * 1024 * 1024

#: 认得的运行环境：员工端把 bin 里的目录加进 PATH，装好后要能在这些目录里找到 exe
KNOWN: dict[str, dict[str, Any]] = {
    "python": {"title": "Python", "bin": ["", "Scripts"], "exe": "python.exe",
               "hint": "python-build-standalone 的 install_only 包（.tar.gz，自带 pip），或官方 embeddable zip"},
    "node": {"title": "Node.js", "bin": [""], "exe": "node.exe", "hint": "官方 Windows 64 位 zip（node-v22.x-win-x64.zip，自带 npm / npx）"},
    "git": {"title": "Git", "bin": ["cmd"], "exe": "git.exe", "hint": "MinGit 64 位 zip（Git for Windows 的精简版）"},
}

VERSION_RE = re.compile(r"^[0-9A-Za-z][0-9A-Za-z.\-_+]{0,39}$")
DEFAULT: dict[str, Any] = {"enabled": False, "pip_index": "", "npm_registry": "", "items": {}}


def storage_dir() -> Path:
    d = Path(get_settings().data_dir) / "runtimes"
    d.mkdir(parents=True, exist_ok=True)
    return d


def file_format(filename: str) -> str:
    name = filename.lower()
    if name.endswith(".zip"):
        return "zip"
    if name.endswith(".tar.gz") or name.endswith(".tgz"):
        return "tar.gz"
    raise ValueError("只支持 .zip 或 .tar.gz")


def check_mirror(url: str) -> str:
    url = (url or "").strip()
    if url and not re.fullmatch(r"https?://[^\s\"'<>]{3,300}", url):
        raise ValueError("镜像地址要以 http:// 或 https:// 开头")
    return url


async def get(session: AsyncSession) -> dict[str, Any]:
    v = await settings_store.get_value(session, KEY, DEFAULT)
    return {**DEFAULT, **v, "items": dict(v.get("items") or {})}


async def put(session: AsyncSession, value: dict[str, Any]) -> None:
    await settings_store.set_value(session, KEY, value)


async def save_upload(session: AsyncSession, name: str, version: str, filename: str, src: BinaryIO, who: str) -> dict[str, Any]:
    """收下上传的包：边写边算 SHA-256，超过上限就删掉报错。同一种只留一个版本，旧文件删掉。"""
    if name not in KNOWN:
        raise ValueError("只支持 Python、Node.js、Git")
    version = version.strip()
    if not VERSION_RE.fullmatch(version):
        raise ValueError("版本号只能用字母、数字和 . - _ +，比如 3.13.1")
    fmt = file_format(filename)
    target = storage_dir() / f"{name}-{version}.{fmt}"
    tmp = target.with_suffix(target.suffix + ".part")
    sha = hashlib.sha256()
    size = 0
    try:
        with tmp.open("wb") as out:
            while chunk := src.read(1024 * 1024):
                size += len(chunk)
                if size > MAX_BYTES:
                    raise ValueError("文件太大（最大 300 MB）")
                sha.update(chunk)
                out.write(chunk)
        if size == 0:
            raise ValueError("文件是空的")
        tmp.replace(target)
    except Exception:
        tmp.unlink(missing_ok=True)
        raise
    conf = await get(session)
    old = conf["items"].get(name)
    if old and old.get("file") != target.name:
        (storage_dir() / old["file"]).unlink(missing_ok=True)
    conf["items"][name] = {"version": version, "file": target.name, "format": fmt, "sha256": sha.hexdigest(), "size": size,
                           "uploaded_by": who, "uploaded_at": datetime.now(timezone.utc).isoformat()}
    await put(session, conf)
    return conf["items"][name]


async def remove(session: AsyncSession, name: str) -> bool:
    conf = await get(session)
    item = conf["items"].pop(name, None)
    if item is None:
        return False
    (storage_dir() / item["file"]).unlink(missing_ok=True)
    await put(session, conf)
    return True


def file_for(conf: dict[str, Any], name: str) -> Path | None:
    item = conf["items"].get(name)
    if not conf.get("enabled") or not item:
        return None
    path = storage_dir() / item["file"]
    return path if path.is_file() else None


def client_manifest(conf: dict[str, Any]) -> dict[str, Any]:
    """给员工端的清单（随 /client/config 下发）。关着时只有 enabled=false。"""
    if not conf.get("enabled"):
        return {"enabled": False}
    items = []
    for name, item in conf["items"].items():
        if name not in KNOWN or not (storage_dir() / item["file"]).is_file():
            continue
        spec = KNOWN[name]
        items.append({"name": name, "title": spec["title"], "version": item["version"], "format": item["format"],
                      "sha256": item["sha256"], "size": item["size"], "bin": spec["bin"], "exe": spec["exe"],
                      "url": f"api/v1/runtimes/{name}/file"})
    return {"enabled": True, "pip_index": conf.get("pip_index") or "", "npm_registry": conf.get("npm_registry") or "", "items": items}
