# 跨电脑同步

员工有两台电脑（比如台式机和笔记本）时，让「跟人走」的东西两边都有。分三期：

| 期 | 内容 | 状态 |
| --- | --- | --- |
| 1 | 认人（域账号自动、本机账号 IT 手动关联）、开关；员工自己加的连接器、从公司技能库装的技能、我的快捷指令、AI 学会的技能 | 已做 |
| 2 | 长期记忆（另一个开关 + 员工自己勾） | 已做 |
| 3 | 对话记录（全部存服务端，两台电脑都能看、接着聊） | 已做 |
| 4 | 我的模板（连文件一起，另一个开关） | 本期 |

已定的规则：用量和额度**继续按电脑算**；本机账号登录的员工也支持，由 IT 在后台手动关联。

## 认人（`server/app/services/roaming_service.py`）

- `Device.person_key` 相同的几台电脑算同一个人。
- **域账号登录的自动认**：`domain:<域>\<账号>`（小写，账号去掉域前缀）。域账号开机时 Windows 已经验证过，注册、心跳时自动填。
- **本机账号 / Mac / 注册密钥登录的不自动认**：服务端验证不了是谁（信任只来自安装凭证），`person_key` 为空，要 IT 在后台「设备 → 详情 → 同一个人的电脑」手动关联。
- IT 手动关联 / 解除过的（`person_manual`）以后注册、心跳不再自动改；「恢复自动认」可以改回按域账号认。
  - 关联：把 B 和 B 原来那一组都并到 A 这个人名下；原来那个人的个人资产并过来（同名的以 A 为准）。
  - 解除：这台电脑单独算一个人；已经同步到服务端的个人资产留在原来那个人名下。
- `person_key` 只用于同步，**不影响**用量、额度、安全设置、审计归属（这些照旧按设备行）。

## 开关

安全中心 `roaming`（跨电脑同步），默认关、锁定，全厂 / 部门 / 单台。**两台电脑都打开了**才互相同步：IT 给某个部门关掉，
这个部门电脑上的东西也不会被同一个人的其它电脑拿到。判断全在服务端（`roaming_service.same_person`），员工端的开关只决定跑不跑同步、显不显示卡片。

## 同步什么

| 内容 | 怎么同步 |
| --- | --- |
| 员工自己加的连接器 | 不经过员工端同步：服务端按人下发（`user_connector_service._owners`）。另一台电脑也要打开「自己添加连接器」才下发；**密钥不同步**，每台电脑各填一次（DPAPI）；审计来源记成加它的那台电脑 `user:<设备>`；同一个人的电脑都能改、删；数量上限按人算 |
| 从公司技能库装的技能 | 只记名字（`library_skill`）。另一台照常经 `/client/skills/{name}/download` 下载，**部门范围检查不变**（范围外的装不上，记为没同步成功）；IT 必装的在 org 目录，每台都会自动装，不同步 |
| 我的快捷指令 | 一条一项（`command`），写回照常过名字 / 长度 / 总数校验 |
| AI 学会的技能 | 只同步 SKILL.md（`skill`），和迁移包同一套规则：名字只认 a-z0-9-、必须 `source: learned`、不超过 64KB。「试用中 / 已启用」每台电脑自己用出来，不同步（比对时去掉 status 行）；拿下来的从「试用中」开始 |

**不同步**：设备令牌、密码保管箱、「以后自动」规则、AI 专用文件夹、定时任务预授权（安全相关，每台电脑自己定）；用量、额度、安全设置。

## 长期记忆（第二期）

三道门都开才同步：安全中心 `roaming` + `roaming_memory`（默认关、锁定，全厂 / 部门 / 单台），员工自己在「跨电脑同步」卡片里勾「同步长期记忆」（默认不勾，存在本机 `roaming-choice.json`）。
服务端只认前两道（`roaming_service.memory_enabled`）：没开的电脑传记忆 400、拿不到记忆（GET 里滤掉、`memory=false`）。员工端没勾 / 服务端说不行时，**记忆整类不碰**（不能当成「服务端删光了」去删本机的）。

