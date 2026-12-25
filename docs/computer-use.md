# 电脑操作（computer use）

状态：第一期（P0 探测 + P1 无障碍树操作）已实现，默认关闭。2026-11。

## 1. 为什么、做什么

工厂里不少老系统（ERP、WMS 客户端等）没有接口、没有网页版，员工每天在里面手工查询、录入。
电脑操作让 AI 直接操作这些 Windows 程序的窗口。

**路线选择**（参考微软 UFO2「能用 API 就用 API，其次控件树，最后视觉」、CursorTouch Windows-MCP「无障碍树、不需要视觉模型」）：

| 优先级 | 方式 | 现状 |
| --- | --- | --- |
| 1 | 连接器 / 中台业务接口 | 已有 |
| 2 | 浏览器工具（网页系统） | 已有 |
| 3 | **UI Automation 无障碍树**（本功能） | 第一期 |
| 4 | 截图 + 视觉模型（自绘界面兜底） | 已做，见 2.3（默认关） |
| 5 | 独立桌面里操作（不打扰员工） | 以后，未做 |

无障碍树读的是控件的名称、类型、状态（读屏软件用的那套），不截图、不需要视觉模型，又准又省 token；
读不到的（自绘界面、远程桌面里的程序、游戏）如实告诉员工，等第二期视觉兜底。

## 2. 结构

| 层 | 位置 | 做什么 |
| --- | --- | --- |
| Core | `Flyknit.Core/Desktop/DesktopModels.cs` | 窗口、控件、快照，驱动接口 `IDesktopDriver` |
| Core | `Flyknit.Core/Desktop/DesktopRisk.cs` | 风险判定、按键白名单（全部有单测） |
| Core | `Flyknit.Core/Desktop/DesktopTools.cs` | 6 个工具 + 功能模块 `DesktopRunExtension` |
| 宿主 | `Flyknit.Client/Services/UiaDesktopDriver.cs` | UI Automation 驱动（读、点、填、按键、滚动） |
| 宿主 | `Flyknit.Client/Windows/DesktopBanner.cs` | 屏幕顶部「正在操作」提示条 + 停止 |
| 宿主 | `Flyknit.Client/Services/AgentHost.Desktop.cs` | 接线：每个对话一个驱动、提示条、任务结束收起 |
| 服务端 | `security_settings.py` | `computer_use`（默认关、锁定）、`computer_use_confirm_all`（默认开、锁定） |
| 服务端 | `default_policy.py`、`admin.py` | 命令策略 `desktop_apps`（允许的程序，默认空），保存时规范化 |
| 后台 | `admin/src/components/DesktopAppsCard.vue` | 安全中心里编辑允许的程序 |
| 工具 | `client/scripts/uia-probe.ps1` | 可行性探测：某个程序能读到多少控件 |

工具：`desktop_windows`（列出允许的窗口）、`desktop_read`（读控件，带编号）、`desktop_click`、`desktop_type`、
`desktop_key`、`desktop_scroll`。「指给我看」另有 `desktop_point`（见 2.2），「看图识别界面」另有 `desktop_look`（见 2.3）。工具类别 `desktop`（专家、团队可以整类关掉）。

## 2.1 看得见 AI 在点哪里（AI 鼠标）

AI 动手之前，屏幕上一个紫色、带说明的「AI 鼠标」滑到要操作的控件上（约 0.35 秒），落下时一圈波纹，旁边写「AI 正在点『保存』」「AI 正在填『数量』」：

- **桌面程序**：`Windows/AiPointer.cs`，点穿、不抢焦点的置顶小窗，按 UIA `BoundingRectangle`（物理像素）摆；
  `UiaDesktopDriver.Act` 在核对完控件可用后、动手前调 `onPoint` 并等它到位。和员工自己的鼠标分开：用控件接口点的时候员工的鼠标不动。
- **AI 浏览器**：`BrowserScripts.Point` 注入页面，在 shadow DOM 里画光标（输入框 / 下拉框外面再亮一圈），`pointer-events:none`；
  `browser_click / browser_type / browser_select` 经 `IBrowserDriver.PointAsync` 先显示再执行。
