/**
 * 演示一遍，AI 学会（docs/demonstrations.md）：员工在浏览器或程序里操作一遍，录下步骤，审阅后存成技能或自己的快捷指令。
 *
 * - IT 在安全中心打开 demonstrations（默认关）才有左侧的入口；
 * - 录下来的是**草稿**：员工删步骤、改说明，点保存才落盘；存的是给 AI 看的做法说明，不会自动回放；
 * - 密码框、验证码等只记「员工自己填」，不录内容（宿主和 Core 两边都过滤）。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { registerFeature, state, toast } from '../../store'
import type { DemoDraftText, DemoStep } from './types'

type Phase = 'idle' | 'recording' | 'review' | 'draft'

export const demo = reactive({
  allowed: false,
  sources: [] as string[],
  phase: 'idle' as Phase,
  source: '' as string,
  title: '',
  steps: [] as DemoStep[],
  dropped: 0,
  draft: null as DemoDraftText | null,
  polished: false,
  busy: false,
})

const t = (key: string, args?: Record<string, unknown>) => i18n.global.t(key, args ?? {})

export async function refreshDemo() {
  try {
    const s = await bridge.demoStatus()
    demo.allowed = s.allowed
    demo.sources = s.sources
    if (s.recording) {
      demo.phase = 'recording'
      demo.source = s.source
      demo.steps = s.steps
    }
  } catch {
    demo.allowed = false
  }
  if (!demo.allowed && state.view === 'demo') state.view = 'chat'
}

export function openDemo() {
  state.view = 'demo'
  void refreshDemo()
}

function failText(error?: string | null) {
  if (error === 'disabled') return t('ui.demo.error.disabled')
  if (error === 'busy') return t('ui.demo.error.busy')
  if (error === 'unavailable') return t('ui.demo.error.unavailable')
  if (error === 'exists') return t('ui.demo.error.exists')
  if (error?.startsWith('same:')) return t('ui.demo.error.same', { name: error.slice(5) })
  return t('ui.demo.error.invalid')
}

export async function startDemo(source: 'browser' | 'desktop') {
  demo.busy = true
  try {
    const r = await bridge.demoStart(source)
    if (!r.ok) return toast(failText(r.error))
    demo.phase = 'recording'
    demo.source = source
    demo.steps = []
    demo.draft = null
  } finally {
    demo.busy = false
  }
}

export async function stopDemo() {
  demo.busy = true
  try {
    const r = await bridge.demoStop()
    if (!r.ok) return toast(failText(r.error))
    demo.steps = r.steps ?? []
    demo.dropped = r.dropped ?? 0
    demo.phase = demo.steps.length ? 'review' : 'idle'
    if (!demo.steps.length) toast(t('ui.demo.empty'))
  } finally {
    demo.busy = false
  }
}

export async function cancelDemo() {
  await bridge.demoCancel().catch(() => {})
  demo.phase = 'idle'
  demo.steps = []
  demo.draft = null
}

export function removeStep(id: number) {
  demo.steps = demo.steps.filter((s) => s.id !== id)
}

export async function makeDraft(polish: boolean) {
  demo.busy = true
  try {
    const r = await bridge.demoDraft(demo.steps, demo.title, i18n.global.locale.value as string, polish)
    if (!r.ok || !r.draft) return toast(failText(r.error))
    demo.draft = r.draft
    demo.polished = !!r.polished
    if (polish && !r.polished) toast(t('ui.demo.polishFailed'))
    demo.phase = 'draft'
  } finally {
    demo.busy = false
  }
}

export async function saveSkill() {
  const d = demo.draft
  if (!d) return
  const r = await bridge.demoSaveSkill(d.name, d.description, d.body)
  if (!r.ok) return toast(failText(r.error))
  toast(t('ui.demo.savedSkill', { name: r.name ?? d.name }))
}

export async function saveShortcut() {
  const d = demo.draft
  if (!d) return
  const r = await bridge.demoSaveShortcut(d.shortcutName, d.title, d.shortcutTemplate)
  if (!r.ok) return toast(failText(r.error))
  toast(t('ui.demo.savedShortcut', { name: d.shortcutName }))
}

export function restartDemo() {
  demo.phase = 'idle'
  demo.steps = []
  demo.draft = null
  demo.title = ''
}

registerFeature({
  id: 'demo',
  eventPrefix: 'demo.',
  onEvent(e) {
    const ev = e as unknown as { type: string; step?: DemoStep; recording?: boolean }
    if (ev.type === 'demo.step' && ev.step) {
      const i = demo.steps.findIndex((s) => s.id === ev.step!.id)
      if (i >= 0) demo.steps[i] = ev.step
      else demo.steps.push(ev.step)
    } else if (ev.type === 'demo.state' && ev.recording === false && demo.phase === 'recording') {
      // 宿主那边停了（超过 30 分钟、IT 关了开关）：取回步骤进入审阅
      void stopDemo()
    }
  },
  onAppChanged() {
    void refreshDemo()
  },
})

void refreshDemo()
