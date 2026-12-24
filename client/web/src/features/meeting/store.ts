/**
 * 录音纪要（docs/meeting-minutes.md）：界面这一半。
 * 录音、转写、存文件都在宿主（Core/Meetings）；这里管页面状态、宿主推来的 meeting.* 事件，
 * 以及结束后自动开一个「整理纪要」的任务：对话模式，转写稿作为「粘贴的文本」附件整段交给 AI。
 */
import { reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { convState, newConversation, openConversation, registerFeature, send, startConversationInBackground, state, toast } from '../../store'
import type { HostEvent } from '../../types'
import type { MeetingDetail, MeetingSegment, MeetingState, MeetingSummary } from './types'
import { registerPage } from '../../pages'

/** 转写字数太少就不交给 AI（千问那种「录音信息不足」：省一次调用，直接告诉员工） */
export const MIN_CHARS = 20

/** 纪要模板（和宿主 Core/Meetings/MeetingTemplates.cs 一致） */
export const TEMPLATES = ['general', 'production', 'quality', 'customer', 'training', 'interview'] as const

/** 实时翻译能选的语言（和 Core/Agent/Languages.TranslateTargets 的代码一致） */
export const TRANSLATE_TARGETS = ['zh-CN', 'vi', 'en', 'ja', 'ko', 'th', 'id', 'km'] as const

export function readPref(key: string, fallback: string) {
  try {
    return localStorage.getItem(key) ?? fallback
  } catch {
    return fallback
  }
}
export function writePref(key: string, value: string) {
  try {
    localStorage.setItem(key, value)
  } catch {
    /* 存不了就算了：只是记住上次的选择 */
  }
}

export const meeting = reactive({
  loaded: false,
  supported: false,
  enabled: false,
  configured: false,
  dailyMinutes: 0,
  leftSeconds: 0,
  hasMic: false,
  hasSystem: false,
  /** 正在录（或暂停中）的这一场；没有时为 null */
  live: null as MeetingState | null,
  segments: [] as MeetingSegment[],
  partial: '',
  level: 0,
  elapsedMs: 0,
  busy: '' as '' | 'start' | 'pause' | 'resume' | 'stop' | 'summary',
  history: [] as MeetingSummary[],
  error: '',
  /** 新录音用的纪要模板（记住上次选的） */
  template: readPref('flyknit.meeting.template', 'general'),
  /** 实时翻译成哪种语言；空 = 不翻译 */
  translateTo: readPref('flyknit.meeting.translateTo', ''),
  /** 开会提醒（宿主存设置） */
  reminder: false,
  /** 右侧「会议」面板正在看的那场 */
  detail: null as MeetingDetail | null,
})

function apply(s: MeetingState | null | undefined) {
  if (!s || !s.id) {
    meeting.live = null
    return
  }
  if (s.status === 'ended') {
    meeting.live = null
    return
  }
  meeting.live = s
  meeting.segments = s.segments.slice()
  meeting.partial = s.partial
  meeting.elapsedMs = s.elapsedMs
}

export async function loadMeetingStatus() {
  try {
    const s = await bridge.meetingStatus()
    meeting.supported = s.supported
    meeting.enabled = s.enabled
    meeting.configured = s.configured
    meeting.dailyMinutes = s.dailyMinutes
    meeting.leftSeconds = s.leftSeconds
    meeting.hasMic = s.mic
    meeting.hasSystem = s.system
    meeting.reminder = !!s.reminder
    apply(s.state)
  } catch {
    meeting.supported = false
  } finally {
    meeting.loaded = true
  }
}

export async function loadMeetingHistory() {
  meeting.history = await bridge.meetingList().catch(() => [])
}

/** 历史里删掉几场（录音、转写稿、附件一起删；纪要任务不动） */
export async function deleteMeetings(ids: string[]) {
  if (!ids.length) return false
  const r = await bridge.meetingDelete(ids).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) {
    fail(r)
    return false
  }
  if (meeting.detail && ids.includes(meeting.detail.id)) meeting.detail = null
  meeting.history = meeting.history.filter((m) => !ids.includes(m.id))
  toast(i18n.global.t('ui.meeting.deleted', { n: r.deleted }))
  return true
}

