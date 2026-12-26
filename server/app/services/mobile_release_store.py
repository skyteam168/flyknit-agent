"""手机 App 安装包存在哪、哪个版本是最新（审计 P1-03 从 routers/mobile_releases 挪来）。

上传、发布接口仍在 routers/mobile_releases；产品页（routers/landing）和手机端（routers/mobile）只要「最新版本、下载地址」。
"""

from __future__ import annotations

import logging
from pathlib import Path

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..models import MobileRelease

log = logging.getLogger("flyknit.mobile")

DOWNLOAD_PREFIX = "/api/v1/mobile/app/"


def apk_dir() -> Path:
    path = Path(get_settings().data_dir) / "mobile_releases"
    path.mkdir(parents=True, exist_ok=True)
    return path


def apk_path(r: MobileRelease) -> Path:
    return apk_dir() / f"{r.sha256}.apk"


def download_path(r: MobileRelease) -> str:
    return f"{DOWNLOAD_PREFIX}{r.download_token}/FlyknitBuddy-{r.version_name}.apk"


async def latest(session: AsyncSession) -> MobileRelease | None:
    """已发布、安装包还在的版本里 version_code 最大的那个。"""
    rows = (await session.scalars(
        select(MobileRelease).where(MobileRelease.published.is_(True)).order_by(MobileRelease.version_code.desc())
    )).all()
    for r in rows:
        if apk_path(r).exists():
            return r
        log.error("手机 App %s 的安装包文件丢失，暂不下发", r.version_name)
    return None
