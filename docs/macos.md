# Mac 端（开发中）

Mac 端在 `claude/macos-client` 分支上单独开发。Windows 端（`main`）的行为不变：凡是 Mac 专用的代码都按系统判断，Windows 上走的仍是原来那条路。

## 分工

| 部分 | Mac 上 |
| --- | --- |
| 服务端、管理后台、手机端 | 不用改（下发的命令策略里加了 Mac 的禁止规则，见下） |
| 聊天界面 `client/web` | 不用改，由 Mac 外壳承载 |
| Core `Flyknit.Core` | 大部分直接用；和系统相关的部分按下表换成 Mac 的实现 |
| 命令行 `flyknit`（`Flyknit.Cli`） | **第 1 步已能在 Mac 上编译和运行** |
| Windows 外壳 `Flyknit.Client`（WPF） | 要另做一个 Mac 外壳（第 2 步） |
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

## 还没做的

**第 2 步：Mac 外壳**
- 窗口、悬浮球、菜单栏图标、通知、全局快捷键。
- 用 WKWebView 承载现有聊天界面，复用 `bridge.ts` ↔ `WebBridge` 的协议和 `AgentHost` 的业务逻辑。
- 方案待定：Photino（轻、直接用 WKWebView），或 Avalonia 加 WebView。

**第 3 步：其他能力**
- 内置终端：Windows 的 ConPTY 换成 forkpty。
- 会议录音、划词。
- 电脑操作：Mac 辅助功能接口，或 Cua Driver。
- 资源管理器右键菜单：换成访达服务。

**分发**
- Apple 开发者账号、签名、公证。
- pkg 安装包、MDM 下发，升级器重写。

**已知限制**
- 从访达打开的程序 PATH 很短。外壳要在启动 MCP 连接器（npx、uvx）时补上 `/opt/homebrew/bin`、`/usr/local/bin`。命令行从终端启动，没有这个问题。
- 电脑操作、划词、会议录音这几项第 1 步没做，Mac 上用不了。
