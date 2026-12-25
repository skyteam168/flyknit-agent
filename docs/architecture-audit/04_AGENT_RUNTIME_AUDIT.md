# 04 Agent Runtime 审计（AgentLoop / RunBudget / LoopGuard / AgentHost.RunAsync）

- 日期：2026-12-25
- 代码版本：分支 `claude/trusting-cannon-qmkq7q`（main `6db012d` 加上 P1-06 修复）
- 方法：
  - 逐个读文件，追踪真实调用；
  - 用附录 A 长任务真实运行的数据交叉核对，`runs/*.json` 里有工具序列和停止原因；
  - 行号均为本版本。

> **对 Phase 1 的更正（重要）**
>
> Phase 1 报告把 C 任务「老办法」那一遍的「空转停下」归因于 DSML 解析（P1-05）。逐行复核后结论是：
> - 停下的真正原因是 **LoopGuard 的「重写同一文件」检测**：模型用 `write_file` 反复覆盖同一个进度笔记文件，第 8 次时被判为空转（见 R-01）。
> - DSML 只出现在停下之后、系统要求「不要再调工具、做个总结」的收尾回答里。
> - P1-05 解析缺陷本身**确实存在**，但它在这次运行里不是停下的原因（详见 07）。
>
> 证据：三次「空转停下」的运行（`C-old-f1`、`A-c5-k1`、`A-c5-k2`），工具序列里 `write_file` 都**恰好 8 次**，等于 `RewriteStopAt = 8`（`LoopGuard.cs:50`）。

---

## 1. 当前实现

### 1.1 组成

| 组件 | 位置 | 职责 |
| --- | --- | --- |
| `AgentLoop` | `Agent/AgentLoop.cs`（144 行） | 入口；构造 `Run` 对象，常量 `MaxParallelTools = 3`（`:40`），`Persist` 回调（`:58`） |
| `Run` | `AgentLoop.Run.cs`（625 行） | 单次运行的全部状态：history、预算、守卫、计数器、检查点 |
| 工具调用 | `AgentLoop.Run.Calls.cs`（526 行） | 准备（闸门）、执行、收尾、AI 审核、预先确认 |
| 消息 | `AgentLoop.Run.Messages.cs`（189 行） | `Append` 并立即持久化（`:38-52`）、插话、泄漏调用恢复（`:128-172`） |
| 预算 | `RunBudget.cs`（201 行） | 加权 token、无进展轮数、重新规划次数 |
| 空转 | `LoopGuard.cs`（243 行） | 参数相同的重复调用、轮询、重写同一文件、只改计划 |
| 断点 | `RunCheckpoint.cs` | 计划、步数、最后一个工具是否执行完 |
| 历史修复 | `HistoryRepair.cs` | 补上缺结果的工具调用（`AgentHost.cs:1102` 调用） |
| 扩展 | `Agent/Extensions/RunExtensions.cs`（289 行） | `IRunExtension<TScope>` + `RunExtensionPipeline` |

### 1.2 生命周期（真实调用链）

```text
AgentHost.Send (Flyknit.Client/Services/AgentHost.cs:960)
 └ RunAsync (:1087)                       装配：专家 / 计划模式 / 授权 / 工具 / 扩展 / 预算
    └ new AgentLoop(...) (:1449)
       └ AgentLoop.RunAsync (AgentLoop.cs:95) → Run.ExecuteAsync (AgentLoop.Run.cs:163)
          ├ TrimEarlierRuns (:168)          每 8 轮去掉旧资料和思考
          └ for step < MaxSteps (:173)
             └ StepAsync (:196)
                ├ BeforeModelAsync (:235)   暂停闸门 → 取消 → 插话 → 刷新工具表 → 预算检查
                ├ CallModelAsync (:293)     ContextManager.PrepareAsync → Gateway.CompleteAsync
                │                           → 泄漏调用恢复 → 记用量、记预算
                ├ RecordTurn (:392)         收尾前检查产出文件；记下 fork 点；Append(assistant)
                ├ 没有工具调用 → 有插话就继续，否则 Completed
                ├ RunToolCallsAsync (:423)  预先确认 → 顺序 / 并行执行 → AfterCall 记账
                ├ endRequested → Completed  （submit_result 等工具 EndRun）
                ├ AddRoundNudges (:529)     计划提醒、连续失败提醒（只提醒不拦）
                └ CheckStopAsync (:576) ?? AddStepNotes (:609)
          步数用完 → WrapUpAsync → MaxSteps
    ← AgentRunResult
 └ Store.AddMessages(result.NewMessages) (:1484)   按 id upsert，和逐条持久化互为兜底
 └ Ledger.EndRun / QueueAutoContinue / 复盘写记忆 (:1485-1550)
```

