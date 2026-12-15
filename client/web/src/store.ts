import { computed, reactive, watch } from 'vue'
import { bridge } from './bridge'
import { forHost, isTextAttachment, utf8Base64 } from './pasted'
import { applyLanguage, i18n } from './i18n'
import type {
  GroupView,
  QueuedView,
  SplitItemView,
  PrWatchView,
  SandboxStatus,
  SlashCommand,
  AppInfo,
  AttachmentRef,
  AskAnswerInput,
  ContextUsage,
  InterjectMode,
  PendingInput,
  RunsList,
  ChangeTurn,
  TerminalRun,
  ConfirmChoice,
  Expert,
  McpVendor,
  Conversation,
  HostEvent,
  Mode,
  ModelInfo,
  Permission,
  PlanItem,
  ScheduledTask,
  ShortcutInfo,
  SkillInfo,
  SubtaskDto,
  SubtaskView,
  Theme,
  ToolActivity,
  UiLanguage,
  UiMessage,
  UpdateInfo,
  OutputFile,
  PreviewDoc,
  TraceInfo,
  UsageStats,
  WorkspaceInfo,
  SoundEvents,
} from './types'
import { SubtaskFinal } from './types'

export interface ConversationState {
  /** 点了「停止」、宿主还没回这一轮结束：按钮显示「正在停止」，不再像点了没反应 */
  stopping?: boolean
  messages: UiMessage[]
  loaded: boolean
  /** 打开对话时消息没加载出来的原因（界面上显示重试） */
  loadError?: string
  busy: boolean
  /** 正在流式输出的回答 */
  draft: { content: string; reasoning: string; sources?: import('./types').WebSource[] } | null
  tools: Record<string, ToolActivity>
  plan: PlanItem[]
  notice: {
    kind: 'stopped' | 'error' | 'maxSteps' | 'tooManyFailures' | 'stuck' | 'budget' | 'budgetTokens' | 'budgetTokensLong' | 'budgetTeam' | 'budgetTask' | 'failed'
    text?: string
    used?: number
    limit?: number
  } | null
  /** 运行过程中的一次性提示（例如内容被审核拦截后省略重试） */
  notices: string[]
  /** 派给专家的子任务，按主助手那次 ask_expert 的 callId 记 */
  subtasks: Record<string, SubtaskView>
  /** 子任务 ID → callId（确认卡片只带子任务 ID） */
  subtaskCalls: Record<string, string>
  /** 运行中又发的话：AI 还没读到的插话、排到本轮之后的话 */
  inputs: PendingInput[]
  /** 用户暂停了这一轮（悬浮球或输入框上的暂停） */
  paused?: boolean
  /** 同一步里几个要确认的操作合成的一张卡（docs/approval-p0.md 第 7 节） */
  batch?: import('./types').BatchConfirm
}

/** 读一个对话盯着的 PR */
export async function loadPrs(conversationId: string) {
  try {
    state.prs[conversationId] = await bridge.prList(conversationId)
  } catch {
    // 宿主没有这个功能（旧版本）或开发者工具关着：不显示
  }
}

export async function loadSandbox(conversationId: string) {
  try {
    state.sandbox[conversationId] = await bridge.sandboxStatus(conversationId)
  } catch {
    // 旧宿主没有沙箱：不显示
  }
}

/** 打开 / 关闭当前对话的沙箱。新对话还没建时先记下，建好后再打开 */
export async function setSandbox(on: boolean) {
  const c = current.value
  if (!c) {
    draftMode.sandbox = on
    return true
  }
  try {
    const r = await bridge.setSandbox(c.id, on)
    if (!r.ok) {
      toast(r.message)
      return false
    }
    c.sandbox = on
    void loadSandbox(c.id)
    return true
  } catch (e) {
    fail(e)
    return false
  }
}

export const state = reactive({
  app: null as AppInfo | null,
  conversations: [] as Conversation[],
  trash: [] as Conversation[],
  showTrash: false,
  query: '',
  currentId: null as string | null,
  byId: {} as Record<string, ConversationState>,
  pending: [] as AttachmentRef[],
  /** 每个对话盯着的 PR（开发者工具开着时，「文件」标签上方显示） */
  prs: {} as Record<string, PrWatchView[]>,
  /** 每个对话的沙箱状态（宿主推 sandbox.state，面板打开时拉一次） */
  sandbox: {} as Record<string, SandboxStatus>,
  /** 自动更新：有新版本时界面上挂一条，点了才装；不点退出时也会装 */
  update: null as UpdateInfo | null,
  toast: '' as string,
  /** 主区域显示什么：对话（含新任务首页）、资料库，或者专家列表 */
  /** 拆分建议（docs/c2-router.md 3.3）：员工一句话里像有好几件事，等员工选「分开做」还是「就当一件做」 */
  splitOffer: null as null | { text: string; items: SplitItemView[]; final: SplitItemView | null; isolation: string; busy: boolean },
  /** 每个对话拆出来的几组事（原对话的汇总卡） */
  groups: {} as Record<string, GroupView[]>,
  /** 排队中（还没轮到）的拆分子对话：侧栏标「排队中」，打开时显示占位说明 */
  queued: {} as Record<string, QueuedView>,
  view: 'chat' as 'chat' | 'library' | 'experts' | 'teams' | 'tasks' | 'plugins' | 'connectors' | 'skills' | 'schedules' | 'notices' | 'projects' | 'shares' | 'meeting' | 'assets' | 'demo',
  /** 任务中心的数据（启动时取一次，任务中心打开时跟着刷新） */
  runs: { running: [], interrupted: [], recent: [] } as RunsList,
  /** 每个对话里每一轮改动的文件（打开对话、一轮结束时取） */
  changes: {} as Record<string, ChangeTurn[]>,
  /** 侧聊（顺便问一句）：每个对话自己的问答，只在界面上，不写进任务对话 */
  sideChat: { open: false, byConv: {} as Record<string, SideItem[]> },
  /** 右侧面板显示哪个标签：plan / preview / changes / browser / terminal / session */
  rightTab: '' as string,
  /** 员工点了右侧面板的关闭：计划不再自动弹出，直到打开预览、会话信息或换对话 */
  rightClosed: false,
  /** 右侧面板布局：上下分屏（下面一格显示 rightTab2）、两格的高度比例、是否铺满聊天区（记住员工上次的选择，铺满除外） */
  rightLayout: readRightLayout(),
  rightTab2: '' as string,
  rightMax: false,
  /** AI 浏览器的状态（宿主推 browser.state） */
  browser: { active: false, url: '', title: '', action: '', shot: '' },
  /** 终端：每个对话里 AI 执行过的命令和输出（宿主推 terminal.*，打开对话时取一次） */
  terminal: {} as Record<string, TerminalRun[]>,
  /** 计划模式（先出方案）开着的对话 */
  planMode: {} as Record<string, boolean>,
  /** 快捷指令：IT 发布的和自己加的（启动时取一次，打开选择列表时刷新） */
  commands: { it: [] as SlashCommand[], mine: [] as SlashCommand[] },
  /** 文档画布：每个对话当前打开的文稿；rev 每次 AI 改了文件就 +1，画布据此重新读 */
  docs: {} as Record<string, { path: string; name: string; rev: number }>,
  /** 打开着的「改动的文件」对话框 */
  changesView: null as { conversationId: string; turnId: string } | null,
  /** 管理员发布的专家 */
  experts: [] as Expert[],
  /** 第一次加载完没有：没加载完显示骨架屏，加载完是空的才显示「没有」 */
  loaded: { experts: false, skills: false, mcp: false },
  /** 专家列表加载失败的原因（列表页显示「重试」） */
  expertsError: '',
  /** 正在看详情的专家 */
  expertDetail: null as Expert | null,
  /** 要放进输入框的文字（Composer 接走后清空），例如专家详情里点的示例问题 */
  composerFill: null as string | null,
  /** 右侧「会话信息」面板开着没有（记住员工上次的选择） */
  sessionPanel: readSessionPanel(),
  /** 每个对话最近一次回答时的上下文用量；null = 还没回答过，undefined = 还没取 */
  contextUsage: {} as Record<string, ContextUsage | null>,
  settingsOpen: false,
  /** MCP 连接器面板 */
  mcp: [] as McpVendor[],
  /** 侧栏任务列表按模式筛选 */
  filter: 'all' as 'all' | Mode,
  models: [] as ModelInfo[],
  skills: [] as SkillInfo[],
  workspaces: [] as WorkspaceInfo[],
  memoryOpen: false,
  usageOpen: false,
  /** 斜杠命令 /status、/help 打开的信息卡（''= 没开） */
  commandInfo: '' as '' | 'status' | 'help',
  /** 意见反馈对话框（设置里的入口有自己的开关；这个给 /feedback 用），prefill 是预先填好的文字 */
  feedbackOpen: false,
  feedbackPrefill: '',
  /** 打开设置时直接翻到哪一页（/doctor → 网络），设置打开后清掉 */
  settingsPage: '' as string,
  schedules: [] as ScheduledTask[],
  maximized: false,
  /** Mac 版进了系统全屏：红绿灯藏到系统顶栏里，界面上给它们留的位置收起来 */
  fullscreen: false,
  /** 正在压缩上下文的会话（界面上显示进度条） */
  /** 正在压缩上下文的对话（按对话分开：同时有几个对话在跑时互不干扰，只在自己的对话里显示） */
  compacting: {} as Record<string, { percent: number; phase: string; messages: number }>,
  /** 今日用量，用于输入框上方的提醒条 */
  usage: null as UsageStats | null,
  /** 用户关掉提醒条后，这一档不再提醒 */
  usageDismissedAt: 0,
  /** 在客户端里查看全文的文本附件（粘贴的文本、txt / md 等） */
  textView: null as AttachmentRef | null,
  /** 大图查看器（首页输入框里的图片、窄窗口时点图片） */
  /** 大图查看器；items 有值时是一组图片（对话里 AI 看过的图），可以左右翻（imageGallery.ts） */
  imageView: null as { src: string; name: string; path: string; items?: { name: string; path: string }[]; index?: number } | null,
  /** 右侧分屏预览 */
  preview: null as { file: OutputFile; doc: PreviewDoc | null; loading: boolean; error: string } | null,
  /** 分屏宽度（像素），拖拽后记住 */
  previewWidth: readPreviewWidth(),
  /** 右侧面板里预览、文稿以外的标签（团队、文件、会话信息……）的宽度：比预览窄，单独记 */
  panelWidth: readPanelWidth(),
  /** 产出文件后自动打开分屏 */
  autoPreview: true,
  /** 正在查看的执行链路 */
  trace: null as TraceInfo | null,
  /** 从主助手的链路点进专家的链路时，记下上一层，「返回」回到它 */
  traceStack: [] as { trace: TraceInfo; title: string }[],
  /** 链路是谁的（专家的链路标上专家名，主助手的为空） */
  traceTitle: '',
  /** 正在看详情的专家任务 */
  subtaskDetail: null as SubtaskDto | null,
  shortcuts: [] as ShortcutInfo[],
  fontScale: 1,
  /** 语音输入。idle 时不显示录音条 */
  speech: { phase: 'idle', level: 0, elapsedMs: 0, maxMs: 180000 } as {
    phase: 'idle' | 'recording' | 'working'
    level: number
    elapsedMs: number
    maxMs: number
  },
})

/** 转写出来的文字送到输入框（Composer 挂的这个事件） */
const SpeechTextEvent = 'flyknit:speech-text'

/** 往输入框里填一句话（不发出去，员工改好再发）：和语音转写走同一个口子 */
export function fillInput(text: string) {
  window.dispatchEvent(new CustomEvent(SpeechTextEvent, { detail: text }))
}

export function onSpeechText(handler: (text: string) => void) {
  const fn = (e: Event) => handler((e as CustomEvent<string>).detail)
  window.addEventListener(SpeechTextEvent, fn)
  return () => window.removeEventListener(SpeechTextEvent, fn)
}

function resetSpeech() {
  state.speech = { phase: 'idle', level: 0, elapsedMs: 0, maxMs: state.speech.maxMs }
}

/** 开始录音。麦克风打不开时直接提示，不进录音态。 */
export async function startSpeech() {
  if (state.speech.phase !== 'idle') return
  const r = await bridge.startSpeech().catch(() => ({ ok: false, message: '' }))
  if (!r?.ok) {
    toast(r?.message || i18n.global.t('ui.speech.deviceError'))
    return
  }
  state.speech = { phase: 'recording', level: 0, elapsedMs: 0, maxMs: state.speech.maxMs }
}

