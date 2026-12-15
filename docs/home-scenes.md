# 首页场景卡片与新手引导

员工端首页「我想…」卡片、按部门的快捷按钮、「今天」卡片、附上文件后的建议和第一次打开的三步引导。
IT 在管理后台「配置 → 首页场景」配，**总开关默认关**：关着时员工端首页和原来完全一样（原来的「试试这些」）。

## 边界

- 卡片只是一段**提示词**和展示信息（标题、介绍、要准备什么、图标、分类、形态标签），**不带任何权限**：
  员工点了填进输入框，自己改完再发；命令分级、确认、审批、审计全部照旧，不因为是卡片里的话而放宽。
- **范围在服务端执行**：`scope_departments` / `scope_devices`，复用 `item_scope.in_scope`（空 = 全公司）。
  员工端列表、报「用了」都过范围检查；范围外、停用的、总开关关着时一律拿不到 / 404。
- **关联专家**（`expert_id`，可选）：点卡片直接进这位专家的新对话，提示词照样填进输入框。专家只做减法，安全照旧。
  员工端只拿得到**这台电脑看得到的已发布专家**（和 `client/experts` 同一套过滤：`status=published` + `item_scope.visible` + 插件下发范围），
  否则 `expert_id` 给空、`kind=expert` 退回 `prompt`——草稿、下线、范围外的专家编号不会泄露给员工端。
  界面也只在本机专家列表里有这位专家时才进专家对话，否则当普通卡片。
- 「本部门 N 人在用」由服务端算：只数**同部门**、最近 30 天、**按电脑去重**；没填部门的电脑不统计、看到 0。
  服务端只记「哪台电脑哪天点过哪张卡片」（`home_scene_uses`），不记输入内容。
- 新手引导第 1 步选的「工作类型」是**本机偏好**（localStorage），只给「为你推荐」排序；**不是部门**，部门只能 IT 改。
- 新手引导不替员工发送、不假装跑示例：选的那件事在完成后填进输入框。
  「每周自动做」只打开定时任务的新建页并填好时间，权限、工作区由员工看过后自己保存。
  「存成快捷指令」存进员工自己的快捷指令（只在本机，同名覆盖）。

## 数据

| 表 / 设置 | 说明 |
| --- | --- |
| `home_scenes` | 卡片。`expert_id` 关联专家（空 = 不关联，后台保存时校验专家存在）；中文字段必填；`i18n` 里放越南语、英语（缺字段用中文）；`quick` 放到快捷按钮（每台最多显示 3 个）；`template` 记从哪个内置模板导入 |
| `home_scene_uses` | 每台电脑每天每张卡片一行（`count` 累加），唯一约束 `(scene_id, device_id, day)` |
| settings `home_scenes` | `{"enabled": false, "weekly_report": false, "workflow_hints": false, "personal_assets": false}`：卡片总开关，以及个人周报、做完后的流程提示（见 docs/personal-insights.md）、个人资产「我的」页面（见 docs/personal-assets.md），各自独立；`PUT` 只改传了的键；改了经 `config_events` 推员工端 |

导入行业套件（docs/skill-market.md「行业套件」）时可选顺带建本行业的卡片（`suites.json` 的 `scenes` 引用这里的模板编号），范围和套件一样、关联本行业专家；同一模板已导入过的不动。

内置模板 32 个（其中 8 个是各部门新员工常用的：生产日报、8D、盘点对账、缺料、催交期、入职须知、维修分析、安全测验）在 `server/app/services/home_scene_templates.py`（三语）。后台「导入内置场景」复制成普通条目，之后随便改；再导入只补没导入过的（按 `template` 认）。

## 接口

管理端（`require_admin`）`/api/v1/admin/home-scenes`：

- `GET/PUT /settings`、`GET /meta`（分类、形态、图标、颜色、模板清单）
- `GET ""`（带近 30 天使用的电脑数 `uses_30d`）、`POST ""`、`PUT /{id}`、`DELETE /{id}`（使用记录一起删）
- `POST /import`（`ids` 为空 = 全部）

员工端（`require_device`）`/api/v1/client/home`：

- `GET /scenes` → `{enabled, weekly_report, workflow_hints, personal_assets, scenes:[{id, category, kind, expert_id, icon, tone, title, description, prompt, needs, i18n, quick, is_new, department_users}]}`
- `POST /scenes/{id}/use` → 204；关着 / 不存在 / 停用 / 范围外 404

## 员工端

- Core：`Flyknit.Core/Home/HomeSceneFeature.cs`（`IBridgeModule`：`homeScenes.list` / `homeScenes.use`）。
  老服务端 404、断网、出错都当成「没开」，界面退回原首页；ID 不像样不外发；统计失败只记日志。
  宿主拉配置时推 `homeScenes.changed`，界面重拉。
- web：`features/home/`（store、`HomeScenes` 我想…、`TodayCards` 今天、`FileSuggestions` 附件建议、`Onboarding` 新手引导、`SceneIcon`）。
  `Home.vue` 只在 `home.enabled` 时换成新组件；问候只在引导做完之后的日常使用时出现，第一次打开保持原标题。
- 输入框：提示词里的 `[占位]`（1～40 字）底下标蓝、填入时选中第一个、Tab 跳下一个（`Composer.vue`，通用能力）。
- 「今天」只用本机数据：今天跑过的定时任务（最近一条）、上次没做完的任务（`runs.interrupted`）。
- 附件建议只看扩展名（表格 / 文档 / PPT / 图片 / 录音），不读文件内容。

## 测试

- 服务端：`server/tests/test_home_scenes.py`（默认关、范围、部门人数去重、30 天窗口、导入幂等、模板完整、清洗与校验、
  关联专家只在看得到时下发：草稿 / 范围外 / 下线都给空）。
- Core：`client/tests/Flyknit.Core.Tests/HomeSceneTests.cs`（老服务端 / 关着 / 出错退回、坏卡片过滤、坏 ID 不外发、统计失败不报错、
  不像样的专家编号清空）。
