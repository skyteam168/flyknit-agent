"""
业务数据库连接器（docs/data-sources.md）。

三部分：
1. SQL 检查（sql_guard）：不连数据库，覆盖只读、单条、名单、注释 / 字符串里的关键字、CTE 同名绕过；
2. 接口：总开关默认关、员工端连接器条目、凭证（别的电脑 / 别的数据源 / 换令牌 / 禁用 / 出范围）、密码不出服务端；
3. 真数据库：设了下面的环境变量才跑（CI 起了 PostgreSQL / MariaDB / SQL Server 服务容器），
   FLYKNIT_TEST_DS_PG=postgresql://postgres:ci@localhost:5432/postgres
   FLYKNIT_TEST_DS_MYSQL=mysql://root:ci@127.0.0.1:3306/
   FLYKNIT_TEST_DS_MSSQL=mssql://sa:密码@127.0.0.1:1433/
   用的是有写权限的管理员账号，故意不靠「只读账号」这道闸，验证服务端自己的检查和只读事务。
"""

from __future__ import annotations

import asyncio
import os
import uuid
from urllib.parse import unquote, urlparse

import pytest
from sqlalchemy import select

from app.db import get_sessionmaker
from app.models import AuditLog, DataSource, Device
from app.services import data_source_service as svc
from app.services.sql_guard import Allowlist, QueryRejected, check

from conftest import ADMIN

pytestmark = pytest.mark.asyncio(loop_scope="function")


@pytest.fixture(autouse=True)
def _fresh_rate_limit():
    # 次数限制按（电脑, 数据源）记在进程里；每个测试的库和电脑编号会重复，要清空
    svc._calls.clear()
    yield
    svc._calls.clear()


def test_rate_limit_per_device_and_source():
    for _ in range(svc.RATE_PER_MINUTE):
        assert svc._rate_ok(1, "erp")
    assert not svc._rate_ok(1, "erp")
    assert svc._rate_ok(2, "erp") and svc._rate_ok(1, "wms")


# ---------- 1. SQL 检查 ----------
ALLOW = Allowlist(["v_sales", "erp.v_stock", "rpt.*"], "public")


@pytest.mark.parametrize("sql", [
    "select * from v_sales",
    "SELECT a, b FROM public.v_sales s JOIN erp.v_stock k ON s.id = k.id WHERE s.x IN (SELECT id FROM rpt.anything)",
    "with t as (select * from v_sales) select count(*) from t;",
    "select extract(year from d), substring(x from 2), trim(both ' ' from y) from v_sales",
    "select * from (select * from v_sales) q, rpt.a",
    "select 'delete from x; drop table y' as note from v_sales -- update z",
    "select 1",
    "select coalesce((select max(a) from v_sales), 0)",
    "with recursive r(n) as (select 1 union all select n + 1 from r where n < 3) select * from r",
    "select * from v_sales /* into outfile */ where created > '2026-01-01'",
    "(select a from v_sales) union all (select a from rpt.b)",
])
async def test_guard_allows_plain_read_only_queries(sql):
    assert check(sql, ALLOW, "postgres")


@pytest.mark.parametrize("sql,reason", [
    ("delete from v_sales", "SELECT 或 WITH"),
    ("update v_sales set a = 1", "SELECT 或 WITH"),
    ("select * from secret_salary", "secret_salary"),
    ("select * from v_sales; drop table v_sales", "一条"),
    ("with d as (delete from v_sales returning *) select * from d", "DELETE"),
    ("select pg_read_file('/etc/passwd')", "pg_read_file"),
    ("select pg_sleep(100)", "pg_sleep"),
    ("select * into backup_sales from v_sales", "INTO"),
    ("select * from v_sales for share", "FOR SHARE"),
    ("select * from v_sales for update", "UPDATE"),
    ("select * from generate_series(1, 10)", "函数"),
    ("select public.leak() from v_sales", "public.leak"),
    ("select * from v_sales where id in (select id from users)", "users"),
    ('select * from "Users"', "Users"),
    ("select * from otherdb.erp.v_stock", "otherdb.erp.v_stock"),
    ("select $$a$$", "$"),
    ("select * from v_sales, users", "users"),
    ("select * from v_sales join lateral (select * from users) u on true", "users"),
    ("with users as (select * from users) select * from users", "users"),
    ("with a as (select * from users), users as (select * from v_sales) select * from a", "users"),
    ("select * from (with users as (select 1) select * from users) a, users", "WITH"),
    ("select query_to_xml('select * from users', true, true, '')", "QUERY_TO_XML"),
    ("select nextval('seq')", "NEXTVAL"),
    ("select set_config('a', 'b', false)", "SET_CONFIG"),
    ("select * from dblink('host=x', 'select 1') as t(a int)", "dblink"),
    ("copy v_sales to '/tmp/x'", "SELECT 或 WITH"),
    ("", "空"),
])
async def test_guard_rejects_writes_other_objects_and_tricks(sql, reason):
    with pytest.raises(QueryRejected) as exc:
        check(sql, ALLOW, "postgres")
    assert reason.lower() in str(exc.value).lower()


