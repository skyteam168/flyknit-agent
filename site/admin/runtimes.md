# 运行环境（Python / Node.js / Git）

很多员工电脑没有装 Python、Node.js。AI 处理表格、批量改文件时最稳的办法是写个脚本跑一下，没有运行环境就只能换别的办法绕，又慢又容易出错。
更麻烦的是 Windows 自带一个假的 `python`（一运行就叫你去应用商店安装），AI 以为有 Python，一跑就报错。

在管理后台「运行环境」上传便携版，员工端会自动下载到员工自己的用户目录，AI 运行的命令、连接器都能直接用。

## 怎么配

1. 下载便携版（建议在一台能上网的电脑上下好）：

   | 运行环境 | 下载哪个 | 说明 |
   | --- | --- | --- |
   | Python | [python-build-standalone](https://github.com/astral-sh/python-build-standalone/releases) 里 `cpython-3.x.x+日期-x86_64-pc-windows-msvc-install_only.tar.gz` | 自带 pip，可以装第三方包 |
   | Node.js | [Node.js 官网](https://nodejs.org/zh-cn/download) 的 Windows 64 位 `.zip` | 自带 npm、npx |
   | Git | [Git for Windows](https://github.com/git-for-windows/git/releases) 里的 `MinGit-x.y.z-64-bit.zip` | 精简版，只有 git 命令 |

2. 管理后台「运行环境」：每种点「上传」，填版本号、选文件（最大 300 MB）。
3. 填 pip / npm 镜像（选填）：公司有内网镜像就填内网的，没有可以填阿里云 `https://mirrors.aliyun.com/pypi/simple`、`https://registry.npmmirror.com`。
4. 打开「下发给员工端」，保存。员工端几分钟内自动下载（每台电脑只下载一次），下好就能用，不用重启。

换版本：重新上传即可，员工端会下载新版本、删掉旧版本。

## 员工电脑上

- 装在 `%LOCALAPPDATA%\Flyknit\runtimes`，**不需要管理员权限**，不改系统设置，不影响员工自己装的软件；
- 只对 FlyknitBuddy 启动的命令生效（加在 PATH 最前面），员工自己开的命令行不受影响；
- 下载后按 SHA-256 核对，对不上不用；
- 命令行 `flyknit` 也能用桌面端已经下好的。

## 安全

运行环境只解决「有没有」，**不放宽任何规则**：AI 运行脚本、安装第三方包，照旧按安全中心的权限和确认来（运行脚本永远不能设成「以后自动」）。
关掉「下发给员工端」后，员工端不再使用（已下载的文件留着，再打开时不用重新下）。
