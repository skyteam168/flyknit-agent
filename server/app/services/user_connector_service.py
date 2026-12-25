"""
员工自己添加的连接器（docs/user-connectors.md）。

- 开关：安全中心 user_connectors（默认关、锁定，按全厂 / 部门 / 单台电脑），在服务端按这台电脑最终生效的值判断，
  员工端界面藏不藏按钮只是体验，接口一律在这里再查一次。
- 只收在线服务（http / sse）：本机程序（npx / uvx）等于在员工电脑上跑别人写的代码，这一期不开放。
- 密钥不进服务端：请求头、地址里只能写 ${KEY} 占位符，值由员工连接时填，存在员工电脑上（DPAPI）。
  明文写进来的像密钥的东西直接拒收，免得员工图省事把令牌贴进「请求头」。
- 下发：并进 GET /client/mcp/vendors（source_type=user），员工端连接、确认、工具规则、审计和公司下发的走同一条路。
- 搜索：只查 MCP 官方目录（固定地址），不替员工去读任意网页——服务端读员工给的网址就成了帮人探内网。
"""

from __future__ import annotations

import ipaddress
import logging
import re
import secrets
import time
from typing import Any
from urllib.parse import parse_qsl, urlparse

import httpx
from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device, McpVendor, UserMcpConnector
from . import device_security, mcp_catalog, mcp_link, roaming_service

log = logging.getLogger("flyknit.mcp.user")

SETTING = "user_connectors"
PREFIX = "my-"
MAX_PER_DEVICE = 20
MAX_FIELDS = 8
MAX_HEADERS = 10
TRANSPORTS = ("http", "sse")
SOURCES = ("manual", "registry")

#: 请求头名字里带这些词的，值只能是占位符
_SECRET_HEADER = re.compile(r"auth|token|key|secret|cookie|session|passw|credential|signature", re.I)
#: 地址参数名里带这些词的，值只能是占位符
_SECRET_PARAM = re.compile(r"key|token|secret|passw|auth|signature|credential|sig$", re.I)
#: 一长串字母数字（看着像令牌）
_TOKENISH = re.compile(r"[A-Za-z0-9_\-+/=.]{24,}")


class UserConnectorError(ValueError):
    """员工能看懂的拒收原因。"""


async def enabled(session: AsyncSession, device: Device) -> bool:
    """IT 给这台电脑打开了没有（全厂 → 部门 → 单台，后面的覆盖前面的）。"""
    effective = await device_security.effective_for(session, device)
    return bool(effective.get(SETTING, {}).get("value"))


# ---------- 检查 ----------
def _private_host(host: str) -> bool:
    """本机、内网地址、不带点的机器名：这些可以用 http（不出公司网），其余必须 https。"""
    host = host.strip("[]").lower()
    if host in ("localhost",) or "." not in host:
        return True
    try:
        ip = ipaddress.ip_address(host)
    except ValueError:
        return host.endswith((".local", ".lan", ".internal", ".corp"))
    return ip.is_private or ip.is_loopback or ip.is_link_local


def _has_placeholder(value: str) -> bool:
    return mcp_catalog.PLACEHOLDER.search(value or "") is not None


def _literal_secret(value: str) -> bool:
    """去掉占位符以后还剩一长串像令牌的东西。"""
    bare = mcp_catalog.PLACEHOLDER.sub("", value or "")
    bare = re.sub(r"^\s*(Bearer|Basic|Token|Bot)\s+", "", bare, flags=re.I)
    return _TOKENISH.search(bare) is not None


