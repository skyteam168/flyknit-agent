# 内置专家库

随服务端发布的一批通用专家和专家团（团队），IT 在后台「专家 → 导入专家库」挑着导入。用户文档见 `site/admin/expert-library.md`。

## 数据

`server/app/expert_library/experts.json`：

- `categories`：分类（后台对话框的页签），每位专家的 `category` 必须在里面。
- `experts`：字段同 `ExpertFields`（名片、`instructions`、`knowledge`、`examples`、`preferred_skills`），编号统一 `lib-` 开头，不和行业专家冲突。
  允许带 `read_only` / `disallowed_tools`（只收紧）；不许带 `mcp_servers`、`model_id`（测试检查）。
  `preferred_skills` 只写随服务端发布的技能（`industry_suites/skills/` + `image-processing`），导入时再按公司技能库过滤。
- `teams`：`key`、`name`（≤30）、`icon`（`team truck chart search clip gear`）、`description`、`leader`（主理人专家，不在成员里）、
  `leader_note`、`members[{expert, note}]`（2～8 位）、`examples`（≤5）、可选 `disabled_tools` / `read_only`。

## 接口

- `GET /api/v1/admin/experts/library`：分类、专家（`exists` / `status`）、专家团（`exists` = 有同名未解散的 IT 团队）。
- `POST /api/v1/admin/experts/library/import`：`experts`、`teams`、`mode`（`publish` 默认 / `draft`）、`scope_departments`。
  两个都空 → 400；编号不认识 → 400；结果 `created_experts` `existing_experts` `created_teams` `existing_teams` `skipped_teams`（原因）。
- 都在 `admin_router` 下（`require_admin`），共享 token 和具名管理员都能用。

## 逻辑（`services/expert_library_service.py`）

- 专家用行业套件同一个 `_create_expert`（`origin="专家库"`，版本说明「导入专家库」）：已有同编号的不动；范围 = 选的部门。
- 专家团：先把团用到的专家（主理人 + 成员）并进要导入的专家；再建 `Team(source="it")`，范围 = 选的部门。
  成员或主理人有一位不是 `published`（草稿、下线）就不建，写进 `skipped_teams`。同名 IT 团队已有就不建（和后台手建同名冲突的规则一致）。
- 有新建团队或发布了专家才 `config_events.bump()`。
- 员工端不用改：专家照旧经 `client/experts` 按范围下发，团队经 `client/teams`（团队模式开关、范围、成员可用性都在服务端判断）。

## 测试

`server/tests/test_expert_library.py`：数据自洽（字段过校验、编号不冲突、团成员合法、技能存在、图标合法）、
按需导入和鉴权、已有不覆盖、只读专家原样带过来、优先技能按库过滤、专家团按部门下发、草稿专家组不成团、同名团不重复建。
