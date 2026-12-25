# 03 行业产品架构研究（Industry Benchmark）

- 研究日期：2026-12-25
- 方法：开源产品读源码（不只看 README）；闭源产品只读官方文档，并标明「官方文档声明」和「内部实现未知」的区别。
- 证据等级：
  - **S**：源码证据，给出文件和行号
  - **D**：官方文档声明，说明了行为但看不到实现
  - **I**：推断
  - **U**：未知或无法验证

| 对象 | 来源 | 版本 |
| --- | --- | --- |
| OpenAI Codex | https://github.com/openai/codex（Apache-2.0），主要看 `codex-rs/` | commit `f8cc658d`（2026-12-25） |
| Google Gemini CLI | https://github.com/google-gemini/gemini-cli（Apache-2.0），主要看 `packages/core/src/` | commit `65067659`（2026-12-23） |
| Anthropic Claude Code | 官方文档 https://code.claude.com/docs/en/*（how-claude-code-works、context-window、memory、permissions、sandboxing、sub-agents、checkpointing、hooks、skills、mcp）；公开仓库 https://github.com/anthropics/claude-code（只有 changelog、插件示例，不含核心源码） | 文档抓取于 2026-12-25；仓库 `49394378` |
| 腾讯 WorkBuddy | 官方文档 https://www.codebuddy.cn/docs/workbuddy/*（简介、默认权限与安全沙箱、记忆、模型配置、定时任务、云电脑、连接器、专家、技能、多人多 Agent 协作、Worktree 任务）；闭源，**只有产品文档** | 抓取于 2026-12-25 |

> 说明：Claude Code 与 WorkBuddy 的核心源码不公开，本报告只引用官方文档（D），不使用任何非官方来源；它们的内部实现一律视为 U。

---

## 1. 产品能力矩阵