def validate(data: dict[str, Any]) -> None:
    """保存前的检查。出错抛 UserConnectorError，原因直接给员工看。"""
    name = (data.get("name") or "").strip()
    if not name:
        raise UserConnectorError("给连接器起个名字")
    transport = data.get("transport") or "http"
    if transport not in TRANSPORTS:
        raise UserConnectorError("只能添加在线服务（填网址）；本机程序类的连接器请联系 IT 在后台添加")
    if data.get("source", "manual") not in SOURCES:
        raise UserConnectorError("来源不对")
    url = (data.get("url") or "").strip()
    if not url:
        raise UserConnectorError("填上连接器的网址")
    if re.match(r"^\$\{", url):
        raise UserConnectorError("网址开头要写死（https://…），不能整段用填写项代替")
    parsed = urlparse(mcp_catalog.PLACEHOLDER.sub("x", url))
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise UserConnectorError("网址要以 https:// 开头")
    if parsed.scheme == "http" and not _private_host(parsed.hostname):
        raise UserConnectorError("公网上的服务必须用 https://，http 会把你的密钥明文传出去")
    if parsed.username or parsed.password:
        raise UserConnectorError("网址里不要带用户名密码，改用「需要填写的密钥」")
    for key, value in parse_qsl(urlparse(url).query, keep_blank_values=True):
        if _SECRET_PARAM.search(key) and value and not _has_placeholder(value):
            raise UserConnectorError(f"网址参数 {key} 看起来是密钥：不要直接写在网址里，改成 ${{{key.upper()}}} 并在「需要填写的密钥」里加上，值只存在你电脑上")

    headers = data.get("headers") or {}
    if not isinstance(headers, dict) or len(headers) > MAX_HEADERS:
        raise UserConnectorError(f"请求头最多 {MAX_HEADERS} 个")
    for hname, value in headers.items():
        hname, value = str(hname), str(value)
        if not re.match(r"^[A-Za-z0-9-]{1,64}$", hname):
            raise UserConnectorError(f"请求头名字不合法：{hname}")
        if (_SECRET_HEADER.search(hname) and not _has_placeholder(value)) or _literal_secret(value):
            raise UserConnectorError(f"请求头 {hname} 里像是直接写了密钥：改成占位符（例如 Bearer ${{API_KEY}}），值在连接时填、只存在你电脑上")

    fields = data.get("fields") or []
    if len(fields) > MAX_FIELDS:
        raise UserConnectorError(f"需要填写的项最多 {MAX_FIELDS} 个")
    try:
        mcp_catalog.validate({
            "id": "my-check", "transport": transport, "url": url, "headers": headers,
            "auth": data.get("auth") or "none", "fields": fields,
        })
    except mcp_catalog.McpConfigError as exc:
        raise UserConnectorError(str(exc)) from exc


async def _new_id(session: AsyncSession, name: str) -> str:
    """my-<名字>-<4 位随机>：工具名前缀，不和公司下发的、别人加的撞。"""
    base = mcp_catalog.slugify(name)
    if base.startswith("mcp-") and not re.search(r"[a-z0-9]", name.lower()):
        base = "server"  # 中文名字拼不出字母
    base = re.sub(r"^my-", "", base)[:28].strip("-_") or "server"
    for _ in range(20):
        cid = f"{PREFIX}{base}-{secrets.token_hex(2)}"
        if await session.get(UserMcpConnector, cid) is None and await session.get(McpVendor, cid) is None:
            return cid
    raise UserConnectorError("生成标识失败，请再试一次")


def _apply(row: UserMcpConnector, data: dict[str, Any]) -> None:
    row.name = data["name"].strip()[:100]
    row.description = (data.get("description") or "").strip()[:300]
    row.icon = (data.get("icon") or "").strip()[:2000]
    row.category = (data.get("category") or "").strip()[:50]
    row.homepage = (data.get("homepage") or "").strip()[:500]
    row.transport = data.get("transport") or "http"
    row.url = data["url"].strip()[:1000]
    row.headers = {str(k): str(v) for k, v in (data.get("headers") or {}).items()}
    row.auth = data.get("auth") or "none"
    row.fields = list(data.get("fields") or [])
    row.source = data.get("source") or "manual"
    row.registry_name = (data.get("registry_name") or "").strip()[:200]


