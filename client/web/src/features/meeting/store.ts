/**
 * 录音纪要（docs/meeting-minutes.md）：界面这一半。
 * 录音、转写、存文件都在宿主（Core/Meetings）；这里管页面状态、宿主推来的 meeting.* 事件，
 * 以及结束后自动开一个「整理纪要」的任务：对话模式，转写稿作为「粘贴的文本」附件整段交给 AI。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { newConversation, openConversation, registerFeature, send, state, toast } from '../../store'
import type { HostEvent } from '../../types'
import type { MeetingSegment, MeetingState, MeetingSummary } from './types'

/** 转写字数太少就不交给 AI（千问那种「录音信息不足」：省一次调用，直接告诉员工） */
export const MIN_CHARS = 20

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

export function openMeeting() {
  state.view = 'meeting'
  void loadMeetingStatus()
  void loadMeetingHistory()
}

function fail(r: { ok: false; message: string }) {
  meeting.error = r.message
  toast(r.message)
}

export async function startMeeting(language: string, mic: boolean, system: boolean) {
  meeting.busy = 'start'
  meeting.error = ''
  try {
    const r = await bridge.meetingStart(language, mic, system)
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
      void loadMeetingHistory()
    }
  } catch (e) {
    toast(String(e))
  } finally {
    meeting.busy = ''
  }
}

/** 历史里的一场：有纪要任务就打开它，没有（太短、当时没生成）就重新交给 AI 整理 */
export async function openMeetingSummary(m: MeetingSummary) {
  if (m.conversationId && state.conversations.some((c) => c.id === m.conversationId && !c.deletedAt)) {
    await openConversation(m.conversationId)
    return
  }
  const t = i18n.global.t
  if (!m.transcriptPath || m.chars < MIN_CHARS) {
    toast(t('ui.meeting.tooShort'))
    return
  }
  newConversation('chat')
  state.pending = [
    { fileName: t('ui.meeting.transcriptName', { title: m.title }) + '.txt', localPath: m.transcriptPath, mime: 'text/plain', size: m.chars * 3, pasted: true },
  ]
  const ok = await send(t('ui.meeting.summaryPrompt', { title: m.title }), { noSplit: true, checked: true })
  if (ok && state.currentId) {
    await bridge.meetingLink(m.id, state.currentId).catch(() => {})
    void loadMeetingHistory()
  }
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
      case 'meeting.segment':
        meeting.segments.push(ev.segment as MeetingSegment)
        meeting.partial = ''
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

// 启动时问一次：决定侧栏有没有「录音纪要」，以及上次没结束的那场（程序重开后）还在不在录
void loadMeetingStatus()
