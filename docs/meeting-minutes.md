# 录音纪要

员工开会时录音（麦克风 + 电脑播放的声音），实时转写；结束后自动开一个「整理纪要」的任务交给 AI。参照千问「录音纪要」。

## 整体

```
员工电脑（录音、存文件）──PCM 16kHz──▶ 我们的服务端 /api/v1/speech/realtime ──▶ 百炼实时识别
        ▲                                         │
        └──────── partial / final（统一格式）◀─────┘
结束 → transcript.txt（作为「粘贴的文本」）→ 对话模式新任务「录音纪要：… 帮我总结录音内容」
```

- 密钥、上游地址只在服务端；员工电脑只连我们的服务端（设备令牌）。
- 录音、转写、笔记只存在员工电脑上：`%APPDATA%\Flyknit\meetings\{id}\`（audio.wav、meeting.json、transcript.txt）。

## 服务端

- 场景 `asr_realtime`（后台「模型路由」→「实时语音识别」），不设备用模型。
- 安全中心：`meeting_minutes`（默认关、锁定），`meeting_daily_minutes`（每台电脑每天转写分钟数，默认 240）。都按全厂 → 部门 → 单台。
- `GET /api/v1/speech/meeting-status` → `{enabled, configured, daily_minutes, used_seconds, left_seconds}`。
- `WS /api/v1/speech/realtime`（`Authorization: Bearer 设备令牌`）：
  - 员工端 → `{"type":"start","language":"zh-CN"}`，然后二进制 PCM（16kHz 单声道 16 位，约 100 毫秒一块），最后 `{"type":"stop"}`；
  - 服务端 → `{"type":"ready"}`、`{"type":"partial"|"final","text","begin","end"}`（毫秒，这一段开始算）、
    `{"type":"error","message","kind"}`（`disabled` / `not_configured` / `quota_exceeded` / `busy` / `asr_failed`）、`{"type":"closed","seconds"}`。
- 上游协议按模型名选（`app/services/asr_realtime.py`，按阿里官方 dashscope SDK 2.x 核对）：

  | 协议 | 模型 | 要点 |
  | --- | --- | --- |
  | task（任务式） | paraformer-realtime-*、fun-asr-realtime、gummy-realtime-* | `wss://…/api-ws/v1/inference`；`run-task`（task_group=audio, task=asr, function=recognition, parameters: format/sample_rate/language_hints/vocabulary_id）→ `task-started` → 二进制音频 → `result-generated`（`output.sentence`，`end_time` 为空或 `sentence_end=false` 是临时结果）→ `finish-task` → `task-finished` |
  | realtime（会话式） | qwen3-asr-flash-realtime、qwen3-livetranslate-* | `wss://…/api-ws/v1/realtime?model=…`；`session.update`（input_audio_format=pcm、sample_rate、input_audio_transcription.language、server_vad）→ `input_audio_buffer.append`（base64）→ `conversation.item.input_audio_transcription.text / .completed` → `session.finish` |

  模型配置 `extra_body`：`realtime_api`（强制协议）、`asr_vocabulary_id`、`hotwords`、`realtime_parameters`（并进 parameters / session）。全厂热词沿用「语音转文字」页。
- 用量：`usage_daily` 的 `asr_realtime` 场景，**「次数」记的是秒数**；超过当天剩余时长当场停（录音不受影响）。
- 审计：每段一条 `meeting.transcribe`（只有秒数和模型，不记内容）。

## 员工端

- `Flyknit.Core/Meetings`：
  - `PcmAudio.cs`：`StreamResampler`（多声道 → 单声道、线性插值到 16kHz，跨块无接缝）、`PcmMixer`（按真实时间取、哪路不够补静音、积压超过 1 秒丢旧）、`WavFileWriter`（边录边写，结束补文件头）；
  - `MeetingSession`：录音节奏按真实时间（每 100 毫秒），写文件、送转写；暂停 = 结束这一段，继续 = 新的一段（时间偏移 = 录音文件长度）；
    转写断了不影响录音、5 秒后后台重连；`disabled` / `not_configured` / `quota_exceeded` 不再重连；
  - `MeetingStore`：本机存储；`WriteTranscript` 写交给 AI 的转写稿（开头是整理要求：主题、要点、结论、待办；不编造；内容太少如实说明）；
  - `MeetingFeature`：界面桥 `meeting.status / start / pause / resume / stop / sources / notes / list / link`，事件 `meeting.state / segment / partial / level / error`；
  - `ServerRealtimeTranscriber`：`ClientWebSocket` 连服务端。
- 宿主：`MicAudioSource`（复用 waveIn，边录边送不留内存）、`LoopbackAudioSource`（WASAPI 环回，系统 COM 接口，不引第三方库；没声音播放时不给数据，静音由混音器补）。
  转写稿 `meetings\*\transcript.txt` 和粘贴文本同一档，可以整段交给模型（`WebBridge.IsPastedText`）。
- 界面 `features/meeting`：侧栏「录音纪要」（IT 没开不显示，录音中红点）、Ctrl+K 操作；录音页左转写、右笔记、底部浮动控制条；
  结束后 `newConversation('chat')` + 转写稿附件 + `send()`，再 `meeting.link` 记下对话 ID；转写少于 20 字不交给 AI。

## 测试

- 服务端 `tests/test_meeting_realtime.py`：开关 / 没配模型 / 设备鉴权、两套协议的请求和结果翻译（假上游 WebSocket）、每天时长上限、上游出错、按模型名选协议。
- 员工端 `MeetingTests`：重采样、混音、WAV、本机存储与转写稿、录音会话（偏移、暂停继续、断线重连、额度用完不重连、录音不受转写影响）、界面桥。
- **需要真机验证**：WASAPI 环回和 waveIn 只在 Linux 上做了编译检查；百炼实时识别按 SDK 源码实现、用假上游测试，配好后请实际开一场会确认（尤其越南语：要选支持越南语的模型）。

## 第二期

区分发言人（会后对整段录音跑带 diarization 的文件识别回填）、实时翻译（gummy / livetranslate 或翻译场景）、纪要模板、章节、会议面板（播放器 + 转写 / 纪要 / 章节 / 笔记）、开会提醒、全局快捷键。
