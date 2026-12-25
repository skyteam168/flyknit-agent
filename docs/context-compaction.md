# 上下文压缩与省 token

办事模式里 AI 每走一步（调一次工具），都要把「系统提示词 + 工具定义 + 整段对话」重新发给模型一遍，
所以一个任务的消耗 ≈ **步数 × 当时的上下文大小**。员工喜欢在一个对话里一直做事时，上下文越来越大，
一个十几步的小任务就可能用掉几百万 token。本文说明 `ContextManager` 怎么控制它。

## 1. 为什么以前那么费

- 压缩线只按模型上下文长度的 75% 算。后台把模型的上下文长度配成 1M（比如 DeepSeek 的 1M 版本）时，
  要到约 78 万 token 才压缩，裁剪旧工具输出也要到约 26 万才开始：长对话里每一步都发几十万 token。
- 每句话附带的参考资料（技能、记忆、相似任务，`ChatMessage.TurnContext`）跟着消息保存，之后一直重发；
  聊三十句就背着三十份。
- 带工具调用的回答，思考内容（`reasoning_content`）一直回传。

## 2. 现在的做法

### 2.1 自动压缩线（`ContextOptions.CompactAtTokens` + `CompactLine`）

| 谁 | 在哪 | 作用 |
| --- | --- | --- |
| IT | 安全中心 `context_compact_at`（万，默认 20） | 员工选「自动」时的压缩线；0 = 按模型上下文长度的 75%（老办法） |
| IT | 安全中心 `context_compact_max`（万，默认 80） | 员工能选到的上限，「自动」也不超过它；0 = 员工不能自己选 |
| 员工 | 「会话信息」→「自动整理线」（本机设置 `ContextCompactAt`） | 自动 / 10 / 20 / 40 / 60 / 80 万；所有对话通用，下一轮起生效 |

`CompactLine.Resolve(员工选的, 自动档, 上限)` 算出压缩线（token）。`ContextManager.Budget` 按压缩线折算
（`压缩线 / CompactRatio`），但不超过模型本身的预算 `ModelBudget`。裁剪门槛（25%）、保留最近原文（25%）
这些比例都按 `Budget` 算，所以跟着压缩线一起缩小：20 万的压缩线，约 6.7 万开始分批裁剪旧工具输出。
比模型自己的 75% 线还高的档位界面上不显示（选了也按模型算）。命令行（`HeadlessSession`）用 IT 的「自动」档。

### 2.2 压缩后不丢员工的要求（`ContextManager.WithKeptFacts`）

模型写的摘要后面，原样附上两段，每次压缩都从上一份摘要里接过来，不经模型改写：

- **员工原话**（`UserWordsHeader`）：被压掉的员工消息，最近的在前，每句最多 2000 字，
  一共不超过 `min(2 万 token, 预算的 5%)`。参照 Codex：压缩后带上最近的用户消息原文（约 2 万 token）。
- **最近用到的文件**（`FilesHeader`）：被压掉的工具调用参数里的 `path / file_path / file`，最近的 10 个，只有路径。
  参照 Anthropic 的做法：压缩后让模型知道最近碰过哪些文件，需要时重新读，而不是把内容留在上下文里。

模型照抄了这两段标题时去掉，以程序附的为准。

### 2.3 较早几轮附带的东西整批去掉（`ContextManager.TrimEarlierRuns`）

每轮开始时（`AgentLoop.Run.ExecuteAsync` 第一步之前）调用一次：去掉较早几轮员工消息上的 `TurnContext`
和回答上的 `Reasoning`。工具调用、结果、回答正文都不动。思考内容只有带工具调用的回答会回传（`OpenAiSerializer`），
这些回答留一个占位 `…`（`TrimmedReasoning`）：要是全清掉，这一轮模型第一次带着思考回答后，第二步会给它们补上
空的 `reasoning_content` 字段，和第一步发出去的前缀对不上，缓存又断一次。

改动已经发过的消息，会让模型服务商的提示词缓存从那里开始失效（Anthropic 的 `clear_at_least` 就是为了让
「清掉的量值得这次缓存失效」）。所以不是每轮都收，而是**每 8 句话整批收一次**（`TrimEveryTurns`）：
第 1～8 句不收，第 9 句起收前 8 句，第 17 句起收前 16 句。两批之间「系统提示词 + 历史」的前缀每一轮一字不差
（`HeadlessTests.SecondTurnStartsWithExactlyWhatTheFirstTurnSent` 守着第二轮）。
收的是副本（原地替换列表元素），对话记录里照样完整。旧工具输出不在这里收，交给 `PrepareAsync` 原有的分批裁剪。

