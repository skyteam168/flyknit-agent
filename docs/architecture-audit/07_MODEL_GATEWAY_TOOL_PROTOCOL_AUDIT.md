# 07 模型网关与工具调用协议审计

- 日期：2026-12-25；代码版本同 04
- 范围：员工端 `FlyknitServerClient` / `SseAccumulator` / `ToolMarkup` → 服务端 `routers/gateway.py` / `services/model_router.py` / `usage_store.py` → 上游模型
- 方法：读代码；用 Python 正则复现 DSML 识别；参考 A/B 评测里真实出现的模型输出

---

## 1. 链路总览

```text
AgentLoop.CallModelAsync
 └ FlyknitServerClient.ChatAsync（FlyknitServerClient.cs:~1700-1890）
    ├ body：scene（场景名）、messages、tools、stream=true、stream_options.include_usage=true (:1739)
    ├ 重试：最多 2 次（1s、3s），只在「一个字都还没收到」时重试：连接失败、连接超时、408/429/5xx 且带 Retry-After ≤10s (:1780-1812, :2088-2140)
    ├ 流式读取：SseAccumulator 按 index 拼接 tool_calls 的 arguments (SseAccumulator.cs:95-130)
    └ 读到一半断流 → 包成 GatewayException (:1884-1890) → AgentLoop 按 Failed 结束（已完成的步骤已经存库）
服务端 POST /api/v1/chat/completions (gateway.py)
 ├ require_device → 配额检查 (429 quota_exceeded) → 策略 / 内容过滤
 ├ model_router.resolve(scene) → 候选模型列表（主模型 + 备用）；background_route 按 flyknit_purpose 改路由
 ├ build_body：思考参数适配 adapt_thinking、去掉旧推理 strip_reasoning、可选缓存标记 mark_prompt_cache
 ├ open_upstream：逐个尝试候选模型；只在没有任何输出时换下一个 (model_router.py:288-308)
 └ 边转发边 StreamUsageScanner 找 usage → finish_stream → usage_store.record (gateway.py:63-72, 275-290)
```

员工端没有模型 Key；上游地址、Key、模型 ID 只在服务端（CLAUDE.md 不变量 1）。**检查确认：员工端没有绕开网关的模型调用路径**（`api/v1/chat/completions`、embeddings、speech、images 都走 `Authorized(...)`）。

---

## 2. 逐项检查

| # | 检查项 | 结论 | 证据 |
| --- | --- | --- | --- |
| 1 | 协议 | OpenAI Chat Completions + SSE；不同上游的差异（思考参数、推理字段、缓存标记）在服务端统一适配 | `model_router.py:197-260` |
| 2 | 工具调用（结构化） | 按 `index` 拼接；`arguments` 为空时补 `{}` | `SseAccumulator.cs:101-130`、`Build:36-44` |
| 3 | 参数 JSON 不合法 | 不执行工具，返回「参数不是合法的 JSON，请修正后重试」作为工具结果，模型可以自己改 | `AgentLoop.Run.Calls.cs:96-98` |
| 4 | 工具调用写成了文本（DSML / Hermes / DeepSeek 特殊 token） | `ToolMarkup` 能识别 4 类写法，解析成真正的调用，并从回答里去掉；只重试 1 次 | `ToolMarkup.cs:25-127`；`Run.Messages.cs:128-172` |
| 5 | **DSML 双竖线写法** | **识别不了**。`Bar = \s*[｜|]\s*` 只允许一个分隔符，`<｜｜DSML｜｜calls>` 不匹配（Python 复现：单竖线 True，双竖线 False）。A/B 评测里 DeepSeek 真的输出过双竖线写法 | `ToolMarkup.cs:29` |
| 6 | 重试 | 员工端 2 次（只在没收到内容时）；服务端在候选模型之间切换（只在没有任何输出时）；**读到一半断流不重试**，任务以 Failed 结束，员工点「继续」恢复 | 第 1 节 |
| 7 | 备用模型 | 有：同一场景配置多个模型，按顺序尝试 | `open_upstream` |
| 8 | 半截回答拼接 | 不会：只在没有输出时切换 | `model_router.py:292-293` 注释 |
| 9 | 用量口径 | 服务端以自己从 SSE 里解析的数为准，不信员工端上报 | `gateway.py:276` |
| 10 | **上游没给 usage / 中途断流** | **不记用量**：`if prompt <= 0 and completion <= 0: return`（`gateway.py:282-283`）。usage 只在流的最后一个分片里；员工停止任务、网络断开、上游不支持 `include_usage` 时，这次调用**消耗的 token 不计入每日额度**。子任务预算有估算兜底（`subtask_store.estimate`），每日额度没有 | `gateway.py:275-290`、`usage_store.py:379-411` |
| 11 | 超时 | 员工端流式只等响应头（`ResponseTimeout`），非流式等整段（`RequestTimeout`）；工具执行有 10 分钟上限 | `:1789` |
| 12 | 内容过滤 | 被上游内容安全拦下时，打码后重试一次 | 04 已述 |
| 13 | 推理内容 | 旧轮次的推理内容由服务端去掉、员工端定期去掉（05 ④），不会无限累积 | `strip_reasoning` |
| 14 | 模型名回传 | `X-Flyknit-Model`、`X-Flyknit-Context` 响应头告诉员工端实际用的模型和上下文长度，ContextManager 据此算预算 | `:1815-1821` |

