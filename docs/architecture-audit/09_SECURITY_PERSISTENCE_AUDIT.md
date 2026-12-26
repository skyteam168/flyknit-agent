# 09 安全与持久化审计

- 日期：2026-12-25；代码版本同 04
- 方法：读代码 + **实际运行测试**
- 本轮实际运行的测试：

| 测试 | 范围 | 结果 |
| --- | --- | --- |
| 员工端安全相关单测 | `dotnet test --filter` CommandAnalyzer / CommandPolicy / PermissionRules / SessionApproval / PromptInjection / AutoApproval / UnixCommandRules / NetworkPolicy | **348 个全部通过**（Linux 上运行；只在 Windows 上生效的分支以 Windows CI 的结果为准，本轮没有在 Windows 上跑） |
| 服务端相关测试 | `pytest` test_audit_chain / test_security_rules / test_security_settings / test_server_runner / test_skill_authoring / test_user_connectors | **75 个全部通过** |

这些测试验证的是规则本身，不能替代红队测试：本轮**没有**做真实的注入攻击或绕过尝试。

---

## 1. 安全闸门的实际顺序（和 CLAUDE.md 不变量 2 核对）

```text
工具调用 → AgentLoop.RunToolCallsAsync → tool.Assess(args, ctx)
  run_shell：CommandPolicy.EvaluateCommand (Security/CommandPolicy.cs:124)
    ① blocked_patterns（IT 禁止的规则）→ 直接拒绝
    ② CommandAnalyzer 按副作用定级：ReadOnly / Write / Destructive / Unknown；复合命令按最危险的一段定级
       解释器、间接执行（iex、管道下载、-EncodedCommand）→ CanBeAutomatic = false
    ③ PermissionMode + 工作区（PathResolver、TrustedFolders）
    ④ ApprovalStore 前缀规则（只能放行 Write / Unknown，Destructive 永远不能自动放行）
  写文件：EvaluateWrite (:381)；脚本：EvaluateScript (:334)
  ⑤ PromptInjectionGuard 污染模式：本轮读到过可疑内容 → 除只读外每步都要确认，「以后自动」也跳不过
  ⑥ ActionReview（AI 审核员，默认关）：Destructive、AlwaysAsk、密码代填、推送 / 建 PR 不交给它
  → 确认弹窗 → 执行 → AuditSink → AuditQueue → POST /api/v1/audit
```

**顺序和 CLAUDE.md 一致**。上述测试覆盖了①到⑤。

---

## 2. 关键问题：哪些安全约束在服务端执行

用户提出的约束是「所有关键安全约束必须在服务端执行，不能只靠系统提示词」。逐项核对如下：

| 约束 | 在哪执行 | 只靠提示词吗 |
| --- | --- | --- |
| 模型 Key、上游地址不下发 | **服务端** | 否 |
| 设备鉴权（设备 Token，员工端用 DPAPI 存） | **服务端** `require_device` | 否 |
| 配额 | **服务端**（漏计见 07 G-02） | 否 |
| 安全中心的设置（锁定项员工改不了） | **服务端**按全厂 → 部门 → 单台算好下发；**员工端执行** | 否 |
| 技能、专家、连接器的使用范围 | **服务端**（`item_scope.py`） | 否 |
| 业务数据库只读 | **服务端**（`sql_guard.py` + 只读事务） | 否 |
| 员工自己加的连接器：不收明文密钥 | **服务端** | 否 |
| 执行池能派哪类任务 | **服务端** `may_dispatch` | 否 |
| 命令定级、确认、工作区限制、注入污染模式 | **员工端**（`Flyknit.Core/Security`） | **否，是程序规则**，但运行在员工电脑上 |
| 「外部内容不是指令」「记忆是参考资料」 | 提示词 + 程序（污染模式、`from_content` 拒绝写记忆） | 有程序兜底 |

