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

v1 不做：演讲者备注、动画、图表对象。改已有文件见下一节。

## 读、改已有文件（`read_document` / `edit_document`）

员工最常见的需求是「在这个模板 / 这份报表上改」，整份重写会丢掉原来的版式。这两个工具直接在原文件的 XML 上做小改动，**没动的部件原样照抄**（图片、样式、宏、图表、自定义 XML），所以格式都在。同在功能模块 `OfficeDocumentsRunExtension` 里，命令行由 `HeadlessSession` 直接加。

### read_document（只读，不用确认）

| 格式 | 读出来的样子 |
| --- | --- |
| Word | 段落 `P1`、`P2`…（带样式名、列表、`[图片]`），表格 `T1`… 按行列出；页眉页脚单独列 |
| Excel | 先列出每张表和已用范围；再按行列出格子 `B3=值`，公式写成 `E3=[=C3*D3] 1250`；日期按格子的格式显示；列出合并单元格。`sheet` / `range` / `start_row` / `max_rows` 翻页 |
| PPT | 按页列出每个文本框（形状名 + 文字）和表格 |

编号和 `edit_document` 用的是同一套（`Documents/WordParts.cs`、`Documents/XlsxParts.cs`）。正文 6 万字截断并提示怎么接着读。

### edit_document（写，和 write_file 同一套权限）

`operations` 按顺序执行，**全部成功才写文件**；哪一步对不上（找不到要换的字、编号不对、写进合并区……）整份不写，返回「第 N 步：原因。文件没有改动」。最多 60 步、2 万个格子、一次加 5000 行。

| op | 格式 | 做什么 |
| --- | --- | --- |
| `replace` | 全部 | 换文字。按整段拼起来找（Word 常把一个词拆在几个格式块里），换进去的字沿用匹配开头那一块的格式；换行变成 Word 的 `w:br` / PPT 的 `a:br`。Word 含页眉页脚，Excel 含共享字符串和内联文字。`all`（默认 true）、`optional`（找不到不算失败） |
| `fill` | 全部 | `values` 里的每个键替换 `{{键}}`；没出现的占位符记一句提醒，一个都没对上才失败 |
| `set_paragraph` / `insert_paragraphs` / `delete_paragraphs` | Word | 按编号（`P3`）或内容（`containing` / `after_text`）找段落；插入的段落复制参照段落的段落格式和字体（列表、缩进都在），`after:"end"` 加在正文末尾（`sectPr` 前）；带图片的段落不整段重写，带分节符的段落不删 |
| `table_add_rows` / `table_set_cell` | Word | 照模板行（默认最后一行）复制出新行再填字，字体、底色、边框和原表一致；新行去掉跨行合并 |
| `set_cells` | Excel | 数字存数字、`=` 开头存公式、`null` 清空（样式保留）、文字存内联字符串；日期格式的格子里写 `2026-12-01` 存成日期序号；原来是数字的格子写「13.5」还按数字存；新格子沿用同列上方格子的样式；共享公式的起点、数组公式、合并区里非左上角的格子拒绝 |
| `append_rows` | Excel | 接在最后一行有内容的行下面，行高和各列样式照最后一行；紧贴在下面的「表格」（ListObject）和筛选范围跟着扩大；`dimension` 跟着扩大 |

Excel 改过以后：删掉 `calcChain.xml`（连同关系和内容类型，留着 Excel 会提示修复）并设 `calcPr fullCalcOnLoad="1"`，打开时全部重算。

安全：`Assess` 按**写入目标**（`save_as` 或原文件）走 `ctx.AssessWrite`；覆盖前 `FileBackup.Capture`、记 `FileChange`，能还原；文件上限 60 MB；带打开密码 / 旧格式的给出原因；XML 用禁 DTD、单部件有上限的读取器。和 `create_document` 一样归在写文件一类（只读专家、计划模式去掉，`ToolKinds.Write`、`LoopGuard.TargetTools`），沙箱任务里两个都去掉（读写的都是员工电脑上的文件）。`read_document` 不在写文件名单里，计划模式和只读专家里能用。

## Keynote 讲演 / Pages 文稿 / Numbers 表格（Mac）

