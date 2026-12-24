# Mac 端（开发中）

Mac 端在 `claude/macos-client` 分支上单独开发。Windows 端（`main`）的行为不变：凡是 Mac 专用的代码都按系统判断，Windows 上走的仍是原来那条路。

## 分工

| 部分 | Mac 上 |
| --- | --- |
| 服务端、管理后台、手机端 | 不用改（下发的命令策略里加了 Mac 的禁止规则，见下） |
| 聊天界面 `client/web` | 同一份，由 Mac 外壳承载；只加了 `macHost.ts`（Mac 的宿主通道） |
| Core `Flyknit.Core` | 大部分直接用；和系统相关的部分按下表换成 Mac 的实现 |
| 命令行 `flyknit`（`Flyknit.Cli`） | 装在 `FlyknitBuddy.app/Contents/MacOS/flyknit`，菜单栏「安装 flyknit 命令…」链到 `/usr/local/bin`（见 docs/cli-and-acp.md 第 5 节） |
| Windows 外壳 `Flyknit.Client`（WPF） | Mac 外壳 `Flyknit.Mac`（Photino），第 2 步做了第一版 |
| 安装、升级、运维代理 | 换成 Mac 的方式（pkg 安装包、签名公证、MDM 下发） |

## 第 1 步：Core 和命令行能在 Mac 上用（已完成）

| 系统相关的点 | Windows（不变） | Mac |
| --- | --- | --- |
| `run_shell` | PowerShell（默认）/ cmd | zsh（默认）/ bash，用登录 Shell（`-l`）以读到 Homebrew 的 PATH；没有 `LANG` 时补 `en_US.UTF-8` |
| 命令副作用分级 | `CommandAnalyzer` 原有规则 | `UnixCommandRules`：`sudo` 一律高危；`launchctl`、`diskutil`、`defaults`、`crontab` 等只有查询子命令算只读；`find -delete/-exec`、`sed -i`、`rsync --delete`、`cp -f` 算高危；反引号、`eval`、`<( )`、管道给解释器算动态执行（永远要确认、不能记成规则）；`2>&1`、`>&2` 不再被当成后台分隔符 |
| 禁止规则（`blocked_patterns`） | 原有 | 加了 `diskutil eraseDisk`、`csrutil disable`、`spctl --master-disable`、`dscl . -create`、`sysadminctl -addUser`、`launchctl bootout system`、关防火墙、`shutdown -h`、`reboot`、改 `/System` `/usr` 等。服务端 `default_policy.py` 和员工端 `default-policy.json` 同步 |
| 不能整个删的目录 | 原有（`no_delete_roots` / `protected_roots`） | 员工端写死（`CommandPolicy.MacNoDelete` / `MacSystemVolume`），只在 Mac 上生效：`/Users`、`/Applications`、`/Library`、`/Volumes`、`~/Documents` 等不能整个删；`/System`、`/usr/bin` 下面一律不许递归删。不放进共用策略，因为 Windows 上 `/bin` 会被当成 `C:\bin` |
| 本机加密（设备令牌、密码保管箱） | DPAPI（`dpapi:`） | 登录钥匙串里放一把随机密钥，值用 AES-GCM 加密（`keychain:`）；换账号、拷到别的 Mac 解不开 |
| 删除进回收站 | 回收站 | 废纸篓（`NSFileManager trashItemAtURL`，访达里能「放回原处」）；移不进去就报错，不会变成永久删除 |
| AI 专用文件夹不能标的位置 | 磁盘根、网络盘、系统目录、用户目录及第一层、AppData | 加上 `/System`、`/Library`、`/Applications`、`/usr`、`/private` 等系统目录，`/Volumes/<盘>` 根目录，网络盘（smbfs / afpfs / nfs），`~/Library` |
| 本机数据目录 | `%APPDATA%\Flyknit`、`C:\ProgramData\FlyknitBuddy` | `~/Library/Application Support/Flyknit`、`/Library/Application Support/FlyknitBuddy` |
| 系统标识（同一台电脑重新登录沿用设备记录） | 注册表 MachineGuid | 硬件 UUID（`ioreg` 的 IOPlatformUUID） |
| 提示词 | 「Windows 办公电脑」 | 「Mac 办公电脑」，并说明 run_shell 是 zsh、路径写 `/Users/…` |

验证：CI 的 `client-macos` 任务在 `macos-latest` 上跑 Core 全部单测（真的用 zsh 执行命令、真的读写钥匙串、真的移到废纸篓），并发布 Apple 芯片和 Intel 两份命令行、跑一次 `flyknit --version`。

## 第 2 步：Mac 外壳（第一版，在 CI 上编译、打包、启动过；还没在真人用的 Mac 上点过）

`client/src/Flyknit.Mac`，Photino.NET（Apache-2.0，用系统自带的 WKWebView，不带浏览器内核）。

**怎么和 Windows 共用代码**
- `Flyknit.Client` 的 `Bridge/` 和 `Services/` 直接编进 Mac 工程（csproj 里链接源文件），`AgentHost`、`WebBridge` 是同一份。
- 只有 Windows 能用的文件在 csproj 的 `WindowsOnly` 里排除，Mac 版在 `Flyknit.Mac/Mac/` 下有同名替身：通知（`osascript` 横幅）、提示音（`afplay`）、锁屏运行（`caffeinate -w`）、开机自启（`~/Library/LaunchAgents`）、废纸篓删除、麦克风（AudioQueue）、录电脑声音（音频抓取，14.2 起）、唤醒词（系统语音识别，只在本机识别）。
- `WebBridge` 用到的 `CoreWebView2`、`Dispatcher` 在 Mac 上是 `Mac/Compat` 里的同名兼容类，桥接代码不改。
- 共用文件里的改动都是 `#if MACOS`（Windows 编译结果不变），只有 `AppSettings` 的数据目录改成走 Core 的 `AppPaths`，Windows 上还是原来的目录。

**界面怎么加载、和宿主怎么通信**
- 界面文件走 `app://localhost/…`，只从程序自带的 `wwwroot` 里给，路径跳不出去（Core `HostChannel.StaticFile`，有单测）。
- 网页里 `macHost.ts` 把 Photino 的 `window.external.sendMessage / receiveMessage` 包成 `chrome.webview` 的样子，`bridge.ts`、`login/host.ts` 不用改。
- **通道口令**：WKWebView 里预览 HTML 用的 `allow-scripts` 沙箱 iframe 也能往宿主发消息，宿主分不出来源。所以每次启动生成随机口令，只放在主界面地址的 `fk` 参数里（页面读到就从地址栏抹掉），每条消息都要带，对不上宿主直接丢（Core `HostChannel.Open`，有单测）。Windows 照旧按消息来源地址判断。

