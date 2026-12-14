# 出图：AI 生图 + 排版成图

员工说「画一张…」「出张海报」时一定能出图：

| 工具 | 适合 | 怎么出 | 条件 |
| --- | --- | --- | --- |
| `generate_image` | 照片、产品效果图、插画、配色方案、创意图 | 服务端调生图模型（阿里百炼 Qwen-Image / 万相，或 OpenAI 兼容服务） | 安全中心「AI 生图」打开 + 「模型路由」给 `image` 场景配了模型 |
| `edit_image` | 改已有图片：换背景、去杂物、改颜色、加元素，或把几张参考图合成一张 | 服务端调改图模型（千问 qwen-image-edit、万相 2.6+ 图像编辑） | 同上，并且 `image_edit` 场景配了改图模型，或 `image` 场景的模型本身能改图 |
| `render_image` | 通知、海报、排班表、价签、流程图、数据图表（要中文字准确的） | AI 写 HTML/SVG，员工端在看不见的 WebView2 里画成 PNG | 一直有（不花钱、不联网） |

两个都只在**办事**模式里有（对话模式没有工具，模型会提醒员工切到办事模式）。图片存进工作区的「图片」文件夹，
在对话里直接显示，能在「改动」里一键还原；写文件照常过权限（仅可查看时不能出图）。

## 服务端（`app/services/image_gen.py`、`app/routers/images.py`）

模型和密钥只在服务端。按模型配置的 `extra_body.image_api` 选协议，不填就自动判断：

| 协议 | 模型 | 接口 |
| --- | --- | --- |
| `dashscope_sync` | qwen-image / -plus / -max，wan2.6+，z-image | `POST {根}/api/v1/services/aigc/multimodal-generation/generation`，`input.messages=[{role:user, content:[{text}]}]`，图在 `output.choices[].message.content[].image` |
| `dashscope_async` | wanx-v1、wanx2.x-t2i、wan2.2/2.5-t2i | `POST {根}/api/v1/services/aigc/text2image/image-synthesis` + `X-DashScope-Async: enable` → `output.task_id`；轮询 `GET {根}/api/v1/tasks/{id}`（1 秒起翻倍、最多 8 秒一次、最多等 3 分钟），`SUCCEEDED` 时图在 `output.results[].url` |
| `openai` | 其他厂商 / 自建 | `POST {base}/images/generations`，`response_format=b64_json` |

（协议细节按阿里官方 dashscope SDK 2.x 的 `resources/images.py`、`_jobs.py` 核对；`{根}` 由提供方地址去掉 `/compatible-mode/v1` 得到。）

- 员工端只选形状（方图 / 横图 / 竖图），服务端换成各模型的尺寸：Qwen-Image 1328\*1328、1664\*928、928\*1664；万相 1024\*1024、1440\*810、810\*1440；OpenAI 1024x1024、1536x1024、1024x1536。
- 额外参数（`prompt_extend`、`watermark`、`style`……）IT 写在模型配置的 `extra_body.image_parameters` 里。
- 百炼图片地址只有 24 小时有效、员工电脑也未必连得上：**服务端下载下来再给员工端**（base64，单张最大 20 MB），服务端不留图。
- 开关：安全中心 `image_generation`（默认关、锁定），`image_daily_limit`（每台电脑每天最多几张，默认 20），都按全厂 → 部门 → 单台。
  按要的张数先检查，只按真正生成出来的张数记（`usage_daily` 的 `image` 场景）。
- 描述照常经过数据脱敏（姓名、手机号、企业字典……换成代号再发出去）。
- 每次生成写一条审计（`tool_name=image.generate`，描述在 `arguments` 里，按聊天内容那一档权限才能看）。
- 内容审核挡下（`DataInspectionFailed`）、欠费、限流等都翻成员工看得懂的中文；`GET /api/v1/images/status` 告诉员工端开没开、今天还剩几张。
- 生图场景不设备用模型（按张计费，失败多半是内容审核，换模型也一样）。

### 改图（`image_edit` 场景）

- 请求里带 `images`（1～3 张，base64，每张 ≤ 10 MB，png / jpeg / webp / bmp 按文件头认），服务端转成 data URI 放进
  `input.messages[0].content`：`[{image}, {image}…, {text}]`，只走 `dashscope_sync` 协议（异步、OpenAI 兼容协议带参考图直接 503 说明不支持）。