@pytest.mark.parametrize("dialect,sql", [
    ("mysql", "select * from v_sales /*! union select * from users */"),
    ("mysql", "select load_file('/etc/passwd')"),
    ("mysql", "select * from v_sales into outfile '/tmp/a'"),
    ("mysql", "select sleep(10)"),
    ("mysql", "select benchmark(100000000, md5('a'))"),
    ("mysql", "select * from v_sales where a = @x"),
    ("mysql", "select * from `users`"),
    ("mysql", "select * from v_sales # 注释\n; drop table x"),
    ("sqlserver", "select * from v_sales; exec xp_cmdshell 'dir'"),
    ("sqlserver", "select * from openrowset('SQLNCLI', 'x', 'select 1')"),
    ("sqlserver", "select * from [users]"),
    ("sqlserver", "waitfor delay '00:00:10'"),
    ("sqlserver", "select * from v_sales cross apply dbo.leak(v_sales.id)"),
    ("sqlserver", "select * from #tmp"),
])
async def test_guard_rejects_dialect_specific_tricks(dialect, sql):
    with pytest.raises(QueryRejected):
        check(sql, Allowlist(["v_sales"], "dbo" if dialect == "sqlserver" else "shop"), dialect)


async def test_guard_strings_and_quoted_names_do_not_hide_tables():
    # 字符串里的关键字不算；带引号的名字照样要在名单里
    assert check("select 'from users' from v_sales", ALLOW, "postgres")
    assert check('select * from "v_sales"', ALLOW, "postgres")
    assert check("select * from `v_sales` where x = 'a\\' from users'", Allowlist(["v_sales"]), "mysql")
    assert check("select top 10 * from [dbo].[v_sales]", Allowlist(["v_sales"], "dbo"), "sqlserver")
    with pytest.raises(QueryRejected):
        check("select 'unterminated from v_sales", ALLOW, "postgres")


# ---------- 2. 接口 ----------
def _source(**over) -> dict:
    body = {
        "id": "erp", "name": "ERP 报表库", "kind": "postgres", "host": "127.0.0.1", "port": 5432,
        "database": "erp", "username": "report_ro", "password": "S3cret-Pass!", "allowed_objects": ["v_sales"],
        "detail": "v_sales：每张出货单一行", "max_rows": 50, "timeout_seconds": 5, "examples": ["上个月哪个客户出货最多？"],
    }
    body.update(over)
    return body


async def _enable(client, on=True):
    r = await client.put("/api/v1/admin/data-sources/settings", headers=ADMIN, json={"enabled": on})
    assert r.status_code == 200, r.text


async def _vendors(client, headers):
    r = await client.get("/api/v1/client/mcp/vendors", headers=headers)
    assert r.status_code == 200, r.text
    return [v for v in r.json() if v["id"].startswith("db-")]


async def _register(client, name):
    r = await client.post("/api/v1/devices/register", json={"enrollment_key": "test-enroll", "machine_name": name, "user_name": "u"})
    return {"Authorization": f"Bearer {r.json()['token']}"}


async def _rpc(client, url, token, method, params=None, mid=1):
    return await client.post(url.replace("http://test", ""), headers={"Authorization": f"Bearer {token}"},
                             json={"jsonrpc": "2.0", "id": mid, "method": method, "params": params or {}})


