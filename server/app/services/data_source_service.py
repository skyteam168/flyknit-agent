"""
业务数据库连接器（docs/data-sources.md）。

员工端看到的是一个普通的 MCP 连接器（db-<标识>），连接、确认、审计、按工具名禁用都走员工端已有的那一套；
但查询在服务端执行，所以：
- 数据库地址、账号、密码只在服务端（密码加密存储），不下发到员工电脑；
- 员工端拿到的只是一个**按电脑、按数据源**签出来的访问凭证（data_token），换了设备令牌、禁用电脑、移出使用范围后立即失效；
- 每条 SQL 先过 sql_guard（只读、单条、只能查名单里的表 / 视图），再在只读事务里执行，有行数和时间上限；
- 每次查询（含被拒的）都写进审计日志，记 SQL、行数、耗时，不记查询结果。

总开关在设置 data_sources.enabled，默认关；关着时员工端列表里没有这些连接器，接口一律 404。
"""

from __future__ import annotations

import asyncio
import datetime as dt
import decimal
import hashlib
import hmac
import json
import logging
import re
import time
import uuid
from collections import defaultdict, deque
from dataclasses import dataclass
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..crypto import decrypt
from ..models import AuditLog, DataSource, Device
from . import item_scope, settings_store, sql_guard

log = logging.getLogger("flyknit.data_sources")

KEY = "data_sources"
DEFAULTS = {"enabled": False}
KINDS = ("postgres", "mysql", "sqlserver")
DEFAULT_PORTS = {"postgres": 5432, "mysql": 3306, "sqlserver": 1433}
DEFAULT_SCHEMA = {"postgres": "public", "sqlserver": "dbo", "mysql": ""}
ID = re.compile(r"^[a-z0-9][a-z0-9-]{1,30}$")
VENDOR_PREFIX = "db-"
TOKEN_FIELD = "FLYKNIT_DATA_TOKEN"
TOOLS = ("list_tables", "describe_table", "query")

MAX_ROWS_LIMIT = 1000
MAX_TIMEOUT = 120
MAX_CELL_CHARS = 300
MAX_RESULT_CHARS = 60_000
CONNECT_TIMEOUT = 10
#: 每台电脑每个数据源每分钟最多查几次（模型循环出错时别把数据库打垮）
RATE_PER_MINUTE = 30

PROTOCOL_VERSION = "2025-06-18"


class DataSourceError(Exception):
    """连不上、查询出错：消息给模型或管理员看（不带密码）。"""


# ---------- 设置 ----------
async def get_conf(session: AsyncSession) -> dict:
    return {**DEFAULTS, **(await settings_store.get_value(session, KEY, DEFAULTS))}


async def set_conf(session: AsyncSession, enabled: bool) -> dict:
    conf = {**await get_conf(session), "enabled": bool(enabled)}
    await settings_store.set_value(session, KEY, conf)
    return conf


# ---------- 员工端凭证 ----------
def _secret() -> bytes:
    return hashlib.sha256(("data-source:" + get_settings().secret_key).encode("utf-8")).digest()


def issue_token(device: Device, source_id: str) -> str:
    """按电脑、按数据源签的凭证。签进了设备令牌的哈希：员工端重新登记（换令牌）后旧凭证作废。"""
    mac = hmac.new(_secret(), f"{device.id}:{source_id}:{device.token_hash}".encode("utf-8"), hashlib.sha256).hexdigest()
    return f"fkds.{device.id}.{mac}"


async def device_for_token(session: AsyncSession, token: str, source_id: str) -> Device | None:
    parts = (token or "").split(".")
    if len(parts) != 3 or parts[0] != "fkds" or not parts[1].isdigit():
        return None
    device = await session.get(Device, int(parts[1]))
    if device is None or device.disabled:
        return None
    if not hmac.compare_digest(issue_token(device, source_id), token):
        return None
    return device


# ---------- 员工端连接器列表 ----------
def vendor_id(source_id: str) -> str:
    return VENDOR_PREFIX + source_id


