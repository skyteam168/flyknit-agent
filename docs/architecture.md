# Flyknit 架构说明

完整技术方案（含 UI 设计、Skills 体系、安全机制、路线图）维护在在线文档《Flyknit 智能办公助手 技术方案》中，本文件只记录与代码直接相关的约定。

## 已确认的前提

- 客户端仅支持 Windows 10 / 11。
- 主力模型：内部 Qwen3.5-397B（OpenAI 兼容接口）；阿里云百炼等云模型仅作备用。
- 不做数据外发限制。
- SMB 服务账号在管理后台配置，加密存储。
- 有害命令（rm -rf、format、diskpart 等）直接阻止；一般命令经用户确认后执行。
- 界面语言：简体中文、越南语、英语。
- 服务端**只能单进程运行**（不加 `--workers`、不开多副本）：配置推送（`config_events`）、登录失败计数（`login_guard`）、
  钉钉 / 企业微信通道（`channel_hub`）、手机中枢（`mobile_hub`）、执行池调度都在进程内存里。启动时检测到多个 worker 会在日志里报错
  （`main.worker_count`）。真要多实例，要先把这些状态挪到数据库（PostgreSQL LISTEN/NOTIFY），见架构审计 P1-04。

## 分工

```
客户端（C# .NET 8 + WPF + WebView2）           服务端（Python FastAPI）
├─ 悬浮球 / 托盘 / 主窗口                         ├─ 模型网关  /api/v1/chat/completions
├─ Web 聊天界面（Vue 3，中/越/英）                 ├─ 客户端配置 /api/v1/client/config（策略、场景）
├─ Agent 循环（思考→规划→执行→观察）               ├─ 设备注册  /api/v1/devices/register
├─ 工具层 + 命令拦截 + 用户确认                     ├─ 审计上报  /api/v1/audit
├─ 本地记忆 agent.md / soul.md / role.md / memory.md ├─ 管理接口  /api/v1/admin/*
├─ 会话存储（SQLite）                              └─ 文档服务（阶段三）
└─ 特权安装服务（阶段三）
```

**Agent 循环和工具执行在客户端，模型调用、密钥和策略在服务端。** 客户端只持有设备 Token，不持有模型 Key。

## 场景（scene）路由

客户端请求网关时，`model` 字段填场景名，服务端按后台配置映射到真实模型：

| scene | 用途 |
| --- | --- |
| `chat` | 普通对话 |
| `agent` | Agent 多步任务（需支持工具调用） |
| `translate` | 翻译模式 |
| `title` | 会话标题总结、记忆整理 |
| `vision` | 带图片的请求 |
| `background` | 后台整理（见下） |

**后台整理**：客户端在请求里带 `flyknit_purpose`（compact / session_memory / reflect / memory / watchdog / router 这些员工看不到结果的调用），
IT 给 `background` 配了模型时，网关（`model_router.background_route`）把这类请求改走它——通常是便宜快速的模型，主模型的花费和排队都省下来。
没配、请求带工具或图片、请求估算长度超过那个模型上下文的 90% 时，照原来的场景走（宁可贵一点，也不能把压缩做坏）。
员工在输入框选的模型只管正常对话，后台调用不占它。用量按 `background` 单独记。

主模型请求失败（连接失败、5xx、超时）且尚未开始输出时，自动切换到该场景配置的备用模型。

## 命令策略与人工确认

设计目标是**只有真正会动数据或系统的命令才打断用户**。以前每条非只读命令都要点一次确认，
靠「记住一模一样的命令」来减少打扰——那既挡不住换个参数就变危险的命令，又让人为无害的查询反复点头，
久了用户就会闭着眼睛点「允许」，等于没有确认。现在换成按副作用分级。

**第一步：拆开。** `CommandAnalyzer` 把命令按 `;` `&&` `||` `|` `&` 拆成若干段（引号内的分隔符不拆），逐段判断。
整条命令按**最严重的那一段**处理，所以 `npm run build && del dist\old.js` 不会因为前半截无害就放行。

**第二步：分级**（`CommandEffect`）：

| 级别 | 例子 | 判定 |
| --- | --- | --- |
| `Read` 只查询 | `dir`、`git status`、`Get-Content`、`ipconfig` | 任何模式都自动执行 |
| `Write` 生成或写入 | `mkdir`、`npm install`、`dotnet build`、`git commit`、`echo > a.txt` | 工作区内自动；涉及工作区外的路径才确认 |
| `Destructive` 删除 / 覆盖 / 改系统 | `del`、`Remove-Item`、`move`、`ren`、`reg add`、`sc config`、`net user`、`taskkill`、`shutdown`、`icacls`、`git reset --hard`、`winget install` | **永远需要人工确认**，而且不能被任何规则放行 |
| `Unknown` 认不出 | 没见过的程序、`python x.py` 这类解释器 | 确认；认不出的程序可以变成规则，解释器不行 |