/** 停止录音并转写。识别到的文字通过事件交给输入框。 */
export async function finishSpeech() {
  if (state.speech.phase !== 'recording') return
  state.speech = { ...state.speech, phase: 'working', level: 0 }
  const r = await bridge
    .stopSpeech(speechLanguage())
    .catch(() => ({ ok: false, text: '', reason: 'failed', message: '' }))
  resetSpeech()
  if (r.ok && r.text) {
    window.dispatchEvent(new CustomEvent(SpeechTextEvent, { detail: r.text }))
    return
  }
  if (r.reason === 'cancelled') return
  const key = ['tooShort', 'silent', 'empty', 'device'].includes(r.reason) ? r.reason : 'failed'
  toast(r.message || i18n.global.t(`ui.speech.${key}`))
}

/** 放弃这次录音，什么都不发 */
export function cancelSpeech() {
  if (state.speech.phase === 'idle') return
  resetSpeech()
  void bridge.cancelSpeech().catch(() => {})
}

/** 界面语言就是用户说的话的语言，直接作为识别语言的提示 */
function speechLanguage(): string {
  const map: Record<string, string> = { 'zh-CN': 'zh', 'vi-VN': 'vi', 'en-US': 'en' }
  return map[state.app?.uiLanguage ?? ''] ?? ''
}

/** 字号靠一个 CSS 变量统一放大缩小，各处的 rem 自动跟着变 */
export function applyFontScale(scale: number) {
  state.fontScale = scale
  document.documentElement.style.setProperty('--font-scale', String(scale))
}

export async function setFontScale(scale: number) {
  const applied = await bridge.setFontScale(scale).catch(() => scale)
  applyFontScale(applied)
}

/** Ctrl+= / Ctrl+- / Ctrl+0 */
const FontSteps = [0.85, 0.925, 1, 1.1, 1.25]

export function stepFontScale(direction: number) {
  const i = FontSteps.indexOf(FontSteps.reduce((a, b) => (Math.abs(b - state.fontScale) < Math.abs(a - state.fontScale) ? b : a)))
  void setFontScale(FontSteps[Math.min(Math.max(i + direction, 0), FontSteps.length - 1)])
}

/**
 * 打开某条回答的执行链路。解析失败就当没有，不要因为一条坏数据让界面报错。
 * nested：从当前链路里点进下一层（专家的链路），关掉下一层能回到这一层。
 */
export function openTrace(json: string | null | undefined, nested = false, title = '') {
  if (!json) {
    if (nested) toast(i18n.global.t('ui.delegate.noTrace'))
    return
  }
  try {
    const next = JSON.parse(json) as TraceInfo
    if (nested && state.trace) state.traceStack.push({ trace: state.trace, title: state.traceTitle })
    else state.traceStack = []
    state.trace = next
    state.traceTitle = title
  } catch {
    toast(i18n.global.t('ui.trace.broken'))
  }
}

/** 链路弹窗退一层：有上一层回到上一层，没有就关掉 */
export function backTrace() {
  const prev = state.traceStack.pop()
  state.trace = prev?.trace ?? null
  state.traceTitle = prev?.title ?? ''
}

export function closeTrace() {
  state.trace = null
  state.traceStack = []
}

/** 专家任务的执行记录不随列表下发，用到时再向宿主要 */
export async function openSubtaskTrace(id: string, nested = false) {
  try {
    const dto = await bridge.subtasksGet(id)
    openTrace(dto?.trace, nested || !!state.trace, dto?.expert?.name ?? '')
  } catch (e) {
    fail(e)
  }
}

const PreviewWidthKey = 'flyknit.previewWidth'
const RightLayoutKey = 'flyknit.rightLayout'

function readRightLayout(): { split: boolean; ratio: number; tab2: string } {
  try {
    const v = JSON.parse(localStorage.getItem(RightLayoutKey) ?? 'null')
    if (v && typeof v === 'object') {
      const ratio = Number(v.ratio)
      return { split: !!v.split, ratio: Number.isFinite(ratio) ? Math.min(0.8, Math.max(0.2, ratio)) : 0.5, tab2: String(v.tab2 ?? '') }
    }
  } catch {
    // 本地存储不可用（隐私模式之类）：用默认布局
  }
  return { split: false, ratio: 0.5, tab2: '' }
}

function saveRightLayout() {
  try {
    localStorage.setItem(RightLayoutKey, JSON.stringify({ ...state.rightLayout, tab2: state.rightTab2 }))
  } catch {
    // 存不下就算了，下次用默认布局
  }
}

/** 上下分屏开关。打开时下面一格优先用上次的标签 */
export function setRightSplit(on: boolean) {
  state.rightLayout.split = on
  if (on && !state.rightTab2) state.rightTab2 = state.rightLayout.tab2
  saveRightLayout()
}

export function setRightRatio(ratio: number) {
  state.rightLayout.ratio = Math.min(0.8, Math.max(0.2, ratio))
  saveRightLayout()
}

export function setRightTab2(tab: string) {
  state.rightTab2 = tab
  saveRightLayout()
}

export const MinPreviewWidth = 320
export const MaxPreviewWidth = 680
export const MaxPreviewRatio = 0.50

/**
 * 侧面板停在左右两边时，给聊天区 / 首页至少留这么宽：面板再怎么拖、窗口再怎么缩，都不会把主区挤到变形
 * （RightPanel 拖动时按它算上限，CSS 的 max-width 再兜一层，窗口缩小时也生效）。
 */
export const MainMinWidth = 560

const PanelWidthKey = 'flyknit.panelWidth'
export const MinPanelWidth = 300
export const MaxPanelWidth = 720

function readPanelWidth(): number {
  try {
    const saved = Number(localStorage.getItem(PanelWidthKey))
    if (Number.isFinite(saved) && saved >= MinPanelWidth) return saved
  } catch {
    // 隐私模式下读不到，用默认值就好
  }
  return 380
}

export function setPanelWidth(px: number) {
  const max = Math.min(MaxPanelWidth, Math.max(MinPanelWidth, window.innerWidth * MaxPreviewRatio))
  state.panelWidth = Math.round(Math.min(Math.max(px, MinPanelWidth), max))
  try {
    localStorage.setItem(PanelWidthKey, String(state.panelWidth))
  } catch {
    // 存不住就算了，只是下次要重新拖
  }
}

/**
 * 右侧面板用哪个宽度：预览、文稿要宽（和分屏共用 previewWidth），其余标签用 panelWidth。
 * 宽度一律由右侧面板自己管（各标签不再自己定宽、自己放拖拽条），所以每个标签都能拖。
 */
export function rightPanelWide(tab: string, split: boolean) {
  return split || tab === 'preview' || tab === 'document'
}

function readPreviewWidth(): number {
  try {
    const saved = Number(localStorage.getItem(PreviewWidthKey))
    if (Number.isFinite(saved) && saved >= MinPreviewWidth) return saved
  } catch {
    // 隐私模式下读不到，用默认值就好
  }
  return 480
}

export function setPreviewWidth(px: number) {
  // 取窗口比例和绝对最大值中较小的一个
  const max = Math.min(MaxPreviewWidth, Math.max(MinPreviewWidth, window.innerWidth * MaxPreviewRatio))
  state.previewWidth = Math.round(Math.min(Math.max(px, MinPreviewWidth), max))
  try {
    localStorage.setItem(PreviewWidthKey, String(state.previewWidth))
  } catch {
    // 存不住就算了，只是下次要重新拖
  }
}

/**
 * 什么时候不要自动打开预览（AI 产出文件时）。功能模块登记，比如编码模式：都是代码、编辑器里就能看，
 * 员工要看时自己点「预览」，关掉后也不再自己弹出来。只管自动打开，员工点的照常打开。
 */
const autoPreviewSuppressors: (() => boolean)[] = []
export function suppressAutoPreview(when: () => boolean) {
  autoPreviewSuppressors.push(when)
}

/** 在右侧分屏里打开一个文件 */
export async function openPreview(file: OutputFile) {
  state.preview = { file, doc: null, loading: true, error: '' }
  state.rightTab = 'preview'
  state.rightClosed = false
  try {
    const doc = await bridge.previewFile(file.path)
    if (state.preview?.file.path !== file.path) return // 用户已经点了别的文件
    state.preview = { file, doc, loading: false, error: doc.error ?? '' }
  } catch (e) {
    if (state.preview?.file.path !== file.path) return
    state.preview = { file, doc: null, loading: false, error: String(e) }
  }
}

export function closePreview() {
  state.preview = null
}

export async function launchFile(file: OutputFile) {
  const r = await bridge.launchFile(file.path).catch(() => ({ ok: false, message: i18n.global.t('ui.common.openFailed') }))
  if (!r.ok && r.message) toast(r.message)
}

export async function revealFile(file: OutputFile) {
  const r = await bridge.revealFile(file.path).catch(() => ({ ok: false, message: i18n.global.t('ui.common.openFailed') }))
  if (!r.ok && r.message) toast(r.message)
}

/** 在资源管理器里打开文件夹 / 定位文件。文件不在了宿主返回原因，提示给用户 */
export async function openPath(path: string) {
  try {
    const r = await bridge.openPath(path)
    if (r && !r.ok) toast(r.message || i18n.global.t('ui.common.openFailed'))
  } catch (e) {
    fail(e)
  }
}

/** 今日额度用掉的百分比；管理员没设上限时返回 0 */
export const usagePercent = computed(() => {
  const u = state.usage
  if (!u || !u.dailyLimit) return 0
  return Math.min(100, Math.round((u.todayTokens / u.dailyLimit) * 100))
})

/** 用掉 90% 以上才提醒，且同一档只提醒一次 */
export const showUsageWarning = computed(
  () => usagePercent.value >= 90 && usagePercent.value > state.usageDismissedAt,
)

export function dismissUsageWarning() {
  state.usageDismissedAt = usagePercent.value
}

/** 每次任务结束后刷新一次，别为了这个提醒条反复打服务端 */
export async function refreshUsage() {
  state.usage = await bridge.usageStats().catch(() => null)
}

/** 消息 ID 由界面生成，与宿主数据库保持一致（编辑、重新生成时需要） */
export function newMessageId(): string {
  const c = window.crypto
  if (c?.randomUUID) return c.randomUUID().replace(/-/g, '')
  return Array.from({ length: 32 }, () => Math.floor(Math.random() * 16).toString(16)).join('')
}

export const current = computed(() => state.conversations.find((c) => c.id === state.currentId) ?? null)
export const currentState = computed(() => (state.currentId ? convState(state.currentId) : null))

/** 任意对话里待确认的操作（优先当前对话）。手机办事不抢焦点时，确认条仍要能找到。 */
/** 等员工回答的合并卡：优先当前对话，再看别的对话 */
export function findWaitingBatch(): { conversationId: string; batch: import('./types').BatchConfirm } | null {
  const ids = state.currentId ? [state.currentId, ...Object.keys(state.byId).filter((id) => id !== state.currentId)] : Object.keys(state.byId)
  for (const id of ids) {
    const batch = state.byId[id]?.batch
    if (batch) return { conversationId: id, batch }
  }
  return null
}

/** 回答合并卡。allowed 里的执行；rejected 里的拒绝；都不在的执行到时再单独问 */
export async function answerBatch(conversationId: string, allowed: string[], rejected: string[], session: boolean) {
  const s = convState(conversationId)
  const batch = s.batch
  if (!batch) return
  s.batch = undefined
  for (const id of rejected) {
    const t = s.tools[id]
    if (t) t.state = 'rejected'
  }
  await bridge.confirmBatch(batch.requestId, allowed, rejected, session).catch(fail)
}

export function findWaitingConfirm(exclude?: Set<string>): { conversationId: string; tool: ToolActivity } | null {
  const pick = (id: string) => {
    if (exclude?.has(id)) return null
    const hit = Object.values(convState(id).tools).find((x) => x.state === 'waiting' && x.confirm)
    return hit ? { conversationId: id, tool: hit } : null
  }
  if (state.currentId) {
    const cur = pick(state.currentId)
    if (cur) return cur
  }
  for (const id of Object.keys(state.byId)) {
    if (id === state.currentId) continue
    const hit = pick(id)
    if (hit) return hit
  }
  return null
}

export function convState(id: string): ConversationState {
  if (!state.byId[id]) {
    state.byId[id] = { messages: [], loaded: false, busy: false, draft: null, tools: {}, plan: [], notice: null, notices: [], subtasks: {}, subtaskCalls: {}, inputs: [] }
  }
  return state.byId[id]
}

let toastTimer: number | undefined
export function toast(text: string) {
  state.toast = text
  clearTimeout(toastTimer)
  toastTimer = window.setTimeout(() => (state.toast = ''), 3200)
}

