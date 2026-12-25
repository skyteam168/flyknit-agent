# Phase 1：项目摸底（Project Map）

- 审计日期：2026-12-25
- 代码版本：`claude/trusting-cannon-qmkq7q` 分支，基于 main `6db012d`（省 token 第四批合并后）+ 一个上下文裁剪修复提交
- 范围：只读摸底。本阶段**没有改动任何业务代码**；本文件是唯一新增内容。
- 证据等级：**Confirmed** = 看过代码 / 跑过；**待验证** = 需要后续 Phase 深入确认。

---

## 0. 先纠正几个前提（重要）

审计任务书按「Python + LangGraph + Redis + PostgreSQL + SSE + Vue3 工作台」描述了系统。真实代码不是这样，后续 Phase 必须按真实架构审，不能套模板：

| 任务书的假设 | 真实情况 | 证据 |
| --- | --- | --- |
| Agent 核心在 Python 后端，`graph.py` + LangGraph | **Agent 循环在员工电脑上的 C# 客户端里**（`Flyknit.Core/Agent/AgentLoop*.cs`），服务端不跑 Agent 循环 | 全仓库 grep `langgraph / langchain` 无结果；`CLAUDE.md` 第 1 节分工表 |
| 有 Planner / Executor / Observer / Reflector 多节点图，DIRECT / LIGHT / HEAVY 路径 | **单循环 ReAct 式 Agent Loop**：调模型 → 执行工具 → 再调模型，直到模型不再调工具或触发停止条件。计划是一个工具 `update_plan`（模型自己写），不是独立 Planner 节点 | `AgentLoop.Run.cs:163-196`（`ExecuteAsync` / `StepAsync`） |
| Redis 做会话 / 记忆缓存 | **没有 Redis**。服务端只有 SQLite（默认）/ PostgreSQL；员工端每台电脑一个本地 SQLite | `server/requirements.txt`（无 redis）；`server/docker-compose.yml` 只有 `db: postgres:16` + `server` |
| 长任务靠 SSE 推前端 | 桌面端前端是**本机 WebView2**，事件经进程内桥（`PostWebMessageAsJson`）推送，不走 HTTP；SSE 只出现在「服务端网关 ↔ 员工端」的模型流式转发 | `WebBridge.cs:246,295-296`；`gateway.py:353` |
| 有企业 RAG 知识库（向量 + BM25 + Reranker） | **没有独立的企业知识库 / RAG 服务**。知识来源是：专家的 `knowledge` 文本字段、技能（`SKILL.md`）、业务数据库只读连接器、员工本机长期记忆的语义索引 | `models.py:1126`（`Expert.knowledge`）；`Memory/SemanticIndex.cs`；`services/data_source_service.py` |

结论：FlyknitBuddy 是**「胖客户端 Agent + 瘦服务端控制面」**架构，和 Claude Code / Codex CLI / Gemini CLI（Agent 跑在用户机器上）同一类，而不是 LangGraph 式的服务端编排平台。后续 Phase 的对标对象和审计清单要按这个形态调整。

---

## 1. 技术栈

| 端 | 技术 | 代码量（行，不含构建产物） |
| --- | --- | --- |
| 员工端核心 `client/src/Flyknit.Core` | .NET 8 / C#，无 UI 依赖，跨平台（Windows / macOS / Linux 命令行） | 79,244 |
| Windows 外壳 `Flyknit.Client` | WPF + WebView2；`AgentHost`、`WebBridge`、托盘、热键、MCP 进程管理 | 25,916 |
| Mac 外壳 `Flyknit.Mac` | Photino + 链接编译 `Flyknit.Client/Bridge`、`Services` 源文件（共享宿主代码） | 14,544 |
| 命令行 `Flyknit.Cli` | `flyknit -p`（无界面）/ `flyknit acp`（IDE 协议），逻辑在 `Core/Headless` | 314（+ Core/Headless 3,887） |
| 运维代理 / 安装 / 升级 | `Flyknit.Agent`、`Setup`、`Updater`（不跑 Agent 循环） | 3,814 |
| 员工端测试 `client/tests` | xUnit | 37,799（上次全量 2663 个用例通过） |
| 桌面聊天 UI `client/web` | Vue 3 + TypeScript，单一 reactive store，`registerFeature / registerPage / registerPanelTab` 扩展点 | 89,905（vue 58k + ts 31k） |
| 服务端 `server/app` | Python 3 / FastAPI / SQLAlchemy async / httpx；SQLite 或 PostgreSQL | 34,711 |
| 服务端测试 `server/tests` | pytest + respx | 16,415（982 passed / 6 skipped） |
| 管理后台 `admin` | Vue 3 + Element Plus | 21,106 |
| 手机端 `mobile` | uni-app x（UTS / uvue） | 9,124 |
| 文档 | `docs/` 56 篇设计文档 + `site/` 帮助中心 | 11,544 |