async def client_vendors(session: AsyncSession, device: Device, base_url: str) -> list[dict]:
    """总开关开着时，这台电脑范围内启用的数据源，整理成员工端认得的连接器条目（McpClientVendorOut 的字段）。"""
    if not (await get_conf(session)).get("enabled"):
        return []
    rows = await session.scalars(select(DataSource).where(DataSource.enabled.is_(True)).order_by(DataSource.name))
    out = []
    for s in rows.all():
        if not item_scope.in_scope(s, device):
            continue
        out.append({
            "id": vendor_id(s.id),
            "name": s.name,
            "description": s.description or f"查询{s.name}里的业务数据（只读）",
            "detail": (s.description or "") + "\n\n只能查 IT 开放的表和视图，只能查不能改；查询在公司服务器上执行，数据库密码不在你的电脑上。",
            "icon": "",
            "publisher": "IT",
            "category": "业务数据",
            "transport": "http",
            "url": f"{base_url.rstrip('/')}/api/v1/mcp/data/{s.id}",
            "headers": {"Authorization": "Bearer ${" + TOKEN_FIELD + "}"},
            "auth": "fields",
            "fields": [{"key": TOKEN_FIELD, "label": "访问凭证（自动下发）", "secret": True, "required": True, "placeholder": "", "help": ""}],
            "preset": {TOKEN_FIELD: issue_token(device, s.id)},
            "needs_input": [],
            "examples": list(s.examples or [])[:8],
            "timeout_ms": min(MAX_TIMEOUT, max(5, s.timeout_seconds or 15)) * 1000 + 15000,
            "readonly_tools": list(TOOLS),
            "updated_at": s.updated_at,
        })
    return out


# ---------- 校验 ----------
def validate(data: dict, creating: bool) -> None:
    if creating and not ID.match(data.get("id") or ""):
        raise ValueError("标识只能用小写字母、数字和 -，2~31 个字符，例如 erp-report")
    if data.get("kind") not in KINDS:
        raise ValueError("数据库类型只支持 PostgreSQL、MySQL / MariaDB、SQL Server")
    host = (data.get("host") or "").strip()
    if not host or re.search(r"[\s/;]", host):
        raise ValueError("数据库地址不对（填主机名或 IP，不要带 http:// 或路径）")
    port = int(data.get("port") or 0)
    if port and not 0 < port < 65536:
        raise ValueError("端口要在 1~65535 之间")
    if not (data.get("database") or "").strip():
        raise ValueError("要填数据库名")
    if not (data.get("username") or "").strip():
        raise ValueError("要填数据库账号（请用只读账号）")
    objects = [o for o in (data.get("allowed_objects") or []) if str(o).strip()]
    if not objects:
        raise ValueError("至少列一个允许查询的表或视图（建议 IT 先建好只含需要字段的视图）")
    for o in objects:
        if not re.match(r"^[\w\u0080-￿]+(\.([\w\u0080-￿]+|\*))?$", str(o).strip()):
            raise ValueError(f"「{o}」写法不对：写 视图名、schema.视图名 或 schema.*")
    if not 1 <= int(data.get("max_rows") or 0) <= MAX_ROWS_LIMIT:
        raise ValueError(f"每次最多返回的行数要在 1~{MAX_ROWS_LIMIT} 之间")
    if not 1 <= int(data.get("timeout_seconds") or 0) <= MAX_TIMEOUT:
        raise ValueError(f"查询超时要在 1~{MAX_TIMEOUT} 秒之间")


def allowlist(s: DataSource) -> sql_guard.Allowlist:
    schema = s.default_schema or DEFAULT_SCHEMA.get(s.kind, "") or (s.database if s.kind == "mysql" else "")
    return sql_guard.Allowlist(list(s.allowed_objects or []), schema)


# ---------- 执行 ----------
@dataclass
class QueryResult:
    columns: list[str]
    rows: list[list[Any]]
    truncated: bool
    elapsed_ms: int


