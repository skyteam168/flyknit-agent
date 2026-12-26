"""员工端安装包存在哪、哪个版本是最新（审计 P1-03 从 routers/releases 挪来）。

上传、发布这些接口仍在 routers/releases；落地页（routers/landing）和运维代理（routers/agents）
只要「最新版本、文件在哪」，原来直接 import 发布路由里的私有函数。
"""

from __future__ import annotations

from pathlib import Path

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..models import ClientRelease, PlatformRelease
from . import versions

#: 员工端的系统。windows 在 client_releases（运维代理、安装包都靠它），Mac 两种芯片在 client_platform_releases
WINDOWS = "windows"
MAC_PLATFORMS = ("macos-arm64", "macos-x64")
PLATFORMS = (WINDOWS, *MAC_PLATFORMS)

#: 安装程序外壳，在发布出来的 FlyknitBuddy 文件夹里（publish-client.ps1 放进去）
SETUP_EXE = "FlyknitSetup.exe"

Release = ClientRelease | PlatformRelease


def release_dir() -> Path:
    path = Path(get_settings().data_dir) / "releases"
    path.mkdir(parents=True, exist_ok=True)
    return path


def release_path(release: Release) -> Path:
    return release_dir() / f"{release.sha256}.zip"


async def latest_release(session: AsyncSession, platform: str = WINDOWS) -> Release | None:
    """已发布的版本里最新的那个。按版本号比，不按上传时间——补传一个旧版本不该变成「最新」。"""
    if platform == WINDOWS:
        rows = await session.scalars(select(ClientRelease).where(ClientRelease.published.is_(True)))
    else:
        rows = await session.scalars(select(PlatformRelease).where(
            PlatformRelease.published.is_(True), PlatformRelease.platform == platform))
    newest: Release | None = None
    for row in rows:
        if newest is None or versions.is_newer(row.version, newest.version):
            newest = row
    return newest
