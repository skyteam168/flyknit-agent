# 语音对话

员工按 `Ctrl+Alt+V`（或输入框上的「语音对话」按钮）打开全屏浮层，像打电话一样和 AI 一句一句说：
说完一句停一下就自动发出去，AI 边生成边一句句念出来，念完接着听。对话内容和打字一样写进当前对话。

第一期是**半双工**：AI 念的时候麦克风关着（不会把自己的声音听进去），点光球可以打断；要确认的操作照旧点卡片。
第二期加了唤醒词、说话打断、语音确认非高危操作，见文末「第二期」。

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
    它在「对话」模式也出场（`IRunExtension.InChat`）：对话模式的一轮只收扩展的提示词和本轮参考资料，工具、模型、权限、上限都不要（不变量 4）。
- 宿主：`Ctrl+Alt+V` 全局热键（`voice.toggle`，可在设置里改）→ `voice.hotkey`。
- web `features/voice/`：
  - **默认对话模式**：语音浮层开出来的新任务是「对话」（没有工具，聊天时不会有确认打断）；已经在办的任务、
    选了专家 / 团队 / 长任务 / 计划 / 沙箱的、翻译，照原样。对话模式的提示词多一条：员工要动手做事时整个回答只写 `[[TASK]]`。
    界面看到这个记号不念、聊天里也不显示，这一轮结束后把**同一个对话**转成办事（`conversation.setMode`），说一句「好，我来动手办」，
    再重新答员工这句（`chat.regenerate`，记号那条回答被换掉）。每句话最多转一次；转不过去（员工切走了对话之类）就请员工切到办事再说。
    转成办事以后确认、命令闸门、审计全照旧：对话模式只是没有工具，不是绕开确认；
  - 状态机：听 → 想 → 说 → 听；要确认（主助手、专家的确认卡片、批量确认、AI 提问）时浮层收成右上角小球，确认完再展开；
  - 发送走普通 `send()`，所以敏感保护、额度、审计、确认全都照旧；
  - 边生成边念（`sentences.ts`）：在句末标点、换行处切，表格和代码块整体交出去（朗读里只说「这里有一张表格」）；
    一轮最多念 600 字，后面提示「请看对话」；
  - 星尘：520 个点的斐波那契球，颜色按状态渐变（听：蓝，想：紫、转快，说：青，等确认：琥珀），听时跟麦克风响度、说时跟模拟起伏。

## 安全

- 语音只是另一种输入：每句话转成文字后和打字发送走同一条路（`passBeforeSend` 敏感保护、命令闸门、确认、审计）。
- 高危操作仍然必须点；能用嘴确认的只有第二期列出的轻操作，而且只算「允许这一次」，每次记审计，判断在宿主做（界面说了不算）。
- 麦克风只在浮层开着时打开：「正在听」时转发给服务端识别；AI 念的时候（说话打断）只在本机算音量；唤醒词用本机离线识别。音频都不落盘。

## 第二期

三样都在 `voice_chat` 打开的前提下才有；唤醒词、语音确认各有一个安全中心开关（默认关、锁定），说话打断没有单独的开关（员工自己可以关）。

### 唤醒词（`voice_wake_word`）

- 员工在浮层齿轮里打开「喊名字唤醒」（存在本机设置 `VoiceWake`，默认关）。
- 宿主 `Services/Audio/WindowsWakeWordSpotter`：Windows 自带的离线语音识别（`Windows.Media.SpeechRecognition`，列表约束），
  只认 `WakePhrases` 里的几个词（中文「你好小飞 / 小飞小飞 / 嘿小飞」，英文「Hey / Hi / Hello Flyknit」；越南语没有离线识别，用英文），
  只要中、高把握的结果。**声音不离开电脑、不经过服务端、不花转写时长**。
- 什么时候听由 `VoiceFeature.ReconcileWakeAsync` 决定（宿主每 3 秒、改开关、浮层开关、一句听完时都对一下）：
  IT 允许 + 员工打开 + 浮层没开（`voice.session active` 即使还没有对话）+ 没在听 / 打断监听 + 没在录音纪要。
- 认到了：推 `voice.wake {phrase}`，宿主把主窗口叫出来，界面打开浮层；3 秒内重复的不算。
- 用不了（没装语音识别、系统隐私设置不让桌面程序用麦克风）：原因放在 `prefs.wakeProblem` 显示给员工，**不反复重试**；员工关了再开才重试。