/** 归到一个分组（空 = 移出分组） */
export async function groupMeetings(ids: string[], group: string) {
  if (!ids.length) return false
  const r = await bridge.meetingGroup(ids, group).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) {
    fail(r)
    return false
  }
  for (const m of meeting.history) if (ids.includes(m.id)) m.group = r.group
  return true
}

/** 改标题（历史里的「重命名」） */
export async function renameMeeting(id: string, title: string) {
  const r = await bridge.meetingUpdate(id, { title }).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) {
    fail(r)
    return false
  }
  const m = meeting.history.find((x) => x.id === id)
  if (m) m.title = r.title
  if (meeting.detail?.id === id) meeting.detail.title = r.title
  return true
}

export function openMeeting() {
  state.view = 'meeting'
  void loadMeetingStatus()
  void loadMeetingHistory()
}

function fail(r: { ok: false; message: string }) {
  meeting.error = r.message
  toast(r.message)
}

export function setMeetingTemplate(key: string) {
  meeting.template = key
  writePref('flyknit.meeting.template', key)
}

export async function setMeetingReminder(on: boolean) {
  meeting.reminder = on
  const r = await bridge.meetingReminder(on).catch(() => null)
  if (r) meeting.reminder = r.on
}

// ---------- 实时翻译 ----------

/** 排队翻译（一句一句来，宿主同时最多翻两句）；key = 场次:序号:语言 */
const queue: { id: string; index: number; target: string; list: MeetingSegment[] }[] = []
const queued = new Set<string>()
let draining = false

function enqueue(id: string, index: number, target: string, list: MeetingSegment[]) {
  const seg = list[index]
  const key = `${id}:${index}:${target}`
  if (!seg || seg.translations?.[target] !== undefined || queued.has(key)) return
  queued.add(key)
  queue.push({ id, index, target, list })
  void drain()
}

async function drain() {
  if (draining) return
  draining = true
  try {
    while (queue.length) {
      const job = queue.shift()!
      // 员工已经换了语言 / 关了翻译：这一句不用翻了
      if (job.target !== meeting.translateTo) {
        queued.delete(`${job.id}:${job.index}:${job.target}`)
        continue
      }
      const r = await bridge.meetingTranslate(job.id, job.index, job.target).catch(() => null)
      queued.delete(`${job.id}:${job.index}:${job.target}`)
      if (r?.ok) {
        const seg = job.list[job.index]
        if (seg) seg.translations = { ...(seg.translations ?? {}), [job.target]: r.text }
      } else if (r && !r.ok && r.kind !== 'not_found') {
        // 翻译失败不打断录音；提示一次，清空队列
        toast(r.message)
        queue.length = 0
        queued.clear()
        break
      }
    }
  } finally {
    draining = false
  }
}

/** 选了翻译语言：录音中的、面板里的都补翻 */
export function setTranslateTo(target: string) {
  meeting.translateTo = target
  writePref('flyknit.meeting.translateTo', target)
  if (!target) return
  if (meeting.live?.id) meeting.segments.forEach((_, i) => enqueue(meeting.live!.id!, i, target, meeting.segments))
  if (meeting.detail && !meeting.detail.live) meeting.detail.segments.forEach((_, i) => enqueue(meeting.detail!.id, i, target, meeting.detail!.segments))
}

// ---------- 右侧「会议」面板 ----------

/** 和某个对话关联的那场录音纪要（结束后自动开的纪要任务） */
export function meetingOf(conversationId: string | null | undefined) {
  return conversationId ? meeting.history.find((m) => m.conversationId === conversationId) ?? null : null
}

export async function loadMeetingDetail(id: string) {
  if (meeting.detail?.id === id) return meeting.detail
  const r = await bridge.meetingGet(id).catch(() => null)
  if (!r?.ok) return null
  const { ok: _ok, ...detail } = r
  meeting.detail = detail as MeetingDetail
  if (meeting.translateTo) setTranslateTo(meeting.translateTo)
  return meeting.detail
}