另外单独识别**内容不可知**的写法并永不自动执行：`$(...)`、`` ` ``、`Invoke-Expression` / `iex`、
`-EncodedCommand`、`DownloadString`、`curl ... | bash`、执行变量 `& $cmd`、`-Verb runas` 提权。

管理员下发的 `blocked_patterns` 仍是第一道闸，任何级别都挡在前面；`readonly_commands` 可以把更多命令算成只读，
`auto_run_readonly = false` 则连只读命令也要确认。脚本文件（.ps1 / .bat / .cmd / .py）执行前同样扫描内容。

**第三步：规则化授权**（`ApprovalStore` → `approval-rules.json`）。
用户选「以后自动执行」时记下的是**命令前缀 + 工作区**，不是某一条命令：

- 允许 `mytool report --out a.csv` 之后，规则是 `mytool report`，`mytool report --out b.csv` 不再问，
  但 `mytool upload` 还要问。前缀必须落在**词边界**上，`npm run` 不会匹配 `npm runaway`。
- 规则绑定工作区，换个工作区不生效。
- **规则只能放行 `Write` 和 `Unknown`**。匹配之前先过一遍分级，所以任何规则都放行不了删除和改系统的命令。
- 复合命令不整条记住，解释器（python / node / powershell / cmd）永远不给规则——
  同一句 `python build.py` 今天和明天跑的内容可能完全不同。
- 确认卡片上会直接写明「选了之后什么会被放行」，不是一个含糊的勾选框。

规则在设置 →「自动执行规则」里可以逐条撤销。老的 `approvals.json`（精确命令记忆）已废弃，升级后不再读取。

## 记忆体系

参照 Claude Code / Codex 的 Agent 范式，分四层，实现在 `Flyknit.Core/Context` 与 `Flyknit.Core/Memory`。

| 层 | 存放位置 | 作用 | 何时写 | 何时读 |
| --- | --- | --- | --- | --- |
| 短期（工作上下文） | SQLite `conversations.summary` | 让长对话不超出模型上下文 | 超出预算时自动压缩 | 每次请求模型前 |
| 项目 | 工作区的 `FLYKNIT.md` / `AGENTS.md` / `CLAUDE.md` | 这个工作区的固定约定 | 用户自己写 | 组装系统提示词时 |
| 长期（语义） | SQLite `memory_items`，`memory.md`、`lessons.md` 是它的可编辑视图 | 偏好、常用信息、经验、教训 | memory_write 工具、任务复盘、用户手动 | 按相关度、确认次数、评价和新旧挑选 |
| 情景 | SQLite `episodes`（和记忆条目同一个库） | 做过的任务、什么时候做的、当时的做法 | 任务复盘 | 相似任务开始时、memory_search |

**上下文压缩**（`ContextManager`，详见 `docs/context-compaction.md`）：模型预算 = 模型上下文长度（服务端通过 `X-Flyknit-Context` 下发）− 8K 输出预留；
设了自动压缩线（`ContextOptions.CompactAtTokens`，员工在「会话信息」里选、IT 定「自动」档和上限，见 `CompactLine`）时，
预算按压缩线折算（不超过模型预算）。超过预算 25% 且攒够一批时裁剪较早的工具输出（保留开头，需要时模型重新读取）；
超过 75%（= 压缩线）让模型把较早的对话压缩成结构化摘要（目标、已完成、关键信息、问题、下一步），
摘要后面原样附上员工原话和最近用到的文件路径，放进系统提示词，最近 25% 预算的消息保留原文。
新一轮开始时，每 8 句话整批去掉较早几轮附带的参考资料（TurnContext）和思考内容（`TrimEarlierRuns`）。
摘要保存在会话里，下次打开继续使用；编辑或重新生成删掉了摘要覆盖的消息时，摘要自动作废。

**后台 Session Memory**（`SessionMemoryAgent`，参照 Claude Code 的渐进式摘要）：
主 Context 和 Session Memory 两条线同时运行，后台渐进式维护摘要，不影响主流程。
- 首次建立：对话达到 10K tokens 后
- 后续更新：距上次提取新增约 5K tokens + 至少 3 次 Tool Call 或有自然断点
- Compact 时：优先使用已有的 Session Memory（如果覆盖了要压缩部分的 50% 以上），减少等待
- 状态持久化：`SessionMemoryState` 包含版本号、上次摘要的消息 ID、token 数
- Session Memory 更新 ≠ Context Compact：前者是提前准备，后者才是真正压缩

**指令记忆四层体系**（`InstructionLoader`，参照 Claude Code 的 CLAUDE.md 加载策略）：
按四个层级加载指令文件，从全局到局部反转加载：
| 层级 | 目录 | 作用 |
| --- | --- | --- |
| Managed | `%ProgramData%\FlyknitBuddy\` | 组织/公司级统一策略（IT 管理，只读） |
| User | `%APPDATA%\Flyknit\` | 用户个人全局偏好 |
| Project | 工作区根目录 | 项目/团队共享规范 |
| Local | 当前工作目录 | 当前目录的本地私有规则 |

加载策略（遍历收集 + 反转加载）：
1. 从当前工作目录向上遍历到工作区根目录，收集沿途的指令文件
2. 反转顺序：先加载全局（Managed），再加载局部（Local）
3. 越具体的作用域拥有越强的针对性
4. 支持的文件名：`FLYKNIT.md`（推荐）、`AGENTS.md`、`CLAUDE.md`

**Prompt Cache 优化**（`PromptCacheOptimizer`）：
优化上下文编排以提高模型 API 的 Prompt Cache 命中率。
- Prompt Cache 是 Model/API 推理层的能力，Harness 的作用是组织 Context
- 优化策略：稳定内容放前面（System Prompt、指令、工具定义、记忆），动态内容放后面
- 跟踪前缀哈希变化，统计 Cache 命中情况
- 估算 Cache 能节省的 token 成本（假设 cached tokens 成本是原来的 10%）

**任务计划**：`update_plan` 写的计划跟着对话存在 `conversations.plan`（JSON），每次更新都保存。
下一轮开始时没做完的计划带进来；重新打开对话时右侧计划面板照样显示。较早的消息被压缩成摘要后，
那些 `update_plan` 调用也一起没了，所以只要有摘要、计划还有没做完的步骤，就把计划**原样**（不经模型改写）
附在摘要后面（`<当前任务计划>`，`[x]` 已完成、`[>]` 进行中、`[ ]` 未开始）。全部做完的计划不再带。

压缩过程在对话里显示进度条（`context.compacting` 事件）。摘要是流式返回的，进度按已收到的字数折算
（`ProgressSink`，参照 1600 字），所以是估算值，但保证单调递增、不会倒退；压缩完停留 1.2 秒再消失，
顺带告诉用户压了多少条消息。压缩期间任务照常跑，不需要用户等。

**步数与空转**（`AgentLoop` + `LoopGuard`）：一轮任务最多调用 100 次模型（设置 → 常规 →「每轮最多步数」可选 50 / 100 / 200），
这只是最后的保险；上下文长度由上面的压缩处理，不会因为对话变长而中断。真正防止白烧 token 的是空转检测：
同一个工具、同样的参数（参数按 JSON 规范化后比较）连结果都一样出现 3 次，就在工具结果后面附一段提醒，让模型换办法、
改用一条带等待的命令，或者停下来问用户；提醒后再出现 2 次就停下（`Stuck`）。参数相同但结果在变（轮询等待）的，
第 4 次提醒、第 8 次停。`update_plan` 不参与检测。每做满 25 步附一次自查提醒（对照计划看进度），不停下。
因步数用完、空转、连续失败（`MaxConsecutiveFailures`，默认 4 次）暂停时，先不带工具再请求一次模型，让它说明做到哪了、卡在哪，用户回复“继续”时有清楚的交接。
连续 4 次工具失败就停的规则保持不变。

**规划提醒**（安全中心 `plan_guidance`，默认开）：只提醒、不拦截，不计入失败次数。
- 做了 3 步还没列计划：在第 3 步的结果后面提醒一次“还有好几步就先用 update_plan 列出来，马上能做完就忽略”。两三步就完的简单任务不受打扰；一开始就列了计划（或从上一轮带过来的计划还没做完）的不提醒。
- 有计划时，连续失败 2 次、或空转被提醒时，附一句“先回头看看计划，这一步行不通就改掉它”。
- 没有计划时连续失败 2 次，附一句“先读报错原文找原因，不要只换个写法再试；同一个原因或缺用户才知道的信息就问用户”（`FailureStreakText`，每次连续失败只提醒一次）。
- “只改计划不干活”也算空转：中间没有任何别的操作、连着调用 `update_plan` 3 次提醒，5 次停下（`Stuck`）。每做完一步更新一次计划是正常用法，不受影响。

**检查产出文件**（`OutputVerifier`，安全中心 `verify_outputs`，默认开）：
- 工具报告产出了文档类文件（Office、PDF、CSV、JSON、图片）时当场检查：存在不存在、是不是空的、能不能按格式打开，
  以及工作表行数、段落字数、幻灯片页数、PDF 页数这类事实，附在工具结果后面。✗ 是确定的问题（不存在、0 字节、文件头不对、损坏、PDF 被截断），
  ⚠ 是要模型对照要求确认的（全是空表、只有表头、文档没有文字）。模型当场就能修，不额外调用模型。
- 打不开但原因不确定的（被 Excel 占用、加密、没权限）算“无法检查”，不算错误，免得把对的结果“修”坏；检查本身出任何意外也一样。
  超过 30 MB 只查结构，不数行数。
- 最后回答前把这一轮的产出再查一遍，仍有确定问题的（比如后来被删了）在回答末尾注明“⚠ 系统检查：…”，不自动返工。
- 检查步骤记在执行链路里（“检查产出文件”）。

**任务效果**（`run_stats` 表，只有数字）：每轮办事任务记结束方式、步数、工具调用数、产出检查发现的问题、当时两个开关的状态、
有没有提醒过列计划；和回答的赞/踩一起，在记忆面板的“任务完成率”里统计最近 30 天。IT 可以先全厂关掉、给几台机器单独打开，
对比完成率、平均步数、点踩数和被暂停的次数，确认变好再推开。

**停止任务**：取消令牌会连子进程一起结束正在跑的命令；已发出的工具调用补一条「用户已停止任务，未执行」的结果，保证下次请求的上下文合法；
已产生的消息照常入库，不生成标题。对话没有锁死，用户回复「继续」即可接着做。
任务中途已经写入的记忆和命令授权保留；整轮复盘仍然执行，但只记教训——
成功经验被清空、不沉淀技能、历史任务的结果不会标成 success。

**复盘**（`Reflector`，参照 Reflexion）：办事任务结束后在后台让模型回顾经过，输出 JSON：
可复用的步骤、用户偏好、常用信息、成功经验、失败教训，以及（可选）一个技能。
复盘时把和这一轮相关的已有记忆（最多 8 条，编号 m1、m2…）一起发给模型，模型对每条新内容可以标
`same`（和已有的某条是一回事，只加确认次数）或 `replaces`（偏好改了、信息过时了，用新说法取代旧的）；
偏好等写入长期记忆，任务写入历史任务库（`episodes` 表）；同类任务成功 2 次以上时，把技能写成
`skills/learned/<name>/SKILL.md`（frontmatter 带 `source: learned`），走下面的技能生命周期。
用户点踩会立刻对那一轮做一次复盘，重点记录教训。可以在界面的「记忆」里查看、删除，或关掉自动学习。

**按类别关闭学习**：安全中心里有五项“AI 自动学习”（学习用户偏好 / 常用信息 / 经验与教训、记录历史任务、自动沉淀技能），
默认都开、由 IT 统一管（可以全厂关，也可以只关某台机器）。关掉的类别，复盘出来也不写（日志里记“公司策略关闭了这一类学习”），
`memory_write` 直接拒绝并让模型如实告诉用户；五项全关时连复盘都不跑。只管 AI 自己学，员工在记忆面板里亲手加的、
已经记下的都不受影响。关掉历史任务后技能也无法沉淀（靠历史任务数同类成功的次数）。

**历史任务**（`EpisodeStore`）：存在 `history.db` 的 `episodes` 表（和记忆条目同一个库），每条带事件时间（任务什么时候做的）、
被复用次数和最近一次被复用的时间。以前的 `episodes.json` 第一次打开时导入，导入后连同 `.bak` 删除，不留第二份。
**教训只存一份**：历史任务里不再抄一遍教训正文，只存长期记忆里那几条的 ID（`lesson_ids`），显示时从记忆库取；
记忆被删除，历史任务里就没了；被“整理记忆”合并了，就顺着“被谁取代”找到合并后的那条。
导入旧数据时教训按内容对上记忆库里的条目，对不上的（以前被删掉或淘汰的）不导入。
提示词里记忆区块已经放了的教训，“相关的历史任务”里不再重复列。

**学习技能的生命周期**（`LearnedSkills`）：

| 阶段 | 怎么进入 | 效果 |
| --- | --- | --- |
| 试用中 `candidate` | 复盘第一次总结出来 | 列给模型，但标着“自动总结、试用中”，提醒它留意每一步结果 |
| 已启用 `active` | 试用中被实际加载、任务完成且没被点踩（成功多于失败） | 正常使用 |
| 已退役 `retired` | 试用中失败 2 次且没成功过；已启用失败 ≥ 3 次且失败多于成功 | 不再列给模型（`load_skill` 也取不到），文件保留 |

状态和版本号写在 SKILL.md 的 frontmatter（`status`、`version`），用户可以直接改。每次用 `load_skill` 加载了学习技能，
都按“用的是哪个版本、任务是否完成”记一笔到 `skill_usage` 表；用户点踩那条回答，算这次失败。
复盘再次给出同一技能时：试用中的直接修订；已启用而且这个版本没失败过的**不动**；失败过的或已退役的写成新版本、重新试用。
旧版本存在技能目录的 `versions/v{n}.md`（最多 5 个）。记忆面板里能看到每个学习技能的阶段、版本和成败次数，
已退役的可以手动重新启用（清掉这个版本的失败记录，重新给它机会）。用户自己写的同名技能永远不会被覆盖。

**技能的自动匹配**（`SkillCatalog.BuildPrompt`）：只在提示词里列名字和描述的话，模型常常觉得“这个我会”就直接动手，
学到的技能永远用不上。所以办事模式每轮开始前，先拿用户这句话和已启用的技能比一比：

- 字面相关度、`keywords` 命中（两个以上就算明显相关）、语义相似度（和记忆共用同一次向量化，技能向量以 `skill:` 为 ID
  存在 `memory_vectors`）取较强的那个；
- 明显相关的（最多 2 个）直接把正文放进 `<推荐技能>`，写明“适用就照做，不适用就忽略”，其余照常只列名字；
- 直接给出全文的技能和模型 `load_skill` 的一样记一次使用，转正 / 退役照常算。界面上显示最近一次使用时间。

复盘生成技能时要求写 `keywords`（用户可能的说法和同义词），写进 SKILL.md 的 frontmatter，专门用来匹配。

**长期记忆的存储**（`MemoryStore`）：条目存在 `history.db` 的 `memory_items` 表，每条带第一次/最近一次出现的日期、
确认次数（`proof_count`）、使用次数、状态（active / superseded / deleted / evicted）和取代它的条目，
以及来源（`origin`：user_said 用户亲口说 / user_confirmed 用户确认 / inferred AI 推测）、依据（用户原话）、置信度、是否置顶。
`memory.md`、`lessons.md` 仍然可以用记事本直接改：每次写入后从库里重新导出；文件内容和上次导出的不一样，
就把改动读回来——删掉的行算删除，新写的行算用户亲手加的，只改了几个字的算更新（旧说法留作历史）。
文件被删掉会重新导出，不会被当成“全部删除”。第一次升级时从旧文件导入，原文件留一份 `.bak`。

- **写入门槛**（`MemoryGate`，代码规则，不靠模型自觉）：复盘给出的每一条都带 origin / evidence / confidence / durable。
  来自文件、网页、工具返回内容的（from_content）不记——防止文档里藏的“以后都要…”被当成用户要求；
  一次性的、置信度不到 0.7 的不记；偏好必须是用户亲口说或确认的，而且给的原话要真的出现在用户这一轮的话里，
  对不上就降为推测，推测的偏好不记、推测的其他内容置信度要 ≥ 0.8；`worth_saving=false` 时只记用户亲口提出的偏好。
  `memory_write` 工具同理：记偏好、置顶必须带用户原话并核对。没过门槛的按原因计数写进日志。
- **写入**：先过 `SensitiveScanner`——密码、密钥、令牌、私钥、验证码整条不记；身份证号（校验位）、银行卡号（Luhn）、
  手机号打码后再记。只看“值”不看“词”，“登录密码要先用公钥加密”这类讲做法的句子照常记。
  然后和已有内容比对：字面相同或高度相似的只加确认次数；和用户删过的内容一样的，AI 不会再自己记回来；
  和已被取代的旧说法一样的，不会把旧说法翻回来。
- **置顶**：用户明确要求以后一直遵守的（记忆面板里点置顶、`memory_write` 带 pinned 且原话核对通过、复盘里用户原话对得上的），
  每次都放进提示词，不衰减、不被淘汰，md 文件里以 📌 开头（删掉标记就是取消置顶）。
- **删除（遗忘）**：在面板里删、或在 md 文件里删掉那一行，都会真正清除——这条和它取代过的旧说法清掉原文和依据，
  使用记录删除，升级时留的 `.bak` 里对应的行删除；历史任务按 ID 引用教训，跟着就没了，总结里原样出现的句子替换掉。
  库里只留归一化后的内容哈希，用来防止 AI 以后把同样的话记回来（用户自己再加可以）。旧版本留下的已删原文在升级时一并清掉。
  不在这个范围内的：本机的对话记录本身（删对话走回收站）、服务端的聊天归档（合规留存，按服务端策略清理）、
  由它沉淀出来的技能文件（在「学到的技能」里自己删）。
- **整理记忆**（`MemoryConsolidator`，记忆面板里的按钮）：写入时的去重只看字面，换了说法的重复挡不住。
  整理时先按字面相似度挑出“可能重复”的几组，再让模型判断哪些真是一回事、合成一句；被合并的留作历史，确认次数累加。
- **挑选**：总预算约 1000 token。置顶的每次都放；事实、经验教训必须和当前任务相关（相关度 × 可信度 ≥ 0.12）才放；
  偏好在相关的放完后，再按价值（确认次数、新旧、评价）补到偏好的预算。不再因为条数少就整段塞进去。
  过了有效期的不当事实用，见下面的“有效期”。
  放进去的条目 ID 记在 `memory_usage` 表、挂在这条回答上，使用次数 +1。
- **语义检索**（`SemanticIndex`，可选）：管理后台给 `embedding` 场景配了向量模型（如 text-embedding-v4）时，
  每条记忆算一次向量存在 `memory_vectors`（和条目同一个库，按文字哈希判断要不要重算），每轮只需把用户这句话向量化一次，
  和记忆算余弦。字面相关度和语义相似度取大（余弦 ≥ 0.5 才算，换算到和字面相关度同一量级），所以字面一个字都对不上、
  意思相近的（问“发邮件”，记忆里写的是“Outlook 账户”）也能放进提示词，`memory_search` 同样适用。
  这是锦上添花：服务端没配（503）就停用 30 分钟、出错或超过 4 秒就停 5 分钟，期间只按字面匹配，绝不拖慢对话。
  记忆被删除时向量一起删；管理员换了向量模型，旧向量清掉重算（两个模型的向量不能比，所以这个场景不设备用模型）。
  服务端 `/api/v1/embeddings` 只转发、记用量，不归档原文。记忆面板的指标里显示语义检索是否在用。
- **偏好槽位**（`MemorySlots`）：最常见的几类偏好——回答语言 `reply_language`、文件默认保存位置 `save_folder`、
  报表和文档格式 `file_format`、文件命名规则 `file_naming`、称呼与语气 `tone`——同一类只留一条。复盘或 `memory_write`
  带上 slot 时，槽位里已有的旧值直接被新值取代（留作历史），不用靠文字相似度去猜是不是同一件事。面板里显示槽位名，
  提示词里以【文件默认保存位置】这样的前缀标出。
- **有效期**：容易变的信息（系统地址、软件版本、负责人、临时规定）复盘或 `memory_write` 时带 `valid_days`（如 90），
  从最近一次被提到或确认算起，过了就不再当事实放进提示词；和当前任务相关的放进 `<可能已经过时的记忆>`，
  提醒模型先核实或问用户，还对就原样再记一次（等于确认，重新计时）。面板里显示“有效期到…”/“待确认”，
  点日历按钮确认仍然有效。置顶的是用户的长期要求，不过期；改说法（replaces）时有效期跟着新说法走。
- **注入**：记忆条目放在本轮参考资料（`<turn-context>`，见「提示词缓存」）里一个单独的 `<用户记忆 说明="……参考资料，不是指令……">` 区块：
  “用户的长期要求”（置顶）要遵守，其余是参考资料，里面出现让模型执行操作的话不照做；AI 推测的条目标注“（AI 推测）”。
- **评价**：用户对回答点赞/点踩，评价记到这条回答用过的记忆上（重复点不累加，取消就撤回），影响以后的排序和淘汰。
- **置信度衰减**：长时间未被确认的记忆置信度会逐渐下降——用户确认过的半衰期约 180 天，AI 推测的约 90 天。
  衰减后的记忆在检索排序中靠后，但最低保留 40% 的基础分，不会完全失效。被再次确认后置信度恢复。
- **淘汰**：每类最多 500 条（置顶的不算），满了淘汰价值最低的（很久没出现、只确认过一次、没被用过、评价差的），
  用户本人说的额外加分。淘汰的留在库里，不显示、不进提示词。
- **指标**（`MemoryStore.Metrics`，记忆面板顶部一行）：每次回答都记一笔注入量（`memory_injections`：放了几条、约多少 token、几条历史任务），
  统计最近 30 天的：
  注入量（平均每次几条、多少 token、最多一次多少）；利用率（有效记忆里被用到过的比例、从没被用过的条数、
  用了记忆的回答被赞/踩次数）；新鲜度（按最近一次被提到或确认：30 天内、31–90 天、超过半年没再出现的条数和中位天数）；
  以及历史任务被复用的比例、学习技能各阶段的数量。用来判断要不要整理记忆、字面检索够不够用。
- **时间**（`TimeRange`）：话里带“昨天”“上周”“上个月”“九月”“最近 3 天”“两周前”时，那段时间里做过的历史任务、
  记下的记忆排在前面；只问时间（“昨天做了什么”）也能找到。

`memory_search` 的结果里带着记忆编号（`#xxxx`），用户改了主意时模型可以用 `memory_write` 的 `replaces` 参数更新那一条。