外部依赖（服务端）：FastAPI、uvicorn、httpx、SQLAlchemy、aiosqlite / asyncpg、pydantic、cryptography、websockets、PyMySQL、python-tds。**没有**消息队列、缓存服务、向量数据库、编排框架。

---

## 2. 部署形态

```mermaid
flowchart LR
  subgraph PC["员工电脑（Windows / Mac）"]
    UI["WebView2 聊天 UI<br/>client/web"] <-->|进程内桥 request/response/event| Host["宿主 AgentHost + WebBridge<br/>Flyknit.Client / Flyknit.Mac"]
    Host --> Core["Flyknit.Core<br/>AgentLoop / 工具 / 安全闸门 / 记忆 / 上下文 / MCP"]
    Core --> LocalDB[("本机 SQLite<br/>会话、消息、任务、记忆、向量")]
    Core --> Tools["本机执行：文件、命令、浏览器、Office、桌面操作、MCP 子进程"]
    CLI["flyknit -p / acp"] --> Core
  end
  subgraph SRV["服务端（单进程 FastAPI，Docker Compose）"]
    GW["模型网关 /api/v1/chat/completions<br/>场景路由、配额、脱敏、归档"]
    CP["控制面：设备鉴权、安全中心、策略、技能库、专家、连接器、审计、用量"]
    BG["进程内后台任务 ×7<br/>清理/定时/评测/遥测/审计链/录音转写/钉钉"]
    DB[("SQLite / PostgreSQL<br/>74 张表")]
    GW --> DB
    CP --> DB
  end
  Core -->|设备 Token, HTTPS| GW
  Core -->|长轮询 config/wait、心跳| CP
  GW -->|服务端持有 Key| LLM["上游模型（DeepSeek / 百炼 / 方舟 / 自建）"]
  Admin["管理后台 /admin"] --> CP
  Mobile["手机端"] <-->|WebSocket /mobile/ws| CP
  Runner["执行池节点（可选，容器跑评测）"] --> GW
```

要点（Confirmed）：

- **密钥边界**：模型 Key 只在服务端；员工端只有设备 Token（`CLAUDE.md` 不变量 1）。
- **服务端是单实例设计**：配置推送 `services/config_events.py` 是进程内内存长轮询（文件头注释写明「单机足够」），钉钉通道、手机 WebSocket 中枢也是进程内状态。多实例部署时部分功能会降级（待验证，Phase 3 / 4.2 细查）。
- **任务状态在员工电脑上**：会话、消息、任务账本、长期记忆都在本机 SQLite；服务端只存用量、审计、归档（`ChatRecord`）、可选的跨电脑同步快照。

---

## 3. 模块地图

### 3.1 员工端核心 `Flyknit.Core`（按目录，行数）

