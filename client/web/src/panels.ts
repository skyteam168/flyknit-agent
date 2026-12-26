import { computed, markRaw, reactive, watch, type Component } from 'vue'
import { current, currentState, hasRunningBackground, state, toggleSessionPanel, toggleSideChat } from './store'
import { hasBackground } from './background'
import { currentTeamRun } from './features/teams/store'
import { meetingOf } from './features/meeting/store'
import { convFileCount } from './conversationFiles'

/**
 * 右侧面板的标签（参照 Claude Code 的面板）：
 * - 有内容时自动出现（AI 写了计划、开了浏览器、跑了后台命令……），和以前一样；
 * - 员工也可以用「+」或快捷键随时打开任意一个（更改、浏览器、文件、终端、侧边对话、产出、后台任务、活动），
 *   没有内容时显示空状态，不会因为「还没内容」打不开；
 * - 每个标签都能单独关掉；整块面板可以停在右边、下面或左边，可以铺满（展开）。
 * 打开过的标签和停靠位置记在本机（localStorage），关掉的自动标签只在这个对话里不再出现。
 */

export type BuiltinPanelTab =
  | 'team'
  | 'meeting'
  | 'document'
  | 'plan'
  | 'preview'
  | 'changes'
  | 'browser'
  | 'terminal'
  | 'files'
  | 'outputs'
  | 'sidechat'
  | 'background'
  | 'session'

/** 底座的标签，加上功能模块用 registerPanelTab 登记的标签（id 是任意字符串） */
export type PanelTab = BuiltinPanelTab | (string & {})

/**
 * 功能模块自己的面板标签（和 registerPage 一样：不用改 RightPanel / RightPaneBody 的分支）。
 * - icon / component：标签图标和内容；
 * - label：标签名的 i18n key；
 * - available：现在能不能用（不能用的在「+」菜单里置灰、已打开的也不显示），不填 = 有对话就能用；
 * - onClose：员工关掉这个标签时（清掉模块自己的状态）。
 */
export interface PanelTabDef {
  id: string
  icon: Component
  component: Component
  label: string
  available?: () => boolean
  onClose?: () => void
  /** 标签上的状态（task.md B4）：数字 / 在跑 / 出错 / 做完，不填 = 没有 */
  badge?: () => TabBadge | null
}

/** 标签上的小标记：text 显示在小圆角里；tone：run 在跑（转圈点）、error 出错（红点）、done 做完（绿） */
export interface TabBadge {
  text?: string
  tone?: 'run' | 'error' | 'done'
}

const builtinOpenable: PanelTab[] = ['changes', 'browser', 'files', 'terminal', 'sidechat', 'outputs', 'background', 'session']
const extraTabs = reactive<PanelTabDef[]>([])

export function registerPanelTab(def: PanelTabDef) {
  if (extraTabs.some((x) => x.id === def.id)) return
  extraTabs.push({ ...def, icon: markRaw(def.icon), component: markRaw(def.component) })
}

/**
 * 面板顶栏右边的按钮（跟随 AI、活动、分享……），由功能模块登记，不改 RightPanel。
 * order 小的在左边。
 */
export interface PanelActionDef {
  id: string
  component: Component
  order?: number
}
const actions = reactive<PanelActionDef[]>([])
export function registerPanelAction(def: PanelActionDef) {
  if (actions.some((x) => x.id === def.id)) return
  actions.push({ ...def, component: markRaw(def.component) })
  actions.sort((a, b) => (a.order ?? 100) - (b.order ?? 100))
}
export const panelActions = computed(() => actions)

export function panelTabDef(tab: string): PanelTabDef | undefined {
  return extraTabs.find((x) => x.id === tab)
}

/** 「+」菜单里能手动打开的标签（顺序就是菜单顺序；功能模块的排在「活动」前面） */
export const OpenableTabs = computed<PanelTab[]>(() => [...builtinOpenable.slice(0, -1), ...extraTabs.map((x) => x.id), 'session'])

/** 标签名的 i18n key */
export function tabLabelKey(tab: PanelTab): string {
  return panelTabDef(tab)?.label ?? `ui.right.${tab}`
}

export type PanelDock = 'right' | 'bottom' | 'left'

const PanelsKey = 'flyknit.panels'

interface Saved {
  pinned: PanelTab[]
  dock: PanelDock
  bottomHeight: number
}

function read(): Saved {
  try {
    const v = JSON.parse(localStorage.getItem(PanelsKey) ?? 'null')
    if (v && typeof v === 'object') {
      const pinned = Array.isArray(v.pinned) ? (v.pinned as unknown[]).filter((x): x is PanelTab => typeof x === 'string' && x.length > 0 && x.length < 40) : []
      const dock: PanelDock = v.dock === 'bottom' || v.dock === 'left' ? v.dock : 'right'
      const h = Number(v.bottomHeight)
      return { pinned, dock, bottomHeight: Number.isFinite(h) && h >= 160 ? h : 320 }
    }
  } catch {
    // 本地存储用不了：用默认
  }
  return { pinned: [], dock: 'right', bottomHeight: 320 }
}