---

## 2. 二十项检查

| # | 检查项 | 结论 | 证据 |
| --- | --- | --- | --- |
| 1 | RunAsync 生命周期 | **正确**。`ExecuteAsync` 里 `PlanChanged` 订阅和退订成对（`:165,190`）；所有停止路径都经 `Result(stop)` 返回统一结果 | `AgentLoop.Run.cs:163-192` |
| 2 | StepAsync 职责 | **基本清晰**。五个子步骤各自返回 `AgentStopReason?`。插话合并分在两处：`BeforeModelAsync:246` 和 `StepAsync:217`，有意为之 | `:196-232` |
| 3 | BeforeModelAsync 重复工作 | **轻微**。每一步都 `ToolsNow()` 重算工具表并序列化（`:250`），只用数量比较判断有没有变化：数量不变、内容变了时识别不到（实际只在 `load_tools` 时增加，风险低） | `:248-260` |
| 4 | CallModelAsync 多 Provider | **部分**。统一走 `ChatTurn`；泄漏调用靠 `ToolMarkup` 兜底，不认双竖线 DSML（P1-05，07 详述）；网关错误一律 `Failed`，**循环这一层不重试**（重试在网关客户端里，见 07） | `:293-394`、`:346-353` |
| 5 | RunToolCallsAsync 可靠性 | **可靠**。已发起但没执行的调用一律补结果（取消 `:437`、已交卷 `:443`）；并行批次按原顺序写回（`:455`） | `:423-468` |
| 6 | CheckStopAsync 遗漏 | 覆盖了取消、连续失败、空转。预算在**下一步开始前**才检查（`BeforeModelAsync`），所以超预算的那一轮工具会先执行完，属于有意设计 | `:576-606` |
| 7 | MaxSteps 是否有效 | **有效**。硬上限，到了之后再调一次模型收尾（`WrapUpAsync`），所以最多是 MaxSteps+1 次模型调用 | `:173-187` |
| 8 | TooManyFailures 误判 | **低风险**。`failures` 在任何一次成功调用后清零（`AfterCall:489`），阈值 4（`AgentInterfaces.cs`）。被拒绝、被拦截也计为失败（`ok=false`，`Run.Messages.cs:176` 注释）：员工连续拒绝 4 次会停下，这个行为合理 | `:487-489` |
| 9 | Stuck 误终止 | **会，已用真实运行证实（R-01）**。重写同一文件的计数**整轮累计、从不清零**，也不看内容有没有在增长；长任务里「把进度写进笔记文件」是正当做法，到第 8 次就被停下 | `LoopGuard.cs:50,141-155` |
| 10 | CancellationToken 贯穿 | **是**。模型调用、工具执行（和超时令牌链接，`Run.Calls.cs:242`）、写锁等待（`:257`）、审核、预先确认都带 `ct`；超时和取消分开报告（`:264-271`） | `Run.Calls.cs:240-276` |
| 11 | 并行工具竞争 | **受控**。只有实现了 `IParallelTool`、并且 `CanRunInParallel` 的工具才并行（专家、LSP、开发者只读、MCP 只读、子代理），连续 2–3 个才成批；**`read_file` 不并行**；写操作走 `WriteGate` 排队（沙箱工具除外） | `:56-77`、`:254-258` |
| 12 | 工具调用顺序 | **正确**。批次内部并发执行、按原顺序写回；批次之间串行 | `:450-468` |
| 13 | 消息顺序符合协议 | **正确**。插话只在工具结果都回填之后才接上（`:245` 注释）；`HistoryRepair` 在下一轮开始前补上缺的结果 | `HistoryRepair.cs:5-14` |
| 14 | 执行成功但没落库 | **有窄窗口**。工具执行完、`AppendTool` 持久化之前崩溃，副作用已经发生却没有结果记录；断点里留着 `LastTool.State = started`，「继续」时会提示模型先核对。另外，`Append` 之后追加到结果后面的提醒（`result.Content += ...`）要等整轮结束时的 upsert 才会写库 | `RunCheckpoint.cs:38-46`；`Run.Messages.cs:38-52` |
| 15 | 模型完成但任务没结束 | 没发现。`Completed` 之后 `Ledger.EndRun` 在同一段代码里调用（`AgentHost.cs:1485`）；`finally` 里再按 `IsRunning` 收尾 | `AgentHost.cs:1571-1590` |
| 16 | 重复工具调用和副作用 | 没有调用 ID 级别的幂等保护。断点恢复依赖模型「先核对」；`write_file` 有备份和改动记录兜底 | `RunCheckpoint` 注释 |
| 17 | 任务恢复 | **部分具备**。逐条消息持久化 + 断点 + 历史修复 + 「继续」自动续跑（`QueueAutoContinue`）；**没有**事件重放式的精确恢复：进程退出后不会自动接着跑，要员工点「继续」 | `AgentHost.cs:1486`；`RunCheckpoint.cs` |
| 18 | 暂停和继续 | **具备**。`Pause` 闸门（`BeforeModelAsync:237`）；「长任务」到 token 上限后自动续跑（`AutoContinues`） | `RunBudget.cs:37`、`AgentInterfaces.cs:135` |
| 19 | 识别虚假完成 | **弱**。只有两项：交付前检查产出文件存在、非空、能打开（`RecordTurn:392-413`，问题写进回答末尾，**不返工**）；以及计划没勾完的提醒。没有要求显式提交（Gemini 的 `complete_task` 模式），模型「说做完了」就算完成 | `AgentLoop.Run.cs:392-413` |
| 20 | 不必要的模型调用 | 有三处额外调用：每种停止都追加一次 `WrapUpAsync` 收尾调用；泄漏调用重试一次（`Run.Messages.cs:147`）；内容审核拦截后再试一次。每次都有理由，数量有上限 | — |