| 层 | 目录（行数） | 职责 |
| --- | --- | --- |
| Agent Runtime | `Agent/`（5,321）：`AgentLoop*.cs`、`RunBudget`、`LoopGuard`、`Extensions/`（运行扩展管线）、`SubAgents/` | 主循环、停止条件、预算、扩展点 |
| 上下文 | `Context/`（2,211）：`ContextManager`、`CompactLine`、`TokenEstimator`、`PromptCacheOptimizer`、`SessionMemory`、`InstructionLoader` | 裁剪旧工具输出、摘要压缩、压缩线、缓存友好、项目指令文件 |
| 记忆 | `Memory/`（5,405）：`MemoryStore`、`EpisodeStore`、`SemanticIndex`、`MemoryGraph`、`MemoryConsolidator`、`ContradictionDetector`、`AutoDream`、`Reflector`、`SensitiveScanner` | 长期记忆、经历、向量检索、冲突检测、后台整理 |
| 安全 | `Security/`（4,720）：`CommandAnalyzer`、`CommandPolicy`、`Permissions`、`ApprovalStore`、`ActionReview`、`TrustedFolders` | 命令分级、权限档、确认、规则、AI 审核员 |
| 工具 | `Tools/`（4,716）+ `Browser`、`Desktop`、`Documents`（3,394）、`Images`、`Git`、`Lsp`、`Terminal`、`Credentials`、`Sandbox` | 内置工具（`ITool` + `ToolRegistry`） |
| 网关客户端 | `Gateway/`（2,941）：`FlyknitServerClient`、`SseAccumulator`、`ToolMarkup`（泄漏的工具调用兜底解析） | 和服务端的所有 HTTP / WebSocket |
| MCP | `Mcp/`（3,585）：`McpClient`、连接器下发与运行时 | MCP 协议客户端 |
| 技能 | `Skills/`（1,466）：`SkillCatalog`、`SkillPackage`、`LearnedSkills` | 技能加载、按需注入 |
| 多 Agent | `Experts/Delegation/`（专家派遣）、`Teams/`（2,241）、`Agent/SubAgents/` | 派专家、团队、子代理 |
| 任务 | `Tasks/`（1,017）：`TaskLedger`、`TaskStore`；`Scheduling/`、`Watchdog/`、`Runner/` | 任务账本、定时、看门狗、执行池节点 |
| 无界面 | `Headless/`（3,887）：`HeadlessSession`、`PrintCommand`、`AcpServer` | 命令行与 IDE 接入 |
| 存储 | `Storage/`（1,808）：`ConversationStore` | 本机 SQLite |
| 其他功能模块 | `Meetings`、`Voice`、`Preview`（4,835）、`Roaming`、`Demonstrations`、`Assets`、`Insights`… | 各自独立 |

本机 SQLite 表（Confirmed，grep `CREATE TABLE`）：`conversations messages runs run_stats tasks subtasks file_changes security_events thread_subscriptions episodes memory_items memory_vectors memory_graph memory_clusters memory_meta memory_usage memory_injections autodream_*`。

### 3.2 服务端 `server/app`

- 44 个路由文件、64 个服务文件、74 张表（`models.py` 1,950 行，单文件）。
- 最大的文件：`routers/admin.py` 1,082、`routers/agents.py` 639、`services/mobile_hub.py` 660、`services/security_settings.py` 657。
- 主要表分组：
  - 模型与路由：`Provider ModelConfig RouteRule`
  - 设备与组织：`Device DevicePolicy Department DepartmentPolicy AdminUser AdminSession AdminAccess`
  - 用量：`UsageDaily UsageModelDaily UsagePurposeDaily UsageConversationDaily ExpertUsageDaily`
  - 内容：`SkillPackage SkillSuite Plugin Expert ExpertVersion Team BrandKit HomeScene DataSource McpVendor UserMcpConnector`
  - 治理：`AuditLog ChatRecord DlpRule DlpTerm DlpEvent TaskGrant Hook HookCall`
  - 运行：`Subtask ChannelMessage RunnerNode RunnerTaskToken UnattendedJob EvalSuite EvalRun EvalResult RunOutcome`
  - 同步：`PersonAsset PersonChat PersonFile`

### 3.3 扩展点（「一切皆插件」的落地情况，Confirmed）

| 层 | 扩展点 | 已注册数量 |
| --- | --- | --- |
| Core | `IRunExtension<RunScope>`（每轮办事加提示词 / 工具 / 模型 / 上限） | 13 |
| 宿主 | `IBridgeModule`（界面接口） | 24 |
| Web | `registerFeature` / `registerPage` / `registerPanelTab` | 12 / 15 / ≥1 |
| 服务端 | `services/<功能>_service.py` 约定（无运行时注册机制） | — |

---

## 4. 核心调用链（办事模式，一句话从输入到落库）

