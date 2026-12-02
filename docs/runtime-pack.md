# 运行环境包（Python / Node.js / Git）

## 为什么

员工电脑大多没装 Python / Node；Windows 的 `python.exe` 还是个「去应用商店安装」的空壳（WindowsApps 下的执行别名）。
AI 想写脚本处理数据时要么报错、要么换别的办法绕（逐个单元格读写、让员工手动装），体验差、结果不可靠。

## 结构

| 端 | 做什么 |
| --- | --- |
| 服务端 `services/runtime_pack.py`、`routers/runtimes.py` | IT 上传便携包（存 `data_dir/runtimes/`，算 SHA-256，最大 300 MB，同一种只留一个版本）；设置存 `settings` 表 `runtime_pack`（总开关默认关、pip / npm 镜像）；清单随 `/api/v1/client/config` 的 `runtimes` 下发；员工端用设备令牌 `GET /api/v1/runtimes/{name}/file` 下载 |
| 后台 `views/Runtimes.vue` | 开关、镜像、上传 / 换版本 / 删除 |
| 员工端 `Flyknit.Core/Runtimes/RuntimePack.cs` | `RuntimeManager`：下载 → 核对 SHA-256 → 解压（防路径穿越、跳过链接、限 3 GB）→ 单个顶层目录提上来 → 找得到 exe 才算装好 → 写标记；按清单删旧版本；把 bin 目录加到本进程 PATH **最前面**（子进程都继承：run_shell、MCP 连接器、终端），设 `PIP_INDEX_URL` / `NPM_CONFIG_REGISTRY` / `PYTHONUTF8=1`；启动时按上次的清单直接生效（不联网），拉到配置后台同步 |
| 员工端 `RuntimeRunExtension` | 办事对话的提示词里说明有哪些、怎么用（不要说没装、不要绕、脚本放工作区、装包用 `python -m pip`） |
| 命令行 `CliHost` | 用桌面端已经装好的（不自己下载） |

认得的三种（服务端 `KNOWN` 写死 bin 目录和 exe）：python（`""`、`Scripts`，python.exe）、node（`""`，node.exe）、git（`cmd`，git.exe）。
员工端对清单再校验一遍：名称、版本号格式、SHA-256、格式只认 zip / tar.gz、bin 只认相对路径且不含 `..`、下载地址只认 `api/v1/runtimes/`。

## 安全边界

- 只从自己的服务端下载，按清单核对 SHA-256；装在用户目录，不需要管理员权限，不改系统 PATH；
- **不放宽命令规则**：`python x.py`、`python -m pip install` 是解释器，`CanBeAutomatic=false`；`npm install`、`pip install` 是 Write，按权限模式确认；
- 关掉总开关：PATH 恢复原样、镜像变量清掉；已下载的文件保留（再打开不用重下）。

## 测试

- 服务端 `tests/test_runtime_pack.py`：默认关、关着时清单为空下载 404；开了以后清单、下载、哈希；只认三种、版本号 / 文件格式 / 空文件 / 镜像地址校验；换版本删旧文件、删除；改设置推送配置版本号；设备调不了管理接口。
- 员工端 `RuntimePackTests`：zip / tar.gz 安装、PATH 最前面、镜像和 UTF-8 变量、不重复下载、重启直接生效；校验值不对 / 路径穿越 / 缺 exe 不用；清单字段不合规拒绝；关掉恢复 PATH、换版本删旧目录；提示词与功能模块出场条件。
- **Windows 真机（必须）**：上传 python-build-standalone、Node zip、MinGit，打开开关；员工端几分钟后在办事对话里让 AI「用 Python 统计这个 Excel」——不再报「没有 Python」；`python -m pip install openpyxl` 弹确认后能装上；关掉开关后命令里不再有这些。