| 能力 | Codex | Claude Code | Gemini CLI | FlyknitBuddy（现状，详见 04–09） |
| --- | --- | --- | --- | --- |
| Agent 运行在哪 | 用户机器（Rust 核心 + app-server） S | 用户机器 D | 用户机器（TS） S | 员工电脑（C# Core） |
| 回合结束条件 | 模型不再请求工具，这一回合就结束（`session/turn.rs:283-296` 注释） S | 同上（agentic loop，可随时打断） D | 主会话同上；**子代理必须调用 `complete_task`**，否则判错 S | 同上，另有 7 种停止原因 |
| 步数上限 | 主回合没有固定步数，靠 token / 压缩 / 打断控制 S | 子代理有 `maxTurns` D | 主会话 `MAX_TURNS=100`（`core/client.ts:87`），子代理 30 回合、10 分钟（`agents/types.ts:51,56`） S | 100 步，子代理 40 |
| 防空转 | 无独立模块（未找到） | U | `loopDetectionService.ts`：同一工具调用重复 5 次、同一内容重复 10 次；30 回合后用模型判断是否在空转（`:29-65`） S | `LoopGuard` + 无进展计数 |
| 自动压缩触发 | 上下文窗口的 90% 和配置值取较小者（`protocol/src/openai_models.rs:627-638`） S | 接近 auto-compact 窗口时触发；反复刚压完又满会停下报错，避免来回压 D | 历史超过模型上限的 50%（`chatCompressionService.ts:45`），保留最近 30%（`:433`） S | 压缩线（默认 20 万）×0.75 换算 |
| 压缩方式 | 模型写「交接摘要」；**最近的用户原话单独保留**，最多 2 万 token（`compact.rs:71,765-800`） S | 摘要保留请求和关键代码；CLAUDE.md、自动记忆、技能说明、计划文件**从磁盘重新加载**（context-window「What survives compaction」） D | 摘要之后**再调一次模型自检**，补回遗漏的关键信息（`chatCompressionService.ts:837-864`） S | 摘要 + 保留事实；指令文件是否重载见 05 |
| 工具输出控制 | 只截短「当前上下文」里的工具输出，**本地记录里保留完整原文**（`context_manager/history.rs:807`），截短规则可按字节或按 token 配置 S | 单个输出太大有上限 D（具体数值 U） | 旧工具输出**写进磁盘文件、上下文里只留引用**（`toolOutputMaskingService.ts`，目录 `tool-outputs`）；最近一回合受保护；读文件、搜索类工具不折叠 S | 8000 字以上写进磁盘文件；旧输出截短到 1200 字 |
| 调用和结果配对 | 缺结果的调用自动补 `"aborted"`（`context_manager/normalize.rs:93-170`） S | U | U | 停止时补结果（不变量 4） |
| 会话持久化 | 每条事件追加写入 JSONL rollout 文件（可压缩成 zst）+ 状态数据库，支持恢复和分叉（`rollout/src/`） S | 本地 JSONL，可以续上（resume）或分叉（fork）（how-claude-code-works:102-116） D | 聊天记录写 JSONL（`chatRecordingService.ts:750-815`）；用影子 git 仓库做文件检查点（`gitService.ts:55`） S | 本机 SQLite |
| 文件回滚 | U | 文件编辑工具改过的文件可以回退；只被 bash 改过的文件不跟踪（checkpointing:91-93） D | 影子 git 检查点 S | `file_changes` 记录 + 备份 |
| 权限模型 | 审批策略 `UnlessTrusted / OnRequest / Granular / Never`（`protocol.rs:1168-1189`）+ 沙箱 `ReadOnly / WorkspaceWrite / DangerFullAccess` + 命令规则 `execpolicy` S | 规则按 deny → ask → allow 匹配，第一个命中的生效；还有 acceptEdits / plan / dontAsk / bypass 等模式；管理员下发的设置用户不能覆盖 D | 用 TOML 写的规则引擎（`policy/policy-engine.ts`）+ 文件夹信任 S | 命令分级 → 权限档 → 规则 → AI 审核员 → 人工确认 |
| 系统级沙箱 | **有**：macOS Seatbelt、Linux bwrap + seccomp、Windows 受限令牌（`sandboxing/src`、`linux-sandbox/src`） S | **有**：Bash 沙箱（macOS Seatbelt、Linux bubblewrap），可限制文件系统和网络 D | 有：macOS Seatbelt、Docker / Podman（`sandbox/`） S | **只有可选的 Docker 沙箱任务**；默认在员工电脑上直接执行，没有系统级隔离 |
| 子代理 | 并发上限 6、嵌套深度 1（`config/mod.rs:296,306`）；有角色（agent-roles） S | 独立上下文，只把摘要交回主对话；可以 fork 当前对话；还有后台代理、代理团队 D | 本地 / 远程（A2A）子代理，有自己的回合和时间上限 S | 子代理、专家、团队三套（见 08） |
| 长期记忆 | 两阶段后台流程：先从空闲会话里抽取记忆，再合并整理；子代理和临时会话不参与（`memories/README.md`） S | CLAUDE.md 分层（组织 / 项目 / 用户）+ 自动记忆 MEMORY.md，会话开始时加载前 200 行或 25KB（how-claude-code-works:76） D | `save_memory` 写进 GEMINI.md（`tools/memoryTool.ts`） S | 本机记忆库 + 向量检索 + 后台整理 + 冲突检测 |
| 技能 / 延迟加载 | skills + MCP 工具按需暴露（`mcp_tool_exposure.rs`、`search_mcp.rs`） S | 开始时只加载技能说明，用到才加载正文（context-window:153） D | `activate-skill.ts`、`jit-context.ts` S | `SkillCatalog` 按需注入；`load_skill` |
| 重试 | 请求重试 4 次，流中断重试 5 次（`model-provider-info/src/lib.rs:76-77`） S | U | 有网络重试测试（`geminiChat_network_retry.test.ts`） S | 见 07 |
| 企业管控 | 有管理端配置和云端配置（`cloud-config`） S | 管理员下发的设置用户不能覆盖，可以禁用 bypass 模式和 auto 模式 D | 有企业策略 S | **强项**：服务端安全中心按全厂 / 部门 / 单台三层下发，有审计、配额、模型网关 |

---

## 2. 七个主题的机制对比

### A. Agent Harness

**Codex**（S）
- 回合循环在 `core/src/session/turn.rs:297` 的 `run_turn`，`:626` 起 `loop {}`。
- 每次采样后判断还要不要继续：模型还要调工具、有待处理的输入、需要续写，三者有一个就继续（`:926-927`）。
- token 到上限时，就在回合中间压缩然后接着跑（`:983-1031`），**不会因为 token 预算直接停任务**。
- 任务种类分开：普通 / 压缩 / 审查 / 用户 shell（`tasks/`）。
- 事件协议是强类型的 `EventMsg`（`protocol.rs:1545`），app-server 用 JSON-RPC 把事件推给各前端。