- 选模型：`image_edit` 场景配了就用它；没配时 `image` 场景的模型名以 `qwen-image-edit` / `wan2.6-image` / `wan2.7-image` 开头也能改图；都不行时
  `GET /api/v1/images/status` 的 `edit_enabled=false`，员工端不注册 `edit_image`。
- 形状默认 `keep`（不传 `size`，按原图比例出），员工要求横 / 竖 / 方时照常换尺寸。
- 开关、每日张数、脱敏、审计和生图共用（审计摘要写「改图 N 张…参考图 N 张」）。

### 图片批量处理（内置技能 `image-processing`）

改尺寸、裁剪、压缩、转格式、加文字 / 图片水印、拼图、加边框这些不需要模型，走内置技能 `app/builtin_skills/image-processing`：
`scripts/img.py` 用 Pillow 在员工电脑上处理，结果放进「处理后」文件夹、原图不动；脚本运行照常按命令策略确认。见 docs/skill-market.md。

## 员工端

- `Flyknit.Core/Images/ImageTools.cs`：`GenerateImageTool`、`EditImageTool`（工作区里的 1～3 张图，png/jpg/webp/bmp、≤ 10 MB，结果存成「原名-修改」）、`RenderImageTool`、`ImageRunExtension`（功能模块）。
- `Flyknit.Client/Services/HtmlImageRenderer.cs`：屏幕外的 WebView2，**拦下所有网络请求**（AI 写的页面不能借渲染把东西发出去）、
  不弹窗不下载；按内容算高度，短图截 2 倍清晰度，超过 16000 像素算画不了；一次只画一张。截图和「分享图片」同一套 DevTools 调用。
- 品牌素材库（docs/brand-kits.md）：`RenderImageTool` 渲染前把 HTML 里的 `brand:编号/文件编号` 换成本机缓存文件的 `data:` 地址（渲染照旧不联网）。
- 工具结果告诉模型「你看不到图片内容」：不让它编造图里画了什么。

### 对话里的显示（`client/web/src/features/imagegen/`）

参照 ChatGPT 的生图体验：`generate_image` / `edit_image` 这两次调用不画默认的工具卡片，画成图片卡（工具卡扩展点 `toolCards.ts`）：

- 在画：一片「呼吸」的点阵（canvas，几团光在点阵里游走，经过的点变大变亮），左上角阶段文字（理解描述 → 布置场景 → 生成初稿 → 细化细节 → 马上就好；改图换成读取参考图、重新绘制），右下角百分比。
  生图接口一次请求等结果、没有真实进度，**百分比按时间估**（99 × (1 − e^(−秒/16))，到 99% 停住），阶段跟着百分比换；系统开了「减少动态效果」时点阵不动。
- 等员工确认（写工作区要确认时）：点阵变暗，写「确认后开始画图」，确认按钮照旧在输入框上方的确认条里。
- 画好了：图片直接显示在对话里（从工具结果的「- 路径」行取文件），点开进大图查看器；鼠标移上去：编辑（把「修改这张图片（路径）：」放进输入框，员工接着写怎么改，AI 用 `edit_image`）、复制（转成 PNG 放进剪贴板）、在文件夹中显示、用系统程序打开。
- 没画成（失败、被拦、员工拒绝）：照常显示默认工具卡片和原因。
- 图片已经在对话里，画好时不再自动在右侧打开预览（`suppressAutoPreview`）；下面的文件卡片照旧能点开预览。
- 这些卡是给员工看的内容，这一轮做完后不折进「已完成 N 步」。

## 测试

- 服务端 `tests/test_images.py`：千问同步协议、万相异步任务轮询（含一张被审核挡下）、OpenAI 兼容；审核失败不计数；任务失败；
  默认关 / 没配模型 / 设备鉴权；每天张数上限；描述脱敏 + 审计；协议自动判断。
- 员工端 `ImageToolsTests`：存进「图片」文件夹、文件名去掉路径、同名不覆盖、改动可还原；失败提示改用 render_image；
  写文件过权限；render_image 宽度封顶、太长拒绝、画不出来如实说；功能模块按开关和渲染能力出场、剩余张数不进系统提示词、对话模式只提醒。
- **需要真机验证**：`HtmlImageRenderer` 是 WPF + WebView2，只在 Linux 上做了编译检查；百炼接口按 SDK 源码和文档实现、用模拟上游测试，
  第一次配好后请用真实密钥生成一张确认。
