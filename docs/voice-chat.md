# 语音对话

员工按 `Ctrl+Alt+V`（或输入框上的「语音对话」按钮）打开全屏浮层，像打电话一样和 AI 一句一句说：
说完一句停一下就自动发出去，AI 边生成边一句句念出来，念完接着听。对话内容和打字一样写进当前对话。

第一期是**半双工**：AI 念的时候麦克风关着（不会把自己的声音听进去），点光球可以打断；要确认的操作照旧点卡片。
AI 自己的声音怎么不被当成员工的话，见「回声与打断」。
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
  - 正在录音纪要（录着或暂停着，`MeetingFeature.Recording` = `Active`）时不开始（麦克风被占）；录完的那场还留在面板上，不算占着；
  - 运行扩展 `voice`：只给浮层开着的那个对话、员工在场的那一轮加「口语、简短、不用表格代码」的提示词；**不加工具、不改权限、不改确认**。
    它在「对话」模式也出场（`IRunExtension.InChat`）：对话模式的一轮只收扩展的提示词和本轮参考资料，工具、模型、权限、上限都不要（不变量 4）。
- 宿主：`Ctrl+Alt+V` 全局热键（`voice.toggle`，可在设置里改）→ `voice.hotkey`。
- web `features/voice/`：
  - **开场白**：浮层打开、能用以后先念一句再开始听（`greet()`，按时间说早上好 / 下午好……）：这台电脑第一次用（`localStorage` 的 `flyknit.voice.greeted`）完整自我介绍（能聊天、能办事、重要操作前会先问），以后只说「我是小飞，有什么可以帮你的？」。本地念，不发给 AI、不写进对话、不花额度；念的时候照样能开口打断；打开时对话正在跑就不念；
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
- 麦克风只在浮层开着时打开：「正在听」时转发给服务端识别；AI 念的时候（说话打断）只在本机算音量，判断成疑似开口后才把这一句送去识别；回声消除在本机做；唤醒词用本机离线识别。音频都不落盘。

## 第二期

三样都在 `voice_chat` 打开的前提下才有；唤醒词、语音确认各有一个安全中心开关（默认关、锁定），说话打断没有单独的开关（员工自己可以关）。

### 唤醒词（`voice_wake_word`）

- 员工在浮层齿轮里打开「喊名字唤醒」（存在本机设置 `VoiceWake`，默认关）。
- 宿主 `Services/Audio/WindowsWakeWordSpotter`：Windows 自带的离线语音识别（`Windows.Media.SpeechRecognition`，列表约束），
  只认 `WakePhrases` 里的几个词（中文「你好小飞 / 小飞小飞 / 嘿小飞」，英文「Hey / Hi / Hello Flyknit」；越南语没有离线识别，用英文），
  只要中、高把握的结果。**声音不离开电脑、不经过服务端、不花转写时长**。
- Mac 版同名类在 `Flyknit.Mac/Mac/Services/Audio/MacWakeWordSpotter.cs`：系统语音识别（Speech 框架）强制本机识别，
  自由文字交给 `WakePhrases.Match` 比对；这台 Mac 没有中文 / 英文离线识别就报用不了（见 docs/macos.md）。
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
- 念的时候代码块、表格直接跳过（不说「这里有一段代码」）；浮层上正在做的那一步只显示工具的通俗名字（「执行命令」），
  不显示命令原文；要确认时等这句念完，能用嘴答的念「接下来要执行命令，确认吗」，不能的说一句「这一步需要你在屏幕上点一下确认」再收起。
- 浮层**不显示字幕**（员工说的、AI 念的都不上屏，只写进对话）：光球下面是一排声波（`VoiceOverlay.vue` 的 `drawWave`），和光球用同一个音量；
  听 / 念时跟着起伏，思考时轻轻呼吸，空闲和等确认时收成一排小点。仍然显示文字的只有：确认卡片、出错原因、正在做的那一步、朗读没用线上语音的原因。
