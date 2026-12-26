"""
服务端执行池的接口（docs/server-runner-design.md）。

- 后台：看节点、新建节点（拿一次性登记码）、停用 / 删除。新建和停用要能下发指令的具名管理员（等于加一台执行机）；
- 节点：拿登记码换令牌、长轮询领任务、回报结果。节点令牌只能做这三件事；
  领任务时一并下发这个任务的短期网关令牌和发起设备的安全设置、命令策略、工具规则、专家（只按服务端算好的给）。
"""

from __future__ import annotations

from fastapi import APIRouter, Depends, HTTPException, Query, status
from fastapi.encoders import jsonable_encoder
from pydantic import BaseModel, Field
from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_admin, require_dispatcher, require_runner
from ..models import AdminUser, ChannelMessage, Device, Expert, RunnerNode
from ..services import device_security, expert_registry, item_scope, model_router, plugin_scope, runner_service
from ..services.channel_hub import hub
from ..services.settings_store import get_policy
from ..services import tool_rules_store as tool_rules

admin_router = APIRouter(prefix="/api/v1/admin/runners", tags=["runner"])
router = APIRouter(prefix="/api/v1/runner", tags=["runner"])

MAX_ANSWER = 20000
MAX_NODES = 50


# ---------------------------------------------------------------------
# 后台
# ---------------------------------------------------------------------

class NodeIn(BaseModel):
    name: str = Field(min_length=1, max_length=100)
    max_parallel: int = Field(default=2, ge=1, le=runner_service.MAX_PARALLEL)


class NodePatch(BaseModel):
    name: str | None = Field(default=None, min_length=1, max_length=100)
    max_parallel: int | None = Field(default=None, ge=1, le=runner_service.MAX_PARALLEL)
    disabled: bool | None = None


async def _node_out(session: AsyncSession, n: RunnerNode) -> dict:
    running = await session.scalar(select(func.count(ChannelMessage.id)).where(
        ChannelMessage.runner_node_id == n.id, ChannelMessage.status == "running")) or 0
    return {"id": n.id, "name": n.name, "registered": bool(n.token_hash), "online": runner_service.online(n),
            "last_seen": n.last_seen, "version": n.version, "max_parallel": n.max_parallel, "disabled": n.disabled,
            "running": running, "register_expires": n.register_expires, "created_by": n.created_by, "created_at": n.created_at}


async def _get_node(session: AsyncSession, node_id: int) -> RunnerNode:
    node = await session.get(RunnerNode, node_id)
    if node is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个执行节点")
    return node


@admin_router.get("", dependencies=[Depends(require_admin)])
async def list_nodes(session: AsyncSession = Depends(get_session)):
    nodes = (await session.scalars(select(RunnerNode).order_by(RunnerNode.id))).all()
    queued = await session.scalar(select(func.count(ChannelMessage.id)).where(
        ChannelMessage.target == "runner", ChannelMessage.status == "pending")) or 0
    return {"items": [await _node_out(session, n) for n in nodes], "queued": queued}


@admin_router.post("", status_code=201)
async def create_node(data: NodeIn, user: AdminUser = Depends(require_dispatcher), session: AsyncSession = Depends(get_session)):
    if (await session.scalar(select(func.count(RunnerNode.id))) or 0) >= MAX_NODES:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"执行节点最多 {MAX_NODES} 个")
    node, code = await runner_service.create_node(session, data.name, data.max_parallel, user.username)
    return {**await _node_out(session, node), "register_code": code}


@admin_router.post("/{node_id}/code")
async def new_code(node_id: int, _: AdminUser = Depends(require_dispatcher), session: AsyncSession = Depends(get_session)):
    """重新登记（换了服务器、令牌丢了）：发新登记码，旧令牌立即作废，手上的任务记失败。"""
    node = await _get_node(session, node_id)
    code = await runner_service.reissue_code(session, node)
    return {**await _node_out(session, node), "register_code": code}


@admin_router.patch("/{node_id}")
async def patch_node(node_id: int, data: NodePatch, _: AdminUser = Depends(require_dispatcher),
                     session: AsyncSession = Depends(get_session)):
    node = await _get_node(session, node_id)
    if data.name is not None:
        node.name = data.name.strip()
    if data.max_parallel is not None:
        node.max_parallel = data.max_parallel
    if data.disabled is not None:
        await runner_service.disable(session, node, data.disabled)
    await session.commit()
    return await _node_out(session, node)