export const panels = reactive({
  ...read(),
  /** 员工在这个对话里关掉的自动标签（换对话就清空，有内容的自动标签重新出现） */
  hidden: [] as PanelTab[],
  /** 面板现在显示着（App 算好写进来：要考虑窗口宽窄、编码模式；顶栏按钮用） */
  shown: false,
})

watch(
  () => [panels.pinned.join(), panels.dock, panels.bottomHeight],
  () => {
    try {
      localStorage.setItem(PanelsKey, JSON.stringify({ pinned: panels.pinned, dock: panels.dock, bottomHeight: panels.bottomHeight }))
    } catch {
      // 存不了就只在这次打开期间记住
    }
  },
)

watch(
  () => state.currentId,
  () => {
    panels.hidden = []
  },
)

// 员工自己点了「预览」/ 打开了文档（store 里的 openPreview、openDocument 会把 rightTab 切过去）：
// 就算这个标签之前在这个对话里被关过（记在 hidden 里），这次也要重新出现，不然面板打开了却停在别的标签上，
// 员工还得自己再去面板里找「预览」
function unhide(tab: PanelTab) {
  if (panels.hidden.includes(tab)) panels.hidden = panels.hidden.filter((x) => x !== tab)
}
watch(
  () => state.preview?.file.path,
  (path) => {
    if (path) unhide('preview')
  },
)
watch(
  () => state.rightTab,
  (tab) => {
    if (tab) unhide(tab as PanelTab)
  },
)

// 侧边对话在面板里开着时，员工按 Ctrl+; 或点它自己的关闭：标签也一起关
watch(
  () => state.sideChat.open,
  (open) => {
    if (!open && panels.pinned.includes('sidechat')) panels.pinned = panels.pinned.filter((x) => x !== 'sidechat')
  },
)

/** 侧边对话放在面板标签里（不在输入框上面） */
export const sideChatDocked = computed(() => panels.pinned.includes('sidechat'))

/** 有内容、该自动出现的标签 */
const autoTabs = computed<PanelTab[]>(() => {
  const list: PanelTab[] = []
  const id = current.value?.id
  // 团队任务（docs/team-mode.md 7.5）：成员进度、共享看板
  if (currentTeamRun.value) list.push('team')
  // 录音纪要的纪要任务：录音回放、转写、章节（features/meeting/MeetingPanel.vue）
  if (meetingOf(id)) list.push('meeting')
  if (id && state.docs[id]) list.push('document')
  if (currentState.value?.plan.length) list.push('plan')
  if (state.preview) list.push('preview')
  if (id && state.changes[id]?.some((x) => x.files.length)) list.push('changes')
  if (state.browser.active) list.push('browser')
  if (id && state.terminal[id]?.length) list.push('terminal')
  // 文件：办事对话的工作区（只读浏览、搜索）
  if (current.value?.mode === 'agent' && current.value.workspace) list.push('files')
  // 后台：所有对话里正在进行的事（不只是当前对话）
  if (hasBackground.value) list.push('background')
  return list
})

/** 这个标签现在能不能用（不能用的在「+」菜单里置灰） */
export function tabAvailable(tab: PanelTab): boolean {
  const def = panelTabDef(tab)
  if (def) return !!current.value && (def.available?.() ?? true)
  if (!builtinOpenable.includes(tab) && !isBuiltin(tab)) return false
  const c = current.value
  if (!c) return tab === 'background'
  switch (tab) {
    case 'files':
      return c.mode === 'agent' && !!c.workspace
    case 'sidechat':
      return c.mode !== 'translate'
    default:
      return true
  }
}

const builtinAll: string[] = ['team', 'meeting', 'document', 'plan', 'preview', 'changes', 'browser', 'terminal', 'files', 'outputs', 'sidechat', 'background', 'session']
function isBuiltin(tab: string): tab is BuiltinPanelTab {
  return builtinAll.includes(tab)
}

/** 面板里显示的标签：自动出现的 + 员工打开的，去掉员工关掉的；「活动」总在最后 */
export const panelTabs = computed<PanelTab[]>(() => {
  const list = autoTabs.value.filter((x) => !panels.hidden.includes(x))
  for (const p of panels.pinned) if (!list.includes(p) && tabAvailable(p) && p !== 'session') list.push(p)
  if (!panels.hidden.includes('session') || panels.pinned.includes('session') || state.sessionPanel) list.push('session')
  return list
})