**Gemini CLI**（S）
- 主循环 `GeminiClient` 最多 100 回合。
- 工具调度器 `scheduler/` 有显式的状态机（`state-manager.ts`），工具调用的状态包括验证中、等确认、执行中、成功、失败、已取消。
- 子代理用 `local-executor.ts` 跑，**完成必须靠显式调用 `complete_task`**（`:149,405-414`）。模型不调工具就停下，算 `ERROR_NO_COMPLETE_TASK_CALL`。这是对「虚假完成」最直接的防线。

**Claude Code**（D）：官方说法是「收集上下文 → 行动 → 验证」的循环，可以随时打断；内部的状态机未公开（U）。

**共同点**
1. 结束的依据是「模型不再调工具」，没有独立的规划节点。
2. 长任务靠压缩续命，而不是靠硬性的 token 预算砍掉。
3. 调用和结果必须一一配对，缺结果就补一条合成的结果。

### B. Context Engineering：五种机制要分开看

| 机制 | Codex | Gemini CLI | Claude Code |
| --- | --- | --- | --- |
| 工具输出截短（Truncation） | 写进上下文时截短，原文留在记录里 S | 单个输出有上限 S | 有 D |
| 旧输出裁剪 / 落盘（Pruning / Masking） | — | 旧输出写进磁盘，上下文只留引用；读文件、搜索类不动 S | U |
| 摘要压缩（Compaction） | 交接摘要 + 保留最近用户原话 S | 压掉 70% + 模型自检 S | 摘要 + 从磁盘重新加载指令 D |
| 历史淘汰 | 压缩后旧历史整段替换 S | 同上 S | 同上 D |
| 缓存（Prompt caching） | 用 OpenAI Responses 的前缀缓存，压缩会打断缓存 S/I | 依赖 Gemini 的隐式缓存 I | 依赖 Anthropic 的显式缓存断点 I |

**最值得借鉴的三点**
1. **压缩后从磁盘重新加载规则**（Claude Code）：规则不依赖摘要来保存。
2. **最近的用户原话原样保留**（Codex）：约束不会被摘要「改写」掉。
3. **压缩后再调一次模型自检**（Gemini）：成本是多一次调用。

### C. Memory

| 类型 | Codex | Claude Code | Gemini CLI |
| --- | --- | --- | --- |
| 项目记忆 | AGENTS.md（`agents_md.rs`） S | CLAUDE.md 分层 + 只对特定路径生效的规则 D | GEMINI.md S |
| 用户 / 长期记忆 | 后台两阶段抽取和合并，存在状态数据库和文件里 S | 自动记忆 MEMORY.md D | `save_memory` 追加写 S |
| 经历 / 语义 / 程序性记忆 | 抽取结果里有 rollout_summary（经历） S；没有向量检索（未找到） | 技能 = 程序性记忆 D | 技能抽取代理（`skill-extraction-agent.ts`） S |

**共同点**：都把「历史消息」和「长期记忆」严格分开。长期记忆是人能直接读、能改的文本文件，并且有大小上限。没有一家把向量库当成记忆的主体。

### D. Tool Runtime

- Codex：`tools/registry.rs`、`router.rs`、`orchestrator.rs`、`parallel.rs`。工具结果有统一格式；MCP 工具按需暴露。
- Gemini：`tool-registry.ts` + 调度器的状态机；`tool-error.ts` 给工具错误定了统一的类型。
- 三家都**只处理厂商原生的结构化工具调用**。Codex 用 Responses API，Gemini 用 functionCall，都不用正则从模型的文本输出里「捞」工具调用（S，两家源码里都没有对应的解析器）。FlyknitBuddy 要接很多家 OpenAI 兼容的上游，才需要 `ToolMarkup` 这层兜底，这是它的特有负担（见 07）。

### E. Multi-Agent

- Codex：一个 `ThreadManager` 管多个线程，子代理就是一个子线程。并发上限 6，嵌套深度 1，可以指定角色和模型（`agent/`、`thread_manager.rs`）。S
- Gemini：子代理有本地和远程（A2A 协议）两种，每个有自己的回合 / 时间上限和终止原因枚举。S
- Claude Code：子代理有独立上下文，用 `maxTurns` 和 `disallowedTools` 收紧权限，可以 fork；跨会话的「代理团队」是另一套。D

**共同点**
- 子代理**不共享**父代理的上下文，只把结论交回去。
- 权限只能收紧不能放宽。
- 嵌套深度有限制。

### F. Security

- Codex 和 Claude Code 都把「**系统级沙箱**」当作真正的安全边界，审批只是体验层；Gemini 也一样。
  - Codex 有完整的三平台实现（S）。
  - Claude Code 有文档声明（D）。