def _conn_params(s: DataSource) -> dict:
    return {
        "host": s.host.strip(),
        "port": s.port or DEFAULT_PORTS[s.kind],
        "database": s.database.strip(),
        "user": s.username.strip(),
        "password": decrypt(s.password_enc) if s.password_enc else "",
    }


async def run_query(s: DataSource, sql: str, max_rows: int) -> QueryResult:
    """在只读事务里执行（SQL 必须已经过 sql_guard），最多取 max_rows 行，多一行用来判断有没有截断。"""
    timeout = max(1, min(MAX_TIMEOUT, s.timeout_seconds or 15))
    started = time.monotonic()
    try:
        if s.kind == "postgres":
            columns, rows = await asyncio.wait_for(_pg(s, sql, max_rows + 1, timeout), timeout + CONNECT_TIMEOUT + 5)
        else:
            fn = _mysql if s.kind == "mysql" else _mssql
            columns, rows = await asyncio.wait_for(asyncio.to_thread(fn, s, sql, max_rows + 1, timeout), timeout + CONNECT_TIMEOUT + 5)
    except asyncio.TimeoutError as exc:
        raise DataSourceError(f"查询超时（超过 {timeout} 秒），已放弃。请缩小范围（加条件、按日期筛选、先汇总）") from exc
    except DataSourceError:
        raise
    except Exception as exc:  # noqa: BLE001 — 驱动的异常五花八门，统一成看得懂的一句
        raise DataSourceError(_friendly(exc, s)) from exc
    truncated = len(rows) > max_rows
    return QueryResult(columns, [list(r) for r in rows[:max_rows]], truncated, int((time.monotonic() - started) * 1000))


def _friendly(exc: Exception, s: DataSource) -> str:
    text = str(exc).strip().splitlines()[0] if str(exc).strip() else type(exc).__name__
    password = decrypt(s.password_enc) if s.password_enc else ""
    if password:
        text = text.replace(password, "***")
    lower = text.lower()
    if any(k in lower for k in ("timeout", "timed out", "canceling statement", "max_execution_time", "max_statement_time", "execution was interrupted")):
        return "查询超时，已被数据库中止。请缩小范围（加条件、按日期筛选、先汇总）"
    if "read-only" in lower or "read only" in lower:
        return "这个连接是只读的，不能改数据"
    return f"数据库报错：{text[:300]}"


async def _pg(s: DataSource, sql: str, limit: int, timeout: int) -> tuple[list[str], list[tuple]]:
    import asyncpg

    p = _conn_params(s)
    conn = await asyncpg.connect(
        host=p["host"], port=p["port"], user=p["user"], password=p["password"], database=p["database"],
        timeout=CONNECT_TIMEOUT, ssl="require" if s.use_tls else False,
        server_settings={"application_name": "flyknitbuddy-data", "default_transaction_read_only": "on"},
    )
    try:
        async with conn.transaction(readonly=True):
            await conn.execute(f"SET LOCAL statement_timeout = {int(timeout * 1000)}")
            await conn.execute("SET LOCAL lock_timeout = 3000")
            stmt = await conn.prepare(sql)
            columns = [a.name for a in stmt.get_attributes()]
            cursor = await stmt.cursor()
            rows = await cursor.fetch(limit)
        return columns, [tuple(r) for r in rows]
    finally:
        await conn.close(timeout=5)


