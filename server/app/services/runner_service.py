"""
服务端执行池（docs/server-runner-design.md）：不碰员工电脑的任务交给执行节点，在一次性容器里跑。

- 派发复用通道消息：target=runner 的消息员工电脑不领，只给执行节点领；device_id 是「发起的设备」，
  用量、安全中心、专家可见范围都按它算（和这台电脑自己跑一样）；
- 能不能进执行池由服务端判断（may_dispatch），不由模型、不由执行节点判断；第一期只有回归评测；
- 节点令牌只能领任务、回报结果；容器里的 AI 拿的是这个任务的短期令牌（1 小时、任务结束即作废），
  只有网关和审计两个接口认它（deps.require_device_or_task）。
"""

from __future__ import annotations

import asyncio
import logging
import secrets
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone

from sqlalchemy import func, select, update
from sqlalchemy.ext.asyncio import AsyncSession

from ..crypto import hash_token
from ..models import ChannelMessage, Device, RunnerNode, RunnerTaskToken
from . import device_security

log = logging.getLogger("flyknit.runner")

SWITCH = "server_runner"
#: 第一期只接回归评测（docs/server-runner-design.md §7 R1）
CHANNELS = ("eval",)
#: 执行池里只有这两档：仅可查看、只改容器里的临时目录。没有完全权限
PERMISSIONS = ("readonly", "workspace")
REGISTER_TTL = timedelta(hours=1)
TASK_TOKEN_TTL = timedelta(hours=1)
#: 多久内有心跳 / 来领过任务就算在线
ONLINE_WINDOW = timedelta(seconds=90)
#: 执行池里排队的题可以等久一点：一次评测几十道题，节点一次只跑几道
PENDING_TTL = timedelta(hours=12)
MAX_PARALLEL = 8
TASK_TOKEN_PREFIX = "fkt_"
NODE_TOKEN_PREFIX = "fkr_"


def _now() -> datetime:
    return datetime.now(timezone.utc)


def _aware(t: datetime | None) -> datetime | None:
    return t if t is None or t.tzinfo else t.replace(tzinfo=timezone.utc)


# ---------------------------------------------------------------------
# 能不能派给执行池（纯函数，便于测试）
# ---------------------------------------------------------------------

def may_dispatch(channel: str, security: dict, permission: str, rehearsal: bool) -> str | None:
    """不能派时返回给 IT 看的原因；能派返回 None。security 是发起设备生效的安全设置（device_security.effective_for）。"""
    if channel not in CHANNELS:
        return "执行池目前只接回归评测"
    if not bool((security.get(SWITCH) or {}).get("value")):
        return "安全中心没有给这台电脑打开「服务端执行池」"
    if permission not in PERMISSIONS:
        return "执行池里只能用「仅可查看」或「容器内修改」权限"
    if channel == "eval" and not rehearsal:
        return "回归评测在执行池里也只能预演"
    return None


async def switch_on(session: AsyncSession, device: Device) -> bool:
    merged = await device_security.effective_for(session, device)
    return bool((merged.get(SWITCH) or {}).get("value"))


# ---------------------------------------------------------------------
# 节点：登记、在线
# ---------------------------------------------------------------------

def online(node: RunnerNode, now: datetime | None = None) -> bool:
    seen = _aware(node.last_seen)
    return bool(seen and not node.disabled and (now or _now()) - seen < ONLINE_WINDOW)


async def any_online(session: AsyncSession) -> bool:
    nodes = (await session.scalars(select(RunnerNode).where(RunnerNode.disabled.is_(False)))).all()
    return any(online(n) for n in nodes)


async def has_nodes(session: AsyncSession) -> bool:
    return await session.scalar(select(RunnerNode.id).where(
        RunnerNode.disabled.is_(False), RunnerNode.token_hash != "").limit(1)) is not None


