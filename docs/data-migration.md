# 换电脑：迁移包

参照 WorkBuddy 5.11.3 的数据迁移，但不照搬「两台电脑同时在线、经服务器传」：
服务器一直不存员工的聊天正文；工厂换电脑多是 IT 重装或换新机，旧电脑常常已经不在线。改成**加密的迁移包文件**，员工自己拷。

## 带什么、不带什么

| 带 | 说明 |
| --- | --- |
| 对话 + 消息 | 删掉（进回收站）的不带 |
| 定时任务 | 导入后 `enabled = 0`、`next_run_at = null`，员工检查后自己打开（WorkBuddy 同样的设计，免得两台电脑重复跑） |
| 项目 | 含参考文件夹；同一个文件夹已经是项目的跳过 |
| 工作区列表 | 新电脑上有这个文件夹才加 |
| 长期记忆 | 员工勾了才带（`memory_items`；向量这类二进制列不带，新电脑上重新算） |
| 个人资产 | 快捷指令（同名不覆盖）、我的模板（文件一起带）、AI 学会的技能（导入后是「试用中」），放在可选的 `assets` 字段，规则见 docs/personal-assets.md |

不带：工作区里的文件、资料库附件（模板的副本除外）、IT 下发的技能 / 专家 / 连接器（服务端下发）、「以后自动」规则和 AI 专用文件夹（安全相关，新电脑上重新定）、设备令牌、任务账本 / 审计记录。

## 格式（`Core/Migration/MigrationPackage.cs`）

- 文件：`FKMIG1` + salt(16) + nonce(12) + tag(16) + 密文；密钥 PBKDF2-SHA256（21 万次）；AES-GCM，`FKMIG1` 作附加数据。
- 明文：GZip 的 JSON：`manifest`（格式版本、导出时间、电脑名、是否带记忆）、`tables`（表名 → 行，行是「列名 → 值」）、`projects`、`workspaces`、可选的 `assets`（老版本读到会忽略，格式版本仍是 1）。
- 必须设密码（至少 6 位）。密码不对、被改过、不是迁移包都打不开（`MigrationException`，消息给员工看）。
- 表按列名搬：导入时只写目标库里有的列，`INSERT OR IGNORE`（同一个 ID 跳过）——新旧版本之间也能互相导、重复导入不出两份。
  只认 `conversations` / `messages` / `scheduled_tasks` / `memory_items` 四张表，包里多塞的表（`task_grants`、`security_events`……）一律不碰。
  比本机新的格式版本拒绝导入（提示先升级）。

## 管控

- 安全中心 `data_migration`，默认关、锁定，可按全厂 / 部门 / 单台设置。关着时导出、导入都拒绝，界面只显示一句说明。
- 每次导出、导入：上报服务端审计（`tool_name = data_migration`，`status = export / import`，摘要里是各类数量和文件名，不含内容），
  本机安全记录一条；导入记录（`%APPDATA%\Flyknit\migration-history.json`，最近 50 次）在设置里能看。

## 界面

设置 →「数据管理」→「换电脑」（`client/web/src/features/migration/`）：导出（密码两次、可选带记忆，宿主弹「保存到哪」）、
导入（密码，宿主弹「选文件」）、导入记录。导入后刷新对话列表、定时任务、项目、工作区。

测试：`MigrationTests`。