def _mysql(s: DataSource, sql: str, limit: int, timeout: int) -> tuple[list[str], list[tuple]]:
    import pymysql
    import pymysql.cursors

    p = _conn_params(s)
    conn = pymysql.connect(
        host=p["host"], port=p["port"], user=p["user"], password=p["password"], database=p["database"],
        connect_timeout=CONNECT_TIMEOUT, read_timeout=timeout + 5, write_timeout=timeout + 5,
        charset="utf8mb4", autocommit=False, ssl={"ssl": {}} if s.use_tls else None,
        cursorclass=pymysql.cursors.SSCursor,
    )
    try:
        with conn.cursor() as c:
            # MySQL 用 max_execution_time（毫秒），MariaDB 用 max_statement_time（秒）：都试一下，不认的忽略
            for stmt in (f"SET SESSION max_execution_time = {int(timeout * 1000)}", f"SET SESSION max_statement_time = {int(timeout)}"):
                try:
                    c.execute(stmt)
                except pymysql.MySQLError:
                    pass
            c.execute("SET SESSION TRANSACTION READ ONLY")
            c.execute("START TRANSACTION READ ONLY")
        cursor = conn.cursor()
        cursor.execute(sql)
        columns = [d[0] for d in cursor.description or []]
        rows = cursor.fetchmany(limit)
        return columns, [tuple(r) for r in rows]
    finally:
        # 不读剩下的行：直接断开（流式游标正常关闭会把结果读完）
        try:
            conn._force_close()  # noqa: SLF001
        except Exception:  # noqa: BLE001
            pass


def _mssql(s: DataSource, sql: str, limit: int, timeout: int) -> tuple[list[str], list[tuple]]:
    import pytds

    p = _conn_params(s)
    conn = pytds.connect(
        server=p["host"], port=p["port"], database=p["database"], user=p["user"], password=p["password"],
        login_timeout=CONNECT_TIMEOUT, timeout=timeout, autocommit=False,
        appname="flyknitbuddy-data", **({"cafile": None, "validate_host": False, "enc_login_only": False} if s.use_tls else {}),
    )
    try:
        c = conn.cursor()
        # SQL Server 没有只读事务：靠 sql_guard + 只读账号；锁等待最多 3 秒，读未提交避免挡住业务写入
        c.execute("SET LOCK_TIMEOUT 3000; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;")
        c.execute(sql)
        columns = [d[0] for d in c.description or []]
        rows = c.fetchmany(limit)
        return columns, [tuple(r) for r in rows]
    finally:
        try:
            conn.rollback()
        except Exception:  # noqa: BLE001
            pass
        try:
            conn.close()
        except Exception:  # noqa: BLE001
            pass


# ---------- 表 / 字段 ----------
async def list_objects(s: DataSource) -> list[tuple[str, str]]:
    """允许名单展开成实际存在的对象：[(名字, 类型)]。schema.* 按数据库里的实际表 / 视图展开。"""
    schema = allowlist(s).default_schema
    sql = {
        "postgres": "SELECT table_schema, table_name, table_type FROM information_schema.tables "
                    "WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1, 2",
        "mysql": "SELECT table_schema, table_name, table_type FROM information_schema.tables "
                 "WHERE table_schema = DATABASE() ORDER BY 1, 2",
        "sqlserver": "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES ORDER BY 1, 2",
    }[s.kind]
    result = await run_query(s, sql, 5000)
    al = allowlist(s)
    out = []
    for sch, name, typ in result.rows:
        if al.allows([str(sch), str(name)]):
            label = str(name) if str(sch).lower() == schema.lower() else f"{sch}.{name}"
            out.append((label, "视图" if "VIEW" in str(typ).upper() else "表"))
    return out


async def describe(s: DataSource, table: str) -> list[tuple[str, str, str]]:
    parts = [p.strip().strip('"`[]') for p in table.split(".")]
    if not allowlist(s).allows(parts):
        raise DataSourceError(f"不能查「{table}」：不在 IT 允许的表 / 视图里。先用 list_tables 看能查哪些")
    schema = parts[0] if len(parts) == 2 else allowlist(s).default_schema
    name = parts[-1]
    # 名字只拼进字符串常量：先过一遍白名单校验，再把单引号转义
    q = lambda v: "'" + v.replace("'", "''") + "'"  # noqa: E731
    where_schema = f"table_schema = {q(schema)}" if schema else "table_schema = DATABASE()"
    sql = (
        f"SELECT column_name, data_type, is_nullable FROM information_schema.columns "
        f"WHERE {where_schema} AND table_name = {q(name)} ORDER BY ordinal_position"
    )
    if s.kind == "sqlserver":
        sql = sql.replace("column_name", "COLUMN_NAME").replace("information_schema", "INFORMATION_SCHEMA")
    result = await run_query(s, sql, 2000)
    if not result.rows:
        raise DataSourceError(f"没找到「{table}」（或者没有权限看它的字段）")
    return [(str(r[0]), str(r[1]), "可空" if str(r[2]).upper().startswith("Y") else "") for r in result.rows]


