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

## 第二期（已做）

- **区分发言人**：两路都开时按每 100 毫秒两路各自的能量（`PcmMixer.Pull(count, energies)`），一句话里麦克风明显更响（2 倍以上）标 `me`、电脑声音更响标 `remote`，差不多不标；
  上游模型给了 `speaker_id`（task 协议，IT 在模型的实时参数里开 `diarization_enabled` 且模型支持时），服务端透传为 `speaker`，员工端标 `s0 / s1…`，优先于按声音分。
  转写稿里写「我 / 对方 / 发言人N」，开头说明这三种标注的意思。
- **纪要模板**（`MeetingTemplates`）：general / production / quality / customer / training / interview，各自的整理要求写进转写稿开头；
  所有模板都要求最后加「## 章节」，每行「[开始时间] 标题」。`meeting.retemplate` 换模板重写转写稿，界面把它发进同一个纪要任务重新整理（录音中不能换）。
- **实时翻译**：`meeting.translate {id, index, target}`，一句一句经网关的 `translate` 场景（和划词翻译同一个提示词，服务端照常做数据保护和用量），
  目标语言只认 `Languages.TranslateTargets` 里的代码；译文存进 `MeetingSegment.Translations`，下次直接用。界面排队、宿主同时最多翻两句；失败只提示、不影响录音。
- **会议面板**（`features/meeting/MeetingPanel.vue`，右侧面板标签 `meeting`）：当前对话是某场的纪要任务（`meeting.list` 里 `conversationId` 对得上）时出现；
  播放器用 `files.preview` 给的媒体地址（和视频 / 音频预览同一套，支持拖动）；转写点一句跳过去；AI 纪要取这个任务最新的回答；章节从「章节」一节里解析 `[mm:ss] 标题`（`features/meeting/util.ts`）。
- **开会提醒**（默认关，员工自己在录音纪要页打开，存在本机设置 `MeetingReminder`）：宿主每 10 秒读一次
  `HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone`（`LastUsedTimeStop = 0` 表示正在用），
  认出腾讯会议、钉钉、Teams、Zoom、飞书、企业微信（`MeetingAppDetector`）后托盘气泡提醒一次；同一软件 30 分钟内不重复、正在录音时不提醒（`MeetingReminderGate`）。
  只读这几个注册表值，不碰音频、不读会议内容，**不会自动开始录音**。
- **全局快捷键** `meeting.toggle`（默认 Ctrl+Alt+R，设置里能改）：宿主推 `meeting.hotkey`，界面决定：没在录 → 打开录音纪要页；录音中 → 暂停；暂停中 → 继续。

### 第二期测试

- 服务端：task 协议的 `speaker_id` 透传。
- 员工端 `MeetingTests`：分路能量、按声音标说话人 / 模型编号优先、只开一路不标、转写稿里的模板和说话人、翻译只翻一次并存下、非法目标语言、换模板、提醒开关、认会议软件、提醒的去重和冷却。
- 界面：章节解析用 node 脚本跑过（`[mm:ss]` / `[h:mm:ss]`、只取章节一节、坏时间跳过）；模拟环境截图看过录音页、会议面板。
- **需要真机验证**：麦克风占用的注册表读法（不同 Windows 版本）、托盘气泡点击、Ctrl+Alt+R 是否被别的软件占用、按声音分说话人的准确度（会议室外放时两路都响会不标）。

## 会议面板编辑（参照千问）

- 标题旁的笔改标题（Enter 保存、Esc 取消）；右上角的笔进编辑模式、✓ 保存。录音中不能进编辑模式（录音页还在写笔记，免得互相覆盖）。
- `meeting.update {id, title?, notes?, summary?}`：只改传了的字段；标题不能为空、最长 100 字。正在录的那场改会话里的记录（`MeetingSession.Edit`，加锁后存盘并推 `meeting.state`），其余读盘改完存回。
- **AI 纪要富文本**：编辑器是 contenteditable + `execCommand`（和文档画布同一套：`documents.ts` 的 `renderDocument` / `htmlToMarkdown`），
  工具栏：撤销 / 重做、正文 / 标题 1～3、无序 / 有序列表、引用、加粗 / 斜体 / 删除线；粘贴只取纯文字。
  只有动过编辑器才存，存成 Markdown 放在 `MeetingRecord.Summary`；有值时面板显示它（章节也按它解析），没有就用纪要任务里 AI 最新的回答。
  「恢复 AI 版本」清空它；`meeting.retemplate` 换模板重新整理时也清空，让位给新版本。