/** 「更改」改了几个文件（「+」菜单里显示，同一个文件改几轮只算一个） */
export const changeCount = computed(() => {
  const id = current.value?.id
  const paths = new Set<string>()
  for (const turn of (id && state.changes[id]) || []) for (const f of turn.files) if (!f.reverted) paths.add(f.path)
  return paths.size
})

/** 打开某个标签（「+」菜单、快捷键）：没内容也打开，切过去 */
export function openPanel(tab: PanelTab) {
  if (!tabAvailable(tab)) return
  panels.hidden = panels.hidden.filter((x) => x !== tab)
  if (OpenableTabs.value.includes(tab) && !panels.pinned.includes(tab)) panels.pinned = [...panels.pinned, tab]
  if (tab === 'session') toggleSessionPanel(true)
  if (tab === 'sidechat') toggleSideChat(true)
  state.rightTab = tab
  state.rightClosed = false
}

/** 关掉一个标签。关的是正在看的就切到旁边那个；一个都不剩时整块面板收起 */
export function closeTab(tab: PanelTab) {
  const before = panelTabs.value
  const i = before.indexOf(tab)
  panels.pinned = panels.pinned.filter((x) => x !== tab)
  if (!panels.hidden.includes(tab)) panels.hidden = [...panels.hidden, tab]
  if (tab === 'preview') state.preview = null
  if (tab === 'session') toggleSessionPanel(false)
  if (tab === 'sidechat') toggleSideChat(false)
  panelTabDef(tab)?.onClose?.()
  const rest = before.filter((x) => x !== tab)
  if (state.rightTab === tab) state.rightTab = rest[Math.min(i, rest.length - 1)] ?? ''
  if (rest.length === 0 || (rest.length === 1 && rest[0] === 'session' && !state.sessionPanel && !panels.pinned.length)) {
    state.rightClosed = true
  }
}

/**
 * 面板该不该显示（不管窗口宽窄、编码模式，那些由 App 判断）：
 * 员工打开过标签、打开了预览 / 活动，或者有该自动弹出的内容（员工点了关闭就不再自动弹）。
 */
export const panelWanted = computed(() => {
  if (state.view !== 'chat' || !current.value) return false
  if (state.preview || state.sessionPanel) return true
  if (state.rightClosed) return false
  const id = state.currentId
  return (
    panels.pinned.some(tabAvailable) ||
    !!state.docs[id ?? ''] ||
    state.browser.active ||
    hasRunningBackground(id) ||
    (!!currentState.value?.plan.length && window.innerWidth >= 1100) ||
    !!currentTeamRun.value ||
    !!meetingOf(id)
  )
})

/** Ctrl+. 显示 / 隐藏侧面板。隐藏后再按：回到上次看的标签，什么都没有就打开「活动」 */
export function togglePanel(visible: boolean) {
  if (visible) {
    state.rightMax = false
    state.preview = null
    toggleSessionPanel(false)
    state.rightClosed = true
    return
  }
  state.rightClosed = false
  if (!panelWanted.value) openPanel('session')
}

/** 停到右边 / 下面 / 左边 */
export function setDock(dock: PanelDock) {
  panels.dock = dock
  state.rightMax = false
}

export function setBottomHeight(px: number) {
  panels.bottomHeight = Math.round(Math.min(Math.max(px, 160), window.innerHeight * 0.75))
}

/** 「产出」标签有没有东西（空状态用） */
export const hasOutputs = computed(() => convFileCount.value > 0)

/**
 * 标签上的状态（task.md B4，参照 Claude Code）：改了几个文件、命令在跑 / 出错、计划做到第几步、预览在读 / 读不了。
 * 只看当前对话；「后台」的数字在 RightPanel 里单独显示。
 */
export function tabBadge(tab: PanelTab): TabBadge | null {
  const def = panelTabDef(tab)
  if (def) return def.badge?.() ?? null
  const id = current.value?.id
  switch (tab) {
    case 'changes':
      return changeCount.value ? { text: String(changeCount.value) } : null
    case 'terminal': {
      const runs = (id && state.terminal[id]) || []
      if (runs.some((r) => r.running)) return { tone: 'run' }
      const last = [...runs].sort((a, b) => (a.endedAt ?? a.startedAt).localeCompare(b.endedAt ?? b.startedAt)).pop()
      return last && !last.stopped && last.exitCode != null && last.exitCode !== 0 ? { tone: 'error' } : null
    }
    case 'plan': {
      const plan = currentState.value?.plan ?? []
      if (!plan.length) return null
      const done = plan.filter((p) => p.status === 'completed').length
      return { text: `${done}/${plan.length}`, tone: done === plan.length ? 'done' : plan.some((p) => p.status === 'in_progress') ? 'run' : undefined }
    }
    case 'preview':
      if (state.preview?.loading) return { tone: 'run' }
      return state.preview?.error ? { tone: 'error' } : null
    default:
      return null
  }
}
