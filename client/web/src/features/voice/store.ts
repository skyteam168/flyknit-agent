/**
 * 语音对话第一期（docs/voice-chat.md）：界面这一半。
 *
 * 宿主（Core/Voice/VoiceFeature）只管「听一句」：开麦克风、实时转写、判断说完没有，推 voice.* 事件。
 * 这里管整段来回：听 → 把这句当普通消息发进当前对话 → AI 边生成边一句句念 → 念完接着听（半双工，念的时候麦克风关着）。
 * 对话内容和打字一样进对话记录；要确认的操作照旧点卡片（浮层收成小球，让出确认卡片，确认完再展开）。
 *
 * 第二期（都要 IT 在安全中心打开，默认关）：
 * - 唤醒词：宿主在本机离线认「你好小飞」，认到了推 voice.wake，这里打开浮层；
 * - 说话打断：AI 念的时候宿主听着麦克风（voice.monitor），员工一开口推 voice.bargein，这里停下不念、改听；
 *   这时 AI 还在答就用「打断」插话发出去（停掉这一轮，优先处理这句）；
 * - 语音确认：宿主说这张确认卡片能用嘴答（非高危、不是连接器 / 浏览器 / 桌面操作、没读到可疑内容），
 *   浮层念「要……，确认吗」然后听；只认很短的「确认 / 取消」，听不清就收起让员工点卡片。
 */