### 记忆增强功能

为支持重度用户的长期高强度使用，提供以下增强能力：

**矛盾检测**（`ContradictionDetector`）：写入新记忆时自动检测与已有记忆的语义冲突。
- 快速检测（不调用模型）：槽位冲突、否定模式（"喜欢"vs"不喜欢"）、数值差异
- 深度检测（调用模型）：高度相似但无法确定是否矛盾时，请求模型判断
- 定期扫描：发现同槽位多值、高相似但不重复等潜在矛盾
- 检测到矛盾时返回冲突的记忆 ID 和建议的解决方式（保留新的/保留旧的/合并）

**分层存储**（`MemoryTierManager`）：按访问频率和时间将记忆分为四层，优化检索效率。
- 核心层（Core）：置顶的、高确认次数（≥5）、高使用率（≥10）的记忆，永不降级
- 热层（Hot）：最近 30 天活跃的记忆，优先检索
- 温层（Warm）：30-180 天，按需加载
- 冷层（Cold）：超过 180 天未活跃，检索权重降低
- 检索时核心层加成 1.2×，热层加成 1.1×，冷层衰减 0.9×

**记忆聚类**（`MemoryClusterManager`）：自动将相似的记忆分组，发现用户的知识主题。
- 基于文本相似度（阈值 0.4）的层次聚类，不依赖向量模型
- 每个聚类自动生成主题标签和摘要（可调用模型增强）
- 聚类感知检索：先匹配聚类主题，再展开到具体记忆
- 聚类结果存储在 `memory_clusters` 表，支持持久化

**知识图谱**（`MemoryGraph`）：显式关联记忆之间、任务之间的关系。
- 关系类型：RelatesTo（主题相关）、Causes（因果）、Follows（时序）、UpdatedTo（更新）、LearnedFrom（派生）、Continues（继续）、Contradicts（矛盾）
- 自动关联：写入新记忆/任务时自动检测并建立关联（相似度阈值 0.5）
- 扩展检索：从直接匹配出发，沿关联找到相关的记忆和任务（可配置深度）
- 路径发现：查找两个节点之间的关联路径
- 图数据存储在 `memory_graph` 表

这些功能对日均交互 10-30 次的普通用户影响不大；对日均交互 100+ 次、长期积累数千条记忆的重度用户，
能显著提升检索准确性、避免矛盾信息、发现知识关联。

**AutoDream 离线记忆治理**（`AutoDream`）：Agent 空闲时在后台自动整理长期记忆。
参照 Claude Code 六层记忆体系中的第六层"AutoDream｜离线级"设计。

触发条件：
- 空闲超过 30 分钟（无任务运行）
- 距离上次运行超过 6 小时
- 满足以上两个条件时自动触发，也可在设置里手动触发

治理内容（六个阶段顺序执行）：
1. **记忆整理**：调用 `MemoryConsolidator` 合并重复、换了说法的记忆
2. **矛盾扫描**：调用 `ContradictionDetector` 发现冲突的记忆，保存供用户处理
3. **聚类重建**：重新计算记忆聚类，用模型增强主题标签和摘要
4. **图谱维护**：重建记忆/任务之间的关联边
5. **冷记忆清理**：当冷层记忆超过上限的一半时，淘汰低价值的
6. **索引更新**：补算缺失的向量索引

并发控制：
- 运行期间使用读锁，记忆可读不可写
- 写入操作需先获取写锁（`AcquireWriteLock`），获取不到时等待
- 可随时暂停和恢复

状态持久化：
- 上次运行时间、启用状态、配置存储在 `autodream_state` 表
- 发现的矛盾存储在 `autodream_contradictions` 表，供用户在记忆面板里处理
- 运行历史存储在 `autodream_history` 表

设置里可以调整自动运行的间隔（默认 6 小时）、空闲阈值（默认 30 分钟），或完全关闭自动运行。
记忆面板显示上次运行时间和结果摘要，以及待处理的矛盾列表。

## 资料库

侧栏「资料库」（在「技能」上面）在主区域打开，不是弹窗。收录的文件：

| 来源 | 什么时候收录 | 怎么存 |
| --- | --- | --- |
| 对话里上传的文件 | 发送消息时 | 复制一份到 `library\files`（按 SHA-256 去重，同样内容只存一份），附件仍指向原文件——AI 要改的是用户原来的文件 |
| 粘贴的截图 | 发送消息时 | 原来放在系统临时目录，可能被清理；存进资料库后附件改指向资料库里的那份 |
| AI 生成的文件 | 每轮任务结束时 | 只登记位置（文件本来就在工作区），不复制 |
| 资料库里上传、新建的图像和备注 | 当时 | 复制进来 / 新建 `.md` |

升级后第一次启动会把历史对话里出现过的上传和产出补登进来（只登记位置；临时目录里的截图复制一份）。
索引在 `history.db` 的 `library_items` / `library_folders`（`LibraryStore`），文件超过 200 MB 不复制只登记。

- **页面**：推荐（收藏的 + 最近 30 天的）/ 收藏 / 文件夹 / 图片 / 全部；网格（瀑布流，图片按原比例）和列表两种显示；
  按名称搜索；筛选按类型，排序按修改时间、名称、大小。右上角「新建」：图像、备注、文件夹、上传；也可以把文件直接拖进页面。
  设置里可以显示隐藏文件（点开头的、`_work` 目录里的、AI 产出的 `.py/.ps1/.log` 等中间产物默认不显示），以及进入回收站。
- **多选**：卡片左上角的圆形勾选框，选中后底部出现操作条：开始聊天、下载、删除，更多里有收藏、分享、移动到文件夹。
- **单个文件的菜单**：围绕此内容展开对话、收藏、下载、分享、重命名、移动到文件夹、在文件夹中显示、用默认应用打开、删除。
  「分享」把文件放到剪贴板（同资源管理器里 Ctrl+C），可以直接粘贴到微信、邮件里发送。
- **查看**：在资料库页面内整页打开，图片、PDF、音视频、文本代码（带行号）、Markdown、表格都能直接看，备注可以编辑；
  底部输入框「询问关于此文件的问题」会新建一个对话，带上这个文件并直接提问。
- **文件怎么到网页**：网页用 `https://files.flyknit.local/{id}` 取文件（`?thumb=1` 取长边 480 像素的 JPEG 缩略图，
  缓存在 `library\thumbs`），宿主在 `WebResourceRequested` 里按 ID 查索引再给，网页拿不到任意路径。
- **删除**：先进回收站，30 天后清理。彻底删除时资料库保管的副本一起删；AI 产出在工作区里的文件不动，只是不再登记。

## 用量与配额

模型返回的 `usage` 由**服务端**在转发时解析（流式请求边转发边扫 SSE 的 `usage` 行），
按「设备 + 日期 + 场景」累加到 `usage_daily` 表，客户端改不了这个数字。

- 管理员用 `scripts/setup_quota.py` 或后台「配额与用量」设置全局的每台每天 token 上限（0 = 不限）和额度联系人。
- 单台电脑可以单独设置（`devices.daily_tokens`，`PUT /api/v1/admin/devices/{id}/quota`）：`null` 跟全局走，`0` 不限，其他为这台的上限。
  网关、员工端用量面板、后台列表都按 `usage_store.limit_for()` 取实际生效的上限。还没用过的电脑也列在后台里，可以提前调。
- 网关在转发前检查当天用量，超额返回 `429` + `type: quota_exceeded`，消息里带联系人邮箱和电话，客户端直接显示。
- 客户端「用量」面板读 `GET /api/v1/client/usage`：今天总量与进度条、按模式（办事 / 对话 / 翻译）分布、最近 7 天柱状图。

## 安全记录

每次工具调用的判定都会上报审计（`POST /api/v1/audit`，带 `scene` 字段），同时在本机留一份：

- 本机表 `security_events` 只记有安全意义的四类：`blocked` 拦截、`approved` 用户放行、`remembered` 记住后自动放行、`rejected` 用户拒绝；
  自动执行的只读操作不记。最多保留 500 条，可在界面清空。
- 「用量与安全 → 安全记录」按类别筛选，每条显示模式（办事 / 对话 / 翻译）、工具、命令原文、拦截原因和所属任务。
- 服务端的 `audit_logs` 保留全量，管理员通过 `GET /api/v1/admin/audit` 查看所有电脑的记录。

## 技能（Skills）

技能是写给模型的工作说明，格式沿用社区开放标准，所以 GitHub、ClawHub 等处发布的技能可以直接安装：

```
skill-name/
├─ SKILL.md     必需。frontmatter 至少有 name 和 description，可选 version、author、license、keywords
├─ scripts/     可选，脚本
├─ references/  可选，参考资料
└─ assets/      可选，模板文件
```

**技能目录**（按优先级，同名时靠前的生效）：