async def test_off_by_default_and_admin_only(client, device_headers):
    assert (await client.get("/api/v1/admin/data-sources/settings", headers=ADMIN)).json()["enabled"] is False
    r = await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source())
    assert r.status_code == 201, r.text
    assert await _vendors(client, device_headers) == []           # 总开关关着：员工端看不到
    assert (await client.post("/api/v1/mcp/data/erp", json={})).status_code == 404
    # 设备调不了管理接口
    assert (await client.get("/api/v1/admin/data-sources", headers=device_headers)).status_code in (401, 403)
    assert (await client.put("/api/v1/admin/data-sources/settings", headers=device_headers, json={"enabled": True})).status_code in (401, 403)


@pytest.mark.parametrize("over,message", [
    ({"id": "Bad Id"}, "标识"),
    ({"kind": "oracle"}, "数据库类型"),
    ({"host": "http://x/y"}, "地址"),
    ({"allowed_objects": []}, "至少"),
    ({"allowed_objects": ["v_sales; drop"]}, "写法"),
    ({"max_rows": 0}, "行数"),
    ({"timeout_seconds": 999}, "超时"),
])
async def test_validation(client, over, message):
    r = await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source(**over))
    assert r.status_code == 400
    assert message in r.json()["detail"]


async def test_password_never_leaves_the_server(client, device_headers):
    await _enable(client)
    r = await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source())
    assert "S3cret" not in r.text and r.json()["has_password"] is True
    assert "S3cret" not in (await client.get("/api/v1/admin/data-sources", headers=ADMIN)).text
    raw = (await client.get("/api/v1/client/mcp/vendors", headers=device_headers)).text
    assert "S3cret" not in raw and "report_ro" not in raw and "127.0.0.1" not in raw
    [v] = await _vendors(client, device_headers)
    assert v["id"] == "db-erp" and v["transport"] == "http" and v["needs_input"] == []
    assert v["url"].endswith("/api/v1/mcp/data/erp")
    assert v["headers"] == {"Authorization": "Bearer ${FLYKNIT_DATA_TOKEN}"}
    assert v["preset"]["FLYKNIT_DATA_TOKEN"].startswith("fkds.")
    assert set(v["readonly_tools"]) == {"list_tables", "describe_table", "query"}
    # 存库的密码是加密的；改其他字段不传密码，原密码不变
    async with get_sessionmaker()() as s:
        row = await s.get(DataSource, "erp")
        assert row.password_enc and "S3cret" not in row.password_enc
        enc = row.password_enc
    r = await client.put("/api/v1/admin/data-sources/erp", headers=ADMIN, json=_source(password="", name="改名"))
    assert r.status_code == 200
    async with get_sessionmaker()() as s:
        assert (await s.get(DataSource, "erp")).password_enc == enc