async def _owners(session: AsyncSession, device: Device) -> list[int]:
    """
    这台电脑能用哪些电脑加的连接器：自己的；跨电脑同步打开时（docs/roaming.md）加上同一个人其它电脑的。
    密钥照旧只存在各自电脑上，另一台电脑上要重新填。
    """
    return [d.id for d in await roaming_service.same_person(session, device)]


async def list_mine(session: AsyncSession, device: Device) -> list[UserMcpConnector]:
    rows = await session.scalars(
        select(UserMcpConnector).where(UserMcpConnector.device_id.in_(await _owners(session, device)))
        .order_by(UserMcpConnector.created_at)
    )
    return list(rows.all())


async def create(session: AsyncSession, device: Device, data: dict[str, Any]) -> UserMcpConnector:
    validate(data)
    count = await session.scalar(select(func.count()).select_from(UserMcpConnector)
                                 .where(UserMcpConnector.device_id.in_(await _owners(session, device))))
    if (count or 0) >= MAX_PER_DEVICE:
        raise UserConnectorError(f"最多自己添加 {MAX_PER_DEVICE} 个连接器，先删掉不用的")
    row = UserMcpConnector(id=await _new_id(session, data["name"]), device_id=device.id)
    _apply(row, data)
    session.add(row)
    await session.commit()
    log.info("电脑 %s 自己添加了连接器 %s（%s，%s）", device.id, row.id, urlparse(row.url).hostname, row.source)
    return row


async def get_mine(session: AsyncSession, device: Device, connector_id: str) -> UserMcpConnector | None:
    row = await session.get(UserMcpConnector, connector_id)
    return row if row is not None and row.device_id in await _owners(session, device) else None


async def update(session: AsyncSession, row: UserMcpConnector, data: dict[str, Any]) -> UserMcpConnector:
    validate(data)
    _apply(row, data)
    await session.commit()
    log.info("电脑 %s 改了自己添加的连接器 %s（%s）", row.device_id, row.id, urlparse(row.url).hostname)
    return row


def client_vendor(row: UserMcpConnector) -> dict[str, Any]:
    """拼成员工端连接器列表里的一项（McpClientVendorOut 的字段）。"""
    fields = row.fields or []
    return {
        "id": row.id, "source_type": "user", "name": row.name, "description": row.description,
        "icon": row.icon, "category": row.category, "homepage": row.homepage,
        "transport": row.transport, "url": row.url, "headers": row.headers or {},
        "auth": row.auth, "fields": fields, "preset": {},
        "needs_input": mcp_catalog.needs_input(fields, {}),
        # 自己加的：没有 IT 标的只读工具、没有「本任务内同意一次」
        "readonly_tools": [], "task_approval": False, "skip_tls_verify": False,
        "updated_at": row.updated_at,
    }


async def client_vendors(session: AsyncSession, device: Device) -> list[dict[str, Any]]:
    """IT 打开了才下发；关掉以后员工端拿不到，已连上的自己断开（和下架一样）。"""
    if not await enabled(session, device):
        return []
    return [client_vendor(r) for r in await list_mine(session, device)]


async def audit_sources(session: AsyncSession, device: Device) -> dict[str, str]:
    """审计记录里的 mcp_source：这台电脑自己加的记成 user:<电脑>（按服务端的表算，员工端改不了）。"""
    rows = await session.execute(select(UserMcpConnector.id, UserMcpConnector.device_id)
                                 .where(UserMcpConnector.device_id.in_(await _owners(session, device))))
    # 记成加它的那台电脑（同一个人另一台电脑上用的也看得出是谁加的）
    return {cid: f"user:{owner}" for cid, owner in rows.all()}


# ---------- MCP 官方目录 ----------
_CACHE: dict[str, tuple[float, list[dict[str, Any]]]] = {}
_CACHE_TTL = 600.0
_CACHE_MAX = 200


def _remote_of(server: dict[str, Any]) -> dict[str, Any] | None:
    """在线地址：优先 streamable-http，其次 sse；只有本机包的不要。"""
    remotes = [r for r in server.get("remotes") or [] if isinstance(r, dict) and r.get("url")
               and r.get("type") in ("streamable-http", "sse")]
    remotes.sort(key=lambda r: 0 if r.get("type") == "streamable-http" else 1)
    return remotes[0] if remotes else None