def render(result: QueryResult) -> str:
    """查询结果写成一张文字表（| 分隔），给模型看。"""
    def cell(v: Any) -> str:
        if v is None:
            return ""
        if isinstance(v, (bytes, bytearray, memoryview)):
            return f"<二进制 {len(bytes(v))} 字节>"
        if isinstance(v, (dt.datetime, dt.date, dt.time)):
            return v.isoformat(sep=" ") if isinstance(v, dt.datetime) else v.isoformat()
        if isinstance(v, decimal.Decimal):
            return format(v, "f")
        if isinstance(v, uuid.UUID):
            return str(v)
        text = str(v).replace("\r", " ").replace("\n", " ").replace("|", "／")
        return text if len(text) <= MAX_CELL_CHARS else text[:MAX_CELL_CHARS] + "…"

    lines = [" | ".join(result.columns)]
    size = len(lines[0])
    shown = 0
    for row in result.rows:
        line = " | ".join(cell(v) for v in row)
        if size + len(line) > MAX_RESULT_CHARS:
            break
        lines.append(line)
        size += len(line) + 1
        shown += 1
    note = f"共 {shown} 行，耗时 {result.elapsed_ms} 毫秒"
    if result.truncated or shown < len(result.rows):
        note += "。结果被截断了（还有更多行）：要全部数据请加条件或先 GROUP BY 汇总，不要指望一次拿全"
    return "\n".join(lines) + "\n\n" + note


# ---------- 次数限制 ----------
_calls: dict[tuple[int, str], deque] = defaultdict(deque)


def _rate_ok(device_id: int, source_id: str) -> bool:
    now = time.monotonic()
    q = _calls[(device_id, source_id)]
    while q and now - q[0] > 60:
        q.popleft()
    if len(q) >= RATE_PER_MINUTE:
        return False
    q.append(now)
    return True


