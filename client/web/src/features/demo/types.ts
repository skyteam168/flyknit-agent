/** 演示录制（docs/demonstrations.md），和 Core 的 DemoStep / DemoDraftText 对应。 */
export interface DemoStep {
  id: number
  /** note：员工审阅时自己加的说明 */
  kind: 'open' | 'click' | 'input' | 'select' | 'submit' | 'key' | 'note' | string
  source: string
  label: string
  role: string
  /** 敏感的（密码框等）为 null */
  value: string | null
  sensitive: boolean
  url: string
  title: string
  app: string
}

export interface DemoStatus {
  allowed: boolean
  recording: boolean
  /** 暂停中：什么都不录 */
  paused: boolean
  source: string
  title: string
  /** 已录了多久、最多录多久（秒） */
  elapsedSeconds: number
  maxSeconds: number
  steps: DemoStep[]
  sources: string[]
}

export interface DemoDraftText {
  name: string
  title: string
  description: string
  body: string
  shortcutName: string
  shortcutTemplate: string
}