**菜单栏图标和关窗留后台**（相当于 Windows 的托盘）
- 屏幕顶部菜单栏有 FlyknitBuddy 图标，菜单里有：打开、新建对话、设置、退出（三语，跟界面语言变）。有操作等你确认时，图标旁边显示个数。
- 点窗口的红色关闭按钮只是藏起来：任务、定时任务、手机派来的活照常跑。第一次藏起来时弹一条通知告诉员工去菜单栏找。点程序坞图标、Cmd-Tab 切回来、点菜单栏「打开」都能把窗口叫回来。
- 只有菜单栏「退出」才真的退出，还有任务在跑会先问。菜单栏图标没建成时，关窗就是退出，免得窗口藏起来找不回。
- 开机自启（`--silent`）只放菜单栏图标，不弹窗口。
- 实现：Photino 没有这些接口，`Mac/Native/ObjC.cs` 直接调 Objective-C 运行时（NSStatusItem、NSMenu、`orderOut:`、`[NSApp hide:]`、激活通知）。Photino 在 Mac 上不理会关窗回调里的「不要关」（CI 自检里窗口直接关掉、程序退出了），所以关窗是直接换掉窗口 delegate 的 `windowShouldClose:`；真退出时再交回 Photino 原来的处理。三样（找到窗口、接管关窗、菜单栏图标）缺一样就不藏窗口，关窗即退出，免得找不回。
- 验证：CI 用 `FLYKNIT_MAC_SELFTEST=1` 在真 Mac 上自检。它会检查菜单栏图标建成、全局快捷键注册上；模拟点关闭按钮，确认窗口藏起来、程序还在；从菜单栏「打开」，确认窗口回来；再按菜单栏里的「退出」（和 ⌘Q 同一条路），确认先问了；还检查编辑菜单里有复制、粘贴，以及悬浮球（见下）；本机文件服务起来了、令牌不对回 404、视频按范围读回 206、发给界面的地址换成了本机地址，拖入文件的钩子装上了（真从 Finder 拖文件、真播放视频拖进度条、PDF 预览没在 CI 里做过）。还没在员工的 Mac 上手动点过。
- **全局快捷键**：默认 ⌘⇧空格（Command+Shift+Space）切换主窗口。Windows 的 Ctrl+Alt+Space 在 Mac 上是系统「切换输入法」，所以 Mac 换了默认值（Core `Shortcuts` 按系统选，Windows 不变）；员工在设置里改过的照用。用 Carbon 的 `RegisterEventHotKey`，不要「辅助功能」权限。被别的程序占了会注册失败，日志里有记录，员工可以在设置里换一个。划词翻译（默认 ⌃⌥T）、截图提问（⌃⌥S）、录音纪要（⌃⌥R）、语音对话（⌃⌥V）的全局快捷键也都注册了，和 Windows 同一套默认键（Control+Option）。
- **Cmd+Q / 程序坞「退出」**：和菜单栏「退出」一样，还有任务在跑会先问。做法是接管 `applicationShouldTerminate:`，接管后要把 NSApp 的 delegate 重新设一次（AppKit 在设 delegate 时就记下它有哪些方法，后加的不会被调用，第一版就栽在这里）。员工按的先拒掉，交给我们的退出流程：问过、收尾（存设置、停后台服务、需要时重开）之后再放行 `terminate:`，不靠关窗退出（Photino 关掉最后一个窗口就直接结束进程，收尾代码走不到）。注销、关机、脚本发来的退出（带 Apple Event）不拦（拦了会卡住员工注销），收尾后直接放行。CI 自检触发菜单栏里真的「退出」菜单项（和按 ⌘Q 同一条路），回答「不退出」后程序和窗口都还在。
- **界面快捷键用 Command**：Mac 上默认值把 Ctrl 换成 ⌘：新建对话 ⌘N、搜索 ⌘K、设置 ⌘,、侧栏 ⌘B、预览 ⌘⇧B、字号 ⌘= / ⌘-、删除对话 ⌘⌫、全屏 ⌃⌘F；F2、Esc、回车这类不变。员工改过的照用；录快捷键时不让占 ⌘C / ⌘V / ⌘X / ⌘A / ⌘Z / ⌘Q / ⌘W / ⌘H / ⌘M / ⌘Tab / ⌘空格 这些系统键。界面上按键显示成 ⌘⇧⌥⌃ 符号，提示文字里的「Ctrl+」在 Mac 上显示成「⌘」（文案本身不改，Windows 不受影响）。
- **悬浮球**（`Mac/MacFloatingBall.cs`）：和 Windows 一样默认在右下角。单击打开 / 收起主窗口；拖动后吸到最近的左右边缘，位置存进设置（`BallLeft` = 左边，`BallTop` = 离主屏幕顶边的距离，和 Windows 一样从上往下量）；显示器变了、存的位置不在任何屏幕上时回到默认位置。右键或按住 Control 点出菜单：打开工作窗口、新建对话、隐藏到下次启动、停用悬浮球、退出。把文件拖上来就打开主窗口、加进附件（只收文件，不收文件夹）。任务在跑时外圈青色虚线转圈，只有一个任务且有计划时画完成比例的弧，有操作等确认时右上角琥珀色小点，全部暂停时停转、显示暂停标记；鼠标停上去的提示文字和 Windows 同一套。菜单栏图标菜单里多了「显示悬浮球」（带勾），停用后从这里打开。
  - 用原生 NSPanel（不抢焦点：点它不会把员工正在用的程序切走；浮在普通窗口上；每个桌面空间、全屏程序旁边都在；不进 Cmd-` 轮换），圆、光环、进度弧都是 Core Animation 图层，转圈由系统合成，不占我们的 CPU。
  - **任务面板**（`Mac/MacTaskPanel.cs`）：有任务在跑时鼠标停在悬浮球上 0.35 秒弹出，贴在球的左边或右边（看球在屏幕哪半边）。每个任务一块（最多 4 个）：标题（点了回到这个任务）、「已暂停 · 2/5 · 用时 · 正在做的事」、有计划时的进度条，按钮「暂停 / 继续」「停止」「插话」。插话展开输入框，回车 = 插话（AI 下一步就看到），「排到之后」= 这一轮做完再说；这一轮刚好结束时照常作为新的一句发出去，发不出去弹通知。鼠标离开球和面板 0.6 秒后收起，正在打插话时不收，Esc 收起。面板开着时每秒刷新用时。和 Windows 同一套文案和行为。
    - 原生 AppKit 控件（毛玻璃底、跟着系统深浅色；设置里选了浅色 / 深色就照设置）。弹出时不抢焦点；点「插话」时面板拿键盘焦点，但不把程序切到前台，员工原来的程序还在前面。
  - 对话浮窗：悬浮球菜单「打开对话浮窗」，主窗口缩成 420×640 贴在球的左边或右边（看球在屏幕哪半边）、底边对齐、置顶；之后从菜单栏、点悬浮球、快捷键正常打开时还原原来的大小、位置（原来是放大的就再放大）、置顶状态。鼠标停上去头像放大到 1.08 倍，拖文件上来 1.15 倍，和 Windows 一样。CI 自检检查放大 / 还原、浮窗大小和贴边、还原后大小对。
  - CI 自检检查：任务面板用两个假任务建出来、显示、块数对，展开插话框不出错，任务少了块跟着少，没有任务时收起，状态文字格式对（不连真的任务，暂停 / 停止 / 插话真的生效没在 CI 里测）；悬浮球建成并显示、位置在屏幕上、右键菜单有内容、切换状态不出错；收起主窗口后点悬浮球，主窗口回来；模拟拖一个文件上去，主窗口在。真鼠标拖动、吸边、右键弹菜单、从 Finder 拖文件没在 CI 里做过（CI 没有真鼠标），要在员工的 Mac 上试。
- **划词翻译**（`Mac/MacSelection.cs` 读选区，`Mac/MacTranslatePopup.cs` 浮窗）：在别的程序里选中文字，按 ⌃⌥T（设置里可改）或者悬浮球菜单「划词翻译」，鼠标旁边弹出浮窗：上面原文（能改，回车重新翻译、⇧回车换行），下面边出边显示译文；可以换目标语言（记住，下次默认）、复制译文、「在主窗口继续」转到翻译模式；点别处就关，📌 钉住后不关，Esc 关。翻译走服务端网关的 translate 场景，和 Windows 同一套逻辑（Core `SelectionTranslation`）和文案。
  - 读选区：先问系统的辅助功能接口（焦点元素的 AXSelectedText，不碰剪贴板）；读不到再模拟一次 ⌘C，读完把剪贴板每一项、每一种格式原样放回去（这期间员工自己又复制了别的就不覆盖）。⌘C 在终端里也是复制，不会中断程序。修饰键还按着时最多等 1 秒再发。
  - **要「辅助功能」权限**：两种办法都要员工在「系统设置 → 隐私与安全性 → 辅助功能」里允许 FlyknitBuddy。第一次按时系统会弹提示；没允许时浮窗照样弹出来（可以手动输入或粘贴），写明去哪里允许，并有「打开系统设置」按钮。注意：临时签名（ad-hoc）的程序每次更新后签名都变，系统会当成新程序，权限要重新勾一次——有了开发者账号正式签名后就不会了。
  - 正在输密码（系统「安全输入」开着）时不读选区也不发按键。选中的文字只发给自己的服务端翻译，不写日志。
  - 浮窗是不激活程序的浮动面板：浮窗拿键盘焦点打字，员工原来的程序还在前台，关掉后回到那里。
  - CI 自检检查：快捷键注册上；剪贴板拷下来、改掉、放回去后内容不变；按热键整条路走一遍浮窗能弹出来、能关；直接给一段文字时浮窗去翻译，假服务器连不上时显示「连不上服务器」。CI 上没有辅助功能权限，真正从别的程序读选区、模拟 ⌘C 没在 CI 里测，要在员工的 Mac 上试。
- **编辑菜单**：Photino 自带的菜单只有剪切、复制、粘贴、全选，没有撤销 / 重做，输入框里按 ⌘Z 没反应。启动时只补缺的项（三语），交给当前输入框处理。
- **资料库文件、视频预览、通知图片**（`Core/Platform/LocalFileServer.cs`，Mac 接线在 `Mac/MacLocalFiles.cs`）：Windows 靠 WebView2 拦截 `files.` / `media.` / `notices.flyknit.local` 这几个地址。Photino 在 Mac 上的自定义协议回调只能整块返回内容，没有状态码、不能按范围读（视频拖进度条要用），也不能边读边发，所以 Mac 改成程序自己在本机开一个只听 `127.0.0.1` 的小 HTTP 服务（端口随机）：
  - 地址是 `http://127.0.0.1:端口/随机令牌/files|media|notices/编号`。令牌每次启动重新生成（32 位十六进制，比较时间固定），不对一律 404；`Host` 头必须是 `127.0.0.1:端口`（防 DNS 重绑定，别的网页借域名打进来也读不到）；只接 GET / HEAD / OPTIONS；跨域只允许聊天界面自己（`app://localhost`）。能读到什么和 Windows 一样，只看宿主登记过的编号（资料库条目、本次会话登记过的媒体文件、通知附件），不能拿路径随便读盘。
  - 宿主发给界面的消息里把 `https://…flyknit.local/` 换成这个本机地址，界面发回来时再换回去，界面和 `WebBridge` 的代码不用改，Windows 不受影响。
  - Info.plist 加了 `NSAllowsLocalNetworking`，让 WKWebView 能读 `http://127.0.0.1`。
  - 资料库缩略图用系统自带的 `sips` 缩到 480 像素宽的 JPEG（300KB 以下的图直接用原图）。