# ---------- MCP ----------
def tool_specs(s: DataSource) -> list[dict]:
    read_only = {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": True, "openWorldHint": False}
    dialect = {"postgres": "PostgreSQL", "mysql": "MySQL", "sqlserver": "SQL Server（T-SQL，取前几行用 TOP）"}[s.kind]
    return [
        {
            "name": "list_tables",
            "description": f"列出「{s.name}」里能查的表和视图，以及 IT 写的业务说明（字段含义、口径）。查询前先看这个。",
            "inputSchema": {"type": "object", "properties": {}},
            "annotations": read_only,
        },
        {
            "name": "describe_table",
            "description": "看一个表 / 视图有哪些字段、什么类型。",
            "inputSchema": {"type": "object", "properties": {"table": {"type": "string", "description": "表或视图名，如 v_sales 或 rpt.v_sales"}}, "required": ["table"]},
            "annotations": read_only,
        },
        {
            "name": "query",
            "description": (
                f"在「{s.name}」上执行一条只读 SELECT（{dialect}），返回前 {s.max_rows} 行。"
                "只能查 list_tables 里列出的表 / 视图；不能改数据、不能多条语句。"
                "数据多时先用 WHERE 筛选、GROUP BY 汇总，再把结论告诉员工。"
            ),
            "inputSchema": {"type": "object", "properties": {"sql": {"type": "string", "description": "一条 SELECT 语句"}}, "required": ["sql"]},
            "annotations": read_only,
        },
    ]


async def _audit(session: AsyncSession, device: Device, s: DataSource, tool: str, args: str, status: str, summary: str) -> None:
    session.add(AuditLog(
        device_id=device.id, machine_name=device.machine_name or "", user_name=device.user_name or "",
        tool_name=f"mcp__{vendor_id(s.id)}__{tool}", arguments=args[:4000], scene="agent",
        risk="blocked" if status == "blocked" else "auto", decision="blocked" if status == "blocked" else "auto",
        status=status, summary=summary[:500], actor="data_source", mcp_source=f"data_source:{s.id}",
    ))
    await session.commit()


async def call_tool(session: AsyncSession, device: Device, s: DataSource, name: str, args: dict) -> tuple[bool, str]:
    """返回 (是否出错, 文字)。"""
    if name not in TOOLS:
        return True, f"没有工具 {name}"
    if not _rate_ok(device.id, s.id):
        await _audit(session, device, s, name, json.dumps(args, ensure_ascii=False), "blocked", "查询太频繁")
        return True, f"查询太频繁（每分钟最多 {RATE_PER_MINUTE} 次），请合并查询或稍后再试"
    try:
        if name == "list_tables":
            objects = await list_objects(s)
            lines = [f"{n}（{t}）" for n, t in objects] or ["（名单里的表 / 视图在数据库里都没找到，请联系 IT）"]
            text = "能查的表和视图：\n" + "\n".join(lines)
            if s.detail.strip():
                text += "\n\nIT 写的说明：\n" + s.detail.strip()
            await _audit(session, device, s, name, "", "ok", f"{len(objects)} 个对象")
            return False, text
        if name == "describe_table":
            table = str(args.get("table") or "").strip()
            cols = await describe(s, table)
            await _audit(session, device, s, name, table, "ok", f"{len(cols)} 个字段")
            return False, f"{table} 的字段：\n" + "\n".join(f"{c}  {t}  {n}".rstrip() for c, t, n in cols)
        sql = str(args.get("sql") or "")
        try:
            checked = sql_guard.check(sql, allowlist(s), s.kind)
        except sql_guard.QueryRejected as exc:
            await _audit(session, device, s, name, sql, "blocked", str(exc))
            return True, f"查询没有执行：{exc}"
        result = await run_query(s, checked, max(1, min(MAX_ROWS_LIMIT, s.max_rows)))
        await _audit(session, device, s, name, sql, "ok", f"返回 {len(result.rows)} 行{'（截断）' if result.truncated else ''}，{result.elapsed_ms} 毫秒")
        return False, render(result)
    except DataSourceError as exc:
        await _audit(session, device, s, name, str(args.get("sql") or args.get("table") or ""), "error", str(exc))
        return True, str(exc)


async def handle_mcp(session: AsyncSession, device: Device, s: DataSource, message: dict) -> dict | None:
    """处理一条 JSON-RPC 消息（Streamable HTTP，回 JSON）。通知（没有 id）返回 None。"""
    method = message.get("method")
    mid = message.get("id")
    if mid is None:
        return None

    def ok(result: dict) -> dict:
        return {"jsonrpc": "2.0", "id": mid, "result": result}

    if method == "initialize":
        return ok({
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": f"flyknitbuddy-data-{s.id}", "version": "1.0"},
            "instructions": f"「{s.name}」业务数据（只读）。先 list_tables 看能查什么，再用 query 执行 SELECT。",
        })
    if method == "ping":
        return ok({})
    if method == "tools/list":
        return ok({"tools": tool_specs(s)})
    if method == "tools/call":
        params = message.get("params") or {}
        args = params.get("arguments") or {}
        is_error, text = await call_tool(session, device, s, str(params.get("name") or ""), args if isinstance(args, dict) else {})
        return ok({"content": [{"type": "text", "text": text}], "isError": is_error})
    return {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"不支持 {method}"}}


async def test_connection(s: DataSource) -> dict:
    """后台「测试连接」：连得上、名单里的对象有几个找得到、账号是不是只读（能看出来的话）。"""
    objects = await list_objects(s)
    found = {o.lower() for o, _ in objects}
    missing = [o for o in (s.allowed_objects or []) if not o.endswith(".*") and o.lower() not in found
               and o.split(".")[-1].lower() not in found]
    return {"ok": True, "objects": [{"name": n, "type": t} for n, t in objects][:500], "missing": missing}