| 规则 | 怎么做 |
| --- | --- |
| 一条一项 | 偏好槽位（`reply_language` 等五个）按槽位做键 `slot:<槽位>`，一台改口另一台跟着换（原来那条留作历史）；其余按内容 ID（12 位十六进制） |
| 带什么 | 类别、内容、来源（亲口说 / 确认过 / 推测）、依据（原话一句）、置顶、槽位、有效天数。用量、确认次数、赞踩每台电脑自己算 |
| 密码类 | 员工端写记忆时本来就拒收（SensitiveScanner）；同步写回再查一遍；**服务端不信客户端再查一遍**（`team_service.secrets_in`，同一套规则），`from_content` 拒收，一条不超过 4KB |
| 加密 | 记忆内容在库里用服务器密钥加密（`crypto.encrypt`，和模型 Key 同一把），摘要按原文算；后台没有查看个人资产的接口 |
| 删除 | 员工在一台电脑上删掉 → 服务端墓碑 → 另一台也删（`MemoryStore.Forget`：清原文、留哈希，AI 以后不会自己再记回来）。这台电脑上删过的、已被更新掉的旧说法，同步过来也不翻回来 |
| 不按相似度合并 | 同步写回走 `MemoryStore.ApplySynced`，不像 `Save` 那样把相似的并成一条：两台各自合并会得出不同的 ID，来回删。两台电脑第一次一起同步时，说法不同的同一件事可能各留一条，以后用「整理记忆」合并 |
| 条数 | 记忆单独算，每人最多 2400 条（含墓碑）；满了先清最早的墓碑（本机同步过、服务端没有 = 另一台删了，清掉墓碑也不会翻回来） |

已知取舍：员工端每类最多 500 条，超了会把最没用的「淘汰」掉，淘汰在同步里等同删除，另一台也会删掉这条。

## 对话记录（第三期，方案 A：全部存服务端）

安全中心 `roaming` + `roaming_chats`（默认关、锁定，全厂 / 部门 / 单台）都开才同步；IT 打开后员工默认同步，可以在卡片里取消（`roaming-choice.json` 的 `chats`）。
服务端只认两个开关（`roaming_chat_service.enabled`）：没开的电脑读写都 403、索引回 `enabled=false`。

| 规则 | 怎么做 |
| --- | --- |
| 单位 | 一个对话一份快照（`ChatSnapshot`）：标题、标题来源、模式、置顶、翻译语言、专家、上下文压缩摘要、全部消息（内容、工具调用、工具输出、附件名、评价、产出路径、本轮参考资料） |
| 不带 | 权限（完全权限不能跟着走）、工作区、模型、沙箱、长任务、运行状态、文件改动记录、链路、子任务、用量统计。拿下来的对话权限是默认的「工作区内」、没有工作区 |
| 截短 | 工具输出、思考过程超过 32KB 截短（结尾标「跨电脑同步时截短了」）；一个对话快照不超过 8MB，每人最多 5000 个（含墓碑，满了先清最早的墓碑）、总共 1GB |
| 存 | 服务端 `person_chats` 表：gzip 后用服务器密钥加密（Fernet），摘要按原文算；服务端不解析消息、只查外形（JSON、ID 对得上、有消息列表）；后台**没有**读这张表的接口 |
| 判断谁改了 | 本机算每个对话的指纹（`ConversationStore.SyncMarkers`：标题等字段 + 消息条数、顺序、长度、评价、产出），和上次同步好时比；服务端比摘要（本机 `chat-roaming-state.json`） |
| 只有一边改了 | 照这边改另一边：新对话、新消息、改标题、置顶、截断重来（重新生成）都跟过去 |
| 两边都改了 | **不覆盖**：拉服务端那份，本机多出来的消息按本机顺序接在后面，写回本机，带 `base`（拉的那份的摘要）传上去；服务端那份已经又变了就回 409，下次再合并。标题等字段以服务端为准 |
| 删除 | 员工放进回收站 = 服务端墓碑 = 另一台也放进回收站（30 天内能恢复，不彻底删）；一边删了另一边又改过 / 恢复了：改过的赢 |
| 正在跑的 | 这一轮不碰（`AgentHost.IsRunning`），跑完下次再同步 |
| 一次多少 | 后台每次最多 40 个对话（第一次打开时可能几百个，分几次）；员工点「立即同步」最多连跑 5 批 |
| 关联 / 解除 | IT 关联两组电脑时对话一起并过去；解除后留在原来那个人名下 |