/** 宿主抛出来的异常常带着类型名（「InvalidOperationException: …」），给用户看时去掉 */
export function errorText(e: unknown): string {
  const msg = e instanceof Error ? e.message : String(e)
  return msg.replace(/^\s*(?:[A-Za-z_][\w]*\.)*[A-Za-z_]\w*(?:Exception|Error):\s*/, '')
}

export function fail(e: unknown) {
  toast(i18n.global.t('error.generic', { msg: errorText(e) }))
}

// ---------- 主题 ----------
const media = window.matchMedia('(prefers-color-scheme: dark)')
export function applyTheme(theme: Theme) {
  const dark = theme === 'dark' || (theme === 'system' && media.matches)
  document.documentElement.dataset.theme = dark ? 'dark' : 'light'
  // 让窗口和 WebView2 的底色跟着主题：收起、最小化、恢复的瞬间露出的底色和界面一致，不会闪白
  const color = getComputedStyle(document.documentElement).getPropertyValue('--loom').trim()
  if (/^#[0-9a-f]{3}([0-9a-f]{3})?$/i.test(color)) void bridge.setWindowBackground(color).catch(() => {})
}
media.addEventListener('change', () => state.app && applyTheme(state.app.theme))

// ---------- 初始化 ----------
export async function init() {
  window.addEventListener('flyknit:quick-reply', (e) => void quickReply(String((e as CustomEvent).detail ?? '')))
  bridge.on(onHostEvent)
  // 宿主要知道界面当前打开的是哪个任务，才能判断系统通知该不该弹
  watch(
    () => state.currentId,
    (id) => {
      void bridge.setActiveConversation(id).catch(() => {})
      state.preview = null // 换任务时收起分屏，免得看着上一个任务的产出
      state.rightClosed = false
    },
  )
  const app = await bridge.init()
  state.app = app
  applyLanguage(app.uiLanguage)
  applyTheme(app.theme)
  draftMode.modelId = app.defaultModelId
  draftMode.workspace = app.defaultWorkspace
  draftMode.permission = app.defaultPermission
  state.workspaces = app.workspaces ?? []
  state.maximized = app.maximized ?? false
  state.shortcuts = app.shortcuts ?? []
  applyFontScale(app.fontScale ?? 1)
  await refreshList()
  void loadModels()
  // 上次下好没装的，重开界面时也要能看见那条提示
  void bridge.updateState().then((u) => { state.update = u }).catch(() => {})
  void loadSkills()
  void loadExperts()
  // 启动时也拉一次连接器：对话里的 MCP 工具卡片要靠它显示成「腾讯文档 · 新建表格」
  void loadMcp(false, true)
  void refreshUsage()
  // 上次没做完的任务：启动时取一次，侧栏「任务中心」和对话里的「继续」提示要用；有的话提醒一句
  void loadCommands()
  void loadRuns().then(() => {
    const n = state.runs.interrupted.length
    if (n > 0) toast(i18n.global.t('ui.tasks.startupToast', { n }))
  })
}

export async function loadModels(refresh = false) {
  try {
    state.models = await bridge.listModels(refresh)
    // 默认模型已被管理员停用时回到自动
    if (draftMode.modelId !== null && !state.models.some((m) => m.id === draftMode.modelId)) draftMode.modelId = null
  } catch (e) {
    fail(e)
  }
}

export async function loadSchedules() {
  try {
    state.schedules = await bridge.listSchedules()
  } catch (e) {
    fail(e)
  }
}

/**
 * MCP 工具名（mcp__腾讯文档id__create_sheet）换成给人看的「腾讯文档 · create_sheet」。
 * 不是 MCP 工具返回 null，调用方再按内置工具的名字表翻译。
 */
export function mcpToolLabel(name: string): string | null {
  const m = /^mcp__(.+?)__(.+)$/.exec(name)
  if (!m) return null
  const vendor = state.mcp.find((v) => v.id === m[1])
  const tool = vendor?.tools.find((x) => x.name === m[2])
  return `${vendor?.name ?? m[1]} · ${tool?.title || m[2]}`
}

/** MCP 连接器列表（和技能分开加载，一边出错不影响另一边） */
export async function loadMcp(refresh = false, quiet = false) {
  try {
    state.mcp = await bridge.listMcp(refresh)
  } catch (e) {
    if (!quiet) fail(e)
  } finally {
    state.loaded.mcp = true
  }
}

export async function loadExperts() {
  try {
    state.experts = await bridge.listExperts()
    state.expertsError = ''
  } catch (e) {
    // 已经有列表时保留旧的，只有第一次加载失败才显示错误
    if (state.experts.length === 0) state.expertsError = errorText(e)
  } finally {
    state.loaded.experts = true
  }
}

// ---------- 建议新任务 ----------

/** 点了 AI 的「建议新任务」卡片：在同一个工作区、同样的权限下新开一个办事对话，把说明发出去 */
export async function startSuggestedTask(sourceId: string, title: string, prompt: string): Promise<string | null> {
  const src = state.conversations.find((c) => c.id === sourceId)
  newConversation('agent')
  if (src?.workspace) draftMode.workspace = src.workspace
  if (src?.permission) draftMode.permission = src.permission
  const note = i18n.global.t('ui.suggest.origin', { source: src?.title || i18n.global.t('sidebar.untitled'), title })
  const ok = await send(`${prompt}\n\n${note}`)
  return ok ? state.currentId : null
}

// ---------- 侧聊 ----------

export interface SideItem {
  role: 'user' | 'assistant'
  content: string
  requestId?: string
  status?: 'streaming' | 'done' | 'error'
}

export function toggleSideChat(open?: boolean) {
  state.sideChat.open = open ?? !state.sideChat.open
}

/** 顺便问一句：带上这个对话之前的侧聊问答，答案逐字推回来 */
export async function askSide(question: string) {
  const id = state.currentId
  const q = question.trim()
  if (!id || !q) return
  state.sideChat.open = true
  const list = (state.sideChat.byConv[id] ??= [])
  if (list.some((x) => x.status === 'streaming')) return
  const history = list.filter((x) => x.status !== 'error' && x.content).map((x) => ({ role: x.role, content: x.content }))
  const requestId = newMessageId()
  list.push({ role: 'user', content: q })
  list.push({ role: 'assistant', content: '', requestId, status: 'streaming' })
  try {
    await bridge.askSide(id, requestId, q, history)
  } catch (e) {
    const item = list.find((x) => x.requestId === requestId)
    if (item) {
      item.status = 'error'
      item.content = errorText(e)
    }
  }
}

export function stopSide() {
  const id = state.currentId
  const item = id ? state.sideChat.byConv[id]?.find((x) => x.status === 'streaming') : undefined
  if (item?.requestId) void bridge.stopSide(item.requestId)
}

function sideItem(requestId: string) {
  for (const list of Object.values(state.sideChat.byConv)) {
    const item = list.find((x) => x.requestId === requestId)
    if (item) return item
  }
  return undefined
}

// ---------- 终端 ----------

/** 界面上每条命令最多留这么多字符的输出（只留最后的部分） */
const TERMINAL_MAX_CHARS = 200_000

export async function loadTerminal(conversationId: string) {
  try {
    state.terminal[conversationId] = await bridge.listTerminal(conversationId)
  } catch (e) {
    // 老版本宿主没有终端
    console.warn('读取终端记录失败', e)
  }
}

function terminalRun(conversationId: string, runId: string) {
  return state.terminal[conversationId]?.find((r) => r.id === runId)
}

/** 宿主推来的开始 / 结束：有就更新（输出留着），没有就加上 */
function upsertTerminalRun(run: TerminalRun) {
  const list = (state.terminal[run.conversationId] ??= [])
  const had = list.find((r) => r.id === run.id)
  if (had) Object.assign(had, { ...run, output: had.output })
  else list.push({ ...run, output: run.output ?? '' })
}

export async function stopTerminalRun(conversationId: string, runId: string) {
  try {
    await bridge.stopTerminal(conversationId, runId)
  } catch (e) {
    fail(e)
  }
}

export async function clearTerminal(conversationId: string) {
  try {
    await bridge.clearTerminal(conversationId)
    state.terminal[conversationId] = (state.terminal[conversationId] ?? []).filter((r) => r.running)
  } catch (e) {
    fail(e)
  }
}

/** 这个对话有没有还在跑的后台命令（有就自动显示右侧面板，员工能看到、能停） */
export function hasRunningBackground(conversationId: string | null | undefined) {
  return !!conversationId && !!state.terminal[conversationId]?.some((r) => r.background && r.running)
}

// ---------- 改动的文件 ----------

export async function loadChanges(conversationId: string) {
  try {
    state.changes[conversationId] = await bridge.listChanges(conversationId)
  } catch (e) {
    console.warn('读取改动的文件失败', e)
  }
}

/** 某条回答所在那一轮改动的文件（那一轮 = 回答前面最近的一条用户消息） */
export function changesForAnswer(conversationId: string, answerId: string) {
  const turns = state.changes[conversationId]
  if (!turns?.length) return null
  const list = convState(conversationId).messages
  const at = list.findIndex((m) => m.id === answerId)
  for (let i = at; i >= 0; i--) if (list[i].role === 'user') return turns.find((t) => t.turnId === list[i].id) ?? null
  return null
}

export function openChanges(conversationId: string, turnId: string) {
  state.changesView = { conversationId, turnId }
}

// ---------- 任务中心、长任务 ----------

let runsTimer: ReturnType<typeof setTimeout> | undefined

export async function loadRuns() {
  try {
    state.runs = await bridge.listRuns()
  } catch (e) {
    console.warn('读取任务列表失败', e)
  }
  void loadQueued() // 一件开始 / 结束时排队的那几件也跟着变
}

async function loadQueued() {
  try {
    const list = (await bridge.routerQueued()) ?? []
    state.queued = Object.fromEntries(list.map((q) => [q.conversationId, q]))
  } catch {
    // 旧宿主没有这个接口：不显示排队标记
  }
}

/** 任务开始 / 结束 / 换了一步：攒半秒再取（工具一步接一步时不要每步都取） */
function refreshRunsSoon() {
  clearTimeout(runsTimer)
  runsTimer = setTimeout(() => void loadRuns(), 500)
}

export function openTasks() {
  state.view = 'tasks'
  void loadRuns()
}

/** 侧栏「插件」：IT 按部门下发的插件（主区域页面） */
export function openPlugins() {
  state.view = 'plugins'
}

/** 侧栏「连接器」「技能」「定时任务」：和插件一样在主区域显示，不是弹窗 */
export function openConnectors() {
  state.view = 'connectors'
}

export function openSkills() {
  state.view = 'skills'
}

export function openSchedules() {
  state.view = 'schedules'
}

/** 打开定时任务页、直接进「新建」并按 draft 填好（首页新手引导「每周自动做」用）：权限、工作区由员工看过后自己点保存 */
let scheduleDraft: Partial<ScheduledTask> | null = null
export function openScheduleDraft(draft: Partial<ScheduledTask>) {
  scheduleDraft = draft
  state.view = 'schedules'
}
/** 定时任务页打开时取一次（取完就清掉） */
export function takeScheduleDraft(): Partial<ScheduledTask> | null {
  const d = scheduleDraft
  scheduleDraft = null
  return d
}

/** 上次没做完的任务（按对话 ID） */
export function interruptedRun(id: string | null) {
  return id ? state.runs.interrupted.find((r) => r.conversationId === id) ?? null : null
}

/** 接着做上次没做完的任务：打开那个对话，发一句「继续」 */
export async function resumeInterrupted(id: string) {
  try {
    if (state.currentId !== id || state.view !== 'chat') await openConversation(id)
    const s = convState(id)
    beginRun(s)
    await bridge.resumeRun(id)
    state.runs.interrupted = state.runs.interrupted.filter((r) => r.conversationId !== id)
  } catch (e) {
    convState(id).busy = false
    fail(e)
  }
}

export async function dismissInterrupted(id: string) {
  try {
    await bridge.dismissRun(id)
    state.runs.interrupted = state.runs.interrupted.filter((r) => r.conversationId !== id)
  } catch (e) {
    fail(e)
  }
}

/** 当前对话（或还没建的新对话）的长任务模式 */
/** 计划模式开关：这一轮只调研、出方案，不改任何东西 */
export async function setPlanMode(on: boolean) {
  const c = current.value
  if (!c) {
    draftMode.planMode = on
    return
  }
  try {
    await bridge.setPlanMode(c.id, on)
    if (on) state.planMode[c.id] = true
    else delete state.planMode[c.id]
  } catch (e) {
    fail(e)
  }
}

/** 从某条回答分叉：新对话复制到这条为止（原对话不动），然后打开它，换个思路接着试 */
export async function forkConversation(messageId: string) {
  const c = current.value
  if (!c) return
  try {
    const fork = await bridge.forkConversation(c.id, messageId, i18n.global.t('ui.fork.title', { title: c.title || i18n.global.t('ui.tasks.untitled') }))
    if (!fork) {
      toast(i18n.global.t('ui.fork.failed'))
      return
    }
    state.conversations.unshift(fork)
    await openConversation(fork.id)
    toast(i18n.global.t('ui.fork.done'))
  } catch (e) {
    fail(e)
  }
}

/** 方案确认：退出计划模式，让 AI 按方案动手 */
export async function executePlan() {
  const c = current.value
  if (!c) return
  await setPlanMode(false)
  await send(i18n.global.t('ui.planMode.go'))
}

export async function setLongMode(on: boolean) {
  const c = current.value
  if (!c) {
    draftMode.longMode = on
    return
  }
  try {
    if (await bridge.setLongMode(c.id, on)) c.longMode = on
    else toast(i18n.global.t('ui.longTask.blocked'))
  } catch (e) {
    fail(e)
  }
}

/** 专家列表页 */
export function openExperts() {
  state.view = 'experts'
  void loadExperts()
}


/** 呼叫专家：进入这位专家的新对话（发第一句话时才真正创建，和新任务一样） */
export function callExpert(id: string, prompt?: string) {
  state.expertDetail = null
  newConversation('agent')
  draftMode.expertId = id
  if (prompt) state.composerFill = prompt
  window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
}

/** 当前对话（或新对话草稿）的专家。对话里的专家被下线了返回 null，见 expertWithdrawn */
export const currentExpert = computed<Expert | null>(() => {
  const id = current.value ? current.value.expertId : draftMode.expertId
  return id ? (state.experts.find((e) => e.id === id) ?? null) : null
})

/** 对话是和某位专家开的，但这位专家已经下线 */
export const expertWithdrawn = computed(() => !!current.value?.expertId && currentExpert.value === null)

export async function loadSkills() {
  try {
    state.skills = await bridge.listSkills()
  } catch (e) {
    if (state.skills.length === 0) fail(e)
  } finally {
    state.loaded.skills = true
  }
}

/** 当前对话（或新任务草稿）使用的模型 */
export const selectedModelId = computed<number | null>(() =>
  current.value ? current.value.modelId : draftMode.modelId,
)

export async function selectModel(modelId: number | null) {
  const c = current.value
  if (c) {
    c.modelId = modelId
    await bridge.setModel(c.id, modelId).catch(fail)
  } else {
    draftMode.modelId = modelId
  }
  // 最近一次选择作为以后新任务的默认模型
  if (state.app) state.app.defaultModelId = modelId
  await bridge.setDefaultModel(modelId).catch(fail)
}

/** 当前任务用到的技能（从 load_skill 调用里取），显示在标题旁边 */
export const usedSkills = computed<string[]>(() => {
  const s = currentState.value
  if (!s) return []
  const names = new Set<string>()
  for (const t of Object.values(s.tools)) {
    if (t.name === 'load_skill' && t.summary) names.add(t.summary)
  }
  for (const m of s.messages) {
    for (const c of m.toolCalls ?? []) {
      if (c.name !== 'load_skill') continue
      try {
        const n = JSON.parse(c.arguments)?.name
        if (n) names.add(String(n))
      } catch {
        // 参数不是合法 JSON 时忽略
      }
    }
  }
  return [...names]
})

/** 侧栏状态：运行中 / 等待确认 / 空闲 */
export function runStatus(id: string): 'running' | 'waiting' | 'idle' {
  const s = state.byId[id]
  if (!s?.busy) return 'idle'
  return Object.values(s.tools).some((t) => t.state === 'waiting') ? 'waiting' : 'running'
}

export async function refreshList() {
  try {
    state.conversations = await bridge.listConversations(state.query)
    if (state.showTrash) state.trash = await bridge.listConversations('', true)
  } catch (e) {
    fail(e)
  }
}

export async function setLanguage(lang: UiLanguage) {
  applyLanguage(lang)
  if (state.app) state.app.uiLanguage = lang
  await bridge.setLanguage(lang).catch(fail)
}

export async function setTheme(theme: Theme) {
  if (state.app) state.app.theme = theme
  applyTheme(theme)
  await bridge.setTheme(theme).catch(fail)
}

// ---------- 会话操作 ----------
/**
 * 按任务恢复它自己的界面（编码模式这类功能模块挂进来）。
 * 只在从「外面」打开任务时跑：通知的「查看」、任务中心、后台、侧栏、搜索……
 * 编码界面里自己切任务不跑，免得把员工正在用的界面切走。
 */
export const conversationViewHooks: ((id: string) => void)[] = []

/**
 * 把一个对话的消息、计划、改动、终端取到界面上（不切换当前对话）。
 * 打开对话时用；并排看（features/watch）看别的任务时也用。
 */
const loading = new Map<string, Promise<void>>()
export function ensureLoaded(id: string): Promise<void> {
  // 同一个对话同时被打开和并排看时只取一次
  let p = loading.get(id)
  if (!p) {
    p = loadOnce(id).finally(() => loading.delete(id))
    loading.set(id, p)
  }
  return p
}

async function loadOnce(id: string) {
  const s = convState(id)
  if (s.loaded) return
  s.loadError = ''
  try {
    const messages = await bridge.loadMessages(id)
    s.messages = messages
    // 手机办事等远程任务可能已在跑：保留进行中/待确认的工具状态，避免被历史重建冲掉确认条
    const live = s.tools
    const rebuilt = rebuildTools(messages)
    for (const [callId, t] of Object.entries(live)) {
      if (t.state === 'waiting' || t.state === 'running') rebuilt[callId] = t
    }
    s.tools = rebuilt
    s.loaded = true
    // 任务计划跟着对话保存，重新打开时还能看到做到哪一步
    if (!s.plan.length) s.plan = await bridge.loadPlan(id).catch(() => [])
    void loadChanges(id)
    if (!state.terminal[id]) void loadTerminal(id)
  } catch (e) {
    s.loadError = errorText(e)
  }
}

export async function openConversation(id: string, opts?: { restoreView?: boolean }) {
  state.view = 'chat'
  // 换对话时退出「铺满」：新对话先看聊天
  if (state.currentId !== id) state.rightMax = false
  state.currentId = id
  if (opts?.restoreView) for (const hook of conversationViewHooks) hook(id)
  await ensureLoaded(id)

  // 专家任务卡片每次打开都和宿主对一下：切走期间可能跑完了，事件也可能丢了
  void restoreSubtasks(id)
}

/** 从外面打开一个任务：任务是编码任务就进编码界面，不是就回普通界面 */
export const openTask = (id: string) => openConversation(id, { restoreView: true })

/** 新建任务只在本地生成草稿，发送第一条消息时才真正创建，避免产生空会话。 */
export function newConversation(mode?: Mode) {
  state.view = 'chat'
  state.currentId = null
  state.pending = []
  draftMode.expertId = null
  draftMode.teamId = null
  // 新对话跟着最近一次选的工作区走（输入框下面选的、侧栏添加的、设置里改的都算）
  if (state.app?.defaultWorkspace) draftMode.workspace = state.app.defaultWorkspace
  if (mode) draftMode.mode = mode
}

export const draftMode = reactive({
  mode: 'agent' as Mode,
  translateFrom: 'auto',
  translateTo: 'vi',
  modelId: null as number | null,
  workspace: '' as string,
  permission: 'workspace' as Permission,
  /** 新对话要呼叫的专家 */
  expertId: null as string | null,
  /** 新对话是哪个团队的任务（docs/team-mode.md） */
  teamId: null as string | null,
  /** 新对话开长任务模式 */
  longMode: false,
  /** 新对话先出方案（计划模式） */
  planMode: false,
  /** 新对话开沙箱 */
  sandbox: false,
})

// ---------- 工作区与权限 ----------
/** 当前任务（或新任务草稿）的工作区 */
export const selectedWorkspace = computed<string>(() => current.value?.workspace || draftMode.workspace || state.app?.defaultWorkspace || '')
export const selectedPermission = computed<Permission>(() => current.value?.permission ?? draftMode.permission)

export async function loadWorkspaces() {
  try {
    state.workspaces = await bridge.listWorkspaces()
  } catch (e) {
    fail(e)
  }
}

export async function selectWorkspace(path: string) {
  const c = current.value
  if (c) {
    c.workspace = path
    await bridge.setWorkspace(c.id, path).catch(fail)
  } else {
    draftMode.workspace = path
  }
  // 最近一次选择作为以后新任务的默认工作区
  await rememberDefaultWorkspace(path)
}

/** 记为以后新任务的默认工作区；正在写的新对话也立刻跟着变 */
export async function rememberDefaultWorkspace(path: string) {
  if (state.app) state.app.defaultWorkspace = path
  if (!current.value) draftMode.workspace = path
  await bridge.setDefaultWorkspace(path).catch(fail)
}

/** 在某个工作区里开一个新对话：以后的新对话都默认放在这里 */
export async function newConversationIn(path: string) {
  newConversation()
  await selectWorkspace(path)
  window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
}

/** 资源管理器右键菜单发过来的请求 */
async function handleShellRequest(e: Extract<HostEvent, { type: 'shell.request' }>) {
  state.expertDetail = null
  if (e.action === 'workspace') {
    if (!e.path) return
    await loadWorkspaces()
    await newConversationIn(e.path)
    return
  }
  const files = e.attachments ?? []
  if (files.length === 0) return
  newConversation('agent')
  state.pending = files
  if (e.action === 'summarize' || e.action === 'translate') {
    // 填好一句话，员工看一眼再发，也可以改
    state.composerFill = i18n.global.t(`ui.shell.${e.action}`, files.length)
  }
  window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
}

/** 把对话挪到另一个工作区（侧栏里拖过去） */
export async function moveToWorkspace(id: string, path: string) {
  const c = state.conversations.find((x) => x.id === id)
  if (!c || c.workspace === path) return
  c.workspace = path
  await bridge.setWorkspace(id, path).catch(fail)
}

/** 侧栏手动排序：按给出的顺序记下位置 */
export async function reorderConversations(ids: string[]) {
  ids.forEach((id, i) => {
    const c = state.conversations.find((x) => x.id === id)
    if (c) c.sortOrder = i
  })
  await bridge.reorderConversations(ids).catch(fail)
}

export async function reorderWorkspaces(paths: string[]) {
  const byPath = new Map(state.workspaces.map((w) => [w.path.toLowerCase(), w]))
  const next = paths.map((p) => byPath.get(p.toLowerCase())).filter((w): w is WorkspaceInfo => !!w)
  state.workspaces = [...next, ...state.workspaces.filter((w) => !next.includes(w))]
  try {
    state.workspaces = await bridge.reorderWorkspaces(paths)
  } catch (e) {
    fail(e)
  }
}

/**
 * 弹出文件夹选择框添加工作区，添加后直接切换过去，并记为以后新任务的默认工作区。
 * newConversation：在新工作区里开一个新对话（侧栏添加时），不把当前对话挪过去。
 */
export async function addWorkspace(opts?: { newConversation?: boolean }): Promise<string | null> {
  try {
    const path = await bridge.addWorkspace()
    if (!path) return null
    await loadWorkspaces()
    if (opts?.newConversation) {
      newConversation()
      await rememberDefaultWorkspace(path)
    } else {
      await selectWorkspace(path)
    }
    return path
  } catch (e) {
    fail(e)
    return null
  }
}

export async function removeWorkspace(path: string) {
  try {
    state.workspaces = await bridge.removeWorkspace(path)
    if (selectedWorkspace.value === path) {
      const fallback = state.workspaces.find((w) => w.isDefault)?.path ?? ''
      await selectWorkspace(fallback)
    }
  } catch (e) {
    fail(e)
  }
}

/** 切换权限。完全权限只对当前任务生效，不会成为以后新任务的默认值。 */
export async function setPermission(permission: Permission) {
  const c = current.value
  if (c) {
    c.permission = permission
    await bridge.setPermission(c.id, permission).catch(fail)
  } else {
    draftMode.permission = permission
  }
  if (permission !== 'full') {
    if (state.app) state.app.defaultPermission = permission
    await bridge.setDefaultPermission(permission).catch(fail)
  }
}

export async function renameConversation(id: string, title: string) {
  const t = title.trim()
  const c = state.conversations.find((x) => x.id === id)
  if (!t || !c || t === c.title) return
  c.title = t
  c.titleSource = 'manual'
  await bridge.renameConversation(id, t).catch(fail)
}

export async function deleteConversation(id: string) {
  await bridge.deleteConversation(id).catch(fail)
  if (state.currentId === id) state.currentId = null
  await refreshList()
}

export async function restoreConversation(id: string) {
  await bridge.restoreConversation(id).catch(fail)
  await refreshList()
}

export async function purgeConversation(id: string) {
  await bridge.purgeConversation(id).catch(fail)
  delete state.byId[id]
  await refreshList()
}

export async function togglePin(c: Conversation) {
  c.pinned = !c.pinned
  await bridge.pinConversation(c.id, c.pinned).catch(fail)
  await refreshList()
}

/**
 * 切换模式：每种模式是独立的任务。新任务页面直接切换；
 * 在已有对话中切换时，开一个新任务（不把不同模式的消息混在同一个对话里）。
 */
export async function setMode(mode: Mode) {
  const c = current.value
  if (!c) {
    draftMode.mode = mode
    return
  }
  if (c.mode === mode) return
  if (c.messageCount === 0 && (state.byId[c.id]?.messages.length ?? 0) === 0) {
    c.mode = mode
    draftMode.mode = mode // 空任务显示成首页时，首页按钮跟着亮
    await bridge.setMode(c.id, mode).catch(fail)
    return
  }
  newConversation(mode)
}

export async function setTranslate(from: string, to: string) {
  const c = current.value
  if (!c) {
    draftMode.translateFrom = from
    draftMode.translateTo = to
    return
  }
  c.translateFrom = from
  c.translateTo = to
  draftMode.translateFrom = from // 空任务显示成首页时，语言按钮跟着亮
  draftMode.translateTo = to
  await bridge.setTranslate(c.id, from, to).catch(fail)
}

/** 开一个新的翻译会话，把这段文字发出去（划词翻译转到主窗口时用） */
export async function translateText(text: string, from: string, to: string) {
  newConversation('translate')
  draftMode.translateFrom = from
  draftMode.translateTo = to
  await send(text)
}

/**
 * 点了回答里的快捷回复按钮（```ui 的 actions 卡片）：当前对话空着就直接发出去；
 * AI 还在忙就放进输入框，等它做完员工自己点发送。
 */
export async function quickReply(text: string) {
  const body = text.trim()
  if (!body) return
  const id = state.currentId
  if (!id || convState(id).busy) {
    state.composerFill = body
    return
  }
  await send(body)
}

// ---------- 发送 ----------
/**
 * 发送一条消息。返回 false 表示没发出去、界面上也没留下这条消息（例如新对话没建成），
 * 输入框要把文字放回去，免得用户辛苦打的字丢了。
 */
/** 当前对话；还在「新任务」页面就按选好的模式、工作区、权限新建一个（发送、拆分都用） */
/** 还没有对话就按输入框下面的设置建一个（语音对话要先拿到对话 ID 再发第一句） */
export async function ensureConversation(): Promise<string> {
  if (state.currentId) return state.currentId
  const c = await bridge.createConversation(
    draftMode.expertId || draftMode.teamId ? 'agent' : draftMode.mode,
    draftMode.modelId,
    selectedWorkspace.value || null,
    draftMode.permission,
    draftMode.expertId,
    draftMode.teamId,
  )
  if (draftMode.mode === 'translate') {
    await bridge.setTranslate(c.id, draftMode.translateFrom, draftMode.translateTo)
    c.translateFrom = draftMode.translateFrom
    c.translateTo = draftMode.translateTo
  }
  if (draftMode.longMode && c.mode === 'agent' && (await bridge.setLongMode(c.id, true).catch(() => false))) c.longMode = true
  if (draftMode.planMode && c.mode === 'agent' && (await bridge.setPlanMode(c.id, true).catch(() => false))) state.planMode[c.id] = true
  if (draftMode.sandbox && c.mode === 'agent') {
    const r = await bridge.setSandbox(c.id, true).catch(() => ({ ok: false, message: '' }))
    if (r.ok) c.sandbox = true
    else if (r.message) toast(r.message)
  }
  state.conversations.unshift(c)
  const id = c.id
  state.currentId = id
  convState(id).loaded = true
  return id
}

/**
 * 拆分建议：IT 开了「分开做」、是办事对话、没带附件、不是专家对话时，问宿主要不要拆（宿主先用程序筛，像好几件事才问模型）。
 * 有建议就先不发，弹卡片让员工选。返回 true = 这句话交给卡片处理了。
 */
async function offerSplit(body: string): Promise<boolean> {
  if (!state.app?.routerSplit || !body || state.pending.length > 0) return false
  const c = current.value
  const mode = c ? c.mode : draftMode.expertId ? 'expert' : draftMode.mode
  if (mode !== 'agent' || c?.expertId || (c && convState(c.id).busy)) return false
  const where = c ? { conversationId: c.id } : { workspace: selectedWorkspace.value || undefined, sandbox: draftMode.sandbox }
  const suggestion = await bridge.suggestSplit(body, where).catch(() => null)
  if (!suggestion || suggestion.items.length < 2) return false
  state.splitOffer = { text: body, items: suggestion.items, final: suggestion.final ?? null, isolation: suggestion.isolation ?? '', busy: false }
  return true
}

/** 拆分卡上点「分开做」：原对话记下原话、变成汇总，每件事开一个子对话 */
export async function acceptSplit() {
  const offer = state.splitOffer
  if (!offer || offer.busy) return
  offer.busy = true
  try {
    const id = await ensureConversation()
    await bridge.startSplit(id, offer.text, offer.items, offer.final)
    state.splitOffer = null
    await refreshList()
    await reloadMessages(id)
    await loadGroups(id)
  } catch (e) {
    offer.busy = false
    fail(e)
  }
}

/** 拆分卡上点「就当一件做」：照常发送 */
export async function declineSplit() {
  const offer = state.splitOffer
  if (!offer) return
  state.splitOffer = null
  await send(offer.text, { noSplit: true })
}

/** 宿主往这个对话里写了消息、但不是一轮运行（拆分说明、汇总）：从库里重读，不经过「运行中」的事件 */
async function reloadMessages(conversationId: string) {
  const s = convState(conversationId)
  try {
    s.messages = await bridge.loadMessages(conversationId)
    s.loaded = true
  } catch {
    // 下次打开对话时再读
    s.loaded = false
  }
}

export async function loadGroups(conversationId: string) {
  try {
    state.groups[conversationId] = (await bridge.routerGroups(conversationId)) ?? []
  } catch {
    state.groups[conversationId] = []
  }
}

/** 这几个对话里等员工确认的操作（汇总卡里合成一张确认卡） */
export function pendingConfirmsOf(conversationIds: string[]) {
  const list: { conversationId: string; callId: string; name: string; summary: string; effect: string; reason: string }[] = []
  for (const id of conversationIds) {
    const s = state.byId[id]
    if (!s) continue
    for (const t of Object.values(s.tools)) {
      if (t.state === 'waiting' && t.confirm) {
        list.push({ conversationId: id, callId: t.callId, name: t.name, summary: t.summary, effect: t.confirm.effect ?? 'unknown', reason: t.confirm.reason })
      }
    }
  }
  return list
}

export async function send(text: string, opts?: { noSplit?: boolean; checked?: boolean }): Promise<boolean> {
  await waitPastes() // 粘贴的图片还在后台保存：等它存好再发，不然附件没有路径
  const body = text.trim()
  if (!body && state.pending.length === 0) return false
  // 一句话里像有好几件事（IT 打开了「分开做」）：先给拆分建议，员工选了再发（docs/c2-router.md 3.3）
  if (!opts?.noSplit && (await offerSplit(body))) return true
  if (state.currentId && convState(state.currentId).busy) return false
  if (body && !opts?.checked && !(await passBeforeSend(body, state.currentId))) return false
  let id = state.currentId
  try {
    if (!id) {
      id = await ensureConversation()
    }
    const s = convState(id)
    if (s.busy) return false
    const attachments = state.pending.slice()
    state.pending = []
    const messageId = newMessageId()
    s.messages.push({ id: messageId, role: 'user', content: body, attachments, createdAt: new Date().toISOString() })
    beginRun(s)
    const r = await bridge.send(id, body, attachments.map(forHost), messageId)
    // 宿主那边这一轮其实还没收尾：这句当插话收下了，AI 读到时会再推回来，先从对话里拿掉
    if (r?.pending) {
      const i = s.messages.findIndex((m) => m.id === messageId)
      if (i >= 0) s.messages.splice(i, 1)
    }
  } catch (e) {
    if (id) {
      const s = convState(id)
      s.busy = false
      s.draft = null
      s.notice = { kind: 'error', text: errorText(e) }
    } else {
      fail(e)
      return false
    }
  }
  return true
}

/**
 * 运行中又发一句：steer 插话（AI 下一步就看到）/ queue 排到这一轮之后 / interrupt 停掉这一轮、优先处理这句。
 * 对话没在运行就照常发送。带附件的话不能插话（附件要等这一轮结束再发）。
 */
export async function interject(text: string, mode: InterjectMode): Promise<boolean> {
  const body = text.trim()
  const id = state.currentId
  if (!body || !id) return false
  const s = convState(id)
  if (!s.busy) return send(body)
  if (state.pending.length > 0) {
    toast(i18n.global.t('ui.interject.noFiles'))
    return false
  }
  if (!(await passBeforeSend(body, id))) return false
  try {
    if (await bridge.interject(id, body, mode, newMessageId())) return true
    // 宿主说已经结束了、界面还没收到结束事件：等它一下再照常发
    for (let i = 0; i < 30 && s.busy; i++) await new Promise((r) => setTimeout(r, 100))
    return send(body, { checked: true })
  } catch (e) {
    fail(e)
    return false
  }
}

/** 暂停 / 继续当前对话的这一轮 */
export async function togglePause() {
  const id = state.currentId
  if (!id) return
  const s = convState(id)
  try {
    const was = !!s.paused
    // 宿主也会推 chat.paused；这里按结果直接定下来，不用取反（事件可能先到）
    if (await (was ? bridge.resume(id) : bridge.pause(id))) s.paused = !was
  } catch (e) {
    fail(e)
  }
}

/** 待发的话改一下（AI 读到之前）；已经被读走了就提示一下 */
export async function editPending(id: string, text: string) {
  const conv = state.currentId
  if (!conv) return false
  try {
    const ok = await bridge.updatePending(conv, id, text)
    if (!ok) toast(i18n.global.t('ui.interject.taken'))
    return ok
  } catch (e) {
    fail(e)
    return false
  }
}

/** 撤回待发的话；返回撤回的文字（放回输入框改），已经被读走返回 null */
export async function withdrawPending(item: PendingInput): Promise<string | null> {
  const conv = state.currentId
  if (!conv) return null
  try {
    if (await bridge.removePending(conv, item.id)) {
      const s = convState(conv)
      s.inputs = s.inputs.filter((x) => x.id !== item.id)
      return item.text
    }
    toast(i18n.global.t('ui.interject.taken'))
  } catch (e) {
    fail(e)
  }
  return null
}

/**
 * 在后台开一个新对话并发出第一句，不切换员工正在看的对话、不动输入框里的草稿和附件。
 * 给功能模块用（手机录音到了自动整理纪要等）：员工在侧栏里能看到这个任务在跑，点开能接着问。
 * 返回新对话的 id；失败返回 null（调用方自己决定怎么提示）。
 */
export async function startConversationInBackground(mode: Mode, text: string, attachments: AttachmentRef[] = []): Promise<string | null> {
  try {
    const c = await bridge.createConversation(mode, null, null, draftMode.permission)
    state.conversations.unshift(c)
    const s = convState(c.id)
    s.loaded = true
    const messageId = newMessageId()
    s.messages.push({ id: messageId, role: 'user', content: text, attachments, createdAt: new Date().toISOString() })
    beginRun(s)
    try {
      await bridge.send(c.id, text, attachments.map(forHost), messageId)
    } catch (e) {
      s.busy = false
      s.draft = null
      s.notice = { kind: 'error', text: errorText(e) }
    }
    return c.id
  } catch {
    return null
  }
}

function beginRun(s: ConversationState) {
  s.busy = true
  s.stopping = false
  s.notice = null
  s.notices = []
  s.draft = { content: '', reasoning: '' }
}

/** 从界面上移除某个位置之后的消息（以及它们的工具卡片） */
function dropFrom(s: ConversationState, index: number) {
  const removed = s.messages.splice(index)
  for (const m of removed)
    for (const c of m.toolCalls ?? []) {
      delete s.tools[c.id]
      delete s.subtasks[c.id]
    }
}

/** 重新生成最后一个问题的回答 */
export async function regenerate() {
  const id = state.currentId
  if (!id) return
  const s = convState(id)
  if (s.busy) return
  let last = -1
  for (let i = s.messages.length - 1; i >= 0; i--) {
    if (s.messages[i].role === 'user') {
      last = i
      break
    }
  }
  if (last < 0) return
  dropFrom(s, last + 1)
  beginRun(s)
  try {
    await bridge.regenerate(id)
  } catch (e) {
    s.busy = false
    s.draft = null
    s.notice = { kind: 'error', text: errorText(e) }
  }
}

/** 编辑某条用户消息后重新发送：这条消息之后的内容会被替换 */
export async function editAndResend(messageId: string, text: string) {
  const id = state.currentId
  const body = text.trim()
  if (!id || !body) return
  const s = convState(id)
  if (s.busy) return
  const index = s.messages.findIndex((m) => m.id === messageId)
  if (index < 0) return
  const original = s.messages[index]
  dropFrom(s, index)
  const newId = newMessageId()
  s.messages.push({ id: newId, role: 'user', content: body, attachments: original.attachments, createdAt: new Date().toISOString() })
  beginRun(s)
  try {
    await bridge.editMessage(id, messageId, body, newId)
  } catch (e) {
    s.busy = false
    s.draft = null
    s.notice = { kind: 'error', text: errorText(e) }
  }
}

/** 赞 / 踩；再次点击同一个按钮取消 */
export async function setFeedback(m: UiMessage, value: 1 | -1) {
  const next = m.feedback === value ? null : value
  const prev = m.feedback ?? null
  m.feedback = next
  if (!state.currentId) return
  try {
    await bridge.feedback(state.currentId, m.id, next)
  } catch (e) {
    m.feedback = prev
    fail(e)
    return
  }
  if (next === 1) toast(i18n.global.t('ui.feedback.thanks'))
  if (next === -1) toast(i18n.global.t('ui.feedback.learn'))
}

export async function toggleMaximize() {
  state.maximized = await bridge.toggleMaximize().catch(() => state.maximized)
}

export async function setLearning(enabled: boolean) {
  if (state.app) state.app.learning = enabled
  await bridge.setLearning(enabled).catch(fail)
}

export async function setMaxSteps(value: number) {
  const prev = state.app?.maxSteps
  if (state.app) state.app.maxSteps = value
  const r = await bridge.setMaxSteps(value).catch(fail)
  if (state.app) state.app.maxSteps = typeof r === 'number' ? r : (prev ?? value)
}

export async function setNotifications(enabled: boolean) {
  if (state.app) state.app.notifications = enabled
  const r = await bridge.setNotifications(enabled).catch(fail)
  if (!r) return
  if (state.app) state.app.notifications = r.enabled
  if (!r.ok) toast(r.message)
}

/** 提示音在哪些时刻响（做完 / 要你处理 / 出错） */
export async function setSoundEvents(events: Partial<SoundEvents>) {
  if (state.app) state.app.soundEvents = { done: true, attention: true, failed: true, ...state.app.soundEvents, ...events }
  const r = await bridge.setSoundEvents(events).catch(fail)
  if (r && state.app) state.app.soundEvents = r
}

export async function setNotificationSound(sound: string) {
  if (state.app) state.app.notificationSound = sound
  const r = await bridge.setNotificationSound(sound).catch(fail)
  if (!r) return
  if (state.app) state.app.notificationSound = r.sound
  if (!r.ok) toast(r.message)
}

export async function stop() {
  const id = state.currentId
  if (!id) return
  const s = convState(id)
  s.stopping = true
  // 宿主取消后要等这一步收尾（模型请求断开、工具退出）才发结束事件。万一迟迟不来，
  // 8 秒后把按钮恢复成可点，员工可以再点一次（再发一次取消）
  const at = Date.now()
  setTimeout(() => {
    if (s.stopping && s.busy && Date.now() - at >= 8000) s.stopping = false
  }, 8000)
  await bridge.stop(id).catch((e) => {
    s.stopping = false
    fail(e)
  })
}

export async function answerConfirm(conversationId: string, callId: string, choice: ConfirmChoice) {
  const tool = convState(conversationId).tools[callId]
  if (!tool?.confirm) return
  const requestId = tool.confirm.requestId
  // 派遣时的一次授权选「逐条问我」不是拒绝：专家照常开工
  const bundle = !!tool.confirm.bundle
  tool.confirm = undefined
  tool.state = choice === 'reject' && !bundle ? 'rejected' : 'running'
  await bridge.confirm(requestId, choice).catch(fail)
}

function readSessionPanel(): boolean {
  try {
    return localStorage.getItem('flyknit.sessionPanel') === '1'
  } catch {
    return false
  }
}

export function toggleSessionPanel(open = !state.sessionPanel) {
  state.sessionPanel = open
  try {
    localStorage.setItem('flyknit.sessionPanel', open ? '1' : '0')
  } catch {
    // 存不了就只在这次打开期间记住
  }
  if (open) {
    state.rightTab = 'session'
    state.rightClosed = false
  }
}

/** 右侧面板的关闭：收起预览、会话信息，计划也先不自动弹 */
export async function loadCommands() {
  try {
    state.commands = await bridge.listCommands()
  } catch {
    // 旧版宿主没有这个调用：没有快捷指令
  }
}

/** 在文档画布里打开（员工从文件预览、对话文件里点的） */
export async function openDocument(conversationId: string, path: string) {
  const r = await bridge.openDocument(conversationId, path).catch(() => ({ ok: false }))
  if (!r.ok) {
    toast(i18n.global.t('ui.doc.cannotOpen'))
    return
  }
  showDocument(conversationId, path)
}

function showDocument(conversationId: string, path: string) {
  const prev = state.docs[conversationId]
  const name = path.split(/[\\/]/).pop() ?? path
  state.docs[conversationId] = { path, name, rev: prev && prev.path === path ? prev.rev + 1 : 0 }
  if (conversationId !== state.currentId) return
  // 同一个文件的只读预览关掉，免得两处各显示一份
  if (state.preview?.file.path === path) state.preview = null
  state.rightTab = 'document'
  state.rightClosed = false
}

export function closeDocument(conversationId: string) {
  delete state.docs[conversationId]
}

export function closeRightPanel() {
  state.rightMax = false
  state.preview = null
  toggleSessionPanel(false)
  state.rightClosed = true
}

export async function loadContextUsage(conversationId: string) {
  try {
    state.contextUsage[conversationId] = await bridge.contextUsage(conversationId)
  } catch {
    // 老版本宿主没有这个调用：面板显示「回答一次之后会显示」
    state.contextUsage[conversationId] = null
  }
}

/** 手动整理对话：较早的内容压成摘要。返回宿主的说明（成功或为什么没整理） */
export async function compactConversation(conversationId: string, focus?: string): Promise<string> {
  try {
    const r = await bridge.compactContext(conversationId, focus)
    if (r.ok) await loadContextUsage(conversationId)
    return r.message
  } catch (e) {
    return errorText(e)
  }
}

/** 回答 AI 的选项提问。answers 为 null = 跳过（AI 按最稳妥的理解继续） */
export async function answerAsk(conversationId: string, callId: string, answers: AskAnswerInput[] | null) {
  const tool = convState(conversationId).tools[callId]
  if (!tool?.ask) return
  const requestId = tool.ask.requestId
  tool.ask = undefined
  tool.state = 'running'
  await bridge.answerAsk(requestId, answers).catch(fail)
}

// ---------- 附件 ----------
export async function addFiles(files: File[]) {
  if (files.length === 0) return
  try {
    const refs = await bridge.addDroppedFiles(files)
    for (const r of refs) {
      const f = files.find((x) => x.name === r.fileName)
      if (f && f.type.startsWith('image/')) r.preview = await readAsDataUrl(f)
    }
    state.pending.push(...refs)
  } catch (e) {
    fail(e)
  }
}

export async function pickFiles() {
  try {
    state.pending.push(...(await bridge.pickFiles()))
  } catch (e) {
    fail(e)
  }
}

/** 粘贴截图：没有文件路径，交给宿主保存为临时文件 */
/** 还在后台保存的粘贴图片：发送前要等它们存好（见 send） */
const savingPastes = new Set<Promise<void>>()

/**
 * 粘贴图片：先在输入框里显示缩略图，再在后台存成文件。
 * 任务跑着的时候宿主的界面线程很忙，原来要等它存完才显示，看起来像卡住了。
 */
export function addPastedImage(blob: Blob) {
  const ext = blob.type.split('/')[1] || 'png'
  const name = `screenshot-${new Date().toISOString().replace(/[:.]/g, '-')}.${ext}`
  const shown = URL.createObjectURL(blob)
  state.pending.push({ fileName: name, localPath: '', mime: blob.type, size: blob.size, preview: shown, saving: true })
  const item = state.pending[state.pending.length - 1] // 响应式的那一份，存好后就地更新
  const job = (async () => {
    try {
      const dataUrl = await readAsDataUrl(blob)
      const ref = await bridge.saveBlob(name, blob.type, dataUrl.split(',')[1])
      Object.assign(item, ref, { preview: dataUrl, saving: false })
    } catch (e) {
      const i = state.pending.indexOf(item)
      if (i >= 0) state.pending.splice(i, 1)
      fail(e)
    } finally {
      URL.revokeObjectURL(shown)
    }
  })()
  savingPastes.add(job)
  void job.finally(() => savingPastes.delete(job))
}

/** 等粘贴的图片都存好（发送前调用）；存失败的已经从待发送里拿掉了 */
export async function waitPastes() {
  while (savingPastes.size > 0) await Promise.allSettled([...savingPastes])
}

/** 粘贴的长文本存成 .txt 附件，界面上折叠成卡片 */
export async function addPastedText(text: string) {
  try {
    const ref = await bridge.saveBlob(i18n.global.t('ui.paste.fileName'), 'text/plain', utf8Base64(text))
    state.pending.push({ ...ref, mime: 'text/plain', pasted: true, pasteText: text })
  } catch (e) {
    fail(e)
  }
}

// 宿主能在右侧分屏里预览的格式（和 OutputFiles 的 previewable 同一套判断，这里只能按扩展名猜）
const PreviewableExt = new Set(['md', 'txt', 'csv', 'json', 'log', 'xlsx', 'xls', 'docx', 'pptx', 'pdf', 'png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'svg', 'html', 'htm'])

export function asOutputFile(a: { path: string; name: string; exists: boolean }): OutputFile {
  const extension = (/\.([^.\\/]+)$/.exec(a.name || a.path)?.[1] ?? '').toLowerCase()
  return { path: a.path, name: a.name, extension, size: 0, modifiedAt: '', previewable: PreviewableExt.has(extension), exists: a.exists }
}

/**
 * 点附件（输入框里待发送的、消息里已发送的）：按类型在客户端里打开。
 * - 粘贴的长文本、纯文本：文本查看器看全文；
 * - 对话里：图片、PDF、Office、表格、网页等在右侧分屏预览（和点 AI 产出的文件一样）；
 * - 还没有对话（首页输入框）或窗口太窄没有分屏：图片在大图查看器里看，其余用系统默认程序打开。
 * 原来除了文本都是在资源管理器里定位文件，看不到内容。
 */
export function openAttachment(a: AttachmentRef) {
  if (a.saving) return
  if (isTextAttachment(a)) {
    state.textView = a
    return
  }
  const isImage = a.mime.startsWith('image/')
  const f = asOutputFile({ path: a.localPath, name: a.fileName, exists: !!a.localPath })
  const split = state.view === 'chat' && !!state.currentId && window.innerWidth >= 760
  if (split && f.previewable && a.localPath) void openPreview(f)
  else if (isImage && a.preview) state.imageView = { src: a.preview, name: a.fileName, path: a.localPath }
  else if (a.localPath) void launchFile(f)
}

function readAsDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const r = new FileReader()
    r.onload = () => resolve(String(r.result))
    r.onerror = () => reject(r.error)
    r.readAsDataURL(blob)
  })
}