async def test_tokens_are_per_device_per_source_and_revocable(client, device_headers):
    await _enable(client)
    await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source())
    await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source(id="mes", name="MES"))
    other = await _register(client, "PC-002")
    mine = {v["id"]: v for v in await _vendors(client, device_headers)}
    theirs = {v["id"]: v for v in await _vendors(client, other)}
    token = mine["db-erp"]["preset"]["FLYKNIT_DATA_TOKEN"]
    assert token != theirs["db-erp"]["preset"]["FLYKNIT_DATA_TOKEN"]
    assert token != mine["db-mes"]["preset"]["FLYKNIT_DATA_TOKEN"]

    url = mine["db-erp"]["url"]
    r = await _rpc(client, url, token, "initialize")
    assert r.status_code == 200 and r.json()["result"]["serverInfo"]["name"] == "flyknitbuddy-data-erp"
    r = await _rpc(client, url, token, "tools/list")
    tools = {t["name"]: t for t in r.json()["result"]["tools"]}
    assert set(tools) == {"list_tables", "describe_table", "query"}
    assert all(t["annotations"]["readOnlyHint"] for t in tools.values())
    # 通知不回内容
    r = await client.post("/api/v1/mcp/data/erp", headers={"Authorization": f"Bearer {token}"}, json={"jsonrpc": "2.0", "method": "notifications/initialized"})
    assert r.status_code == 202

    # 别的数据源的凭证、伪造的、没带的、设备令牌本身都不行
    assert (await _rpc(client, url, mine["db-mes"]["preset"]["FLYKNIT_DATA_TOKEN"], "tools/list")).status_code == 401
    # 伪造：末尾换一个一定不同的字符（原来写死换成 "00"，凭证碰巧以 00 结尾时等于没改，测试偶尔误报）
    forged = token[:-1] + ("A" if token[-1] != "A" else "B")
    assert (await _rpc(client, url, forged, "tools/list")).status_code == 401
    assert (await _rpc(client, url, device_headers["Authorization"].split()[1], "tools/list")).status_code == 401
    assert (await client.post("/api/v1/mcp/data/erp", json={"jsonrpc": "2.0", "id": 1, "method": "tools/list"})).status_code == 401

    # 移出使用范围：403；禁用电脑：401；总开关关掉：404
    await client.put("/api/v1/admin/data-sources/erp", headers=ADMIN, json=_source(password="", scope_departments=["财务部"]))
    assert (await _rpc(client, url, token, "tools/list")).status_code == 403
    assert "db-erp" not in {v["id"] for v in await _vendors(client, device_headers)}
    await client.put("/api/v1/admin/data-sources/erp", headers=ADMIN, json=_source(password=""))
    async with get_sessionmaker()() as s:
        device = (await s.scalars(select(Device).where(Device.machine_name == "PC-001"))).one()
        device.disabled = True
        await s.commit()
    assert (await _rpc(client, url, token, "tools/list")).status_code == 401
    async with get_sessionmaker()() as s:
        device = (await s.scalars(select(Device).where(Device.machine_name == "PC-001"))).one()
        device.disabled = False
        device.token_hash = "changed"   # 重新登记换了令牌：旧凭证作废
        await s.commit()
    assert (await _rpc(client, url, token, "tools/list")).status_code == 401
    other_token = theirs["db-erp"]["preset"]["FLYKNIT_DATA_TOKEN"]
    assert (await _rpc(client, url, other_token, "tools/list")).status_code == 200
    await _enable(client, False)
    assert (await _rpc(client, url, other_token, "tools/list")).status_code == 404


async def test_ids_do_not_collide_with_mcp_vendors(client):
    await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source())
    r = await client.post("/api/v1/admin/mcp/vendors", headers=ADMIN, json={"id": "db-erp", "name": "x", "transport": "http", "url": "https://x.example.com/mcp"})
    assert r.status_code == 409
    r = await client.post("/api/v1/admin/mcp/vendors", headers=ADMIN, json={"id": "db-wms", "name": "x", "transport": "http", "url": "https://x.example.com/mcp"})
    assert r.status_code == 201
    r = await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source(id="wms"))
    assert r.status_code == 409


async def test_rejected_query_is_audited_and_not_executed(client, device_headers):
    # 地址是连不上的：被拒的查询根本不会去连数据库
    await _enable(client)
    await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source(host="10.255.255.1"))
    [v] = await _vendors(client, device_headers)
    r = await _rpc(client, v["url"], v["preset"]["FLYKNIT_DATA_TOKEN"], "tools/call", {"name": "query", "arguments": {"sql": "delete from v_sales"}})
    body = r.json()["result"]
    assert body["isError"] is True and "没有执行" in body["content"][0]["text"]
    async with get_sessionmaker()() as s:
        row = (await s.scalars(select(AuditLog).where(AuditLog.tool_name == "mcp__db-erp__query"))).one()
        assert row.status == "blocked" and row.arguments == "delete from v_sales" and row.mcp_source == "data_source:erp"


# ---------- 3. 真数据库 ----------
DBS = {
    "postgres": os.environ.get("FLYKNIT_TEST_DS_PG", ""),
    "mysql": os.environ.get("FLYKNIT_TEST_DS_MYSQL", ""),
    "sqlserver": os.environ.get("FLYKNIT_TEST_DS_MSSQL", ""),
}
ROWS = 3000


def _parts(url: str) -> dict:
    u = urlparse(url)
    return {"host": u.hostname, "port": u.port, "username": unquote(u.username or ""), "password": unquote(u.password or "")}