- Codex 的 guardian / Claude Code 的 auto 模式都是「模型审核员」。**它们都配有系统级沙箱兜底**，从来不是唯一的防线。
- 凭证：Codex 在沙箱里屏蔽凭证文件（`seatbelt_credential_files.rs`、`linux_credential_files.rs`）。S

### G. Session 与持久化

- Codex 有 Thread ID（会话）、Turn ID、tool call ID 三层 ID；rollout 是追加写入的事件日志，可以重放出完整历史（`session/rollout_reconstruction.rs`），支持分叉。S
- Claude Code 有会话 ID，可以续上、可以分叉；文件检查点只覆盖编辑工具改过的文件。D
- 跨设备：三家都**没有**员工端跨设备同步。FlyknitBuddy 的漫游同步是企业场景特有的能力。

---

## 2.5 WorkBuddy（桌面办公 Agent，证据等级 D）

WorkBuddy 和 FlyknitBuddy 的产品形态最接近：都是桌面端、面向办公、交付文档 / 表格 / PPT。下表只记录官方文档写明的行为。

| 方面 | 官方文档声明 | 和 FlyknitBuddy 对照 |
| --- | --- | --- |
| 定位 | 「全场景 AI 工作台」，自然语言 → 自主规划执行 → 交付文档、表格、PPT；支持多任务并行；右侧「结果区」看产物、全部文件、变更（Overview） | 形态一致；FlyknitBuddy 有右侧面板和产物预览 |
| 权限 | 只有两档：「默认权限」和「允许完全访问」。默认权限以**工作空间**为边界，敏感路径、重要删除、脚本命令、网络访问需要确认；命令「优先在沙箱约束下执行」；修改已有文件前先备份；删除尽量进回收站。完全访问对当前客户端所有任务生效（Permission-Modes） | FlyknitBuddy 档位更细（命令副作用分级、规则、AI 审核员、AI 专用文件夹），并且多了服务端三层下发。WorkBuddy 的「沙箱」具体是什么系统机制，文档没写（U） |
| 记忆 | 每晚从当天会话里抽取事实、偏好、人物关系、跟进事项；生成的记忆注入系统提示词；支持检索会话历史；用户可以查看、对话式编辑、删除、一键关闭、从其他 AI 导入；文档明说「可能存在概括偏差，重要判断前建议先核验」（Memory） | 和 FlyknitBuddy 的 AutoDream / 复盘相近。WorkBuddy 把记忆**当作可能出错的东西**并交给用户控制，这一点值得对照 06 |
| 模型与上下文 | 快速 / 均衡 / 极致三档；思考强度可调；上下文窗口有多档，「越大单轮消耗越多」，只对当前任务生效；显示模型繁忙程度；自定义模型的 Key 只存在本地 models.json（Model） | FlyknitBuddy 的压缩线、场景路由起类似作用；**Key 存放是反的**：FlyknitBuddy 的 Key 只在服务端（企业要求），这是优势 |
| 定时任务 | 本地、项目、云端三种来源；有最大执行时长和并发控制；模型下线后自动切换；结果可以推送到企业微信（Automation-Guide） | FlyknitBuddy 有定时任务和看门狗；云端执行对应执行池（目前只跑评测） |
| 云电脑 | 任务可以在云端运行、跨设备共享（BETA）（Cloud-Computer） | FlyknitBuddy 的员工端是本机执行 + 对话漫游同步；云端执行只开放了评测 |
| 连接器 | MCP + CLI、Skill + CLI 两种形态；**授权失效时弹出「重新连接」卡片，授权后自动重试刚才失败的那一步**（Connector） | FlyknitBuddy 有 MCP 连接器；「授权恢复后自动重试失败步骤」这种交互值得借鉴 |
| 专家 / 专家团 | 专家 =「人设 + 方法论 + 工具链」，用来切换角色；专家团由团长拆解任务、并行执行、整合交付；专家本身不拿系统权限（Expert-Center） | 和 FlyknitBuddy 的专家 / 团队几乎一一对应 |
| 技能 | 有技能市场；可以在对话里搜索并安装技能；技能开关按账号在多台设备间同步；文档提醒第三方技能有风险（Skills-Market） | FlyknitBuddy 的技能库由 IT 审核后下发，**管控更严** |
| 协作 | 团队空间分四档权限；Agent 沿用当前用户的权限，用户看不到的 Agent 也读不到；企业版可以限制只在组织内协作（Library/Collaboration） | 「Agent 继承用户权限」和 FlyknitBuddy 按部门隔离的思路一致 |
| 并行开发 | 每个任务一个 Git worktree，文件系统层面隔离（Worktree-Task） | FlyknitBuddy 有沙箱任务，但没有 worktree 并行 |