// ---------- 功能模块（docs/extension-architecture.md）----------

/**
 * 一个界面功能模块（如团队）接进底座的方式：订阅某一类宿主事件、在一轮结束时收尾、在应用设置变了时跟着变。
 * 模块自己管自己的状态，底座不认识具体功能。模块在 features/index.ts 里登记。
 */
export interface Feature {
  id: string
  /** 订阅的事件类型前缀（如 'team.'），匹配上的事件只交给这个模块 */
  eventPrefix?: string
  onEvent?: (e: HostEvent) => void
  /** 一轮结束（正常结束、出错、停止） */
  onRunFinished?: (conversationId: string) => void
  /** 宿主推来的应用设置（安全中心开关等）变了 */
  onAppChanged?: () => void
  /**
   * 员工发出一句话之前（新发送和运行中插话都走这里）：返回 false 就不发，文字留在输入框里。
   * 只用来提示、确认；任何模块都不能借它改写要发的内容。conversationId 为空表示还没建对话。
   */
  beforeSend?: (text: string, conversationId: string | null) => Promise<boolean>
}

/** 依次问各个模块能不能发（有一个说不发就不发） */
async function passBeforeSend(text: string, conversationId: string | null): Promise<boolean> {
  for (const f of features) {
    if (f.beforeSend && !(await f.beforeSend(text, conversationId))) return false
  }
  return true
}