---

## 3. RunBudget 专项：为什么累计输入 800 万还没触发 200 万上限

**结论：没有统计错误，是口径不同。**

- 预算累加的是 `TokenUsage.BudgetTokens = 输入 − 缓存命中 × 0.9 + 输出`（`Gateway/IChatGateway.cs:124-129`），也就是**缓存命中的输入按一成计**，在 `RunBudget.AddModelCall:69-76` 里累加。
- Phase 1 报的是**原始累计输入**（服务端 `usage_daily.prompt_tokens`）。

用附录 A 的数据按同一公式重算：

| 运行 | 原始累计输入 | 缓存命中 | 计入预算的 token | 上限 | 结论 |
| --- | --- | --- | --- | --- | --- |
| C 新 | 8,804,107 | 8,162,304 | ≈1,480,668 | 2,000,000 | 没到上限 |
| A 老（修复后） | 7,908,114 | 7,142,912 | ≈1,522,662 | 2,000,000 | 没到上限 |
| A 新（修复前，`budget` 停下） | 5,239,707 | 4,532,608 | ≈1,197,277 | 2,000,000 | **停下原因不是 token，而是连续 8 轮无进展**（`RunBudget.cs:157-161`）；两种情况共用 `AgentStopReason.Budget` 这一个枚举值，要看 `BudgetByTokens` 区分 |

### 统一的 token 口径

| 口径 | 定义 | 现在记在哪 | 状态 |
| --- | --- | --- | --- |
| 单次请求 token | 一次模型调用的输入 / 输出 / 缓存 | `ChatTurn.Usage`；`ChatMessage.PromptTokens`（`RecordTurn:419-421`） | 有 |
| 累计输入 | 一轮所有调用的输入之和 | `AgentRunResult.Usage`（`:383-386` 累加）；服务端 `usage_*` | 有 |
| 累计输出 | 同上 | 同上 | 有 |
| 缓存命中输入 | 上游报告的缓存命中数 | `TokenUsage.CachedTokens`；服务端 `cached_tokens` | 有（上游不报时为 0） |
| 计费 token | 按各家价格折算 | **没有**。服务端额度可以选择缓存按一成折算（第四批，默认关） | 缺口 |
| 上下文峰值 | 一轮里单次请求输入的最大值 | **没有单独记录**，只能从链路里每一步的 `PromptTokens` 推算 | 缺口 |
| Run 预算 | 加权 token，上限 200 万（IT 可配 `run_token_budget`） | `RunBudget.Tokens` | 有 |
| 子 Agent 预算 | 从父预算里预留（`TryReserve`），跑完 `Release` 并 `AddExternal` 实际用量 | `RunBudget.cs:105-127`、`ExpertDispatcher.cs:106`、`SpawnAgentTool.cs:284` | 有，并发安全（加锁） |

