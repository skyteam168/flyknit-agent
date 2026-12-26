# FlyknitBuddy 开发规则（Claude）

本文是本仓库的**开发与改动约定**。改功能、修 bug、加接口前先读完；细节以代码与 `docs/architecture.md` 为准。

## 1. 产品定位

FlyknitBuddy 是面向工厂办公电脑的桌面 AI 助手：悬浮球 + 聊天窗口，支持办事 / 对话 / 翻译；界面语言为简体中文、越南语、英语。

核心分工（不可颠倒）：

| 端 | 负责 | 不负责 |
| --- | --- | --- |
| **客户端**（`client/`） | Agent 循环、工具执行、命令拦截与人工确认、本机记忆/技能/会话、WPF 外壳与 WebView2 UI | 持有模型 Key；直连上游模型 |
| **服务端**（`server/`） | 模型网关与场景路由、设备鉴权、策略/配额/审计、技能库与 MCP/专家配置、管理后台 API | 在员工电脑上执行命令或读写本地文件 |
| **管理后台**（`admin/`） | IT 配置界面（构建产物挂到 `/admin`） | 业务执行 |
| **手机端**（`mobile/`） | 对话/翻译直连服务端；办事经绑定电脑执行 | 绕过电脑端安全确认擅自执行破坏性操作 |
| **执行节点**（`flyknit runner`，可选） | 在一次性容器里跑不碰员工电脑的任务（目前只有回归评测，见 `docs/server-runner-design.md`） | 持有模型 Key；操作员工电脑；确认操作（一律拒绝） |

员工电脑只持有**设备 Token**；模型 Key、上游地址只存在服务端。

## 2. 仓库地图

```
flyknitbuddy/
├── server/                 Python FastAPI（网关、策略、管理、通道、手机）
│   ├── app/routers/        HTTP / WS 路由
│   ├── app/services/       业务逻辑
│   ├── app/static/admin/   admin 构建产物
│   └── tests/
├── client/
│   ├── src/Flyknit.Core/   Agent、工具、安全、记忆、技能、MCP、预览…
│   ├── src/Flyknit.Client/ WPF + WebBridge + AgentHost
│   ├── src/Flyknit.Cli/    命令行 flyknit.exe（-p 无界面任务、acp 给 IDE 用），逻辑在 Core/Headless
│   ├── src/Flyknit.Agent/  运维代理（托管安装与升级）
│   ├── src/Flyknit.Setup/  安装外壳
│   ├── src/Flyknit.Updater/
│   ├── web/                Vue 3 聊天 UI（WebView2）
│   ├── tests/              Core 单元测试
│   └── run.bat / run.ps1   一键编译启动（日志 client/build.log）
├── admin/                  Vue 3 + Element Plus 管理后台源码
├── mobile/                 uni-app x（UTS / uvue）手机端
├── site/                   帮助中心（VitePress）→ server/app/static/help，挂在 /help；不写服务器地址等内部信息
└── docs/                   architecture.md、专家派遣约定等
```