- **拖文件进窗口**（`Mac/MacDrops.cs`）：WKWebView 里网页拿不到文件在磁盘上的路径，所以换掉 WKWebView 的 `performDragOperation:`，在交给网页之前先从拖放板读出真实路径记下来；网页发「拖进来了这几个文件（名字 + 大小）」时，宿主按名字和大小对回路径（文件夹只对名字），两分钟内有效、每条路径只用一次，然后和 Windows 一样交给附件流程。对不上的就当没拖进来，不会猜路径。
- **文件放进剪贴板**（`Mac/MacClipboard.cs`）：资料库里「复制」把文件地址放到系统剪贴板（NSPasteboard 写 NSURL），和访达里按 ⌘C 一样，之后在访达里 ⌘V 是拷贝文件，在微信、邮件里 ⌘V 是发文件；不读文件内容。CI 自检放两个文件（含中文和空格的文件名）读回来比对，再把剪贴板原样放回去；真粘贴到微信、邮件没在 CI 里试。
- **排版成图**（`render_image`，`Mac/Services/HtmlImageRenderer.cs`）：Windows 用隐藏的 WebView2，Mac 用屏幕外窗口里的 WKWebView 打开 AI 写的 HTML，截成 PNG（短图 2 倍清晰度、太长 1 倍、超过 16000 像素算画不了，和 Windows 一样）。
  - 不许连网：WebKit 内容拦截规则把除 `about:` / `data:` 以外的地址全拦掉，规则编译不出来就不画（宁可画不了也不放行）；页面最前面再加一条内容安全策略兜底（`Core/Images/HtmlSandbox.cs`，放在 `<!DOCTYPE>` 后面，免得排版走样）；用不落盘的数据存储（没有 Cookie、缓存）；不许脚本开新窗口。
  - WebKit 的完成回调要传 Objective-C block，`Mac/Native/ObjCBlock.cs` 造「全局 block」（系统 copy / release 是空操作），按地址找到 C# 回调。
  - CI 自检：画一个故意到处连网的页面（图片、fetch、XHR、外部样式和脚本、iframe、WebSocket、sendBeacon、跳转、prefetch、CSS 背景图，全指向自检开的本机端口），连接数必须是 0；PNG 尺寸是 2 倍、像素颜色对。
- **分享长图**（`MacMainWindow.CapturePageAsync`）：界面把长图挪到左上角后（`features/share/SharePoster`），Windows 用 DevTools 把页面撑到长图大小再截；WKWebView 没有 DevTools，就临时把网页视图改成长图的大小（顶边对齐，窗口外的部分看不见但截得到），用 `takeSnapshot` 截下来按倍率画成 sRGB 的 PNG，马上改回原来的大小（截图时界面会闪一下，Windows 也一样）。复制图片走 osascript 放 PNG 到剪贴板。CI 自检截一张比窗口还长的图（400×1500，2 倍）检查尺寸，并检查截完网页视图大小改回原样；真的在对话里选消息、保存 / 复制长图要在 Mac 上点一遍。
- **PATH**（`Core/Platform/LoginShellPath.cs`）：从访达、程序坞打开的程序 PATH 只有 `/usr/bin:/bin:/usr/sbin:/sbin`，MCP 连接器的 npx / uvx、语言服务、AI 的命令找不到 Homebrew、nvm 装的程序。和 VS Code 一样，启动时在后台问一次员工的登录 shell（`$SHELL -i -l -c`，只认 zsh / bash / fish / sh，否则用 `/bin/zsh`）它的 PATH，和登录窗口同时进行，建 AgentHost 之前等它（最多 5 秒，超时就用系统的）。
  - 只拿 PATH，不拿别的环境变量（员工 shell 配置里可能有 API Key、令牌）；只认绝对路径（相对路径、`.`、带 `..` 的项去掉）。登录 shell 的在前，再接原来的，最后补上存在的 Homebrew 目录。
  - 输出用标记包起来再取，`.zshrc` 打印欢迎词不影响；标准输入是空的，要等输入的配置不会卡住。员工的 shell 配置可以看环境变量 `FLYKNIT_RESOLVING_ENVIRONMENT=1` 跳过耗时的初始化。
