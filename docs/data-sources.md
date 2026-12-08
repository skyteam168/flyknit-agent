# 业务数据库（只读连接器）

IT 在后台「业务数据库」登记 ERP / MES / WMS 等系统的只读库，员工办事时 AI 能直接查名单里的表和视图（库存、订单、产量…），
不用员工先导出 Excel。

总开关在设置 `data_sources.enabled`，**默认关**；关着时员工端列表里没有这些连接器，查询接口一律 404。

## 为什么做成服务端托管的 MCP 连接器

- 员工端看到的是一个普通 MCP 连接器 `db-<标识>`（Streamable HTTP），连接、确认、审计、按工具名禁用、专家的 `mcp_servers` 收紧
  都走员工端已有的那一套，没有给底座加分支。
- 查询在**服务端**执行：数据库地址、账号、密码只在服务端（密码用 `crypto.encrypt` 加密存储），不下发到员工电脑；
  员工电脑也不需要能访问数据库所在网段。
- 不能做成员工自建的连接器：凭证会落到员工电脑、SQL 检查也只能在客户端做，绕得过。

## 员工端拿到什么

`GET /api/v1/client/mcp/vendors` 里，对总开关打开、数据源启用、这台电脑在使用范围内的每个数据源，合成一条连接器：

| 字段 | 值 |
| --- | --- |
| `id` | `db-<标识>` |
| `transport` / `url` | `http`，`<服务端>/api/v1/mcp/data/<标识>` |
| `headers` | `Authorization: Bearer ${FLYKNIT_DATA_TOKEN}` |
| 预填 `FLYKNIT_DATA_TOKEN` | `fkds.<设备 id>.<HMAC>`，`needs_input` 为空，员工不用填 |
| `examples` | IT 写的示例查询（最多 8 条） |
| `readonly_tools` | 三个工具都是只读 |

凭证按「电脑 + 数据源」签，HMAC 里带了这台电脑的 `token_hash`：换设备令牌、禁用电脑后立即失效；
移出使用范围、停用数据源、关总开关后接口直接拒绝（403 / 404）。后台新建普通连接器时 `db-<已有数据源标识>` 被占用，不能冒名。

## 三道闸

1. **SQL 检查**（`services/sql_guard.py`，服务端先过）：只允许单条 `SELECT` / `WITH`；拦写语句、`INTO`、`FOR UPDATE/SHARE`、
   注释里的执行提示（`/*! */`、`/*+ */`）、变量和参数（`@`、`:=`、`?`，PostgreSQL 的 `$`）、带 schema 的函数调用、
   危险函数和系统对象（`pg_*`、`xp_*`、`sp_*`、`sys.*`、`sleep`、`benchmark`、`load_file`、`dblink`、`openrowset`…）；
   `FROM` / `JOIN` 里出现的每个表都要在名单里（CTE 名只在定义之后可见，不能拿 CTE 名遮住真表）。
2. **只读事务**：PostgreSQL 只读事务（`readonly=True`）+ `SET LOCAL statement_timeout`；MySQL / MariaDB `START TRANSACTION READ ONLY` +
   `max_execution_time` / `max_statement_time`；SQL Server `LOCK_TIMEOUT` + `READ UNCOMMITTED`（不加锁、不挡业务）。
   取数用游标 / 流式，最多取 `max_rows + 1` 行判断是否截断，超时就断开连接。
3. **只读账号**：后台和帮助中心都要求 IT 用只读账号，并只把需要的字段做成视图再列进名单。这是最后一道。

另外：每次最多返回 `max_rows` 行（1~1000，默认 200），超时 `timeout_seconds`（1~120，默认 15），单元格超过 300 字截断，
整段结果最多 6 万字；每台电脑每个数据源每分钟最多 30 次（模型循环出错时别把数据库打垮）。

## 工具

| 工具 | 作用 | 注解 |
| --- | --- | --- |
| `list_tables` | 名单里实际存在的表 / 视图 + IT 写的数据说明 | `readOnlyHint` |
| `describe_table` | 某个表 / 视图的字段和类型（只限名单里的） | `readOnlyHint` |
| `query` | 执行一条只读 SQL，结果是表格文本 | `readOnlyHint` |

员工端照常按 MCP 规则处理（只读工具，没有外部写操作）；专家的 `mcp_servers` 仍然可以把它收掉。

## 审计

每次调用（含被 SQL 检查拒绝的、超时的、出错的）写一条 `AuditLog`：`actor="data_source"`、`mcp_source="data_source:<标识>"`、
设备、工具名 `mcp__db-<标识>__<工具>`、参数里的 SQL（截断到 4000 字）、状态（`ok` / `blocked` / `error`）和摘要（行数、耗时或被拒原因）。**不记查询结果**。数据库报错给模型看之前会去掉密码。

## 接口

- 后台（`require_admin`）：`GET/PUT /api/v1/admin/data-sources/settings`；`GET/POST /api/v1/admin/data-sources`；
  `PUT/DELETE /api/v1/admin/data-sources/{id}`；`POST /api/v1/admin/data-sources/{id}/test`（用保存的设置连一次，列出名单里找到 / 没找到的对象）。
  密码只写：输出只有 `has_password`，更新时空密码 = 不改。
- 员工端：`POST /api/v1/mcp/data/{id}`（JSON-RPC，支持批量；通知回 202；`GET` 回 405）。

## 驱动

PostgreSQL 用已有的 `asyncpg`；MySQL / MariaDB 用 `PyMySQL`（`SSCursor` 流式取数）；SQL Server 用 `python-tds`（纯 Python，不需要 ODBC）。
后两个是同步驱动，放在线程里跑。

## 测试

`server/tests/test_data_sources.py`：SQL 检查的允许 / 拒绝用例、凭证与范围、密码不出服务端、标识冲突、被拒查询有审计且没执行。
`test_real_database_end_to_end` 在真库上跑（建临时库，跑完删除），设了对应环境变量才跑：

```
FLYKNIT_TEST_DS_PG=postgresql://postgres:密码@127.0.0.1:5432/postgres
FLYKNIT_TEST_DS_MYSQL=mysql://root:密码@127.0.0.1:3306/
FLYKNIT_TEST_DS_MSSQL=mssql://sa:密码@127.0.0.1:1433/
```

CI 的 server 任务起了 PostgreSQL、MariaDB、SQL Server 三个服务，单独跑这一步。