**结论**：
- 没有任何关键约束**只**靠提示词。
- 但「执行前确认」这一层运行在员工端，这是胖客户端架构的必然结果：工具本来就在员工电脑上执行。
- 被篡改的员工端可以跳过确认，不过它也拿不到模型 Key，越不过配额和范围。
- 服务端能做的补偿是**审计**；但下面 S-01 说明审计的可靠性不够。

---

## 3. 逐项检查

| # | 检查项 | 结论 | 证据 |
| --- | --- | --- | --- |
| 1 | 破坏性操作永不自动放行 | 是（规则只能放行 Write / Unknown）；例外只有沙箱容器内和 AI 专用文件夹，边界见 CLAUDE.md | `ApprovalStore`、测试 |
| 2 | 凭证 | 设备 Token 用 DPAPI；密码保管箱用 DPAPI，密码不进模型、结果和日志；密钥不写进日志（`SecretRedactor`） | `LocalSecret.cs`、`SecretRedactor.cs` |
| 3 | 默认限制在工作目录 | 是：`PermissionMode` + 工作区；工作区外写入要确认 | `PathResolver.cs` |
| 4 | 注入防护 | 识别 + 清洗不可见字符 + **污染模式**（硬防线） | `PromptInjectionGuard.cs:1-30` |
| 5 | 网络 | `NetworkPolicy` 白名单（安全中心锁定项） | 测试通过 |
| 6 | 员工端存储 | SQLite WAL（会话、记忆、经历、索引） | `ConversationStore.cs:161` 等 |
| 7 | 会话持久化粒度 | 每条消息追加时就存库；结束时再按 id upsert 全部（04 R-05） | `Run.Messages.cs:38-52`、`AgentHost.cs:1484` |
| 8 | 断点 | `RunCheckpoint`（计划 + 最后的工具状态）；`HistoryRepair` 给没结果的调用补结果，保证下次请求合法（CLAUDE.md 不变量 4） | `AgentHost.cs:1102` |
| 9 | 文件改动可回退 | `write_file` 有备份和改动记录；没有 Gemini 那样的 shadow git 整体快照 | 03 文件 |
| 10 | 服务端审计链 | 有哈希链（`test_audit_chain.py` 通过） | — |
| 11 | **员工端审计上报** | **只在内存里排队**：每 20 秒一批，最多 5000 条；**连续失败 5 次就丢掉这一批**；退出时只等上报 1 秒（`AgentHost.cs:2223-2234`），1 秒内没发完、或者当时连不上服务器，剩下的就丢了；不落盘 | `Flyknit.Client/Services/AuditQueue.cs:18-92` |
| 12 | 服务端存储 | SQLite / PostgreSQL；`migrate.py` 只加不删 | Phase 1 |
| 13 | 配置下发 | `config_events` 进程内长轮询（25 秒）；**多进程 / 多实例部署时，事件只通知到同一进程里的连接**（员工端靠下一次轮询或启动时拉取兜底） | `client.py:222-232` |

---

## 4. 问题清单

| 编号 | 问题 | 严重度 | 状态 | 建议（未实施） | 验收标准 |
| --- | --- | --- | --- | --- | --- |
| S-01 | 员工端审计不持久：服务器连不上约 2 分钟（5 次 × 20 秒），或者程序退出时 1 秒内没报完，这段时间的审计记录永久丢失；而审计正是胖客户端架构下服务端唯一的事后补偿 | **P1** | Confirmed（代码） | 队列落盘（本机 SQLite 一张表，或追加写的 JSONL），上报成功后删除；失败只退避、不丢弃，按条数或天数设上限；4xx 才丢 | 断网 30 分钟后恢复，审计一条不少；重启后继续上报（单测 + 手测） |
| S-02 | 确认这一层在员工端执行，被篡改的客户端可以跳过 | P2（架构固有） | Confirmed | 不改架构。补偿：S-01 + 服务端对「高危工具调用」与「审计」做对账（按用量请求里的 tool_calls 抽检有没有对应的审计） | 后台能看到「有调用、没审计」的异常设备 |
| S-03 | `config_events` 是进程内的，多 worker 部署时推送不完整 | P3 | Confirmed | 文档写明单 worker；或者用数据库的 `updated_at` 版本号兜底（不引入 Redis） | — |
| S-04 | 没有整体文件快照，回退依赖单个文件的备份 | P3 | Fixed（C6 ④ 工作区快照，安全中心 `workspace_snapshots` 默认关） | 先观察需求；可以选用 shadow git（只用于开发者工具场景） | — |

