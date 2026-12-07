# Office / PDF 预览

右侧分屏和资料库里预览 PPT、Excel、Word、PDF。全部在员工电脑本机解析，**不引第三方库、不调 Office、不联网**。

## PPT（.pptx / .pptm / .ppsx）

`Flyknit.Core/Preview/Pptx` 把每一页画成一份完整的 HTML，界面放进 `sandbox=""` 的 iframe 显示，
效果尽量和 PowerPoint 里一样（位置、颜色、字体、形状、图片、表格、图表）。

| 文件 | 负责 |
| --- | --- |
| `OoxmlPackage.cs` | 读 zip 里的部件和关系（rels），路径纯字符串解析出不了包；XML 禁 DTD、单个部件 40 MB 上限 |
| `DrawingColor.cs` | 主题（颜色、字体、填充样式）、颜色映射 clrMap、颜色修饰（lumMod / lumOff / tint / shade / alpha…） |
| `ShapeGeometry.cs` | 预设形状（圆角矩形、箭头、五边形、对话框…）和自由曲线 custGeom 转成 SVG 路径；文字区内缩 |
| `PptxRenderer.cs` | 页序（`presentation.xml` 的 `sldIdLst`）、页面尺寸、图片预算 |
| `SlideRenderer*.cs` | 一页：背景、母版 / 版式装饰、形状、文字、图片、组合、表格、图表、SmartArt |

### 继承

页面 → 版式 → 母版：占位符按 `idx`、再按类型对上，位置和文字样式一级级往上找；
文字样式链：本段 → 形状 `lstStyle` → 版式 / 母版同名占位符 → 母版 `txStyles`（title / body / other）→ `defaultTextStyle`。
母版和版式上的非占位符形状（logo、色块）照画，`showMasterSp="0"` 时不画。

### 能画的

- 纯色 / 渐变 / 图片填充（含裁剪）、线条（虚线、箭头）、阴影以外的大部分形状效果；
- 段落：对齐、缩进、行距、段前段后、项目符号（字符 / 编号）、自动缩小字号（normAutofit）、竖排；
- 表格：表格样式（`tableStyles.xml`，缺了用默认的「中度样式 2 - 强调 1」）、合并单元格、条带行；
- 图表：柱形 / 条形（簇状、堆积）、折线、面积、饼图、圆环，用文件里缓存的数值，图例、坐标轴按 Excel 的规则取整；
- SmartArt：用文件里保存好的绘图（`dsp`）；嵌入的 OLE 对象：用它的预览图。

### 画不了 / 和 PowerPoint 不同的

- 动画、切换、视频音频；阴影、发光、三维等效果；艺术字变形；
- EMF / WMF 图片（显示灰框）；单张图超过 8 MB 或全部图片超过 30 MB 的也显示灰框；
- 电脑上没有的字体用相近字体代替，换行位置可能略有不同；
- 超过 200 页只显示前 200 页；
- 旧版 `.ppt`（97-2003 二进制格式）不解析，提示「用默认应用打开」或另存为 `.pptx`。

某一页出错只影响这一页（显示「这一页没能画出来」），整份文件读不了时退回只显示文字。

### 安全

文件内容是不可信输入，画出来的 HTML 要保证碰不到界面：

- 每页自带 CSP：`default-src 'none'; img-src data:; style-src 'unsafe-inline'`，不加载任何外部资源；
- iframe `sandbox=""`：不跑脚本、不提交表单、不弹窗、独立的空白源；上面盖一层透明板接点击；
- 文字一律 HTML 转义；颜色只输出 `#hex` / `rgba()`；字体名只留字母数字空格；
- 图片只认包内嵌入的（`r:embed`），外部链接（`r:link`、网址）不加载；
- 图片在页面里只写占位符 `fkimg-N-`，data URI 在 `PreviewDocument.Images` 里各存一份（母版 logo 不会每页重复一遍），
  界面替换时只认表里有的、以 `data:image/` 开头的。

### 界面

`client/web/src/components/SlideView.vue`：上一页 / 下一页、跳页下拉、方向键 / PageUp / PageDown 翻页、全屏放映（点一下下一页，Esc 退出）、
演讲者备注显示在下面。宿主返回 `kind: "slides"`，每节带 `html`、`notes`，文档带 `aspect`（宽 / 高）和 `images`。
每节的 `text` 仍是这一页的文字（加 `【备注】`），供改动对比和搜索用。

## Excel（.xlsx / .xlsm）

`XlsxPreview.cs`：

- 工作表的顺序和名字按 `workbook.xml` + 关系表（不是 `sheetN.xml` 的编号）；隐藏的表标「（隐藏）」，`veryHidden` 的不显示，图表工作表跳过；
- 单元格按它的数字格式显示：日期 / 时间（含 1904 日期系统）、百分比、千分位、小数位、货币符号和单位、科学计数，`TRUE/FALSE`、`#DIV/0!` 原样；
  认不出的格式按「常规」显示（最多 10 位小数，去掉浮点尾巴）；
- 省略的空单元格、空行按 `r` 补齐（连续空行超过 20 行只留 20 行），行尾空格子去掉；
- 按行流式读，每张表最多 1000 行、200 列，读够就停，大文件不整份载入内存；
- 公式显示文件里缓存的结果（Excel 保存时算好的），不重新计算；合并单元格、颜色、批注不显示。

## PDF

20 MB 以内读成 data URL；20～200 MB 走宿主的令牌地址（`https://media.flyknit.local/{令牌}`，和视频一样从磁盘读，不经过消息通道）；
再大提示用 PDF 阅读器打开。界面用 pdf.js（`PdfView.vue`）逐页画。

## 设了密码的文件

加密的 Office 文件其实是复合文档（`D0 CF 11 E0` 开头），提示「设了打开密码，请用 Office / WPS 输入密码后打开」，不报 zip 错误。
