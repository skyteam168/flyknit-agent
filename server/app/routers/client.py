"""客户端使用的接口：设备注册、拉取配置、上报审计。"""

import hmac
import json
from datetime import datetime, timezone
import logging
from pathlib import Path
import re

from fastapi import APIRouter, Depends, HTTPException, Request, status
from fastapi.responses import FileResponse
from sqlalchemy.ext.asyncio import AsyncSession

from .. import __version__
from ..config import get_settings
from ..crypto import hash_token, new_token
from ..db import get_session
from ..deps import require_device, require_device_or_task
from sqlalchemy import select
from sqlalchemy.orm import joinedload

from ..models import AuditLog, Device, DevicePolicy, EnrollmentTicket, McpVendor, ModelConfig, SkillPackage
from ..schemas import (
    HeartbeatIn,
    SCENES,
    SkillOut,
    UsageOut,
    AuditBatchIn,
    ClientConfigOut,
    ClientModelOut,
    DeviceRegisterIn,
    DeviceRegisterOut,
    LegalDocOut,
    LegalIndexOut,
    MachineInfoIn,
    SceneInfo,
)
from ..services import config_events, device_identity, hook_service, telemetry, device_security, item_scope, plugin_scope, legal_store, model_router, security_settings, settings_store, skill_library, usage_store, web_search, runtime_pack, user_connector_service, roaming_service
from ..services.settings_store import get_policy

from ..services import tool_rules_store as tool_rules

log = logging.getLogger("flyknit.audit")

#: 员工端上报的安装方式（见 models.Device.install_kind）
INSTALL_KINDS = ("managed", "setup", "portable", "mac")
router = APIRouter(prefix="/api/v1", tags=["client"])


@router.post("/devices/register", response_model=DeviceRegisterOut)
async def register_device(data: DeviceRegisterIn, session: AsyncSession = Depends(get_session)):
    """
    新电脑注册。两种凭据：
    - ticket：IT 下载的员工端安装包里自带的安装凭证（员工点「登录」就行）；
    - enrollment_key：老办法，员工手填服务器地址和注册密钥。
    员工身份（域账号 / 本机账号）由客户端确认：域账号是 Windows 开机时已经验证过的，本机账号要员工输入密码、
    由本机校验。服务端校验不了本机账号的密码，所以信任来自安装凭证——吊销凭证就挡住用这个包的新注册。
    """
    ticket: EnrollmentTicket | None = None
    if data.ticket:
        ticket = await session.scalar(select(EnrollmentTicket).where(EnrollmentTicket.token_hash == hash_token(data.ticket)))
        if ticket is None:
            raise HTTPException(status.HTTP_403_FORBIDDEN, "安装包里的凭证无效，请向 IT 重新要一个员工端安装包")
        if ticket.revoked:
            raise HTTPException(status.HTTP_403_FORBIDDEN, "这个员工端安装包已被 IT 停用，请向 IT 要一个新的")
    elif not data.enrollment_key or not hmac.compare_digest(data.enrollment_key, get_settings().enrollment_key):
        raise HTTPException(status.HTTP_403_FORBIDDEN, "注册密钥错误")

    # mac：Mac 上由系统确认（指纹或开机密码），和 local 一样信任来自安装凭证
    method = data.login_method if data.login_method in ("domain", "local", "mac") else ""
    if ticket is not None and not method:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "缺少登录方式")
    if ticket is not None:
        # 登录界面上要勾选同意；同意的必须是现在这一版（管理员刚改过协议，界面上看的是旧的，就让他重看）
        current = await legal_store.versions(session)
        if data.agreed_legal != current:
            raise HTTPException(status.HTTP_409_CONFLICT, "用户协议或隐私政策已更新，请重新阅读并同意后再登录")
    token = new_token()
    # 退出登录再登录、升级重装：同一台电脑上的同一个员工沿用原来那一行，用量和后台填的信息都还在
    device = await device_identity.find_previous(session, data.machine_guid, data.user_name)
    if device is None:
        device = Device(machine_guid=data.machine_guid.strip().lower()[:64])
        session.add(device)
    device.token_hash = hash_token(token)
    device.machine_name = data.machine_name
    device.user_name = data.user_name
    device.os_version = data.os_version
    device.client_version = data.client_version
    device.ui_language = data.ui_language
    device.domain = data.domain.strip()[:200] if method == "domain" else ""
    device.login_method = method or "key"
    device.ticket_id = ticket.id if ticket else None
    device.legal_agreed = data.agreed_legal if ticket else ""
    device.legal_agreed_at = datetime.now(timezone.utc) if ticket else None
    device.signed_out_at = None
    roaming_service.refresh(device)  # 跨电脑同步：域账号的自动认人（docs/roaming.md）
    if ticket is not None:
        ticket.uses += 1
        ticket.last_used_at = datetime.now(timezone.utc)
    await session.commit()
    log.info("设备注册 device=%s machine=%s user=%s method=%s ticket=%s",
             device.id, device.machine_name, device.user_name, device.login_method, device.ticket_id)
    return DeviceRegisterOut(device_id=device.id, token=token)


