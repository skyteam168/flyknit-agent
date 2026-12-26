"""
效果排行（docs/run-outcomes.md）：每个技能、专家、团队用得好不好。

员工端每轮办事结束上报一条数字（停在哪、几轮、几次工具、用掉多少 token、用了哪些技能 / 专家 / 团队），
员工点 👍 / 👎（点踩可选原因、写一句话）时再补上评价。后台按技能 / 专家 / 团队排行：成功率、平均轮数、点踩原因。

隐私：
- 不收对话正文；一句话反馈限 200 字，手机号、身份证号打码；
- 技能 / 专家 / 团队只留服务端认识的（公司技能库、已有专家、IT 和部门团队），员工自己学会的技能、个人团队不上报名字；
- 总开关 run_outcomes.enabled 默认关；关着时上报接口什么都不存。
"""

from __future__ import annotations

import re
from collections import Counter, defaultdict
from datetime import datetime, timedelta, timezone

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device, Expert, RunOutcome, SkillPackage, Team
from . import settings_store
from .team_service import mask_personal

KEY = "run_outcomes"
DEFAULTS = {"enabled": False}
#: 点踩原因：结果不对、没做完、没听懂我的意思、太慢 / 绕路、操作不当、其他
REASONS = ("wrong", "incomplete", "misunderstood", "slow", "unsafe", "other")
REASON_LABELS = {"wrong": "结果不对", "incomplete": "没做完", "misunderstood": "没听懂意思", "slow": "太慢 / 绕路",
                 "unsafe": "操作不当", "other": "其他"}
STOP_REASONS = ("Completed", "MaxSteps", "TooManyFailures", "Cancelled", "Stuck", "Failed", "Budget")
#: 员工端停在 Budget 时带上 budget_by_tokens，这里分开记：token 用完 / 连续几轮没进展。
#: 老员工端不带，照旧记 Budget（分不清，不猜）。都放得进原来的 stop_reason 列，不改表（审计 R-06）
BUDGET_TOKENS = "BudgetTokens"
BUDGET_STALLED = "BudgetStalled"
RECORDED_STOPS = STOP_REASONS + (BUDGET_TOKENS, BUDGET_STALLED)
KINDS = ("skill", "expert", "team")
MAX_SKILLS = 20
ID = re.compile(r"^[\w.\-\u0080-￿]{1,64}$")


async def get_conf(session: AsyncSession) -> dict:
    return {**DEFAULTS, **(await settings_store.get_value(session, KEY, DEFAULTS))}


async def set_conf(session: AsyncSession, enabled: bool) -> dict:
    conf = {**await get_conf(session), "enabled": bool(enabled)}
    await settings_store.set_value(session, KEY, conf)
    return conf


def _clamp(value, high: int) -> int:
    try:
        return max(0, min(int(value or 0), high))
    except (TypeError, ValueError):
        return 0


async def _known(session: AsyncSession, expert_id: str, team_id: str, skills: list[str]) -> tuple[str, str, list[str]]:
    """只留服务端认识的编号。"""
    expert = expert_id if expert_id and await session.get(Expert, expert_id) is not None else ""
    team_row = await session.get(Team, team_id) if team_id else None
    team = team_id if team_row is not None and team_row.source in ("it", "department") else ""
    wanted = list(dict.fromkeys(s for s in skills if isinstance(s, str) and ID.match(s)))[:MAX_SKILLS]
    known: list[str] = []
    if wanted:
        rows = await session.scalars(select(SkillPackage.name).where(SkillPackage.name.in_(wanted)))
        found = set(rows.all())
        known = [s for s in wanted if s in found]
    return expert, team, known


async def record(session: AsyncSession, device: Device, data: dict) -> bool:
    """记一轮任务的结果。总开关关着时不存，返回 False。"""
    if not (await get_conf(session))["enabled"]:
        return False
    message_id = str(data.get("message_id") or "")[:64]
    if not message_id:
        raise ValueError("缺少 message_id")
    expert, team, skills = await _known(session, str(data.get("expert_id") or "")[:40], str(data.get("team_id") or "")[:40],
                                        list(data.get("skills") or []))
    stop = str(data.get("stop_reason") or "")
    by_tokens = data.get("budget_by_tokens")
    if stop == "Budget" and isinstance(by_tokens, bool):
        stop = BUDGET_TOKENS if by_tokens else BUDGET_STALLED
    row = await session.scalar(select(RunOutcome).where(RunOutcome.device_id == device.id, RunOutcome.message_id == message_id))
    if row is None:
        row = RunOutcome(device_id=device.id, message_id=message_id, day=datetime.now(timezone.utc).date().isoformat())
        session.add(row)
    row.department = device.department or ""
    row.expert_id, row.team_id, row.skills = expert, team, skills
    row.stop_reason = stop if stop in RECORDED_STOPS else "Other"
    row.steps = _clamp(data.get("steps"), 10_000)
    row.tool_calls = _clamp(data.get("tool_calls"), 100_000)
    row.tokens = _clamp(data.get("tokens"), 2_000_000_000)
    await session.commit()
    return True


