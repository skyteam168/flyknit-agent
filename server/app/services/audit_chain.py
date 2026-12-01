"""
审计日志防篡改：哈希链（docs/audit-chain.md）。

每条审计记录的 row_hash = HMAC(密钥, 上一条的 row_hash + 本条的内容)。改了任何一条的内容、删掉或插入一条，
从那里往后都对不上。密钥由服务端配置里的 secret_key 派生、不在数据库里：只拿到数据库的人改了记录也没法把链重新算对。

为什么写入后由后台「封」而不是写入时就算：服务端可能有几个进程同时写审计，写入时各自接在「当前最后一条」后面
会把链分叉。这里只封写入超过几秒的记录，严格按 id 顺序；封的结果只由数据决定，几个进程同时封算出来的一样，互不干扰。

例行清理删掉过期审计时，记下被删掉的最后一条的哈希（锚点），剩下的第一条要接得上锚点。
"""

from __future__ import annotations

import asyncio
import hashlib
import hmac
import json
import logging
from datetime import datetime, timedelta, timezone
from typing import Any

from sqlalchemy import func, select
from sqlalchemy.exc import IntegrityError
from sqlalchemy.ext.asyncio import AsyncSession, async_sessionmaker

from ..config import get_settings
from ..models import AuditLog
from . import settings_store

log = logging.getLogger("flyknit.audit_chain")

ANCHOR_KEY = "audit_chain"
#: 写入多久之后才封（等同一时刻别的进程的写入都提交了）
SEAL_DELAY = timedelta(seconds=5)
BATCH = 500
INTERVAL_SECONDS = 30

#: 进哈希的字段（顺序固定；以后加字段要升版本号，不能改已有的）
FIELDS = ("id", "device_id", "machine_name", "user_name", "conversation_id", "tool_name", "arguments", "scene", "risk",
          "decision", "status", "summary", "subtask_id", "actor", "grant_id", "task_id", "mcp_source", "occurred_at", "created_at")
VERSION = "v1"


def _key() -> bytes:
    return hmac.new(get_settings().secret_key.encode("utf-8"), b"flyknit-audit-chain-" + VERSION.encode(), hashlib.sha256).digest()


def key_fingerprint() -> str:
    """密钥指纹（不是密钥）：换了 secret_key 时校验能说清是「密钥变了」而不是「被篡改」。"""
    return hashlib.sha256(_key()).hexdigest()[:16]


def _ts(value: datetime | None) -> str:
    if value is None:
        return ""
    if value.tzinfo is None:
        value = value.replace(tzinfo=timezone.utc)  # SQLite 读回来不带时区，存的就是 UTC
    return value.astimezone(timezone.utc).replace(tzinfo=None).isoformat(timespec="microseconds")


