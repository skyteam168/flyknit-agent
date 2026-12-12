# 演示一遍，AI 学会

员工在 AI 浏览器或电脑上的程序（Windows / Mac）里正常操作一遍，FlyknitBuddy 录下「打开了哪里、点了什么、在哪一栏填了什么、选了什么」，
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

## 录制时（让员工一直知道在录）

录制提示由 Core 的 `IDemoIndicator` 定义、宿主 `Windows/DemoOverlay.cs` 实现，只负责「看得见」，不参与判断录什么；提示出错（`Safe` 包住）不影响录制本身。

- **红框**：框住正在录的窗口。桌面程序跟着前台窗口走（前台是 FlyknitBuddy 自己时框原来那个，桌面 / 任务栏不框，最小化时隐藏）；浏览器框 AI 浏览器窗口。框左上角写「● FlyknitBuddy 正在录制 · 窗口名」，暂停时变琥珀色「已暂停录制」。框线窗口鼠标点穿（`WS_EX_TRANSPARENT`）、不抢焦点。
- **控制条**：屏幕下方居中（菜单、工具栏大多在上面，放下面挡得最少），可拖开；显示录制中 / 已暂停、用时、步数、刚记下的一步，剩 5 分钟时提醒。按钮：暂停 / 继续、撤销上一步、完成、放弃（要点两次）。不抢焦点（`WS_EX_NOACTIVATE`），不在 Alt+Tab 里。
- **闪一下**：桌面程序记下一步时在那个控件的位置（UIA `BoundingRectangle`，物理像素）闪框和「第 N 步」；浏览器里由页面脚本在元素上闪。位置只认宿主 UIA 给的（`DemoEvent.Bounds` 是 `[JsonIgnore]`，网页发来的忽略）。
- **密码框提示**：浏览器里进到密码 / 一次性码 / 卡号字段时，旁边提示「这一格不会被录下来」。
- **倒数**：桌面程序开始前倒数 3 秒，FlyknitBuddy 主窗口最小化让开，倒数时可以取消（`demo.start` 返回 `cancelled`，界面不报错）；倒数期间不录。
- **结束**：控制条点「完成」、到 30 分钟、IT 关开关都会停，主窗口回到前台、直接进审阅步骤；点「放弃」清掉步骤。

暂停时 Core 不收任何步骤（`DemoRecorder.Add` 返回 null），捕获端也停：UIA 暂停前先把正在填的那一格报掉、暂停期间的事件不看；浏览器把页面录制脚本关掉。

审阅时员工可以调整步骤顺序、在步骤之间加说明（`kind: note`，写进草稿「（说明）…」；空的、像密钥的说明在 Core 丢掉）。

## 试跑和转正

存成技能后是「待验证」（`LearnedSkillStatus.Candidate`）。草稿页上可以 **让 AI 试一遍**（`features/demo/store.ts` `startTrial`）：

- 新开一个办事对话，发「用技能 X 试做一遍：…」。不是回放录下的动作：AI 照技能说明用平常的工具做，每一步照常确认；
- 输入框上方的对照条（`DemoTrialBar.vue`）列出录下的步骤，AI 做过的操作里按按钮名 / 格子名 / 网址 / 程序名对上的打勾（只是给员工看个大概；
  `browser_click` / `browser_type` 的结果里带上了元素名，方便对照）；
- 跑完员工判定：**没问题，转正**（`skills.setLearnedStatus` → `active`，不用等它自己攒成功次数；之后的自动降级规则照旧）、
  **有问题，改一下**（步骤放回审阅页，改完重新保存会存成新版本）、**加入定时任务**（打开定时任务页、填好「用技能 X 做：…」，
  录制时去过的网站填进「预先授权」，时间和权限员工看过再保存）。

录制时 Windows 桌面、任务栏本身的事件（「在『桌面』里选 XX」「切到 Program Manager」）不算步骤：
宿主按窗口类（Progman / WorkerW / Shell_TrayWnd）不录，Core 的 `DemoRecorder.IsShellNoise` 再挡一遍；打开的程序随后会记「切到 XX」。
「这件事叫什么」必须填（AI 靠它判断什么时候用），技能的「什么时候用」会带上用到的网站 / 程序。

## 结构（功能模块）

