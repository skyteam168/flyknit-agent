# 语音对话（第一期）

员工按 `Ctrl+Alt+V`（或输入框上的「语音对话」按钮）打开全屏浮层，像打电话一样和 AI 一句一句说：
说完一句停一下就自动发出去，AI 边生成边一句句念出来，念完接着听。对话内容和打字一样写进当前对话。

第一期是**半双工**：AI 念的时候麦克风关着（不会把自己的声音听进去），点光球可以打断。
不做唤醒词、不做语音确认——要确认的操作照旧点卡片。

## 整体

```
浮层（web features/voice）                     宿主（Core/Voice/VoiceFeature）            服务端
  voice.listen ───────────────────────────▶  开麦克风 + 实时转写 ─PCM─▶  WS /api/v1/speech/realtime?purpose=voice
  ◀── voice.partial / level / utterance ──   UtteranceDetector 判断说完                 （asr_realtime 场景，voice_chat 开关）
  send(这句话) ──▶ 普通的一轮办事 / 对话（voice 运行扩展加「口语回答」要求）
  draft 流式 → 按句切 → readAloud 线上语音（tts 场景）/ 本机语音念 → 念完再 voice.listen
```

## 服务端

- 安全中心 `voice_chat`（默认关、锁定，按全厂 → 部门 → 单台）。和「录音纪要」各开各的。
- 识别走「实时语音识别」场景（`asr_realtime`），时长和录音纪要共用 `meeting_daily_minutes`（`usage` 里都记在 `asr_realtime`）。
- `GET /api/v1/speech/voice-status` → 和 `meeting-status` 同样的字段，只是看 `voice_chat` 开关。
- `WS /api/v1/speech/realtime?purpose=voice`：协议和录音纪要一样；开关看 `voice_chat`；审计 `voice.transcribe`。
- 朗读走已有的 `tts` 场景（`/api/v1/speech/synthesize`），没配时员工端用电脑自带语音。

## 员工端

- `Flyknit.Core/Voice/UtteranceDetector`：断句。主要看识别出的文字还变不变（车间底噪大，不能只看音量）：
  文字 0.8 秒没变且麦克风安静 → 说完；文字 1.5 秒没变 → 说完；8 秒一个字没有 → 收起；一句最长 60 秒。
- `Flyknit.Core/Voice/VoiceFeature`：桥接模块 + 运行扩展。
  - 方法：`voice.status`、`voice.listen {language}`、`voice.commit`、`voice.cancel`、`voice.session {conversationId, active}`；
  - 事件（都带 `turn`）：`voice.listening`、`voice.level`、`voice.partial`、`voice.utterance`、`voice.timeout`、`voice.error`；
  - 正在录音纪要时不开始（麦克风被占）；
  - 运行扩展 `voice`：只给浮层开着的那个对话、员工在场的那一轮加「口语、简短、不用表格代码」的提示词；**不加工具、不改权限、不改确认**。
- 宿主：`Ctrl+Alt+V` 全局热键（`voice.toggle`，可在设置里改）→ `voice.hotkey`。
- web `features/voice/`：
  - 状态机：听 → 想 → 说 → 听；要确认（主助手、专家的确认卡片、批量确认、AI 提问）时浮层收成右上角小球，确认完再展开；
  - 发送走普通 `send()`，所以敏感保护、额度、审计、确认全都照旧；
  - 边生成边念（`sentences.ts`）：在句末标点、换行处切，表格和代码块整体交出去（朗读里只说「这里有一张表格」）；
    一轮最多念 600 字，后面提示「请看对话」；
  - 星尘：520 个点的斐波那契球，颜色按状态渐变（听：蓝，想：紫、转快，说：青，等确认：琥珀），听时跟麦克风响度、说时跟模拟起伏。

## 安全

- 语音只是另一种输入：每句话转成文字后和打字发送走同一条路（`passBeforeSend` 敏感保护、命令闸门、确认、审计）。
- 高危操作仍然必须点；第一期没有任何「说确认就执行」。
- 麦克风只在「正在听」时打开；音频不落盘，只转发给服务端识别。

## 以后

- 第二期：唤醒词（本机关键词识别）、语音确认非高危操作、全双工打断（回声消除）。
