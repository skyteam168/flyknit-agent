"""
管理端登录的失败次数限制，防在线爆破密码。

同一个用户名 10 分钟内错 5 次、或同一个来源地址错 50 次（服务器在反向代理后面时所有人共用一个地址，不能太紧），就先挡 10 分钟。
失败记录存在数据库（login_failures 表）：以前在进程内存里，开多个 worker 时每个进程各数各的，
爆破上限变成 N 倍，重启也清零（审计 P1-04）。只存「用户名 / 地址 + 时间」，不存密码；过了窗口的顺手删掉。
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone

from sqlalchemy import delete, func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import LoginFailure

WINDOW_SECONDS = 600
MAX_PER_USER = 5
MAX_PER_IP = 50


def _keys(username: str, ip: str) -> list[tuple[str, int]]:
    keys = [(f"u:{username.strip().lower()}"[:160], MAX_PER_USER)]
    if ip:
        keys.append((f"ip:{ip}"[:160], MAX_PER_IP))
    return keys


def _since() -> datetime:
    return datetime.now(timezone.utc) - timedelta(seconds=WINDOW_SECONDS)


async def blocked(session: AsyncSession, username: str, ip: str) -> bool:
    since = _since()
    for key, limit in _keys(username, ip):
        n = await session.scalar(select(func.count()).select_from(LoginFailure)
                                 .where(LoginFailure.key == key, LoginFailure.at > since))
        if (n or 0) >= limit:
            return True
    return False


async def failed(session: AsyncSession, username: str, ip: str) -> None:
    # 过了窗口的没用了：每次记失败时删掉，表不会一直涨（有人拿随机用户名刷也一样）
    await session.execute(delete(LoginFailure).where(LoginFailure.at <= _since()))
    now = datetime.now(timezone.utc)
    session.add_all([LoginFailure(key=key, at=now) for key, _ in _keys(username, ip)])
    await session.commit()


async def succeeded(session: AsyncSession, username: str) -> None:
    """登录成功清掉这个用户名的失败记录。来源地址的不清：同一处试别的号照样要数。"""
    await session.execute(delete(LoginFailure).where(LoginFailure.key == _keys(username, "")[0][0]))
    await session.commit()


def reset() -> None:
    """测试用。失败记录在数据库里，每个用例换了库，不用清。"""