/**
 * 换个模板重新整理：宿主重写转写稿开头的要求，再把它发进这个纪要任务。
 * 需要当前打开的正是这场的纪要任务。
 */
export async function retemplateMeeting(template: string) {
  const d = meeting.detail
  if (!d || !d.conversationId || state.currentId !== d.conversationId) return
  const t = i18n.global.t
  const r = await bridge.meetingRetemplate(d.id, template).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) return fail(r)
  d.template = template
  state.pending = [
    { fileName: t('ui.meeting.transcriptName', { title: r.title }) + '.txt', localPath: r.transcriptPath, mime: 'text/plain', size: r.chars * 3, pasted: true },
  ]
  await send(t('ui.meeting.retemplatePrompt', { name: t(`ui.meeting.templates.${template}`) }), { noSplit: true, checked: true })
}

/**
 * 会议面板编辑模式保存（标题、笔记、改过的纪要）。只传改了的字段；失败弹提示、返回 false。
 * 标题改了，历史列表里那一项跟着改。
 */
export async function updateMeeting(fields: { title?: string; notes?: string; summary?: string }) {
  const d = meeting.detail
  if (!d) return false
  const r = await bridge.meetingUpdate(d.id, fields).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) {
    fail(r)
    return false
  }
  d.title = r.title
  d.notes = r.notes
  d.summary = r.summary
  const h = meeting.history.find((x) => x.id === d.id)
  if (h) h.title = r.title
  return true
}

/** 笔记加附件：员工选文件，宿主复制进这场的文件夹 */
export async function attachToMeeting() {
  const d = meeting.detail
  if (!d) return
  const picked = await bridge.pickFiles().catch(() => [])
  const paths = (picked ?? []).map((f) => f.localPath).filter(Boolean)
  if (!paths.length) return
  const r = await bridge.meetingAttach(d.id, paths).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if ('attachments' in r && r.attachments) d.attachments = r.attachments
  if (!r.ok || r.errors?.length) toast(r.message)
}

export async function detachFromMeeting(name: string) {
  const d = meeting.detail
  if (!d) return
  const r = await bridge.meetingDetach(d.id, name).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) return fail(r)
  d.attachments = r.attachments
}

/** 纪要任务打开时，右边自动出「会议」面板 */
function showPanel() {
  state.rightClosed = false
  state.rightTab = 'meeting'
}

/** 全局快捷键：没在录 → 打开录音纪要页；在录 → 暂停 / 继续 */
async function onHotkey() {
  if (!meeting.loaded) await loadMeetingStatus()
  const live = meeting.live
  if (live?.status === 'recording') await pauseMeeting()
  else if (live?.status === 'paused') await resumeMeeting()
  else {
    openMeeting()
    if (meeting.loaded && !meeting.enabled) toast(i18n.global.t(meeting.supported ? 'ui.meeting.disabled' : 'ui.meeting.unsupported'))
  }
}

export async function startMeeting(language: string, mic: boolean, system: boolean) {
  meeting.busy = 'start'
  meeting.error = ''
  try {
    const r = await bridge.meetingStart(language, mic, system, meeting.template)
    if (!r.ok) return fail(r)
    meeting.segments = []
    meeting.partial = ''
    meeting.level = 0
    apply(r.state)
  } catch (e) {
    toast(String(e))
  } finally {
    meeting.busy = ''
  }
}

export async function pauseMeeting() {
  meeting.busy = 'pause'
  try {
    const r = await bridge.meetingPause()
    if (!r.ok) return fail(r)
    apply(r.state)
    meeting.level = 0
  } finally {
    meeting.busy = ''
  }
}

export async function resumeMeeting() {
  meeting.busy = 'resume'
  try {
    const r = await bridge.meetingResume()
    if (!r.ok) return fail(r)
    apply(r.state)
  } finally {
    meeting.busy = ''
  }
}