- **附件**：`meeting.attach {id, paths}` 把员工用文件对话框（`files.pick`）选的文件复制到 `meetings\{id}\attachments\`，同名加「 (2)」；
  只收普通文件，单个不超过 100 MB、一场最多 20 个，失败的逐个报原因。大文件复制不占录音的锁（先复制，再加锁把记录加进去）。
  `meeting.detach {id, name}` 只认记录里有的名字（带路径、`..` 的一律找不到），删记录项和文件。
  附件**不自动发给 AI**：转写稿里只列文件名，员工要 AI 看内容时在纪要任务里自己加。
- 测试：`MeetingTests` 里改标题 / 笔记 / 纪要只动传了的字段、空标题、超长截断、换模板清空纪要、附件复制和重名、拒绝文件夹和不存在的文件、个数上限、删附件不能借名字删到别处、录音中改标题。
  界面在模拟环境跑过：改标题、编辑笔记、加附件、标题 2 / 有序列表 / 加粗、切标签后草稿还在、保存后显示「已编辑」。

## 历史：删除与分组

`meeting.list` 列出全部（最多 2000 场，按开始时间倒序），带 `group`、`template`；界面（`features/meeting/MeetingHistory.vue`）在本地搜索、
按时间（今天 / 昨天 / 近 7 天 / 本月 / 按月）或按分组分段折叠，一段先显示 8 条。

- `meeting.group {ids, group}`：分组只是记录上的一个名字（`MeetingRecord.Group`，最长 30 字，多余空白收成一个，空 = 移出分组），没有分组表，没人用的分组自然消失；
- `meeting.delete {ids}`：删整场文件夹（录音、转写稿、附件）；正在录的那场拒绝（`busy`），整批都不删。纪要任务（对话）不动；
- 重命名用已有的 `meeting.update {title}`（手机录的同样回传手机）。

## 手机录音

车间开会不一定有电脑：用绑定的手机录整场会，纪要在电脑和手机上都能看。

```
手机（16kHz WAV，每段 ≤10 分钟，边录边传）──POST parts──▶ 服务端 data/mobile_meetings/{id}/
  结束 → finish：按顺序拼成 audio.wav → 排队 → asr_file 场景整段文件转写（百炼临时 OSS + 异步任务，按句带时间、发言人）
  转好（ready）→ 叫醒绑定电脑的通道长轮询（ChannelPollOut.meetings）
电脑 ──GET 列表 / 下载录音──▶ 存成本机一场（PhoneId、PhoneName），写转写稿 → POST delivered：服务端删录音、清转写
     → 后台用 chat 场景整理纪要（AiSummary）→ PUT summary 回传 → 手机列表「纪要已好」，点开看