async def create_node(session: AsyncSession, name: str, max_parallel: int, by: str) -> tuple[RunnerNode, str]:
    """后台新建节点：返回一次性登记码（只显示这一次，1 小时内有效）。"""
    code = secrets.token_urlsafe(18)
    node = RunnerNode(name=name.strip()[:100], max_parallel=max(1, min(MAX_PARALLEL, max_parallel)),
                      register_code_hash=hash_token(code), register_expires=_now() + REGISTER_TTL, created_by=by[:100])
    session.add(node)
    await session.commit()
    return node, code


async def register(session: AsyncSession, code: str, version: str) -> tuple[RunnerNode, str] | None:
    """节点拿登记码换长期令牌。登记码只能用一次；过期、停用的不认。"""
    if not code:
        return None
    node = await session.scalar(select(RunnerNode).where(RunnerNode.register_code_hash == hash_token(code)))
    if node is None or node.disabled or (_aware(node.register_expires) or _now()) < _now():
        return None
    token = NODE_TOKEN_PREFIX + secrets.token_urlsafe(32)
    node.token_hash = hash_token(token)
    node.register_code_hash = ""
    node.register_expires = None
    node.version = version[:40]
    node.last_seen = _now()
    await session.commit()
    return node, token


async def reissue_code(session: AsyncSession, node: RunnerNode) -> str:
    """重新登记（换了服务器、令牌丢了）：旧令牌和手上任务一起收回，发新的一次性登记码。"""
    await _drop_running(session, node.id, "执行节点重新登记")
    code = secrets.token_urlsafe(18)
    node.token_hash = ""
    node.disabled = False
    node.register_code_hash = hash_token(code)
    node.register_expires = _now() + REGISTER_TTL
    await session.commit()
    return code


async def node_by_token(session: AsyncSession, token: str) -> RunnerNode | None:
    if not token.startswith(NODE_TOKEN_PREFIX):
        return None
    return await session.scalar(select(RunnerNode).where(RunnerNode.token_hash == hash_token(token)))


async def disable(session: AsyncSession, node: RunnerNode, disabled: bool) -> None:
    """停用：节点令牌立刻不认；它手上任务的短期令牌一起作废，任务记失败（下次评测重跑即可）。"""
    node.disabled = disabled
    if disabled:
        await _drop_running(session, node.id, "执行节点被管理员停用")
    await session.commit()


async def delete(session: AsyncSession, node: RunnerNode) -> None:
    await _drop_running(session, node.id, "执行节点被管理员删除")
    await session.delete(node)
    await session.commit()


async def _drop_running(session: AsyncSession, node_id: int, reason: str) -> None:
    await session.execute(update(RunnerTaskToken).where(RunnerTaskToken.node_id == node_id).values(revoked=True))
    rows = (await session.scalars(select(ChannelMessage).where(
        ChannelMessage.runner_node_id == node_id, ChannelMessage.status == "running"))).all()
    for r in rows:
        r.status = "failed"
        r.error = reason
        r.finished_at = _now()


# ---------------------------------------------------------------------
# 领任务、短期令牌、回报
# ---------------------------------------------------------------------

class _Waiters:
    """有新的执行池任务时叫醒在长轮询的节点（单进程内存，多实例时最多晚一个轮询周期）。"""

    def __init__(self) -> None:
        self._events: set[asyncio.Event] = set()

    def notify(self) -> None:
        for ev in list(self._events):
            ev.set()

    async def wait(self, timeout: float) -> None:
        ev = asyncio.Event()
        self._events.add(ev)
        try:
            await asyncio.wait_for(ev.wait(), timeout)
        except asyncio.TimeoutError:
            pass
        finally:
            self._events.discard(ev)


waiters = _Waiters()


@dataclass
class Taken:
    message: ChannelMessage
    device: Device
    token: str


