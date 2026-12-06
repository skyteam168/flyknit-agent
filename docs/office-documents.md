# 生成 Word / Excel / PPT（`create_document`）

员工要的多半是「能直接发出去的文件」。以前 AI 只能写 Markdown / CSV，或者在员工电脑上跑 Python + python-docx / openpyxl——工厂办公电脑基本没装。
`create_document` 用 Core 自带的写入器生成 .docx / .xlsx / .pptx，只用 `System.IO.Compression`，不引入第三方库，也不需要 Office。

## 功能模块

它是功能模块，不在底座里（`docs/extension-architecture.md`）：

- 桌面端由 `OfficeDocumentsRunExtension`（`Documents/OfficeDocumentsFeature.cs`）在**办事对话**里加上工具和几句用法；`ToolRegistry.CreateDefault()`、`PromptBuilder` 都不认识它。对话模式没有。
- 命令行 / IDE（`HeadlessSession.BuildTools`）没有扩展管道，由会话直接加上。
- 派给专家的子任务（`ask_expert`）用底座工具表，没有它（和 `render_image` 一样），要出文件由主助手来做。
- 「什么时候出文件、怎么写好周报 / 汇报 PPT」放在「通用办公」等技能里，不往提示词里堆。
- 写文件类的名单（下面「安全」一节）照旧按名字认它：名单只会收紧，留着不影响底座。

## 工具

| 参数 | 说明 |
| --- | --- |
| `path` | 必填，扩展名决定格式：`.docx` / `.xlsx` / `.pptx`（旧格式 .doc / .xls / .ppt 不支持） |
| `title` | 写进文件属性（Word 正文不自动加标题） |
| `markdown` | Word：正文 Markdown（`MarkdownBlocks` 拆成块交给 `DocxWriter`） |
| `sheets` | Excel：`[{name, rows, header?, formats?}]`，`rows` 是二维数组；`=` 开头的字符串写成公式（打开时重算）；`formats` 按列 `text/int/number/money/percent/date`，文字里的「1,000」「12.5%」「2026/12/01」按列格式转成真正的数字 / 日期 |
| `slides` | PPT：`[{kind, title, subtitle?, bullets?, image?, rows?}]`，`kind` 是 `title / section / content / table / image` |
| `accent` | 主题色（6 位十六进制），用于 Excel 表头、PPT 色块；格式不对用默认深蓝，不会把任意文字写进 XML |

上限：Word 正文 20 万字；Excel 30 张表、50 万个格子；PPT 60 页、每页 14 条要点、表格 16 行 8 列。超了返回失败并告诉模型怎么拆，不写文件。

图片（Word 里单独一行的 `![说明](路径)`、PPT 的 `image`）只读本机文件：按文件头认 PNG / JPEG / GIF，不认 SVG，单张 10 MB 以内，**不下载网址**。读不到的留占位文字，并在工具结果里列出来。

## 安全

- 判定和 `write_file` 一样：`ctx.AssessWrite(path)`（权限模式 + 工作区 + 参考文件夹只读）；
- 覆盖已有文件前 `FileBackup.Capture`，记 `FileChange`，「改动了 N 个文件」里能还原；
- 归在写文件一类：`ExpertRuntime.WriteTools`（只读专家去掉）、`ToolKinds.Write`（专家禁用写文件类时一起禁）、`PlanMode.WriteTools`（计划模式去掉）、`LoopGuard.TargetTools`（反复重写同一文件会被提醒 / 停下）；
- 沙箱任务里去掉（`SandboxToolSet.Replaces`）：它写的是员工电脑，不能借沙箱例外；
- 服务端：`expert_registry.BUILTIN_TOOLS` 有它的中文名（专家白名单 / 禁用里能选），插件包 `WRITE_TOOLS` 把它算作写工具。

## 写入器

| 文件 | 做什么 |
| --- | --- |
| `Documents/DocxWriter.cs` | Word：标题、段落、列表（每个列表单独编号）、表格、引用、代码、分隔线、图片（内嵌 `wp:inline`，按页宽缩放，不放大） |
| `Documents/MarkdownBlocks.cs` | Markdown → `DocModel`；行内粗体 / 斜体 / 删除线 / 代码 / 链接；认不出的照原文当段落 |
| `Documents/XlsxWriter.cs` | Excel：inlineStr（不用共享字符串表）、表头样式、冻结首行、自动筛选、列宽按内容（中日韩字算两格）、`fullCalcOnLoad` |
| `Documents/PptxWriter.cs` | PPT：16:9，一个母版 + 一张空白版式，页面上的文本框 / 色块 / 图片 / 表格由写入器直接画，PowerPoint、WPS、LibreOffice 显示一致；要点多时字号自动缩小 |
| `Documents/OfficeImage.cs` | 认图片类型、读像素尺寸 |
| `Documents/OfficeParts.cs` | 三个写入器共用的 zip / 文档属性 / 颜色校验 |

v1 不做：演讲者备注、动画、图表对象、修改已有 Office 文件（整份重写）。要改已有文件里的个别格子 / 段落，仍然由模型按情况用命令或别的办法，并照常确认。

## 测试

- `client/tests/Flyknit.Core.Tests/OfficeDocumentTests.cs`：每个 XML 部件可解析、每条关系指向的部件存在、每个部件有内容类型；Markdown 拆块；Excel 数字 / 公式 / 百分比 / 日期 / 表名去重；PPT 页数、表格、图片、形状 id 不重复；颜色注入；工具的权限、备份、改动记录、错误提示，以及只读专家 / 计划模式 / 沙箱里没有它。
- 设环境变量 `FLYKNIT_OFFICE_DUMP=<目录>` 跑测试会把样例文件存下来，可再用 python-docx / openpyxl / python-pptx 打开、用 LibreOffice 转 PDF 看版面。
