# 技能广场：分类、套件、内置技能、行业套件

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
- 现有：`image-processing`（图片批量处理，Pillow）。1.1.0 加了 `sizes`：一张图出多个平台尺寸（`PRESETS`：淘宝、京东、拼多多、亚马逊、
  Shopee、抖音、小红书、朋友圈、公众号封面、Banner、PPT、Instagram、Facebook、A4），默认按边缘细节最多的位置裁（`smart_fit`），
  亚马逊 / A4 默认补底色（`pad_fit`），`--mode` 可改。

## 技能包文件丢失

技能的记录在数据库里，技能包本身是 `data/skills/<名字>.zip`。数据库搬到新服务器（或换了磁盘 / 容器）而 `data` 目录没跟着拷时，
记录还在、文件没了：员工端安装报「技能包文件丢失」，再导入又因为「已经有了」被跳过。

- 后台技能库列表标「文件丢失」，顶部提示有几个（`GET /admin/skills` 的 `file_missing`）。
- 随服务端发布的技能（内置、通用办公、行业套件）：`skill_market.import_folder` 发现文件不在，不管来源和版本都用发布的这份补上
  （分类、必装、使用范围这些 IT 设置不动，来源改回发布方）。服务端启动时导入内置技能，所以**重启一次**内置的就补好了；行业套件在「技能套件」里重新导入。
- IT 自己上传 / 从链接导入的：服务端没有原件，只能从原服务器拷 `data/skills` 里的 zip，或重新导入（上传本来就是覆盖）。

## 行业套件

- 随服务端发布、**不自动导入**（和内置技能不同，保持向后兼容）：`server/app/industry_suites/suites.json`（十三个套件：`ecommerce` `foreign-trade` `design` `office` `dev` `data` `hr-admin` `finance` `legal` `project-quality` `manufacturing` `education` `content`）
  + `skills/<名字>/`（64 个技能，`ecom-*` `trade-*` `design-*` `office-*` `dev-*` `data-*` `hr-*` `fin-*` `legal-*` `pm-*` `qa-*` `mfg-*` `edu-*` `content-*`；后加的九个套件不带行业专家和首页卡片，通用专家在专家库（docs/expert-library.md）；`office-*` 教 AI 用 `create_document` 直接出 Word / Excel / PPT（docs/office-documents.md），老版本员工端没有这个工具时退回 Markdown / CSV；`trade-documents` 带 `scripts/trade_docs.py`，金额用 Decimal 算，出 xlsx / csv）。
- 后台 `GET /api/v1/admin/skill-suites/industry`（每个套件的技能在不在库里、建过没有）、`POST .../industry/import`（`ids`、`scope_departments`），
  逻辑在 `services/industry_suite_service.py`：技能用 `skill_market.import_folder` 导入，来源「行业套件」；已有同名的只升级同来源的旧版本，别的不动；
  已有同编号套件不动只报告；套件引用的内置技能（`image-processing`）库里没有就不放进套件并在结果里说明。界面在「技能 → 技能套件 → 导入行业套件」。
- 员工端不用改：套件照旧经 `client/skill-suites` 下发（部门范围 + 每个技能自己的使用范围）。
- 行业专家：`industry_suites/experts.json`，三个行业各一位（`ecom-operator` `trade-sales` `design-artist`），其余套件不带专家（办公事务本来就是默认能力，选了「建专家」也不建）。导入接口多一个 `experts`：
  `publish`（建好并发布 v1，版本说明「导入行业套件」）/ `draft`（只建草稿）/ `skip`（默认，老调用方不受影响）。
  专家的使用范围 = 导入时选的部门；`preferred_skills` 只填库里有的；模板里不许出现 `disallowed_tools` `mcp_servers` `model_id` `read_only` 等开关
  （测试检查），专家只做减法的约定不变。已有同编号专家不动，结果里报 `existing_experts`。套件建过、专家没建的可以再导入只补专家。
  总览接口每个套件多一个 `expert`（编号、名字、头像、一句话、`exists`、`status`）。
- 首页卡片：`suites.json` 每个套件的 `scenes` 引用内置首页模板（`home_scene_templates.py`，三语）。导入接口 `scenes: true`（默认 false）时建卡片：
  范围 = 导入时选的部门，本行业专家在库里就填 `expert_id`、`kind=expert`；同一模板已导入过的不动（报 `existing_scenes`）。
  结果带 `home_scenes_enabled`，总开关没开时后台提醒。总览每个套件多一个 `scenes`（模板编号、标题、`exists`）。
  员工端只在看得到这位专家时才拿到 `expert_id`（见 docs/home-scenes.md）。

## 推荐来源与一键开通

- **推荐来源**：`server/app/skill_sources.json`（随服务端发布，只是地址、目录和说明）。后台 `GET /api/v1/admin/skills/sources`；
  `POST /skills/sources/browse {source}` 下载并列出技能（名字、说明、文件数、带不带脚本、库里有没有同名的），**不导入**；
  `POST /skills/import` 多了 `source`、`names`（只导入勾选的，不填 = 全部，老调用方不变）、`enabled`（False = 导入后先停用，停用的不下发，也不能必装）。
  `subdir` 只看仓库里某个目录（`services/skill_sources.only_subdir`；技能库原来的 `filter_subdir` 只认「子目录就是一个技能」，指到插件目录时会把整个仓库导进来）。
  按来源的 `category` 归类；来源记 GitHub 目录链接。下载和检查走 `skill_library` 原来那套。界面：「技能库 → 导入技能 → 推荐来源」（`admin/src/views/skills/SourcesPanel.vue`）。
  现有：Anthropic 官方插件目录的制造业、官方技能库（文档与办公）、知识工作插件的运营 / 数据 / 人力资源 / 财务 / 客户服务、社区 obra/superpowers（开发流程），都是 Apache-2.0 / MIT。
  清单里只放能被技能库直接解析的仓库（`claude-code` 主仓库文件超过 2000 个、`superpowers` 当插件导入会因为命令钩子被拒，但当技能导入没问题）。
- **一键开通**：`suites.json` 里标 `recommended` 的行业套件（通用办公、数据分析、人事行政、项目质量、生产制造），总览多返回 `recommended`。
  还没建过时技能库页顶上提示（`StarterBanner.vue`），点了调原来的 `industry/import`（不建专家、不建卡片、全公司），已有的不覆盖；「不用了」记在浏览器里。

## 测试

- 服务端 `tests/test_skill_sources.py`：清单合法、只看指定目录、拒绝不存在 / 越界的目录、浏览不导入、只导入勾选的、先停用不下发、打开后下发、已有标记、推荐套件。

- 服务端 `tests/test_skill_market.py`：分类校验、套件增删改查与校验、员工端按部门和技能范围过滤、内置技能导入 / 不覆盖 / 删除后不再导入；
  行业套件不自动导入、按需导入 + 部门范围、缺内置技能时的处理、再导入不覆盖、26 个技能包都合法；通用办公没有专家、卡片不关联专家；行业专家默认不建、发布 / 草稿、按部门下发、不覆盖、模板合法；首页卡片默认不建、范围、关联专家、不动已导入的同一模板；`sizes` 尺寸 / 补底色 / 智能裁剪；单证脚本的合计、大写金额、PL 不出价格、不覆盖同名文件。
- 员工端：`npm run build`（类型 + 三语检查），浏览器模拟环境里截图检查过广场、套件一键安装、分类筛选、搜索无结果、详情抽屉、已安装分组、窄窗口和深色主题。