### 发现的口径问题

1. **B-01**：「Budget」停止原因同时代表「token 用完」和「连续没有进展」，链路和统计里容易混淆。`BudgetByTokens` 字段已经能区分，但服务端 `RunOutcome` 和界面文案要分别核对（待验证）。
2. **B-02**：没报用量的上游按字数估算（`AddEstimatedModelCall`）。估算值只进预算、**不进服务端用量**（服务端按上游返回的值记），两边会对不上（待验证，07 细查）。
3. **B-03**：`WrapUpAsync` 收尾调用、泄漏重试的用量是否计入预算：泄漏重试会合并两次用量（`Run.Messages.cs:157`）；收尾调用在预算停止**之后**发生，不再检查预算（设计如此，最多多一次调用）。
4. 建议做 **Run Cost Ledger**：服务端已经按「设备 + 日期 + 场景 / 用途 / 模型 / 对话」记账（第三批）。缺的是「按运行」这一维和延迟。最小改法是在网关请求里带上 `run_id` / `task_id`，复用现有 `usage_store.record`，不需要另建一套系统。

---

## 4. AgentHost.RunAsync 专项（`AgentHost.cs:1087-1594`）

### 4.1 按职责切分（依据真实依赖，不只看行数）

| 段落（行） | 内容 | 依赖 | 应该归属 |
| --- | --- | --- | --- |
| 1092-1125 | 存用户消息、修历史、临时标题 | Store | **Host**（持久化编排） |
| 1127-1157 | 专家、计划模式、授权封顶 | Experts、PlanMode、TaskGrant | **Policy**（应该收拢成「本轮运行约束」对象） |
| 1158-1211 | 浏览器、后台命令、开发者工具、沙箱：各自开关判断 + 提示词 + 场景 | SecuritySettings、Sandbox | **Extension**：和 13 个 `IRunExtension` 是同一类东西，却直接写在 Host 里（P1-02） |
| 1213-1254 | 运行扩展管线 | `RunExtensionPipeline` | Runtime 装配（位置正确） |
| 1255-1324 | 计划延续、插话提醒、TurnContext、摘要窗口、历史构建 | TaskPlan、ContextManager | **Runtime**：Headless 有自己的一份（`HeadlessSession.cs`），逻辑重复 |
| 1325-1381 | `ToolContext` 构造（工作区、AI 专用文件夹、定时预授权、AI 审核员、参考文件夹） | Security、TrustedFolders | **Policy**：权限相关字段集中在一个对象里，这部分是合理的 |
| 1383-1435 | 工具表：提问、浏览器、后台命令、扩展工具、沙箱替换、计划模式只读、扩展收紧 | ToolRegistry | Runtime（专家「只做减法」的筛选做在这里，正确） |
| 1436-1460 | 预算取最小值、构造 AgentLoop | Ledger | Runtime |
| 1462-1550 | 产出、链路、存库、账本、钩子、标题、复盘 | Store、Ledger、Hooks、Memory | **Host** |
| 1551-1594 | 异常、收尾、排队续跑 | — | Host |

### 4.2 关键事实

- **AgentLoop 有 5 个装配点**：
  - `AgentHost.cs:1449`（办事主路径）
  - `AgentHost.cs:2119`（`RunInstructionHeadlessAsync`）
  - `Headless/HeadlessSession.cs:282`（命令行 / IDE）
  - `ExpertDispatcher.cs:264`（专家）
  - `SpawnAgentTool.cs:382`（子代理）

  预算、压缩线、工具筛选、计划延续在各处分别实现。这是「新功能只在桌面端生效、命令行没有」这类偏差的结构性根源，比 RunAsync 的行数更值得优先处理。