```mermaid
sequenceDiagram
  participant W as Web UI (client/web)
  participant B as WebBridge
  participant H as AgentHost
  participant X as 运行扩展管线
  participant L as AgentLoop
  participant C as ContextManager
  participant G as FlyknitServerClient
  participant S as 服务端网关
  participant M as 上游模型
  participant T as ToolRegistry/工具
  participant P as 安全闸门
  W->>B: request chat.send
  B->>H: Send()
  H->>H: RunAsync(): 修历史、专家/计划模式/授权、选工具、组提示词
  H->>X: PrepareAsync(RunScope)
  X-->>H: 提示词/参考资料/工具/模型/上限
  H->>L: RunAsync(history, scene, ctx, observer…)
  loop 每一步 (≤ MaxSteps=100)
    L->>L: BeforeModelAsync: 预算检查、清旧过程
    L->>C: PrepareAsync: 裁旧工具输出 / 摘要压缩
    L->>G: chat completions (stream)
    G->>S: POST /api/v1/chat/completions (设备Token, scene)
    S->>S: 鉴权、子任务闸门、配额、选模型、脱敏、联网
    S->>M: 转发(服务端Key)
    M-->>S: SSE
    S-->>G: SSE 透传 + 记用量/归档
    G-->>L: ChatTurn(文本/工具调用/用量)
    L->>P: 每个工具调用: blocked_patterns → CommandAnalyzer → 权限档+工作区 → ApprovalStore → (AI审核员) → 问员工
    P-->>L: 放行/拒绝
    L->>T: 执行(只读可并行, 写入排队)
    T-->>L: ToolResult (>8000字落盘只回摘要)
    L-->>H: observer 事件
    H-->>B: IHostEvents
    B-->>W: event
  end
  L-->>H: AgentRunResult(停止原因/用量/链路)
  H->>H: 存消息、任务账本、复盘写记忆、标题
```

关键位置（Confirmed）：

| 环节 | 位置 |
| --- | --- |
| 界面入口 | `client/src/Flyknit.Client/Bridge/WebBridge.Conversations.cs:177`（`case "chat.send"`） |
| 宿主发起 | `client/src/Flyknit.Client/Services/AgentHost.cs:960`（`Send`）→ `:1087`（`RunAsync`，508 行） |
| 扩展装配 | 同上 `RunAsync` 内第 127-168 行附近（`RunExtensionPipeline`） |
| Agent 循环 | `client/src/Flyknit.Core/Agent/AgentLoop.cs:95`（`RunAsync`）→ `AgentLoop.Run.cs:163`（`ExecuteAsync`）、`:196`（`StepAsync`）、`:235`（`BeforeModelAsync`）、`:293`（`CallModelAsync`）、`:423`（`RunToolCallsAsync`）、`:576`（`CheckStopAsync`） |
| 步数上限 | `AgentLoop.Run.cs:173`；默认 100（`AgentInterfaces.cs:123`），子代理 40（`SpawnAgentTool.cs:214`） |
| 停止原因 | `AgentInterfaces.cs:175`（`Completed / MaxSteps / TooManyFailures / Cancelled / Stuck / Failed / Budget`） |
| 预算 | `Agent/RunBudget.cs:146`（`Check`），默认 200 万（`AgentInterfaces.cs:137`），缓存命中按一成 |
| 上下文 | `Context/ContextManager.cs:251`（`PrepareAsync`）、`:521`（`CompactAsync`） |
| 工具判定与执行 | `AgentLoop.Run.Calls.cs:79`（`PrepareCallAsync`，闸门）、`:240`（`ExecuteCallAsync`）、`:405`（`ReviewAsync`，AI 审核员） |
| 命令分级 | `Security/CommandAnalyzer.cs:57`、`Security/CommandPolicy.cs:124`（`EvaluateCommand`） |
| 工具输出截断 | `Tools/ToolOutputSpill.cs:19`（8000 字） |
| 网关客户端 | `Gateway/FlyknitServerClient.cs:1782` |
| 服务端网关 | `server/app/routers/gateway.py:75-394`（`chat_completions`，约 320 行） |
| 选模型 | `server/app/services/model_router.py:150`（`resolve`）、`:134`（`background_route`） |
| 记用量 | `server/app/services/usage_store.py:111`（`record`） |
| 配置推送 | `server/app/routers/client.py:222-232` + `services/config_events.py`（进程内长轮询） |

---

## 5. 数据流与状态流（概要）