def digest(row: AuditLog, prev: str) -> str:
    values: list[Any] = [VERSION, prev]
    for name in FIELDS:
        v = getattr(row, name)
        values.append(_ts(v) if isinstance(v, datetime) or name.endswith("_at") else v)
    payload = json.dumps(values, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    return hmac.new(_key(), payload, hashlib.sha256).hexdigest()


async def _anchor(session: AsyncSession) -> dict:
    return await settings_store.get_value(session, ANCHOR_KEY, {})


async def seal(session: AsyncSession, now: datetime | None = None) -> int:
    """把写入超过几秒、还没封的记录按 id 顺序接到链上。返回封了几条。"""
    now = now or datetime.now(timezone.utc)
    anchor = await _anchor(session)
    if anchor.get("fingerprint") not in (None, key_fingerprint()):
        # 换了密钥：不接着封（接上去的和前面的验不到一起），等 IT 在后台确认
        return 0
    head = await session.scalar(select(AuditLog).where(AuditLog.row_hash != "").order_by(AuditLog.id.desc()).limit(1))
    prev = head.row_hash if head else str(anchor.get("pruned_hash") or "")
    after = head.id if head else int(anchor.get("pruned_through") or 0)
    sealed = 0
    while True:
        rows = (await session.scalars(
            select(AuditLog).where(AuditLog.row_hash == "", AuditLog.id > after, AuditLog.created_at < now - SEAL_DELAY)
            .order_by(AuditLog.id).limit(BATCH))).all()
        if not rows:
            break
        for r in rows:
            r.prev_hash = prev
            r.row_hash = digest(r, prev)
            prev, after = r.row_hash, r.id
        sealed += len(rows)
        await session.commit()
    if sealed and "fingerprint" not in anchor:
        try:
            await settings_store.set_value(session, ANCHOR_KEY, {**anchor, "fingerprint": key_fingerprint()})
        except IntegrityError:
            # 别的进程同时写了（写的是同一个指纹）：不用再写
            await session.rollback()
    return sealed


async def note_pruned(session: AsyncSession, before: datetime) -> None:
    """例行清理要删掉 before 之前的审计：先记下被删的最后一条（已封的）的哈希，剩下的第一条要接得上它。"""
    last = await session.scalar(select(AuditLog).where(AuditLog.created_at < before, AuditLog.row_hash != "")
                                .order_by(AuditLog.id.desc()).limit(1))
    if last is None:
        return
    anchor = await _anchor(session)
    await settings_store.set_value(session, ANCHOR_KEY, {**anchor, "pruned_hash": last.row_hash, "pruned_through": last.id,
                                                         "fingerprint": anchor.get("fingerprint") or key_fingerprint()})


async def restart(session: AsyncSession) -> int:
    """
    IT 确认 secret_key 是有意换的：之前的记录（旧密钥封的）不再核对，从现在的链尾用新密钥接着封。
    返回不再核对的最后一条的 id。这个操作本身写日志（谁、什么时候）。
    """
    head = await session.scalar(select(AuditLog).where(AuditLog.row_hash != "").order_by(AuditLog.id.desc()).limit(1))
    anchor = {"fingerprint": key_fingerprint(), "pruned_hash": head.row_hash if head else "", "pruned_through": head.id if head else 0}
    await settings_store.set_value(session, ANCHOR_KEY, anchor)
    return anchor["pruned_through"]


async def verify(session: AsyncSession) -> dict[str, Any]:
    """
    从头到尾核一遍。结果：
    ok、checked（核过几条）、pending（最近几秒刚写、还没封的）、
    problem：第一处对不上的地方 {id, kind: changed / missing / unsealed, message}；key_changed：密钥换过。
    """
    anchor = await _anchor(session)
    result: dict[str, Any] = {"ok": True, "checked": 0, "pending": 0, "problem": None, "key_changed": False,
                              "pruned_through": anchor.get("pruned_through"), "default_key": get_settings().secret_key == "change-me-to-a-long-random-string"}
    if anchor.get("fingerprint") not in (None, key_fingerprint()):
        result.update(ok=False, key_changed=True, problem={
            "id": None, "kind": "key_changed",
            "message": "服务端的 secret_key 换过，之前的记录是用旧密钥封的，没法用新密钥核对，新记录也暂停封存。"
                       "如果是误改，换回原来的密钥；如果是有意换的，点「从现在重新开始」（之前的记录不再核对）。"})
        return result
    expected = str(anchor.get("pruned_hash") or "")
    last_sealed_id = await session.scalar(select(func.max(AuditLog.id)).where(AuditLog.row_hash != "")) or 0
    after = int(anchor.get("pruned_through") or 0)
    while True:
        rows = (await session.scalars(select(AuditLog).where(AuditLog.id > after).order_by(AuditLog.id).limit(2000))).all()
        if not rows:
            break
        for r in rows:
            after = r.id
            if not r.row_hash:
                if r.id < last_sealed_id:
                    result.update(ok=False, problem={"id": r.id, "kind": "unsealed",
                                                     "message": f"第 {r.id} 条在链的中间却没有封：可能是事后插进来的，或者封的时候被跳过了"})
                    return result
                result["pending"] += 1
                continue
            if digest(r, r.prev_hash) != r.row_hash:
                result.update(ok=False, problem={"id": r.id, "kind": "changed",
                                                 "message": f"第 {r.id} 条的内容和封存时不一样（被改过）"})
                return result
            if r.prev_hash != expected:
                result.update(ok=False, problem={"id": r.id, "kind": "missing",
                                                 "message": f"第 {r.id} 条之前的记录对不上（中间有记录被删掉或插入过）"})
                return result
            expected = r.row_hash
            result["checked"] += 1
    return result


async def run_forever(sessionmaker: async_sessionmaker[AsyncSession]) -> None:
    while True:
        try:
            async with sessionmaker() as session:
                n = await seal(session)
                if n:
                    log.debug("审计哈希链：封了 %d 条", n)
        except asyncio.CancelledError:
            raise
        except Exception:  # noqa: BLE001 —— 封不上下次再封，不能让后台任务退出
            log.exception("审计哈希链：封存失败，稍后重试")
        await asyncio.sleep(INTERVAL_SECONDS)