**定时任务**不同步：建在哪台电脑上就在哪台跑（迁移包导入的也是关着的），它跑出来的对话照常同步到其它电脑，避免两台电脑重复执行。

已知取舍：两台电脑同时在同一个对话里聊，合并后消息按「先服务端那份、再本机多出来的」排，两段对话会前后接起来而不是按时间穿插；对话里附件、产出文件的路径是原来那台电脑上的，另一台不一定打得开。

## 模板（第四期）

安全中心 `roaming` + `roaming_templates`（默认关、锁定，全厂 / 部门 / 单台）都开、员工端「个人资产」也开着才同步；没有员工自己的勾选框，随「立即同步」一起。
个人资产关着时本机模板列表读不出来，这时整类不带（不能当成「本机删光了」去删服务端的）；服务端说这台没开（`templates=false`）也整类不碰。

| 规则 | 怎么做 |
| --- | --- |
| 单位 | 一个模板一项（`kind=template`，键是模板编号 `tpl_` + 12 位十六进制，两台电脑上同一个模板编号相同），走第一期同一套三方合并 |
| 带什么 | 名字、用法、文件名、文件的 SHA-256 和大小、建立时间；用了几次每台电脑自己算 |
| 文件 | 推这一项之前先问服务端有没有这份文件（`HEAD /files/{sha256}`），没有才传；所以只改名字、用法不重传文件。服务端写这一项时文件必须已经在（同一个人的），对不上拒收 |
| 只收 | 和「存为我的模板」同一张表：Word、Excel、PPT、PDF、文本 / 表格、常见图片；网页、脚本、可执行文件不收。文件名不许带路径。一个不超过 25MB，更大的只留在本机；每人文件加起来不超过 1GB |
| 存 | 服务端按「人 + SHA-256」存一份（`person_files` 表），内容加密（服务器密钥）放在 `data_dir/roaming/files/<id>`；收到时按 SHA-256 核对，员工端拿下来再核对一遍、大小也要对 |
| 拿下来 | 写到临时目录，收进资料库（复制一份自己保管），临时文件删掉；文件没变的只改名字、用法 |
| 删除 | 一台删了另一台也删（资料库里为模板复制的那份进回收站，30 天内能还原）；服务端留墓碑，没有模板再用到的文件清掉（刚传上来、那一项还没写的留一天） |
| 文件丢了 | 本机模板还在、文件被删了：这个模板这次不算本机的（`IRoamingPartial`），**不删服务端的**，服务端有就拿下来补上 |
| 关联 / 解除 | IT 关联两组电脑时文件一起并过去（同样内容只留一份） |

## 员工端（`client/src/Flyknit.Core/Roaming`）

- `RoamingSync`：三方合并——本机现在的、服务端的、上次同步好时的（本机 `%APPDATA%\Flyknit\roaming-state.json`，只存摘要）。
  只有一边变了照这边改另一边；新加的传 / 拿；删掉的另一边也删（服务端留墓碑）；**两边都改了以服务端为准**（一小段文字，换来不来回打架）。
  服务端拒收的、本机校验不过的本机不动，下次再试。