import { computed, reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { answerConfirm, convState, draftMode, ensureConversation, interject, mcpToolLabel, regenerate, registerFeature, send, state } from '../../store'
import type { HostEvent } from '../../types'
import { createSpeaker, stopReading, type SpeakerSource } from '../readaloud/store'
import { detectLang, toSpeakable, type SpeechLang } from '../readaloud/text'
import { lastBoundary } from './sentences'
import type { VoicePrefs } from './types'

export type VoicePhase = 'idle' | 'listening' | 'thinking' | 'speaking' | 'confirm'

/** 一轮回答最多念这么多字，剩下的请员工看对话（念太长听不住） */
export const SPOKEN_MAX = 600

export const voice = reactive({
  open: false,
  phase: 'idle' as VoicePhase,
  /** 当前这次聆听（宿主给的编号）；别的编号的事件不认 */
  turn: 0,
  /** 员工正在说的（临时识别结果） */
  partial: '',
  /** 员工上一句 */
  heard: '',
  /** AI 这一轮已经念出来的话 */
  reply: '',
  /** 麦克风响度 0~1（念的时候用模拟的起伏） */
  level: 0,
  /** 出错、没开放等：显示在浮层上 */
  error: '',
  /** 浮层收起（等员工点确认卡片，或员工自己点了收起） */
  collapsed: false,
  conversationId: null as string | null,
  /** IT 打开了语音对话、配了实时识别：输入框才显示入口 */
  available: false,
  /** 第二期的个人开关和 IT 允许情况；老宿主没有 */
  prefs: null as VoicePrefs | null,
  /** 刚打开、还在问宿主能不能用（浮层先出来，问完再开始听） */
  checking: false,
  /** 正在用嘴确认的那一步 */
  confirm: null as { requestId: string; callId: string; label: string; summary: string; tries: number } | null,
  /** 念回答用的是电脑自带的声音（没配朗读模型、这种语言没音色、语音服务出错）：浮层底下说明原因 */
  ttsLocal: null as SpeakerSource | null,
})

/** 问一次开没开（启动时、安全中心开关变了时）；老宿主、离线都当没开 */
export async function loadVoiceStatus() {
  const st = await bridge.voiceStatus().catch(() => null)
  voice.available = !!st && st.enabled && st.configured
  voice.prefs = st?.prefs ?? null
}

/** 改个人开关（浮层上的设置）；宿主存下来并马上按新开关开 / 关唤醒词 */
export async function setVoicePrefs(wake: boolean, bargeIn: boolean) {
  const prefs = await bridge.voicePrefs(wake, bargeIn).catch(() => null)
  if (prefs) voice.prefs = prefs
}

const speaker = createSpeaker((src) => {
  voice.ttsLocal = src.local ? src : null
})

function lang(): SpeechLang {
  const l = String(i18n.global.locale.value)
  return l.startsWith('vi') ? 'vi-VN' : l.startsWith('en') ? 'en-US' : 'zh-CN'
}

const t = (key: string, args?: Record<string, unknown>) => i18n.global.t(key, args ?? {})

// ---------- 打开 / 关闭 ----------

export async function openVoice() {
  if (voice.open) {
    voice.collapsed = false
    return
  }
  // 浮层先出来：问宿主、服务端可能要几秒，期间不能像没反应一样；用不了的原因也显示在浮层上（toast 一闪就没了）
  stopReading()
  speaker.reset()
  voice.ttsLocal = null
  voice.open = true
  voice.collapsed = false
  voice.phase = 'idle'
  voice.partial = ''
  voice.heard = ''
  voice.reply = ''
  voice.error = ''
  voice.confirm = null
  voice.checking = true
  let st: Awaited<ReturnType<typeof bridge.voiceStatus>> | null = null
  let failed = ''
  try {
    st = await bridge.voiceStatus()
  } catch (e) {
    failed = e instanceof Error ? e.message : String(e)
  }
  voice.checking = false
  if (!voice.open) return
  voice.available = !!st && st.enabled && st.configured
  voice.prefs = st?.prefs ?? null
  const problem = !st
    ? t('ui.voice.checkFailed', { reason: failed || t('ui.voice.offline') })
    : !st.enabled
      ? t('ui.voice.disabled')
      : !st.configured
        ? t('ui.voice.notConfigured')
        : !st.mic
          ? t('ui.voice.noMic')
          : st.leftSeconds <= 0
            ? t('ui.voice.quota')
            : ''
  if (problem) {
    voice.error = problem
    return
  }
  askedByVoice.clear()
  awaitingRun = false
  hold.on = false
  voice.conversationId = state.currentId
  // 先告诉宿主浮层开着（还没有对话也要说）：开着的时候唤醒词不听
  await bridge.voiceSession(voice.conversationId ?? '', true).catch(() => null)
  // 打开时对话正在跑（员工打字发的）：等它跑完再开始听
  if (voice.conversationId && convState(voice.conversationId).busy) {
    const s = convState(voice.conversationId)
    voice.phase = 'thinking'
    seenMessages = s.messages.length
    draftSpoken = s.draft?.content ?? ''
    spokenChars = 0
    overflowSaid = false
    return
  }
  // 先打个招呼、说清自己能干什么，再开始听（念的时候麦克风不收声；员工直接开口也能打断）
  await greet()
  // 念的时候被员工打断了（已经在听），或者浮层关了：不再重新开始听
  if (!voice.open || (voice.phase as VoicePhase) !== 'speaking') return
  await listen()
}

const GREETED_KEY = 'flyknit.voice.greeted'

/** 开场白：这台电脑第一次用语音对话时完整自我介绍，以后只简单问个好（每次都长篇介绍会烦） */
async function greet() {
  let first = true
  try {
    first = localStorage.getItem(GREETED_KEY) !== '1'
    localStorage.setItem(GREETED_KEY, '1')
  } catch {
    // 本机存储不可用：每次都当第一次
  }
  const h = new Date().getHours()
  const hello = t(h < 11 ? 'ui.voice.greet.morning' : h < 13 ? 'ui.voice.greet.noon' : h < 18 ? 'ui.voice.greet.afternoon' : 'ui.voice.greet.evening')
  const line = `${hello}${t(first ? 'ui.voice.greet.intro' : 'ui.voice.greet.again')}`
  voice.phase = 'speaking'
  voice.reply = line
  await sayLine(line)
}

export async function closeVoice() {
  if (!voice.open) return
  voice.open = false
  voice.phase = 'idle'
  voice.partial = ''
  voice.level = 0
  voice.confirm = null
  voice.checking = false
  awaitingRun = false
  stopSpeaking()
  await bridge.voiceCancel().catch(() => null)
  await bridge.voiceSession(voice.conversationId ?? '', false).catch(() => null)
  voice.conversationId = null
}

export function toggleVoice() {
  return voice.open ? closeVoice() : openVoice()
}

async function bind() {
  if (voice.conversationId) await bridge.voiceSession(voice.conversationId, true).catch(() => null)
}

// ---------- 听 ----------

export async function listen() {
  if (!voice.open) return
  if (voice.checking) return
  // 打开时检查没通过（没开放、没麦克风……）：点光球就重新检查一遍
  if (!voice.available) {
    voice.open = false
    return openVoice()
  }
  stopSpeaking()
  voice.phase = 'listening'
  voice.partial = ''
  voice.error = ''
  voice.level = 0
  const r = await bridge.voiceListen(lang()).catch((e: unknown) => ({ ok: false, turn: 0, kind: 'error', message: String(e) }))
  if (!voice.open) {
    if (r.ok) void bridge.voiceCancel().catch(() => null)
    return
  }
  if (!r.ok) {
    voice.phase = 'idle'
    voice.error = errorText(r.kind, r.message)
    return
  }
  voice.turn = r.turn
}

/** 员工点了「说完了」：不等静音，立刻收尾 */
export function commit() {
  if (voice.phase === 'listening') void bridge.voiceCommit().catch(() => null)
}

/** 点中间的星尘：听的时候 = 说完了；念的时候 = 别念了，我要说；停着的时候 = 开始听 */
export function tapOrb() {
  if (voice.phase === 'listening') return commit()
  if (voice.phase !== 'speaking' && voice.phase !== 'idle') return
  // AI 还在生成也能说：说完的这句用「打断」发出去（停掉这一轮，优先处理这句）
  void listen()
}

function errorText(kind: string, message: string) {
  switch (kind) {
    case 'disabled':
      return t('ui.voice.disabled')
    case 'not_configured':
      return t('ui.voice.notConfigured')
    case 'quota_exceeded':
      return t('ui.voice.quota')
    case 'no_mic':
      return t('ui.voice.noMic')
    case 'offline':
      return t('ui.voice.offline')
    default:
      return message || t('ui.voice.failed')
  }
}

// ---------- 说完一句：发进对话 ----------

async function submit(text: string, answer = '') {
  const body = text.trim()
  if (voice.confirm) return void answerByVoice(body)
  if (answer === 'end') return void closeVoice()
  if (!body) return void listen()
  voice.heard = body
  voice.partial = ''
  voice.reply = ''
  voice.phase = 'thinking'
  spokenChars = 0
  draftSpoken = ''
  seenMessages = -1
  overflowSaid = false
  handoff = false
  handedOff = false
  // 浮层打开后员工切到了别的对话：跟着切过去的那个对话说
  try {
    const id = await voiceConversation()
    if (voice.conversationId !== id) {
      if (voice.conversationId) await bridge.voiceSession(voice.conversationId, false).catch(() => null)
      voice.conversationId = id
    }
    // 先告诉宿主「这个对话在语音对话里」，宿主这一轮才给 AI 加口语回答的要求
    await bind()
    const s = convState(id)
    seenMessages = s.messages.length
    let ok: boolean
    if (s.busy) {
      // 员工打断了还在答的这一轮：停掉它、优先处理这句；旧的一轮结束时别当成「答完了」接着听
      awaitingRun = true
      ok = await interject(body, 'interrupt')
      if (!ok) awaitingRun = false
      else holdForRun()
    } else {
      // 「打开 ERP」「点保存」「往下翻」这类本机快捷命令：对话模式先转成办事（宿主这一轮不问模型直接给出调用，照样过确认）
      await quickToAgent(id, body)
      ok = await send(body, { noSplit: true })
    }
    if (!ok && voice.open) {
      voice.phase = 'idle'
      voice.error = t('ui.voice.notSent')
    }
  } catch (e) {
    voice.phase = 'idle'
    voice.error = e instanceof Error ? e.message : String(e)
  }
}

/**
 * 语音对话默认用「对话」模式（没有工具，不会有确认打断聊天）：新任务开成对话；
 * 已经在办的任务、选了专家 / 团队 / 长任务 / 计划 / 沙箱的、翻译，照原样。员工要动手做事时 AI 回记号，再转办事（handOff）。
 */
async function voiceConversation(): Promise<string> {
  const c = state.currentId ? state.conversations.find((x) => x.id === state.currentId) : null
  if (c) {
    const empty = c.messageCount === 0 && convState(c.id).messages.length === 0
    if (empty && c.mode === 'agent' && !c.expertId && !c.teamId && !c.longMode && !c.sandbox && !state.planMode[c.id]) {
      await bridge.setMode(c.id, 'chat')
      setLocalMode(c.id, 'chat')
    }
    return c.id
  }
  const plain = draftMode.mode === 'agent' && !draftMode.expertId && !draftMode.teamId && !draftMode.longMode && !draftMode.planMode && !draftMode.sandbox
  if (!plain) return ensureConversation()
  draftMode.mode = 'chat'
  try {
    return await ensureConversation()
  } finally {
    draftMode.mode = 'agent'
  }
}

/** 快捷命令要办事模式才能执行：是对话模式就先转过去（问不到宿主就照原样发，交给 AI 判断） */
async function quickToAgent(id: string, text: string) {
  const c = state.conversations.find((x) => x.id === id)
  if (!c || c.mode !== 'chat') return
  const r = await bridge.voiceQuick(text).catch(() => null)
  if (!r?.quick) return
  try {
    await bridge.setMode(id, 'agent')
    setLocalMode(id, 'agent')
    handedOff = true // 这句已经是办事了，不再走「回记号再转」
  } catch {
    // 转不过去就照原样发
  }
}

/** 等宿主时侧栏列表可能已经刷新成新的对象：按编号找当前列表里的那个改 */
function setLocalMode(id: string, mode: 'chat' | 'agent') {
  const c = state.conversations.find((x) => x.id === id)
  if (c) c.mode = mode
}

/** 对话模式里 AI 只回这一行：这件事要动手做（和宿主 VoiceFeature.HandoffMarker 一致） */
export const HANDOFF = /^\s*\[\[\s*TASK\s*\]\]/i
/** 回答开头可能还在半路的记号（「[」「[[TA」）：先别念 */
export function maybeHandoff(text: string) {
  const head = text.trimStart().slice(0, 8).toUpperCase().replace(/\s+/g, '')
  return head.length > 0 && ('[[TASK]]'.startsWith(head) || HANDOFF.test(text))
}

/** 这一轮 AI 回了记号；handedOff：这句已经转过一次（不再转第二次） */
let handoff = false
let handedOff = false

/** 把这个对话转成办事模式，重新答员工刚说的这句（办事模式的确认、安全闸门照旧） */
async function handOff(id: string): Promise<boolean> {
  handoff = false
  if (handedOff) return false
  handedOff = true
  const c = state.conversations.find((x) => x.id === id)
  if (!c || c.mode !== 'chat' || state.currentId !== id || convState(id).busy) return false
  try {
    await bridge.setMode(id, 'agent')
  } catch {
    return false
  }
  setLocalMode(id, 'agent')
  voice.reply = ''
  voice.phase = 'thinking'
  spokenChars = 0
  draftSpoken = ''
  // 先说一句，员工知道要开始动手了
  enqueue(t('ui.voice.handingOff'))
  const started = regenerate()
  // regenerate 先同步去掉记号那条回答、开始新的一轮：之后新出来的才是办事的回答
  seenMessages = convState(id).messages.length
  await started
  return true
}

// ---------- 边生成边念 ----------

let speaking = false
/** 这一轮已经交给播放器的字数 */
let spokenChars = 0
/** 当前这条回答（草稿）已经交出去念的原文前缀；草稿收成消息时只念这之后的 */
let draftSpoken = ''
/** 发出这句时对话里有几条消息；之后新出现的助手消息都是这一轮的回答 */
let seenMessages = -1
let overflowSaid = false

function queue(raw: string) {
  if (!voice.open || !raw.trim()) return
  // 语音对话里代码和表格直接跳过，不说「这里有一段代码」：员工要的是结论，细节在聊天窗口里
  const text = toSpeakable(raw, { code: '', table: '' })
  if (!text) return
  if (spokenChars >= SPOKEN_MAX) {
    if (!overflowSaid) {
      overflowSaid = true
      enqueue(t('ui.voice.seeChat'))
    }
    return
  }
  spokenChars += text.length
  enqueue(text)
}

function enqueue(text: string) {
  voice.reply = (voice.reply ? voice.reply + ' ' : '') + text
  speaking = true
  if (voice.phase === 'thinking') voice.phase = 'speaking'
  const g = generation
  pending++
  // 先告诉宿主要念什么：宿主拿它认回声，念的时候麦克风的声音不送去识别
  void bridge.voiceSpeech('say', text).catch(() => null)
  void speaker.say(text, detectLang(text, lang())).then(() => {
    if (g !== generation) return
    pending--
    if (pending === 0) {
      void bridge.voiceSpeech('quiet').catch(() => null)
      flushDrained()
    }
    maybeListenAgain()
  })
}

/** 排着没念完的句数；停掉时作废（被打断的那句不一定会回调） */
let pending = 0
let generation = 0

function stopSpeaking() {
  generation++
  pending = 0
  speaking = false
  hold.on = false
  speaker.stop()
  void bridge.voiceSpeech('quiet').catch(() => null)
  flushDrained()
}

/** 不在念队列里的一句（「要你点确认」、确认的问话）：也告诉宿主，念完说一声 */
async function sayLine(text: string) {
  void bridge.voiceSpeech('say', text).catch(() => null)
  await speaker.say(text, lang())
  if (pending === 0) void bridge.voiceSpeech('quiet').catch(() => null)
}

/** 打断发出去以后，等新的一轮开始（旧的一轮先结束）；等不来（宿主已经接着发完了之类）就照常往下走 */
let awaitingRun = false
let holdTimer = 0
function holdForRun() {
  clearTimeout(holdTimer)
  holdTimer = window.setTimeout(() => {
    if (!awaitingRun) return
    awaitingRun = false
    maybeListenAgain()
  }, 4000)
}

/** 念完了、AI 也答完了：接着听 */
function maybeListenAgain() {
  if (!voice.open || pending > 0 || voice.phase === 'listening' || awaitingRun || voice.confirm) return
  const id = voice.conversationId
  if (id && convState(id).busy) return
  speaking = false
  if (voice.phase === 'speaking' || voice.phase === 'thinking') void listen()
}

const run = computed(() => {
  const id = voice.conversationId
  if (!voice.open || !id) return null
  const s = convState(id)
  const waiting = !!s.batch || Object.values(s.tools).some((x) => x.state === 'waiting')
  const step = Object.values(s.tools).filter((x) => x.state === 'running').pop()
  // 只有一张普通确认卡片在等（不是合并确认、不是提问）：可能能用嘴答
  const cards = Object.values(s.tools).filter((x) => x.state === 'waiting')
  const single = !s.batch && cards.length === 1 && cards[0].confirm && !cards[0].confirm.bundle ? cards[0] : null
  const confirm = single?.confirm
    ? { requestId: single.confirm.requestId, callId: single.callId, label: friendlyTool(single.name), summary: single.summary }
    : null
  // 带上 phase：听的时候发生的变化（比如这时来了确认卡片）在听完以后还要再看一遍
  // 正在做的那一步只显示「执行命令」「读取文件」这样的名字：命令原文员工看不懂
  return { busy: s.busy, draft: s.draft?.content ?? '', count: s.messages.length, waiting, confirm, step: step ? friendlyTool(step.name) : '', phase: voice.phase }
})

/** 工具的通俗名字（和聊天里折叠的步骤一样）；没有的就说「正在处理」 */
function friendlyTool(name: string) {
  const key = `tool.names.${name}`
  return mcpToolLabel(name) ?? (i18n.global.te(key) ? t(key) : t('ui.voice.working'))
}

/** 正在做的那一步（浮层上显示一行） */
export const currentStep = computed(() => run.value?.step ?? '')

watch(run, (now, before) => {
  if (!now) return
  // 正在用嘴确认的那张卡片被点掉了（或者那一步不等了）：不用再听，接着等 AI
  if (voice.confirm && now.confirm?.requestId !== voice.confirm.requestId) {
    voice.confirm = null
    voice.reply = ''
    if (voice.phase === 'listening') cancelListening()
    stopSpeaking()
    voice.phase = now.waiting ? 'confirm' : 'thinking'
    voice.collapsed = now.waiting
  }
  if (awaitingRun && now.busy && !before?.busy) awaitingRun = false
  if (seenMessages < 0 || voice.phase === 'listening') return
  const id = voice.conversationId!
  const s = convState(id)
  // 新出来的助手消息：草稿收成了消息，把没念的后半段念掉
  // （草稿可能先清空、消息后到，所以按念过的原文前缀对，不按草稿在不在）
  if (now.count > seenMessages) {
    for (const m of s.messages.slice(seenMessages)) {
      if (m.role !== 'assistant') continue
      // 对话模式回了「要动手做」的记号：不念，这一轮结束时转办事
      if (m.content && HANDOFF.test(m.content)) {
        handoff = true
        draftSpoken = ''
        continue
      }
      if (m.content) queue(m.content.startsWith(draftSpoken) ? m.content.slice(draftSpoken.length) : draftSpoken ? '' : m.content)
      draftSpoken = ''
    }
    seenMessages = now.count
  }
  // 草稿里新完整的句子；草稿不是接着上次念的那条写的（新的一条回答）就从头算
  if (now.draft && !(draftSpoken === '' && maybeHandoff(now.draft))) {
    if (!now.draft.startsWith(draftSpoken)) draftSpoken = ''
    const end = lastBoundary(now.draft, draftSpoken.length)
    if (end > draftSpoken.length) {
      queue(now.draft.slice(draftSpoken.length, end))
      draftSpoken = now.draft.slice(0, end)
    }
  }
  // 要员工点确认（主助手或派出去的专家要确认、AI 用选项提问）：收起浮层让出确认卡片，点完再展开
  // 不在半句话中间掐断：这句念完再说「要你确认」
  if (now.waiting && voice.phase !== 'confirm' && !voice.confirm && !reaching) {
    reaching = true
    void reachConfirm(now.confirm)
  } else if (!now.waiting && voice.phase === 'confirm') {
    voice.phase = 'thinking'
    voice.collapsed = false
  }
  // 这一轮结束了
  if (before?.busy && !now.busy && !awaitingRun) {
    if (handoff && voice.open) {
      void handOff(id).then((ok) => {
        // 转不过去（员工切走了对话之类）：说一句让员工去办事模式说，别一声不响
        if (!ok) enqueue(t('ui.voice.handoffFailed'))
      })
      return
    }
    const notice = s.notice
    if (notice && notice.kind !== 'stopped' && !voice.reply) voice.error = t('ui.voice.runFailed')
    if (voice.phase === 'confirm') {
      voice.phase = 'thinking'
      voice.collapsed = false
    }
    if (!speaking && !voice.reply && voice.error) voice.phase = 'idle'
    else maybeListenAgain()
  }
})

// ---------- 用嘴确认 ----------

/** 问过宿主、或用嘴答过一次的确认（同一张卡片不再问第二遍） */
const askedByVoice = new Set<string>()

type ConfirmTarget = { requestId: string; callId: string; label: string; summary: string }

/** 正在走「念完 → 问确认」这一段（防止同一张卡片重复进来） */
let reaching = false
let drained: (() => void)[] = []

/** 手上排着的句子都念完（或被停掉）时 */
function speechDrained(): Promise<void> {
  if (pending === 0) return Promise.resolve()
  return new Promise((resolve) => drained.push(resolve))
}

function flushDrained() {
  const list = drained
  drained = []
  for (const f of list) f()
}

async function reachConfirm(c: ConfirmTarget | null) {
  try {
    await speechDrained()
    if (!voice.open || !run.value?.waiting || voice.confirm) return
    if (c && (await offerVoiceConfirm(c))) return
    stopSpeaking()
    voice.phase = 'confirm'
    // 说一句再收起，别一声不响就缩走
    const g = generation
    await sayLine(t('ui.voice.confirmOnScreen'))
    if (g === generation && voice.open && run.value?.waiting && !voice.confirm) voice.collapsed = true
  } finally {
    reaching = false
  }
}

/** 能用嘴答就开始问，返回 true；不能（IT 没开、高危、问过了）返回 false */
async function offerVoiceConfirm(c: ConfirmTarget): Promise<boolean> {
  if (!voice.prefs?.confirmAllowed || askedByVoice.has(c.requestId)) return false
  askedByVoice.add(c.requestId)
  // 能不能用嘴答由宿主按确认请求本身判断（高危、连接器、读到可疑内容等一律不行）
  const r = await bridge.voiceConfirmable(c.requestId).catch(() => null)
  if (!r?.voice || !voice.open || run.value?.confirm?.requestId !== c.requestId) return false
  voice.confirm = { ...c, tries: 0 }
  voice.collapsed = false
  // 只念通俗的名字（「写入文件」），命令原文念出来没人听得懂
  await askConfirm(t('ui.voice.confirmAsk', { action: c.label }))
  return true
}

/** 念一句问话，念完听员工答 */
async function askConfirm(question: string) {
  const c = voice.confirm
  if (!c) return
  stopSpeaking()
  voice.phase = 'confirm'
  voice.reply = question
  const g = generation
  await sayLine(question)
  if (g !== generation || voice.confirm?.requestId !== c.requestId || !voice.open) return
  await listen()
}

async function answerByVoice(text: string) {
  const c = voice.confirm
  if (!c) return
  voice.heard = text
  voice.partial = ''
  const r = await bridge.voiceConfirm(c.requestId, text).catch(() => null)
  if (voice.confirm?.requestId !== c.requestId) return
  if (r?.ok && (r.answer === 'yes' || r.answer === 'no')) {
    // 宿主已经交回去了，卡片跟着更新（tool.confirmResolved）
    voice.confirm = null
    voice.phase = 'thinking'
    voice.reply = ''
    return
  }
  if (r?.ok && r.answer === 'none' && c.tries < 1) {
    c.tries++
    await askConfirm(t('ui.voice.confirmAgain'))
    return
  }
  giveUpVoiceConfirm()
}

/** 听不清、超时、宿主说不能用嘴答：收起浮层，让员工点卡片 */
function giveUpVoiceConfirm() {
  if (!voice.confirm) return
  voice.confirm = null
  stopSpeaking()
  voice.phase = 'confirm'
  voice.collapsed = true
  voice.partial = ''
}

/** 浮层上的「确认 / 取消」：和点卡片一样 */
export function confirmByButton(allow: boolean) {
  const c = voice.confirm
  if (!c || !voice.conversationId) return
  if (voice.phase === 'listening') cancelListening()
  void answerConfirm(voice.conversationId, c.callId, allow ? 'allowOnce' : 'reject')
}

function cancelListening() {
  voice.turn = -1 // 被取消那一句后面的事件不认
  voice.partial = ''
  voice.level = 0
  void bridge.voiceCancel().catch(() => null)
}

// ---------- 说话打断：念的时候听员工有没有开口 ----------

let monitoring = false
/**
 * 疑似打断：宿主听到像有人开口，AI 先停在这里（暂停，不扔掉）；宿主识别出员工真在说话（voice.bargein.confirm）才算打断，
 * 识别出来是 AI 自己的回声、咳嗽（voice.bargein.false）就接着念（参照 LiveKit 的 resume_false_interruption）。
 */
const hold = reactive({ on: false })
watch(
  () => voice.open && voice.phase === 'speaking' && !voice.confirm && !hold.on && !!voice.prefs?.bargeIn && !!voice.prefs?.bargeInSupported,
  (on) => {
    if (on === monitoring) return
    monitoring = on
    void bridge.voiceMonitor(on, lang()).catch(() => null)
  },
)

/** 宿主听到像有人开口：先暂停，等宿主判断 */
function maybeBargedIn(turn: number) {
  monitoring = false // 宿主那边已经把监听换成了这一句
  hold.on = true
  speaker.pause()
  voice.turn = turn
}

/** 宿主确认员工真在说话：别念了，听这一句 */
function bargedIn() {
  hold.on = false
  stopSpeaking()
  voice.phase = 'listening'
  voice.partial = ''
  voice.error = ''
}

/** 误打断（回声、咳嗽）：从停下的地方接着念，接着听有没有人开口 */
function resumeSpeaking() {
  hold.on = false
  speaker.resume()
}

// 念的时候给星尘一点起伏（播放器拿不到真实音量）
let raf = 0
function animateSpeaking() {
  cancelAnimationFrame(raf)
  const tick = () => {
    if (voice.phase !== 'speaking') return
    const now = performance.now() / 1000
    voice.level = 0.25 + 0.2 * Math.abs(Math.sin(now * 5.3)) * (0.6 + 0.4 * Math.sin(now * 1.7))
    raf = requestAnimationFrame(tick)
  }
  raf = requestAnimationFrame(tick)
}
watch(
  () => voice.phase,
  (p) => {
    if (p === 'speaking') animateSpeaking()
    else if (p !== 'listening') voice.level = 0
  },
)

// 员工在对话里点了「停止」：别念了，接着听
watch(
  () => (voice.conversationId ? convState(voice.conversationId).stopping : false),
  (stopping) => {
    if (stopping && voice.open) stopSpeaking()
  },
)

registerFeature({
  id: 'voice',
  eventPrefix: 'voice.',
  onEvent(e: HostEvent) {
    const ev = e as unknown as { type: string; turn?: number; [k: string]: unknown }
    if (ev.type === 'voice.hotkey') {
      void toggleVoice()
      return
    }
    if (ev.type === 'voice.wake') {
      if (!voice.open) void openVoice()
      return
    }
    if (ev.type === 'voice.bargein') {
      if (voice.open && voice.phase === 'speaking') maybeBargedIn(Number(ev.turn ?? 0))
      else void bridge.voiceCancel().catch(() => null)
      return
    }
    if (!voice.open || ev.turn !== voice.turn) return
    switch (ev.type) {
      case 'voice.bargein.confirm':
        if (hold.on) bargedIn()
        break
      case 'voice.bargein.false':
        if (hold.on) resumeSpeaking()
        break
      case 'voice.echo':
        // 听到的是 AI 自己刚念的话：宿主已经丢掉了，接着听
        voice.partial = ''
        if (voice.confirm) return void listen()
        if (voice.conversationId && convState(voice.conversationId).busy) {
          voice.phase = 'thinking'
          break
        }
        void listen()
        break
      case 'voice.level':
        if (voice.phase === 'listening') voice.level = Number(ev.level ?? 0)
        break
      case 'voice.partial':
        voice.partial = String(ev.text ?? '')
        break
      case 'voice.utterance':
        void submit(String(ev.text ?? ''), String(ev.answer ?? ''))
        break
      case 'voice.timeout':
        if (voice.confirm) return giveUpVoiceConfirm()
        voice.phase = 'idle'
        voice.partial = ''
        voice.level = 0
        break
      case 'voice.error':
        if (voice.confirm) return giveUpVoiceConfirm()
        voice.phase = 'idle'
        voice.level = 0
        voice.error = errorText(String(ev.kind ?? ''), String(ev.message ?? ''))
        break
    }
  },
  onAppChanged() {
    void loadVoiceStatus()
  },
})

void loadVoiceStatus()