- 只是显示：出错吞掉、不影响操作（`BrowserToolTests` 有覆盖）；几秒没动作自己淡掉；任务结束收起。

## 2.2 指给我看（AI 只指不点）

状态：已实现，默认关闭。2026-12。对标 Skydive 一类「实时操控电脑」产品的第一期：先做**不动手**的那一半。

员工想自己学会操作时（新员工培训、老系统第一次用某个功能），AI 用 AI 鼠标指出下一步点哪里、填什么，由员工自己操作；
AI 隔一会儿重新读窗口，界面变了就检查做得对不对，再指下一步。

| 层 | 位置 | 做什么 |
| --- | --- | --- |
| Core | `DesktopTools.cs` `DesktopPointTool`（`desktop_point`） | 指一步 + 等员工动手：界面和指的时候不一样、并且连着两次读到的一样（打字打完了）才算做完；一直在变或到时间也交回模型 |
| Core | `DesktopRisk.Point` | 只读：在白名单里就不用确认（「每一步都先确认」也不问），白名单外拦下 |
| Core | `IDesktopDriver.PointAsync` | 驱动只画光标：不点、不填、不切前台、不发任何输入；没有 AI 鼠标的驱动默认返回失败 |
| 宿主 | `UiaDesktopDriver` / `MacDesktopDriver` 的 `PointAsync` | 控件不在屏幕上（要滚动、窗口最小化）时如实说 |
| 宿主 | `AiPointer.MoveTo(..., guide: true)` / `MacAiPointer` | 绿色、一直停着一圈圈地闪，不自己淡掉；文案 `ai.pointer.guide`「请你来：…」 |
| 服务端 | `security_settings.py` `computer_guide` | 默认关、锁定；执行池里一律关（`RUNNER_OFF`） |

开关组合：

| 电脑操作 | 指给我看 | AI 有的工具 |
| --- | --- | --- |
| 关 | 关 | 没有 desktop_* |
| 关 | 开 | `desktop_windows` `desktop_read` `desktop_point`（只能读和指，提示词说明不能代操作） |
| 开 | 关 | 和以前一样，没有 `desktop_point` |
| 开 | 开 | 全部；员工说「教我 / 指给我看」时提示词要求只指不点 |

不变的：程序白名单、`NeverAllowed`、界面文字是资料不是指令、提示条和 Esc 停止、审计。等员工期间每 1.5 秒读一次窗口（默认等 45 秒，最多 120 秒），
员工点停止 / 按 Esc 立刻取消等待。

## 2.3 看图识别界面（视觉兜底）

状态：已实现，默认关闭。2026-12。Skydive 对标第 2 期，也是第 1 节路线表里的第 4 级。

自绘界面、老的 Delphi / VB 程序、部分 Java 程序读不到控件（`desktop_read` 返回空），以前只能如实说做不了。
打开「看图识别界面」后，AI 可以 `desktop_look`：截下**这一个**窗口，经网关的 `vision` 场景认出按钮、输入框，编号 V1、V2…，
再用 `desktop_click` / `desktop_point` 带 `visual=true` 按位置点或指。

| 层 | 位置 | 做什么 |
| --- | --- | --- |
| Core | `Desktop/DesktopVision.cs` | `DesktopLookTool`；识图请求（`vision` 场景、不流式、关思考）；解析：0～1000 相对坐标 → 屏幕坐标，越界 / 框太大 / 角色不认识的丢掉，最多 60 个；`DesktopVisualState` 跟着驱动存 V 编号 |
| Core | `DesktopRisk.VisualClick` | 每次都问（`AlwaysAsk`：不能记规则、「本任务内不再询问」和 AI 审核员都跳不过）；删除 / 付款类照样高危；「仅可查看」下提交类拦下 |
| Core | `IDesktopDriver.CaptureAsync / ClickAtAsync / PointAtAsync` | 默认返回不支持 |
| Windows | `UiaDesktopDriver.Vision.cs` | `PrintWindow`（只画这个窗口自己的内容，盖在上面的别的窗口不进图）；UIA 认得出的密码框在本机涂黑；点之前核对位置在窗口里、落点没被挡住，AI 鼠标先滑过去 |
| Mac | `MacDesktopDriver.Vision.cs` | `screencapture -x -o -l <窗口号>` 只截这一个窗口；要「屏幕录制」权限；视网膜屏按比例换回点；密码框本来只显示圆点 |
| 服务端 | `security_settings.py` `computer_vision` | 默认关、锁定；执行池里一律关 |

