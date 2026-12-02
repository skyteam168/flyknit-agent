# 技能广场：分类、套件、内置技能

员工端「技能」页分成**技能广场**（公司技能库）和**已安装**两块，共用搜索、分类和详情抽屉。安装、启停、卸载还是原来的桥接调用，
安装前的压缩包检查、危险脚本拦截都在员工端 `SkillManager` 里，界面只管展示。

## 分类

- 固定 8 类：`office` `data` `writing` `design` `research` `production` `dev` `other`（`services/skill_market.py` 的 `CATEGORIES`）。
- IT 在后台「技能 → 全部技能」的分类列里选（`PATCH /api/v1/admin/skills/{name}` 带 `category`，不认识的 400）；`SkillPackage.category` 空 = 没选。
- 员工端 `skills.library` 多返回 `category`；没选的按名字和说明里的中 / 越 / 英关键词猜（`client/web/src/components/skills/skillMeta.ts`），猜不出是「其他」。
  已安装的技能按同名库条目的分类，库里没有就猜。

## 套件

- 表 `skill_suites`：`id`（小写字母数字和 `-`）、名称、说明、封面配色 `theme`、图标 `icon`、技能名列表、排序、启用、部门范围。
- 后台 `/api/v1/admin/skill-suites`（`GET /meta`、增删改查，改动会 `config_events.bump`），界面在「技能 → 技能套件」。
- 员工端 `GET /api/v1/client/skill-suites`：只下发启用的、部门对得上的套件，套件里只留**这台电脑能装的**技能（照旧按每个技能自己的使用范围算），
  一个都装不了的套件不下发。旧服务端没有这个接口时员工端当成空列表。
- 「全部安装」在员工端一个一个调 `skills.installFromLibrary`，不并发；每个照常检查，失败的单独说明。

## 内置技能

- 随服务端发布的技能放在 `server/app/builtin_skills/<名字>/`（`SKILL.md` + 脚本），启动时导入公司技能库，来源记「内置」。
- 已经存在的同名技能不覆盖（IT 改过的保留）；IT 删掉的记在设置 `builtin_skills_removed`，以后不再导回来。
- 配置 `FLYKNIT_BUILTIN_SKILLS=false` 关掉导入（测试里关着）。
- 现有：`image-processing`（图片批量处理，Pillow）。

## 测试

- 服务端 `tests/test_skill_market.py`：分类校验、套件增删改查与校验、员工端按部门和技能范围过滤、内置技能导入 / 不覆盖 / 删除后不再导入。
- 员工端：`npm run build`（类型 + 三语检查），浏览器模拟环境里截图检查过广场、套件一键安装、分类筛选、搜索无结果、详情抽屉、已安装分组、窄窗口和深色主题。