- **内置终端**（`Core/Terminal/UnixPty.cs`）：编码模式底部的终端，Windows 是 ConPTY 里的 PowerShell，Mac 是伪终端里员工的登录 shell（`$SHELL`，只认 `/etc/shells` 里登记的，没有就用 `/bin/zsh`，带 `-l`，和打开「终端」App 一样读 `~/.zprofile`）。开关和 Windows 一样：只在 IT 打开开发者工具时能开，员工敲的命令不经过 AI、不进日志。AI 的后台命令（`run_shell` 后台跑的开发服务器之类）在 Mac 上也放进伪终端，带颜色、员工能往里敲字；AI 读到的还是去掉控制字符的纯文本，命令确认照旧。
  - 没用 forkpty：.NET 是多线程程序，fork 之后子进程要回到托管代码才能 exec，碰上垃圾回收就会卡死。改用 `posix_spawn`（子进程里不跑我们的代码）：新建会话、信号恢复默认（.NET 把 SIGPIPE 设成了忽略）、信号屏蔽清空、本程序的其他句柄不带过去。
  - 控制终端（Ctrl+C、后台任务要靠它）posix_spawn 设不了，所以先跑 `/bin/sh` 把伪终端重新打开一次再 exec 真正的 shell；参数都从 `"$@"` 传，不拼字符串。
  - 改窗口大小用 `ioctl(TIOCSWINSZ)`。它是可变参数函数，Apple 芯片上可变参数放在栈上，普通调用会传错，代码里单独处理了。
  - 关终端：给整个会话发 SIGHUP（和关掉「终端」窗口一样），2 秒后还在的强制结束。
  - 验证：Core 测试在 Linux 和 macOS CI（Apple 芯片）上真的起 shell：是终端、有控制终端、窗口大小、改大小、中文输入、Ctrl+C 打断前台程序、SIGPIPE 恢复默认、工作目录带空格、关终端后后台子进程一起结束、员工终端从打开到退出码。去掉「重新打开」或「信号恢复」这两步，对应的测试会失败（本地验证过）。Mac 程序的 CI 自检也在打包好的 .app 里开一次终端、敲命令看输出。vim、top 这类全屏程序和真键盘输入还要在员工的 Mac 上点一遍。

**麦克风**（语音输入、语音对话、录音纪要）：`Mac/Services/Audio/MacAudio.cs` 用系统自带的 AudioQueue（AudioToolbox 的 C 接口）直接要 16kHz 单声道 16 位，和 Windows 的 waveIn 版本对外一样，上层代码不用改。
  - 权限：第一次用时系统会弹「允许使用麦克风」，这次会提示员工点完允许再试一次；拒绝过的说明去「系统设置 → 隐私与安全性 → 麦克风」打开。Info.plist 里写了 `NSMicrophoneUsageDescription`（没有它系统会直接结束程序）。临时签名的版本每次装新版本可能要重新允许。
  - 语音对话的回声消除（`Mac/Services/Audio/MacVoiceProcessing.cs`）：用系统自带的语音处理单元（AudioUnit VoiceProcessingIO，FaceTime 用的同一套），从麦克风里减掉这台 Mac 外放的声音（AI 念的话），对外和 Windows 的 `AecMicAudioSource` 一样：第一次用时试一次，用不了（没权限、建不起来）就退回普通麦克风，语音控制层（VoiceGate）照旧在。它要求输出那一路开着，我们只送静音；它默认会压低别的声音（界面念的 AI 回答也算），macOS 14 起调成压得最少，更早的系统由系统定。系统接口在有的机器上会卡住不返回（CI 的虚拟机就是），所以试探放在后台线程、10 秒没结果就当用不了，开麦克风也限时 5 秒，卡住就这一句直接换普通麦克风接着录（员工看不到失败），这次运行以后都用普通麦克风。CI 虚拟机上试探能过、正式开会卡住，自检走的正是「换普通麦克风」这条路；真机的消除效果、AI 声音会不会变小，要在员工的 Mac 上外放试一次。
  - 唤醒词（`Mac/Services/Audio/MacWakeWordSpotter.cs`）：用系统自带的语音识别（Speech 框架），**强制只在本机识别**（`requiresOnDeviceRecognition`，声音不发给苹果、也不经过我们的服务端）。Windows 的识别器只认列表里的短语；Mac 的给的是自由文字，交给 Core 的 `WakePhrases.Match` 比对（去掉标点空格、晓 / 筱 → 小、菲 / 非 → 飞这类同音字），唤醒词同时作为提示词交给识别器。一次识别最长 50 秒或认到一次就重开，免得前面的话一直留着。开关、什么时候听、3 秒去重都和 Windows 共用 `VoiceFeature`。
    - 第一次打开会弹「允许语音识别」（Info.plist 写了 `NSSpeechRecognitionUsageDescription`，没有它系统会直接结束程序）；拒绝过的、没有麦克风权限的，原因显示在浮层齿轮里。
    - 这台 Mac 要有中文或英文的离线识别（「系统设置 › 键盘 › 听写」里加语言）；都没有就报用不了，不退回联网识别。界面语言优先，其次中文、英文。
    - 验证：Core 单测覆盖比对（同音字、标点、半句不算）；CI 自检只看授权状态和能离线识别的语言（不申请授权、不开麦克风），再按识别时的做法建一块声音缓冲区读回来（证明自己写的系统调用签名对）。真喊「你好小飞」要在员工的 Mac 上试。

**开会提醒**（录音纪要页的开关，默认关）：`Mac/Services/MeetingReminderWatcher.cs`。Windows 读注册表里「谁在用麦克风」，Mac 问系统音频（macOS 14 起的进程对象：哪些进程此刻在录音），拿到可执行文件路径交给 Core 的 `MeetingAppDetector` 认（按最外层的 .app 认：腾讯会议、钉钉、Teams、Zoom、飞书、Lark、企业微信、VooV，包里的辅助进程算外面那个程序）。不录音、不要额外授权。提醒是系统横幅，Mac 的通知点了回不到程序，所以文字写「打开录音纪要」。14 以前的系统查不到，开关打开了也不提醒。
  - 验证：Core 单测覆盖认名字；CI 自检在自己录音时查一次，必须查到自己（证明接口对），平时的查询不算自己。真开腾讯会议 / 钉钉看提醒要在员工的 Mac 上试。

**录电脑正在播放的声音**（录音纪要里会议对方说的话；语音对话的「说话打断」也用它分辨回声）：`Mac/Services/Audio/MacSystemAudio.cs`，用 macOS 14.2 起系统自带的音频抓取（Core Audio process tap），不装虚拟声卡、不要「屏幕录制」权限。
  - 做法和苹果示例一样：建一个抓全部播放声音的 tap（只本程序看得见），挂到只给本程序用的聚合设备上读输入，换成 16kHz 单声道 16 位，和 Windows 的环回录音对外一样。
  - 权限：第一次开始录时系统问「允许录制系统音频」（Info.plist 的 `NSAudioCaptureUsageDescription`）。拒绝了系统只给静音、不报错，也没有公开接口能查到——录出来对方没声音时，去「系统设置 → 隐私与安全性 → 屏幕与系统录音（系统录音）」打开 FlyknitBuddy。
  - 14.2 以前的系统：用不了，录音纪要只录麦克风，和以前一样。
  - 验证：CI 自检在打包好的 .app 里建 tap、开始、停下、再开、拆掉，不能出错。CI 机器上建录音设备 /「开始」这一步系统一直在等授权（没人点允许）、不返回，自检只记一条警告，所以 CI 只证明建 tap 没问题；真的录到声音要在员工的 Mac 上点一次允许再试。会议软件里的声音能不能录到，要在员工的 Mac 上试一次。
  - 验证：CI 自检只确认找设备、查权限不会崩（CI 机器没有麦克风）；真录音要在员工的 Mac 上试一次。