async def rate(session: AsyncSession, device: Device, message_id: str, rating: int, reason: str, comment: str) -> bool:
    """员工的 👍 / 👎。只能评自己电脑上报过的那一轮；总开关关着或找不到时返回 False。"""
    if not (await get_conf(session))["enabled"]:
        return False
    row = await session.scalar(select(RunOutcome).where(RunOutcome.device_id == device.id, RunOutcome.message_id == message_id[:64]))
    if row is None:
        return False
    row.rating = 1 if rating > 0 else -1 if rating < 0 else 0
    row.reason = reason if row.rating < 0 and reason in REASONS else ""
    row.comment = mask_personal(" ".join((comment or "").split()))[:200] if row.rating < 0 else ""
    await session.commit()
    return True


def _keys(row: RunOutcome, kind: str) -> list[str]:
    if kind == "skill":
        return list(row.skills or [])
    value = row.expert_id if kind == "expert" else row.team_id
    return [value] if value else []


async def board(session: AsyncSession, kind: str, days: int) -> dict:
    """
    排行：每个技能 / 专家 / 团队最近 days 天的成功率、平均轮数、👍 / 👎、点踩原因、最近几条一句话。
    成功 = 正常做完（Completed）且员工没点踩。另给一行「全部任务」当基准，好坏一比就知道。
    """
    if kind not in KINDS:
        raise ValueError("kind 只能是 skill / expert / team")
    days = max(1, min(int(days or 30), 365))
    since = (datetime.now(timezone.utc) - timedelta(days=days - 1)).date().isoformat()
    rows = (await session.scalars(select(RunOutcome).where(RunOutcome.day >= since))).all()

    def summarize(items: list[RunOutcome]) -> dict:
        n = len(items)
        ok = sum(1 for r in items if r.stop_reason == "Completed" and r.rating >= 0)
        down = [r for r in items if r.rating < 0]
        reasons = Counter(r.reason or "other" for r in down)
        comments = sorted((r for r in down if r.comment), key=lambda r: r.updated_at or r.created_at, reverse=True)[:5]
        return {
            "runs": n,
            "users": len({r.device_id for r in items}),
            "success_rate": round(ok / n, 3) if n else 0.0,
            "avg_steps": round(sum(r.steps for r in items) / n, 1) if n else 0.0,
            "avg_tool_calls": round(sum(r.tool_calls for r in items) / n, 1) if n else 0.0,
            "avg_tokens": int(sum(r.tokens for r in items) / n) if n else 0,
            "unfinished": sum(1 for r in items if r.stop_reason != "Completed"),
            # 停在预算的：token 用完 / 连续几轮没进展 / 老员工端报的分不清
            "budget_tokens": sum(1 for r in items if r.stop_reason == BUDGET_TOKENS),
            "budget_stalled": sum(1 for r in items if r.stop_reason == BUDGET_STALLED),
            "budget_unknown": sum(1 for r in items if r.stop_reason == "Budget"),
            "up": sum(1 for r in items if r.rating > 0),
            "down": len(down),
            "reasons": [{"code": c, "label": REASON_LABELS.get(c, c), "count": k} for c, k in reasons.most_common()],
            "comments": [{"text": r.comment, "reason": REASON_LABELS.get(r.reason, ""), "day": r.day} for r in comments],
        }

    groups: dict[str, list[RunOutcome]] = defaultdict(list)
    for r in rows:
        for key in _keys(r, kind):
            groups[key].append(r)
    names: dict[str, str] = {}
    if groups:
        ids = list(groups)
        if kind == "expert":
            names = {e.id: e.name for e in (await session.scalars(select(Expert).where(Expert.id.in_(ids)))).all()}
        elif kind == "team":
            names = {t.id: t.name for t in (await session.scalars(select(Team).where(Team.id.in_(ids)))).all()}
        else:
            names = {s.name: s.name for s in (await session.scalars(select(SkillPackage).where(SkillPackage.name.in_(ids)))).all()}
    items = [{"id": key, "name": names.get(key, key), "deleted": key not in names, **summarize(items)} for key, items in groups.items()]
    items.sort(key=lambda x: (-x["runs"], x["id"]))
    return {"kind": kind, "days": days, "baseline": summarize(list(rows)), "items": items,
            "reasons": [{"code": c, "label": REASON_LABELS[c]} for c in REASONS]}