export async function setMeetingSources(mic: boolean, system: boolean) {
  const r = await bridge.meetingSources(mic, system).catch((e) => ({ ok: false as const, kind: 'error', message: String(e) }))
  if (!r.ok) return fail(r)
  apply(r.state)
}

let notesTimer = 0
/** 笔记边写边存（停手半秒存一次），程序意外退出也不丢 */
export function saveNotes(text: string) {
  if (meeting.live) meeting.live.notes = text
  clearTimeout(notesTimer)
  notesTimer = window.setTimeout(() => void bridge.meetingNotes(text).catch(() => {}), 500)
}

/**
 * 结束：宿主收尾（最后几句定稿、录音文件、转写稿），然后自动开一个整理纪要的任务。
 * 转写太少的不交给 AI，只提示；录音和转写稿照样留在这台电脑上，在历史里能找到。
 */
export async function finishMeeting(notes: string) {
  const t = i18n.global.t
  clearTimeout(notesTimer)
  meeting.busy = 'stop'
  try {
    const r = await bridge.meetingStop(notes)
    if (!r.ok) return fail(r)
    meeting.live = null
    meeting.level = 0
    void loadMeetingHistory()
    if (r.chars < MIN_CHARS) {
      toast(t('ui.meeting.tooShort'))
      return
    }
    meeting.busy = 'summary'
    newConversation('chat')
    state.pending = [
      {
        fileName: t('ui.meeting.transcriptName', { title: r.title }) + '.txt',
        localPath: r.transcriptPath,
        mime: 'text/plain',
        size: r.chars * 3,
        pasted: true,
      },
    ]
    const ok = await send(t('ui.meeting.summaryPrompt', { title: r.title }), { noSplit: true, checked: true })
    if (ok && state.currentId) {
      await bridge.meetingLink(r.id, state.currentId).catch(() => {})
      await loadMeetingHistory()
      meeting.detail = null
      showPanel()
    }
  } catch (e) {
    toast(String(e))
  } finally {
    meeting.busy = ''
  }
}

function transcriptAttachment(m: { title: string; transcriptPath: string | null; chars: number }) {
  const t = i18n.global.t
  return { fileName: t('ui.meeting.transcriptName', { title: m.title }) + '.txt', localPath: m.transcriptPath!, mime: 'text/plain', size: m.chars * 3, pasted: true }
}

/** 历史里的一场：有纪要任务就打开它，没有（太短、当时没生成）就重新交给 AI 整理 */
export async function openMeetingSummary(m: MeetingSummary) {
  if (m.conversationId && state.conversations.some((c) => c.id === m.conversationId && !c.deletedAt)) {
    await openConversation(m.conversationId)
    showPanel()
    return
  }
  const t = i18n.global.t
  if (!m.transcriptPath || m.chars < MIN_CHARS) {
    toast(t('ui.meeting.tooShort'))
    return
  }
  // 已经有纪要（手机录音领回来时后台整理好的、员工改过的）：直接打开看，不再让 AI 重写一遍。
  // 开一个空的对话挂上这场，转写稿放进输入框的附件里：员工想接着问时一发就带上
  if (m.summarized) {
    const c = await bridge.createConversation('chat', null, null, 'workspace').catch(() => null)
    if (c) {
      state.conversations.unshift(c)
      convState(c.id).loaded = true
      await bridge.meetingLink(m.id, c.id).catch(() => {})
      await loadMeetingHistory()
      meeting.detail = null
      await openConversation(c.id)
      // 输入框里的卡片显示转写的开头几行（只给员工看；发出去时宿主按文件读全文）
      const d = await loadMeetingDetail(m.id)
      const att = transcriptAttachment(m)
      state.pending = [{ ...att, pasteText: (d?.segments ?? []).map((x) => x.text).join('\n') || att.fileName }]
      showPanel()
      return
    }
  }
  newConversation('chat')
  state.pending = [
    { fileName: t('ui.meeting.transcriptName', { title: m.title }) + '.txt', localPath: m.transcriptPath, mime: 'text/plain', size: m.chars * 3, pasted: true },
  ]
  const ok = await send(t('ui.meeting.summaryPrompt', { title: m.title }), { noSplit: true, checked: true })
  if (ok && state.currentId) {
    await bridge.meetingLink(m.id, state.currentId).catch(() => {})
    await loadMeetingHistory()
    meeting.detail = null
    showPanel()
  }
}