@router.get("/legal", response_model=LegalIndexOut)
async def legal_index(session: AsyncSession = Depends(get_session)):
    """登录界面用：用户协议和隐私政策的全文与当前版本。还没登录，所以不要认证。"""
    docs = [await legal_store.get(session, kind) for kind in legal_store.KINDS]
    return LegalIndexOut(versions=await legal_store.versions(session), docs=docs)


@router.get("/legal/{kind}", response_model=LegalDocOut)
async def legal_doc(kind: str, session: AsyncSession = Depends(get_session)):
    if kind not in legal_store.KINDS:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个文件")
    return await legal_store.get(session, kind)


def _client_ip(request: Request) -> str:
    """看到的来源地址。经过反向代理时取 X-Forwarded-For 的第一跳。"""
    forwarded = request.headers.get("x-forwarded-for", "")
    if forwarded:
        return forwarded.split(",")[0].strip()[:64]
    return (request.client.host if request.client else "")[:64]


@router.post("/devices/logout", status_code=204)
async def logout_device(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """
    员工在客户端点了「退出登录」：作废这台电脑的设备令牌（换成一个谁也不知道的随机值），
    台账记录保留（用量、审计还挂在它上面），标上退出时间。再登录会注册成一条新设备。
    """
    device.token_hash = hash_token(new_token())
    device.signed_out_at = datetime.now(timezone.utc)
    await session.commit()
    log.info("设备退出登录 device=%s machine=%s user=%s", device.id, device.machine_name, device.user_name)


@router.post("/devices/heartbeat", status_code=204)
async def heartbeat(
    data: MachineInfoIn,
    request: Request,
    device: Device = Depends(require_device),
    session: AsyncSession = Depends(get_session),
):
    """客户端每次拉完配置顺带上报一次，让台账跟着 DHCP、换人、升级一起动。"""
    # 空字符串表示这次没采到，不要用它覆盖掉上次采到的好数据
    for field in ("machine_name", "user_name", "domain", "os_version", "client_version", "ui_language"):
        value = getattr(data, field, "")
        if value:  # 长度在 MachineInfoIn 里已经按列宽截好了
            setattr(device, field, value)
    if data.ip_addresses:
        device.ip_addresses = ",".join(data.ip_addresses)[:300]
    if data.mac_address:
        device.mac_address = data.mac_address[:64]
    if data.machine_guid:
        device.machine_guid = data.machine_guid[:64].lower()
    # 只认这几个值：后台按它标「免安装版」、做筛选，不能让客户端塞进任意文字
    if data.install_kind in INSTALL_KINDS:
        device.install_kind = data.install_kind
    if data.webview_version and re.fullmatch(r"[0-9][0-9.]{0,30}( [A-Za-z]{1,12})?", data.webview_version):
        device.webview_version = data.webview_version
    # 这个不听客户端的，以服务端看到的为准
    device.observed_ip = _client_ip(request)
    # 以前每次登录都新建一行，同一台电脑同一个员工的旧行在这里并过来（用量相加）
    await device_identity.merge_duplicates(session, device)
    roaming_service.refresh(device)
    await session.commit()


@router.post("/client/heartbeat", status_code=status.HTTP_204_NO_CONTENT)
async def heartbeat(
    data: HeartbeatIn,
    device: Device = Depends(require_device),
    session: AsyncSession = Depends(get_session),
):
    """
    看门狗心跳（docs/c3-watchdog.md 第 4 节）：员工端有任务在跑时每 2 分钟一次，最后一个任务结束后再报一次空的。
    只记任务编号和来源，不记标题和内容；服务端不会据此替员工端停任务。
    """
    device.running_tasks = json.dumps([{"task_id": t.task_id, "origin": t.origin} for t in data.running], ensure_ascii=False)
    device.heartbeat_at = datetime.now(timezone.utc)
    await session.commit()


@router.get("/client/config", response_model=ClientConfigOut)
async def client_config(
    device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)
):
    scenes: list[SceneInfo] = []
    for scene in SCENES:
        try:
            primary = (await model_router.resolve(session, scene))[0]
            m = await model_router.load_model(session, primary.model_id)
            scenes.append(
                SceneInfo(
                    scene=scene,
                    available=True,
                    model_name=primary.display_name,
                    supports_tools=m.supports_tools,
                    supports_vision=m.supports_vision,
                    context_length=m.context_length,
                )
            )
        except model_router.NoRouteError:
            scenes.append(SceneInfo(scene=scene, available=False))
    # 安全中心：全厂默认 → 所在部门 → 这台机器，后面的覆盖前面的
    security = await device_security.effective_for(session, device)
    search_ready = web_search.is_ready(await web_search.get_config(session))
    return ClientConfigOut(
        server_version=__version__, scenes=scenes, policy=await get_policy(session), security=security,
        revision=config_events.current(), owner=device.owner, department=device.department,
        web_search_enabled=search_ready,
        tool_rules=await tool_rules.current(session, device),
        hooks=await hook_service.client_specs(session, device),
        runtimes=runtime_pack.client_manifest(await runtime_pack.get(session)),
    )