- 疑似开口：宿主推 `voice.bargein {turn, candidate:true}`，**直接用开着的麦克风开始新的一句**，并把最近 800ms 的声音先送去识别（开头那个字不丢），
  这时才开始经服务端转写。界面**先暂停**朗读（不清掉没念的句子），等宿主判断（见下面「回声与打断」）：
  - `voice.bargein.confirm`：真有人说话，停止朗读、进入「正在听」；这句说完时 AI 还在答，就用 `interject(…, 'interrupt')` 发出去
    （停掉这一轮、优先处理这句），旧的一轮结束时不当成「答完了」；
  - `voice.bargein.false`：误打断（回声、咳嗽、关门），接着念，重新开始监听。

### 回声与打断（语音控制层）

外放时 AI 自己的声音会被麦克风录进去。以前只靠音量判断开口，回声够响就会把 AI 打断，再把 AI 自己的话识别出来当成新的一句发出去，
于是 AI 反复「思考」自己说过的话。现在在麦克风和识别之间加了一层（`Flyknit.Core/Voice/VoiceGate.cs`），
**AI 念的时候麦克风的声音不直接送去识别、更不直接发给 AI**。参照的做法：

- LiveKit Agents：`min_interruption_words`（够几个词才算打断）、`false_interruption_timeout` + `resume_false_interruption`
  （疑似打断先暂停，约 2 秒没识别出话就接着念）；
- Pipecat：用户静音策略（机器人说话时不处理用户输入）、按词数确认打断；
- 浏览器 / WebRTC 的回声消除（`echoCancellation`）、Windows 语音采集 DSP 的回声消除。

具体：

1. **回声消除（能用就用）**：语音对话的麦克风先用 Windows 自带的语音采集 DSP（`Services/Audio/AecMicAudioSource`，
   Voice Capture DSP 的 source mode：DSP 自己采麦克风和默认扬声器，减掉扬声器里的声音），16kHz 单声道。
   第一次用时试一下，打不开（驱动不支持、属性不认）就记下来，以后直接用普通麦克风（`MicAudioSource`），不影响别的功能。
   扬声器以外的设备（蓝牙耳机等）放出来的声音这一层减不掉，靠下面几层。
   Mac 上用系统自带的语音处理单元（`Mac/Services/Audio/MacVoiceProcessing.cs`，AudioUnit VoiceProcessingIO），用法和退回规则一样，见 docs/macos.md。
2. **AI 念的时候不收声**：界面每交给播放器一句就调 `voice.speech {state:'say', text}`，全部念完 / 被停掉调 `voice.speech {state:'quiet'}`。
   宿主记下 AI 念过的字（最多 1200 字）。AI 在念、以及念完后 400ms（`TailMuteMs`，声卡延迟和房间余音）里，
   普通的一句（`voice.listen`）的麦克风声音**直接丢掉**，不送去识别。只有说话打断那条路会在 AI 念的时候送声音。
3. **回声的尾巴**：念完 5 秒内（`EchoWindowMs`）听完的一句，如果几乎所有字都能在 AI 刚念的话里找到出处
   （`EchoText.NovelChars`：一个字和前一个或后一个字组成的两字片段在原文里出现过就有出处，允许识别错一两个同音字；
   「找不到出处」的字不超过五分之一），推 `voice.echo`，**不发给 AI、不显示**，界面接着听。少于 4 个字的不判（「好的」「对」照常发）。
4. **疑似打断要确认**：打断那一句的识别结果，除去能在 AI 刚念的话里找到出处的字，还剩**中文 2 个字 / 越南语、英语 4 个字母**以上才算真打断
   （`JudgeInterruption` → `voice.bargein.confirm`，之后才显示识别中的字）；
   2 秒（`FalseInterruptionMs`）还不够、或者这句已经说完了还不够，就是误打断（`voice.bargein.false`），界面接着念。
5. 新开一次语音对话（浮层从关到开）清掉记的字；关掉浮层算念完。

界面（`features/readaloud/store.ts` 的 `pause` / `resume`）：HTMLAudio 和本机朗读都能暂停 / 继续，暂停时后面的句子等着不播。

开发预览：`?bargein`（疑似 → 400ms 后确认 → 说「等一下……」）、`?bargefalse`（疑似 → 2 秒后误打断，接着念）。