**访达右键菜单**（对应 Windows 资源管理器右键菜单）：macOS 的「服务」，`Mac/MacServices.cs` + `pack-app.sh` 里 Info.plist 的 `NSServices`。
  - 右键文件：「发给 FlyknitBuddy 提问 / 用 FlyknitBuddy 总结 / 用 FlyknitBuddy 翻译」（多选文件进同一个对话）；右键文件夹：「在这里用 FlyknitBuddy 办事」（加进工作区）。菜单项多时系统收进「服务」子菜单。处理和 Windows 一样（界面收到 `shell.request`）。
  - 文字跟系统语言（`*.lproj/ServicesMenu.strings`，三语和 Core 的 `ExplorerMenu.Label` 一样），不跟程序里选的界面语言。
  - 和 Windows 的区别：菜单项写死在 Info.plist 里，设置里关掉「右键菜单」时菜单还在、点了不做事；要隐藏去「系统设置 → 键盘 → 键盘快捷键 → 服务」。访达里在文件夹空白处右键没有「在这里办事」（服务要先选中东西）。
  - 程序没开着时点菜单，系统会先把程序打开，界面加载好再处理（最多等 20 秒）。
  - 验证：CI 自检确认打包好的 .app 里登记了四项、方法名对得上，并像访达那样把文件放在一块剪贴板上调登记的方法，收得到「总结」请求。访达里菜单能不能出现、点了能不能开对话，要在员工的 Mac 上试（新装的程序可能要注销一次系统才刷新服务菜单）。

**分享链接**（`flyknit://share/编号`，对应 Windows 的 `ShareLinkRegistration`）：`Mac/MacUrlHandler.cs` + Info.plist 的 `CFBundleURLTypes`。同事在浏览器里点「在 FlyknitBuddy 中打开」，系统拉起（或切到）程序，界面好了以后打开这份分享（刚被拉起时最多等 20 秒）。
  - Mac 不传启动参数，而是发「打开网址」的 Apple Event：`NSAppleEventManager` 直接登记，同时给 NSApp 的 delegate 加 `application:openURLs:`，两条路都接，同一个链接 2 秒内只处理一次。被链接拉起时事件在程序开始跑之后才到，所以窗口建好时就登记。
  - 和 Windows 一样只认 `flyknit://share/编号`（Core `ShareFeature.FromArgs`），别的 flyknit:// 链接不处理。
  - 验证：CI 自检确认 Info.plist 登记了协议、直接交进来的链接能认出编号、不认识的不处理，再用 `open` 让系统打开一次（CI 上系统不一定交给这一份程序，收不到只记警告）。在浏览器里点链接要在员工的 Mac 上试。

**AI 浏览器**（`browser_*` 工具）：`Mac/MacBrowserWindow.cs`，一个看得见的窗口，里面是系统自带的 WKWebView。和 Windows 一样要 IT 在安全中心打开「浏览器操作」（默认关），只在办事对话里有。
  - 页面里跑的脚本（读页面、点击、填写、AI 鼠标、遮罩、密码代填的网站 / 密码框核对）和 Windows 共用 Core 的 `BrowserScripts`；工具的风险判定和确认在 Core 的 `BrowserTools`，Mac 这边不碰。
  - 工具栏：后退 / 前进 / 刷新 / 地址栏（只开 http / https）/「接管」「交还给 AI」；AI 操作时网页上有遮罩，员工点「接管」后 AI 下一步等员工交还（共用 `BrowserControl`）。
  - 网页发消息：WKWebView 没有 WebView2 的 `window.chrome.webview`，页面开始时注入一个垫片转给 WebKit 的 messageHandlers。网页自己的脚本也能发（Windows 一样），所以只认「接管」和「页面结构好了」两条。
  - 登录状态存在系统默认网站数据里（和 Safari 分开），关窗只是隐藏。网页要摄像头 / 麦克风一律拒绝；`target=_blank` / `window.open` 在同一个窗口里打开。
  - Info.plist 加了 `NSAllowsArbitraryLoadsInWebContent`：内网 http 系统要能打开（和 Windows 一样），只放开网页内容，程序自己的请求照旧只放行本机 / 局域网。
  - 演示录制（「演示一遍，AI 学会」的网页部分）：和 Windows 共用录制脚本 `BrowserScripts.Recorder`，开始后浏览器归员工、AI 不能操作，状态栏写「正在录制」；屏幕下方有浮动控制条（`Mac/MacDemoHud.cs`：录制中 / 已暂停、用时、步数、刚记下的一步，暂停 / 撤销 / 完成 / 放弃，放弃要点两次）。录下的只是草稿，员工审阅后存成技能（待验证）或快捷指令，不回放；密码框不录。Windows 的「框住正在录的窗口」在 Mac 上没有。
  - 验证：CI 自检在打包好的 .app 里起一个本机小网页，打开、读元素、填输入框、点链接跳到第二页、截图，再从网页里发「接管」消息，确认控制权切到员工；开始录制后检查页面里有录制脚本、网页报上来的一步收得到、控制条显示 / 收起。录制脚本只认员工真实的点击（`isTrusted`），CI 上没法真点，真录一遍要在员工的 Mac 上试。真网站（登录、下拉框、弹窗）要在员工的 Mac 上点一遍。

**桌面程序的演示录制**（「演示一遍，AI 学会」的程序部分，`Mac/Services/MacDesktopDriver.Demo.cs` + Core `Demonstrations/AxDemoRules.cs`）：和 Windows 一样先倒数 3 秒、主窗口让开，屏幕下方是同一个控制条。用辅助功能接口看员工做了什么，不操作、不截图：
  - 点：只听不改的鼠标监听记下按下的位置，后台查那里是什么控件，往外最多找 4 层（点到按钮里的字算点了按钮），记「点 XX」；表格 / 列表的行、下拉框里的选项记「在 XX 里选 YY」；点到空白处、正文文字不记。
  - 填和切窗口：每 0.3 秒看一眼当前窗口和焦点，换了窗口记「切到 XX」，焦点离开输入框时内容变了才记「在 XX 里填 …」；密码框（`AXSecureTextField`）只记「员工自己填」，不读内容。
  - 不录：FlyknitBuddy 自己（含控制条）、程序坞、菜单栏右边的系统图标、控制中心、通知、聚焦搜索；AI 自己发的点击带标记，也不算。
  - 要辅助功能权限（和电脑操作同一个）：没打开时开始录制直接告诉员工去「系统设置 → 隐私与安全性 → 辅助功能」打开。
  - 和 Windows 的区别：只用键盘按的按钮（Tab + 空格）记不到；没有红框和「闪一下」。
  - 验证：Core 单测覆盖判断规则；CI 自检在「文本编辑」里开着录填一次字，看能不能记到（CI 上焦点不一定对，记不到只写警告）。ERP、微信这类真程序要在员工的 Mac 上录一遍。