@router.get("/client/config/wait")
async def client_config_wait(
    rev: int = 0, _: Device = Depends(require_device)
):
    """
    长轮询：挂起到配置发生变化、或 ~25 秒超时为止，返回最新版本号。

    客户端拿着上次的版本号来问，一旦 IT 在后台改了安全中心/命令策略/设备设置就立刻放行，
    员工端随即去拉新配置，做到近乎即时生效。
    """
    new_rev = await config_events.wait_for_change(rev, timeout=25.0)
    return {"revision": new_rev}


def _mcp_source(tool_name: str, sources: dict[str, str]) -> str:
    """mcp__<连接器>__<工具> → 连接器来源。连接器 id 本身可能带 _，取能对上的最长的那个。"""
    if not tool_name.startswith("mcp__"):
        return ""
    hits = [vid for vid in sources if tool_name.startswith(f"mcp__{vid}__")]
    return sources[max(hits, key=len)] if hits else "unknown"


@router.post("/audit", status_code=204)
async def report_audit(
    data: AuditBatchIn,
    request: Request,
    # 执行池任务的短期令牌也认：记在发起的设备名下，来源一律 runner（容器里报不了别的）
    device: Device = Depends(require_device_or_task),
    session: AsyncSession = Depends(get_session),
):
    runner_task = getattr(request.state, "runner_task", None)
    # MCP 工具当时来自哪个连接器、哪个插件：按服务端自己的连接器表填，员工端报不了也改不了
    sources: dict[str, str] = {}
    if any(i.tool_name.startswith("mcp__") for i in data.items):
        for v in (await session.scalars(select(McpVendor))).all():
            sources[v.id] = (f"plugin:{v.plugin}@{v.source_plugin_version or 'unknown'}"
                             if (v.source_type or "global") == "plugin" else "global")
        # 这台电脑自己添加的连接器记成 user:<电脑>（docs/user-connectors.md）
        sources.update(await user_connector_service.audit_sources(session, device))
    for item in data.items:
        row = AuditLog(
            device_id=device.id,
            machine_name=device.machine_name,
            user_name=device.user_name,
            conversation_id=item.conversation_id,
            tool_name=item.tool_name,
            arguments=item.arguments[:8000],
            scene=item.scene,
            risk=item.risk,
            decision=item.decision,
            status=item.status,
            summary=item.summary[:4000],
            subtask_id=item.subtask_id,
            actor="runner" if runner_task else item.actor,
            grant_id=item.grant_id,
            task_id=f"runner-{runner_task.message_id}" if runner_task else item.task_id,
            mcp_source=_mcp_source(item.tool_name, sources),
        )
        if item.occurred_at is not None:
            row.occurred_at = item.occurred_at
        session.add(row)
        telemetry.tool_call(device=device, item=item, mcp_source=row.mcp_source)  # OpenTelemetry（总开关关着时什么都不做）
        if item.decision == "blocked":
            # 被阻止的危险命令：写入告警日志，后续可接入邮件 / 企业微信通知
            log.warning(
                "BLOCKED command device=%s machine=%s user=%s tool=%s args=%s",
                device.id,
                device.machine_name,
                device.user_name,
                item.tool_name,
                item.arguments[:500],
            )
    await session.commit()