async def take(session: AsyncSession, node: RunnerNode, running: int) -> list[Taken]:
    """
    节点来领任务：按它的并发上限减去手上正在跑的（running 由节点报，服务端再按自己的记录取大的）。
    领之前按发起设备再核对一次开关：IT 在排队期间关掉了，这题直接记失败，不交出去。
    """
    held = await session.scalar(select(func.count(ChannelMessage.id)).where(
        ChannelMessage.runner_node_id == node.id, ChannelMessage.status == "running")) or 0
    busy = max(running, held)
    room = max(0, node.max_parallel - busy)
    if room == 0:
        return []
    rows = (await session.scalars(
        select(ChannelMessage)
        .where(ChannelMessage.target == "runner", ChannelMessage.status == "pending", ChannelMessage.channel.in_(CHANNELS))
        .order_by(ChannelMessage.id)
        .limit(room)
    )).all()
    out: list[Taken] = []
    now = _now()
    for msg in rows:
        device = await session.get(Device, msg.device_id) if msg.device_id else None
        problem = None
        if device is None or device.disabled:
            problem = "发起的电脑不存在或已停用"
        else:
            problem = may_dispatch(msg.channel, await device_security.effective_for(session, device), msg.permission, msg.rehearsal)
        if problem:
            msg.status = "failed"
            msg.error = f"没有交给执行池：{problem}"
            msg.finished_at = now
            continue
        token = TASK_TOKEN_PREFIX + secrets.token_urlsafe(32)
        session.add(RunnerTaskToken(token_hash=hash_token(token), node_id=node.id, message_id=msg.id, device_id=device.id,
                                    expires_at=now + TASK_TOKEN_TTL))
        msg.status = "running"
        msg.started_at = now
        msg.runner_node_id = node.id
        out.append(Taken(msg, device, token))
    await session.commit()
    return out


@dataclass
class TaskGrant:
    """短期令牌对应的任务：网关按 device 记用量，审计记来源 runner。"""

    device: Device
    node_id: int
    message_id: int


async def resolve_task_token(session: AsyncSession, token: str) -> TaskGrant | None:
    """短期令牌有效 = 没作废、没过期、节点没停用、任务还在跑。别的情况一律不认。"""
    if not token.startswith(TASK_TOKEN_PREFIX):
        return None
    row = await session.scalar(select(RunnerTaskToken).where(RunnerTaskToken.token_hash == hash_token(token)))
    if row is None or row.revoked or (_aware(row.expires_at) or _now()) < _now():
        return None
    node = await session.get(RunnerNode, row.node_id)
    msg = await session.get(ChannelMessage, row.message_id)
    if node is None or node.disabled or msg is None or msg.status != "running" or msg.runner_node_id != node.id:
        return None
    device = await session.get(Device, row.device_id)
    if device is None or device.disabled:
        return None
    return TaskGrant(device=device, node_id=node.id, message_id=msg.id)


async def revoke_for(session: AsyncSession, message_id: int) -> None:
    await session.execute(update(RunnerTaskToken).where(RunnerTaskToken.message_id == message_id).values(revoked=True))


async def own_running(session: AsyncSession, node: RunnerNode, message_id: int) -> ChannelMessage | None:
    msg = await session.get(ChannelMessage, message_id)
    if msg is None or msg.target != "runner" or msg.runner_node_id != node.id or msg.status != "running":
        return None
    return msg


async def cleanup(session: AsyncSession) -> int:
    """定时清理：过期的短期令牌删掉；执行池里排太久没人领的题记过期（没有节点在线时）。"""
    now = _now()
    tokens = (await session.scalars(select(RunnerTaskToken).where(RunnerTaskToken.expires_at < now - timedelta(days=1)))).all()
    for t in tokens:
        await session.delete(t)
    stale = (await session.scalars(select(ChannelMessage).where(
        ChannelMessage.target == "runner", ChannelMessage.status == "pending",
        ChannelMessage.created_at < now - PENDING_TTL))).all()
    for m in stale:
        m.status = "expired"
        m.error = "执行池一直没有节点来领（节点没开或不在线）"
        m.finished_at = now
    await session.commit()
    return len(stale)