**电脑操作**（`desktop_*` 工具）：`Mac/Services/MacDesktopDriver.cs`，用系统的辅助功能接口（AXUIElement，VoiceOver 读的那棵树）读控件、按编号点击 / 填写 / 按键 / 滚动，不截图。和 Windows 一样要 IT 在安全中心打开「电脑操作」（默认关），只能操作命令策略 `desktop_apps` 里的程序。
  - 权限：员工要在「系统设置 → 隐私与安全性 → 辅助功能」里打开 FlyknitBuddy。第一次列窗口时系统会弹提示；没打开时工具直接告诉 AI 去哪里开，不会去试。临时签名的版本每次装新版本要重新打开。
  - 程序名：IT 名单里填的是 Mac 程序的可执行文件名（「Microsoft Excel」「WeChat」，带不带 .app 都认）。终端类、访达、系统设置、活动监视器、钥匙串、脚本编辑器、快捷指令、安装器、远程控制、浏览器（Safari / Chrome / Edge）、FlyknitBuddy 自己永远不能操作，IT 也打不开（Core `DesktopRisk.NeverAllowed`）。
  - 按键：AI 写的 Ctrl 按 ⌘ 发（Ctrl+S 就是 ⌘S），也认 Cmd / Option 的写法；⌘Tab、⌘空格、⌘⇧Q、⌘⌥ 组合拦下；⌘Q、⌘Delete 和保存 / 删除类一样先问（Core `DesktopKeys` / `DesktopRisk.Key`，有单测）。
  - 和 Windows 一样：能用控件自己的「按下」/ 直接设值就不动键盘鼠标；要模拟键盘鼠标前核对前台程序、键盘焦点、落点没被挡住，对不上就不发；密码框不读值、不填。
  - 安全提示：AI 操作时屏幕顶部有提示条（`MacDesktopBanner`），员工点「停止」或按实体 Esc 立刻停掉这个任务。Esc 用只听不改的键盘监听，AI 自己发的 Esc（带标记）、员工在 FlyknitBuddy 里按的 Esc 不算。
  - AI 鼠标（`Mac/MacAiPointer.cs`）：点 / 填控件前，一个紫色光标从上一个位置滑到控件上、落下一圈波纹，旁边写「AI 正在点『保存』」；和员工自己的鼠标分开，窗口点穿、不抢焦点，3.5 秒没动作自己淡掉，任务结束收起。AI 浏览器里的光标是页面脚本画的，和 Windows 共用。
  - 验证：Core 单测覆盖 Mac 的按键和程序规则；CI 自检检查 Esc 规则、提示条显示 / 收起、AI 鼠标滑到的位置和收起，CI 机器给了辅助功能权限时还会真的打开「文本编辑」，列窗口、读控件、填文字再读回来。ERP / 微信这类真程序要在员工的 Mac 上点一遍。

**截图提问**（`Mac/MacScreenCapture.cs`）：悬浮球菜单、菜单栏菜单「截图提问」或 ⌃⌥S。先藏起悬浮球和主窗口，用系统自带的 `screencapture -i`（和 ⌘⇧4 一样的十字框选，按空格可以选窗口，Esc 取消），截下来的图放在本程序临时目录，作为附件开新对话（界面收到 `screenshot.taken`，和 Windows 同一条路）。IT 在安全中心关了「截图提问」时入口不显示、热键提示「管理员已关闭」。
  - 要「屏幕与系统录音」权限（没有时系统只给桌面背景）：先用 `CGPreflightScreenCaptureAccess` 查，没有就请求一次并通知员工去「系统设置 → 隐私与安全性 → 屏幕与系统录音」打开。临时签名的版本每次装新版本要重新打开。
  - 验证：CI 自检确认热键注册上、查权限不崩；真框选要在员工的 Mac 上试。

**打开程序**（`open_app`，`Mac/Tools/MacOpenAppTool.cs`）：工具名、参数和 Windows 一样。按名字在「应用程序」文件夹（含一层子文件夹、`~/Applications`）里找 .app，认常说的中文名（微信、钉钉、飞书、讲演、文稿、表格、备忘录……），也认 IT 配的别名；文件、文件夹、网址用默认程序打开。一律经 `/usr/bin/open`（参数逐个传）。
  - 启动规则在 Core `Security/MacLaunchRisk.cs`（有单测）：网址、普通文件、「应用程序」里的普通程序直接开；`.command / .tool / .sh / .scpt / .workflow` 这类打开就执行的走脚本规则（只读权限不让跑、完全权限自动、其余确认）；`.pkg / .dmg / .mobileconfig` 这类装软件 / 改系统的、终端 / 脚本编辑器 / 系统设置 / 钥匙串 / 远程控制这类程序、不在「应用程序」文件夹里的程序（多半是刚下载的）每次确认、不能记成规则。
  - Mac 上不传启动参数（`open -a 终端 某个脚本` 就等于运行脚本）；要用某个程序打开文件，name 直接填文件路径。
  - 验证：Core 单测覆盖规则；CI 自检确认注册的是 Mac 版、打开终端要确认。真打开微信、Excel 要在员工的 Mac 上试。

**Keynote 讲演 / Pages 文稿 / Numbers 表格**：装了任意一个 iWork App 时，AI 能直接读 `.key / .pages / .numbers`（`read_document`），能用 `convert_document` 在 Office 和 iWork 之间互转、导出 PDF（员工说「做个讲演」时先生成 PPT 再转成 Keynote）；预览面板显示文件自带的封面图。交给 App 自己打开、另存（AppleScript，第一次要允许「自动化」权限）。细节见 `docs/office-documents.md`。真转换要在装了 iWork 的 Mac 上试（CI 机器没装）。

**登录**（`Mac/MacLogin.cs`）：同一个 `login.html`，两种登录和 Windows 对应：
  - **开通包 + 指纹确认**（推荐，不用联网、手机、通讯软件）：IT 在后台「员工端版本 → 下载员工端安装包」选「Mac（Apple 芯片 / Intel）开通包」，下到的 zip 是最新发布的 Mac 版 + `FlyknitBuddy.app` 旁边一个 `双击开通.flyknit`（服务器地址 + 一张新的安装凭证，和 Windows 安装包同一张凭证表，能看用了几台、随时停用）。Mac 程序包里不能塞文件（一改签名就坏），所以开通信息放在旁边。员工把程序拖进「应用程序」，双击开通文件：Info.plist 的 `CFBundleDocumentTypes` 认领 `.flyknit`，系统走 `application:openURLs:` 交来 file:// 地址（`MacUrlHandler.OnProvisionFile`），内容有效就存成数据目录里的 `flyknit.provision.json`（Core `Provisioning.Import`，只认 http(s) 地址 + 凭证、64KB 以内，无效的不覆盖原来的），登录页重新加载成「用这台 Mac 的账号 张三 登录」。点登录先由系统确认本人（LocalAuthentication `LAPolicyDeviceOwnerAuthentication`：有触控 ID 按指纹，没有输开机密码；系统自己的框，密码我们拿不到），再用凭证注册，后台登录方式记 `mac`。以后令牌失效、退出再登录，点「登录」按指纹就行。已经登录时再双击开通文件只把窗口拿出来、提示不用再开通。
  - **产品页下载**：打开了「产品页下载」时，产品页在 Mac 浏览器上把主按钮换成 Mac 版，步骤换成 Mac 的三步；下到的是同样的开通包，带产品页专用凭证（`/api/v1/public/download?platform=macos-arm64|macos-x64`，按版本 + 凭证 + 芯片缓存，Windows 和 Mac 的缓存互不清掉）。`/api/v1/public/release` 多了 `mac`（发布了的芯片和版本）；只发了 Mac 版也能开放下载。分不出芯片（Safari 永远报 Intel），页面上写了怎么看「关于本机」。
  - **服务器地址 + 注册密钥**：没有开通包时用，和以前一样。
  - 服务端：`login_method=mac` 和 Windows 本机账号一样，信任来自安装凭证（不带凭证不能用），系统确认只证明是这台 Mac 的主人在操作。
  - 验证：服务端测试覆盖开通包里的文件位置（.app 套一层文件夹也跟着放）、两种芯片分开、没发布不发凭证、用凭证按 mac 登录、吊销后登录不了；Core 单测覆盖导入开通文件（无效、太大、坏的不覆盖好的）；CI 自检确认 Info.plist 认领了 .flyknit、交给 delegate 的开通文件能收到（已经登录时不改开通信息）、别的文件不管，再让系统真打开一次，并查系统确认能不能用。真双击开通文件、按指纹要在员工的 Mac 上试。

