# 个人资产：「我的」页面、我的模板

员工用得越久，攒下的东西越多：快捷指令、AI 学会的技能、AI 记住的偏好、收藏的文件、定时任务。
「我的」把它们放在一页，再加上**我的模板**（觉得做得好的文件存起来，下次照着做）。
**都只在员工自己的电脑上**，不上传，没有云备份；换电脑用迁移包带走。

## 开关

后台「配置 → 首页场景」第三个开关，settings `home_scenes.personal_assets`，**默认关**，和卡片总开关、周报、流程提示互不影响。

- `PUT /api/v1/admin/home-scenes/settings` 只改传了的键；
- 员工端 `GET /api/v1/client/home/scenes` 总带 `personal_assets`；改了经 `config_events`（`homeScenes.changed`）推员工端；
- 员工端宿主（`AssetsFeature`）按最近一次拉到的开关自己再判：关着时 `assets.templates` 返回 `null`，其他方法返回 `{ok:false}`；界面不显示「我的」和「存为我的模板」，正停在「我的」页面的回到对话。

关着时已经存的模板不删，打开后还在。

模板可以跨电脑同步（安全中心 `roaming_templates`，见 docs/roaming.md「模板」）。

## 我的模板（`Flyknit.Core/Assets/TemplateStore.cs`）

- 只在办事产出的文件上出现「存为我的模板」（文件卡片的更多菜单）：Word / Excel / PPT / PDF / CSV / Markdown / 文本 / 图片。
- 存的时候**复制一份**进资料库的托管目录（`LibraryStore.Add(..., source: "template", copy: true)`），原文件以后改了、删了都不影响模板；同一个文件存两次只出一个模板。
- 表 `asset_templates`（同一个 `history.db`）：名字（≤ 40 字）、什么时候用（≤ 300 字，可空）、文件名、用过几次、最后用的时间；最多 200 个。
- **按模板做**：宿主 `assets.useTemplate` 只返回资料库里那份副本的附件信息，界面开一个新的办事对话，把它放进待发送附件、输入框填好「照着附件这个模板做一份…」，员工改完自己发。
  走的就是平时「附上文件」的那条路，**不加任何新权限**：AI 读附件、写新文件，照旧按工作区、确认、审计来；模板副本本身不在工作区里，AI 不会去改它。
- 删除模板：只有这份副本是模板自己存的（`source == "template"`）且没有别的模板引用时，才把它放进资料库回收站；从资料库已有文件存来的模板，删模板不动资料库文件。

## 「我的」页面（`client/web/src/features/assets/`）

顶上六个数字，下面分块：我的模板（按模板做 / 改名字 / 删除）、快捷指令（用 / 管理 → 设置「快捷指令」）、AI 学会的技能（显示试用中 / 已启用，管理 → 记忆）、
AI 记住的偏好、收藏的文件、定时任务（各显示前 5 个，管理跳到原来的页面）。只有模板是新的存储，其他都是**读原来的数据**、改也在原来的地方改，不另起一套。

## 周报里的「本周新存下的」

`assets_log` 表记「什么时候新加了哪个快捷指令 / 学会了哪个技能」（这两样本身没有时间戳）：宿主在员工保存快捷指令时按名字比对新增、复盘学会技能时各记一条。
周报（`WeeklyReport.Saved`）按这周的时间范围数：新快捷指令、新模板（`asset_templates.created_at`）、新技能、新记住的偏好（`memory_items.first_seen`，只数 active）。
有新东西时周报详情里多一段「本周新存下的」，开关开着时带「去『我的』看看」。

## 迁移包带上个人资产

迁移包（docs/data-migration.md）多一个可选的 `assets` 字段，格式版本仍是 1：老版本导出的包照常导入，老版本读到新包忽略这个字段。

| 带 | 规则 |
| --- | --- |
| 快捷指令 | 按名字合并，新电脑上已有同名的**不覆盖**；每条照 `SlashCommandStore.Validate` 检查，总数不超过上限 |
| AI 学会的技能 | 只带 `learned/` 下 `source: learned` 的 `SKILL.md`（≤ 64 KB，名字只能 `[a-z0-9-]`）；新电脑上同名目录已有的跳过；**导入后一律是「试用中」**（迁移包是外来文件，员工再确认一次） |
| 我的模板 | 文件内容放进包里（单个 ≤ 50 MB，总共 ≤ 150 MB，超了的不带）；导入时只认允许的扩展名、只取文件名（不认路径），重新复制进资料库再建模板 |

不合规的条目计入 `Skipped`，不会写到别的目录。导出 / 导入的审计摘要、导入记录里多三项数量。IT 端开关照旧是安全中心「数据迁移」；
这部分不看 `personal_assets`（快捷指令、学会的技能在开关之前就有，换电脑也该带走；没开时模板为空）。

## 宿主方法（`AssetsFeature`）

`assets.templates`、`assets.saveTemplate {path,name,usage}`、`assets.updateTemplate {id,name,usage}`、`assets.deleteTemplate {id}`、`assets.useTemplate {id}` → `{template, attachment}`。

## 测试

- Core：`AssetsTests`（真数据库、真资料库、真迁移包）：模板是副本、只收允许的类型、重复存只一个、删模板只删自己的副本、文件丢了不能用、开关关着全拒、周报只数本周、迁移来回（同名快捷指令不覆盖、技能变试用中、重复导入全跳过）、伪造的包被拒、老包照常导入。
- 服务端：`test_home_scenes.py`（开关默认关、只改传了的键、员工端总带开关）。