@admin_router.delete("/{node_id}", status_code=204)
async def delete_node(node_id: int, _: AdminUser = Depends(require_dispatcher), session: AsyncSession = Depends(get_session)):
    await runner_service.delete(session, await _get_node(session, node_id))


# ---------------------------------------------------------------------
# 节点
# ---------------------------------------------------------------------

class RegisterIn(BaseModel):
    code: str = Field(min_length=1, max_length=100)
    version: str = Field(default="", max_length=40)


class FinishIn(BaseModel):
    status: str = Field(pattern="^(succeeded|failed)$")
    answer: str = Field(default="", max_length=MAX_ANSWER)
    error: str = Field(default="", max_length=2000)


@router.post("/register")
async def register(data: RegisterIn, session: AsyncSession = Depends(get_session)):
    got = await runner_service.register(session, data.code.strip(), data.version)
    if got is None:
        raise HTTPException(status.HTTP_401_UNAUTHORIZED, "登记码无效、已用过或已过期，请在后台「执行池」重新生成")
    node, token = got
    return {"node_id": node.id, "name": node.name, "token": token, "max_parallel": node.max_parallel}


async def _expert(session: AsyncSession, expert_id: str, device: Device) -> dict | None:
    """发起设备看得到的已发布专家（和员工端 /client/experts 同一个快照）；看不到返回 None。"""
    e = await session.get(Expert, expert_id)
    if e is None or e.status != "published" or not item_scope.visible(e, device, await plugin_scope.visible_ids(session, device)):
        return None
    snap = expert_registry.from_snapshot(e.published)
    return {"id": e.id, "plugin": e.plugin or "", "version": e.version, "published_at": e.published_at, **snap.model_dump()}


async def _context_length(session: AsyncSession) -> int:
    try:
        primary = (await model_router.resolve(session, "agent"))[0]
        return (await model_router.load_model(session, primary.model_id)).context_length or 0
    except model_router.NoRouteError:
        return 0


#: 执行池里一律没有的能力：要员工电脑上的登录、程序或人在场（服务端说了算，节点和容器只照着用）
RUNNER_OFF = ("developer_tools", "sandbox_tasks", "subagents", "computer_use", "computer_guide", "computer_vision", "password_vault", "demonstrations", "cli_access")


def _runner_security(merged: dict) -> dict:
    out = dict(merged)
    for key in RUNNER_OFF:
        out[key] = {**(out.get(key) or {}), "value": False, "locked": True}
    return out


async def _bundle(session: AsyncSession, taken: runner_service.Taken) -> dict | None:
    msg, device = taken.message, taken.device
    expert = None
    if msg.expert_id:
        expert = await _expert(session, msg.expert_id, device)
        if expert is None:
            msg.status = "failed"
            msg.error = "没有交给执行池：专家已下线，或发起的电脑看不到这位专家"
            msg.finished_at = runner_service._now()
            await runner_service.revoke_for(session, msg.id)
            return None
    return jsonable_encoder({
        "id": msg.id, "channel": msg.channel, "text": msg.text, "permission": msg.permission, "rehearsal": msg.rehearsal,
        "token": taken.token, "expires_in": int(runner_service.TASK_TOKEN_TTL.total_seconds()),
        "security": _runner_security(await device_security.effective_for(session, device)),
        "policy": await get_policy(session),
        "tool_rules": await tool_rules.current(session, device),
        "expert": expert,
        "context_length": await _context_length(session),
    })


@router.get("/tasks")
async def take_tasks(wait: int = Query(default=25, ge=0, le=30), running: int = Query(default=0, ge=0, le=100),
                     node: RunnerNode = Depends(require_runner), session: AsyncSession = Depends(get_session)):
    """长轮询领任务：有就马上返回，没有就挂到有新任务或超时。"""
    taken = await runner_service.take(session, node, running)
    if not taken and wait:
        await runner_service.waiters.wait(wait)
        taken = await runner_service.take(session, node, running)
    out = [b for t in taken if (b := await _bundle(session, t)) is not None]
    await session.commit()
    return {"tasks": out}


@router.post("/tasks/{message_id}/finish")
async def finish_task(message_id: int, data: FinishIn, node: RunnerNode = Depends(require_runner),
                      session: AsyncSession = Depends(get_session)):
    msg = await runner_service.own_running(session, node, message_id)
    if msg is None:
        # 已经被收回（节点停用、超时）或不是这个节点的：节点丢掉结果即可，不重报
        return {"ok": False}
    await hub.finish(session, msg, data.status == "succeeded", data.answer, data.error, "")
    return {"ok": True}