const features: Feature[] = []

export function registerFeature(feature: Feature) {
  if (features.some((f) => f.id === feature.id)) throw new Error(`功能模块重复登记：${feature.id}`)
  const prefix = feature.eventPrefix
  if (prefix && features.some((f) => f.eventPrefix && (f.eventPrefix.startsWith(prefix) || prefix.startsWith(f.eventPrefix))))
    throw new Error(`功能模块事件前缀冲突：${prefix}`)
  features.push(feature)
}

// ---------- 宿主事件 ----------
/** 压缩已经做完、进度条还停在 100% 的：下一步开始时收掉（正常情况 1.2 秒后自己消失） */
function clearDoneCompacting(conversationId: string) {
  if (state.compacting[conversationId]?.phase === 'done') delete state.compacting[conversationId]
}

/**
 * 不是从界面发起的运行（定时任务「立即运行」、宿主让打开的对话、后台指令）：
 * 收到第一段输出时补上「运行中」，这样草稿能显示出来，也能点停止。
 */
export function markRunning(conversationId: string): ConversationState {
  const s = convState(conversationId)
  if (!s.busy) {
    s.busy = true
    s.notice = null
    s.notices = []
  }
  return s
}

/** 一轮结束（正常结束或出错）：还在跑、还在等确认的工具卡片都算失败，收起压缩进度，刷新列表和用量 */
function finishRun(s: ConversationState, conversationId: string) {
  s.busy = false
  s.stopping = false
  s.paused = false
  s.batch = undefined
  for (const f of features) f.onRunFinished?.(conversationId)
  void loadChanges(conversationId)
  s.draft = null
  for (const t of Object.values(s.tools)) if (t.state === 'waiting' || t.state === 'running') t.state = 'failed'
  // 专家的结束事件没收到（宿主那边出错、事件丢了）：向宿主要一次最终状态，卡片不要一直转圈
  if (Object.values(s.subtasks).some((x) => !isFinal(x.status))) void restoreSubtasks(conversationId)
  delete state.compacting[conversationId]
  void refreshList()
  void refreshUsage()
}