### 2.4 让员工看到花了多少、提醒换新对话（`ContextUsageReport.LastRun` / `SuggestNewTask`）

每次回答结束，宿主（`AgentHost.RecordContextUsage`）把这次回答的 `AgentRunResult.Usage`、`Steps` 记成 `RunCost`
（调了几次模型、一共发了多少、其中缓存命中多少、模型写了多少），放进「会话信息」的用量记录；这次回答里自动整理过的，
`Compactions` 加一（接着上一份记录数，员工手动整理不算）。

- 「会话信息」→「对话记忆」下面显示：上次回答调了几次模型、一共发了多少、AI 写了多少、多少命中缓存。
- `SuggestNewTask`：自动整理过 2 次，或者上次回答就发了 100 万以上时为真。办事对话在输入框上方提醒一句
  「不相干的事换个新对话」，带「新建任务」按钮（`components/LongChatHint.vue`）。只提醒不拦，点掉以后这个对话本次打开期间不再提醒。

### 2.5 运行中显示已用多少、后台找出最费的对话

- 员工端：AI 做事时，回答下方显示「这一轮已用约多少万 token（调了几次模型）」，按员工最后一句话之后每条回答带的用量相加
  （`MessageList.vue` 的 `runUsage`；派出去的专家不算在里面）。
- 服务端：网关每次记用量时，带会话 id 的调用按「天 + 电脑 + 对话」再累加一笔（`UsageConversationDaily`，只有数字，不存内容，
  不参与配额）。后台首页「最费 token 的对话」按它排：调了几次模型、平均每次发多少、缓存命中。
- 后台首页：「后台整理」场景没配模型、而压缩 / 复盘 / 整理记忆这些调用有用量时，提醒 IT 去「模型路由」配一个便宜的模型。
- 单次任务的 token 上限（默认 200 万）没有调低：它只是防失控的兜底，调低了大任务会做到一半停下；IT 可以在安全中心自己调。

### 2.6 额度按缓存折算、模型缓存标记（服务端）

- 额度设置 `quota.cached_discount`（默认关）：打开后 `usage_store.used_today` / `device_stats` / `all_stats` 用
  `counted()` 计：输入里命中缓存的部分按一成（`CACHED_WEIGHT`，和员工端 `TokenUsage.CachedWeight` 同值）。
  `usage_daily` 新增 `cached_tokens` 列记缓存命中；按场景的明细、按模型 / 用途 / 对话的统计照旧是原始用量。
- 模型设置 `prompt_cache`：`auto` 不动（默认）；`mark` 时 `model_router.mark_prompt_cache` 给系统提示和最后一条消息
  加 `cache_control: {"type": "ephemeral"}`（字符串正文换成一段 text，分段正文标在最后一段文字上），不改原始请求。

### 2.7 工具结果太长（已有，没改）

工具结果超过 8000 字时完整内容存成文件，交给模型的是开头、结尾和路径，要看中间再分段读（`ToolOutputSpill`）；
`read_file` 本身最多 1.2 万字（`ToolResult.DefaultMaxChars`）。

## 3. 不会影响任务完成的几层保护

- 最近 4 条工具结果、最近约 25% 预算的消息保留原文；员工说「继续」时接得上。
- 被裁掉的工具输出留着开头和「需要时请重新读取」，工具调用连同参数都在，模型知道读过什么。
- 员工原话原样保留，不靠摘要转述；任务计划没做完时原样附在摘要后面（已有）。
- 当前这句话的参考资料照常附上（按这句话重新挑的）。
- IT 把「自动」档填 0、上限填 0，就完全回到原来按模型长度算的做法。

## 4. 参考

- Anthropic：[Context editing](https://platform.claude.com/docs/en/build-with-claude/context-editing)
  （清旧工具结果默认超过 10 万开始、保留最近 3 次，`clear_at_least` 与缓存）、
  [Compaction](https://platform.claude.com/docs/en/build-with-claude/compaction-threshold)（默认 15 万、最低 5 万）、
  [Effective context engineering](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)
  （压缩后保留最近用到的文件、旧工具结果清除是最安全的压缩、结构化笔记）。
- OpenAI Codex（开源）：`model_auto_compact_token_limit` 与 90% 上下文取小；压缩后保留最近的用户消息原文
  （`COMPACT_USER_MESSAGE_MAX_TOKENS = 20_000`）。

## 5. 测试

`client/tests/Flyknit.Core.Tests/ContextCompactLineTests.cs`：压缩线怎么算、1M 模型按压缩线压缩、
整批收的边界和缓存前缀不变、AgentLoop 发出的历史、员工原话和文件跨两次压缩保留与上限。
