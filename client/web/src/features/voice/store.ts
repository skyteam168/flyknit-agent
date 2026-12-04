/**
 * 语音对话第一期（docs/voice-chat.md）：界面这一半。
 *
 * 宿主（Core/Voice/VoiceFeature）只管「听一句」：开麦克风、实时转写、判断说完没有，推 voice.* 事件。
 * 这里管整段来回：听 → 把这句当普通消息发进当前对话 → AI 边生成边一句句念 → 念完接着听（半双工，念的时候麦克风关着）。
 * 对话内容和打字一样进对话记录；要确认的操作照旧点卡片（浮层收成小球，让出确认卡片，确认完再展开）。
 */
import { computed, reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { convState, ensureConversation, registerFeature, send, state, toast } from '../../store'
import type { HostEvent } from '../../types'
import { createSpeaker, stopReading } from '../readaloud/store'
import { detectLang, toSpeakable, type SpeechLang } from '../readaloud/text'
import { lastBoundary } from './sentences'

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
})

/** 问一次开没开（启动时、安全中心开关变了时）；老宿主、离线都当没开 */
export async function loadVoiceStatus() {
  const st = await bridge.voiceStatus().catch(() => null)
  voice.available = !!st && st.enabled && st.configured
}

const speaker = createSpeaker()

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
  const st = await bridge.voiceStatus().catch(() => null)
  voice.available = !!st && st.enabled && st.configured
  if (!st || !st.enabled) return toast(t('ui.voice.disabled'))
  if (!st.configured) return toast(t('ui.voice.notConfigured'))
  if (!st.mic) return toast(t('ui.voice.noMic'))
  if (st.leftSeconds <= 0) return toast(t('ui.voice.quota'))
  stopReading()
  speaker.reset()
  voice.open = true
  voice.collapsed = false
  voice.heard = ''
  voice.reply = ''
  voice.error = ''
  voice.conversationId = state.currentId
  // 打开时对话正在跑（员工打字发的）：等它跑完再开始听
  if (voice.conversationId && convState(voice.conversationId).busy) {
    const s = convState(voice.conversationId)
    voice.phase = 'thinking'
    seenMessages = s.messages.length
    draftSpoken = s.draft?.content ?? ''
    spokenChars = 0
    overflowSaid = false
    await bind()
    return
  }
  await listen()
}

export async function closeVoice() {
  if (!voice.open) return
  voice.open = false
  voice.phase = 'idle'
  voice.partial = ''
  voice.level = 0
  stopSpeaking()
  await bridge.voiceCancel().catch(() => null)
  if (voice.conversationId) await bridge.voiceSession(voice.conversationId, false).catch(() => null)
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
  // AI 还在生成：只是别念了，等它答完再听（半双工：这时发不出新的一句）
  if (voice.conversationId && convState(voice.conversationId).busy) {
    stopSpeaking()
    voice.phase = 'thinking'
    return
  }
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

async function submit(text: string) {
  const body = text.trim()
  if (!body) return void listen()
  voice.heard = body
  voice.partial = ''
  voice.reply = ''
  voice.phase = 'thinking'
  spokenChars = 0
  draftSpoken = ''
  seenMessages = -1
  overflowSaid = false
  // 浮层打开后员工切到了别的对话：跟着切过去的那个对话说
  try {
    const id = await ensureConversation()
    if (voice.conversationId !== id) {
      if (voice.conversationId) await bridge.voiceSession(voice.conversationId, false).catch(() => null)
      voice.conversationId = id
    }
    // 先告诉宿主「这个对话在语音对话里」，宿主这一轮才给 AI 加口语回答的要求
    await bind()
    seenMessages = convState(id).messages.length
    const ok = await send(body, { noSplit: true })
    if (!ok && voice.open) {
      voice.phase = 'idle'
      voice.error = t('ui.voice.notSent')
    }
  } catch (e) {
    voice.phase = 'idle'
    voice.error = e instanceof Error ? e.message : String(e)
  }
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
  const text = toSpeakable(raw, { code: t('ui.readAloud.code'), table: t('ui.readAloud.table') })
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
  void speaker.say(text, detectLang(text, lang())).then(() => {
    if (g !== generation) return
    pending--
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
  speaker.stop()
}

/** 念完了、AI 也答完了：接着听 */
function maybeListenAgain() {
  if (!voice.open || pending > 0 || voice.phase === 'listening') return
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
  return { busy: s.busy, draft: s.draft?.content ?? '', count: s.messages.length, waiting, step: step?.summary ?? '' }
})

/** 正在做的那一步（浮层上显示一行） */
export const currentStep = computed(() => run.value?.step ?? '')

watch(run, (now, before) => {
  if (!now || seenMessages < 0 || voice.phase === 'listening') return
  const id = voice.conversationId!
  const s = convState(id)
  // 新出来的助手消息：草稿收成了消息，把没念的后半段念掉
  // （草稿可能先清空、消息后到，所以按念过的原文前缀对，不按草稿在不在）
  if (now.count > seenMessages) {
    for (const m of s.messages.slice(seenMessages)) {
      if (m.role !== 'assistant') continue
      if (m.content) queue(m.content.startsWith(draftSpoken) ? m.content.slice(draftSpoken.length) : draftSpoken ? '' : m.content)
      draftSpoken = ''
    }
    seenMessages = now.count
  }
  // 草稿里新完整的句子；草稿不是接着上次念的那条写的（新的一条回答）就从头算
  if (now.draft) {
    if (!now.draft.startsWith(draftSpoken)) draftSpoken = ''
    const end = lastBoundary(now.draft, draftSpoken.length)
    if (end > draftSpoken.length) {
      queue(now.draft.slice(draftSpoken.length, end))
      draftSpoken = now.draft.slice(0, end)
    }
  }
  // 要员工点确认（主助手或派出去的专家要确认、AI 用选项提问）：收起浮层让出确认卡片，点完再展开
  if (now.waiting && voice.phase !== 'confirm') {
    voice.phase = 'confirm'
    voice.collapsed = true
    stopSpeaking()
  } else if (!now.waiting && voice.phase === 'confirm') {
    voice.phase = 'thinking'
    voice.collapsed = false
  }
  // 这一轮结束了
  if (before?.busy && !now.busy) {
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
    if (!voice.open || ev.turn !== voice.turn) return
    switch (ev.type) {
      case 'voice.level':
        if (voice.phase === 'listening') voice.level = Number(ev.level ?? 0)
        break
      case 'voice.partial':
        voice.partial = String(ev.text ?? '')
        break
      case 'voice.utterance':
        void submit(String(ev.text ?? ''))
        break
      case 'voice.timeout':
        voice.phase = 'idle'
        voice.partial = ''
        voice.level = 0
        break
      case 'voice.error':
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