function onHostEvent(e: HostEvent) {
  // 功能模块订阅的事件（按类型前缀）交给模块自己处理
  for (const f of features) {
    if (f.eventPrefix && f.onEvent && e.type.startsWith(f.eventPrefix)) {
      f.onEvent(e)
      return
    }
  }
  switch (e.type) {
    case 'chat.delta': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.content += e.text
      break
    }
    case 'chat.reasoning': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.reasoning += e.text
      break
    }
    case 'chat.sources': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.sources = e.sources
      break
    }
    case 'chat.message': {
      // 用户的话由宿主推来：插话交给 AI 了，或者排队的话接着发了（这时新的一轮开始）
      const s = e.message.role === 'user' ? markRunning(e.conversationId) : convState(e.conversationId)
      if (e.message.role === 'user' && s.messages.some((m) => m.id === e.message.id)) break
      if (e.message.role === 'user') s.inputs = s.inputs.filter((x) => x.id !== e.message.id)
      if (e.message.role === 'assistant' && s.draft?.sources?.length && !e.message.sources?.length) {
        e.message.sources = s.draft.sources
      }
      s.messages.push(e.message)
      if (e.message.role === 'assistant') s.draft = { content: '', reasoning: '' }
      break
    }
    case 'tool.started':
      clearDoneCompacting(e.conversationId)
      markRunning(e.conversationId).tools[e.callId] = {
        callId: e.callId,
        name: e.name,
        summary: e.summary,
        args: e.args,
        risk: e.risk,
        state: e.risk === 'blocked' ? 'blocked' : 'running',
      }
      break
    case 'tool.confirm': {
      // 要员工确认了：压缩进度条不能还挡在那里（定时器被拖慢时也不会留着）
      clearDoneCompacting(e.conversationId)
      const s = markRunning(e.conversationId)
      let t = s.tools[e.callId]
      // tool.started 丢失时仍要挂上确认，否则 AgentLoop 卡在 ConfirmAsync、界面只转圈无确认条
      // （手机远程会话、专家子任务都可能出现）
      if (!t) {
        const step = e.actor?.kind === 'expert' ? subtaskOf(s, e.actor.subtaskId)?.step : null
        t = s.tools[e.callId] = {
          callId: e.callId,
          name: step?.name ?? '',
          summary: step?.summary ?? '',
          risk: 'confirm',
          state: 'waiting',
          actor: e.actor,
        }
      }
      t.state = 'waiting'
      // 派遣时的一次授权挂在主助手那次 ask_expert 上：不把它标成专家自己的调用
      if (e.actor && !e.bundle) t.actor = e.actor
      t.confirm = {
        requestId: e.requestId,
        reason: e.reason,
        rationale: e.rationale,
        rememberable: e.rememberable ?? false,
        ruleDisplay: e.ruleDisplay,
        effect: e.effect ?? 'unknown',
        actor: e.actor,
        bundle: e.bundle,
      }
      break
    }
    case 'tool.confirmBatch':
      markRunning(e.conversationId).batch = { requestId: e.requestId, rationale: e.rationale, items: e.items }
      break
    case 'tool.confirmBatchResolved': {
      // 在系统通知里回答了，或者任务停了
      const s = convState(e.conversationId)
      if (s.batch?.requestId === e.requestId) s.batch = undefined
      break
    }
    case 'expert.started':
    case 'expert.step':
    case 'expert.finished':
      onExpertEvent(e)
      break
    case 'tool.finished': {
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        t.output = e.output
        t.confirm = undefined
        t.remembered = e.decision === 'remembered'
        t.reviewed = e.decision === 'reviewed'
        t.state =
          e.decision === 'blocked' ? 'blocked' : e.decision === 'rejected' ? 'rejected' : e.ok ? 'done' : 'failed'
      }
      break
    }
    case 'plan.updated':
      convState(e.conversationId).plan = e.plan
      break
    case 'chat.done': {
      const s = convState(e.conversationId)
      if (e.stopReason === 'Cancelled') s.notice = { kind: 'stopped' }
      else if (e.stopReason === 'Failed') s.notice = { kind: 'failed' }
      else if (e.stopReason === 'MaxSteps') s.notice = { kind: 'maxSteps' }
      else if (e.stopReason === 'TooManyFailures') s.notice = { kind: 'tooManyFailures' }
      else if (e.stopReason === 'Stuck') s.notice = { kind: 'stuck' }
      else if (e.stopReason === 'Budget' && e.budgetByTokens)
        // token 到了上限：说清用了多少、上限多少（单位万），而不是笼统的「用量太大」
        // 说清是哪个上限卡住的：这个任务的总额度、团队任务的上限、还是单次上限（开没开长任务说法不同）
        s.notice = {
          kind:
            e.budgetSource === 'task' ? 'budgetTask'
            : e.budgetSource === 'team' ? 'budgetTeam'
            : e.longMode ? 'budgetTokensLong'
            : 'budgetTokens',
          used: Math.round((e.budgetTokens ?? 0) / 10_000),
          limit: Math.round((e.budgetLimit ?? 0) / 10_000),
        }
      else if (e.stopReason === 'Budget') s.notice = { kind: 'budget' }
      if (e.modelName && state.app) state.app.modelName = e.modelName
      finishRun(s, e.conversationId)
      break
    }
    case 'chat.error': {
      const s = convState(e.conversationId)
      s.notice = { kind: 'error', text: errorText(e.message) }
      finishRun(s, e.conversationId)
      break
    }
    case 'conversation.updated': {
      const i = state.conversations.findIndex((c) => c.id === e.conversation.id)
      if (i >= 0) state.conversations[i] = e.conversation
      else state.conversations.unshift(e.conversation)
      break
    }
    case 'library.changed':
      window.dispatchEvent(new CustomEvent('flyknit:library-changed'))
      break
    case 'files.added':
      state.pending.push(...e.attachments)
      break
    case 'screenshot.taken':
      // 截图提问：开一个新对话，截图作为附件，员工接着打字问
      newConversation()
      state.pending = [e.attachment]
      window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
      break
    case 'shell.request':
      void handleShellRequest(e)
      break
    case 'update.state':
      state.update = { stage: e.stage, version: e.version, notes: e.notes, progress: e.progress, message: e.message }
      break
    case 'app.status':
      if (state.app) {
        state.app.connected = e.connected
        state.app.serverMessage = e.serverMessage
        if (e.modelName) state.app.modelName = e.modelName
        if (e.department !== undefined) state.app.department = e.department
        if (e.owner !== undefined) state.app.owner = e.owner
        // IT 改了安全中心配置后跟着变，不用重启
        if (e.sandboxed !== undefined) state.app.sandboxed = e.sandboxed
        if (e.notifications !== undefined) state.app.notifications = e.notifications
        if (e.notificationSound !== undefined) state.app.notificationSound = e.notificationSound
        if (e.soundEvents !== undefined) state.app.soundEvents = e.soundEvents
        if (e.notificationsLocked !== undefined) state.app.notificationsLocked = e.notificationsLocked
        if (e.soundLocked !== undefined) state.app.soundLocked = e.soundLocked
        if (e.keepAwakeAllowed !== undefined) state.app.keepAwakeAllowed = e.keepAwakeAllowed
        if (e.keepScreenAllowed !== undefined) state.app.keepScreenAllowed = e.keepScreenAllowed
        if (e.contextDetails !== undefined) state.app.contextDetails = e.contextDetails
        if (e.longTasks !== undefined) state.app.longTasks = e.longTasks
        if (e.routerSplit !== undefined) state.app.routerSplit = e.routerSplit
        if (e.teams !== undefined) state.app.teams = e.teams
        if (e.teamCreate !== undefined) state.app.teamCreate = e.teamCreate
        if (e.teamMaxMembers !== undefined) state.app.teamMaxMembers = e.teamMaxMembers
        if (e.developerTools !== undefined) state.app.developerTools = e.developerTools
        if (e.sandboxTasks !== undefined) state.app.sandboxTasks = e.sandboxTasks
        if (e.webSearchEnabled !== undefined) state.app.webSearchEnabled = e.webSearchEnabled
        if (e.deepThinking !== undefined) state.app.deepThinking = e.deepThinking
        if (e.webSearch !== undefined) state.app.webSearch = e.webSearch
        for (const f of features) f.onAppChanged?.()
      }
      break
    case 'tool.ask': {
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        t.state = 'waiting'
        t.ask = { requestId: e.requestId, questions: e.questions ?? [] }
      }
      break
    }
    case 'tool.askResolved': {
      // 回答了、跳过了、任务被停了或等太久：卡片收起来
      const t = convState(e.conversationId).tools[e.callId]
      if (t?.ask || (t && t.state === 'waiting' && !t.confirm)) {
        t.ask = undefined
        if (t.state === 'waiting') t.state = 'running'
      }
      break
    }
    case 'tool.confirmResolved': {
      // 在系统通知里确认或拒绝
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        const bundle = !!t.confirm?.bundle
        t.confirm = undefined
        t.state = e.choice === 'reject' && !bundle ? 'rejected' : 'running'
      }
      break
    }
    case 'sidechat.delta': {
      const item = sideItem(e.requestId)
      if (item) item.content += e.text
      break
    }
    case 'sidechat.done': {
      const item = sideItem(e.requestId)
      if (item) {
        if (!item.content && e.content) item.content = e.content
        item.status = 'done'
      }
      break
    }
    case 'sidechat.error': {
      const item = sideItem(e.requestId)
      if (item) {
        item.status = 'error'
        item.content = item.content ? `${item.content}\n\n（${e.message}）` : e.message
      }
      break
    }
    case 'browser.state':
      state.browser = { active: e.active, url: e.url, title: e.title, action: e.action ?? '', shot: e.shot ?? state.browser.shot }
      if (e.active && !state.rightClosed) state.rightTab = 'browser'
      break
    case 'document.changed':
      showDocument(e.conversationId, e.path)
      break
    case 'terminal.started':
      upsertTerminalRun(e.run)
      // 后台命令（开发服务器之类）一启动就切到终端，员工看得到、能随时停；普通命令只在终端标签里多一条
      if (e.run.background && e.run.conversationId === state.currentId && !state.rightClosed) state.rightTab = 'terminal'
      break
    case 'terminal.output': {
      const run = terminalRun(e.conversationId, e.runId)
      if (run) {
        const out = (run.output ?? '') + e.text
        run.output = out.length > TERMINAL_MAX_CHARS ? out.slice(out.length - TERMINAL_MAX_CHARS) : out
      }
      break
    }
    case 'terminal.ended':
      upsertTerminalRun(e.run)
      break
    case 'runs.changed':
      refreshRunsSoon()
      break
    case 'chat.paused':
      convState(e.conversationId).paused = e.paused
      break
    case 'group.updated':
      // 拆开的几件事有进展：原对话的汇总卡、侧栏（新开的子对话）跟着刷新；全部结束时汇总写进了原对话，重读消息
      void loadGroups(e.conversationId)
      if (e.finished) void reloadMessages(e.conversationId)
      void refreshList()
      refreshRunsSoon()
      break
    case 'task.watchdog':
      // 看门狗提醒 / 停下了一个任务：任务中心跟着刷新
      refreshRunsSoon()
      break
    case 'pr.updated': {
      const list = state.prs[e.conversationId] ?? []
      const i = list.findIndex((w) => w.id === e.watch.id)
      if (i >= 0) list.splice(i, 1, e.watch)
      else list.unshift(e.watch)
      state.prs[e.conversationId] = list
      break
    }
    case 'sandbox.state': {
      const prev = state.sandbox[e.conversationId]
      state.sandbox[e.conversationId] = { ...prev, ...e, on: e.state !== 'off' }
      break
    }
    case 'chat.pending':
      convState(e.conversationId).inputs = e.items
      break
    case 'chat.notice': {
      const s = convState(e.conversationId)
      if (!s.notices.includes(e.text)) s.notices.push(e.text)
      break
    }
    case 'speech.tick': {
      if (state.speech.phase === 'recording') {
        // 响度取较大值再缓慢回落，不然竖条会抖得很难看
        const level = Math.max(e.level, state.speech.level * 0.72)
        state.speech = { phase: 'recording', level, elapsedMs: e.elapsedMs, maxMs: e.maxMs }
      }
      break
    }
    case 'speech.autoStop':
      // 录满上限，自动收尾去识别
      void finishSpeech()
      break
    case 'chat.trace': {
      // 链路要整轮跑完才齐，而回答是边生成边推上来的，所以这里补挂到对应那条回答上
      const s = convState(e.conversationId)
      const target =
        s.messages.find((m) => m.id === e.messageId) ??
        [...s.messages].reverse().find((m) => m.role === 'assistant')
      if (target) target.trace = e.trace
      break
    }
    case 'files.produced': {
      // 产出文件挂到当前这条回答上；第一个能预览的自动在右侧打开
      const s = convState(e.conversationId)
      const last = [...s.messages].reverse().find((m) => m.role === 'assistant')
      if (last) last.outputs = [...(last.outputs ?? []), ...e.files]
      if (state.autoPreview && e.conversationId === state.currentId && !state.preview && !autoPreviewSuppressors.some((f) => f())) {
        // Markdown 文稿由文档画布打开（document.changed），这里不再另开一份只读预览
        const first = e.files.find((f) => f.previewable && f.exists && !/\.(md|markdown)$/i.test(f.path))
        if (first) void openPreview(first)
      }
      break
    }
    case 'context.compacting': {
      const id = e.conversationId
      state.compacting[id] = { percent: e.phase === 'done' ? 100 : e.percent, phase: e.phase, messages: e.messages }
      if (e.phase === 'done') {
        // 进度条跑到 100% 停一下再消失，不然一闪而过看不清
        setTimeout(() => {
          if (state.compacting[id]?.phase === 'done') delete state.compacting[id]
        }, 1200)
      }
      break
    }
    case 'context.usage':
      state.contextUsage[e.conversationId] = e.usage
      break
    case 'context.compacted': {
      const c = state.conversations.find((x) => x.id === e.conversationId)
      if (c) c.summaryUpto = e.uptoMessageId
      if (e.conversationId === state.currentId) toast(i18n.global.t('ui.context.compacted'))
      break
    }
    case 'memory.learned': {
      const n = e.items.length
      if (e.skill) toast(i18n.global.t('ui.memory.learnedSkill', { name: e.skill }))
      else if (n > 0) toast(i18n.global.t('ui.memory.learned', { n }))
      break
    }
    case 'app.openConversation':
      void (async () => {
        if (!state.conversations.some((c) => c.id === e.conversationId)) await refreshList()
        await openConversation(e.conversationId, { restoreView: true })
      })()
      break
    case 'window.state':
      state.maximized = e.maximized
      if (e.fullscreen !== undefined) state.fullscreen = e.fullscreen
      break
    case 'mcp.changed': {
      // 只换那一张卡片：连接、断开、要登录
      const i = state.mcp.findIndex((v) => v.id === e.id)
      if (e.vendor && i >= 0) state.mcp[i] = e.vendor
      else if (e.vendor) state.mcp.push(e.vendor)
      else if (i >= 0) state.mcp.splice(i, 1)
      break
    }
    case 'experts.changed':
      // 管理员发布、下线了专家
      void loadExperts()
      break
    case 'skills.changed':
      // 技能目录被安装、卸载或手动改动，重新注册后刷新界面
      void loadSkills()
      break
    case 'schedules.changed':
      // 定时任务到点运行、状态变化
      if (state.view === 'schedules') void loadSchedules()
      break
    case 'app.focusInput':
      window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
      break
    case 'app.openSettings':
      // 托盘菜单点了「设置」
      state.settingsOpen = true
      break
    case 'app.translate':
      // 划词翻译浮窗里点了「在主窗口继续」
      void translateText(e.text, e.from, e.to)
      break
  }
}

