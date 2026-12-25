"""
跨电脑同步第三期：对话记录（docs/roaming.md「对话记录」）。

一个对话一份快照（员工端拼好的 JSON：标题等少数字段 + 全部消息），gzip 后用服务器密钥加密存，摘要按原文算。
- 只有 roaming 和 roaming_chats 都开着的电脑能读写（memory 那样两台都开才互相看到）；
- 写回带 base（员工端上次同步时的摘要）：服务端现在的不是 base 就回冲突，员工端拉下来合并后再写，谁的消息都不丢；
- 删除（员工放进回收站）留墓碑；墓碑上可以再写（另一台改过 = 员工还要这个对话）；
- 每人最多 MAX_CHATS 个（含墓碑，满了先清最早的墓碑）、一个对话不超过 MAX_CHAT_BYTES、总量不超过 MAX_PERSON_BYTES。
服务端不解析消息内容（不看聊天正文），只查外形；后台没有读这张表的接口。
"""

from __future__ import annotations

import gzip
import hashlib
import json
import logging
import re
from typing import Any

from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..crypto import _fernet
from ..models import Device, PersonChat
from . import device_security
from .roaming_service import SETTING, RoamingError

log = logging.getLogger("flyknit.roaming")

CHATS_SETTING = "roaming_chats"
MAX_CHATS = 5000
#: 一个对话的快照上限（原文）。员工端会把过长的工具输出截短再传
MAX_CHAT_BYTES = 8 * 1024 * 1024
#: 一个人所有对话加起来的上限（原文）
MAX_PERSON_BYTES = 1024 * 1024 * 1024
_ID = re.compile(r"^[A-Za-z0-9_\-]{1,64}$")


class ChatConflict(Exception):
    """服务端现在的不是员工端以为的那份：员工端先拉下来合并。"""

    def __init__(self, digest: str):
        super().__init__(digest)
        self.digest = digest


async def enabled(session: AsyncSession, device: Device) -> bool:
    effective = await device_security.effective_for(session, device)
    return bool(effective.get(SETTING, {}).get("value")) and bool(effective.get(CHATS_SETTING, {}).get("value"))


def digest(data: str) -> str:
    return hashlib.sha256(data.encode("utf-8")).hexdigest()


def _seal(data: str) -> str:
    return _fernet().encrypt(gzip.compress(data.encode("utf-8"))).decode("ascii")


def _open(token: str) -> str:
    return gzip.decompress(_fernet().decrypt(token.encode("ascii"))).decode("utf-8")


def check_id(chat_id: str) -> None:
    if not _ID.match(chat_id or ""):
        raise RoamingError("对话 ID 不对")


def _check(chat_id: str, data: str) -> None:
    check_id(chat_id)
    if len(data.encode("utf-8")) > MAX_CHAT_BYTES:
        raise RoamingError("这个对话太大，不同步")
    try:
        parsed = json.loads(data)
    except ValueError as exc:
        raise RoamingError("内容看不懂") from exc
    if not isinstance(parsed, dict) or parsed.get("id") != chat_id or not isinstance(parsed.get("messages"), list):
        raise RoamingError("内容看不懂")


async def index(session: AsyncSession, person: str) -> list[PersonChat]:
    """只给 ID、摘要、删没删（不解密），员工端据此决定拉哪些。"""
    rows = await session.scalars(select(PersonChat).where(PersonChat.person_key == person).order_by(PersonChat.id))
    return list(rows.all())


async def get(session: AsyncSession, person: str, chat_id: str) -> tuple[PersonChat, str] | None:
    check_id(chat_id)
    row = await session.scalar(select(PersonChat).where(PersonChat.person_key == person, PersonChat.chat_id == chat_id))
    if row is None:
        return None
    if row.deleted:
        return row, ""
    try:
        return row, _open(row.data)
    except Exception:  # noqa: BLE001 — 密钥换过等：当作没有，员工端本机那份会再传上来
        log.warning("同步的对话解不开（密钥换过？） id=%s", row.id)
        return None


async def _make_room(session: AsyncSession, person: str, extra: int, new: bool) -> None:
    rows = await index(session, person)
    if new and len(rows) >= MAX_CHATS:
        tombs = sorted((r for r in rows if r.deleted), key=lambda r: (r.updated_at is None, r.updated_at, r.id))
        drop = tombs[: len(rows) - MAX_CHATS + 1]
        if len(rows) - len(drop) >= MAX_CHATS:
            raise RoamingError(f"每人最多同步 {MAX_CHATS} 个对话")
        for r in drop:
            await session.delete(r)
        await session.flush()
    total = await session.scalar(select(func.coalesce(func.sum(PersonChat.size), 0)).where(PersonChat.person_key == person)) or 0
    if total + extra > MAX_PERSON_BYTES:
        raise RoamingError("服务器上你的对话记录已经太多了，清理回收站或旧对话后再同步")


async def put(session: AsyncSession, device: Device, person: str, chat_id: str, data: str, base: str) -> PersonChat:
    _check(chat_id, data)
    row = await session.scalar(select(PersonChat).where(PersonChat.person_key == person, PersonChat.chat_id == chat_id))
    current = "" if row is None or row.deleted else row.digest
    if current != (base or ""):
        raise ChatConflict(current)
    size = len(data.encode("utf-8"))
    if row is None:
        await _make_room(session, person, size, new=True)
        row = PersonChat(person_key=person, chat_id=chat_id)
        session.add(row)
    else:
        await _make_room(session, person, size - (row.size or 0), new=False)
    row.data = _seal(data)
    row.digest = digest(data)
    row.size = size
    row.deleted = False
    row.device_id = device.id
    await session.commit()
    return row


async def delete(session: AsyncSession, device: Device, person: str, chat_id: str) -> None:
    check_id(chat_id)
    row = await session.scalar(select(PersonChat).where(PersonChat.person_key == person, PersonChat.chat_id == chat_id))
    if row is None or row.deleted:
        return
    row.data = ""
    row.digest = ""
    row.size = 0
    row.deleted = True
    row.device_id = device.id
    await session.commit()


def index_out(row: PersonChat) -> dict[str, Any]:
    return {"id": row.chat_id, "digest": row.digest, "deleted": row.deleted, "updated_at": row.updated_at}