**可以借鉴（产品层）**
1. 连接器授权失效后，用卡片引导重新授权，授权完成就自动重试刚才那一步，不用重新开始任务。
2. 记忆页面明确告诉用户「可能有偏差」，并支持对话式更正。
3. 定时任务配置「模型下线后自动切换」和「最大执行时长」。

**不借鉴**
- 只有两档的粗粒度权限（FlyknitBuddy 的分级更细，企业更需要）。
- 自定义模型 Key 存在本地（违反 FlyknitBuddy 的密钥边界）。

---

## 3. 可以借鉴的设计（按投入产出排序）

| # | 设计 | 来源 | 对应 FlyknitBuddy | 证据 |
| --- | --- | --- | --- | --- |
| 1 | 压缩后从磁盘重新加载规则、计划、技能说明，并保留最近的用户原话 | Claude Code / Codex | `ContextManager.CompactAsync`（05） | D / S |
| 2 | 工具输出完整原文只落盘，上下文只放截短版和引用；读文件类工具的结果在模型看过之前不动 | Codex / Gemini | `ToolOutputSpill` + `PruneToolOutputs`（P1-06 已修） | S |
| 3 | 子代理必须显式提交结果，否则判失败 | Gemini | `submit_result` 工具已经存在，但主循环不强制（04） | S |
| 4 | 防空转分两层：先看重复模式，长任务再交给模型判断 | Gemini | `LoopGuard` | S |
| 5 | 追加写入的事件日志 + 重放恢复 | Codex | 本机 SQLite `messages` / `runs`（09） | S |
| 6 | token 到上限就压缩后继续，而不是直接停 | Codex | `RunBudget` 用 200 万硬停（04 / 05） | S |
| 7 | 压缩时有防「来回压」的保护 | Claude Code | `MinGrowthRatio` 已经有 | D |
| 8 | 统一的工具错误类型 | Gemini | 见 07 | S |

## 4. 不适合 FlyknitBuddy 的设计

| 设计 | 原因 |
| --- | --- |
| 默认用 bwrap / Seatbelt 做全量系统沙箱 | 员工要操作的是 Office、ERP、桌面程序和浏览器，全沙箱会让核心场景失效。可以按工具类型局部使用（命令、脚本），见 09 |
| JSONL 文件取代 SQLite | 本机已有 SQLite，并且承担记忆、任务、检索，不值得换；可以借鉴的是「追加写入的事件表」这个思路 |
| 只认厂商原生的工具调用格式 | FlyknitBuddy 要接国产模型和自建推理服务，必须保留兜底解析，但要改成按厂商分开的适配器（07） |
| Codex 的多线程 app-server / 远程执行环境 | 规模和场景不匹配 |
| 把 git 当检查点 | 员工改的多是 Office 文件，不在 git 仓库里 |

## 5. 不能确认的内部实现

- Claude Code：压缩的具体阈值算法、摘要提示词、工具输出截短的数值、权限判断的实现、子代理调度方式——**全部 U**，只有文档里的行为描述（D）。
- WorkBuddy：只有产品文档（D）。沙箱用的是哪种系统机制、记忆如何抽取和检索、专家团怎么调度、上下文怎么压缩——**全部 U**。
- Codex：`memories` 第二阶段合并的具体判断规则只看了文档，没有逐行读（I）。

## 6. 推荐采用的架构模式

1. **保持「胖客户端 Agent + 瘦服务端控制面」**。这和三家开源 / 文档产品的形态一致，又多了企业管控，是优势，不需要改成服务端编排。
2. **Harness 三件套**：
   - 统一的模型响应 / 工具调用中间对象（07）；
   - 追加写入的运行事件表 + 恢复时重放（04 / 09）；
   - 显式的完成提交 + 两层防空转（04）。
3. **上下文分层**：
   - 「不能丢的东西」（规则、计划、用户约束）每次从数据源重新构建；
   - 「可以压的东西」（工具过程）交给裁剪和摘要；
   - 两者不混在同一份历史里（05）。
4. **安全分三层**，模型判断、应用策略、系统隔离各司其职；AI 审核员只能减少弹窗，不能当安全边界（09）。
