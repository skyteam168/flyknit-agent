# 分享对话

员工把对话里选中的消息生成链接分享给同事，同事在自己的员工端里只读查看，也能「复制到我的任务」接着问。

## 开关（安全中心，服务端执行）

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `conversation_share` | 关、锁定 | 能不能分享。关掉后已有的分享也打不开（按分享人的电脑算） |
| `share_outside_department` | 关、锁定 | 能不能分享到本部门以外（全公司范围、邀请别的部门的人或部门） |

全厂 → 部门 → 单台电脑三层照常生效。员工端不读这两个键，按 `GET /api/v1/shares/status` 的回应显示按钮。

## 认人

按**域账号**：`域名\账号`（小写）。同一个人换电脑、多台电脑都是同一个人。
本机账号登录（不在域里）按「这台电脑 + 账号」认，换电脑就是另一个人。见 `server/app/services/share_service.py` 的 `person_key`。

## 内容

对话只在员工电脑上（`%APPDATA%\Flyknit`）。分享时员工端（`Flyknit.Core/Sharing/ShareFeature.cs`）从本机数据库取勾选的消息，
**只带员工说的话和 AI 回答的文字**：工具调用、工具结果（读过的文件内容）、思考过程、附件文件都不带，附件只写文件名。
服务端再查一遍（只收 `user` / `assistant`，最多 300 条、总共 300 万字）。别人看到的是这份快照，不是实时对话；
分享人可以「更新内容」重新勾选。

「复制到我的任务」建成**对话模式**的新任务：别人的内容进了自己的上下文，不带工具直接接着跑。

## 权限（全部在服务端判断）

| 角色 | 能做什么 |
| --- | --- |
| 分享人 | 全部；只有他能更新内容 |
| 可管理（manager） | 改范围、权限设置；加人 / 移除人 / 改角色；停止分享 |
| 可阅读（reader） | 只读。权限设置选了「可阅读的用户」时：能看名单、邀请别人**阅读**、移除可阅读的人；不能给出可管理、不能移除可管理的人 |

范围：`invited`（只有邀请的人）/ `department`（分享人部门里拿到链接的人可阅读）/ `company`（全公司拿到链接的人可阅读）。

**部门外**（范围设成全公司、邀请别的部门的人或部门）要同时满足：

1. IT 打开 `share_outside_department`（按分享人的电脑算）；
2. 这条分享的「允许内容被分享到本部门以外」开着；
3. 「仅可管理的人可以分享到部门外」开着时，操作的人得是可管理的人或分享人。

截图里的「组织外 / 仅组织内的用户…」在这里换成了「部门外」：员工端只有登录过的公司电脑能打开，组织外的人本来就打不开。

不存在、已停止、没权限一律只说「打不开」，不透露是哪种；编号是 22 位随机串。

## 链接

- `http(s)://服务器/s/<编号>`：浏览器打开只显示「在 FlyknitBuddy 中打开」，**不查库、不显示内容**（浏览器里没有设备身份）；
- `flyknit://share/<编号>`：员工端启动时注册到当前用户（HKCU），点了拉起员工端（已经开着就经单实例管道转过去），
  只认这一种写法（`ShareFeature.FromArgs`），只打开只读页、不做别的事；
- 员工端「分享」页可以粘贴两种链接打开。

## 审计

`audit_logs.tool_name`：`share.create` / `share.view` / `share.settings` / `share.members` / `share.update` / `share.revoke`，
摘要里只有编号、标题、条数、范围、谁，不放对话内容。

## 代码

- 服务端：`app/models.py`（`ConversationShare`、`ShareMember`）、`app/services/share_service.py`、`app/routers/shares.py`；测试 `tests/test_shares.py`
- 员工端 Core：`Flyknit.Core/Sharing/ShareFeature.cs`（桥接模块 `share.*`）；测试 `ShareFeatureTests`
- 宿主：`Services/ShareLinkRegistration.cs`、`App.xaml.cs`（链接参数 → `share.open` 事件）
- 界面：`client/web/src/features/share/`

## 以后

到期时间、分享图片、手机端查看、附件随分享、后台查看 / 撤销所有分享。