本机数据：`%APPDATA%\Flyknit\`（会话、记忆、技能、设置）。机器级只读技能：`C:\ProgramData\FlyknitBuddy\skills\`。

## 3. 硬性不变量（违反即视为错误）

1. **密钥边界**：客户端不得新增「直接调用上游模型 / 嵌入模型 Key」的路径；一律经 `/api/v1/chat/completions`（及 embeddings / speech 等已有网关）。设备 Token 落盘须 DPAPI。
2. **安全闸门顺序**：`blocked_patterns` → `CommandAnalyzer` 副作用分级 → `PermissionMode` + 工作区 → `ApprovalStore` 前缀规则。不得绕过 `CommandAnalyzer` / `CommandPolicy` / `Permissions`。复合命令按**最危险段**定级。
3. **Destructive 永不自动放行**：删除、覆盖、改注册表/服务/账号、装卸软件等；规则只能放行 `Write` / `Unknown`；解释器与间接执行（`iex`、管道下载、`-EncodedCommand` 等）`CanBeAutomatic=false`，不得记成自动规则。
   **唯一例外是沙箱任务**（`Flyknit.Core/Sandbox`，安全中心 `sandbox_tasks` 默认关）：工具在一次性 Docker 容器里执行、碰不到员工电脑，所以容器内操作不确认（`blocked_patterns` 照拦）；能离开容器的只有出口 `SandboxCreatePullRequest`（只推 `flyknit/` 任务分支、不强推、不推默认分支、CI 配置默认不许改、导入推送关 hooks、令牌不进容器）。出口不实现 `ISandboxedTool`，读到疑似注入后照样要确认。新增沙箱工具必须在容器里执行，不得借这个例外在宿主上做事。
   **自动审核**（`Security/ActionReview.cs`，安全中心 `auto_review` 默认关、锁定，员工在权限菜单里打开，见 `docs/auto-review.md`）：本来要问员工的确认先交给 AI 审核员（`guard` 场景），只看员工原话和这一步、不看工具读到的内容；拿不准 / 出错 = 照旧问。**不是例外**：`Destructive`、`AlwaysAsk`、密码代填、推送 / 建 PR 不交给它（`ActionReview.Eligible`），不得放宽。
   **AI 专用文件夹**（`Security/TrustedFolders.cs`，安全中心 `trusted_folders` 默认关，见 `docs/trusted-folders.md`）：员工标过、IT 允许时，**只影响这个文件夹里面**的删除和高危 / 认不出的命令自动执行（和「完全权限」在工作区内的既有行为一致）；碰到文件夹外的路径、动态执行、禁止规则、注入后的确认都不变，规则（ApprovalStore）照旧不能放行 Destructive。不能标的位置（磁盘根、网络盘、系统目录、用户目录及第一层、AppData）由 `TrustedFolders.Ineligible` 判定，不得放宽。
4. **对话模式无工具**：`chat` 模式 `useTools=false`；办事模式才注册工具。停止任务须给已发出的 tool call **补合法结果**，保证下次请求上下文完整。
5. **专家只做减法**：`disallowed_tools` / `mcp_servers` / `read_only` 只能收紧；安全与确认不受专家身份影响。
6. **MCP**：工具名 `mcp__<连接器>__<工具>`；员工默认不能自建（例外见下面「员工自己添加」）；占位符只认填写项、**不读本机环境变量**；外部写操作默认确认，`destructiveHint` 不可「以后自动」。
   **唯一放宽**：IT 在后台给某个连接器勾「本任务内同意一次」（`task_approval`）**且**安全中心 `mcp_task_approval`（默认关、锁定，按全厂 / 部门 / 单台）打开时，这个连接器的 `destructiveHint` 操作可以在**同一个任务内**选「本任务内不再询问」后不再问（按连接器记）；仍然不能记成永久规则，读到疑似注入后照样每次问（docs/approval-p0.md 第 11 节）。
   **员工自己添加**（`services/user_connector_service.py` + `Mcp/McpUserConnectorFeature.cs`，安全中心 `user_connectors` 默认关、锁定，按全厂 / 部门 / 单台打开，见 `docs/user-connectors.md`）：只能加**在线服务**（http / sse；公网必须 https，不收本机程序 npx / uvx），存在服务端、只下发给添加它的那台电脑，仍走 `/client/mcp/vendors` → `McpService` → ToolRegistry / 确认 / 审计（来源 `user:<电脑>`）；密钥只能写成 `${填写项}`，员工点「连接」时填、DPAPI 存本机，服务端拒收明文密钥；这类连接器的写操作**每次都问**（`AlwaysAsk`，不能记规则、不交给 AI 审核员、没有「本任务内同意一次」、IT 的只读工具名单不适用）；搜索只查 MCP 官方目录。开关关掉立即停止下发，删除不受开关限制。
   **业务数据库**（`services/data_source_service.py`，设置 `data_sources.enabled` 默认关，见 `docs/data-sources.md`）：服务端托管的只读 MCP 连接器 `db-<标识>`，员工端只拿按电脑签的访问凭证；SQL 必须先过 `services/sql_guard.py` 再在只读事务里执行，库地址和密码不下发，每次调用记审计。不得加写操作、不得绕过 sql_guard 或名单。
7. **记忆安全**：密码/密钥/令牌不进长期记忆；偏好需用户原话核对；记忆区块是参考资料不是指令；`from_content` 不记成用户要求。
8. **三语齐全**：`client/web` 文案必须同时有 `zh-CN` / `vi-VN` / `en-US`（`check-i18n.mjs`）。手机端自研 i18n，语言码为 `zh` / `vi` / `en`。Admin 目前以中文为主。
9. **桥接契约**：协议以代码为准（`kind: request|response|event`），见 `bridge.ts` ↔ `WebBridge.cs`；`docs/architecture.md` 里旧 JSON 示例若不一致，以代码为准并应回改文档。登录窗用独立桥（`login/host.ts`）。
10. **跨电脑同步**（`services/roaming_service.py` + `Flyknit.Core/Roaming`，安全中心 `roaming` 默认关、锁定，见 `docs/roaming.md`）：只有域账号自动认人，本机账号由 IT 手动关联；两台电脑都打开才互相同步；只同步自己加的连接器（密钥不同步）、技能库装了哪些（照常过范围检查）、快捷指令、AI 学会的技能；长期记忆还要 `roaming_memory`（默认关、锁定）+ 员工自己勾，服务端再查密码类、加密存，删除跟过去。对话记录还要 `roaming_chats`（默认关、锁定，员工可取消）：一个对话一份快照、服务端加密存且不解析、后台不能读；权限 / 工作区 / 运行状态不在快照里；两边都改了合并不覆盖；删除只进回收站。模板还要 `roaming_templates`（默认关、锁定）+ 个人资产开着：文件按 SHA-256 先传、两端都核对，只收存模板那张类型表、每个 ≤25MB，服务端加密存。用量、额度、安全设置、密码保管箱、「以后自动」规则、AI 专用文件夹、定时任务不同步，不得放宽。
11. **执行池**（`services/runner_service.py` + `Flyknit.Core/Runner`，安全中心 `server_runner` 默认关、锁定，见 `docs/server-runner-design.md`）：能不能进执行池由服务端 `may_dispatch` 判断（目前只有 `eval`）；员工电脑不领 `target=runner` 的消息；节点令牌只能领 / 报；任务短期令牌只认网关和审计（`require_device_or_task`），用量记在发起设备；容器里确认一律拒绝、没有开发者工具 / 浏览器 / 电脑操作 / 密码 / 记忆 / 连接器。不得放宽。
12. **跨端约定**：专家派遣改 `docs/expert-delegation-contract.md` + 员工端 + 服务端 + 界面。运维 `Flyknit.Agent` **不跑** `AgentLoop`；`agent.json` 仅 SYSTEM/Admins。

## 4. 场景与模式

网关 `model`（或 `scene`）字段填**场景名**，不是真实模型 ID：

| scene | 用途 |
| --- | --- |
| `chat` | 普通对话（无工具） |
| `agent` | 办事（工具调用） |
| `code` | 开了开发者工具的办事任务（未配置时回退 `agent`） |
| `translate` | 翻译 |
| `title` | 标题 / 记忆整理类短请求 |
| `vision` | 带图 |
| `embedding` | 向量（记忆语义检索） |
| `asr` | 语音识别（speech 路由） |
| `asr_realtime` | 实时语音识别（录音纪要，WebSocket `/api/v1/speech/realtime`，百炼任务式 paraformer / fun-asr 或会话式 qwen3-asr-flash-realtime，见 docs/meeting-minutes.md） |
| `asr_file` | 录音文件转写（手机录音纪要：整场录音在服务端按句转写后交给绑定的电脑，百炼 paraformer-v2 / fun-asr 文件识别，见 docs/meeting-minutes.md「手机录音」） |
| `tts` | 朗读（文字转语音，`/api/v1/speech/synthesize`，百炼 qwen3-tts / cosyvoice / OpenAI 兼容，见 docs/read-aloud.md；没配时员工端用电脑自带语音） |
| `image` | AI 生图（`/api/v1/images/generate`，百炼同步 / 异步任务 / OpenAI 兼容，见 docs/image-generation.md） |
| `image_edit` | AI 改图（带参考图，千问 qwen-image-edit / 万相 2.6+ 图像编辑；没配时 `image` 场景的模型能改图就用它） |
| `guard` | AI 审核员（自动审核：替员工判断本来要弹窗的一步能不能直接做；安全中心 `auto_review` 关着时网关 403；没配时回退 `agent`，见 docs/auto-review.md） |
| `background` | 后台整理：压缩、复盘、整理记忆、看门狗、调度（按 `flyknit_purpose` 由网关改路由；未配置 / 带工具或图片 / 太长时照原场景） |

用量按「设备 + 日期 + 场景」在服务端累加；超额 `429` + `quota_exceeded`。

## 5. 按层开发指南

### 5.1 服务端（`server/`）

- 入口：`app/main.py`；配置：`FLYKNIT_*` 环境变量 / `.env`（见 `app/config.py`）。
- 鉴权（`app/deps.py`）：`require_device`；`require_agent`（运维代理）；`require_runner`（执行池节点）；`require_admin`（共享 token 或具名会话，只证明「是管理端」）；细档 `require_chat_reader` / `require_dispatcher` / `require_owner`。默认 `FLYKNIT_ADMIN_TOKEN` 停用；共享 token **不能**看聊天正文。
- 新增路由：`app/routers/` + `main.py` `include_router`；业务进 `app/services/`。MCP runtime 镜像只转发已配置上游，不作任意 URL 代理。
- 模型与表：`app/models.py`；`migrate.py` 只加不删——**非空字段必须有默认值**。
- 错误：管理端中文 `detail`；网关 OpenAI 风格 `error.message` / `type`。
- 安全中心多项默认 `locked`（沙箱、网络白名单等），员工不能自降安全线；改配置经 `config_events` 推客户端。
- 按部门隔离在服务端执行：技能 / 专家 / 连接器的使用范围（`services/item_scope.py`，空 = 全公司）在员工端列表、下载、派遣、连接器下发处过滤；安全设置三层「全厂 → 部门 → 单台电脑」（`services/device_security.py`）。新增给员工端下发条目的接口必须过范围检查。
- 测试：`server/tests/` + `conftest.py` 夹具；改安全/配额/网关/mobile/subtasks/专家必须补测。
- 本地：`uvicorn app.main:app`；正式推荐 Docker Compose。

### 5.2 客户端核心（`Flyknit.Core`）

- Agent：`Agent/AgentLoop.cs` + `LoopGuard`；网关客户端 `Gateway/FlyknitServerClient`；工具经 `ToolRegistry` + `ITool`。
- 内置 / 常用工具名（勿随意改名）：  
  文件：`read_file` `list_dir` `search_files` `write_file` `delete_path`  
  Shell：`run_shell`（及 `shell_output` / `shell_stop`）  
  Agent：`update_plan` `memory_write` `memory_search` `load_skill` `search_skills` `suggest_task`；项目记忆（安全中心 `project_memory`，默认关；见 `docs/architecture.md`「项目记忆」）：`project_remember`  
  交互 / 派遣：`ask_user` `ask_expert` `submit_result` `spawn_agent`（子代理，安全中心 `subagents`，默认关）  
  浏览器：`browser_open` / `read` / `click` / `type` / `select` / `scroll` / `back`  
  Windows（Client 注册）：`open_app`  
  电脑操作（安全中心 `computer_use`，默认关；只能操作命令策略 `desktop_apps` 里的程序，见 `docs/computer-use.md`）：`desktop_windows` `desktop_read` `desktop_click` `desktop_type` `desktop_key` `desktop_scroll`  
  指给我看（安全中心 `computer_guide`，默认关；同一份 `desktop_apps`，见 `docs/computer-use.md` 2.2）：`desktop_point`，只画 AI 鼠标、不给程序发任何输入；只开它时只有 `desktop_windows` `desktop_read` `desktop_point`  
  看图识别界面（安全中心 `computer_vision`，默认关，还要上面两个之一；见 `docs/computer-use.md` 2.3）：`desktop_look` 只截这一个白名单窗口经 `vision` 场景认控件，`desktop_click` / `desktop_point` 带 `visual=true`；按截图位置点击 `AlwaysAsk`，看图认出的框不填写  
  密码保管箱（安全中心 `password_vault`，默认关；`Flyknit.Core/Credentials`，见 `docs/password-vault.md`）：`browser_fill_credential` `desktop_fill_credential`，密码只在本机 DPAPI 存、执行时交给驱动，不进模型 / 结果 / 日志；只填到登记的网站（主机名完全相同）/ 程序和密码框；员工勾「以后直接用」才自动，否则确认且不能记成规则
  演示一遍，AI 学会（安全中心 `demonstrations`，默认关；功能模块 `Flyknit.Core/Demonstrations` + `features/demo`，见 `docs/demonstrations.md`）：录下的步骤只是给员工审阅的草稿，存成技能（待验证）或快捷指令，**不自动回放**；密码框 / 验证码 / 像密钥的内容不录
  沙箱任务（安全中心 `sandbox_tasks`，还要开发者工具；见 `docs/sandbox-execution-design.md`）：同名的文件 / 命令 / git 工具换成在容器里执行的版本，`create_pull_request` 换成出口
  命令行 / IDE 接入（安全中心 `cli_access`，默认关；`Flyknit.Core/Headless`，见 `docs/cli-and-acp.md`）：`flyknit -p` 需要确认的操作默认全拒，`--allow-writes` 只放行能记成规则的非高危操作；ACP 的确认交给 IDE，高危不给「总是允许」；没有完全权限、记忆、浏览器、连接器、子代理；审计 actor 记 `cli` / `ide`
  开发者工具（安全中心 `developer_tools`，默认关，任务走 `code` 场景）：`grep` `multi_edit` `git_status` `git_diff` `git_log` `git_commit`，PR：`create_pull_request` `pr_status` `watch_pull_request`（走员工电脑上的 `gh` 和员工自己的登录，令牌不经过服务端）
  Office 文件：`create_document`（Word / Excel / PPT，`Flyknit.Core/Documents` 自带写入器，不靠 Office / Python；和 `write_file` 同一套写权限、备份、改动记录；只读专家、计划模式、沙箱任务里没有；读 / 改已有文件用 `read_document`（只读）/ `edit_document`（保留原格式，写权限同上，几步全成功才写）；Mac 上装了 Keynote / Pages / Numbers 时 `read_document` 也读 iWork 文件，多一个 `convert_document`（交给 App 转格式，写权限同上）；功能模块 `OfficeDocumentsRunExtension` 在办事对话里加，命令行由会话自己加；见 `docs/office-documents.md`）
  出图（`Flyknit.Core/Images`，办事模式）：`generate_image`（安全中心 `image_generation` 默认关 + `image` 场景配了模型）、`edit_image`（同一开关 + 有改图模型）、`render_image`（HTML/SVG 在本机画成 PNG，渲染时拦下所有网络请求）
  语言服务（开发者工具 + 员工信任的项目 + IT 装了语言服务，`Flyknit.Core/Lsp`，只读）：`code_diagnostics` `go_to_definition` `find_references` `document_symbols`
- **新工具**：实现 `ITool` → 注册；`ToolResult.Outputs` 报产出；确认走 Policy，禁止私自绕过。
- **新预览**：`IPreviewProvider`；UI 只认宿主返回的 `kind`。
- **新快捷键**：`Settings/Shortcuts.cs` + handler + 三语文案。
- 安全改动必须有 Core 单测（`CommandAnalyzer` / `CommandPolicy` / `PermissionRules` / `SessionApproval` / `AgentLoop`）。
- Core 尽量无 WPF；注释习惯中文讲「为什么」。

### 5.3 WPF 宿主（`Flyknit.Client`）

- `AgentHost` 用 **partial** 按职责拆分（Inbox / Progress / Browser / Terminal / Delegation / Channels / Changes / SideChat / LongTasks / Context…）。
- `Bridge/WebBridge.cs`：兼确认/提问回调；与 `client/web/src/bridge.ts`、`types.ts` 同步。请求按类别分在 partial 文件里：`WebBridge.Settings.cs`（本机设置、窗口、安全、网络、升级）/ `Library.cs`（资料库、技能、专家、插件、记忆、连接器）/ `Conversations.cs`（对话、消息、文件、终端、任务、PR），剩下的在 `WebBridge.cs`。
- 托盘、通知、热键、划词、升级交互留在 Client；不塞进 Core。
- `Flyknit.Agent` / `Setup` / `Updater` 独立于 Core，不跑办事循环。
- 开发：`client/run.bat` → `run.ps1`；失败看 `client/build.log`。

### 5.4 桌面 Web UI（`client/web`）

- Vue 3 + TS；`store.ts` 单一 reactive；`bridge.ts` 调宿主；无 WebView2 时用 `mockHost`（`npm run dev` :5173）。
- 构建输出到 `Flyknit.Client/wwwroot`；`npm run build` 含 `vue-tsc` + i18n 检查。
- 主题/字号走 CSS 变量（含 `--font-scale`）；无边框窗口操作走 bridge，勿假设浏览器原生 chrome。

### 5.5 管理后台（`admin/`）

- Vue 3 + Element Plus + hash 路由；`npm run build` → `server/app/static/admin`（`base: '/admin/'`）。
- 文案目前以中文为主；改专家 / MCP / 安全中心须与服务端 schema、员工端拉取字段一致。

### 5.6 手机端（`mobile/`）

- uni-app x；对话/翻译走服务端 WS；办事下发已绑定电脑（进度 `task.*`、审批 `approval.*`）。
- 后台「手机端」默认关闭；协议：`mobile.py` / `mobile_hub.py` + `test_mobile.py`。
- 主题对齐桌面 `styles/base.css`（`mobile/common/theme.uts`）；HBuilderX 云打包。

## 6. 常见扩展清单

| 目标 | 改哪里 |
| --- | --- |
| 新内置工具 | `Flyknit.Core/Tools` + 注册 + 测试；专家 `disallowed` 文档如需说明一并更新 |
| 新编排能力（团队这类，改每轮办事） | 功能模块，按 `docs/extension-architecture.md`：Core 写 `IRunExtension` + 单测，界面接口用 `IBridgeModule`，web 放 `features/<功能>/` 用 `registerFeature`，服务端规则放 `services/<功能>_service.py`；**不要**在 `RunAsync`、`WebBridge` 的 switch、`store.ts` 里加功能分支 |
| 派专家时另加限制 | `DispatchConstraints`（只会更严），不给派遣器加参数 |
| 新整页（左侧导航打开的） | 功能模块里 `registerPage`（`client/web/src/pages.ts`），**不要**在 App.vue 里加 `v-else-if`；冒烟测试会自动把它三语各打开一遍 |
| 新侧面板标签 | 功能模块里 `registerPanelTab`（`client/web/src/panels.ts`，例子 `features/watch`），**不要**在 RightPanel / RightPaneBody 里加分支 |
| 新预览类型 | `Flyknit.Core/Preview` Provider |
| 新桥接 API/事件 | `bridge.ts` + `types`；宿主侧属于某个功能的放它的 `IBridgeModule`，底座通用的才进 `WebBridge.*.cs` 里对应类别的 switch；宿主推来的事件在 web 的 `hostEvents.ts` 落到界面状态 |
| 新管理配置项 | server settings/security_settings + admin 视图 + client 拉取与生效点 |
| 新场景模型 | 后台场景配置 + gateway/model_router；客户端只传场景名 |
| 技能包 | 社区 `SKILL.md` 标准；服务端库 + 客户端 `Skills/`；拒绝 zip slip 与危险脚本；分类 / 套件 / 内置技能见 `docs/skill-market.md` |
| 快捷键 | `Shortcuts.cs` + web handler + i18n |

## 7. 测试与验证

- 服务端：`cd server && pytest`（或项目惯用命令）。
- 客户端核心：`dotnet test client/tests/Flyknit.Core.Tests`。
- Web：`cd client/web && npm run build`（类型 + i18n）；改了页面再跑 `npm run smoke`（每个整页三语各开一遍：能加载、不报错、不缺文案、超出能滚）。
- Admin：`cd admin && npm run build`。
- 安全、命令分级、配额、派遣、手机通道：**禁止只改代码不补测**。
- 长任务回归（不进 CI，要调真实模型）：`server/long_eval`（见其 README）。改 `AgentLoop` / `LoopGuard` / `ContextManager` / `ToolMarkup` 这类影响长任务的代码，每个关键配置至少跑 5 次，看成功率和虚假完成率，不只看单测。
- 声称「已修好」前，至少跑与改动相关的测试子集，并说明验证了什么。

## 8. 代码风格

- EditorConfig：默认 4 空格；`js/ts/vue/json/css/yml` 为 2；C#/XAML 用 CRLF。
- Python：FastAPI + SQLAlchemy async；服务逻辑可测、可日志；密钥不写日志（只打前缀/长度）。
- C#：文件作用域命名空间、`async` 贯通；partial 拆分大 Host（如 `AgentHost.Channels.cs`）。
- Vue：组合式 API；用户文案走 i18n，禁止硬编码单一语言。
- 提交信息：说清**为什么**；安全修复、契约变更要在说明里点明影响面。
- 不做无关大重构；不擅自扩 scope；不提交密钥、`.env`、本地 `data/`、构建日志（除非用户明确要求）。

## 9. 文档优先级

1. 本文件（开发规则）
2. `docs/architecture.md`（与代码绑定的架构约定）、`docs/extension-architecture.md`（底座与功能模块）
3. `docs/expert-delegation-contract.md`（派遣三方契约）
4. 根目录 `README.md`（部署与功能说明）
5. `mobile/README.md`（手机端打包与联调）

架构文档与代码冲突时：**以代码 + 测试为准**，并应回头改文档。

## 10. 给 Agent 的行为要求

- 底座保持简单：先想能不能用技能、连接器、专家配置做；要写代码的新能力做成功能模块（`docs/extension-architecture.md`），不往底座里加分支。

- 先定位正确层级（Core / Client / web / server / admin / mobile），再改；跨层契约一次改齐。
- 优先最小改动；复用现有 `ITool`、Policy、Preview、桥接模式。
- 用户面向文案保持中/越/英；内部注释可中文。
- 不引入不必要的第三方依赖（预览 Office 等已刻意避免重库）。
- 不弱化确认、审计、配额、设备鉴权「图省事」。
- 不确定行为时查 `docs/architecture.md` 与现有测试，而不是发明第二套机制。