```

**员工端提醒、自动整理、导出**

- 领到一场：宿主推 `meeting.imported {id, title, summarized}`。后台整理成功（`summarized`）只提示一句；
  历史里点「查看纪要」开一个空对话挂上这场（`meeting.link`），面板显示 `aiSummary`，转写稿放进输入框附件，不再调模型重写。
  后台没整理成（模型出错、网关不通）时界面自动在**后台**开一个纪要任务（`startConversationInBackground`，不切换员工正在看的对话），
  答完把回答用 `meeting.update {aiSummary}` 记回这场并回传手机（员工改过的 `summary` 仍然优先）。
- 纪要任务的会议面板自动显示（`App.vue` 的 `showRight` 认 `meetingOf(currentId)`，员工关掉后不再自动弹）。
- 导出：`meeting.export {id, format: docx|txt, doc|text}`。正文由界面拼（`util.ts` `exportMarkdown`：标题、时间时长、AI 纪要、笔记、附件名；
  TXT 再经 `markdownToPlain` 去掉格式符号），Word 用 `markdownToDocModel` + `DocxWriter`；文件名宿主按「标题 日期」拼，
  保存位置由员工在另存为里选（宿主注入 `MeetingFeature.PickSaveFile`），不接受页面给的路径；TXT 带 BOM、换行 CRLF。

**手机端提醒与一直绑定**

- 上传完 / 上传失败用文字 toast；服务端每次状态变化推 `meeting.changed` 给**绑这台电脑的所有手机**。
  手机按「电脑已收到 / 纪要已好 / 转写失败」每场每一步只提醒一次（`fk.meetingSeen` 记在本地），前台 `showToast`、后台系统通知；
  连上时拉一次列表补提醒（只提醒最近一场；第一次装好时以前的会只记不提醒），录音纪要页收到推送立即刷新。
- 手机令牌不过期，只有解绑（手机上、电脑上、后台删）才作废。App 收到 4401 先问一次 `/me`，服务端明确回 401 才清掉绑定回扫码页，
  其它情况（网络断、服务器重启、刚换了令牌）继续 2～30 秒退避重连；电脑在不在线随 25 秒一次的 pong 更新。
- 重扫不丢：App 第一次运行生成安装编号 `install_id`（解绑也不清），配对时报给服务端；同一台电脑上同一个 `install_id` 沿用原来那行 `mobile_devices`，
  只换令牌（旧令牌作废、旧连接断开），录音纪要、办事绑定都在。录音纪要按**绑定的电脑**（`device_id`）列出和鉴权，换一部手机绑同一台电脑也看得到。
- 员工端重新注册后合并重复设备行（`device_identity._merge_into`）时，手机、手机录音、钉钉 / 手机通道绑定、绑定码都搬到保留的那行
  （这些表对设备级联删除，以前合并一次手机就被「解绑」，要重新扫码，录的会也没了）。

- 场景 `asr_file`（后台「模型路由」→「录音文件转写」），不设备用模型。请求体按模型分：
  paraformer / fun-asr 是 `input.file_urls`（数组），`language_hints` 只给 paraformer-v2 / fun-asr；
  千问 `*-filetrans` 是 `input.file_url`（单个）+ `enable_itn`，自己认语种。
  配成只收短音频的 `qwen3-asr-flash`（同步接口）时自动改用 `qwen3-asr-flash-filetrans`（`asr.long_model`）；
  上游回「url error」时错误信息里提示该选哪些文件转写模型。模型配置 `extra_body.file_parameters` 并进上游 parameters（如 `diarization_enabled`），
  `asr_vocabulary_id` 用上游注册的词表（文件转写不收现拼的热词）。结果两种形状都认：`output.result.transcription_url`（qwen3-asr-flash-filetrans）、
  `output.results[].transcription_url`（paraformer / fun-asr）。轮询最多 45 分钟。
- 开关跟着**绑定电脑**的安全设置 `meeting_minutes`；时长和电脑上的实时转写共用 `meeting_daily_minutes`（`asr_realtime` + `asr_file` 两个场景的秒数加起来）。
  开始录时剩余为 0 拒绝（429）；转写前时长不够标失败，原因写明，录音还在可以「重试」。
- 服务端（`services/mobile_meeting.py`、`routers/mobile_meetings.py`，表 `mobile_meetings`）：
  - 手机：`GET /api/v1/mobile/meetings/status`、`POST /api/v1/mobile/meetings`、`POST …/{id}/parts/{index}`（WAV，单段 ≤40 MB，重传覆盖）、
    `POST …/{id}/finish {parts}`（缺段、格式不一致拒绝）、`GET` 列表 / 详情（带纪要）、`POST …/{id}/retry`、`DELETE …/{id}`；
  - 电脑：`GET /api/v1/client/mobile-meetings`（转好的，带按句转写）、`GET …/{id}/audio`、`POST …/{id}/delivered {local_id}`、`PUT …/{id}/summary`；
  - 一次只转一场（后台队列，重启时把「转写中」放回队列）；没传完的 1 天、转好没人领的 7 天后删录音；
  - 录音、转写只中转：电脑领走后删；留下标题、状态、纪要。审计 `meeting.mobile_upload`、`meeting.transcribe_file`（只有秒数和模型），actor `mobile`。
- 电脑（`Core/Meetings/PhoneMeetings.cs` `PhoneMeetingImporter`）：通道长轮询看到 `meetings > 0`（以及每次开始长轮询时）去领；同时只领一次；
  下载断了整场不留、下次再领；本机已有同一 `PhoneId` 的只补回报；转写少于 20 字不交给 AI；整理失败照样存下（员工打开时照常开纪要任务）；
  员工在会议面板改纪要 / 标题时 `meeting.update` 回传手机（「恢复 AI 版本」回传后台整理的那份）。界面：历史里标「手机录音」，到了提示一句，
  面板在没有纪要任务时显示 `aiSummary`。
- 手机（`mobile/common/meeting.uts`、`common/recorder.uts`、`pages/meeting/`）：录音器全局只有一个，停止 / 出错回调统一分发（聊天语音输入也改用它）；
  录音状态放在模块里，离开页面不停；暂停 = 结束当前段，继续 = 新的一段；每段到点（`duration` 不被认时自己计时）自动接下一段；
  上传失败重试 3 次，录着不打断，结束时补传，传不上去可以「重试」或「放弃这场」；录音时保持屏幕常亮。

### 手机录音测试

- 服务端 `tests/test_mobile_meeting.py`：开关和模型、完整流程（分段拼接、转写参数、电脑领取、删录音、纪要回传、用量共用、审计不记内容）、
  分段校验和隔离（坏文件、缺段、格式不一致、别的手机 / 电脑、手机令牌冒充电脑）、额度共用与重试、上游失败重试、清理丢下的上传、
  文件转写的上游请求格式（假的百炼 HTTP：上传、提交参数、轮询、`results[]` 结果、按句排序、发言人）。
- 员工端 `PhoneMeetingTests`：领取存盘与转写稿、发言人、回报与回传、下载断了不留、已存的只回报、整理失败、太短不整理、面板列表与编辑回传、电脑录的不回传。
- 服务端 `test_rescanning_keeps_the_phone_and_its_meetings`（重扫沿用、旧令牌作废、换手机看得到、别的电脑不沿用）、
  `test_device_identity.py::test_merging_keeps_the_bound_phone_and_its_meetings`（合并设备后手机不掉、会还在、通道绑定跟过来）；
  员工端 `FeatureExportsSummaryAndNotesAsTxtOrWord`、`FeatureStoresAiSummaryFromTheSummaryTaskWithoutOverridingEdits`。
- **需要真机验证**：手机 App 没在 HBuilderX 编译、没上真机（录音器 `duration`、锁屏 / 切后台是否停录、`uni.setKeepScreenOn`、`uploadFile` 大文件）；
  百炼文件转写用假上游测的，配好 `asr_file` 后请实际录一场确认（尤其越南语要选支持的模型）。

## 以后

会后对整段录音跑带 diarization 的文件识别，回填更准的发言人；同传模型（gummy / livetranslate）直接出译文，省一次翻译调用。
