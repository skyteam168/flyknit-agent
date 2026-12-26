# 效果排行（技能 / 专家 / 团队用得好不好）

后台「运维 → 效果排行」：每个公司技能、专家、团队的**成功率、平均轮数、员工点踩的原因**。以前只有使用次数和回归评测，
看不出实际用起来效果怎样；有了这个，IT 知道先改哪个技能、哪位专家。

总开关在设置 `run_outcomes.enabled`，**默认关**；关着时员工端不上报，服务端上报接口什么都不存。

## 上报什么

员工端每轮办事（含定时任务、无人值守）结束时，`RunOutcomeFeature` 报一条（`POST /api/v1/client/outcomes`）：

| 字段 | 说明 |
| --- | --- |
| `message_id` | 这一轮回答的编号（同一台电脑上唯一；重报按最后一次算） |
| `expert_id` / `team_id` | 对话的专家、团队 |
| `skills` | 这一轮用过的技能：模型 `load_skill` 的，加上提示词里直接给了全文的（最多 20 个） |
| `stop_reason` | `AgentStopReason`：Completed / MaxSteps / TooManyFailures / Cancelled / Stuck / Failed / Budget |
| `budget_by_tokens` | 只在 `stop_reason` 是 Budget 时带：`true` = token 用完，`false` = 连续几轮没有新进展。服务端据此记成 `BudgetTokens` / `BudgetStalled`；老员工端不带，仍记 `Budget`（分不清）。看板每行给出 `budget_tokens` / `budget_stalled` / `budget_unknown` |
| `steps` / `tool_calls` / `tokens` | 轮数、工具调用次数、输入 + 输出 token |

员工点 👍 / 取消评价时宿主报评价；点 👎 时界面（`features/outcomes`）在回答下面问一句「哪里不好」，
选的原因（结果不对 / 没做完 / 没听懂 / 太慢绕路 / 操作不当 / 其他）和一句话经 `outcomes.rate` 报上去，不选也记一次 👎。

**不上报对话内容。** 服务端再收一道：

- 技能只留公司技能库里有的，专家只留已有的，团队只留 IT 和部门团队（员工自己学会的技能、个人团队不留名字）；
- 一句话最多 200 字，手机号、身份证号打码；
- 只能评自己电脑上报过的那一轮；点踩原因只认固定的几个。

## 怎么算

- **成功** = 正常做完（Completed）且员工没点踩；成功率 = 成功 / 次数；
- 平均轮数、平均工具次数、平均 token；没正常做完的次数；👍 / 👎；点踩原因计数；最近 5 条一句话；
- 每个列表上方有「全部任务」基准，后台比基准低 10 个点以上标红、高 10 个点以上标绿；
- 一轮用了多个技能时，每个技能各算一次。次数太少的成功率不可信，后台默认至少 5 次才排。

## 接口

- 员工端（`require_device`）：`GET /api/v1/client/outcomes/settings`（开没开、原因列表）、`POST /api/v1/client/outcomes`、
  `POST /api/v1/client/outcomes/{message_id}/rating`。
- 后台（`require_admin`）：`GET/PUT /api/v1/admin/outcomes/settings`、`GET /api/v1/admin/outcomes/board?kind=skill|expert|team&days=30`。

## 代码

- 服务端：`services/run_outcome_service.py`、`routers/run_outcomes.py`、表 `run_outcomes`；测试 `tests/test_run_outcomes.py`。
- 员工端：功能模块 `Flyknit.Core/Outcomes/RunOutcomeFeature.cs`（桥接方法 `outcomes.status` / `outcomes.rate`），
  宿主在记本机任务效果（`RecordRunStats`）时顺带上报；界面 `client/web/src/features/outcomes/`；测试 `RunOutcomeTests`。
- 后台：`admin/src/views/Outcomes.vue`。