| 层 | 文件 | 做什么 |
| --- | --- | --- |
| Core | `Demonstrations/DemoRecorder.cs` | `DemoEvent` → `DemoStep`：合并连续输入、去掉重复（回车后的重复输入、点按钮后的提交、重复打开同一页面）、丢掉看不出点了什么的点击；最多 200 步、每项 200 字。`DemoPrivacy` 判敏感、认密钥 / 卡号、清理网址 |
| Core | `Demonstrations/DemoDraft.cs` | 按步骤写成中 / 越 / 英草稿（技能名、说明、正文、快捷指令）；可选让 AI 整理，整理后「员工自己填」的标记少了就不用整理结果 |
| Core | `Demonstrations/DemonstrationFeature.cs` | `IBridgeModule`：`demo.status/start/stop/cancel/pause/undo/draft/saveSkill/saveShortcut`，事件 `demo.step` / `demo.removed` / `demo.state`（带 `paused`、停止原因 `finished/discarded/timeout/disabled`）；最长 30 分钟（每秒检查，没有动作也会停）；界面传回的步骤再过一遍敏感过滤 |
| Core | `Browser/BrowserScripts.cs` `Recorder` | 注入 AI 浏览器的录制脚本：只听员工自己的（`isTrusted`）点击 / 修改 / 提交 / 回车；密码、一次性码、卡号字段**不取值** |
| 宿主 | `Windows/DemoOverlay.cs` | 录制提示：红框、控制条、闪框、倒数 |
| 宿主 | `Windows/BrowserWindow.cs` | 录制时打开 AI 浏览器窗口、员工接管，页面消息转给功能模块 |
| 宿主 | `Services/UiaDemoCapture.cs` | Windows UI 自动化：焦点、Invoke、选择事件；排除 FlyknitBuddy 自己；密码框（`IsPassword`）不取值 |
| 宿主（Mac） | `Mac/Services/MacDesktopDriver.Demo.cs` | Mac 辅助功能接口：只听的鼠标监听记下按下的位置，后台查那里是什么控件；每 0.3 秒看当前窗口和焦点（切窗口、输入框离开时内容变了才报）；排除 FlyknitBuddy 自己、程序坞和菜单栏系统图标、AI 自己发的点击；密码框（`AXSecureTextField`）不取值。要辅助功能权限 |
| Core | `Demonstrations/AxDemoRules.cs` | Mac 那边的判断规则（点到的控件记成「点」还是「选」、往外找几层、哪些系统程序不录），有单测 |
| 宿主 | `Services/AgentHost.Demonstrations.cs` | 录制来源 + 保存：技能走 `LearnedSkillLedger.Propose`（待验证，用得好才转正，和复盘学到的一样）；快捷指令进「我的快捷指令」 |
| Web | `features/demo/` | `store.ts`、`DemoPage.vue`：开始 → 录制中（用时、暂停 / 继续、撤销上一步、完成、放弃）→ 审阅（删步骤、调顺序、加说明、改说明和填的内容；敏感步骤不能填内容）→ 草稿 → 保存 |
| 服务端 | `services/security_settings.py` | 开关定义 |

保存时的错误码（界面翻译）：`invalid`（名字不合规 / 内容太短）、`exists`（同名）、`same:<技能名>`（和已有技能内容一样）。

## 验证

- `client/tests/Flyknit.Core.Tests/DemonstrationTests.cs`：敏感判断、网址清理、去重合并、草稿三语、AI 整理丢标记时退回、关开关停止录制、界面传回步骤再过滤；
- `DemonstrationControlTests`：桌面先倒数、倒数取消不开始；暂停时不记；撤销上一步；完成保留 / 放弃清掉；到时间没有动作也停；提示出错不影响录制；网页发来的位置被忽略；员工加的说明进草稿、像密钥的丢掉；
- `DemonstrationBrowserFixtureTests`：`Fixtures/demo/browser-events.jsonl` 是在真 Chromium 里跑录制脚本得到的事件（含密码框、回车提交、下拉选择），确认密码不出现在步骤里；
- 宿主（WPF / UI 自动化）只能在 Windows CI 编译，需要在员工电脑上实际录一遍验收。
- Mac 桌面程序录制：Mac 没有 Windows「按钮被按下」那样的事件，所以从员工按下鼠标的位置反查控件；只用键盘（Tab + 空格 / 回车）按的按钮记不到，填写和切窗口照常记。Mac 上没有红框和「闪一下」，只有屏幕下方的控制条。CI 自检在「文本编辑」里开着录填一次字（CI 机器焦点不一定对，记不到只写警告），真程序要在员工的 Mac 上录一遍。