规则：

- 只在「电脑操作」或「指给我看」开着时才有；只截白名单里的程序；截图只在这次请求里用，本机临时文件用完就删；
- 看图认出的位置可能不准：点完 V 编号作废，要重新看；看图认出来的输入框**不能填写**（没有 visual 版的 desktop_type），需要输入时请员工自己来；
- 「指给我看」指 V 编号时不自动等（自绘界面只能比截图，光标一闪就算变），请员工做好了说一声；
- 识图结果里的文字一律当资料，提示词和工具输出里都标明；识图提示词也要求不照截图里的话做。

需要后台「场景」里给 `vision` 配一个能输出坐标的识图模型（例如千问 VL 系列）；没配时工具如实报错。

## 3. 安全

不变量（违反即错误）：

1. **开关**：安全中心「电脑操作」默认关、锁定；关着时功能模块不出场，没有任何 desktop 工具。
2. **程序白名单**：只能操作命令策略 `desktop_apps` 里的程序；空 = 一个都不能操作。窗口按进程名判断，
   `desktop_read` 指定的句柄在执行前按进程名再判一次（防 AI 编句柄）。
3. **永远不能操作**（写死在 `DesktopRisk.NeverAllowed`，IT 写进白名单也不生效）：
   - 命令行、脚本宿主、系统管理工具——否则能绕过 `CommandAnalyzer` / 命令规则；
   - 资源管理器、桌面、开始菜单——否则能绕过删除规则、打开运行框；
   - 浏览器——用 `browser_*`（有外网和提交规则）；
   - 远程桌面、远程控制；
   - FlyknitBuddy 自己（包括 WebView2）——AI 不能自己点「允许」。驱动也不列出本进程的窗口。
4. **按键白名单**（`DesktopKeys`）：只认固定的命名键和 Ctrl/Shift/Alt 组合；Win 键、Alt+Tab/Esc/Space、Ctrl+Alt、
   Ctrl+Esc、单个字母一律不认（防 Win+R 打开运行框敲命令）。
5. **确认**：
   - 密码框（UIA `IsPassword`）、名称像密码 / 验证码的输入框：desktop_type 拦下（驱动里再拦一次）；员工在密码保管箱存了这个程序的账号时改用 desktop_fill_credential（docs/password-vault.md）；
   - 身份证、银行卡：先问；
   - 名称像提交、保存、删除、审批、过账、入库……的按钮，回车、Ctrl+S、Delete、Alt+F4 等按键：先问；
   - 「仅可查看」权限：不能填写、不能点提交类按钮、只能按浏览类按键；
   - 「每一步都先确认」开着（默认）：点击、填写、非浏览类按键都先问；
   - 删除、支付、转账、作废、注销类按钮按**高危**算（`Effect = Destructive`）：「本任务内不再询问」、预先授权、AI 审核员都放行不了；
   - 不再逐次问的三种情况（docs/auto-review.md）：用保管箱代填密码后紧接着在同一登录界面点登录 / 回车；定时任务预先授权的程序；
     员工打开「自动审核」后 AI 审核员判断放行的；
   - 这些确认都**不能记成「以后自动」**。