/**
 * 手机录的会到了这台电脑（宿主已存好，一般也已经在后台整理好纪要、回传了手机）。
 * 后台没整理成（模型出错、当时网关不通）时不用员工去点：自动在后台开一个「整理纪要」任务，
 * 不切换员工正在看的对话；任务答完把纪要记回这场、回传手机。
 */
async function onPhoneImported(id: string, title: string, summarized: boolean) {
  const t = i18n.global.t
  await loadMeetingHistory()
  const m = meeting.history.find((x) => x.id === id)
  if (summarized || !m || !m.transcriptPath || m.chars < MIN_CHARS || m.conversationId) {
    toast(t(summarized ? 'ui.meeting.importedReady' : 'ui.meeting.imported', { title }))
    return
  }
  const cid = await startConversationInBackground('chat', t('ui.meeting.summaryPrompt', { title: m.title }), [transcriptAttachment(m)])
  if (!cid) {
    toast(t('ui.meeting.imported', { title }))
    return
  }
  await bridge.meetingLink(m.id, cid).catch(() => {})
  void loadMeetingHistory()
  toast(t('ui.meeting.importedAuto', { title }))
  backfillWhenDone(m.id, cid)
}

/** 自动开的纪要任务答完：回答记成这场的 AI 纪要（宿主顺带回传手机）。答失败了就不记，员工打开任务能看到原因 */
function backfillWhenDone(meetingId: string, conversationId: string) {
  const stop = watch(
    () => convState(conversationId).busy,
    async (busy) => {
      if (busy) return
      stop()
      const s = convState(conversationId)
      if (s.notice) return
      const last = [...s.messages].reverse().find((x) => x.role === 'assistant' && x.content.trim())
      if (!last) return
      await bridge.meetingUpdate(meetingId, { aiSummary: last.content.trim() }).catch(() => null)
      void loadMeetingHistory()
      if (meeting.detail?.id === meetingId) meeting.detail = null
    },
  )
}

registerFeature({
  id: 'meeting',
  eventPrefix: 'meeting.',
  onEvent(e: HostEvent) {
    const ev = e as unknown as { type: string; [k: string]: unknown }
    switch (ev.type) {
      case 'meeting.state':
        apply(ev.state as MeetingState)
        break
      case 'meeting.segment': {
        const index = typeof ev.index === 'number' ? ev.index : meeting.segments.length
        meeting.segments[index] = ev.segment as MeetingSegment
        meeting.partial = ''
        if (meeting.translateTo && meeting.live?.id) enqueue(meeting.live.id, index, meeting.translateTo, meeting.segments)
        break
      }
      case 'meeting.hotkey':
        void onHotkey()
        break
      case 'meeting.open':
        openMeeting()
        break
      case 'meeting.imported':
        void onPhoneImported(String(ev.id ?? ''), String(ev.title ?? ''), !!ev.summarized)
        break
      case 'meeting.partial':
        meeting.partial = String(ev.text ?? '')
        break
      case 'meeting.level':
        meeting.level = Number(ev.level ?? 0)
        meeting.elapsedMs = Number(ev.elapsedMs ?? meeting.elapsedMs)
        break
      case 'meeting.error':
        meeting.error = String(ev.message ?? '')
        if (meeting.error) toast(meeting.error)
        break
    }
  },
  onAppChanged() {
    void loadMeetingStatus()
  },
})

// 启动时问一次：决定侧栏有没有「录音纪要」，以及上次没结束的那场（程序重开后）还在不在录；
// 历史也读一下（本机文件，很快），打开纪要任务时右边才认得出是哪场
void loadMeetingStatus()
void loadMeetingHistory()

// 左侧导航的整页：用到时才加载（src/pages.ts）
registerPage('meeting', () => import('./MeetingPage.vue'))
