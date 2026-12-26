"""
子代理登记（审计 A-03）：员工端每个子代理（spawn_agent）跑完报一次数字，后台能看到谁开了子代理、结果怎样、花了多少。

- 只有这台电脑的安全设置「子代理」（subagents，默认关）开着才收：开关在服务端查，员工端报上来也不认；
- 只存状态和数字，不收任务说明和回答（对话正文不出员工电脑）；
- 和专家子任务分开：子代理不经服务端派遣、不按子任务限额，用量照常按设备和场景计（gateway）；
- 和审计日志保留一样久（housekeeping）。
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from typing import Any

from sqlalchemy import desc, func, select
from sqlalchemy.exc import IntegrityError
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device, SubagentRun
from . import device_security

STATUSES = ("completed", "partial", "failed", "cancelled", "timed_out")
CONTEXTS = ("fork", "fresh")
#: 一个子代理最多 15 分钟、预算几十万 token：超出很多的当成乱报，截到这里
MAX_TOKENS = 50_000_000
MAX_DURATION_MS = 24 * 3600 * 1000


def _on(security: dict[str, Any], key: str) -> bool:
    item = security.get(key)
    value = item.get("value") if isinstance(item, dict) else item
    return bool(value)


async def enabled_for(session: AsyncSession, device: Device) -> bool:
    return _on(await device_security.effective_for(session, device), "subagents")


def _clamp(value: Any, top: int) -> int:
    try:
        n = int(value or 0)
    except (TypeError, ValueError):
        return 0
    return max(0, min(n, top))


async def record(session: AsyncSession, device: Device, data: dict[str, Any]) -> bool:
    """登记一次子代理。开关关着、状态不认识时不记，返回 False。"""
    if not await enabled_for(session, device):
        return False
    status = str(data.get("status") or "")
    if status not in STATUSES:
        return False
    ref = str(data.get("id") or "")[:64]
    if not ref:
        return False
    values = dict(
        machine_name=device.machine_name or "", user_name=device.user_name or "", department=device.department or "",
        conversation_id=str(data.get("conversation_id") or "")[:64], run_id=str(data.get("run_id") or "")[:64],
        context=str(data.get("context") or "") if data.get("context") in CONTEXTS else "",
        read_only=bool(data.get("read_only", True)), status=status, error_code=str(data.get("error_code") or "")[:48],
        tool_calls=_clamp(data.get("tool_calls"), 100_000), tool_failures=_clamp(data.get("tool_failures"), 100_000),
        prompt_tokens=_clamp(data.get("prompt_tokens"), MAX_TOKENS),
        completion_tokens=_clamp(data.get("completion_tokens"), MAX_TOKENS),
        token_cap=_clamp(data.get("token_cap"), MAX_TOKENS), duration_ms=_clamp(data.get("duration_ms"), MAX_DURATION_MS),
    )
    device_id = device.id
    for _ in range(2):  # 同一个子代理两次上报撞上唯一约束时，回滚后按「改」再来一次
        row = await session.scalar(select(SubagentRun).where(SubagentRun.device_id == device_id, SubagentRun.run_ref == ref))
        if row is None:
            session.add(SubagentRun(device_id=device_id, run_ref=ref, **values))
        else:
            for key, value in values.items():
                setattr(row, key, value)
        try:
            await session.commit()
            return True
        except IntegrityError:
            await session.rollback()
    return False


def _out(row: SubagentRun) -> dict[str, Any]:
    return {
        "id": row.run_ref, "device_id": row.device_id, "machine_name": row.machine_name, "user_name": row.user_name,
        "department": row.department, "run_id": row.run_id, "context": row.context, "read_only": row.read_only,
        "status": row.status, "error_code": row.error_code, "tool_calls": row.tool_calls, "tool_failures": row.tool_failures,
        "prompt_tokens": row.prompt_tokens, "completion_tokens": row.completion_tokens, "token_cap": row.token_cap,
        "duration_ms": row.duration_ms, "created_at": row.created_at,
    }


async def recent(session: AsyncSession, days: int = 30, limit: int = 200, status: str = "") -> dict[str, Any]:
    """后台：最近的子代理记录和按状态的合计。"""
    since = datetime.now(timezone.utc) - timedelta(days=days)
    where = [SubagentRun.created_at >= since]
    if status:
        where.append(SubagentRun.status == status)
    rows = (await session.scalars(select(SubagentRun).where(*where).order_by(desc(SubagentRun.created_at)).limit(limit))).all()
    totals = (await session.execute(
        select(SubagentRun.status, func.count(), func.coalesce(func.sum(SubagentRun.prompt_tokens + SubagentRun.completion_tokens), 0))
        .where(SubagentRun.created_at >= since).group_by(SubagentRun.status))).all()
    by_status = {s: {"runs": int(n), "tokens": int(t)} for s, n, t in totals}
    return {
        "items": [_out(r) for r in rows],
        "summary": {"runs": sum(v["runs"] for v in by_status.values()),
                    "tokens": sum(v["tokens"] for v in by_status.values()), "by_status": by_status},
    }
