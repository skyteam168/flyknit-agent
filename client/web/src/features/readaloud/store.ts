/**
 * 语音朗读（第一期）：用浏览器内核自带的 speechSynthesis，调这台电脑 Windows 里装的语音。
 * 不联网、不花额度、不经过服务端；声音取决于系统装了哪些语音（越南语要装 Windows 越南语语言包）。
 * 第二期如果 IT 在后台配了 tts 场景，再改成经服务端网关取音频，这里留着当回退。
 *
 * 同一时间只念一条：念别的、切换对话、AI 开始新一轮时停掉。
 */
import { reactive, watch } from 'vue'
import { current, state, toast } from '../../store'
import { i18n } from '../../i18n'
import { detectLang, splitSentences, toSpeakable, type SpeechLang } from './text'

export const readAloud = reactive<{ id: string | null }>({ id: null })

export const readAloudSupported = typeof window !== 'undefined' && 'speechSynthesis' in window

let session = 0

function pickVoice(lang: SpeechLang): SpeechSynthesisVoice | null {
  const voices = window.speechSynthesis.getVoices()
  const base = lang.slice(0, 2).toLowerCase()
  const same = voices.filter((v) => v.lang.replace('_', '-').toLowerCase().startsWith(base))
  // 同语言里优先自然语音（Natural / Online），再优先本地的
  return same.find((v) => /natural|online/i.test(v.name)) ?? same.find((v) => v.localService) ?? same[0] ?? null
}

/** 语音列表是异步加载的：第一次调用时可能还是空的，等一下 */
function voicesReady(): Promise<void> {
  if (window.speechSynthesis.getVoices().length) return Promise.resolve()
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
  if (readAloudSupported) window.speechSynthesis.cancel()
}

export async function toggleReading(id: string, markdown: string) {
  if (!readAloudSupported) return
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
  await voicesReady()
  if (mine !== session) return
  const voice = pickVoice(lang)
  if (!voice) {
    readAloud.id = null
    toast(t('ui.readAloud.noVoice', { lang: t(`ui.readAloud.lang.${lang}`) }))
    return
  }
  const chunks = splitSentences(text)
  let i = 0
  const next = () => {
    if (mine !== session) return
    if (i >= chunks.length) {
      readAloud.id = null
      return
    }
    const u = new SpeechSynthesisUtterance(chunks[i++])
    u.voice = voice
    u.lang = voice.lang
    u.onend = next
    u.onerror = (e) => {
      // 被 cancel 打断的不算出错
      if (mine === session && e.error !== 'interrupted' && e.error !== 'canceled') {
        readAloud.id = null
        toast(t('ui.readAloud.failed'))
      }
    }
    window.speechSynthesis.speak(u)
  }
  next()
}

// 切换对话、AI 开始新一轮：停掉
watch(() => state.currentId, () => readAloud.id && stopReading())
watch(
  () => (current.value ? state.byId[current.value.id]?.busy : false),
  (busy) => busy && readAloud.id && stopReading(),
)
