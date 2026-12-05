/**
 * 语音朗读（docs/read-aloud.md）。
 *
 * 第二期：IT 在后台「模型路由」给「朗读」配了模型（阿里百炼 qwen3-tts-flash 等）时，经服务端网关取音频，
 * 声音自然、不用每台电脑装语音包；一边播当前段，一边取下一段，段与段之间不卡顿。
 * 下面这些情况这一段改用这台电脑自带的语音（第一期的 speechSynthesis，不联网、不花额度）：
 *   - 没配朗读模型 / 老服务端；
 *   - 这种语言没配音色（比如 qwen3-tts-flash 不支持越南语）；
 *   - 这段里有受保护的信息（姓名、手机号、合约号……不发给语音服务）；
 *   - 语音服务忙、连不上、内容审核没过。
 *
 * 同一时间只念一条：念别的、切换对话、AI 开始新一轮时停掉。
 */
import { reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { current, state, toast } from '../../store'
import { i18n } from '../../i18n'
import { detectLang, splitSentences, toSpeakable, type SpeechLang } from './text'

export const readAloud = reactive<{ id: string | null; loading: boolean }>({ id: null, loading: false })

const localSupported = typeof window !== 'undefined' && 'speechSynthesis' in window
/** 线上朗读不依赖本机语音，所以按钮总是在；两样都没有时点了会提示 */
export const readAloudSupported = typeof window !== 'undefined'

let session = 0
let audio: HTMLAudioElement | null = null

/** 线上一段最多多少字（服务端单次上限 500，按句子切时留余量） */
const ONLINE_MAX = 280
/** 本机语音一段太长会念到一半停掉 */
const LOCAL_MAX = 180
/** 这些失败只影响这一段：改用本机语音念，后面的段照样试线上 */
const FALL_BACK = new Set(['protected', 'content_blocked', 'busy'])

function pickVoice(lang: SpeechLang): SpeechSynthesisVoice | null {
  const voices = window.speechSynthesis.getVoices()
  const base = lang.slice(0, 2).toLowerCase()
  const same = voices.filter((v) => v.lang.replace('_', '-').toLowerCase().startsWith(base))
  // 同语言里优先自然语音（Natural / Online），再优先本地的
  return same.find((v) => /natural|online/i.test(v.name)) ?? same.find((v) => v.localService) ?? same[0] ?? null
}

/** 语音列表是异步加载的：第一次调用时可能还是空的，等一下 */
function voicesReady(): Promise<void> {
  if (!localSupported || window.speechSynthesis.getVoices().length) return Promise.resolve()
  return new Promise((resolve) => {
    const done = () => {
      window.speechSynthesis.removeEventListener('voiceschanged', done)
      resolve()
    }
    window.speechSynthesis.addEventListener('voiceschanged', done)
    window.setTimeout(done, 1500)
  })
}

export function stopReading() {
  session++
  readAloud.id = null
  readAloud.loading = false
  if (localSupported) window.speechSynthesis.cancel()
  if (audio) {
    audio.pause()
    audio.removeAttribute('src')
    audio = null
  }
}

/** 用本机语音念一段；念完 resolve(true)，没有这种语言的语音 resolve(false) */
function speakLocal(text: string, lang: SpeechLang, mine: number): Promise<boolean> {
  if (!localSupported) return Promise.resolve(false)
  const voice = pickVoice(lang)
  if (!voice) return Promise.resolve(false)
  return new Promise((resolve, reject) => {
    const u = new SpeechSynthesisUtterance(text)
    u.voice = voice
    u.lang = voice.lang
    u.onend = () => resolve(true)
    u.onerror = (e) => {
      // 被 cancel 打断的不算出错
      if (mine === session && e.error !== 'interrupted' && e.error !== 'canceled') reject(new Error(e.error))
      else resolve(true)
    }
    window.speechSynthesis.speak(u)
  })
}

/** 播一段线上音频，播完 resolve */
function playAudio(mime: string, data: string, mine: number): Promise<void> {
  return new Promise((resolve, reject) => {
    if (mine !== session) return resolve()
    const el = new Audio(`data:${mime};base64,${data}`)
    audio = el
    el.onended = () => resolve()
    el.onerror = () => (mine === session ? reject(new Error('audio')) : resolve())
    el.play().catch((e) => (mine === session ? reject(e) : resolve()))
  })
}

type Fetched = { ok: true; mime: string; data: string } | { ok: false; kind: string; message: string }

async function fetchAudio(text: string, lang: SpeechLang): Promise<Fetched> {
  try {
    return await bridge.readAloudSynthesize(text, lang)
  } catch (e) {
    return { ok: false, kind: 'busy', message: e instanceof Error ? e.message : String(e) }
  }
}

export async function toggleReading(id: string, markdown: string) {
  if (readAloud.id === id) {
    stopReading()
    return
  }
  stopReading()
  const t = i18n.global.t
  const text = toSpeakable(markdown, { code: t('ui.readAloud.code'), table: t('ui.readAloud.table') })
  if (!text) return
  const lang = detectLang(text, (i18n.global.locale.value as SpeechLang) ?? 'zh-CN')
  const mine = ++session
  readAloud.id = id
  readAloud.loading = true

  const status = await bridge.readAloudStatus().catch(() => ({ enabled: false, languages: [] as string[] }))
  if (mine !== session) return
  let online = status.enabled && status.languages.includes(lang.slice(0, 2))
  if (!online) await voicesReady()
  if (mine !== session) return
  if (!online && !(localSupported && pickVoice(lang))) {
    stopReading()
    toast(t('ui.readAloud.noVoice', { lang: t(`ui.readAloud.lang.${lang}`) }))
    return
  }

  const chunks = splitSentences(text, online ? ONLINE_MAX : LOCAL_MAX)
  // 边播边取：播第 i 段时下一段已经在路上
  const pending = new Map<number, Promise<Fetched>>()
  const fetchAt = (i: number) => {
    if (i < chunks.length && !pending.has(i)) pending.set(i, fetchAudio(chunks[i], lang))
    return pending.get(i)!
  }

  try {
    for (let i = 0; i < chunks.length; i++) {
      if (mine !== session) return
      if (online) {
        const got = await fetchAt(i)
        fetchAt(i + 1)
        if (mine !== session) return
        readAloud.loading = false
        if (got.ok) {
          await playAudio(got.mime, got.data, mine)
          continue
        }
        if (!FALL_BACK.has(got.kind)) {
          // 没配、这种语言没音色、服务端出错：剩下的都用本机语音
          online = false
          if (got.kind !== 'not_configured' && got.kind !== 'unsupported_language') toast(t('ui.readAloud.onlineFailed'))
        }
      }
      readAloud.loading = false
      // 本机语音一段太长会断，线上切的段再按本机长度切一次
      for (const piece of splitSentences(chunks[i], LOCAL_MAX)) {
        if (mine !== session) return
        if (!(await speakLocal(piece, lang, mine))) {
          stopReading()
          toast(t('ui.readAloud.noVoice', { lang: t(`ui.readAloud.lang.${lang}`) }))
          return
        }
      }
    }
    if (mine === session) stopReading()
  } catch {
    if (mine === session) {
      stopReading()
      toast(t('ui.readAloud.failed'))
    }
  }
}

/**
 * 给语音对话（features/voice）用的播放器：一句一句排队念，用和朗读一样的线上语音 / 本机语音。
 * 和上面「朗读」各管各的：朗读在 AI 开始新一轮时会停，这个不受影响。
 */
export type SpeakerSource = { local: boolean; reason: 'notConfigured' | 'noVoice' | 'failed' | ''; message: string; lang: string }

export function createSpeaker(onSource?: (s: SpeakerSource) => void) {
  let mine = 0
  let el: HTMLAudioElement | null = null
  let online: boolean | null = null
  let tail: Promise<void> = Promise.resolve()
  /** 暂停着（语音对话里疑似被打断，等判断）：下一句也先别开始 */
  let paused = false
  let resumed: (() => void)[] = []

  const stopped = (n: number) => n !== mine
  const whilePaused = () => (paused ? new Promise<void>((r) => resumed.push(r)) : Promise.resolve())

  async function play(mime: string, data: string, n: number) {
    if (stopped(n)) return
    await whilePaused()
    if (stopped(n)) return
    await new Promise<void>((resolve) => {
      const a = new Audio(`data:${mime};base64,${data}`)
      el = a
      a.onended = () => resolve()
      a.onerror = () => resolve()
      a.play().catch(() => resolve())
    })
  }

  async function local(text: string, lang: SpeechLang, n: number) {
    if (!localSupported || stopped(n)) return
    await voicesReady()
    const voice = pickVoice(lang)
    if (!voice || stopped(n)) return
    for (const piece of splitSentences(text, LOCAL_MAX)) {
      if (stopped(n)) return
      await whilePaused()
      if (stopped(n)) return
      await new Promise<void>((resolve) => {
        const u = new SpeechSynthesisUtterance(piece)
        u.voice = voice
        u.lang = voice.lang
        u.onend = () => resolve()
        u.onerror = () => resolve()
        window.speechSynthesis.speak(u)
      })
    }
  }

  async function one(text: string, lang: SpeechLang, n: number) {
    if (online === null) {
      const status = await bridge.readAloudStatus().catch(() => ({ enabled: false, languages: [] as string[] }))
      online = status.enabled && status.languages.includes(lang.slice(0, 2))
      // 告诉语音对话这次用的是哪种声音、为什么（电脑自带的声音很生硬，员工得知道原因去找 IT）
      onSource?.({ local: !online, reason: online ? '' : status.enabled ? 'noVoice' : 'notConfigured', message: '', lang })
    }
    for (const chunk of splitSentences(text, ONLINE_MAX)) {
      if (stopped(n)) return
      if (online) {
        const got = await fetchAudio(chunk, lang)
        if (stopped(n)) return
        if (got.ok) {
          await play(got.mime, got.data, n)
          continue
        }
        if (!FALL_BACK.has(got.kind)) {
          online = false
          onSource?.({
            local: true,
            reason: got.kind === 'not_configured' ? 'notConfigured' : got.kind === 'unsupported_language' ? 'noVoice' : 'failed',
            message: got.message ?? '',
            lang,
          })
        }
      }
      await local(chunk, lang, n)
    }
  }

  return {
    /** 排到队尾；返回这一句念完（或被停掉）时 resolve */
    say(text: string, lang: SpeechLang): Promise<void> {
      const n = mine
      tail = tail.then(() => (stopped(n) ? undefined : one(text, lang, n))).catch(() => undefined)
      return tail
    },
    /** 先停在这里（不扔掉）：resume 从停下的地方接着念 */
    pause() {
      if (paused) return
      paused = true
      el?.pause()
      if (localSupported) window.speechSynthesis.pause()
    },
    resume() {
      if (!paused) return
      paused = false
      if (el && !el.ended) void el.play().catch(() => null)
      if (localSupported) window.speechSynthesis.resume()
      const list = resumed
      resumed = []
      for (const f of list) f()
    },
    /** 停掉正在念的和排着的 */
    stop() {
      mine++
      tail = Promise.resolve()
      paused = false
      const waiting = resumed
      resumed = []
      for (const f of waiting) f()
      if (localSupported) window.speechSynthesis.cancel()
      if (el) {
        el.pause()
        el.removeAttribute('src')
        el = null
      }
    },
    /** 下次念之前重新问一次有没有线上语音（换了语言时） */
    reset() {
      online = null
    },
  }
}

// 切换对话、AI 开始新一轮：停掉
watch(() => state.currentId, () => readAloud.id && stopReading())
watch(
  () => (current.value ? state.byId[current.value.id]?.busy : false),
  (busy) => busy && readAloud.id && stopReading(),
)