// ---------- 专家派遣 ----------
export function isFinal(status: string): boolean {
  return (SubtaskFinal as string[]).includes(status)
}

function subtaskOf(s: ConversationState, subtaskId: string): SubtaskView | null {
  const callId = s.subtaskCalls[subtaskId]
  return callId ? (s.subtasks[callId] ?? null) : null
}

/** 某个对话里某次 ask_expert 调用对应的专家任务 */
export function subtaskFor(conversationId: string, callId: string): SubtaskView | null {
  return state.byId[conversationId]?.subtasks[callId] ?? null
}

/** 按子任务 ID 找（确认条上要显示是哪位专家、在做哪一步） */
export function subtaskById(conversationId: string, subtaskId: string): SubtaskView | null {
  const s = state.byId[conversationId]
  return s ? subtaskOf(s, subtaskId) : null
}

function ensureSubtask(s: ConversationState, callId: string, subtaskId: string): SubtaskView {
  let v = s.subtasks[callId]
  if (!v || (v.subtaskId && v.subtaskId !== subtaskId && !isFinal(v.status))) {
    // 同一个 callId 换了子任务 ID 只会是宿主重新登记：以新的为准
    v = s.subtasks[callId] = { callId, subtaskId, seq: 0, status: 'running', expert: null, task: '', startedAt: null, step: null, result: null }
  }
  v.subtaskId = subtaskId
  s.subtaskCalls[subtaskId] = callId
  return v
}

