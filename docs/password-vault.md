# 密码保管箱（AI 代填登录密码）

安全中心开关 `password_vault`（默认关、锁定，按全厂 / 部门 / 单台）。打开后员工可以把常用系统的账号存在自己电脑上，AI 办事遇到这些登录框时按名字代填；**密码不经过模型**。

## 为什么要有

以前浏览器 / 电脑操作一律不代填密码，定时任务、长任务一到登录页就卡住，员工要守在电脑前。保管箱让员工自己决定「这个账号可以交给 AI 用」，同时把能被骗走的路堵上。

## 存在哪、怎么加密

- 文件：`%APPDATA%\Flyknit\credentials.json`（`AppPaths.Credentials`），每行 `{entry, secret}`；`secret` 是 DPAPI（CurrentUser）加密后的 base64。
- `LocalSecret.ProtectStrict` / `UnprotectStrict`：加不了密直接抛异常，`CredentialVault.Save` 返回 `protect_failed`、**什么都不存**（不像 `LocalSecret.Protect` 那样退回明文）。
- 换电脑、换 Windows 账号解不开：代填时告诉员工重新保存。迁移包不带保管箱。
- 不上传服务器；服务端只有开关。
- 上限 50 条，每条最多 20 个网站 / 程序。

## 每条账号

| 字段 | 说明 |
| --- | --- |
| 名称 | AI 用它指定用哪一条（提示词里只列名称和网站 / 程序） |
| 用户名 | 明文存（界面要显示、改）；不进提示词 |
| 密码 | 只存密文；界面拿不回来，修改时留空 = 不改 |
| 网站 | 主机名，**完全相同**才能填（`a.com` 不匹配 `a.com.evil.net`、`b.a.com`）；不认 `*` 通配；填网址会自动取主机名 |
| 程序 | 进程名（不带 .exe），还要在 IT 的 `desktop_apps` 名单里 |
| 以后直接用，不再问（`autoUse`） | 勾上后代填不再确认，定时任务也能自动登录 |

## 工具

- `browser_fill_credential(index, credential, field=username|password)`
- `desktop_fill_credential(index, credential, field=username|password)`（要电脑操作开着、有桌面驱动）

功能模块 `CredentialRunExtension`（`Flyknit.Core/Credentials`）：开关开、办事对话、存过账号时才出场，加上工具和一段说明（账号名 + 网站 / 程序）。

判定（`CredentialRisk`）：

1. 「仅可查看」权限 → 拦。
2. 网站 / 程序不在这条账号登记的范围 → 拦（提示可能是仿冒页面）。
3. 填密码时目标必须是密码框（网页 `type=password`、程序 UIA `IsPassword`），填用户名时目标不能是密码框 → 否则拦。
4. `autoUse` → 自动；否则确认，`SessionKey = credential:<id>`（本任务内可不再问，按这一条记），**不能记成永久规则**。
5. 读到疑似注入后：两个工具在 `PlanMode.WriteTools` 里，AgentLoop 的污染模式照样逐次确认；计划模式里没有。
6. 执行前按最新页面再判一次；驱动在页面 / 窗口里**再核对一次**网站（`location.hostname`）和框的类型（页面可能在确认期间跳走了），返回 `HOST` / `KIND` 就不填。

密码只在执行那一刻由 `CredentialVault.SecretFor` 解开，交给驱动：

- 浏览器：`BrowserScripts.FillSecret`，不走 `RunAsync`、动作提示里不出现内容；读页面时密码框的值本来就打码。
- 程序：`UiaDesktopDriver.FillSecretAsync`，优先 `ValuePattern.SetValue`，不行再模拟键盘（每段前核对焦点，焦点被点走就停，免得打进别的窗口）。
- 工具结果只写「已用保管箱里的「X」代填密码（内容不显示）」；审计里的参数只有账号名和编号。

**代填后点登录**（`LoginSubmit`）：填密码成功后记下窗口 / 网站，5 分钟内、界面里还有密码框时，点登录 / 确定 / 提交、按回车不再问
（删除、支付、退出类按钮除外），详见 docs/auto-review.md。

`browser_type` / `desktop_type` 仍然不填密码框，提示改用保管箱工具。验证码、短信码不在保管箱里，照旧请员工输入。

## 界面

设置 → 安全中心 →「密码保管箱」卡片（`features/vault`，桥 `vault.list / save / delete`，宿主 `CredentialVaultFeature`）。开关关着时 `vault.list` 回 `enabled=false`，卡片不显示。

## 测试

`CredentialVaultTests`：不落明文、加密失败不存、主机名精确匹配、框的类型、直接用 / 确认、密码不进结果和提示词、桌面程序名单、功能模块出场条件、污染模式下照样确认。