**第一版里 Mac 上没有 / 用不了的**（界面上按已有逻辑显示为不可用，或者点了没效果）
- 系统通知只有横幅，没有「允许 / 拒绝」按钮，点通知也不会回到任务；确认要回窗口里点。

**打包**：CI 的 `client-macos` 任务构建聊天界面，版本号是 `0.1.<第几次运行>`（每次打包加一，看得出员工装的是哪一版），zip 名和 `publish-mac.sh` 一样（`FlyknitBuddy-版本-macos-arm64.zip`，后台上传时自动选好系统），发布 Apple 芯片和 Intel 两份，用 `pack-app.sh` 装成 `FlyknitBuddy.app`，启动 20 秒确认没崩、日志没有错误，然后上传 zip。仓库 Secrets 里配了公司的 Developer ID 证书就正式签名并公证，没配就临时签名（ad-hoc），见下面「正式签名与公证」。

**临时签名版怎么装**（从网上、聊天软件、邮件下载的都会被 Gatekeeper 拦，提示「无法验证开发者」）：
1. 解压 zip，把 `FlyknitBuddy.app` 拖进「应用程序」。
2. 双击打开一次，被拦后点「完成」。
3. 打开「系统设置 → 隐私与安全性」，往下翻到「已阻止使用 FlyknitBuddy」，点「仍要打开」，输入开机密码。macOS 14 及更早的版本也可以在访达里右键 → 「打开」。macOS 15 起右键打开不再管用，只能走系统设置。
4. 之后就能正常双击打开了。每次装新版本都要重复一遍。

IT 批量装可以在终端里去掉下载标记，员工就不用自己点了：`xattr -dr com.apple.quarantine /Applications/FlyknitBuddy.app`。

临时签名的限制：每次升级都要员工（或 IT）重新放行；系统通知不能带按钮；以后接 MDM 统一下发、自动升级，都需要 Developer ID 签名并公证。

**正式签名与公证**（有苹果开发者账号时；`pack-app.sh` + `notarize-mac.sh` + `FlyknitBuddy.entitlements`）

签了名、公证过的包，员工下载后双击就能打开，不再提示「无法验证开发者」；升级后辅助功能、屏幕录制这些授权也不用重新打开。

- 签名：设了 `MAC_SIGN_IDENTITY`（钥匙串里的证书名）时，`pack-app.sh` 由里到外给包里每个可执行文件、动态库签名，最后签整个 .app，打开强化运行时（公证必须）。强化运行时要放开的几项在 `FlyknitBuddy.entitlements`：.NET 的即时编译、麦克风、让 Keynote / Pages / Numbers 转换文件；不多放。没设就照旧临时签名。
- 公证：`notarize-mac.sh` 把 .app 交给苹果（`notarytool submit --wait`），通过后用 `stapler` 把结果钉在 .app 上（员工离线也能打开），再用 `spctl` 核对一遍；没通过就打出苹果给的原因并失败。公证账号三选一：钥匙串里存的账号（`MAC_NOTARY_PROFILE`）、App Store Connect API 密钥（`APPLE_API_KEY_PATH` + `APPLE_API_KEY_ID` + `APPLE_API_ISSUER`）、Apple ID + App 专用密码（`APPLE_ID` + `APPLE_APP_PASSWORD` + `APPLE_TEAM_ID`）；都没设就只签名不公证。

**第一步：准备证书**（一次就行，在一台 Mac 上做）
1. 登录 developer.apple.com → Certificates → 「+」→ 选 **Developer ID Application**（不是 Apple Development / Mac App Distribution），按提示用「钥匙串访问 → 证书助理 → 从证书颁发机构请求证书」生成请求文件上传，下载证书双击装进钥匙串。
2. 在「钥匙串访问 → 我的证书」里找到「Developer ID Application: 公司名 (TEAMID)」，右键「导出」成 `.p12`（要连私钥一起导出，设一个导出密码）。
3. 公证账号（任选一种）：
   - App 专用密码：appleid.apple.com → 登录与安全 → App 专用密码，生成一个；Team ID 在 developer.apple.com → Membership 里看。
   - 或 API 密钥：appstoreconnect.apple.com → 用户和访问 → 集成 → App Store Connect API，新建一个（权限选 Developer），下载 `.p8`（只能下一次），记下 Key ID 和 Issuer ID。

**没有 Mac，用 Windows 准备证书**（只能交给 GitHub 打包；`publish-mac.sh` 只能在 Mac 上跑）：在一个单独的文件夹（不要放在代码目录里）右键「Open Git Bash here」：
```bash
openssl genrsa -out flyknit.key 2048
openssl req -new -key flyknit.key -out flyknit.csr -subj "/emailAddress=邮箱/CN=公司名/C=CN"
# 网页上建 Developer ID Application（G2 Sub-CA）证书，上传 flyknit.csr，下载 developerID_application.cer；
# 再从 apple.com/certificateauthority 下载「Developer ID - G2」（DeveloperIDG2CA.cer），放进同一个文件夹
openssl x509 -inform DER -in developerID_application.cer -out cert.pem
openssl x509 -inform DER -in DeveloperIDG2CA.cer -out ca.pem
openssl pkcs12 -export -inkey flyknit.key -in cert.pem -certfile ca.pem -out flyknit.p12 \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1   # 新版 OpenSSL 默认的加密方式 Mac 钥匙串可能读不了
```
再在 PowerShell 里 `[Convert]::ToBase64String([IO.File]::ReadAllBytes("flyknit.p12")) | Set-Clipboard`，粘贴到 `MAC_CERT_P12_BASE64`。`flyknit.key` 是私钥，备份到安全的地方。只有开发者账号的「账户持有人」能建 Developer ID 证书。

**在自己的 Mac 上打包**
```bash
# 证书已在钥匙串里；公证账号存进钥匙串（只做一次，按提示输入 Apple ID、Team ID、App 专用密码）
xcrun notarytool store-credentials flyknit
export MAC_SIGN_IDENTITY="Developer ID Application: 公司名 (TEAMID)"
export MAC_NOTARY_PROFILE=flyknit
client/src/Flyknit.Mac/publish-mac.sh 0.3.0
```

**GitHub 上什么时候打 Mac 包**：Mac 机器在免费额度里按 10 倍计时，所以 CI 的 Mac 检查默认不跑。要出 Mac 包时：Actions → CI → Run workflow，勾选 mac；或者给 PR 打 `run-mac` 标签；推到 `claude/macos-client`、或合进 main 的改动碰到 `client/src/Flyknit.Mac/` 时也会跑。