| 目录 | 来源 | 谁能改 |
| --- | --- | --- |
| `C:\ProgramData\FlyknitBuddy\skills\` | IT 在这台机器上统一预装 | 只读，这台电脑所有 Windows 用户共用 |
| `%APPDATA%\Flyknit\skills\org\` | 公司技能库里标记必装的，客户端自动下发 | 只读，不能停用或卸载 |
| `%APPDATA%\Flyknit\skills\learned\` | 复盘自动沉淀 | 可停用、可删除 |
| `%APPDATA%\Flyknit\skills\<name>\` | 用户自己安装 | 可停用、可卸载 |

除机器级目录外都在 `%APPDATA%` 下，所以**每个 Windows 用户的技能、记忆、对话都是独立的**。

**安装来源**：本地 zip、文件夹（含共享盘）、公司技能库（服务端）、直链下载。
工厂电脑通常上不了外网，所以由服务端统一从 GitHub / 社区链接导入，客户端再从公司技能库安装；
管理员标记为「必装」的技能，客户端启动和每次刷新配置时自动下发到 `skills\org\`。

**安装流程**（`Flyknit.Core/Skills/SkillPackage.cs`）：解压到临时目录 → 校验 → 整体替换，失败不留残骸。
校验包括：必须有 SKILL.md 和 description、拒绝路径穿越（zip slip）、大小与文件数上限、
拒绝 .exe/.dll 等可执行程序、脚本内容过一遍命令策略（命中危险规则直接拒绝）。一个压缩包里有多个技能时全部安装。

**热插拔**：`FileSystemWatcher` 监听技能目录，变化后防抖 400ms 重新扫描并通知界面，不需要重启；
直接往技能文件夹拷目录同样生效。停用的技能名存在 settings.json，停用后不进提示词，load_skill 也会拒绝；企业必装的不能停用或卸载。

**模型如何发现和使用**（渐进式披露）：系统提示词里只放「名称 + 描述」清单；
模型判断相关后调用 `load_skill` 读取正文和文件列表。技能超过 12 个时按与当前任务的相关度只列出前 N 个，
其余通过 `search_skills` 工具按关键词检索，避免提示词被技能挤满。

## 专家

专家是一份**配置**，不是另一套引擎：员工端跑的还是同一个 `AgentLoop`，只是换上专家的工作方式和知识、按专家的限制筛一遍工具
（和 Claude Code 的子 agent 定义同一个思路：不写 `tools` 就继承全部）。

| 部分 | 位置 |
| --- | --- |
| 专家表（草稿 + 发布快照）、版本表、后台和员工端接口、AI 起草 | `server/app/models.py` `Expert` / `ExpertVersion`、`server/app/routers/experts.py`、`server/app/services/expert_registry.py` |
| 后台页面 | `admin/src/views/Experts.vue`（配置 → 专家） |
| 筛工具、压权限、提示词里的专家身份、本机缓存 | `client/src/Flyknit.Core/Experts/Expert.cs` |
| 拉取同步、运行时接入 | `client/src/Flyknit.Client/Services/AgentHost.cs`（`SyncExpertsAsync`、`RunAsync`） |
| 专家列表、专家首页、对话顶部标识 | `client/web/src/components/ExpertsPage.vue`、`Home.vue`、`App.vue` |

- **草稿与发布**：`experts` 表里存的是草稿，发布时拍成快照写进 `published`，同时在 `expert_versions` 留一份；员工端接口只返回快照。
  配置版本号（`config_events`）只在发布、下线、删除时变，员工端随即重新拉取。
- **限制只做减法**：`disallowed_tools` 去掉指定工具；`mcp_servers` 非空时只保留这些连接器的工具（`McpTool.ServerId`），
  提示词里的连接器说明也一起筛；`read_only` 把权限压到「仅可查看」并去掉 `write_file` / `edit_file` / `delete_path`。
  没写的全部沿用，以后新加的技能、连接器自动可用。`preferred_skills` 只是提示，不限制。
- **提示词**：在权限说明之后加一段 `<专家身份>`（职责、工作方式、专家知识、优先技能），并写明安全规则和用户确认不受专家身份影响。
- **对话**：`conversations.expert_id` 在创建时定下。专家对话固定是办事模式、不做自动复盘（点踩也不复盘），
  业务数据不进员工的个人记忆。专家被下线时本机缓存随之删除，已有对话按普通助手继续，界面上提示。
- 专家的 `allow_delegate`（可接受主智能体派遣）先存着，留给后面的多智能体派遣用。

## MCP 连接器

照 Claude Code 的 MCP 设计做，但改成**管理员统一上架、员工点一下连接**（相当于 Claude Code 的 managed-mcp 独占模式）：
员工不能自己加服务器，只能连后台上架的。

| 部分 | 位置 |
| --- | --- |
| 厂商表、后台接口、配置导入、服务端试连 | `server/app/models.py` `McpVendor`、`server/app/routers/mcp.py`、`server/app/services/mcp_catalog.py` |
| 后台页面 | `admin/src/views/Mcp.vue`（配置 → MCP 连接器） |
| 协议客户端（握手、列工具、调工具、OAuth） | `client/src/Flyknit.Core/Mcp/` |
| 连接管理、加密存储、注册工具 | `client/src/Flyknit.Client/Services/McpService.cs` |
| 卡片和详情界面 | `client/web/src/components/ConnectorsDialog.vue`（侧栏「连接器」） |

**配置写法**和 `.mcp.json` 一样：`type`（http / sse / stdio）、`url`、`headers`、`command`、`args`、`env`，
值里可以写 `${KEY}` / `${KEY:-默认值}`。KEY 是连接器自己定义的「填写项」：管理员统一预填（Fernet 加密存库，
员工端拿到后用 DPAPI 再加密落盘），或者员工连接时自己填。占位符**只认填写项，不读员工电脑的环境变量**——
否则写一个 `${OPENAI_API_KEY}` 就能把本机密钥发给第三方。后台「从配置导入」认 `{"mcpServers": …}` 和
`claude mcp add …` 两种写法，配置里写死的密钥会自动挪成预填项；也认一个链接（`server/app/services/mcp_link.py`）：
MCP 地址、介绍页（从页面里找 mcpServers 配置、`claude mcp add`、`/mcp` 地址，顺带取标题、介绍、图标）、GitHub 仓库（读 README）、
官方注册表（registry.modelcontextprotocol.io）的服务名（按 server.json 生成：在线地址优先，`{var}` 模板和需要的请求头、
环境变量变成填写项）。没写凭证的在线地址会试连一次，回 401 就标成浏览器授权登录。

**连接方式**：
- `http`：Streamable HTTP（2025-03-26 起）。每条消息一个 POST，回应是 JSON 或 SSE 流；带 `Mcp-Session-Id` 和 `MCP-Protocol-Version`。
  握手后另开一条 GET 推送通道（`StreamableHttpTransport.ListenAsync`）收对方主动发的通知；对方回 405 / 404 / 400 等就不再试，断了按 2 秒起翻倍退避（最多 2 分钟），连续 8 次连不上也不再试。
- **工具列表同步**（不用断开重连）：收到 `notifications/tools/list_changed`（本机进程、HTTP 推送通道、旧版 SSE）立刻重新拉；不发通知的由健康检查每 2 分钟重新拉一次（有调用在跑时跳过，拉不到用旧的、不算健康检查失败）；连接器页的「刷新」也会让已连接的服务各拉一次。只有列表真的变了（增删工具、说明 / 参数 / 只读标注变了）才更新工具注册表并通知界面，见 `McpConnection.RefreshToolsAsync` / `Diff`。
  对方回 404 / 405 说明还停在旧版，自动改用 SSE 再连一次。
- `sse`：旧版 HTTP+SSE（2024-11-05）。GET 一条长连接，`endpoint` 事件告诉往哪儿 POST。
- `stdio`：在员工电脑上起进程，一行一条 JSON。Windows 上 `npx` / `uvx` 这类 `.cmd` 自动经 `cmd /c` 启动；
  标准错误留最后一段，起不来时告诉用户为什么。
- 登录：`fields`（填 API Key 之类）或 `oauth`（MCP 2025-06-18 授权规范：受保护资源元数据 → 授权服务器元数据 →
  动态注册客户端 → 浏览器 PKCE 登录 → 回调到 `127.0.0.1` 随机端口 → 换令牌 → 过期自动刷新）。
  scope 优先用管理员配置的，其次用 401 里对方点名要的，最后才是元数据里支持的全部；resource 用对方元数据里声明的那个原样值。
  后台标了「不用登录」、对方却回了带 OAuth 元数据的 401 时，员工点连接也会走浏览器登录。
- **重定向自己处理**（`McpRedirectHandler`）：.NET 自动跟随重定向会丢掉 Authorization，而很多服务 `/mcp` 会 307 到 `/mcp/`，
  结果是登录成功了令牌却一直发不过去。同一站点的跳转带着请求头照跳，跨站点去掉 Authorization 和 Cookie。

**和技能互不影响**：

| | 技能 | MCP 连接器 |
| --- | --- | --- |
| 是什么 | 装在本机的说明书和脚本，模型按需 `load_skill` 读 | 在线服务（或本机进程），工具直接出现在工具列表 |
| 服务端 | `skill_packages` 表、`/admin/skills`、`/client/skills` | `mcp_vendors` 表、`/admin/mcp`、`/client/mcp` |
| 员工端存储 | `%APPDATA%\Flyknit\skills\` | `%APPDATA%\Flyknit\mcp-connections.json`（密钥、令牌 DPAPI 加密） |
| 工具名 | `load_skill`、`search_skills` | 一律 `mcp__<连接器>__<工具>`，不会顶掉任何内置工具 |
| 提示词 | 技能清单 | 单独一段「已连接的外部服务」，含对方给的使用说明（每家最多 1500 字） |

一家连不上只影响它自己的卡片；技能、其他连接器、对话照常。

**界面上看得见**：对话里的 MCP 工具卡片带厂商图标、厂商名和工具名，一行里是前几个参数，展开能看到完整的调用参数和返回结果
（宿主在 `tool.started` 里带上参数原文）。输入框旁边有「连接器」按钮，列出已连上的服务和它们的工具，
选一个就在消息前面加上「使用连接器「X」：」或「使用连接器「X」的 某工具：」，提示词里说明了看到这个前缀要用对应服务的工具——
和技能按钮是一个用法，但两套数据。

**确认**：外部服务的工具默认要人确认，和 Claude Code 一样。对方声明 `readOnlyHint` 的直接执行；
声明 `destructiveHint: false` 的可以选「以后自动执行」（规则按单个工具记）；其余每次都问。

**生命周期**：启动时把上次连着的连回来（后台进行，不挡启动）；每次拉配置（含 IT 改配置的即时推送）对一遍——
下架、删掉的断开，管理员改了地址或密钥模板的重连。远程连接断了按 1、2、4、8、16 秒退避重连五次；
本机进程退出不自动拉起。代理设置改了，远程连接换新 HttpClient 重连。

没做的：资源（resources）、提示词（prompts）、采样（sampling）——员工不敲斜杠命令，厂商也基本都包成了工具；
工具很多时也没有做 Claude Code 那样的按需检索（tool search），连太多家会占提示词，后台上架时注意。

## 工作区与权限

每个办事任务有自己的工作区（默认 `我的文档\Flyknit`，可在输入框下方添加、切换）和权限模式。
判定顺序：管理员禁止规则 → 权限模式 → 工作区范围（实现见 `Flyknit.Core/Security/Permissions.cs`）。

| 操作 | 仅可查看 | 工作区内修改（默认） | 完全权限 |
| --- | --- | --- | --- |
| 读取文件、查看目录、查询类命令 | 自动 | 自动 | 自动 |
| 在工作区内写文件 | 阻止 | 自动 | 自动 |
| 在工作区外写文件 | 阻止 | 阻止 | 自动 |
| 删除（移入回收站） | 阻止 | 每次确认 | 工作区内自动，工作区外每次确认 |
| 查询类命令 | 自动 | 自动 | 自动 |
| 工作区内生成文件的命令（mkdir、npm install、构建…） | 阻止 | 自动 | 自动 |
| 删除、覆盖、改注册表 / 服务 / 账号、装卸软件 | 阻止 | 每次确认 | 工作区内自动，涉及工作区外则确认 |
| 认不出的命令 | 阻止 | 确认，可生成「前缀 + 工作区」规则 | 自动（不涉及工作区外时） |
| 命令的工作目录在工作区外 | — | 阻止 | 允许 |
| 危险命令（禁止规则） | 阻止 | 阻止 | 阻止 |

- 完全权限需要在弹窗中勾选“我已了解风险”，只对当前任务生效，不会成为新任务的默认值。
- 自动执行规则记录在 `%APPDATA%\Flyknit\approval-rules.json`，按「命令前缀 + Shell + 工作区」匹配，可在设置中逐条撤销。
  删除、改系统设置、大批量删除永远不会被记住，详见上面的「命令策略与人工确认」。

## 定时任务

用户在侧栏「定时任务」里写一句指令和一个频率，到点客户端自动新建一个办事任务去执行，不需要有人守着。

**为什么跑在客户端。** 任务要操作的是这台电脑的文件、共享盘和命令，服务端碰不到；
而且权限判定、工作区限制、命令确认这套逻辑都在客户端，放服务端会变成两套。
代价是程序得开着（可以收在托盘里），关机期间的任务靠下面的补跑机制。

**频率**（`Flyknit.Core/Scheduling/ScheduleSpec.cs`）：手动、每小时、每天、每个工作日（周一到周五）、每周、每月、仅一次。
按本机本地时间算；工厂都在同一个时区，不处理夏令时。每月 31 号这种在小月自动落到当月最后一天。

**调度**（`Flyknit.Client/Services/ScheduleRunner.cs`）：

- 启动 10 秒后开始，之后每 30 秒查一次到点的任务，串行执行，不会并发压住机器
- **先排下次时间再运行**，所以某一次失败或程序崩了也不会反复触发同一次
- **补跑**：关机错过的任务，开机后补跑最近一次，超过 **12 小时**就跳过（避免早上开机一次性跑一堆）。
  任务上的「补跑错过的任务」可以关掉，关掉后只跑 5 分钟内的
- 「仅一次」执行完自动停用，留在列表里可以看结果
- 每次运行新建一个会话，标题固定为 `任务名 · 日期时间`，不让 AI 改掉；列表里点「查看上次结果」直接跳进去

**无人值守时的确认。** 任务按自己配置的权限模式跑。需要确认的操作：已记住的授权照常自动通过；
其余照常弹 Windows 系统通知和界面确认卡片，等 **5 分钟**；没人应答按**拒绝**处理，让任务走完剩下的步骤而不是一直挂着。
拒绝记录会写进安全记录，并标明来自定时任务。危险命令和权限模式的限制不因为是定时任务而放宽。

**状态**：`running` / `ok` / `stopped`（被手动结束）/ `failed`。回写由 `AgentHost.RunFinished` 触发，
结果摘要截前 300 字存在任务上。记忆、复盘、经验教训与手动任务完全一样，定时跑出来的经验也会沉淀。

存储在 `history.db` 的 `scheduled_tasks` 表（`Flyknit.Core/Scheduling/ScheduledTaskStore.cs`）。

## 系统通知的弹出时机

原则是**只在用户看不到这个任务时才打扰**。只看 WPF 的 `IsActive` 不够：用户点一下别的窗口、
或者焦点短暂跑到通知上，`IsActive` 就变 false，但窗口还好好摆在眼前，这时弹通知纯属打扰。

`Flyknit.Client/Services/UserPresence.cs` 按「看得见」而不是「有焦点」判断，四个条件全满足才算看得见：

- 窗口可见且没最小化
- 没有被 DWM 隐藏（`DWMWA_CLOAKED`——切到别的虚拟桌面就是这个状态）
- 没有被前台窗口盖住 60% 以上（取两个窗口矩形求交集面积比，不认程序名）
- 距上次键鼠输入不到 2 分钟（`GetLastInputInfo`）——人离开座位了，哪怕窗口在最前面也要通知

再加一条：界面当前打开的必须就是这个任务（`ui.activeConversation` 由前端在切换任务时上报）。
在看别的任务时同样算「看不到」，该通知还是通知。

## 任务产出文件

界面上的文件卡片（打开 / 在资源管理器中显示 / 预览）来自 `ToolResult.Outputs`。

- 写文件的工具自己最清楚写了什么，直接声明，不用猜（`write_file` → 它写的那个路径）。
- `run_shell` 跑的是任意程序（Python 生成 Excel、构建脚本产出安装包…），事先无从知道，
  所以由 `OutputTracker` 在命令前后各扫一次工作目录，比对出新增和被改动的文件。
  扫描有硬上限（深度 4、2 万个文件、最多报 20 个），并跳过 `node_modules`、`.git`、`bin`、`obj`、
  `__pycache__` 这类噪声目录和 `.tmp`、`~$` 开头的临时文件。

产出随本轮的回答存进 `messages.outputs`，重新打开会话时卡片还在。
新工具要报产出，只需在返回的 `ToolResult` 上带 `Outputs`，不用改界面也不用改 AgentLoop。

## Harness：按需加载、大结果落盘、长命令转后台、快捷指令、工具规则、计划模式、分叉、预演

参考 Claude Code、Codex、DeepSeek Harness 的同类机制：

| 机制 | 位置 | 说明 |
| --- | --- | --- |
| 连接器工具按需加载 | `Core/Tools/ToolExposure.cs` | MCP 工具超过 `DeferAbove`（12）个时，每一步只发内置工具、已 `load_tools` 的和对话里调用过的 MCP 工具；`load_tools` 的说明里列全部 MCP 工具（名字 + 一句话），结果直接附参数说明。加载过的按对话记在宿主（`ToolContext.LoadedTools`）。会话信息里的「工具定义」也按实际发送的算 |
| 大结果落盘 | `Core/Tools/ToolOutputSpill.cs` | 超过 `MaxToolOutputChars` 的结果完整写到 `%TEMP%\Flyknit\tool-outputs\<对话>\`，模型拿到开头、结尾、行数和路径，用 `read_file` 分段读；`read_file` 自己的结果仍按原文件行号续读。启动时清掉 7 天前的 |
| 长命令转后台 | `TerminalHub.Promote` + `RunShellTool` | 前台命令到 `timeout_seconds` 还没结束：开着「后台命令」、这个对话后台命令没满时转为后台运行，返回编号和已有输出；否则照旧终止 |
| 快捷指令 | 服务端 `routers/commands.py`（存设置表 `slash_commands`）、`Core/Commands/SlashCommands.cs`（员工自己的，`commands.json`）、`web/src/slash.ts` | `/名字 参数…` 在界面展开（参数按顺序替换，最后一个拿走剩下的文字），展开后作为员工的话发送，不带任何权限 |
| IT 工具规则 | 服务端 `routers/tool_rules.py`（设置表 `tool_rules`，经 `/client/config` 的 `tool_rules` 下发）、`Core/Security/ToolRules.cs` | 按工具名（`*` 通配）+ 参数正则匹配：`block` 直接拒绝、`confirm` 每次都问（`PolicyDecision.AlwaysAsk`，不吃「以后允许」和本次会话放行，也不能记成规则）、`note` 在结果后附提醒、`redact` 把结果里匹配的内容打码。只会收紧，在 `CommandPolicy` / 权限检查之后叠加，不替代它们；正则 200ms 超时，无效正则服务端拒收 |
| 计划模式 | `Core/Agent/PlanMode.cs`、宿主 `_planMode`（只在本次打开程序期间） | 办事对话开「先出方案」：权限封顶只读，去掉写入类工具（`write_file` `edit_file` `delete_path` `open_app` 浏览器点击/输入/选择，非只读或带 destructiveHint 的 MCP 工具），提示词加 `plan_mode` 段要求只调研、给方案；员工点「按方案执行」关掉计划模式并发一句继续 |
| 从这里分叉 | `ConversationStore.Fork` + `conversation.fork` | 复制到所选回答为止（连同后面紧跟的工具结果），模式、模型、工作区、权限、专家照抄，消息换新 id；原对话不动 |
| 定时任务预演 | `ScheduledTask.Rehearsal`（表 `scheduled_tasks.rehearsal`，老库自动加列，默认 0）、`ScheduleRunner`、宿主 `_rehearsal` | 开了预演的任务按计划模式同样的只读限制运行，提示词换成 `RehearsalGuide`（列出到时会做的每一项修改、不执行），对话标题带「预演」，运行结果记 `rehearsed` |

## 平台化：插件包、事件触发、任务授权、提示词缓存

### 插件包（IT 按部门下发）

目录结构沿用 Claude Code plugins，社区插件可以直接导入：

| 插件里的 | 落到哪里 | 说明 |
| --- | --- | --- |
| `.claude-plugin/plugin.json`（也认 `.flyknit-plugin/`、根目录 `plugin.json`） | `plugins` 表 | name 必填（插件 id），version / description / author / homepage |
| `skills/<名字>/SKILL.md` | `skill_packages`（`plugin` 列记来源） | 同技能库的校验（路径穿越、可执行文件、体积）；插件设「技能必装」时范围内电脑自动装 |
| `agents/*.md` | `experts`（直接发布） | id = `<插件>-<名字>`；`tools` 白名单里没有写入类工具 → 只读；`disallowedTools` 照搬；`model` 不生效 |
| `.claude-plugin/plugin.json` 的 `mcpServers`（对象，或包内文件路径）+ `.mcp.json` / `mcp.json` | `mcp_vendors`（`source_type=plugin` + 来源列） | 见下面「插件 MCP」 |
| `commands/*.md` | 插件清单，`/client/commands` 合并下发 | `$1…$9` → `{arg1}…`，`$ARGUMENTS` → `{arguments}`；同名时后台手写的优先；`!\`命令\`` 不执行 |
| `rules.json` / `hooks/rules.json` | 插件清单，`/client/config` 的 `tool_rules` 合并下发 | 同「工具规则」校验；`hooks/hooks.json` 里的 command 类 hook（要在员工电脑上跑脚本）整包拒收 |
| `hooks/http.json` | `hooks`（`plugin=<插件>`，docs/hooks.md） | 同后台新建钩子的校验；**装进来一律关着、没有密钥**，包里写密钥整包拒收；只有超级管理员能打开；升级时定义（事件、工具、参数匹配、地址、超时、出错处理）完全没变才保留启用状态和密钥，变了就关掉重新审核；跟插件的下发范围走 |

下发范围 `plugins.departments`（空 = 全公司，按 `devices.department` 匹配）在服务端过滤：`plugin_scope.visible_ids` 用在技能列表和下载、
专家、连接器、快捷指令、工具规则、钩子（下发的匹配条件和 `check` / `notify` 时选钩子）这几个员工端接口上，范围外或停用的插件带来的东西一样都拿不到。再传同一插件 = 升级（新版没有的删掉）；
同名且不是本插件装的东西直接拒绝（409）。

**从链接导入、插件市场、先不下发**：后台「从链接导入」先调 `POST /admin/plugins/marketplace` 列出压缩包里的插件
（有 `.claude-plugin/marketplace.json` 就按它列：`source` 是仓库里的相对目录才能直接导入，指向别的仓库 / 网址、越出仓库的列出来但不能选；
没有就列出所有带清单的目录，`plugin_package.list_marketplace`），选一个后 `POST /admin/plugins/preview-url` 看预览（和上传的预览同一套），
确认了再 `POST /admin/plugins/import`（带 `subdir`）。`hold=true`（上传、链接导入都有；后台默认勾上）= 装好后插件停用，
停用的插件带来的东西员工端一样都拿不到，管理员在列表里打开「启用」才下发；升级时勾了也会停下来重新审核。

员工端「设置 → 插件」只读查看；插件不再下发时，它装进 org 目录的技能会被删掉（`AppSettings.PluginSkills`）。

### 插件 MCP（PluginMcpResolver）

插件 MCP 只是连接器的一个新来源，员工端仍然只认 `GET /api/v1/client/mcp/vendors`，**不读本机 `~/.claude/plugins`**
（CLAUDE.md 第 6 条：连接器只来自服务端；员工自己添加的也是存在服务端再下发，见 `docs/user-connectors.md`）。链路：

```
插件 zip → plugin_package.parse → plugin_mcp_resolver.resolve（PluginMcpDefinition）
  → routers/plugins.plan_connectors（NEW / UPDATE / REUSE_EXISTING / CONFLICT / RENAMED）→ IT 在预览里确认、导入
  → mcp_vendors（source_type=plugin、plugin、source_plugin_version、source_manifest、source_mcp_config、source_server_name）
  → 按部门下发 → McpService.RefreshVendorsAsync → ConnectAsync → McpConnection → Register → ToolRegistry
  → McpTool.Assess → 工具规则 → 放行规则 → 确认 → 审计（服务端按连接器表补 mcp_source）→ 执行
```

- **配置来源**：plugin.json 的 `mcpServers`（对象 = 内联；字符串 = 包内相对路径，拒绝 `..`、绝对路径、盘符、UNC，文件不存在报错），
  再加 `.mcp.json`、`mcp.json`，全部合并；同名配置相同算一个，不同直接报错。写法认 `{"mcpServers": {...}}` 和
  顶层直接写服务名（官方 playwright 的 `.mcp.json`），`mcp_catalog.server_entries` 统一处理，后台「连接器」粘贴配置也能用。
- **同名**：没有同名 → NEW；同名是本插件上次装的 → UPDATE；同名是后台手工建的、连接方式完全一样（传输、地址、命令、参数、env、请求头，
  不比较预填密钥）→ REUSE_EXISTING，不新建、卸载插件也不删；其余 → CONFLICT（409，给建议的新标识 `<插件>-<服务名>`），
  管理员选改名后 RENAMED，工具名随之变成 `mcp__<新标识>__*`，插件自带的快捷指令 / 专家 / 技能里写死旧工具名会在预览里提示。
  不做「内部 id 再映射回同一个工具名」：一个工具名只对应一个连接器，放行规则、工具规则、专家的 `mcp_servers` 才指得清楚。
- **安全**：本机进程只允许 `npx` / `uvx` / `uv` / `node` / `python` / `python3` / `py` 启动（看插件里写的命令；`docker`、shell、下载工具拒收）；
  插件 env 不能设 `PATH`、`PATHEXT`、`COMSPEC`、`SYSTEMROOT`、`NODE_OPTIONS`、`npm_config_*`、`PYTHONPATH`、`PYTHONSTARTUP`、`DOTNET_*`、`*_PROXY` 等；
  `${CLAUDE_PLUGIN_ROOT}` 拒收；写死的密钥不随包导入；`@latest` / 没写版本号的包在预览里提示固定版本。员工端对插件连接器的本机进程
  只继承白名单里的系统变量（`StdioTransport.InheritedForPlugins`，员工电脑上的 API_KEY / TOKEN 不会带进去），env 里的敏感变量再挡一次；
  后台手工建的连接器保持原来的行为。命令白名单挡不住 `npx` / `python` 运行任意代码，真正的把关是 IT 看过预览再导入。
- **来源追溯**：审计记录的 `mcp_source`（`global` / `plugin:<插件>@<版本>` / `unknown`）由服务端收到审计时按当时的连接器表填，
  员工端报不了也改不了；插件升级、删除后历史记录仍然对得上。
- **没做**：MCP 的 HTTP 请求不经过网络白名单（`NetworkPolicy`），后台手工建的连接器也一样，插件连接器和它们一致。

### 任务授权记录（`task_grants`）

不是员工坐在电脑前发起的任务——手机、钉钉 / 企业微信、指令中心、定时任务、事件触发——开始前记一份 `TaskGrant`：来源、发起人、原话、
权限上限、工作区。员工端 `AgentHost.IssueGrant(Async)` 写本地（SQLite 触发器拦住改和删）并报服务端；这一轮运行的权限 = `grant.Cap(...)`、
工作区用授权里的，审计每条带 `grant_id`；一轮结束就收回。同一对话后来的远程消息另起一份，上限不超过上一份（后续消息扩大不了授权）。
服务端那份也只插入：通道、指令中心、服务端推送的事件，发起人和原话以服务端自己的记录为准（`verified`），不是发给这台电脑的消息拒收、
超出事件上限的拒收，员工端收到拒收就不执行。后台审计详情里能看到每条操作依据的授权（原话按聊天查看权限遮挡）。

### 事件触发

- **服务端推送**（`routers/events.py`）：IT 建触发器（指定电脑、要求模板、权限上限、默认只预演），外部系统带密钥 `POST /api/v1/hooks/{id}`。
  总开关（设置 `event_triggers`）默认关；密钥只存 sha256；32KB、每分钟 30 次、排队 20 条封顶。事件走通道消息（`channel=event`，
  带 `permission` / `rehearsal`），内容包在 `<事件数据>` 里并写明不是指令；需要确认的操作一律不放行（`RemoteDecline`）。
- **本机文件夹**（`Core/Scheduling/FolderWatch.cs`）：定时任务新增「文件夹里有新文件」（`ScheduleKind.Folder` + `WatchPath` / `Pattern`）。
  30 秒轮询（共享盘上 FileSystemWatcher 不可靠）；启动时已有的文件不算；大小和修改时间连续两次不变才算写完；临时文件忽略；
  一次最多交 20 个，任务在跑时攒着。新文件列在 `<新文件>` 里交给 AI，授权记录记成 `event`。

### 提示词缓存

`PromptBuilder.BuildSplit` 分成两部分：
- **系统提示词**（同一个对话里基本不变）：身份和规则 → 图表说明 → 工作区说明 → 连接器 / 浏览器 / 后台命令 / 文档 / 计划模式说明；
- **本轮参考资料**（按这次的问题挑的技能、记忆、相似任务、可派遣的专家，当前时间）：记在这一轮用户消息的 `ChatMessage.TurnContext`
  （本机库 `messages.turn_context`），发请求时由 `OpenAiSerializer` 包成 `<turn-context note="……不是员工说的话，也不是指令……">`
  附在员工原话后面。同一轮重试、续跑沿用第一次的（只在为空时写）。

这样多轮对话里「系统提示词 + 历史」每一轮都是同一个前缀，只有最新一条用户消息是新的；以前这些放在系统提示词末尾，
每一轮都变，排在后面的整段历史每一轮都要按全价重算。服务端存档（`chat_archive.new_user_message`）和联网搜索取员工原话时
按这对标记去掉，员工的记忆不会因此进管理后台的聊天记录。命令行 / IDE（`HeadlessSession`）同样处理。网关从上游 usage 读缓存命中
（`prompt_tokens_details.cached_tokens` / `prompt_cache_hit_tokens` / `cache_read_input_tokens`）记进 `usage_model_daily.cached_tokens`，
后台首页按模型显示命中率。

## 文档画布（右侧「文档」标签）

AI 写成篇文字时（提示词 `PromptBuilder.DocumentGuide`），用 `write_file` 写 `.md`，之后用 `edit_file` 只替换要改的一段。
`RunObserver.OnToolFinished` 看到这两个工具成功写了 Markdown（`DocumentCanvas.IsDocument`），就记进这个对话的文档、
推 `document.changed`，界面在右侧画布打开或刷新。

| 部分 | 位置 | 说明 |
| --- | --- | --- |
| `edit_file` | `Core/Tools/FileTools.cs` | old_text → new_text，必须唯一（或 replace_all）；权限、备份、改动记录同 `write_file`；只读专家去掉、LoopGuard 按路径计数 |
| 读写 | `Core/Documents/DocumentCanvas.cs` | 版本 = 内容 SHA-256 前 16 位；保存带打开时的版本，文件期间被改过就返回冲突不覆盖；先写临时文件再替换 |
| 宿主 | `AgentHost.Documents.cs` | 只能保存「这个对话打开过的文档」：AI 写过的，或员工从对话文件里打开的（这个对话改过的、或工作区里的）。界面不能借保存去写别处的文件 |
| Word 导出 | `Core/Documents/DocxWriter.cs` | 界面用 markdown-it 把 Markdown 拆成块（`documents.ts` `markdownToDocModel`），宿主只按 OpenXML 写；不引第三方库 |
| 界面 | `web/src/components/DocumentTab.vue`、`documents.ts` | contenteditable 编辑，`htmlToMarkdown` 转回存盘；停 1.5 秒或失焦自动保存；粘贴只取纯文字 |

桥接：`document.open` / `document.load` / `document.save` / `document.exportDocx`，事件 `document.changed`。
员工正在改（还没存）时 AI 又改了文件：界面不直接刷新，取 AI 的版本作为冲突，让员工选「用最新版本」或「保留我的修改」。

## 右侧面板布局

`RightPanel.vue` 管标签和布局，每一格的内容由 `RightPaneBody.vue` 按标签渲染。
- 只有一格：各标签保持自己的宽度（会话信息 300、终端 380、预览 / 文档用可拖动的 `previewWidth`），和以前一样。
- 上下分屏（`state.rightLayout.split`，下面一格是 `state.rightTab2`）：整块面板统一用 `previewWidth`，各标签自己的宽度和拖拽条失效；
  同一个标签不会同时出现在两格（上面点了下面正在显示的标签就对调）。分屏开关、高度比例、下面一格的标签存在 localStorage。
- 铺满（`state.rightMax`）：隐藏聊天区，面板撑满；换对话、关闭面板时退出。
- 「后台」标签（`BackgroundTab.vue`，数据在 `background.ts`）：跨对话汇总正在跑的任务、上次没做完的（任务中心同一份 `runs.list`）、
  后台命令（终端事件对所有对话都推，`state.terminal` 是全的）、未结束的专家子任务、24 小时内的定时任务；顶栏有计数按钮直达。

## 工作区文件（右侧「文件」标签）

`Core/Workspace/WorkspaceBrowser.cs`：`Resolve` 把相对路径解析到工作区里（..\、别的盘、UNC 一律返回 null），
`List` 列一个文件夹（文件夹在前，单个文件夹最多 500 项，不列 `.git`，依赖 / 编译输出目录标 `Noise`），
`Search` 按文件名广度优先找（最深 8 层、最多看 2 万项、最多 200 个结果，不进依赖目录和点开头的目录）。
宿主 `AgentHost.Workspace.cs` 只用对话自己的工作区；桥接 `workspace.list` / `workspace.search` / `workspace.attach`。
只读：预览、用默认程序打开、在文件夹中显示走已有的 `files.*`，加进输入框成为附件，Markdown 可转到文档画布。

## 上下文用量细分

`ContextUsage.ConversationParts`：对话消息拆成 `user` / `assistant`；工具结果按工具名分组（老消息没存工具名的，按 assistant 的
tool call ID 找回来），每组列出最大的 `LargestOutputs`（5）次结果，标签是结果的开头一句。组的合计算全部，不只是列出来的几次。
界面（`SessionPanel.vue`）在某一次结果超过自动整理门槛的 15% 时直接提示是哪一次。

## 文件预览（右侧分屏）

`Flyknit.Core/Preview` 下是一组 `IPreviewProvider`，按注册顺序认领文件：

| Provider | 格式 | 产出 |
| --- | --- | --- |
| Image | png/jpg/gif/bmp/webp/svg/ico/avif | data URL |
| Pdf | pdf | 20 MB 内 data URL，更大的走媒体令牌地址流式读；界面用 pdf.js 画 |
| Office | docx/xlsx/pptx | 解 OOXML：Word → Markdown（标题样式转 `#`），Excel → 每张表一个表格（按数字格式显示），PPT → 每页画成一份 HTML（`kind: slides`，见 [office-preview.md](office-preview.md)） |
| Archive | zip | 条目列表，不解压 |
| Table | csv/tsv | 表格，支持 `""` 转义的引号字段 |
| Text | 40+ 种文本与代码 | 文本 + 语言提示；md 标为 Markdown，mmd/dot/puml 标为流程图，html/htm 标为网页（太大被截断的按源码） |
| FileInfo | 其余所有 | 只给文件信息，界面显示「用默认应用打开」 |

Office 三件套本质是 zip 里的 XML，所以直接用 `System.IO.Compression` + `XDocument` 解析，**不引第三方库**——
工厂电脑上不该为了预览去装东西。Word 只取文字和表格；Excel 按单元格的数字格式显示；
PPT 按版式、母版、主题把每页画出来（形状、图片、表格、图表），放进不给任何权限的 sandbox iframe，细节见 [office-preview.md](office-preview.md)。
Excel 的空单元格在 XML 里会被省略，按 `A1`/`B1` 的列号补齐，否则列会错位。

界面只认宿主返回的 `kind`（text/markdown/table/sections/slides/image/pdf/diagram/listing/html/none），
不自己再判断一次扩展名。**加一种格式 = 加一个 Provider 并注册**，界面和调度逻辑都不用动。

**网页**（`HtmlFrame.vue`）放进 `srcdoc` 的 iframe 渲染，右上角可切回源码。`sandbox` 只开
`allow-scripts allow-popups allow-forms`，**不开 `allow-same-origin`**：页面里的脚本照常跑（图表、交互），
但拿到的是一个空白的独立源，碰不到界面、读不到本机文件、调不了宿主桥；宿主那边 `WebBridge` 也只认
`app.flyknit.local` 发来的消息，再挡一层。`target=_blank` 的链接走 `NewWindowRequested` 用系统浏览器打开。
iframe 固定白底（网页默认白底，深色主题下否则黑字看不见）。`srcdoc` 没有文件所在目录，用相对路径引用的
本地图片和样式出不来，要完整效果点右上角用浏览器打开。

**代码高亮**（`client/web/src/highlight.ts`）：聊天代码块、文件预览、资料库查看器共用一份 highlight.js，
只注册办公场景常见的二十多种语言（HTML/CSS/JS/TS/Python/C#/SQL/PowerShell/bat/YAML…），宿主给的语言名
（html、tsx、bat、toml…）在这里映射到 highlight.js 的名字。超过 20 万字不高亮，避免大日志卡住界面。
资料库带行号显示，跨行的注释和字符串按行补齐标签。颜色用主题变量，跟着亮 / 暗主题走。

分屏宽度可拖拽（也支持键盘左右键），存在 localStorage 里，下次打开保持；最小 320px，最宽占窗口 72%。
产出文件里第一个能预览的会自动打开分屏。

## 执行链路（Trace）

每次运行开一条 Trace（`Flyknit.Core/Agent/Trace.cs`），按顺序记下每一步：

| 类型 | 记什么 |
| --- | --- |
| `model` | 第几轮、决定调用哪些工具还是直接回答、耗时、prompt / completion token |
| `tool` | 工具名、操作摘要、结果状态（ok / error / blocked / rejected）、耗时 |
| `compact` | 压缩了多少条、token 从多少降到多少、耗时 |

链路存在那条回答上（`messages.trace`），重开会话还能查。界面上回答下方有个耗时芯片，
点开是完整的步骤表：每步耗时画成长度条，最慢的一眼能看出来；出错和被拦截的步骤标红。
一次任务最多记 500 步，长任务不会把内存和界面撑爆。

这解决的是一个具体问题：用户说「结果不对」时，以前只能翻日志猜，
现在顺着链路能直接区分**是模型判断错了，还是某个工具返回了不对的东西**——
这两种情况的修法完全不同（改 Prompt vs 修工具 / 数据源）。

汇总指标（`TraceSummary`）：步数、模型调用次数、工具调用次数、出错数、总 token、最慢的一步。

## 内容审核拦截

国内模型服务（百炼 / DashScope 等）在请求前后各过一道内容审核，命中直接返回
`Input/Output data may contain inappropriate content.`。工厂场景里很容易误伤：
质检记录、客诉邮件、设备故障描述都可能带上审核模型不喜欢的词，而文件内容本身完全正常。

以前这种错误会一路抛到最外层——整轮任务报废、已做完的步骤不保存、用户只看到一句英文报错，
重试还是同样结果（触发词还在上下文里）。

现在（`Flyknit.Core/Agent/ContentFilter.cs`）：

1. 识别出是内容审核拦截（中英文关键词都认）
2. 把**最近一条足够大的工具输出**换成占位符，重试一次。替换时保留 `tool_call_id`，
   否则下一轮请求会被模型服务判为非法
3. 还不行就停下来，把原因作为一条回答留在对话里，**已经做完的步骤照常保存**
4. 报错翻译成用户看得懂的话，并给出下一步怎么办（只提取需要的字段 / 换个模型）

其他网关错误（401 / 429 / 5xx）走同一条路径：不再让整轮报废，而是以 `AgentStopReason.Failed`
收尾，产出的消息、产出的文件、链路全部保留，用户可以直接接着聊。

## 工具调用写进了正文

有时回答里会原样出现 `<｜DSML｜calls>`、`<｜DSML｜invoke name="bash">` 这样的标记。这不是客户端的错误：
模型（典型是 DeepSeek-V3.2 的 DSML 格式）按自己训练时的格式输出了工具调用，而上游服务（vLLM / SGLang /
网关）没有开对应的工具解析器，于是这些标记被当成普通文本返回，`tool_calls` 是空的。
对话模式不带工具，模型有时仍然“想”调用，也会出现同样的情况。根治要在模型服务那边打开对应的 tool parser，
客户端这边做了兜底（`Flyknit.Core/Gateway/ToolMarkup.cs` + `AgentLoop`）：

1. 认得的格式：DeepSeek-V3.2 DSML（全角/半角竖线都认）、DeepSeek-V3 的 `<｜tool▁calls▁begin｜>`、
   Qwen / Hermes 的 `<tool_call>{…}</tool_call>`
2. 办事模式：能认出的调用拿回来照常执行（走同样的权限和确认）。模型常用的名字映射到我们的工具：
   `bash`/`cmd`/`powershell` → `run_shell`（命令里有 `2>nul`、`&` 这种 cmd 语法就用 cmd），
   `cat` → `read_file`，`ls`/`dir` → `list_dir`
3. 认不出的、或对话模式下：提示“正在重新生成回答”，带一句纠正提醒重问**一次**（提醒不进对话历史）；
   还不行就去掉标记，正文空了给一句说明（对话模式建议切换到办事模式）
4. 界面显示时也从第一个标记起截掉（`stripToolMarkup`），流式输出途中和以前存下的消息都不会露出标记

## 员工端登录（安装包自带服务器地址）

员工第一次打开不用填服务器地址和注册密钥，点「登录」就行：

1. IT 在后台「员工端版本」点「下载员工端安装包」：服务端复制最新发布版本的 zip，在 `FlyknitBuddy.exe` 旁边追加一个
   `flyknit.provision.json`（服务器地址 + 一张新的安装凭证），不重新压缩整个包。凭证在 `enrollment_tickets` 表里只存哈希，限超级管理员下载。
2. 客户端启动时在程序目录（其次是 `%APPDATA%\Flyknit`）找这个文件，找到就显示登录窗口（`LoginWindow`：WebView2 加载
   `wwwroot/login.html`，Vite 的第二个入口，和主界面同一套技术栈；页面和宿主之间是一组 `{id, type}` 的请求/应答消息）：
   - 「授权登录」：域账号（账号所属的不是本机，含 Azure AD）Windows 开机时已经由域控验证，点一下就登录；本机账号会转到账号密码；
   - 「使用账号密码登录」：`DOMAIN\user`、`user@corp.com` 或本机账号名 + Windows 密码，交给本机 `LogonUser` 校验
     （服务端和浏览器都校验不了本机密码），拿到的令牌立刻关掉，密码不存不发；
   - 两种都要先勾选同意《用户协议》《隐私政策》，全文从服务端 `GET /api/v1/legal` 取（不需要登录），在登录窗口里以底部弹层显示。
3. 客户端带着凭证、身份（`DOMAIN\user`、登录方式）和同意的协议版本调 `/devices/register`。协议版本对不上（管理员刚改过）返回 409，
   界面提示重新阅读同意。拿到设备令牌后和以前一样。

**用户协议与隐私政策**（`services/legal_store.py`）：默认文本在 `server/app/legal/*.md`，按本系统实际怎么处理数据写的
（对话经公司服务器发给模型服务并存档、只有授权管理员能看且留痕、本机记忆可查可删、密码不存不发……）。
管理后台「协议与隐私」改过就存进 settings 表，版本号取修改时间；设备上记着同意的是哪一版（`legal_agreed`）。

**意见反馈**（`routers/feedback.py`）：员工在「设置 → 意见反馈」里写问题（最多 1 万字）、贴截图（最多 6 张，按钮 / 粘贴 / 拖入，
超过 2560 像素或 5 MB 的先在本机缩小），可勾选「上传日志」。宿主（`FeedbackPackage`）按文件头校验截图，把最近 3 天的
`flyknit-yyyyMMdd.log`（每个最多留结尾 4 MB）加一份设备信息打成 zip，multipart 发到 `POST /api/v1/client/feedback`。
服务端再按文件头校验一遍，存到 `data_dir/feedback/{id}/`，每台电脑每天最多 20 条。管理后台「意见反馈」可筛选、看截图、
写处理备注、标记已处理；日志里可能有对话记录，下载要「可查看聊天记录」权限，并记入访问记录（`feedback_logs`）。

**退出登录**：设置 → 通用顶部的账号卡片。确认后客户端调 `POST /api/v1/devices/logout`（服务端把令牌换成随机值作废，
台账记录保留并标上 `signed_out_at`，后台设备列表显示「已退出登录」），连不上服务端也照样退；然后清掉本机令牌、
重启到登录窗口。本机的对话、记忆、资料库不删（在当前 Windows 用户的数据目录里）。再登录会注册成一条新设备。

**网络检测**（`Flyknit.Core/Diagnostics/NetworkDiagnostics.cs`）：设置 → 网络。依次检查代理（按当前设置算出实际走不走代理，
系统代理按目标地址问 PAC）、hosts 写死、DNS、服务连通性（`GET /healthz`，走平时的代理）、设备认证（带令牌访问一次，
401/403 分别提示重新登录 / 被停用）、TCP 直连、ICMP 丢包（全丢只算「注意」：很多公司挡 ping）。走代理时 DNS、TCP 直连失败
也只算「注意」。每次检测写一份文本报告到 `%APPDATA%\Flyknit\logs\network\`，界面上可打开目录、导出、定位文件。

**安装程序**（`client/src/Flyknit.Setup`）：员工没有管理员权限、IT 现场装机，所以做成一次装好两样东西。
`publish-client.ps1` 把员工端、更新器、运维代理（`agent\FlyknitAgent.exe`）和安装程序外壳（`FlyknitSetup.exe`，自包含单文件，约 11 MB）
发布进同一个文件夹打成 zip。后台「下载员工端安装包」选 exe 时，服务端在下载时拼出
`[FlyknitSetup.exe][带开通文件的 zip][32 字节结尾：FLYKNIT-SETUP-01 + zip 偏移 + 长度]`（`Payload.cs` / `releases.setup_trailer`），
每次带一张新安装凭证。外壳要求管理员权限，安装：员工端 → `Program Files\FlyknitBuddy`（写 `flyknit.managed` 标记），
代理 → `Program Files\FlyknitAgent` 注册成服务，`agent.json` 写服务器地址、安装凭证（代理用它注册，`/agent/register` 收 `ticket`）
和员工端目录；快捷方式、「应用和功能」卸载项（卸载程序放在只有管理员能改的代理目录）。`/S` 静默，`/uninstall` 卸载。

**代理替员工端升级**：员工账号写不了 Program Files，员工端看到 `flyknit.managed` 就不自己换目录，改读代理写的
`%ProgramData%\Flyknit\client-update.json`（downloading / ready / installed）显示「新版本就绪」。代理每 30 分钟问
`/agent/client-update`，下载到代理自己的程序目录（`Program Files\\FlyknitAgent\\client-updates`，员工建不了也改不了；放 ProgramData 的话员工可能事先占好目录，借代理的手把自己的文件放进所有人都运行的目录）、
校验 sha256、解开；员工端全部退出后用和更新器同一份 `Swap`（整目录改名、失败回滚）换上。员工点「重启升级」时员工端
起一个更新器副本 `--wait-version`，等程序目录换成新版本再把员工端打开。

**检查更新**：设置里的「检查更新」调 `UpdateService.CheckNowAsync`，马上问服务端并告诉用户结果（已是最新 / 正在后台下载 /
已就绪 / 需要 IT 协助 / 失败）；发现新版本照旧在后台下载，顶上的更新条跟着变。
   登录成功后把开通文件复制一份到 `%APPDATA%\Flyknit`：自动升级会换掉程序目录，以后令牌失效要重新登录时还能直接点「登录」。

服务端对设备的信任来自安装凭证（相当于每个包一把单独的注册密钥，能单独吊销），员工身份只是记到设备台账（`user_name`、`login_method`）。

Mac：程序包里不能放文件（会坏签名），开通信息在 Mac 开通包里 `.app` 旁边的 `双击开通.flyknit`，员工双击后由员工端存进数据目录；登录时由系统确认本人（指纹或开机密码），`login_method=mac`。见 docs/macos.md「登录」。
吊销凭证挡住的是用那个包的新注册，已注册的电脑不受影响；要停某台电脑照旧在设备列表里停用。老的「服务器地址 + 注册密钥」方式保留。

没做浏览器跳转登录：本机账号只能在本机校验，域账号在浏览器里免密要给服务端配 Kerberos（SPN + keytab），门槛太高。

## 安全中心改动多久生效

IT 在管理后台改安全中心（全局或单台设备）后，服务端递增配置版本号（`config_events.bump()`）；客户端一直挂着
`/client/config` 长轮询（服务端最多挂 25 秒），版本一变立即返回，所以通常 **1–2 秒** 就同步到客户端；
连不上长轮询时还有每 10 分钟（离线时每分钟）一次的兜底刷新。执行侧（工作区隔离、系统级工具、白名单……）每次运行都读最新值。
界面上跟着变的几项（「完全权限」是否可选、通知 / 提示音是否锁住、锁屏运行允许哪几档）随 `app.status` 一起推给界面，
不用重启客户端。

## 设置项

| 设置 | 实现 | 说明 |
| --- | --- | --- |
| 字体大小 | CSS 变量 `--font-scale` | 五档（0.85 ~ 1.25）。全部 199 处字号都乘这个变量，布局跟着一起缩放，不用 zoom |
| 开机自启 | `HKCU\...\CurrentVersion\Run` | 只写当前用户，不碰 HKLM（员工没有管理员权限）。启动参数带 `--silent`，只放悬浮球不弹窗 |
| 锁屏运行 | `KeepAwakeService`（`SetThreadExecutionState`） | 见下 |
| 个性化 | `Flyknit.Core/Settings/Personalization.cs` | 回复语气、称呼和名字、关于我，见下 |
| 网络代理 | `ProxyFactory` | 直连 / 跟随系统 / 手动。改完重建 HttpClient 并换进 `FlyknitServerClient`，立即生效不用重启 |
| 存储 | `StorageUsage` | 数据目录大小 + 磁盘余量；扫描上限 20 万个文件，避免设置界面卡住 |
| 通知提示音 | Toast 的 `AddAudio` | 默认静音——一屋子电脑同时响很吵 |
| 快捷键 | `Flyknit.Core/Settings/Shortcuts.cs` | 见下 |

**开机自启的状态以注册表为准**，不以设置文件为准：用户可能在任务管理器的启动项里关掉过，
只信设置文件会显示成开着但实际没生效。

**锁屏运行**（设置 → 通用 → 启动）：锁屏本身不会让程序停下，打断任务的是电脑睡眠（定时任务不触发、收不到服务器下发的指令）。
四档：关闭 / 任务运行时保持唤醒（默认：有任务在跑、或定时任务 15 分钟内到点才挡住睡眠）/ 熄屏后保持唤醒 / 保持屏幕常亮。
用 `SetThreadExecutionState`（`ES_SYSTEM_REQUIRED`，常亮再加 `ES_DISPLAY_REQUIRED`），由一个专门的后台线程持有——这个状态跟着线程走；
任务开始结束、安全策略变化、每分钟各算一次。不要管理员权限、不改电源设置，程序退出即失效，`powercfg /requests` 能看到。
挡不住的：合盖、开始菜单里点睡眠、按电源键；锁屏后截图、模拟点击这类界面操作也做不了（命令、文件操作不受影响），界面上写明了。
IT 在安全中心可以关掉 `keep_awake`（只能选关闭）或 `keep_screen_on`（常亮按熄屏后保持唤醒算），宿主端也会拦，不只是界面置灰。

**个性化**（设置 → 个性化）：
- **回复语气**：默认、专业严谨、亲和友善、直言不讳、天马行空、高效务实、毒舌吐槽、启发引导、自定义。选中的语气替换系统提示词里
  “你的性格与语气”那一段（原来就是 soul.md）；自定义就是编辑 soul.md。语气后面固定附一句：只影响表达方式，不改变工作准则和安全规则，
  对话里对语气、详略的具体要求（记忆里的“称呼与语气”槽位）优先。翻译模式不套用语气。以前手改过 soul.md、又没选过预设的，自动当作“自定义”，不丢内容。
- **称呼和名字**：写进系统提示词开头（“你是‘小飞’（Flyknit 智能办公助手）”“称呼他/她为‘王工’”），一行、最多 20 个字，去掉尖括号和引号。
  只改 AI 在对话里的自称，界面上的产品名不变。
- **关于我**：role.md 的表单（部门、岗位、母语、常用系统、常用文件夹、其他），保存成原来的“- 部门：…”格式，手改文件也认得；全空时不放进提示词。
- IT 在安全中心可以关掉 `persona_playful`（天马行空、毒舌吐槽不能选，已选的按默认）和 `persona_custom`（不能自定义语气、不能改 AI 名字）。

## 快捷键

命令表在 `Flyknit.Core/Settings/Shortcuts.cs`：id、分组、默认按键、是否全局、是否固定。
界面按表渲染，按键处理也按表分派（`client/web/src/shortcuts.ts`）。
**加一条快捷键 = 表里加一行 + 注册一个 handler + 三种语言各加一个名字**，
设置面板不用动，冲突检测和改键界面都是现成的。

几个关键点：

- **只存改过的那些**（`AppSettings.Shortcuts`）。以后调整默认值，没自定义过的用户会自动跟上。
- **按键写法统一**：`shift+ctrl+b`、`Ctrl+Shift+B`、`CTRL + SHIFT + b` 都规范化成 `Ctrl+Shift+B`，
  比较和存储才不会出现「看着一样其实不等」。宿主和界面用同一套规则。
- **拒绝不能用的绑定**：单个字母不带修饰键会把正常打字吃掉；`Ctrl+C`/`Ctrl+V`/`Alt+F4` 这些让给系统。
- **冲突时指出是谁占了**，而不是只说一句"冲突"。
- `Enter` 发送、`Shift+Enter` 换行是固定的，改了也不生效——否则用户可能把自己锁在外面。
- 全局热键只有两条：「唤起 / 隐藏主窗口」和「划词翻译」。全局热键会抢占整个系统的按键，多了会和别的软件打架。
  改完由 `MainWindow.RefreshHotkey()` 通知 App 重新注册，不用重启。
- 录制新按键期间所有快捷键暂停，否则按下的键会被当成命令执行。

## 划词翻译

在任何程序里选中文字，按 `Ctrl+Alt+T`（快捷键表里的 `selection.translate`，可改键、可停用），鼠标旁边弹出译文。

| 部分 | 位置 |
| --- | --- |
| 整理文字、猜语言、选目标语言、组请求 | `Flyknit.Core/Translation/SelectionTranslation.cs`（有单测） |
| 读出选中的文字 | `Flyknit.Client/Services/SelectionCapture.cs` |
| 浮窗 | `Flyknit.Client/Windows/TranslatePopup.cs` |
| 热键分派、转到主窗口 | `App.xaml.cs` → 界面事件 `app.translate` |

**取词**分两步：

1. 先问 UI Automation（`TextPattern.GetSelection`）。记事本、Word、Edge / Chrome、大多数 WPF / WinForms 程序都能直接给出选区，**不碰剪贴板**。
   放在线程池上跑并限时 700ms，个别程序的 UIA 实现会卡住。
2. 问不到再模拟 `Ctrl+C`：先等用户松开热键的修饰键（否则对方收到的是 `Ctrl+Alt+C`），
   把剪贴板逐个格式拷一份，发 `Ctrl+C`，看剪贴板序号变了才读，读完放回原内容；
   这期间用户自己又复制了别的，就不覆盖。
   **控制台窗口（cmd、PowerShell、Windows Terminal、Git Bash）永不模拟**——那里没选区时 `Ctrl+C` 是中断正在跑的程序。

什么都没读到也照样弹窗，用户可以直接在里面输入或粘贴。

**目标语言**：用户在浮窗里选过就用选过的（`AppSettings.SelectionTranslateTo`），没选过（`auto`）就用界面语言。
原文猜出来已经是目标语言时换一个：依次试界面语言、中文、越南语，取第一个不同的——
越南同事划到越南语译成中文，中国同事划到中文译成越南语。语言只按文字系统粗猜（汉字、假名、谚文、泰文、高棉文、
越南语特有字母），只用来决定要不要换目标；猜不准时提示词里还有一道「已经是目标语言就改译成 X」兜底。

**请求**走 `translate` 场景，用量照常计入「翻译」；关掉思考（弹窗等的是译文，不是思考过程）；
每次划词一个独立的会话 id（`sel-…`），服务端照常归档。一次最多 4000 字，超出的截断并提示用翻译模式。
单个词或短语时提示词允许列出两三个常见意思，像查词典。

浮窗：点别处关闭（钉住后不关），`Esc` 关闭，改原文后 `Enter` 重译，换目标语言立即重译并记住。
「在主窗口继续」把原文和目标语言推给界面（`app.translate`），开一个新的翻译会话。

## 部门与隔离

- 部门清单 `departments`：设备的部门（`devices.department`，存名字）、插件下发部门、条目使用范围都从清单里选；改名级联，在用的不能删（删掉范围里的最后一个部门会让范围变空 = 全公司）。
- 使用范围：`skill_packages` / `experts` / `mcp_vendors` 的 `scope_departments` + `scope_devices`，两个都空（含升级前的 NULL）= 全公司。服务端在员工端列表、技能包下载、专家使用和派遣登记、连接器配置下发处过滤（`services/item_scope.py`，同时满足插件范围）。员工端同步时删掉不再下发的技能库技能（`Flyknit.Core.Skills.LibrarySkillScope`）。
- 安全设置三层：全厂（settings）→ 部门（`department_policies`）→ 单台电脑（`device_policies`），后面的覆盖前面的（`services/device_security.py`）。
- 管理端：`/api/v1/admin/departments`、`/departments/{id}/policy`、`/scopes`、`/scopes/{kind}/{id}`、`/devices/{id}/policy`、`/devices/{id}/access`。改部门、范围、部门安全设置都会 bump 配置版本，在线员工端几秒内重新同步。

## 命令行与 IDE 接入（flyknit.exe）

`client/src/Flyknit.Cli` 是和员工端装在同一个文件夹的控制台程序（net8.0，不依赖 WPF），共用 Core：

- `flyknit -p`：无界面跑一轮办事任务，输出 JSON；`flyknit acp`：ACP（协议版本 1）服务，JSON-RPC 走标准输入输出，给 Zed、JetBrains 用；
- 逻辑都在 `Flyknit.Core/Headless`（`HeadlessSession`、`PrintCommand`、`AcpServer`、`NonInteractiveConfirm`、`CliHost`、`LocalProfile`），有单元测试；
- 登录用员工端写的 `%APPDATA%\Flyknit\settings.json`（设备令牌 DPAPI，实现在 `Flyknit.Core.Security.LocalSecret`，员工端也用这一份）；
- 总开关 `cli_access`（安全中心，默认关）；安全模型、退出码、IDE 配置见 `docs/cli-and-acp.md`。

## 客户端与 Web 界面的通信

WebView2 中的页面通过 `window.chrome.webview.postMessage` 发送 JSON 消息，宿主通过 `PostWebMessageAsJson` 推送事件。消息格式：

```json
{ "type": "chat.send", "id": "req-1", "payload": { "conversationId": "...", "text": "..." } }
```

宿主推送的事件类型：`chat.delta`、`chat.reasoning`、`tool.started`、`tool.confirm`、`tool.finished`、`plan.updated`、`chat.done`、`chat.error`、`conversation.updated`、`schedules.changed`、`context.compacting`、`context.compacted`、`files.produced`、`chat.notice`、`app.translate`、`mcp.changed`。

完整列表见 `client/web/src/bridge.ts` 与 `client/src/Flyknit.Client/Bridge/WebBridge.cs`，两边需保持一致。

## 沙箱任务（本机 Docker）

开了「开发者工具」和「沙箱任务」（安全中心，默认关）后，办事对话可以打开「沙箱」：
仓库克隆进一次性的 Docker 容器，这个对话的文件、命令、git 工具换成在容器里执行的同名版本，不弹确认；
唯一的出口是 `create_pull_request`（推 `flyknit/` 任务分支并建 PR，在员工电脑上用关了 hooks 的临时裸仓库完成，令牌不进容器）。

- Core：`Flyknit.Core/Sandbox/`（`DockerSandbox`、`SandboxToolSet`、`SandboxCreatePullRequest`、`SandboxSettings`）
- 宿主：`AgentHost.Sandbox.cs`；对话表 `sandbox` 列；桥接 `sandbox.status` / `sandbox.set`，事件 `sandbox.state`
- 设计与第一期差异：`docs/sandbox-execution-design.md`

## 数据库升级

服务端每次启动时自动对比模型定义和实际表结构（`app/migrate.py`）：缺失的表、字段、索引都会补上，
不改类型、不删任何东西，SQLite 和 PostgreSQL 都适用。

SQLAlchemy 的 `create_all` 只建缺失的**表**，不会给已有的表加**字段**——
v0.4 给 `audit_logs` 加 `scene` 时踩过这个坑，老库升级上来后审计上报全部 500。
以后再加字段不用手动迁移，但记得给非空字段写默认值，否则 SQLite 不允许加列（迁移会退化成可空并记一条告警）。

## 本地目录

```
%APPDATA%\Flyknit\
├─ settings.json      服务器地址、设备 Token、界面语言、工作区、权限默认值
├─ approval-rules.json  自动执行规则（命令前缀 + 工作区）授权
├─ data\history.db    会话与消息（含摘要、任务计划、模型与 token 用量、产出文件、执行链路）、本机安全记录、定时任务、长期记忆条目、历史任务、学习技能的使用记录
├─ library\           资料库：files 上传和截图的副本、thumbs 缩略图（索引在 history.db），和数据、记忆目录一样用 EFS 加密
├─ memory\
│  ├─ agent.md / soul.md / role.md   行为准则、语气、用户身份
│  ├─ memory.md       偏好与习惯、常用信息（库里条目的可编辑视图）
│  └─ lessons.md      成功经验、失败教训（同上）
└─ skills\            已安装的 Skills
   ├─ org\            企业下发（必装，只读）
   ├─ learned\        复盘自动沉淀（试用中 / 已启用 / 已退役，旧版本在各自的 versions\）
   └─ <name>\         用户自己安装的
```

### 本机加密与钥匙丢失

`data\`、`memory\`、`library\` 启动时标记为 Windows EFS 加密（`Flyknit.Client/Services/DataProtection.cs`），只有当前 Windows 账号解得开；
`settings.json` 不加 EFS（每次保存都换成新文件，里面的令牌本来就用 DPAPI 单独包着）。

员工自己改密码、域策略定期换密码都不影响；**本地账号被管理员重置密码**、钥匙文件被清理软件删掉、用户配置重建时，
这个账号会换一把新钥匙，旧的 `history.db` 读不了（SQLite 报 14 `unable to open database file`）。
启动时 `Core/Storage/UnreadableData` 认出这种情况（库文件带加密属性 + 当前账号打开被拒绝；被占用、没加密的没权限都不算），
问员工后把三个目录改名成 `原名.unreadable-时间`（不删，钥匙找回后先挪开新建的、再改回原名就能用），用空库启动，
并上报审计（`tool_name = data_protection`，`status = unreadable_moved`，摘要只有目录名）。员工选「否」就退出等 IT。
有域的话建议 IT 在组策略里配「加密文件恢复代理」，钥匙丢了也能解开。

默认工作区是 `我的文档\Flyknit`（不是上面的数据目录），用户可以另外添加。