| 数据 | 产生 | 存放 | 谁能读 |
| --- | --- | --- | --- |
| 对话历史、工具结果 | 员工端 | 本机 SQLite `messages` | 本人；开了跨电脑同步时加密快照存服务端（后台不能读） |
| 模型请求原文 | 网关 | 服务端 `ChatRecord`（归档，可配置） | 具名且有读聊天权限的管理员（`require_chat_reader`） |
| 任务状态 | 员工端 | 本机 `tasks`、`runs` | 本人 |
| 长期记忆 | 员工端复盘 / `memory_write` | 本机 `memory_*`（+ 可选同步） | 本人 |
| 用量 | 网关 | 服务端 `Usage*Daily` | 管理员 |
| 审计 | 员工端上报 + 服务端 | 服务端 `AuditLog`（可选哈希链） | 管理员 |
| 安全设置 | 管理员 | 服务端，三层合并（全厂 → 部门 → 单台） | 员工端拉取后在本机执行 |

---

## 6. Phase 1 顺带发现（只记录，不修；严重程度后续 Phase 定）

这些是摸底时直接看到的，后续 Phase 会给完整证据和改造方案。

> **更正（Phase 3，2026-12-25）**：P1-05 的归因有误。「空转停下」的真正原因是 LoopGuard 的「重写同一文件 8 次」规则（见 04 R-01）；DSML 双竖线漏识别确实存在，但影响是「中途出现时被误判为完成」。P1-06 的修复经复核是完整的；P1-08 核实后不是缺陷。正式结论以 `11_ISSUE_REGISTER.md` 为准。

| 编号 | 发现 | 证据 | 状态 |
| --- | --- | --- | --- |
| P1-01 | 服务端网关 `chat_completions` 单函数约 320 行、约 10 个功能分支，是服务端最大的耦合点 | `gateway.py:75-394` | Confirmed |
| P1-02 | `AgentHost.RunAsync` 508 行，浏览器 / 后台命令 / 开发者工具 / 沙箱 / 计划模式仍直接写在里面，没走运行扩展 | `AgentHost.cs:1087-1594` | Confirmed |
| P1-03 | 服务端多个路由直接写数据库查询（`agents.py`、`admin.py`、`teams.py`、`plugins.py` 各 30+ 处），路由之间互相 import（`speech.build_target` 被 3 个路由引用） | grep 统计 | Confirmed |
| P1-04 | 服务端进程内状态（配置推送、通道、手机中枢）决定了它只能单实例 | `config_events.py` 文件头 | Confirmed（影响面待验证） |
| P1-05 | **泄漏工具调用解析不认 DeepSeek-V4.1 的双竖线格式**：`ToolMarkup.Bar = \s*[｜|]\s*` 只匹配一个分隔符，模型输出 `<｜｜DSML｜｜ invoke …>` 时识别不出，循环判为「空转」停下 | `Gateway/ToolMarkup.cs:29`；真实运行见附录 A，C-old 那一遍 | Confirmed（代码 + 真实运行） |
| P1-06 | 上下文裁剪会截短模型还没看过的工具结果（并行读多个文件时） | `ContextManager.cs` `PruneToolOutputs`；附录 A 中 A-new-1 那一遍 | Confirmed，**已在本分支修复**（提交 `上下文裁剪不再截短模型还没看过的工具结果`，审计规则下达之前做的；还没合进 main） |
| P1-07 | 现有回归题集 104 题都是单句短任务（最长 135 字）、只预演，测不到上下文管理和长任务能力 | `server/app/eval_library/factory_suites.json` | Confirmed |
| P1-08 | 所有真实长任务运行里都没有触发过一次摘要压缩（`compactions = 0`），实际起作用的只有「裁剪旧工具输出」；压缩后的约束保持能力还没有被真实验证过 | 附录 A | Confirmed（压缩本身的效果待验证） |

---

## 7. 后续 Phase 的审计范围调整建议

