# 朗读回答

AI 回答下面的「朗读」按钮。两种声音来源，员工端自动选：

| 来源 | 什么时候用 | 说明 |
| --- | --- | --- |
| 线上朗读（服务端 `tts` 场景） | IT 在「模型路由」给「朗读」配了模型，并且这种语言配了音色 | 声音自然，不用每台电脑装语音包；按次计入用量（`usage_daily` 的 `tts` 场景） |
| 电脑自带语音（WebView2 `speechSynthesis`） | 没配朗读模型、老服务端、这种语言没音色、这段有受保护信息、语音服务忙或连不上 | 不联网、不花额度；越南语要装 Windows 越南语语音 |

## 服务端（`app/services/tts.py`、`app/routers/speech.py`）

- `GET /api/v1/speech/tts-status` → `{enabled, model, languages}`（配了音色的语言：`zh` / `en` / `vi`）。
- `POST /api/v1/speech/synthesize`，`{text, language}`（一次最多 500 字）→ 音频字节（`audio/wav`、`audio/mpeg`……）。
  失败时 `{"error": {"message", "kind", "retryable"}}`，`kind`：`not_configured`（503）、`unsupported_language`（422）、
  `protected`（422）、`content_blocked`、`busy`（429 / 连不上）、`bad_request`（400 / 413）、`tts_failed`。
- 上游按模型名选接口（和阿里官方 dashscope SDK 2.x `resources/audio/http_tts.py` 一致）：

  | 协议 | 模型 | 接口 |
  | --- | --- | --- |
  | `dashscope_qwen` | qwen3-tts-flash、qwen-tts | `POST {根}/api/v1/services/aigc/multimodal-generation/generation` |
  | `dashscope_speech` | qwen-audio-*-tts、cosyvoice-* | `POST {根}/api/v1/services/audio/tts/SpeechSynthesizer` |
  | `openai` | 其他厂商 / 自建 | `POST {base}/audio/speech`，直接回音频 |

  百炼两个接口的请求体都是 `{"model", "input": {"text", "voice", "language_type"?}, "parameters"?}`，非流式时音频在
  `output.audio.url`（24 小时有效），**服务端下载下来再交给员工端**，员工电脑不用连阿里。
- 模型配置的 `extra_body`（后台「额外参数」）：
  - `tts_voices`：语言 → 音色，如 `{"zh": "Cherry", "en": "Cherry", "vi": "<支持越南语的音色>"}`。
    没填时 qwen3-tts / qwen-tts 默认中文、英文用 `Cherry`；**qwen3-tts-flash 不支持越南语**，要越南语请换支持越南语的模型并填音色。
  - `tts_language_types`：语言 → `language_type`（qwen3-tts 默认 `Chinese` / `English`）。
  - `tts_input`（额外 input 字段，如 `format`、`sample_rate`）、`tts_parameters`（语速、音量等）、`tts_api`（强制协议）。
- **受保护信息不外发**：回答里可能有网关替员工还原回来的姓名、手机号、合约号。开了数据保护时，服务端先用同一套规则检查这段文字，
  有命中就回 `protected`，这段改用电脑自带语音念（换成代号再念没意义）。
- 场景不设备用模型（音色参数各家不同）。

## 员工端

- `Flyknit.Core/Speech/ReadAloudFeature.cs`：界面桥模块 `readAloud.status`（缓存两分钟）/ `readAloud.synthesize`（base64 音频）。
- `client/web/src/features/readaloud/store.ts`：按句子切段（线上每段 ≤ 280 字），**播一段、取下一段**；某段失败按 `kind` 决定这一段
  改用本机语音还是后面全部改用本机语音；首段准备时按钮显示转圈。切换对话、AI 开始新一轮时停。
- 语音对话的播放器（`createSpeaker(onSource)`）改用本机语音时回调原因（`notConfigured` / `noVoice` / `failed` + 服务端原话），浮层底下显示「现在用的是电脑自带的声音：……」，员工能拿这句去找 IT。

## 后台测试

`POST /admin/models/{id}/test`：模型配在 `tts` 场景上（主或备用），或模型名像语音合成（`tts` / `cosyvoice` / `sambert`）时，不发对话请求，而是用和员工端一样的代码（`speech.tts_target_from` + `tts.synthesize`）真的念一句，返回 `kind: tts`、有音色的语言、音频（base64）；没配音色、上游报错时 `ok: false` 带原因。后台收到音频直接播放。

## 测试

- 服务端 `tests/test_tts.py`：没配模型、设备鉴权、qwen3-tts 请求体与下载、SpeechSynthesizer + 自定义音色、OpenAI 兼容、上游限流、
  字数上限、受保护信息不调上游、用量计数。
- 员工端 `ReadAloudFeatureTests`：base64 返回、空 / 超长不发请求、失败原因透传、网络错误变 busy、状态缓存与过期、老服务端、
  `not_configured` 立刻关掉线上。
- **需要真机验证**：上游接口按 SDK 源码实现、用模拟上游测试；第一次配好后请用真实密钥朗读一条确认音色和语速。
