# 少弹确认：网页操作 + 定时任务预先授权

接 `docs/trusted-folders.md`（第 1、2 步）。员工反馈：定时总结邮件、做数据分析本来就是自动化任务，到点还要人一次次点「允许」；
没人点的话等 5 分钟按拒绝处理，任务做一半。

## 第 3 步：网页操作（`Browser/BrowserTools.cs` 的 `BrowserRisk`）

| 操作 | 以前 | 现在 |
| --- | --- | --- |
| 打开内网 / 当前站点 | 直接开 | 直接开 |
| 打开外部网站，完全权限 | 问 | **直接开**（IT 开了网络白名单时只有名单里的直接开，不在名单的照旧问，不改成拦截——浏览器以前不查白名单） |
| 打开外部网站，其他权限 | 问 | 问；可以选「以后打开这个网站不再问」（`ApprovalCandidate("browser_open", host)`，按完整主机名匹配） |
| 点提交类按钮 / 填完回车提交 | 问 | 问（完全权限也问；不能记成「以后自动」） |
| 填身份证、银行卡号 | 问 | 问 |
| 密码、验证码 | 不代填 | 不代填 |

「本任务内不再询问」以前按摘要算（`browser_click:点击网页元素`），点过一次等于整个任务所有网站的提交都不问；
现在判定带 `PolicyDecision.SessionKey`：提交、打开按 `browser:主机名`，个人信息另记 `browser-personal:主机名`。
AgentLoop 先看 `SessionKey`，没有再按 `SessionApprovals.KeyFor` 算。

## 第 4 步：定时任务预先授权（`Scheduling/ScheduleAuthorization.cs`）

建任务时勾「预先授权（到点不用等我确认）」：

- **工作区里的操作不再确认**：这次定时运行里工作区按 AI 专用文件夹算（`ToolContext.WorkspaceMarkedTrusted`），
  还要 IT 打开 `trusted_folders`、工作区本身是能标的位置（`TrustedFolders.Ineligible`）。
- **可以操作的网站**：主机名列表（最多 20 个，员工填网址也行，存成主机名；通配符、带空格、非 http(s) 的丢掉），
  进 `ToolContext.TrustedSites`：这些网站打开、点提交、填完提交不再问；个人信息照样问，密码照样不代填。
- **可以操作的桌面程序**：进程名列表（最多 20 个），进 `ToolContext.TrustedApps`：点击、填写、回车、保存不再问，
  「每一步都先确认」对它们不生效；删除 / 支付类按钮、Delete 键、关窗口照样问。程序还得在 IT 的允许名单里。详见 docs/auto-review.md。

运行时：

- 范围里的在判定时就是 Auto（审计原因写「预先授权的网站 …」/「AI 专用文件夹 …」）。
- 范围外还要确认的：到点自动跑时用 `UnattendedConfirmation`，**立刻跳过**（不再等 5 分钟），跑完把「有 N 个操作超出预先授权、
  需要你确认，已跳过：…」写进任务的 `LastSummary`。员工点「立即运行」时人在电脑前，范围外的照常弹确认。
- 授权只在那一次定时运行里有效：`ScheduleRunner` 开跑前 `SetRunAuthorization`、跑完 `ClearRunAuthorization`，
  员工之后在这个对话里接着聊不带它。权限照旧按任务里设的封顶（TaskGrant）。

放行不了的（无论有没有预先授权）：禁止规则、动态执行、工作区外的删除 / 高危命令、IT 工具规则要求每次确认的、
读到疑似提示词注入以后的操作（`AlwaysAsk`）、个人信息。

存储：本机 `scheduled_tasks.pre_authorization`（JSON，只加不删，老任务为空 = 没有预先授权）。
桥接：`schedules.save` / `schedules.list` 多一个 `authorization: { enabled, workspace, sites, apps }`，没传时保持原样（旧界面不传 `apps` 时也保持原样）。

测试：`PreAuthorizationTests`、`BrowserToolTests`、`ScheduleTests`、`AutoApprovalTests`。

员工打开了「自动审核」（docs/auto-review.md）时，范围外的确认先交给 AI 审核员，它判断放行的不再跳过；拿不准的照样跳过。
