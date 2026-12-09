/** 演示录制（docs/demonstrations.md），和 Core 的 DemoStep / DemoDraftText 对应。 */
export interface DemoStep {
  id: number
  kind: 'open' | 'click' | 'input' | 'select' | 'submit' | 'key' | string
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
  source: string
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
