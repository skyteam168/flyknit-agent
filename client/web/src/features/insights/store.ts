import { reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { loadCommands, openScheduleDraft, registerFeature, state, toast } from '../../store'
import type { ScheduledTask, SlashCommand, WeeklyReport, WorkflowHint } from '../../types'
import { commandName, home } from '../home/store'

/**
 * 个人周报 + 做完后的流程提示（docs/personal-insights.md）。
 *
 * - 两个开关都由 IT 在后台「首页场景」里开，默认关；关着时宿主什么都不给，界面什么都不显示；
 * - 数据全在员工自己电脑上从会话库里算，不上传；
 * - 提示只是打开编辑：存快捷指令是员工点了才存，「每周自动做」只是打开定时任务页填好内容，员工看过点保存才建。
 */
export const insights = reactive({
  /** 上周的周报（首页卡片用） */
  weekly: null as { report: WeeklyReport; seen: boolean } | null,
  /** 每个对话做完后的提示（宿主保证每个对话最多给一次） */
  hints: {} as Record<string, WorkflowHint>,
  dialog: false,
})

export async function loadWeekly() {
  if (!home.weeklyReport) {
    insights.weekly = null
    return
  }
  try {
    insights.weekly = await bridge.insightsWeekly(-1)
  } catch {
    insights.weekly = null // 老宿主没有这个接口
  }
}

/** 看过了：这一周的卡片不再出现（下周一又有新的） */
export function markWeeklySeen() {
  const w = insights.weekly
  if (!w || w.seen) return
  w.seen = true
  void bridge.insightsWeeklySeen(w.report.weekStart).catch(() => {})
}

export function dismissHint(conversationId: string) {
  delete insights.hints[conversationId]
}

/** 「不再提示」：记在本机，以后都不提示 */
export async function hintsOff() {
  insights.hints = {}
  try {
    await bridge.insightsHintsOff()
    toast(i18n.global.t('ui.insights.hint.offDone'))
  } catch {
    // 老宿主：这次先收起来
  }
}

/** 已经有内容一样的快捷指令了：不再给「存成快捷指令」 */
export function hasCommand(h: WorkflowHint) {
  return state.commands.mine.some((c) => c.template.trim() === h.prompt.trim())
}

/** 存成员工自己的快捷指令（只在本机）。名字用对话标题，同名的加数字，不覆盖别的指令 */
export async function saveHintAsCommand(conversationId: string, h: WorkflowHint): Promise<boolean> {
  await loadCommands()
  if (hasCommand(h)) {
    dismissHint(conversationId)
    return true
  }
  const base = commandName(h.title) || commandName(h.skill) || 'task'
  let name = base
  for (let i = 2; state.commands.mine.some((c) => c.name === name); i++) name = `${base.slice(0, 18)}${i}`
  const mine: SlashCommand[] = [...state.commands.mine, { name, title: h.title, description: '', template: h.prompt }]
  try {
    const r = await bridge.saveCommands(mine)
    if (!r.ok) {
      toast(r.message)
      return false
    }
    await loadCommands()
    toast(i18n.global.t('ui.insights.hint.saved', { name }))
    dismissHint(conversationId)
    return true
  } catch (e) {
    toast(String((e as Error).message ?? e))
    return false
  }
}

/** 周期 → 定时任务草稿：默认早上 9 点（每周一 / 每月 1 号），员工在定时任务页看过、改过再保存 */
export function scheduleDraft(h: WorkflowHint): Partial<ScheduledTask> {
  const base = { name: h.title.slice(0, 40), instructions: h.prompt, hour: 9, minute: 0 }
  if (h.cadence === 'daily') return { ...base, kind: 'weekdays' }
  if (h.cadence === 'monthly') return { ...base, kind: 'monthly', dayOfMonth: 1 }
  return { ...base, kind: 'weekly', weekday: 1 }
}

export function scheduleHint(conversationId: string, h: WorkflowHint) {
  dismissHint(conversationId)
  openScheduleDraft(scheduleDraft(h))
}

registerFeature({
  id: 'insights',
  onRunFinished(conversationId) {
    // 只看员工正在看的对话：后台跑完的不打扰
    if (!home.workflowHints || conversationId !== state.currentId) return
    void bridge
      .insightsHint(conversationId)
      .then(async (h) => {
        if (!h) return
        await loadCommands()
        if (hasCommand(h) && !h.canSchedule) return
        insights.hints[conversationId] = h
      })
      .catch(() => {})
  },
})

watch(
  () => home.weeklyReport,
  () => void loadWeekly(),
  { immediate: true },
)

/** 分钟 → 「约 X 小时」里的数字：不到 1 小时按 0.5 档，多了取整到 0.5 */
export function hours(minutes: number): string {
  const h = Math.max(0.5, Math.round((minutes / 60) * 2) / 2)
  return Number.isInteger(h) ? String(h) : h.toFixed(1)
}