@router.get("/client/models", response_model=list[ClientModelOut])
async def client_models(
    device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)
):
    """客户端输入框里可选择的模型（管理员启用的模型）。"""
    rows = (
        await session.scalars(
            select(ModelConfig).options(joinedload(ModelConfig.provider)).order_by(ModelConfig.provider_id, ModelConfig.name)
        )
    ).unique().all()
    return [
        ClientModelOut(
            id=m.id,
            name=m.name,
            model=m.model,
            provider=m.provider.name,
            supports_tools=m.supports_tools,
            supports_vision=m.supports_vision,
        )
        for m in rows
        if m.enabled and m.provider.enabled and not model_router.NON_CHAT_MODEL.search(m.model)
    ]


# ---------- 用量 ----------
@router.get("/client/usage", response_model=UsageOut)
async def client_usage(
    days: int = 7,
    device: Device = Depends(require_device),
    session: AsyncSession = Depends(get_session),
):
    """这台电脑的 token 用量与配额，界面上的用量面板用它。"""
    return await usage_store.device_stats(session, device.id, max(1, min(days, 90)))


# ---------- 公司技能库 ----------
@router.get("/client/skills", response_model=list[SkillOut])
async def client_skills(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """
    这台电脑可以安装的技能；required 的会被客户端自动安装。
    按使用范围（部门 / 电脑）和插件的下发范围过滤：范围外的不出现，员工端据此删掉之前装过的。
    """
    rows = await session.scalars(select(SkillPackage).where(SkillPackage.enabled.is_(True)).order_by(SkillPackage.name))
    visible = await plugin_scope.visible_ids(session, device)
    return [s for s in rows.all() if item_scope.visible(s, device, visible)]


@router.get("/client/skills/{name}/download")
async def download_skill(name: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    skill = await session.get(SkillPackage, name)
    # 范围外的和不存在的一样回 404：不让员工端靠猜名字下载别的部门的技能包
    if skill is None or not skill.enabled or not item_scope.visible(
            skill, device, await plugin_scope.visible_ids(session, device)):
        raise HTTPException(status.HTTP_404_NOT_FOUND, "技能不存在")
    path = skill_library.storage_dir(Path(get_settings().data_dir)) / f"{name}.zip"
    if not path.exists():
        raise HTTPException(status.HTTP_404_NOT_FOUND, "技能包文件丢失，请在管理后台重新导入")
    return FileResponse(path, media_type="application/zip", filename=f"{name}.zip")