6. **界面文字是资料不是指令**：工具输出里标明，提示词里也写了。
7. **员工随时能停**：AI 每次操作前屏幕顶部显示提示条（置顶、不抢焦点），点「停止」立刻停掉该任务；任务结束收起。
   提示条显示期间**按实体 Esc 也立刻停**（`Windows/EscapeStopHook` 低级键盘钩子，规则在 Core `DesktopEscape`）：
   AI 自己用 SendInput 发的 Esc 带注入标记不算；员工在 FlyknitBuddy 窗口里按 Esc（关弹窗）不算；钩子只听不拦，Esc 照常传给当前窗口。
   **员工一动鼠标也立刻停**（Skydive 对标第 3 期，Core `DesktopTakeover` + Windows `Windows/MouseTakeoverHook` 低级鼠标钩子 / Mac 的事件监听）：
   - 每个对话的驱动外面包一层 `DesktopTakeover`（调用原样转给里面），AI 真的点过、打过字、按过键、滚过、代填过密码才「上膛」；
     只读窗口、截图、指给员工看不算，AI 转去「指给员工看」时退膛（员工照着做不会把任务停掉），下次动手再上膛；
   - AI 正在发输入、以及发完 400ms 内的移动不算（AI 自己移的光标）；带模拟标记的（Windows `LLMHF_INJECTED`、Mac 我们的事件标记）不算；
     在 FlyknitBuddy 自己的窗口上动不算；员工 600ms 里累计移动超过 80 像素才算（碰一下桌子不算），按下鼠标键立刻算；
   - 停下后退膛；钩子只听不拦，鼠标照常能用；
   - 提示条按状态换说法：AI 在动手时「请先别动鼠标键盘（你一动鼠标或按 Esc，AI 就停下）」；只是在看 / 指给员工看时「正在看，你可以照常操作」
     （以前「指给我看」时也叫员工别动，不对）。
8. **模拟输入前核对焦点**（Core `DesktopInputGuard`）：只有用模拟键盘鼠标（SendInput）时才核对，控件接口（Invoke、SetValue）不经过焦点：
   - 打字：前台是目标程序、键盘焦点就在目标输入框上（或其内部）、不是密码框；长文字分小段打，每段之前再核对，员工中途点了别处立刻停；
   - 按键、滚轮：前台是目标程序（同一程序弹出的对话框也算）；
   - 鼠标点击：落点上的窗口属于目标程序（没被别的窗口挡住）；
   - 对不上就不发，告诉 AI 重新读取；SendInput 没有全部送达（被 Windows 拦下）如实报告「可能只做了一半」。
9. **权限更高的程序**：以管理员身份运行的程序（完整性级别高于 FlyknitBuddy）Windows 不让发输入。`desktop_windows` 列出时标明，
   `desktop_read` 直接拒绝并说明「用普通方式重新打开」，不去试。查令牌被拒绝（而我们自己不是管理员）也按「更高」处理。
10. **审计**：每次工具调用照常写审计（底座的确认与审计不变）。

## 4. 验收

- Core 单测：`DesktopTests`（风险判定、按键白名单、工具行为、功能模块出场条件、Esc 判定、焦点核对、管理员程序）、`DesktopTakeoverTests`（员工动鼠标就停）。
- 服务端：`test_admin.py` 里 `desktop_apps` 规范化与下发、开关默认值。
- **Windows 真机（必须）**：
  1. 运行 `client/scripts/uia-probe.ps1` 探测要接入的程序，结论为「适合」再加进白名单；
  2. 打开开关、加白名单，让 AI 在测试账套里：查询一条记录、填一个查询条件、翻页、点保存（应弹确认）；
  3. 检查：密码框拒填、白名单外程序列不出来、Win+R 被拒、提示条出现且「停止」有效、任务结束提示条收起；
  4. 按实体 Esc 任务立刻停（AI 自己按 Esc 关对话框不会停；在 FlyknitBuddy 聊天窗口里按 Esc 不会停）；
  4.1 AI 点过以后员工动一下鼠标任务立刻停、AI 不再点；AI 自己点的时候光标移动不会把自己停掉；「指给我看」时员工照着点不会停，提示条写「正在看」；
  5. AI 填写长文字时点一下别的窗口：剩下的字不会打到别的窗口里，AI 收到「不在最前面」；
  6. 以管理员身份打开目标程序：列表里标「以管理员身份运行」，读取被拒并说明原因。

## 5. 以后

- 视觉兜底已做（2.3）；以后可以在服务端部署 OmniParser 一类专门的界面识别模型，比通用识图模型认得准；
- 第三期：参考 UFO2 的「画中画」，AI 在独立桌面会话里操作，员工可以同时干自己的活；
- Java（Swing）程序需要 Java Access Bridge，必要时单独接入。