### 说话打断

- 员工在齿轮里的「说话就能打断」（`VoiceBargeIn`，默认开）；要能录到扬声器的声音（系统环回）才支持。
- AI 念的时候界面调 `voice.monitor {on:true}`：宿主同时开麦克风和环回，只在本机算音量，**不上传**；
  `BargeInDetector` 做双讲检测：拿最近 600ms 扬声器最响的一下乘回声耦合系数当「预计回声」（窗口要盖住两句之间房间里的余音），
  麦克风明显更响（3 倍）、且最近 600ms 里有 400ms 像人声才算开口；耦合系数从 1 开始，快降慢升。
  刚开始念的 400ms 不判断；**一直没录到扬声器的声音**（AI 的声音从录不到的设备放出来）就不打断，分不出回声时宁可不打断。
- 兜底：打断后听到的这句如果大部分字都在 AI 刚念的话里（`isEcho`，相邻两字七成对得上），当成回声丢掉，
  这次语音对话不再用说话打断（点光球照样能打断）。
- 念的时候代码块、表格直接跳过（不说「这里有一段代码」）；浮层上正在做的那一步只显示工具的通俗名字（「执行命令」），
  不显示命令原文；要确认时等这句念完，能用嘴答的念「接下来要执行命令，确认吗」，不能的说一句「这一步需要你在屏幕上点一下确认」再收起。
- 开口了：宿主推 `voice.bargein {turn}`，**直接用开着的麦克风开始新的一句**，并把最近 800ms 的声音先送去识别（开头那个字不丢），
  这时才开始经服务端转写。界面停止朗读、进入「正在听」；这句说完时 AI 还在答，就用 `interject(…, 'interrupt')` 发出去
  （停掉这一轮、优先处理这句），旧的一轮结束时不当成「答完了」。
- 不做完整的回声消除：只判断「有没有人开口」，开口之后 AI 已经停了念，识别的是干净的人声。

### 语音确认（`voice_confirm`）

- 只对**一张普通确认卡片**（不是合并确认、不是派遣时的一次授权、不是 AI 提问）尝试。界面先问 `voice.confirmable {requestId}`，
  宿主按确认请求本身判断（`VoiceConfirmRules.Eligible`），全部满足才行：
  - 需要确认（不是禁止），副作用是只读或普通写入（`Read` / `Write`）；**删除、覆盖、改系统、认不出的命令（Destructive / Unknown）一律不行**；
  - 不是 `AlwaysAsk`（IT 规定必须确认的、读到疑似注入之后的）；
  - 不是连接器（`mcp__`）、网页（`browser_`）、操作其他程序（`desktop_`）；
  - 属于正在语音对话的那个对话。
- 能用嘴答：浮层不收起，念「要执行：……。确认吗？」然后听；员工的话交给 `voice.confirm {requestId, text}`，
  宿主用 `VoiceIntent.Parse` **整句精确匹配**很短的词（「确认 / 好的 / 可以」「取消 / 不要 / 算了」，三种语言），
  「不确认」「确认一下删哪个」都认不出。认出来只能是**允许这一次**或拒绝（不能「以后自动」「本任务内不再询问」），
  经 `WebBridge.ResolveConfirm` 交回（卡片跟着更新），记审计 `voice.confirm`（工具、摘要、听到的原话、结果）。
- 没认出来再问一次，还不行、超时、出错：收起浮层，让员工点卡片。浮层上也有「确认 / 取消」按钮（等同点卡片的允许一次 / 拒绝）。
- 不在确认时，整句是「结束 / 再见 / 退出」之类：关掉浮层（`voice.utterance` 带 `answer`）。

### 新增的桥接

- 方法：`voice.prefs {wake, bargeIn}`、`voice.confirmable {requestId}`、`voice.confirm {requestId, text}`、`voice.monitor {on, language}`；
  `voice.status` 多了 `prefs`（`wake`、`bargeIn`、`wakeAllowed`、`wakePhrase`、`wakeProblem`、`bargeInSupported`、`confirmAllowed`）。
- 事件：`voice.wake {phrase}`、`voice.bargein {turn}`；`voice.utterance` 多了 `answer`（`yes` / `no` / `end` / 空）。
- 开发预览：`?voicewake`、`?voiceconfirm`、`?bargein`、`?wakeproblem`。