iWork 的文件格式是苹果私有的（压缩包里是 protobuf），自己解析不稳，所以交给 App 自己做：Core 定接口 `Documents/IWork.cs`（`IWorkConverter` + 对应表 `IWorkFormats`），Mac 宿主实现 `Flyknit.Mac/Mac/Services/MacIWorkConverter.cs`。只有装了任意一个 iWork App 的 Mac 上，`OfficeDocumentsRunExtension` 才拿到转换器；Windows 和没装的 Mac 什么都不变。

- `read_document` 认 `.key / .pages / .numbers`：交给 App 导出成 `.pptx / .docx / .xlsx` 放到临时目录，按 Office 读，读完删掉；原文件不动，只读不确认。没装对应 App 时告诉 AI 让员工导出成 Office。
- `convert_document`（新）：`.key→pptx/pdf`、`.pages→docx/pdf`、`.numbers→xlsx/pdf`，反过来 `.pptx→keynote`、`.docx→pages`、`.xlsx→numbers`，Office 也能出 PDF。App 先存到临时目录，再按写文件那一套写到目标：`ctx.AssessWrite(目标)`、覆盖前备份、记 `FileChange`，能还原。和 `create_document` 一样在写文件名单里（只读专家、计划模式、沙箱任务去掉）。员工要 iWork 格式时 AI 先 `create_document` 出 Office 再转，提示词里有这几句（只在有 iWork 时加）。
- 怎么交给 App：固定的 AppleScript 交给 `/usr/bin/osascript`，文件路径作为参数传（不拼进脚本）；App 原来没开就做完退出，原来开着只关掉我们打开的那份、不保存；3 分钟没做完就放弃。第一次用时系统问「FlyknitBuddy 想要控制 Keynote」（Info.plist 加了 `NSAppleEventsUsageDescription`），拒绝过的报错里写明去「系统设置 → 隐私与安全性 → 自动化」打开。
- 预览：`IWorkPreviewProvider` 取文件里自带的封面图（`preview.jpg`、老版本的 `QuickLook/Preview.jpg`）显示，并提示完整内容用 App 打开；不用开 App，Windows 上也能看。
- 测试：`IWorkTests`（对应表、用假 App 测读 / 转 / 备份 / 改动记录 / 权限 / 出错不写文件、模块只在有 iWork 时加工具、封面预览）。真的让 Keynote 打开导出要在装了 iWork 的 Mac 上试（CI 机器没装）。

## 测试

- `client/tests/Flyknit.Core.Tests/OfficeEditTests.cs`：在 `Fixtures/office` 里由 python-docx / openpyxl / python-pptx 生成的真实文件上测（Excel 补了 calcChain）：读出来的编号、地址、公式、合并单元格；拆块占位符填写后格式还在、页眉也换了；表格加行照模板行格式；段落插入 / 改写 / 删除，`sectPr` 还在末尾；某一步失败文件一字节不变；另存不动原件；Excel 数字 / 日期 / 文字 / 公式 / 清空、新格子顺序和样式、`dimension`、`calcChain` 删干净、`fullCalcOnLoad`；加行扩大「表格」范围；合并区 / 不存在的表拒绝；PPT 跨块替换和换行；权限按写入目标判、各名单里的位置。
  设 `FLYKNIT_OFFICE_DUMP=<目录>` 会把改完的文件留下，可用 python-docx / openpyxl / python-pptx 打开、LibreOffice 转 PDF / CSV 核对（公式重算结果）。

- `client/tests/Flyknit.Core.Tests/OfficeDocumentTests.cs`：每个 XML 部件可解析、每条关系指向的部件存在、每个部件有内容类型；Markdown 拆块；Excel 数字 / 公式 / 百分比 / 日期 / 表名去重；PPT 页数、表格、图片、形状 id 不重复；颜色注入；工具的权限、备份、改动记录、错误提示，以及只读专家 / 计划模式 / 沙箱里没有它。
- 设环境变量 `FLYKNIT_OFFICE_DUMP=<目录>` 跑测试会把样例文件存下来，可再用 python-docx / openpyxl / python-pptx 打开、用 LibreOffice 转 PDF 看版面。