没验证过的：Windows 上真机的回声消除效果、不同声卡和蓝牙耳机；参数（400ms / 5 秒 / 2 秒 / 2 个字）按 LiveKit 默认值和测试定的，真机用下来再调。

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
- 方法：`voice.speech {state: 'say'|'quiet', text}`（界面告诉宿主 AI 在念什么、念完了没有）。
- 事件：`voice.wake {phrase}`、`voice.bargein {turn, candidate}`、`voice.bargein.confirm {turn}`、`voice.bargein.false {turn}`、`voice.echo {turn}`；`voice.utterance` 多了 `answer`（`yes` / `no` / `end` / 空）。
- 开发预览：`?voicewake`、`?voiceconfirm`、`?bargein`、`?bargefalse`、`?wakeproblem`。

## 第三期：一句话办（Skydive 对标第 3 期）

语音对话开着、AI 在操作别的程序时（主窗口被盖住），员工靠悬浮球看状态、靠说话指挥，动鼠标就收回控制。
没有新的安全中心开关：快捷命令只在 `voice_chat` 开着、语音对话的那个办事对话里出现，点击 / 翻页还要「电脑操作」开着；接管只会让任务停下。

### 本机快捷命令（不问模型）

- `Flyknit.Core/Voice/VoiceQuickCommands.cs`：`QuickCommands.Parse` 认很短的一句（规整后不超过 24 个字），三种：
  打开程序（「打开 ERP」「mở Excel」「open Outlook」→ `open_app`）、点按钮（「点保存」「bấm Lưu」「click Save」→ `desktop_click`）、
  翻页（「往下翻」「cuộn xuống」「scroll up」→ `desktop_scroll`）。带「然后 / 再 / 和 / rồi / and」的、长句、普通的话一律不认，交给模型。
- 点按钮：在上一次读到的窗口里找名字**正好相同**（规整后）、能点、不是密码框的控件，而且只能有一个；找不到 / 有好几个 / 还没读过窗口就交给模型（它会读窗口、看图）。
- 运行扩展 `VoiceQuickCommandExtension`：只在正在语音对话的那个办事对话、员工刚说的这一句、员工在场（不是定时任务）时出场，
  认出来就给这一轮的网关包一层（`RunContribution.WrapGateway`，docs/extension-architecture.md）：
  - 第一次问模型时直接回这个工具调用（这一轮的工具表里没有这个工具，比如没开电脑操作，就照常问模型）；
  - 调用照样过办事循环的全部闸门：禁止规则、分级、权限、程序白名单、确认（「点保存」照样弹确认）、审计；
  - 工具做成了（工具结果 `ChatMessage.Failed = false`，办事循环记的，不发给模型）回一句固定的话（「好了，点了「保存」。」）结束；
    没做成（拦下、员工拒绝、出错）就从那以后全部照常问模型，它看得到结果，接着办或说明原因。
- 语音对话默认是「对话」模式：界面发之前先问宿主 `voice.quick {text}`（只是提示），是快捷命令就先把对话转成办事再发，不走「回记号再转」；
  这一轮开始时宿主自己再认一遍，界面说了不算。

### 员工一动鼠标就停

见 docs/computer-use.md 第 3 节第 7 条：AI 真动过手以后，员工动鼠标（或按 Esc）立刻停下这个任务；指给员工看时不算。

### 悬浮球状态

- 「在听」：`VoiceFeature.Listening` / `ListeningChanged`（开始听一句、听完），悬浮球亮蓝色、一呼一吸，提示「在听，你说吧」；
- 「在做」：原来的青色转圈；「等你确认」：原来的琥珀色小点，优先于「在听」。Windows `FloatingBall.SetState(busy, waiting, listening)`、Mac `MacFloatingBall.SetState(…, listening)`。

### 还没做

- 实时模型：画面有变化时每秒 1～2 张发给实时模型、边看边说（要服务端新场景、实时视觉模型），留到下一轮；现在还是「说一句 → 办事循环 → 读窗口 / 看图」。
- 没验证过的：真机上鼠标钩子的灵敏度（80 像素 / 600ms 按经验定的）、各种鼠标驱动有没有不带模拟标记的移动。