- **13 个 `IRunExtension` 的实际承担**：Team（745 行）、Voice（1074）、Desktop、Credential、Image、Lsp、Project、Runtime、Brand、EditorContext、Office、Delegation、SubAgent 都真正承担了「这一轮加提示词 / 工具 / 上限」的职责。扩展机制本身是成立的；问题在于有 4 项能力（浏览器、后台命令、开发者工具、沙箱）没有迁进去。
- 扩展只能收紧权限（`:1243`、`:1424-1433`），符合 CLAUDE.md 不变量 5。

### 4.3 最小必要的重构边界（建议，未实施）

1. 把浏览器、后台命令、开发者工具迁成 `IRunExtension`（沙箱涉及替换工具实现，放在最后）。验收标准：`RunAsync` 不再出现这四个功能的 `if` 分支；现有测试不变。
2. 抽一个 `RunAssembly`（Core 层）：输入「对话、设置、安全、扩展」，输出「history、tools、options、ToolContext」，5 个装配点共用。验收标准：命令行和桌面端对同一份输入构造出的工具表和选项相同（加对照测试）。
3. **不建议**重写 AgentLoop：它的停止条件、取消、补结果、并行和顺序都是正确的，缺的是 R-01 到 R-04 这几处局部修正。

---

## 5. 问题清单（本模块）

| 编号 | 问题 | 严重度 | 状态 | 证据 | 修复建议 | 验收标准 |
| --- | --- | --- | --- | --- | --- | --- |
| R-01 | LoopGuard「重写同一文件」按整轮累计计数，不看内容是否在增长，长任务维护进度笔记时被误判空转、停下 | **P1** | Confirmed（3 次真实运行 + 代码） | `LoopGuard.cs:50,141-155`；`runs/C-old-f1.json` 等，`write_file` 都是 8 次 | 按「内容是否只增不减 / 和上次差异大小」区分；或者计数器在中间有其他成功操作时衰减 | 长任务基准（10_BENCHMARK_DESIGN 的 T-04 / T-06）连续 5 次不出现误停；现有 LoopGuard 测试全部通过 |
| R-02 | 没有显式完成提交：模型不调工具就算完成，产出检查只标注不返工 | P2 | Confirmed | `AgentLoop.Run.cs:211-219,392-413` | 对「有明确交付物」的任务（计划里有文件产出步骤）在收尾时检查计划是否勾完，没勾完提醒一次 | 题集里「交付物缺失」用例被识别 |
| R-03 | 5 个 AgentLoop 装配点各自实现预算、压缩线、计划延续 | P1 | Confirmed | 见 4.2 | `RunAssembly` 收拢 | 对照测试 |
| R-04 | 4 项能力直接写在 `RunAsync` 里，没走扩展（即 P1-02） | P2 | Confirmed | `AgentHost.cs:1158-1211` | 迁成扩展 | `RunAsync` 不再出现这四个功能分支 |
| R-05 | 工具执行完到结果落库之间崩溃，副作用没有记录；也没有调用 ID 级别的幂等保护 | P3 | Confirmed（窗口很窄） | `Run.Calls.cs:259-262` | 断点在 `ToolFinished` 之前先持久化结果摘要 | 模拟崩溃测试 |
| R-06 | `Budget` 停止原因同时代表 token 用完和无进展 | P3 | Confirmed | `RunBudget.cs:146-161` | 统计和界面一律用 `BudgetByTokens` 区分 | 看板能分开统计两种 |

## 6. 结论

**AgentLoop 具备成熟 Agent Harness 的基础。**

- 已经做对的：
  - 停止条件多层；
  - 取消贯穿全链路；
  - 调用和结果严格配对；
  - 写操作排队；
  - 逐条持久化加断点；
  - 预算加权合理；
  - 子 Agent 预算从父预算里预留。
- 和 Codex / Gemini 的实质差距：
  1. 空转判断有误停（R-01，已证实）；
  2. 没有显式完成提交；
  3. 恢复靠「断点说明 + 模型核对」，不是事件重放；
  4. 装配逻辑散在 5 处。

这些都是局部问题，**不需要重写循环**。
