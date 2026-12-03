/** 录音纪要（docs/meeting-minutes.md）：和宿主 Core/Meetings/MeetingFeature 对应 */
export interface MeetingSegment {
  begin: number
  end: number
  text: string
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

export type MeetingReply<T = object> = ({ ok: true } & T) | { ok: false; kind: string; message: string }
