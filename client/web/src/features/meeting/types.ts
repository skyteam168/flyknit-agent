/** 录音纪要（docs/meeting-minutes.md）：和宿主 Core/Meetings/MeetingFeature 对应 */
export interface MeetingSegment {
  begin: number
  end: number
  text: string
  /** me（我）/ remote（线上会议的对方）/ s0、s1…（模型分出的发言人）/ 空（分不出） */
  speaker?: string
  /** 译文：语言代码 → 文字 */
  translations?: Record<string, string>
}

export interface MeetingState {
  active: boolean
  id: string | null
  title: string | null
  /** idle / recording / paused / ended */
  status: string
  startedAt: string | null
  elapsedMs: number
  language: string | null
  template?: string
  mic: boolean
  system: boolean
  notes: string
  segments: MeetingSegment[]
  partial: string
  /** 转写连接：live / offline / blocked / idle */
  asr: string
  asrMessage: string
}

export interface MeetingStatus {
  supported: boolean
  enabled: boolean
  configured: boolean
  dailyMinutes: number
  leftSeconds: number
  mic: boolean
  system: boolean
  state: MeetingState | null
  /** 开会提醒（默认关） */
  reminder?: boolean
  templates?: string[]
}

export interface MeetingSummary {
  id: string
  title: string
  startedAt: string
  durationMs: number
  chars: number
  conversationId: string | null
  audioPath: string | null
  transcriptPath: string | null
}

/** 一场录音纪要的全部内容（右侧「会议」面板用） */
export interface MeetingDetail {
  id: string
  title: string
  startedAt: string
  durationMs: number
  language: string
  template: string
  notes: string
  /** 员工改过的 AI 纪要（Markdown）；空 = 用纪要任务里 AI 最新的回答 */
  summary?: string
  attachments?: MeetingAttachment[]
  conversationId: string | null
  segments: MeetingSegment[]
  audioPath: string | null
  transcriptPath: string | null
  live?: boolean
}

/** 笔记里加的附件（复制在这场录音的文件夹里） */
export interface MeetingAttachment {
  name: string
  size: number
  addedAt: string
  path: string | null
}

export type MeetingReply<T = object> = ({ ok: true } & T) | { ok: false; kind: string; message: string }