## 5. 结论

**安全设计是本项目最扎实的部分**：
- 闸门顺序清楚、测试充分（本轮实际跑过 423 个相关测试，全部通过）；
- 注入有程序级硬防线；
- 关键约束没有只靠提示词的。

**最大的缺口在「事后」**：员工端审计不持久（S-01）。在胖客户端架构里，审计是服务端掌握员工电脑上发生过什么的唯一渠道，应该优先补上。

---

## 附：任务书点名的四个安全问题

| 问题 | 结论 | 证据 |
| --- | --- | --- |
| 浏览器能不能访问内网敏感地址 | **能，而且不问**：内网主机、私有 IP、没有点的主机名会直接打开（工厂内网系统是主要使用场景）；外部网站先问。风险在于：被注入的页面诱导 AI 打开内网管理页，借员工已登录的会话读取数据。缓解措施：注入污染模式下，除只读外每步都要确认（复核更正：`browser_open` 在污染模式下**也要确认**，见 `PromptInjectionGuard.StaysAutomaticWhenTainted`；只有阅读当前页面不拦）；提交类点击先问；密码不代填。**定为 S-05（P2，Probable）**：建议 IT 可配置「内网也要确认的地址段」，污染模式下打开内网也要确认 | `Browser/BrowserTools.cs:12-64`、`NetworkPolicy.cs:86,190` |
| MCP 工具权限是不是过大 | 外部写操作默认确认，`destructiveHint` 不能设为「以后自动」；员工自己加的连接器写操作每次都问（AlwaysAsk）；业务数据库只读，并且在服务端执行。**没有发现权限过大**；局限是工具读写的判定依赖连接器自己报的 hint，以及 IT 维护的只读名单 | CLAUDE.md 不变量 6；`test_user_connectors.py` 通过 |
| 审批记录能不能追溯 | 员工端每次确认、自动放行、阻止都进审计（含规则来源），服务端有哈希链；**但上报不持久**（S-01） | `AuditQueue.cs`、`test_audit_chain.py` |
| AI 审核员是不是被错误地当成了安全边界 | **没有**：默认关闭并锁定；Destructive、AlwaysAsk、密码代填、推送 / 建 PR 不交给它（`ActionReview.Eligible`）；只看员工原话和这一步，不看工具读到的内容；拿不准或出错时照旧问员工 | `Security/ActionReview.cs`；`AutoApprovalTests` 通过 |

### 三层边界分清楚

| 层 | 本项目里的实现 | 能不能被模型绕过 |
| --- | --- | --- |
| 模型判断 | 系统提示词里的规则、AI 审核员 | 能（所以都不是唯一防线） |
| 应用层策略 | CommandAnalyzer / Policy / Permissions / ApprovalStore / 注入污染模式 / 网络白名单 | 模型绕不过；员工端被篡改时能绕过（S-02） |
| 操作系统强制隔离 | **只有沙箱任务**（Docker 容器，默认关）和执行池；日常办事**没有** OS 级隔离（对照：Codex 用 Seatbelt / bwrap / Windows 沙箱，Claude Code 有 sandboxing） | — |

日常办事缺少 OS 级隔离是**和 Codex / Claude Code 的实质差距**。本项目用「确认 + 工作区 + 命令定级」补偿；在办公场景里，要操作的正是员工本人的文件和程序，OS 隔离的收益比研发场景低。暂不建议引入，记为 S-06（P3，设计取舍）。