| 任务书章节 | 在本项目里对应什么 | 调整 |
| --- | --- | --- |
| 3.2 Harness / LangGraph | `AgentLoop` + `RunBudget` + `LoopGuard` + 运行扩展管线 + `AgentHost.RunAsync` | 不审 LangGraph（不存在），审单循环 Agent 的停止条件、恢复、并行、扩展边界 |
| 3.3 Context Engine | `ContextManager` + `CompactLine` + `PromptCacheOptimizer` + `TurnContext` + 服务端用量 | 重点；用附录 A 的真实评测框架做量化 |
| 3.4 Memory | `Flyknit.Core/Memory/*`（本机）+ 跨电脑同步 | 不审 Redis（不存在）；企业 / 部门级共享记忆目前不存在，属于产品缺口 |
| 3.5 Planner / Observer / Reflector | `update_plan` 工具 + `TaskPlan` + 预算提醒 + `Memory/Reflector.cs`（复盘，不是执行中的 Reflector） | 如实评估「计划是模型写的文本」这一事实 |
| 3.6 Multi-Agent | 专家派遣（服务端子任务闸门）、团队（DAG 调度 `TeamScheduler`）、子代理 | 三套机制并存，要评估是否重复 |
| 3.8 RAG | 无独立 RAG；专家知识、技能、业务数据库连接器、本机语义记忆 | 作为产品缺口评估，不当成「有缺陷的现有实现」 |
| 3.12 Redis / PostgreSQL | 服务端 SQLite / PostgreSQL + 员工端 SQLite | 重点看本机库的一致性、崩溃恢复，服务端的单实例约束 |
| 3.13 SSE | 网关流式透传、WebView2 进程内桥、手机 WebSocket、配置长轮询 | 按真实通道审 |
| 4.2 并发 | 服务端只承担网关和控制面，Agent 算力在员工电脑上 | 压测对象是网关吞吐、配额、归档写入 |

Phase 2（行业研究）需要联网查阅 Codex / Claude Code / Gemini CLI 的官方文档和开源仓库。本会话的网络只放行了 GitHub、包管理源和 DeepSeek 接口，GitHub 上的开源仓库（`openai/codex`、`google-gemini/gemini-cli`）可以直接读源码；官方文档站点和 WorkBuddy 的公开资料需要再放行对应域名，或者只能依据 GitHub 上能拿到的内容，可信度会在报告里标注。

---

## 附录 A：长任务真实评测（2026-12-25，DeepSeek-V4.1-Flash 官方接口）

为验证「压缩线从约 78 万降到 20 万是否影响任务完成」做的对比，同时是后续 Context 审计的量化基线。

- 方法：本地临时服务端 + 真实 `flyknit -p` / `flyknit acp`，只改 IT 设置 `context_compact_at`（20 = 新默认；0 = 老办法，按模型长度 75%）。
- 数据：固定随机种子生成，答案事先算好，按数字精确判分。脚本不在仓库里（在会话临时目录），需要的话可以收进 `server/app/eval_library/` 做成长任务题集。
- 任务：A = 读 72 份班报统计 12 台机器产量 / 次品（含计划数干扰、上下午相加、更正）；B = 8 轮多轮对话，第一句定 4 条规矩、最后按规矩汇总 6 批结果；C = 读 60 份日志找 12 次温度报警。

| 运行 | 版本 | 结果 | 得分 | 模型调用次数 | 输入 token | 缓存命中 |
| --- | --- | --- | --- | --- | --- | --- |
| A 新 20 万 | 修复前 | 预算 / 空转停下，没写出结果 | 0 | 62 | 5,239,707 | 87% |
| A 老 78 万 | 修复前 | 完成 | 100（24/24） | 52 | 6,191,099 | 94% |
| A 新 20 万 | 修复后 | 完成 | 96（23/24） | 21 | 1,376,153 | 73% |
| A 老 78 万 | 修复后 | 完成 | 92（22/24） | 46 | 7,908,114 | 90% |
| C 新 20 万 | 修复后 | 完成 | 100（12/12，0 误报） | 87 | 8,804,107 | 93% |
| C 老 78 万 | 修复后 | 第 15 步「空转」停下（P1-05 解析问题，不是上下文问题） | 0 | 16 | 787,894 | 74% |
| B 新 20 万 | 修复后 | 完成，4 条规矩全守 | 100 | 29 | 521,016 | 95% |
| B 老 78 万 | 修复后 | 完成，4 条规矩全守，汇总表 2 批数字写错 | 80 | 38 | 789,601 | 97% |

读法与局限：

- 修复 P1-06 后，新压缩线在 A、B 上和老办法一样准或更准，A 的输入 token 少约 83%。
- 每个组合只跑了 1 次，模型有随机性，92 和 96、80 和 100 这种差距不能下「谁更好」的结论；要结论需要每组至少跑 3-5 次取平均（Phase 9 测试方案里定）。
- 所有运行都没触发摘要压缩，B 任务的上下文也没到 20 万，所以「压缩后不丢约束」这件事**没被这组数据验证**。
- 「命令行」路径和桌面端共享 `AgentLoop` / `ContextManager`，但桌面端多了运行扩展、记忆注入等，桌面端的成本会更高一些（待验证）。
