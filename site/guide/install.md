# 安装与登录

## 系统要求

- Windows 10（1809 及以上）或 Windows 11；**不支持 Windows 7 / 8**（装上也打不开，产品页在这些电脑上会提示）；
- Windows 10 如果提示缺少 WebView2 或「WebView2 组件太旧」，请 IT 装 / 更新一次 WebView2 Runtime（免费），或用带离线运行时的安装包重装（见 [装到员工电脑](/admin/rollout#webview2-运行时)）；
- 能访问公司的 FlyknitBuddy 服务器（由 IT 告诉你地址，一般装好就配置好了）。

## 安装

一般由 IT 统一安装：双击安装程序，输入一次管理员密码，装好后桌面和开始菜单都有 FlyknitBuddy。

也可以在公司的 FlyknitBuddy 产品主页下载安装包，具体以 IT 的通知为准。

::: tip 「Windows 已保护你的电脑」
第一次运行安装程序时 Windows 可能提示「未知发布者」，点 **更多信息 → 仍要运行**。
:::

## 登录

第一次打开会弹出登录窗口，勾选同意《用户协议》《隐私政策》后：

- **加了公司域的电脑**：显示当前的域账号，直接点「授权登录」；
- **没加域的电脑**：点「使用账号密码登录」，输入 Windows 账号和开机密码。密码只由本机 Windows 校验，不保存、不上传。

登录后桌面右下角出现悬浮球，左下角显示你的名字和部门。

## 升级

新版本由 IT 在后台发布，电脑会在后台自动下载。看到「重启升级」时点一下，或者下次关掉程序时会自动换好。

## 两台电脑一起用

台式机、笔记本都装了 FlyknitBuddy 时，IT 在安全中心打开「**跨电脑同步**」后，两台电脑会共用：

- 我的快捷指令；
- AI 学会的技能（到另一台电脑上先是「试用中」）；
- 从技能库装的技能；
- 自己加的连接器（连接器的密钥要在每台电脑上各填一次）。

用同一个域账号登录的电脑会自动认成同一个人；用本机账号登录的，请 IT 在后台把两台电脑关联起来。两台电脑都要打开同步。
在「设置 → 数据管理 → 跨电脑同步」能看到和哪台电脑一起同步、上次同步的结果，也可以点「立即同步」。

AI 记住的偏好和经验（长期记忆）也可以同步：IT 打开「跨电脑同步长期记忆」后，你自己在「跨电脑同步」里勾「同步长期记忆」。像密码、密钥的内容不会同步；在一台电脑上删掉的记忆，其它电脑也会删掉。

对话记录也可以同步：IT 打开「跨电脑同步对话记录」后，你在一台电脑上的对话在另一台上也能看到、接着聊（想关掉的话在「跨电脑同步」里取消勾选）。放进回收站的对话，另一台也会放进回收站。对话的权限和工作区每台电脑各设各的；定时任务只在建它的那台电脑上跑。IT 看不到对话内容。

我的模板也可以同步：IT 打开「跨电脑同步模板」后，你在一台电脑上存的模板，另一台也能直接用；在一台电脑上删掉，另一台也删。超过 25MB 的模板只留在存它的那台电脑上。

密码保管箱、「以后自动」规则、AI 专用文件夹出于安全考虑每台电脑各设各的。

## 换电脑

换新电脑时，可以把对话记录、项目、定时任务带过去，还有你的快捷指令、我的模板和 AI 学会的技能（要 IT 在安全中心打开「数据迁移」）：

1. 旧电脑：「设置 → 数据管理 → 换电脑」，设一个密码（至少 6 位），点「导出迁移包」，存到 U 盘或共享盘；想带上 AI 记住的偏好，勾「带上长期记忆」；
2. 新电脑：装好 FlyknitBuddy、登录后，同一个地方点「选择迁移包并导入」，输入刚才的密码；
3. 导入的**定时任务默认关着**，检查一遍再打开，免得新旧两台电脑同时执行；
4. 带过去的 AI 学会的技能先是「试用中」，同名的快捷指令不会覆盖新电脑上的；
5. 已经有的会自动跳过，重复导入不会出现两份；「导入记录」里能看到每次导入了什么。

不在迁移包里的：工作区里的文件（自己拷过去）、技能 / 专家 / 连接器（新电脑登录后自动就有）、「以后自动」规则和 AI 专用文件夹（到新电脑上重新设）。迁移包里是聊天记录，用完请删掉。

## Mac 版

### 系统要求

- macOS 12 或更新，Apple 芯片（M1、M2、M3、M4…）和 Intel 芯片各有一个包；
- 不知道是哪种芯片：点屏幕左上角的苹果菜单 →「关于本机」，写着 M1、M2 这类就是 Apple 芯片，写着 Intel 就选 Intel；
- 能访问公司的 FlyknitBuddy 服务器。不需要手机，也不需要管理员权限。

### 安装和登录

IT 给你的（或者在产品主页下载的）是一个 zip，解压后有两个东西：**FlyknitBuddy** 和 **双击开通**。

1. 把 FlyknitBuddy 拖进「应用程序」；
2. 双击「双击开通」，FlyknitBuddy 会自己打开，服务器地址已经填好；
3. 勾选同意《用户协议》《隐私政策》，点「登录」，按一下指纹（没有指纹的 Mac 输入开机密码）就登录好了。

登录用的是这台 Mac 的账号，指纹和密码只由 macOS 校验，不保存、不上传。登录后屏幕右下角出现悬浮球。

::: tip 「无法打开」「无法验证开发者」
第一次打开时 macOS 会拦一下：打开「系统设置 → 隐私与安全性」，往下翻到 FlyknitBuddy，点「仍要打开」并输入开机密码，以后就不再问了。
双击「双击开通」时如果问用什么打开，先把 FlyknitBuddy 拖进「应用程序」、打开一次，再双击。
:::

没有「双击开通」文件时，登录窗口里也可以手动填 IT 给的服务器地址和注册密钥。已经登录过再双击开通文件，不会换账号。

### 升级和卸载

升级和 Windows 一样：后台自动下载，看到「重启升级」点一下。如果提示「需要 IT 协助」，是「应用程序」文件夹没有写入权限，请 IT 处理。

卸载：把「应用程序」里的 FlyknitBuddy 拖进废纸篓。对话记录和记忆在 `~/Library/Application Support/Flyknit`，不会跟着删除。

## 装编程环境（写代码、编码模式用）

只聊天、办事、翻译的同事**不用装**。编码模式里看代码、改代码本身也不需要装任何东西；下面这些是让 AI 能在你电脑上**运行**代码（`go run`、`npm run dev`、`dotnet build`），以及**查出代码哪里报错**。编码模式要 IT 在安全中心打开「开发者工具」。

FlyknitBuddy 启动时会读一次终端里配好的路径：**在终端里能用的命令，程序里就能用**。装完新东西要彻底退出 FlyknitBuddy（菜单栏 / 托盘图标 → 退出）再打开。

### Mac

1. 装 Homebrew（Mac 上装软件的工具，装一次就行）。打开「终端」，粘贴这一行回车，按提示输入开机密码：

   ```bash
   /bin/bash -c "$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)"
   ```

   装完照终端最后提示的两行（`echo ... >> ~/.zprofile` 和 `eval ...`）执行一下，关掉终端重开，`brew --version` 能看到版本号就好了。连不上时也可以去各语言官网下载 .pkg 双击安装（go.dev、nodejs.org、dotnet.microsoft.com），效果一样。

2. 按需要装语言环境：

   | 语言 | 安装 | 检查 |
   | --- | --- | --- |
   | Go | `brew install go` | `go version` |
   | JavaScript / TypeScript / React / Vue（都靠 Node.js） | `brew install node` | `node -v`、`npm -v` |
   | TypeScript 编译器 | `npm install -g typescript` | `tsc -v` |
   | C#（.NET） | `brew install --cask dotnet-sdk` | `dotnet --version` |

   React、Vue 不用单独装环境，它们是项目里的依赖：在项目文件夹里 `npm install` 就装好了。新建项目：React 用 `npm create vite@latest my-app -- --template react-ts`，Vue 用 `npm create vue@latest`。

3. （可选）装语言服务，AI 才能查出代码报错、跳到定义、找引用：

   ```bash
   npm install -g typescript typescript-language-server   # TypeScript / JavaScript / React
   npm install -g @vue/language-server                     # Vue
   go install golang.org/x/tools/gopls@latest              # Go
   dotnet tool install -g csharp-ls                        # C#
   ```

   Go 和 C# 的工具装在你的用户目录里，执行一次下面这行把它们加进路径，再重开终端：

   ```bash
   echo 'export PATH="$HOME/go/bin:$HOME/.dotnet/tools:$PATH"' >> ~/.zprofile
   ```

   `which typescript-language-server gopls csharp-ls vue-language-server` 每个都显示一个路径就对了。

### Windows

去官网下载安装包双击安装：Go（go.dev）、Node.js（nodejs.org，选 LTS）、.NET SDK（dotnet.microsoft.com）。装完打开新的 PowerShell，用上面表格里的「检查」命令确认。语言服务的安装命令和 Mac 一样（在 PowerShell 里执行），装好后彻底退出 FlyknitBuddy 再打开。

### 怎么确认生效

在编码模式里打开一个项目，第一次会问「信任并启用」，选信任（语言服务只在信任的项目里启动）。标签栏右边「…」→「语言服务」里能看到每种语言是「可用 / 运行中 / 没装」。让 AI「检查一下这个项目有没有报错」，能列出具体哪一行就说明好了。

很多台电脑统一装、或者要指定程序路径 / 关掉某种语言，见 [编码模式的语言服务](/admin/language-servers)。

## 卸载

Windows：「设置 → 应用 → 应用和功能」里找到 FlyknitBuddy 卸载。你的对话记录和记忆留在 `%APPDATA%\Flyknit`，卸载不会删除。