def _summary(server: dict[str, Any]) -> dict[str, Any] | None:
    remote = _remote_of(server)
    if remote is None:
        return None
    name = str(server.get("name") or "")
    icons = server.get("icons") or []
    icon = str(icons[0].get("src", "")) if icons and isinstance(icons[0], dict) else ""
    needs_key = bool(remote.get("variables")) or any(
        isinstance(h, dict) and (h.get("isSecret") or "{" in str(h.get("value") or "")) for h in remote.get("headers") or []
    )
    return {
        "name": name,
        "title": str(server.get("title") or name.split("/")[-1])[:100],
        "description": str(server.get("description") or "")[:300],
        "homepage": str(server.get("websiteUrl") or (server.get("repository") or {}).get("url") or "")[:500],
        "icon": icon if icon.startswith("https://") else "",
        "version": str(server.get("version") or "")[:40],
        "transport": "http" if remote.get("type") == "streamable-http" else "sse",
        "needs_key": needs_key,
    }


async def search(http: httpx.AsyncClient, q: str, limit: int = 30) -> list[dict[str, Any]]:
    """在 MCP 官方目录里搜在线服务。只回有在线地址的（本机包这一期不能自己加）。结果缓存 10 分钟。"""
    q = (q or "").strip()[:100]
    key = q.lower()
    hit = _CACHE.get(key)
    if hit and time.monotonic() - hit[0] < _CACHE_TTL:
        return hit[1][:limit]
    params: dict[str, Any] = {"version": "latest", "limit": 100}
    if q:
        params["search"] = q
    try:
        resp = await http.get(f"{mcp_link.REGISTRY}/v0/servers", params=params, timeout=mcp_link.FETCH_TIMEOUT)
    except httpx.HTTPError as exc:
        raise UserConnectorError(f"连不上 MCP 官方目录，请稍后再试（{type(exc).__name__}）") from exc
    if resp.status_code != 200:
        raise UserConnectorError(f"MCP 官方目录暂时不可用（HTTP {resp.status_code}）")
    try:
        data = resp.json()
    except ValueError as exc:
        raise UserConnectorError("MCP 官方目录返回的内容看不懂") from exc
    items = (data.get("servers") if isinstance(data, dict) else None) or []
    out: list[dict[str, Any]] = []
    seen: set[str] = set()
    for item in items:
        server = item.get("server", item) if isinstance(item, dict) else None
        summary = _summary(server) if isinstance(server, dict) else None
        if summary and summary["name"] and summary["name"] not in seen:
            seen.add(summary["name"])
            out.append(summary)
    if len(_CACHE) >= _CACHE_MAX:
        _CACHE.clear()
    _CACHE[key] = (time.monotonic(), out)
    return out[:limit]


async def draft_from_registry(http: httpx.AsyncClient, name: str) -> dict[str, Any]:
    """目录里的一项 → 添加表单的草稿（只取在线地址）。"""
    name = (name or "").strip()
    if not mcp_link.REGISTRY_NAME.match(name):
        raise UserConnectorError("目录里的名字不对")
    try:
        found = await mcp_link.from_registry(http, name)
    except mcp_catalog.McpConfigError as exc:
        raise UserConnectorError(str(exc)) from exc
    remote = next((f for f in found if f.draft.transport in TRANSPORTS), None)
    if remote is None:
        raise UserConnectorError("这个连接器只提供本机程序版本，不能自己添加；需要的话请联系 IT 在后台添加")
    d = remote.draft
    return {
        "name": d.name, "description": remote.description, "homepage": remote.homepage,
        "icon": remote.icon if remote.icon.startswith("https://") else "",
        "transport": d.transport, "url": d.url, "headers": d.headers, "auth": d.auth,
        "fields": d.fields, "source": "registry", "registry_name": name,
    }