### 和行业对照

| | FlyknitBuddy | Codex | Gemini CLI |
| --- | --- | --- | --- |
| 请求重试 | 2 | 4 | 有（指数退避） |
| 断流重试 | 不重试，Failed，可以继续 | 5 次（`stream_max_retries`） | 有 |
| 文本写法的工具调用兜底 | **有**（两家都没有） | 无 | 无 |
| 备用模型 | 服务端按场景配置 | 无 | 有（Flash 降级） |

---

## 3. 问题清单

| 编号 | 问题 | 严重度 | 状态 | 建议（未实施） | 验收标准 |
| --- | --- | --- | --- | --- | --- |
| G-01（= P1-05 的一部分） | DSML 双竖线写法识别不了：模型在任务中途输出这种写法时，`ToolMarkup.Contains` 返回 false，这一步被当成「答完了」，任务以 Completed 结束，员工看到一串原始标记 | **P1** | Confirmed（代码 + 正则复现；评测中在收尾回答里出现过） | `Bar` 改成 `(?:\s*[｜|]\s*)+`；补单测（双竖线、混合竖线） | 单测覆盖双竖线；回放评测里的那段输出能解析成调用 |
| G-02 | 上游没给 usage 或者中途断流时，每日额度不计这次消耗 | P2 | Confirmed（代码） | 没有 usage 时按已转发的字符数估算（和子任务预算同一套 `estimate`），在 usage 表里标记 `estimated` | 断流、停止、无 usage 三种情况下额度都会增加（服务端单测） |
| G-03 | 读到一半断流时不重试，长任务因为一次网络抖动就停下 | P2 | Confirmed | 在 AgentLoop 层，对「本步还没执行任何工具」的断流重试 1 次（模型的回答还没被用掉，重发是安全的） | 注入断流故障后任务能自动继续 |
| G-04 | 只重试一次文本写法的工具调用；第二次仍然是文本写法时，只能按普通回答处理 | P3 | Confirmed | 保持现状，配合 G-01 补全格式即可 | — |

## 4. 结论

- **密钥边界干净**：员工端没有直连上游的路径。
- **协议适配集中在服务端**：员工端只认场景名。
- **对国产模型的容错比对标产品更全面**：文本写法的工具调用能兜底。

**短板**：
- 漏了 DSML 双竖线这一种写法（G-01）；
- 断流和无 usage 时额度漏计（G-02）；
- 断流不自动重试（G-03）。

三项修改都很小、局部，不涉及协议变更。

---

## 附：P1-05 专项（任务书点名的五个问题）

| 问题 | 结论 | 证据 |
| --- | --- | --- |
| 解析器是否覆盖全部已接入的模型 | **结构化 tool_calls 走标准协议，所有模型都能用**；`ToolMarkup` 只是「模型把调用写成文本」时的兜底，覆盖 DSML（单竖线）、DeepSeek-V3 特殊 token、Hermes `<tool_call>`；**漏了 DSML 双竖线** | `ToolMarkup.cs:32-60`；`ToolMarkupTests` 7 个用例 |
| 是否过度依赖正则 | 兜底层全靠正则（4 组）；正则只负责「切出调用块、取出参数」，参数再按 JSON 或类型解析。兜底场景下这样做是合理的，问题在于分隔符写死了一种 | 同上 |
| 要不要按 Provider 写专用 Parser | **不建议**。员工端不知道上游是哪家（只认场景名，模型由服务端路由，`X-Flyknit-Model` 只是展示用）；按 Provider 分 Parser 会让员工端感知上游。正确的做法是：服务端在转发时对已知模型做规范化（把文本写法转成标准 tool_calls），员工端保留现有兜底作为第二道防线 | `model_router.py` 已经有按模型适配思考参数的先例（`adapt_thinking:197`） |
| 有没有统一的 ToolCall 中间对象 | **有**：`ToolCall(Id, Name, ArgumentsJson)`，结构化和文本兜底两条路径都产出这个对象，后面的执行逻辑只认它 | `SseAccumulator.Build:41-44`；`ToolMarkup.Parse` |
| 有没有协议兼容测试 | 有单测（7 个 ToolMarkup 用例 + 4 个循环层面的恢复用例）；**没有**「真实模型输出样本库」回放测试 | `ToolMarkupTests.cs` |

**P1-05 的严重度修正**：Phase 1 把「空转停下」归因到 DSML 解析，经核实是错的（04 R-01：真正原因是 LoopGuard 的重写同一文件规则）。双竖线漏识别本身仍然存在：中途出现时会被误判为「答完了」，所以保留 **P1**。
