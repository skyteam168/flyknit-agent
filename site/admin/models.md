# 配置模型

员工端发请求时不指定具体模型，只说**场景**，服务端按场景路由到你配置的模型：

| 场景 | 用途 |
| --- | --- |
| `agent` | 办事（调用工具） |
| `code` | 开了开发者工具的办事任务（没单独配置时用 `agent` 的模型） |
| `chat` | 对话 |
| `translate` | 翻译 |
| `title` | 生成标题、整理记忆这类短请求 |
| `vision` | 带图片的请求 |
| `embedding` | 向量（按意思检索记忆；不配就只按字面匹配） |
| `asr` | 语音转文字 |
| `background` | 后台整理：压缩长对话、任务复盘、整理记忆、判断任务是否卡住（不配就用办事的模型） |
| `asr_realtime` | 实时语音识别（录音纪要：电脑上开会边说边转文字；语音对话：和 AI 说话），还要在安全中心打开「录音纪要」或「语音对话」，两者共用每天的转写分钟数 |
| `asr_file` | 录音文件转写（手机录音纪要：手机录完的整场会议在服务端整段转写，选文件转写模型：百炼 paraformer-v2、fun-asr 或 qwen3-asr-flash-filetrans。配成只收短音频的 qwen3-asr-flash 时会自动改用 qwen3-asr-flash-filetrans）；要区分发言人，在模型的「额外参数」里写 `{"file_parameters": {"diarization_enabled": true}}` |
| `image` | AI 生图（阿里百炼 qwen-image-plus / qwen-image-max、万相 wan2.x-t2i，或其他 OpenAI 兼容的生图服务），还要在安全中心打开「AI 生图」 |

默认一个模型管所有场景，也可以给不同场景配不同模型，并设置**备用模型**：主模型出问题时自动切过去。

**省钱建议**：给「后台整理」配一个便宜快速、上下文够长（建议 3 万 token 以上）的模型。压缩长对话、任务结束后的复盘、整理记忆这些员工看不到结果的调用会改用它，
不再占用办事的大模型。请求太长、带工具或图片时会自动用回办事的模型，不会因为省钱把事情做坏。

## 用管理后台配置

管理后台「模型」页：先添加提供方（地址和密钥），再添加模型，最后在场景路由里选每个场景用哪个模型。

## 用命令行配置

在 `server` 目录执行（Docker 部署时前面加 `docker compose exec server`）：

```bash
# OpenAI 兼容的内部推理服务
python -m scripts.setup_model --base-url http://<模型服务地址>/v1 --model <模型名> --name <显示名>

# 云上的模型服务：--sync 同步全部对话模型，员工可以在输入框里切换
python -m scripts.setup_model --provider-name <名称> --base-url <服务地址> --api-key <密钥> --sync --model <默认模型>

# 查看当前配置
python -m scripts.setup_model --list
```

`--scenes agent,chat` 只配某几个场景，`--fallback` 设为备用模型。

## 思考模式

不同模型打开「深度思考」的参数写法不一样。在模型设置里选「思考开关写法」和「思考回传」，员工端不用针对某家模型做特殊处理。

## 额度

管理后台「配额与用量」：设每台电脑每天的 token 上限（全局默认，也可以单独调整某台）。超额后服务端直接拒绝，员工界面提示联系 IT。