/** 专家结束了：它名下还挂着的确认请求都收起来（不然确认条和侧栏会一直显示「等待确认」） */
function settleExpertConfirms(s: ConversationState, subtaskId: string) {
  for (const t of Object.values(s.tools)) {
    if (t.actor?.subtaskId !== subtaskId || (t.state !== 'waiting' && t.state !== 'running')) continue
    t.confirm = undefined
    t.state = 'done'
  }
}

/**
 * 专家事件。规则：
 * 1. 每个子任务内 seq 单调递增，不大于已收到最大值的事件丢掉（重发、乱序）；
 * 2. 已经是终态的子任务，任何非终态事件都不能把它改回「运行中」；
 * 3. 结束事件只要本地还不是终态就收下（即使 seq 不比最大值大）：终态不会再变，丢了它卡片就一直转圈。
 */
function onExpertEvent(e: Extract<HostEvent, { type: 'expert.started' | 'expert.step' | 'expert.finished' }>) {
  const s = convState(e.conversationId)
  const v = ensureSubtask(s, e.callId, e.subtaskId)
  if (isFinal(v.status)) return
  if (e.type !== 'expert.finished' && e.seq <= v.seq) return
  v.seq = Math.max(v.seq, e.seq)
  switch (e.type) {
    case 'expert.started':
      v.expert = e.expert
      v.task = e.task
      v.startedAt = e.startedAt
      break
    case 'expert.step':
      v.step = { kind: e.kind, name: e.name, summary: e.summary, ok: e.ok }
      v.status = e.kind === 'waiting_confirmation' ? 'waiting_confirmation' : 'running'
      break
    case 'expert.finished':
      applySubtaskResult(s, v, e.subtask)
      break
  }
}

function applySubtaskResult(s: ConversationState, v: SubtaskView, dto: SubtaskDto) {
  v.expert = dto.expert
  v.task = dto.task || v.task
  v.startedAt = dto.startedAt || v.startedAt
  if (isFinal(dto.status)) {
    // 列表不带执行记录，详情里要看时再取
    v.result = { ...dto, trace: null }
    v.status = dto.status
    v.step = null
    settleExpertConfirms(s, dto.id)
  } else if (!isFinal(v.status)) {
    v.status = dto.status
  }
}

/** 打开对话、页面重载、一轮结束时向宿主要一次子任务列表，补上没收到的事件 */
export async function restoreSubtasks(conversationId: string) {
  let list: SubtaskDto[]
  try {
    list = await bridge.subtasksList(conversationId)
  } catch {
    // 老版本宿主没有这个调用：卡片按工具调用本身显示
    return
  }
  const s = convState(conversationId)
  for (const dto of list ?? []) {
    if (!dto?.callId || !dto.id) continue
    const v = ensureSubtask(s, dto.callId, dto.id)
    // 本地已是终态的不动；本地还在跑而宿主说结束了，以宿主为准
    if (isFinal(v.status)) continue
    applySubtaskResult(s, v, dto)
  }
}

/** 打开专家任务详情 */
export function openSubtaskDetail(dto: SubtaskDto) {
  state.subtaskDetail = dto
}

/** 从历史消息恢复工具卡片 */
function rebuildTools(messages: UiMessage[]): Record<string, ToolActivity> {
  const tools: Record<string, ToolActivity> = {}
  for (const m of messages) {
    for (const c of m.toolCalls ?? []) {
      tools[c.id] = { callId: c.id, name: c.name, summary: summarize(c.name, c.arguments), args: c.arguments, risk: 'auto', state: 'done' }
    }
    if (m.role === 'tool' && m.toolCallId && tools[m.toolCallId]) {
      const t = tools[m.toolCallId]
      t.output = m.content
      if (m.content.startsWith('已被安全策略阻止')) t.state = 'blocked'
      else if (m.content.startsWith('用户拒绝')) t.state = 'rejected'
      else if (/^(错误|执行失败|文件不存在|目录不存在|路径不存在)/.test(m.content) || /^.{1,40} 调用失败：/.test(m.content)) t.state = 'failed'
    }
  }
  return tools
}

function summarize(name: string, args: string): string {
  try {
    const a = JSON.parse(args)
    if (name.startsWith('mcp__')) return mcpArgsPreview(a)
    return a.command ?? a.path ?? a.name ?? a.fact ?? ''
  } catch {
    return ''
  }
}

/** MCP 工具卡片上那一行：前三个简单参数「键：值」，和宿主 McpTool.Describe 同一个写法 */
export function mcpArgsPreview(a: unknown): string {
  if (!a || typeof a !== 'object' || Array.isArray(a)) return ''
  const parts: string[] = []
  for (const [k, v] of Object.entries(a as Record<string, unknown>)) {
    const value =
      typeof v === 'string' ? v : typeof v === 'number' || typeof v === 'boolean' ? String(v) : Array.isArray(v) ? i18n.global.t('ui.common.items', { n: v.length }) : v ? '{…}' : ''
    if (!value) continue
    parts.push(`${k}：${value.length > 60 ? value.slice(0, 60) + '…' : value}`)
    if (parts.length === 3) break
  }
  return parts.join('，')
}

/** 卡片上的厂商信息（图标、名字、工具标题），不是 MCP 工具返回 null */
export function mcpToolInfo(name: string) {
  const m = /^mcp__(.+?)__(.+)$/.exec(name)
  if (!m) return null
  const vendor = state.mcp.find((v) => v.id === m[1])
  const tool = vendor?.tools.find((x) => x.name === m[2])
  return { id: m[1], vendor: vendor?.name ?? m[1], icon: vendor?.icon ?? '', tool: tool?.title || m[2], readOnly: tool?.readOnly ?? false }
}
