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
  /** 桌面程序开始前在倒数（FlyknitBuddy 窗口让开） */
  starting: false,
  paused: false,
  /** 录了多少秒、最多多少秒（宿主说了算，这里每秒加一显示用） */
  elapsed: 0,
  maxSeconds: 1800,
})

let clock = 0
function runClock(on: boolean) {
  window.clearInterval(clock)
  clock = 0
  if (on) {
    clock = window.setInterval(() => {
      if (!demo.paused) demo.elapsed++
    }, 1000)
  }
}

/** 审阅时员工自己加的说明用负数编号，不会和录到的步骤撞 */
let noteId = -1

const t = (key: string, args?: Record<string, unknown>) => i18n.global.t(key, args ?? {})

export async function refreshDemo() {
  try {
    const s = await bridge.demoStatus()
    demo.allowed = s.allowed
    demo.sources = s.sources
    demo.maxSeconds = s.maxSeconds || demo.maxSeconds
    if (s.recording) {
      demo.phase = 'recording'
      demo.source = s.source
      demo.steps = s.steps
      demo.paused = !!s.paused
      demo.elapsed = s.elapsedSeconds ?? 0
      if (!clock) runClock(true)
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
  demo.starting = source === 'desktop'
  try {
    const r = await bridge.demoStart(source, demo.title)
    // 员工在倒数时点了取消：不算出错
    if (!r.ok) return r.error === 'cancelled' ? undefined : toast(failText(r.error))
    // 宿主开始时已经发了 demo.state（可能还带了第一步），别把它清掉
    if (demo.phase !== 'recording') enterRecording(source)
  } finally {
    demo.busy = false
    demo.starting = false
  }
}

function enterRecording(source: string) {
  demo.phase = 'recording'
  demo.source = source
  demo.steps = []
  demo.draft = null
  demo.paused = false
  demo.elapsed = 0
  runClock(true)
}

/** 暂停 / 继续（屏幕上的控制条也能点，以宿主的 demo.state 为准） */
export async function togglePause() {
  const r = await bridge.demoPause(!demo.paused).catch(() => null)
  if (r) demo.paused = r.paused
}

/** 撤销上一步（宿主发 demo.removed，列表在事件里更新） */
export async function undoStep() {
  const r = await bridge.demoUndo().catch(() => null)
  if (r?.removed != null) dropStep(r.removed)
}

function dropStep(id: number) {
  demo.steps = demo.steps.filter((s) => s.id !== id)
}

export async function stopDemo() {
  demo.busy = true
  try {
    const r = await bridge.demoStop()
    if (!r.ok) return toast(failText(r.error))
    runClock(false)
    demo.paused = false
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
  runClock(false)
  demo.paused = false
  demo.phase = 'idle'
  demo.steps = []
  demo.draft = null
}

export function removeStep(id: number) {
  dropStep(id)
}

/** 在第 index 步后面加一条说明（「这里要等页面加载完」「只导出本车间的」），给 AI 看 */
export function addNote(index: number) {
  const note: DemoStep = { id: noteId--, kind: 'note', source: '', label: '', role: '', value: null, sensitive: false, url: '', title: '', app: '' }
  demo.steps.splice(index + 1, 0, note)
}

/** 调整步骤顺序（录的时候绕了一下，审阅时挪回来） */
export function moveStep(index: number, delta: -1 | 1) {
  const to = index + delta
  if (to < 0 || to >= demo.steps.length) return
  const [s] = demo.steps.splice(index, 1)
  demo.steps.splice(to, 0, s)
}

export async function makeDraft(polish: boolean) {
  demo.busy = true
  try {
    // 空说明不交给宿主（宿主也会再过滤一遍）
    const steps = demo.steps.filter((s) => s.kind !== 'note' || s.label.trim())
    const r = await bridge.demoDraft(steps, demo.title, i18n.global.locale.value as string, polish)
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
    const ev = e as unknown as { type: string; step?: DemoStep; id?: number; recording?: boolean; paused?: boolean; source?: string; reason?: string | null }
    if (ev.type === 'demo.step' && ev.step) {
      const i = demo.steps.findIndex((s) => s.id === ev.step!.id)
      if (i >= 0) demo.steps[i] = ev.step
      else demo.steps.push(ev.step)
    } else if (ev.type === 'demo.removed' && typeof ev.id === 'number') {
      dropStep(ev.id)
    } else if (ev.type === 'demo.state') {
      if (ev.recording) {
        // 开始（含 start 调用还没返回时）、暂停 / 继续（屏幕上的控制条点的）
        if (demo.phase !== 'recording') enterRecording(ev.source ?? '')
        demo.paused = !!ev.paused
      } else if (demo.phase === 'recording') {
        runClock(false)
        demo.paused = false
        if (ev.reason === 'discarded') {
          demo.phase = 'idle'
          demo.steps = []
        } else if (ev.reason === 'disabled') {
          demo.phase = 'idle'
          demo.steps = []
          toast(t('ui.demo.error.disabled'))
        } else {
          // 控制条上点了「完成」、到 30 分钟了：取回步骤进入审阅
          if (ev.reason === 'timeout') toast(t('ui.demo.timeout'))
          void stopDemo()
        }
      }
    }
  },
  onAppChanged() {
    void refreshDemo()
  },
})

void refreshDemo()