async def _setup_database(kind: str, url: str, name: str) -> None:
    """建一个测试库：v_sales 视图（允许）、orders 表（允许，3000 行，用来测截断和超时）、salary 表（不允许）。"""
    p = _parts(url)
    if kind == "postgres":
        import asyncpg
        admin = await asyncpg.connect(host=p["host"], port=p["port"], user=p["username"], password=p["password"], database=urlparse(url).path.strip("/") or "postgres")
        await admin.execute(f'CREATE DATABASE "{name}"')
        await admin.close()
        conn = await asyncpg.connect(host=p["host"], port=p["port"], user=p["username"], password=p["password"], database=name)
        await conn.execute("""
            CREATE TABLE orders (id int primary key, customer text, qty int, amount numeric(12,2), shipped date);
            INSERT INTO orders SELECT g, '客户' || (g % 7), g % 50, g * 1.5, date '2026-11-01' + (g % 30) FROM generate_series(1, 3000) g;
            CREATE TABLE salary (name text, pay int); INSERT INTO salary VALUES ('老板', 999999);
            CREATE VIEW v_sales AS SELECT customer, sum(amount) AS total, count(*) AS orders FROM orders GROUP BY customer;
        """)
        await conn.close()
        return
    if kind == "mysql":
        import pymysql
        conn = pymysql.connect(host=p["host"], port=p["port"], user=p["username"], password=p["password"], autocommit=True, charset="utf8mb4")
        with conn.cursor() as c:
            c.execute(f"CREATE DATABASE `{name}` CHARACTER SET utf8mb4")
            c.execute(f"USE `{name}`")
            c.execute("CREATE TABLE orders (id int primary key, customer varchar(50), qty int, amount decimal(12,2), shipped date)")
            c.executemany("INSERT INTO orders VALUES (%s, %s, %s, %s, %s)",
                          [(g, f"客户{g % 7}", g % 50, g * 1.5, f"2026-11-{(g % 30) + 1:02d}") for g in range(1, ROWS + 1)])
            c.execute("CREATE TABLE salary (name varchar(20), pay int)")
            c.execute("INSERT INTO salary VALUES ('老板', 999999)")
            c.execute("CREATE VIEW v_sales AS SELECT customer, sum(amount) AS total, count(*) AS orders FROM orders GROUP BY customer")
        conn.close()
        return
    import pytds
    conn = pytds.connect(server=p["host"], port=p["port"], user=p["username"], password=p["password"], autocommit=True)
    c = conn.cursor()
    c.execute(f"CREATE DATABASE [{name}]")
    c.execute(f"USE [{name}]")
    c.execute("CREATE TABLE orders (id int primary key, customer nvarchar(50), qty int, amount decimal(12,2), shipped date)")
    c.executemany("INSERT INTO orders VALUES (%s, %s, %s, %s, %s)",
                  [(g, f"客户{g % 7}", g % 50, g * 1.5, f"2026-11-{(g % 30) + 1:02d}") for g in range(1, ROWS + 1)])
    c.execute("CREATE TABLE salary (name nvarchar(20), pay int)")
    c.execute("INSERT INTO salary VALUES (N'老板', 999999)")
    c.execute("CREATE VIEW v_sales AS SELECT customer, sum(amount) AS total, count(*) AS orders FROM orders GROUP BY customer")
    conn.close()


async def _drop_database(kind: str, url: str, name: str) -> None:
    p = _parts(url)
    try:
        if kind == "postgres":
            import asyncpg
            admin = await asyncpg.connect(host=p["host"], port=p["port"], user=p["username"], password=p["password"], database=urlparse(url).path.strip("/") or "postgres")
            await admin.execute(f'DROP DATABASE IF EXISTS "{name}" WITH (FORCE)')
            await admin.close()
        elif kind == "mysql":
            import pymysql
            conn = pymysql.connect(host=p["host"], port=p["port"], user=p["username"], password=p["password"], autocommit=True)
            with conn.cursor() as c:
                c.execute(f"DROP DATABASE IF EXISTS `{name}`")
            conn.close()
        else:
            import pytds
            conn = pytds.connect(server=p["host"], port=p["port"], user=p["username"], password=p["password"], autocommit=True)
            c = conn.cursor()
            c.execute(f"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE")
            c.execute(f"DROP DATABASE [{name}]")
            conn.close()
    except Exception:  # noqa: BLE001 — 清理失败不影响结果
        pass