**让 GitHub 自动打包也正式签名**：仓库 Settings → Secrets and variables → Actions → New repository secret，加：

| Secret | 内容 |
| --- | --- |
| `MAC_CERT_P12_BASE64` | `.p12` 文件转成的一行文字：Mac 终端 `base64 -i 证书.p12 \| pbcopy` 后粘贴 |
| `MAC_CERT_PASSWORD` | 导出 `.p12` 时设的密码 |
| `APPLE_ID` / `APPLE_APP_PASSWORD` / `APPLE_TEAM_ID` | 用 App 专用密码公证时填这三个 |
| `APPLE_API_KEY_P8` / `APPLE_API_KEY_ID` / `APPLE_API_ISSUER` | 或者用 API 密钥公证：`.p8` 文件的全部内容、Key ID、Issuer ID |

CI 把证书导入一个临时钥匙串，打完包删掉；证书、密码都不进日志。打包日志里看「签名身份：Developer ID Application: …」「packed …（正式签名：…）」「公证通过」三行确认生效。

注意：签名时 Contents/MacOS 下每个文件都要签（.NET 的 .dll、配置、界面文件和主程序在一起，系统都当代码看，漏一个就报 `code object is not signed at all`）。可执行程序带运行时权限和苹果时间戳；其他文件不带时间戳（几百个文件逐个连苹果服务器太慢）。强化运行时下 CI 的启动检查和自检照样通过（首次验证：run #653）。没配 Secrets（或从别人 fork 来的 PR 拿不到）照旧临时签名，不会失败。

**自动升级**（`Mac/Services/UpdateService.cs`，对外和 Windows 的一样，界面不用改）：
  - **发版**：在 Mac 上跑 `client/src/Flyknit.Mac/publish-mac.sh 版本号`，Apple 芯片、Intel 各出一个 `FlyknitBuddy-版本号-macos-arm64.zip` / `-macos-x64.zip`。在后台「员工端版本」上传时选系统（文件名带芯片的会自动选好），上传和发布照样分两步。后台核对 zip 里有 `FlyknitBuddy.app`、Info.plist 的版本号和填的一样。
  - **服务端按系统分开发**：Mac 版本存在单独的表（`client_platform_releases`，和 Windows 用同一个版本号不冲突），检查更新、下载都带 `platform`；不带的老员工端照旧当 Windows。Windows 的发版、安装包、运维代理都不变。
  - **员工端**：只问自己芯片的包（Apple 芯片上用 Rosetta 跑 Intel 版的，还要 Intel 包）；服务端回来的不是这个系统的包（老服务端不分系统）就当没有更新。下好核对 sha256，用 `ditto` 解开（保留可执行权限和签名），再核对 Bundle ID、版本号、`codesign --verify`，都对才挂「重启升级」。点了或者退出程序时，交给一个小脚本：等程序退出 → 旧的 .app 改名放一边 → 新的放进去（放不进去把旧的挪回来）→ 需要时重新打开；日志在 `logs/update.log`。
  - `.app` 所在的文件夹（一般是「应用程序」）当前账号写不进去时显示「需要 IT 协助」。不是从 .app 里跑的（开发时直接运行）不检查更新。
  - 自己下载的文件没有「来自网络」的标记，替换后 Gatekeeper 不再拦，不用每次去「隐私与安全性」点「仍要打开」。但临时签名每个版本都不一样，辅助功能、屏幕录制这类授权可能要员工在系统设置里重新打开一次；有了 Developer ID 签名就不会。
  - 修这个之前 Mac 版会去下 Windows 包：启动时把那时留下的下载目录和待安装记录删掉。
  - 验证：服务端测试覆盖分系统发版、同版本号、Mac 包核对、两张表编号重复时删对表；CI 自检用打好的 .app 跑一遍「核对包」，再拿两个假的 .app 真跑一次替换脚本（等进程退出、换上、旧的和下载目录删掉）。真从后台发一个版本、员工 Mac 上点「重启升级」要在真机上试。

**快捷键「按了没反应」怎么查**（0.1.6xx 起）：
  - 日志（菜单栏图标 → 打开日志文件夹）里每按一次全局快捷键记一行「全局快捷键按下：名字」。没有这行 = 系统没把按键交过来（被别的程序占了，启动时会记「注册全局快捷键 … 失败」）；有这行 = 后面卡在权限上。
  - 截图提问没权限时：第一次按系统弹授权框，以后再按直接打开「系统设置 → 隐私与安全性 → 屏幕录制」（macOS 15 叫「屏幕与系统录音」），不再只发通知。
  - 临时签名每个版本都不一样：升级后系统设置里开关看着是开的，但对新版本不算数。这时把 FlyknitBuddy 的开关关掉再打开（或用「−」删掉再重新加），重开程序。辅助功能（划词翻译、电脑操作）、屏幕录制（截图提问）都一样。有 Developer ID 签名后就没这个问题。
  - 系统通知改用通知中心（UNUserNotificationCenter），通知算在 FlyknitBuddy 名下，第一次启动会问能不能发通知；拿不到时退回 osascript（Sonoma 上那种通知算「脚本编辑器」的，经常不弹）。
  - 界面里改快捷键：Mac 上按住 Option 时网页收到的是特殊字符（⌥S 是 ß），以前会记成认不出的键、注册不上；现在字母和数字按物理键认。
  - CI 自检临时注册 ⌃⌥⇧F12，用系统键盘事件模拟按一下；CI 虚拟机上模拟按键不一定触发全局快捷键，收不到只记警告，真按要在真 Mac 上试。
  - 界面里的 ⌘[ ⌘] ⌘F ⌘R ⌘⌫ 以前被 Photino 自带的菜单（浏览器那套：后退、前进、查找、重新载入、删除）先吃掉，网页收不到。启动和改快捷键后，菜单项里和界面快捷键撞上的去掉快捷键（菜单项还在；撤销、重做、剪切、复制、粘贴、全选、隐藏、退出不动），日志里记一行「菜单栏快捷键：…」。自检确认这些键不在菜单里、⌘C / ⌘V 还在。
  - F2 重命名、⌘⌫ / Ctrl+Delete 删除（先弹确认框）、⌘F / Ctrl+F 对话内查找、⌘R / Ctrl+R 重新生成以前在快捷键表里有但没接到动作上，Windows、Mac 按了都没反应，现在接上了。
  - 访达「服务」和 flyknit:// 链接靠系统登记程序的位置：先把 FlyknitBuddy.app 拖进「应用程序」再打开（从「下载」里直接打开时系统会把它放在临时位置，菜单和链接可能都找不到）。右键菜单里没有「服务」那几项时，到「系统设置 → 键盘 → 键盘快捷键 → 服务 → 文件和文件夹」里勾上。

## 还没做的

**第 2 步剩下的**
- 在真 Mac 上逐项点一遍（第一版只在 CI 里启动过，没人点过界面），清单见 `docs/macos-acceptance.md`。
- 通知按钮（UNUserNotificationCenter，要正式签名后才能用）。

**第 3 步：其他能力**
- 唤醒词、语音对话的回声消除、桌面程序的演示录制在真 Mac 上试一遍。
- 密码保管箱代填在 Mac 上只在真 Mac 上点过才算数。

**分发**
- 正式签名、公证已经接好（见上面「正式签名与公证」），等仓库 Secrets 配好证书后在真机上确认一次。
- pkg 安装包、MDM 下发（自动升级已经有了，见上面）。

**已知限制**
