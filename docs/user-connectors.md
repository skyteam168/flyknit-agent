# 员工自己添加连接器

一般员工用公司下发的连接器就够了。懂 AI 的人（CTO、IT、开发）看到 GitHub 上或第三方有好用的 MCP 服务时，
可以在员工端「连接器」页自己添加，不用等 IT 在后台统一配。

这是 CLAUDE.md 第 6 条「员工不能自建连接器」的**唯一放宽**。下面的约束都在服务端或 Core 执行，不靠提示词。

## 开关

- 安全中心 `user_connectors`「员工自己添加连接器」：**默认关、锁定**，按全厂 / 部门 / 单台电脑打开（`device_security.effective_for`）。
- 关着时：
  - 员工端不显示「添加连接器」；
  - 服务端拒绝新增和修改（403）；
  - 已经加过的**立即停止下发**，AI 用不到；
  - 删除不受开关限制，员工随时能删自己加的。

## 能加什么

第一期只收**在线服务**（http / sse），不收本机程序（npx / uvx）。本机程序等于在员工电脑上跑任意代码，以后单独评估。

服务端在 `user_connector_service.validate` 里检查：

| 检查 | 规则 |
| --- | --- |
| 连接方式 | 只能 `http` / `sse`；`command` / `args` / `env` 一律丢弃（Core 侧 `McpUserConnectorFeature.Check` 也丢一遍） |
| 网址 | 公网必须 `https://`；明文 http 只允许内网地址（localhost、无点主机名、私有 IP、`.local` `.lan` `.internal` `.corp`）；网址里不许带用户名密码；不许整个网址是占位符 |
| 密钥 | 请求头名和查询参数名像密钥（auth / token / key / secret / cookie / session / passw / credential / signature）时，值必须是 `${填写项}`；任何像令牌的长串字面量（24 位以上）直接拒收 |
| 数量 | 每台电脑最多 20 个；每个最多 10 个请求头、8 个填写项 |
| 标识 | 服务端生成 `my-<名字>-<4 位随机>`，和公司连接器、别人的都不重名；工具名是 `mcp__my-…__工具` |

密钥本身从不经过服务端：员工点「连接」时填，`McpService` 加密存在本机（Windows 用 DPAPI；Mac 用钥匙串里的密钥加密），和公司连接器的填写项一样。

## 下发与使用

- 存在服务端 `user_mcp_connectors` 表，按电脑（`device_id`）隔离，**只下发给添加它的那台电脑**。
- 走同一条链路：`GET /client/mcp/vendors`（`source_type = "user"`）→ `McpService` → `ToolRegistry`。确认、审计都和公司连接器一样。
- 加完马上能用：保存后员工端刷新连接器列表，点「连接」就行。

### 确认比公司连接器更严（`McpTool`，`userAdded = true`）

- 对方没声明只读的操作**每次都问**，`AlwaysAsk`，不能「以后自动」；
- 不交给 AI 审核员（`ActionReview.Eligible` 对 `AlwaysAsk` 返回否）；
- 没有「本任务内同意一次」；
- IT 的只读工具名单不适用（这份配置是员工写的，不是 IT 审过的）。

对方声明只读（`readOnlyHint`）的工具和公司连接器一样直接用。

### 审计

审计日志的来源记 `user:<电脑 id>`（`audit_sources`），IT 能看出是哪台电脑自己加的连接器做了什么。

## 搜索 MCP 官方目录

- 员工端「添加连接器 → 搜索 MCP 官方目录」经服务端查 `registry.modelcontextprotocol.io`。服务端缓存 10 分钟，最多缓存 200 条。
- 员工电脑不直连外网目录。
- 结果只列有在线地址（remotes）的服务；只能本机跑的服务选了会提示「第一期只支持在线服务」。
- 选中后服务端把目录条目转成草稿（`POST /client/mcp/mine/registry`）。草稿照样过上面的检查，员工确认后才保存。
- 目录挂了返回 502，员工可以改成直接填网址。

## 后台

后台「MCP 连接器」页底部「员工自己添加的」：

- 看哪台电脑、哪个员工、哪个部门加了什么（看不到密钥）；
- 删除：员工那台电脑同步后断开、不再显示；
- 收进公司目录：复制成一个**默认关闭**的公司连接器（标识默认去掉 `my-` 和随机尾巴，不能以 `my-` 开头）。IT 再配使用范围、密钥后打开；员工自己那份不受影响。

## 接口

| 端 | 接口 |
| --- | --- |
| 员工端 | `GET /api/v1/client/mcp/mine`（`{enabled, max, items}`）、`POST` / `PUT /{id}`、`DELETE /{id}`、`GET /search?q=`、`POST /registry` |
| 后台 | `GET /api/v1/admin/mcp/user-connectors`、`DELETE /{id}`、`POST /{id}/adopt` |
| 桥接 | `mcp.mine.list` / `save` / `delete` / `search` / `registry`（`McpUserConnectorFeature`，功能模块，不进 `WebBridge` 的 switch） |

## 测试

- 服务端：`server/tests/test_user_connectors.py`（开关、按电脑隔离、部门开关、各种拒收、内网 http、数量上限、审计来源、目录搜索 / 缓存 / 草稿、后台查看 / 收进 / 删除、设备调不了后台接口）。
- Core：`McpUserConnectorTests`（每次都问、不交给审核员、不能记规则、字段名转换、开关关时只能列和删）。