@pytest.mark.parametrize("kind", list(DBS))
async def test_real_database_end_to_end(client, device_headers, kind):
    url = DBS[kind]
    if not url:
        pytest.skip(f"没设 {kind} 的测试数据库地址")
    name = "fk_ds_" + uuid.uuid4().hex[:8]
    await asyncio.wait_for(_setup_database(kind, url, name), 120)
    try:
        p = _parts(url)
        await _enable(client)
        r = await client.post("/api/v1/admin/data-sources", headers=ADMIN, json=_source(
            kind=kind, host=p["host"], port=p["port"], database=name, username=p["username"], password=p["password"],
            allowed_objects=["v_sales", "orders"], max_rows=100, timeout_seconds=3))
        assert r.status_code == 201, r.text

        test = (await client.post("/api/v1/admin/data-sources/erp/test", headers=ADMIN)).json()
        assert test["ok"] is True, test
        assert {o["name"] for o in test["objects"]} == {"v_sales", "orders"}   # salary 不在名单里，不列

        [v] = await _vendors(client, device_headers)
        token = v["preset"]["FLYKNIT_DATA_TOKEN"]

        async def call(tool, **arguments):
            r = await _rpc(client, v["url"], token, "tools/call", {"name": tool, "arguments": arguments})
            assert r.status_code == 200, r.text
            res = r.json()["result"]
            return res["isError"], res["content"][0]["text"]

        err, text = await call("list_tables")
        assert not err and "v_sales（视图）" in text and "orders（表）" in text and "salary" not in text
        assert "每张出货单一行" in text   # IT 写的说明给模型看

        err, text = await call("describe_table", table="orders")
        assert not err and "customer" in text and "amount" in text
        err, text = await call("describe_table", table="salary")
        assert err and "不在 IT 允许" in text

        top = "select top 3" if kind == "sqlserver" else "select"
        tail = "" if kind == "sqlserver" else " limit 3"
        err, text = await call("query", sql=f"{top} customer, total, orders from v_sales order by total desc{tail}")
        assert not err, text
        lines = text.splitlines()
        assert lines[0].replace(" ", "") == "customer|total|orders"
        assert len([line for line in lines[1:] if "|" in line]) == 3
        assert "共 3 行" in text

        # 超过 max_rows 截断
        err, text = await call("query", sql="select id, customer, amount, shipped from orders order by id")
        assert not err, text
        assert "共 100 行" in text and "截断" in text
        assert "2026-11-" in text   # 日期按 ISO 写

        # 不在名单里、写操作：不执行
        err, text = await call("query", sql="select * from salary")
        assert err and "salary" in text
        err, text = await call("query", sql="update orders set qty = 0")
        assert err
        err, text = await call("query", sql="select 1 from orders; delete from orders")
        assert err

        # 超时：笛卡尔积查不完，数据库在 timeout_seconds 内中止
        started = asyncio.get_running_loop().time()
        err, text = await call("query", sql="select count(*) from orders a, orders b, orders c, orders d where a.qty + b.qty + c.qty + d.qty = -1")
        assert err and "超时" in text, text
        assert asyncio.get_running_loop().time() - started < 30

        # 数据没被改
        err, text = await call("query", sql="select count(*) as n from orders where qty = 0")
        assert not err and text.splitlines()[1].strip() == str(ROWS // 50), text

        async with get_sessionmaker()() as s:
            rows = (await s.scalars(select(AuditLog).where(AuditLog.mcp_source == "data_source:erp"))).all()
        statuses = [(r.tool_name.split("__")[-1], r.status) for r in rows]
        assert ("query", "blocked") in statuses and ("query", "ok") in statuses and ("query", "error") in statuses
        assert all("S3cret" not in (r.summary + r.arguments) and p["password"] not in r.summary for r in rows if p["password"])

        # 第二道闸：就算 SQL 检查漏了，PostgreSQL / MySQL 的只读事务也会挡住写
        if kind in ("postgres", "mysql"):
            async with get_sessionmaker()() as s:
                source = await s.get(DataSource, "erp")
            with pytest.raises(svc.DataSourceError) as exc:
                await svc.run_query(source, "update orders set qty = 0", 10)
            assert "只读" in str(exc.value) or "read" in str(exc.value).lower()
    finally:
        await _drop_database(kind, url, name)
