# 演示一遍，AI 学会

员工在 AI 浏览器或 Windows 程序里正常操作一遍，FlyknitBuddy 录下「打开了哪里、点了什么、在哪一栏填了什么、选了什么」，
员工审阅、删改后存成**自己的技能**（AI 学会的技能）或**自己的快捷指令**。

三条底线：

1. **录下来的只是草稿。** 员工审阅、改完点保存才落盘；存的是给 AI 看的做法说明（`SKILL.md` 正文 / 快捷指令模板），**不会自动回放**录下来的动作。AI 以后照着做时，每一步照常走命令策略和确认。
2. **敏感输入不录。** 密码框、验证码、一次性码、银行卡号等只记「员工自己填」；像密钥 / 令牌 / 卡号的内容也当敏感；网址去掉用户名密码、`#` 后面和令牌类参数。
3. **只在员工电脑上。** 录制、整理、保存都在本机，不上传服务器；只有员工勾了「让 AI 帮忙整理」时，整理好的步骤文字（敏感处已是占位）经网关 `title` 场景发一次。

## 开关

安全中心 `demonstrations`（「演示一遍，AI 学会」），**默认关、锁定**，按全厂 / 部门 / 单台下发。关着时：

- 员工端左侧没有「演示一遍」入口；
- `demo.*` 桥接口除 `demo.status` 外都返回 `disabled`；
- 正在录的时候 IT 关了开关，下一次动作就停止录制。

## 结构（功能模块）

| 层 | 文件 | 做什么 |
| --- | --- | --- |
| Core | `Demonstrations/DemoRecorder.cs` | `DemoEvent` → `DemoStep`：合并连续输入、去掉重复（回车后的重复输入、点按钮后的提交、重复打开同一页面）、丢掉看不出点了什么的点击；最多 200 步、每项 200 字。`DemoPrivacy` 判敏感、认密钥 / 卡号、清理网址 |
| Core | `Demonstrations/DemoDraft.cs` | 按步骤写成中 / 越 / 英草稿（技能名、说明、正文、快捷指令）；可选让 AI 整理，整理后「员工自己填」的标记少了就不用整理结果 |
| Core | `Demonstrations/DemonstrationFeature.cs` | `IBridgeModule`：`demo.status/start/stop/cancel/draft/saveSkill/saveShortcut`，事件 `demo.step` / `demo.state`；最长 30 分钟；界面传回的步骤再过一遍敏感过滤 |
| Core | `Browser/BrowserScripts.cs` `Recorder` | 注入 AI 浏览器的录制脚本：只听员工自己的（`isTrusted`）点击 / 修改 / 提交 / 回车；密码、一次性码、卡号字段**不取值** |
| 宿主 | `Windows/BrowserWindow.cs` | 录制时打开 AI 浏览器窗口、员工接管，页面消息转给功能模块 |
| 宿主 | `Services/UiaDemoCapture.cs` | Windows UI 自动化：焦点、Invoke、选择事件；排除 FlyknitBuddy 自己；密码框（`IsPassword`）不取值 |
| 宿主 | `Services/AgentHost.Demonstrations.cs` | 录制来源 + 保存：技能走 `LearnedSkillLedger.Propose`（待验证，用得好才转正，和复盘学到的一样）；快捷指令进「我的快捷指令」 |
| Web | `features/demo/` | `store.ts`、`DemoPage.vue`：开始 → 录制中 → 审阅（删步骤、改说明和填的内容；敏感步骤不能填内容）→ 草稿 → 保存 |
| 服务端 | `services/security_settings.py` | 开关定义 |

保存时的错误码（界面翻译）：`invalid`（名字不合规 / 内容太短）、`exists`（同名）、`same:<技能名>`（和已有技能内容一样）。

## 验证

- `client/tests/Flyknit.Core.Tests/DemonstrationTests.cs`：敏感判断、网址清理、去重合并、草稿三语、AI 整理丢标记时退回、关开关停止录制、界面传回步骤再过滤；
- `DemonstrationBrowserFixtureTests`：`Fixtures/demo/browser-events.jsonl` 是在真 Chromium 里跑录制脚本得到的事件（含密码框、回车提交、下拉选择），确认密码不出现在步骤里；
- 宿主（WPF / UI 自动化）只能在 Windows CI 编译，需要在员工电脑上实际录一遍验收。