- 来源：`CommandRoamingSource`、`LearnedSkillRoamingSource`、`MemoryRoamingSource`（第二期，每次同步时按开关和员工的勾选决定带不带）、技能库技能由宿主给（`AgentHost.Roaming.cs`，装卸走 `SkillService`）。
- 模板：`TemplateRoamingSource`（`IRoamingUploader` 推之前先传文件、`IRoamingPartial` 报文件丢了的），文件接口 `IRoamingFileServer`；写回走 `TemplateStore.ApplySynced`。
- 对话记录：`ChatRoamingSync`（自己一套三方比对，见上面「对话记录」），本机库操作在 `ConversationStore.Sync.cs`（`ExportSnapshot` / `ApplySnapshot` / `TrashFromSync`），拿下来的对话发 `conversation.updated` 刷新列表。
- 什么时候同步：每次拉配置（启动、IT 改配置推下来、定时）之后；设置 →「数据」里「跨电脑同步」卡片可以马上同步一次（`roaming.status` / `roaming.sync`，`RoamingFeature`）。

## 接口

- 员工端：`GET /api/v1/client/roaming`（`enabled`、同步的其它电脑、这个人的个人资产含墓碑）；`PUT /api/v1/client/roaming/items`；`DELETE /api/v1/client/roaming/items/{kind}/{name}`。
  没打开 / 没认出是谁：GET 回 `enabled=false`，写接口 403。只收 `command` / `skill` / `library_skill` / `memory` / `template`，一条不超过 64KB（记忆 4KB），每人最多 600 项 + 2400 条记忆（含墓碑，满了先清最早的墓碑）。
- 对话：`GET /api/v1/client/roaming/chats`（只有 ID、摘要、删没删）；`GET /chats/{id}`（快照原文）；`PUT /chats/{id} {data, base}`（base 对不上 409，`detail.digest` 是服务端现在那份）；`DELETE /chats/{id}`（墓碑）。
- 模板文件：`HEAD /api/v1/client/roaming/files/{sha256}`（有没有）、`PUT /files/{sha256}`（请求体就是文件，超过 25MB 回 413）、`GET /files/{sha256}`；没开 `roaming_templates` 一律 403。
- 后台：`GET /api/v1/admin/roaming/devices/{id}`、`POST …/link {other_id}`、`POST …/unlink`、`POST …/auto`。

## 测试

- 服务端 `tests/test_roaming.py`：默认关、同一个域账号自动认且两台都开才同步、只收认得的类型、本机账号要 IT 关联且重新登录不冲掉、解除 / 恢复自动、关联两组时合并资产、连接器跟人走且审计记加它的那台、用量和安全设置照旧按电脑。
- Core `RoamingTests`：三方合并的每种情况、两台电脑来回同步不打架（状态不同不来回传）、删除跟过去、外来内容按迁移包规则校验、服务端拒收本机不动、开关关着不同步。
- 第二期：服务端 `test_memory_needs_its_own_switch_on_both_computers`（两个开关、两台都开、加密存、删除跟过去）、`test_memory_rejects_secrets_and_foreign_content`、`test_full_store_drops_oldest_tombstones_first`；
  Core `MemoryConvergesAndSlotPreferencesReplaceEachOther`、`MemoryIsLeftAloneWhenTheServerDoesNotAllowIt`、`SyncedMemoryIsCheckedLikeAnyOtherMemory`、`MemoryNeedsTheEmployeesOwnChoice`。
- 第三期：服务端 `test_chats_need_their_switch_and_detect_conflicts`（两个开关、别人看不到、base 冲突、加密压缩存、墓碑与重建、关掉后读写都不行）、`test_chats_reject_bad_shapes`、`test_chats_limits_and_linking`；
  Core `ChatRoamingTests`：对话跟人走但权限 / 工作区不跟、两台都接着聊谁的消息都不丢、回收站跟过去不彻底删且改过的赢、正在跑的不碰 + 截短 + 分批、服务端说不行时不动、员工可以取消。
- 第四期：服务端 `test_templates_need_their_switch_and_carry_the_file`（两个开关、先传文件、摘要核对、别人拿不到、加密存、换文件和删除后清掉旧文件、关掉后读写都不行）、`test_templates_reject_bad_shapes`、`test_template_files_limits_and_linking`；
  Core `TemplateRoamingTests`：模板连文件过去且改名不重传、删除跟过去且文件丢了是补回来不是删掉、服务端不让时不动、外来的文件名 / 类型 / 编号不对不写、文件和摘要对不上不收。
- 真机没试过。
