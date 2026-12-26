<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Activity, Archive, ArrowDown, Brain, Info, Check, ChevronRight, ChevronUp, Clock, FilePen, GitBranch, ListChecks, Copy, Cpu, FileText, ImageIcon, Loader2, OctagonAlert, Pencil, RefreshCw, RotateCcw, Share2, Square, ThumbsDown, ThumbsUp, Volume2 } from '@lucide/vue'
import { share, startShare } from '../features/share/store'
import { readAloud, readAloudSupported, toggleReading } from '../features/readaloud/store'
import { afterThumbsDown, outcomes } from '../features/outcomes/store'
import OutcomeReasons from '../features/outcomes/OutcomeReasons.vue'
import { renderMarkdown, stripToolMarkup } from '../markdown'
import { bridge } from '../bridge'
import { useRichBlocks } from '../render/useRichBlocks'
import { changesForAnswer, current, currentState, editAndResend, forkConversation, mcpToolLabel, openChanges, openAttachment, openConversation, openTrace, regenerate, setFeedback, state } from '../store'
import type { OutputFile, UiMessage } from '../types'
import RefHoverCard from './RefHoverCard.vue'
import ToolCard from './ToolCard.vue'
import { restoreCheckpoint, turnsSince } from '../features/code/store'
import LiveDraft from './LiveDraft.vue'
import LiveTools from './LiveTools.vue'
import { assistantIdentity, toolCard } from '../toolCards'
import ExpertTaskCard from './ExpertTaskCard.vue'
import SuggestionCard from './SuggestionCard.vue'
import { AskExpertTool, SpawnAgentTool, isSubtaskTool } from '../subtasks'
import OutputFiles from './OutputFiles.vue'
import ProcessImages from './ProcessImages.vue'
import { isImagePath, type GalleryImage } from '../imageGallery'
import { snippet } from '../pasted'
import { formatSize } from '../library'
import ConversationNavigator from '../features/navigator/ConversationNavigator.vue'

const { t, te } = useI18n()
const scroller = ref<HTMLElement>()
const copiedId = ref<string | null>(null)
const stick = ref(true)

const s = computed(() => currentState.value)
/** 一句话拆开、还没轮到的那几件：打开时不是一片空白，说清楚在排队、前面做完会自动开始 */
const queued = computed(() => (current.value ? state.queued[current.value.id] : undefined))
const isTranslate = computed(() => current.value?.mode === 'translate')

/** 隐藏 tool 消息（结果显示在工具卡片里）和空的 assistant 消息 */
const visible = computed(() =>
  (s.value?.messages ?? []).filter(
    (m) => m.role !== 'tool' && !(m.role === 'assistant' && !m.content.trim() && !(m.toolCalls?.length ?? 0)),
  ),
)

/** 尚未挂到任何消息上的工具（宿主先发 tool.started 时的兜底显示） */
const orphanTools = computed(() => {
  const st = s.value
  if (!st) return []
  const referenced = new Set(st.messages.flatMap((m) => (m.toolCalls ?? []).map((c) => c.id)))
  // 专家执行时请求确认的那一步只用来驱动确认条，显示在专家任务卡片里，不单独画
  return Object.values(st.tools).filter((t) => !referenced.has(t.callId) && !t.actor)
})

/** 模板只读这个布尔值：工具来来去去时列表不重画（工具卡在 LiveTools 里画） */
const hasOrphans = computed(() => orphanTools.value.length > 0)

const waiting = computed(() => Object.values(s.value?.tools ?? {}).some((t) => t.state === 'waiting'))
/** 专家正在跑：专家任务卡片自己有进度，不再另外显示三个点 */
const expertRunning = computed(() => Object.values(s.value?.tools ?? {}).some((t) => isSubtaskTool(t.name) && t.state === 'running'))
const busy = computed(() => s.value?.busy ?? false)
// 这一轮已经用了多少：员工最后一句话之后，每次调模型的输入 + 输出（派出去的专家不算在里面，所以是「约」）
const runUsage = computed(() => {
  const list = s.value?.messages ?? []
  let tokens = 0
  let steps = 0
  for (let i = list.length - 1; i >= 0 && list[i].role !== 'user'; i--) {
    const m = list[i]
    if (m.role !== 'assistant' || !m.promptTokens) continue
    tokens += m.promptTokens + (m.completionTokens ?? 0)
    steps++
  }
  return { tokens, steps }
})
function wanOf(n: number) {
  return (n / 10_000).toFixed(n >= 1_000_000 ? 0 : n >= 10_000 ? 1 : 2)
}
function kOf(n: number) {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1)}M`
  return n >= 1000 ? `${Math.round(n / 1000)}K` : String(n)
}
// 流式字块每来一段，下面这几个算出来的值大多不变：模板只读它们，整个列表就不会跟着重画（字本身在 LiveDraft 里画）
const hasDraftText = computed(() => !!stripToolMarkup(s.value?.draft?.content ?? ''))
const hasDraftContent = computed(() => !!s.value?.draft?.content)
const hasReasoning = computed(() => !!s.value?.draft?.reasoning)

/** 一轮回答的最终消息（有内容、没有工具调用）才显示复制、评价按钮 */
// 把回答里的 mermaid / dot / chart 代码块画出来；内容变了就重画
useRichBlocks(scroller, () => [visible.value.map((m) => m.id + m.content.length).join(), s.value?.draft?.content?.length ?? 0])

/** 链路芯片上只显示总耗时，细节在弹窗里 */
function traceSeconds(json: string | null | undefined): string {
  try {
    const ms = (JSON.parse(json ?? '{}') as { durationMs?: number }).durationMs ?? 0
    // 统一保留一位小数（950ms → 1.0）；很短但不是 0 的至少显示 0.1
    return (ms > 0 && ms < 100 ? 0.1 : Math.max(0, ms) / 1000).toFixed(1)
  } catch {
    return '0'
  }
}

/** 这类对话里助手消息上方的身份（团队对话：「队长 · 主助手」） */
const identity = computed(() => assistantIdentity(current.value))

/** 工具调用的结果：还在跑的取不到；跑完的先看这一轮的工具状态，再看存下来的工具消息 */
function toolOutput(callId: string): string {
  const st = s.value
  if (!st) return ''
  const live = st.tools[callId]
  if (live) return live.state === 'running' || live.state === 'waiting' ? '' : (live.output ?? '')
  return st.messages.find((m) => m.role === 'tool' && m.toolCallId === callId)?.content ?? ''
}

const isAnswer = (m: UiMessage) => m.role === 'assistant' && !!m.content.trim() && !(m.toolCalls?.length)
/** 最后一条回答：显示“重新生成”，并且按钮常驻显示 */
const lastAnswerId = computed(() => {
  const list = visible.value
  const last = list[list.length - 1]
  return last && isAnswer(last) ? last.id : null
})

// ---------- 模型与 token 用量 ----------
const fmt = new Intl.NumberFormat()

/** 一轮回答（从上一条用户消息之后到这条回答）的模型和 token 合计 */
function turnUsage(m: UiMessage) {
  const list = s.value?.messages ?? []
  const end = list.indexOf(m)
  if (end < 0) return null
  let prompt = 0
  let completion = 0
  let model = m.modelName ?? ''
  for (let i = end; i >= 0 && list[i].role !== 'user'; i--) {
    const x = list[i]
    if (x.role !== 'assistant') continue
    prompt += x.promptTokens ?? 0
    completion += x.completionTokens ?? 0
    if (!model && x.modelName) model = x.modelName
  }
  if (!model && prompt + completion === 0) return null
  return { model, prompt, completion, total: prompt + completion }
}

function usageTitle(u: { prompt: number; completion: number }) {
  return t('ui.usage.detail', { prompt: fmt.format(u.prompt), completion: fmt.format(u.completion) })
}

// ---------- 过程折叠 ----------
/**
 * 一轮做完后，最终回答之前的过程（中间说明、工具卡片、专家卡片）收成一行摘要，点开再看。
 * 还在跑的那一轮、没有最终回答（停了、出错）的、有步骤在等确认的，照常全部显示。
 */
interface Fold {
  key: string
  ids: Set<string>
  steps: number
  problems: number
  labels: string[]
  seconds: string | null
  outputs: OutputFile[]
  /** 这一轮 AI 看过的图片（工具结果里存下来的截图、读过的图片）和生成的图片：摘要行右边的缩略图 */
  images: GalleryImage[]
  /** 收起来的过程里 AI 建议的新任务：卡片照样露在外面，不能被折叠藏掉 */
  suggestions: { id: string; arguments: string }[]
}

const expanded = ref(new Set<string>())

function toolLabel(name: string) {
  return mcpToolLabel(name) ?? (te(`tool.names.${name}`) ? t(`tool.names.${name}`) : name)
}

const folds = computed(() => {
  const st = s.value
  const byId = new Map<string, Fold>()
  if (!st || isTranslate.value) return byId
  const list = visible.value
  let start = 0
  while (start < list.length) {
    let end = start
    if (list[start].role === 'user') end++
    const from = end
    while (end < list.length && list[end].role !== 'user') end++
    // [from, end) 是这一轮的助手消息
    const turn = list.slice(from, end)
    start = end
    const lastTurn = end >= list.length
    if (turn.length < 2 || (lastTurn && st.busy)) continue
    const answer = turn[turn.length - 1]
    if (!isAnswer(answer)) continue
    const process = turn.slice(0, -1)
    const calls = process.flatMap((m) => m.toolCalls ?? [])
    if (calls.length === 0) continue
    // 功能模块的卡（团队计划、团队报告）是给员工看的内容，不折进「已完成 N 步」
    if (calls.some((c) => toolCard(c.name))) continue
    const tools = calls.map((c) => st.tools[c.id])
    if (tools.some((x) => x && (x.state === 'waiting' || x.state === 'running'))) continue
    const labels: string[] = []
    for (const c of calls) {
      if (c.name === 'update_plan' || c.name === 'memory_write' || c.name === 'suggest_task') continue
      const l = c.name === AskExpertTool ? t('ui.fold.expert') : c.name === SpawnAgentTool ? t('ui.fold.subagent') : toolLabel(c.name)
      if (!labels.includes(l)) labels.push(l)
    }
    const fold: Fold = {
      key: process[0].id,
      ids: new Set(process.map((m) => m.id)),
      steps: calls.length,
      problems: tools.filter((x) => x && ['failed', 'blocked', 'rejected'].includes(x.state)).length,
      labels,
      seconds: answer.trace ? traceSeconds(answer.trace) : null,
      outputs: process.flatMap((m) => m.outputs ?? []),
      images: turnImages(st.messages, new Set(calls.map((c) => c.id)), process.flatMap((m) => m.outputs ?? [])),
      suggestions: calls.filter((c) => c.name === 'suggest_task').map((c) => ({ id: c.id, arguments: c.arguments })),
    }
    for (const m of process) byId.set(m.id, fold)
  }
  return byId
})

/** 这一轮的图片：工具结果带的图片附件（按调用顺序）+ 生成的图片文件，同一个文件只算一次 */
function turnImages(all: UiMessage[], callIds: Set<string>, outputs: OutputFile[]): GalleryImage[] {
  const out: GalleryImage[] = []
  const seen = new Set<string>()
  const add = (path: string, name: string) => {
    const key = path.toLowerCase()
    if (!path || seen.has(key)) return
    seen.add(key)
    out.push({ path, name: name || path.split(/[\\/]/).pop() || path })
  }
  for (const m of all) {
    if (m.role !== 'tool' || !m.toolCallId || !callIds.has(m.toolCallId)) continue
    for (const a of m.attachments ?? []) if (a.mime?.startsWith('image/') && a.localPath) add(a.localPath, a.fileName)
  }
  for (const f of outputs) if (f.exists !== false && isImagePath(f.path)) add(f.path, f.name)
  return out
}

/** 这条消息被折叠起来了（不画）；摘要行画在每段过程的第一条消息的位置 */
function folded(m: UiMessage) {
  const f = folds.value.get(m.id)
  return !!f && !expanded.value.has(f.key)
}

function toggleFold(key: string) {
  const next = new Set(expanded.value)
  if (next.has(key)) next.delete(key)
  else next.add(key)
  expanded.value = next
}

/**
 * 别处要定位某次工具调用（编码模式任务看板里点了一个子代理）：它在折叠的「已完成 N 步」里就先展开，再滚过去、闪一下。
 * 用通用的窗口事件（detail 是 callId），消息列表不认识具体功能。
 */
function revealCall(e: Event) {
  const callId = (e as CustomEvent<string>).detail
  const m = s.value?.messages.find((x) => x.toolCalls?.some((c) => c.id === callId))
  const f = m ? folds.value.get(m.id) : undefined
  if (f && !expanded.value.has(f.key)) toggleFold(f.key)
  void nextTick(() =>
    requestAnimationFrame(() => {
      const el = document.querySelector<HTMLElement>(`[data-call-id="${CSS.escape(callId)}"]`)
      if (!el) return
      stick.value = false // 定位到这一步，别再被拉回底部
      el.scrollIntoView({ block: 'center', behavior: 'smooth' })
      el.classList.add('flash')
      window.setTimeout(() => el.classList.remove('flash'), 1400)
    }),
  )
}
window.addEventListener('flyknit:reveal-call', revealCall)
onBeforeUnmount(() => window.removeEventListener('flyknit:reveal-call', revealCall))

function foldText(f: Fold) {
  const names = f.labels.slice(0, 3).join(t('ui.fold.sep')) + (f.labels.length > 3 ? t('ui.fold.more') : '')
  return t('ui.fold.summary', { n: f.steps, names })
}

/** 较早对话已压缩时，在摘要覆盖的最后一条消息后显示分隔线 */
const summaryUpto = computed(() => current.value?.summaryUpto ?? null)
function compactedAfter(m: UiMessage, i: number) {
  if (!summaryUpto.value) return false
  if (m.id === summaryUpto.value) return true
  // 摘要覆盖到的是工具消息（列表中隐藏）时，显示在它之前最后一条可见消息后面
  const list = s.value?.messages ?? []
  const at = list.findIndex((x) => x.id === summaryUpto.value)
  if (at < 0) return false
  const next = visible.value[i + 1]
  const mi = list.indexOf(m)
  const ni = next ? list.indexOf(next) : list.length
  return mi < at && at < ni
}

/** 分隔线上「查看摘要」：AI 现在凭的是哪份摘要（只读）。null = 收起；换对话、摘要换了都收起 */
const summaryShown = ref<string | null>(null)
async function toggleSummary() {
  if (summaryShown.value !== null) {
    summaryShown.value = null
    return
  }
  const id = current.value?.id
  if (!id) return
  summaryShown.value = (await bridge.contextSummary(id)) ?? ''
}
watch(() => [current.value?.id, summaryUpto.value], () => (summaryShown.value = null))

// ---------- 编辑用户消息 ----------
const editingId = ref<string | null>(null)
const editText = ref('')
const editBox = ref<HTMLTextAreaElement[]>()

function startEdit(m: UiMessage) {
  if (busy.value) return
  editingId.value = m.id
  editText.value = m.content
  void nextTick(() => {
    const el = editBox.value?.[0]
    if (!el) return
    el.focus()
    el.setSelectionRange(el.value.length, el.value.length)
    autosize(el)
  })
}

function cancelEdit() {
  editingId.value = null
}

async function submitEdit(m: UiMessage) {
  const text = editText.value.trim()
  if (!text) return
  editingId.value = null
  if (text === m.content.trim()) return
  stick.value = true
  await editAndResend(m.id, text)
}

function onEditKey(e: KeyboardEvent, m: UiMessage) {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
    e.preventDefault()
    void submitEdit(m)
  } else if (e.key === 'Escape') {
    cancelEdit()
  }
}

function autosize(el: HTMLTextAreaElement) {
  el.style.height = 'auto'
  el.style.height = `${Math.min(el.scrollHeight, 320)}px`
}

async function onRegenerate() {
  stick.value = true
  await regenerate()
}

/**
 * 长对话只画最近的这些条，更早的点「显示更早的」再画。
 * 长任务跑几千步时，几千条消息全挂在页面上，每来一步都要重排整页，越跑越卡（还会拖慢整台电脑的界面合成）。
 * 一轮做完折叠起来的那组不从中间切开：起点落在组中间时往前挪到组的开头。
 */
const PAGE = 150
const limit = ref(PAGE)
watch(
  () => state.currentId,
  () => (limit.value = PAGE),
)
const start = computed(() => {
  const list = visible.value
  let at = Math.max(0, list.length - limit.value)
  const fold = at > 0 ? folds.value.get(list[at].id) : undefined
  if (fold && fold.key !== list[at].id) {
    const head = list.findIndex((m) => m.id === fold.key)
    if (head >= 0 && head < at) at = head
  }
  return at
})
const windowed = computed(() => (start.value > 0 ? visible.value.slice(start.value) : visible.value))
async function showEarlier() {
  const el = scroller.value
  const before = el?.scrollHeight ?? 0
  stick.value = false // 在看更早的内容：不跟到底
  limit.value += PAGE
  await nextTick()
  // 保持当前看的位置不跳：新画出来的内容加在上面
  if (el) el.scrollTop += el.scrollHeight - before
}

/**
 * 对话导航（features/navigator）找消息：已经画出来的直接给元素；在收起来的「已完成 N 步」里就落到那一行。
 */
function resolveMessage(id: string): HTMLElement | null {
  const box = scroller.value
  if (!box) return null
  const f = folds.value.get(id)
  const target = f && !expanded.value.has(f.key) ? f.key : id
  return box.querySelector<HTMLElement>(`[data-mid="${CSS.escape(target)}"]`)
}
/** 导航要跳到还没画出来的消息（在「显示更早的」前面）：先多画一些，画好了再给元素；跳过去后不再跟到底 */
async function revealMessage(id: string): Promise<HTMLElement | null> {
  stick.value = false
  const idx = visible.value.findIndex((m) => m.id === id)
  if (idx >= 0 && idx < start.value) {
    const el = scroller.value
    const before = el?.scrollHeight ?? 0
    limit.value = visible.value.length - idx
    await nextTick()
    // 同「显示更早的」：新画出来的加在上面，先保持当前看的位置不跳，再由导航平滑滚过去
    if (el) el.scrollTop += el.scrollHeight - before
    await new Promise((r) => requestAnimationFrame(r))
  }
  return resolveMessage(id)
}

function isContinuation(i: number) {
  return i > 0 && visible.value[i - 1].role === 'assistant' && visible.value[i].role === 'assistant'
}

/** 点了「回到底部」正在平滑滚动：这期间的滚动事件不算用户往上翻 */
let jumping = false
let jumpTimer: ReturnType<typeof setTimeout> | undefined

/**
 * 只有员工自己滚（滚轮、触摸、键盘、拖滚动条）才让列表不再跟到底。
 * 以前每个滚动事件都重新判断「离底部近不近」：打开对话时消息、代码块、图片是陆续画出来的，
 * 内容一变高就判成「往上翻了」，停在中间要点向下箭头；员工发新消息时也因此不滚到底。
 */
let userScrollAt = 0
let pointerAt = 0
function markUserScroll() {
  userScrollAt = Date.now()
}
function markPointer() {
  pointerAt = userScrollAt = Date.now()
}

function onScroll() {
  const el = scroller.value
  if (!el || jumping) return
  const near = el.scrollHeight - el.scrollTop - el.clientHeight < 80
  if (near) stick.value = true
  else if (Date.now() - userScrollAt < 800) stick.value = false
}

function toBottom() {
  const el = scroller.value
  if (el) el.scrollTop = el.scrollHeight
}

/**
 * 跟到底的时候，内容后来变高（Markdown、代码高亮、图表、图片陆续画好，展开了一步）也补滚到底。
 * 员工刚在列表里点过（展开上面某一步）就先不拉，免得点的东西被拉走。
 */
let resizeObserver: ResizeObserver | undefined
let childObserver: MutationObserver | undefined
function observeContent(el: HTMLElement) {
  resizeObserver = new ResizeObserver(() => {
    if (stick.value && !jumping && Date.now() - pointerAt > 800) toBottom()
  })
  const watchChildren = () => {
    resizeObserver?.disconnect()
    resizeObserver?.observe(el)
    for (const child of Array.from(el.children)) resizeObserver?.observe(child)
  }
  watchChildren()
  childObserver = new MutationObserver(watchChildren)
  childObserver.observe(el, { childList: true })
}
watch(scroller, (el) => {
  resizeObserver?.disconnect()
  childObserver?.disconnect()
  if (el) observeContent(el)
}, { immediate: true })
// 焦点不在列表里时按 PageUp / Home 这类键，页面也会滚：同样算员工自己滚
const ScrollKeys = new Set(['PageUp', 'PageDown', 'Home', 'End', 'ArrowUp', 'ArrowDown', ' '])
function onDocKey(e: KeyboardEvent) {
  if (ScrollKeys.has(e.key)) markUserScroll()
}
document.addEventListener('keydown', onDocKey, true)
onBeforeUnmount(() => {
  resizeObserver?.disconnect()
  childObserver?.disconnect()
  document.removeEventListener('keydown', onDocKey, true)
})

/** 往上翻看历史时输入框上方那个圆按钮：平滑滚回底部，之后继续跟着新内容走 */
function jumpToBottom() {
  const el = scroller.value
  if (!el) return
  jumping = true
  stick.value = true
  el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' })
  clearTimeout(jumpTimer)
  jumpTimer = setTimeout(() => {
    jumping = false
    // 滚动途中又来了新内容，补到真正的底部
    el.scrollTo({ top: el.scrollHeight })
  }, 500)
}

// 打开（切换到）一个对话：从底部开始看，读出消息、内容画完的过程中一直跟着
watch(
  () => state.currentId,
  async () => {
    stick.value = true
    await nextTick()
    toBottom()
  },
  { immediate: true },
)

// 员工自己发了一条（或插话、改了重发）：不管刚才翻到哪，立刻回到底部
const lastUserId = computed(() => {
  const list = visible.value
  for (let i = list.length - 1; i >= 0; i--) if (list[i].role === 'user') return list[i].id
  return null
})
watch(lastUserId, async (id, old) => {
  if (!id || !old || id === old) return
  stick.value = true
  await nextTick()
  toBottom()
})

watch(
  () => [visible.value.length, s.value?.draft?.content.length, s.value?.draft?.reasoning.length, s.value?.loaded, waiting.value],
  async (n, o) => {
    const newConfirm = n[4] && !(o && o[4])
    if (!stick.value && !newConfirm) return
    if (newConfirm) stick.value = true
    await nextTick()
    toBottom()
  },
)

/** 👎：照常记评价；IT 打开了效果排行时再问一句哪里不好（features/outcomes） */
async function onThumbsDown(m: UiMessage) {
  await setFeedback(m, -1)
  void afterThumbsDown(m.id, m.feedback === -1)
}

async function copy(m: UiMessage | { id: string; content: string }) {
  await navigator.clipboard.writeText(stripToolMarkup(m.content))
  copiedId.value = m.id
  setTimeout(() => (copiedId.value = null), 1500)
}

/** 代码块复制按钮（markdown 渲染出的 HTML 中） */
async function onContentClick(e: MouseEvent) {
  const btn = (e.target as HTMLElement).closest('[data-copy]') as HTMLElement | null
  if (!btn) return
  const code = btn.closest('pre')?.querySelector('code')?.textContent ?? ''
  await navigator.clipboard.writeText(code)
  btn.textContent = t('message.copied')
  setTimeout(() => (btn.textContent = t('message.copy')), 1500)
}

const isImage = (mime: string) => mime.startsWith('image/')
</script>

<template>
  <div
    ref="scroller"
    class="scroller"
    @scroll="onScroll"
    @wheel.passive="markUserScroll"
    @touchmove.passive="markUserScroll"
    @keydown="markUserScroll"
    @pointerdown="markPointer"
  >
    <!-- 左边的对话导航：细横线，鼠标移上去浮出目录（features/navigator） -->
    <ConversationNavigator v-if="s && s.loaded && visible.length" :scroller="scroller" :resolve="resolveMessage" :reveal="revealMessage" />
    <!-- 打开旧对话、消息还没读出来：先画出对话的样子，避免一片白 -->
    <div v-if="s && !s.loaded && s.messages.length === 0" class="column" aria-busy="true">
      <div v-if="s.loadError" class="load-error">
        <OctagonAlert :size="18" />
        <p>{{ t('ui.chat.loadFailed', { msg: s.loadError }) }}</p>
        <button type="button" class="btn" @click="current && openConversation(current.id)">{{ t('ui.common.retry') }}</button>
      </div>
      <div v-else class="skel-chat" aria-hidden="true">
        <template v-for="i in 2" :key="i">
          <div class="skel-user"><span class="skel" :style="{ width: i === 1 ? '46%' : '32%', height: '40px', borderRadius: '14px' }" /></div>
          <div class="skel-assistant">
            <span class="skel line lg" style="width: 92%" />
            <span class="skel line lg" style="width: 86%" />
            <span class="skel line lg" style="width: 64%" />
            <span v-if="i === 1" class="skel" style="width: 58%; height: 54px; border-radius: 10px" />
          </div>
        </template>
      </div>
    </div>
    <div v-else-if="s && queued && s.messages.length === 0" class="column">
      <div class="queued-wait" role="status">
        <Clock :size="40" class="queued-icon" />
        <strong>{{ t('ui.router.queuedTitle') }}</strong>
        <p>{{ t('ui.router.queuedText', { parent: queued.parentTitle || t('ui.tasks.untitled'), index: queued.index, total: queued.total }) }}</p>
        <button type="button" class="btn" @click="openConversation(queued.parentId)">{{ t('ui.router.viewSummary') }}</button>
      </div>
    </div>
    <div v-else-if="s" class="column" @click="onContentClick">
      <button v-if="start > 0" type="button" class="earlier" @click="showEarlier">
        <ChevronUp :size="14" /> {{ t('message.showEarlier', { n: start }) }}
      </button>
      <template v-for="(m, j) in windowed" :key="m.id">
        <!-- 用户消息 -->
        <div v-if="m.role === 'user'" class="user" :class="{ editing: editingId === m.id }" :data-mid="m.id">
          <div v-if="m.attachments?.length" class="files">
            <template v-for="a in m.attachments" :key="a.localPath">
              <!-- 粘贴的长文本：一张小卡片，点开看全文 -->
              <button v-if="a.pasted" type="button" class="paste-card" :title="t('ui.paste.view')" @click="openAttachment(a)">
                <span class="paste-name">{{ a.fileName }}</span>
                <span v-if="a.pasteText" class="paste-snippet">{{ snippet(a.pasteText, 120) }}</span>
                <span class="paste-foot"><span class="paste-badge">{{ t('ui.paste.badge') }}</span>{{ formatSize(a.size) }}</span>
              </button>
              <button v-else type="button" class="file" :title="a.localPath" @click="openAttachment(a)">
                <img v-if="a.preview" :src="a.preview" alt="" />
                <component :is="isImage(a.mime) ? ImageIcon : FileText" v-else :size="16" />
                <span>{{ a.fileName }}</span>
              </button>
            </template>
          </div>
          <div v-if="editingId === m.id" class="edit-card">
            <textarea
              ref="editBox"
              v-model="editText"
              rows="1"
              @input="autosize($event.target as HTMLTextAreaElement)"
              @keydown="onEditKey($event, m)"
            />
            <div class="edit-actions">
              <span class="edit-hint">{{ t('ui.edit.hint') }}</span>
              <button type="button" class="btn" @click="cancelEdit">{{ t('ui.edit.cancel') }}</button>
              <button type="button" class="btn primary" :disabled="!editText.trim()" @click="submitEdit(m)">{{ t('ui.edit.send') }}</button>
            </div>
          </div>
          <template v-else>
            <div v-if="m.content" class="bubble">{{ m.content }}</div>
            <div class="actions user-actions">
              <button type="button" class="icon-btn" :title="t('message.copy')" @click.stop="copy(m)">
                <component :is="copiedId === m.id ? Check : Copy" :size="15" />
              </button>
              <button type="button" class="icon-btn" :title="t('ui.edit.title')" :disabled="busy" @click.stop="startEdit(m)">
                <Pencil :size="15" />
              </button>
              <!-- 恢复到这里：把这条消息之后 AI 改过的文件都还原（features/code，参照 Cursor 的 Restore Checkpoint） -->
              <button
                v-if="current && turnsSince(current.id, m.id).length"
                type="button"
                class="icon-btn"
                :title="t('ui.code.restoreHere')"
                :disabled="busy"
                @click.stop="restoreCheckpoint(current!.id, m.id, (n) => t('ui.code.restoreConfirm', { n }), (n) => t('ui.code.restored', { n }))"
              >
                <RotateCcw :size="15" />
              </button>
            </div>
          </template>
        </div>

        <!-- 一轮做完后的过程：一行摘要，点开看每一步 -->
        <template v-else-if="folds.get(m.id)">
          <template v-for="f in [folds.get(m.id)!]" :key="'fold' + f.key">
            <div v-if="f.key === m.id" class="fold-row" :data-mid="f.key">
            <button
              type="button"
              class="fold"
              :class="{ open: expanded.has(f.key) }"
              :aria-expanded="expanded.has(f.key)"
              @click="toggleFold(f.key)"
            >
              <ListChecks :size="14" />
              <span class="fold-text">{{ foldText(f) }}</span>
              <span v-if="f.problems" class="fold-bad">{{ t('ui.fold.problems', { n: f.problems }) }}</span>
              <span v-if="f.seconds" class="fold-time">{{ t('ui.fold.seconds', { s: f.seconds }) }}</span>
              <ChevronRight :size="14" class="chev" />
            </button>
            <ProcessImages v-if="f.images.length" :images="f.images" class="fold-images" />
            </div>
            <OutputFiles v-if="f.key === m.id && !expanded.has(f.key) && f.outputs.length" :files="f.outputs" />
            <template v-if="f.key === m.id && !expanded.has(f.key)">
              <SuggestionCard v-for="sg in f.suggestions" :key="sg.id" :call-id="sg.id" :args="sg.arguments" :conversation-id="current!.id" />
            </template>
          </template>
        </template>
        <!-- 助手消息 -->
        <div v-if="m.role !== 'user' && !folded(m)" class="assistant" :data-mid="m.id" :class="{ cont: isContinuation(start + j), translation: isTranslate, 'in-fold': folds.has(m.id) }">
          <details v-if="m.sources?.length" class="sources">
            <summary>{{ t('message.searched', { n: m.sources.length }) }} <ChevronRight :size="14" class="chev" /></summary>
            <a v-for="(src, si) in m.sources" :key="si" class="source" :href="src.url" target="_blank" rel="noopener">{{ src.title || src.url }}</a>
          </details>
          <details v-if="m.reasoning" class="reasoning">
            <summary><Brain :size="14" /> {{ t('message.thinking') }} <ChevronRight :size="14" class="chev" /></summary>
            <p>{{ m.reasoning }}</p>
          </details>
          <div v-if="identity && !isContinuation(start + j)" class="who">
            <span class="who-av">{{ identity.initial }}</span>
            <span>{{ identity.label }}</span>
          </div>
          <div v-if="stripToolMarkup(m.content).trim()" class="md" v-html="renderMarkdown(stripToolMarkup(m.content))" />
          <template v-for="c in m.toolCalls ?? []" :key="c.id">
            <!-- 功能模块自己的卡（toolCards.ts）：团队的分工计划卡、团队报告卡 -->
            <component
              :is="toolCard(c.name)"
              v-if="toolCard(c.name)"
              :name="c.name"
              :call-id="c.id"
              :args="c.arguments"
              :conversation-id="current!.id"
              :output="toolOutput(c.id)"
            />
            <!-- 派给专家的子任务：专门的卡片，显示专家在做什么、交回了什么 -->
            <!-- AI 建议的新任务：卡片，员工点了才开始 -->
            <SuggestionCard v-else-if="c.name === 'suggest_task'" :call-id="c.id" :args="c.arguments" :conversation-id="current!.id" />
            <ExpertTaskCard
              v-else-if="isSubtaskTool(c.name)"
              :tool="s.tools[c.id] ?? { callId: c.id, name: c.name, summary: '', args: c.arguments, risk: 'auto', state: 'done' }"
              :conversation-id="current!.id"
            />
            <ToolCard
              v-else
              v-show="s.tools[c.id]"
              :tool="s.tools[c.id] ?? { callId: c.id, name: c.name, summary: '', risk: 'auto', state: 'done' }"
              :conversation-id="current!.id"
            />
          </template>
          <OutputFiles v-if="m.outputs?.length" :files="m.outputs" />
          <div v-if="isAnswer(m) && !(busy && m.id === lastAnswerId)" class="actions" :class="{ pinned: m.id === lastAnswerId }">
            <button type="button" class="icon-btn" :title="t('message.copy')" @click.stop="copy(m)">
              <component :is="copiedId === m.id ? Check : Copy" :size="15" />
            </button>
            <!-- 朗读（features/readaloud）：IT 配了朗读模型时走线上语音，否则用这台电脑的系统语音；再点一下停 -->
            <button
              v-if="readAloudSupported"
              type="button"
              class="icon-btn"
              :class="{ on: readAloud.id === m.id }"
              :title="readAloud.id === m.id ? (readAloud.loading ? t('ui.readAloud.loading') : t('ui.readAloud.stop')) : t('ui.readAloud.start')"
              :aria-pressed="readAloud.id === m.id"
              @click.stop="toggleReading(m.id, m.content)"
            >
              <Loader2 v-if="readAloud.id === m.id && readAloud.loading" :size="15" class="spin" />
              <!-- 正在读：音波动画（几根竖条高低起伏）；鼠标移上去换成「停止」方块 -->
              <template v-else-if="readAloud.id === m.id">
                <span class="wave" aria-hidden="true"><i /><i /><i /><i /></span>
                <Square :size="15" class="wave-stop" />
              </template>
              <Volume2 v-else :size="15" />
            </button>
            <button
              type="button"
              class="icon-btn"
              :class="{ on: m.feedback === 1 }"
              :title="t('ui.feedback.up')"
              :aria-pressed="m.feedback === 1"
              @click.stop="setFeedback(m, 1)"
            >
              <ThumbsUp :size="15" />
            </button>
            <button
              type="button"
              class="icon-btn"
              :class="{ on: m.feedback === -1 }"
              :title="t('ui.feedback.down')"
              :aria-pressed="m.feedback === -1"
              @click.stop="onThumbsDown(m)"
            >
              <ThumbsDown :size="15" />
            </button>
            <button
              v-if="m.id === lastAnswerId"
              type="button"
              class="icon-btn"
              :title="t('ui.feedback.regenerate')"
              :disabled="busy"
              @click.stop="onRegenerate"
            >
              <RefreshCw :size="15" />
            </button>
            <!-- 从这里分叉：新对话复制到这条回答为止，原对话不动，换个思路接着试 -->
            <button type="button" class="icon-btn" :title="t('ui.fork.button')" @click.stop="forkConversation(m.id)">
              <GitBranch :size="15" />
            </button>
            <!-- 分享（features/share）：勾选消息生成链接；IT 开了「分享对话」才有 -->
            <button v-if="share.allowed && current" type="button" class="icon-btn" :title="t('ui.share.button')" @click.stop="startShare(current.id, m.id)">
              <Share2 :size="15" />
            </button>
            <!-- 这一轮改动的文件：看改了什么、对比前后、一键还原 -->
            <template v-for="ch in [current ? changesForAnswer(current.id, m.id) : null]" :key="'ch' + m.id">
              <button
                v-if="ch && ch.files.length"
                type="button"
                class="usage trace-chip changes-chip"
                :title="t('ui.changes.chipTitle')"
                @click.stop="openChanges(current!.id, ch.turnId)"
              >
                <FilePen :size="13" />
                <span>{{ t('ui.changes.chip', { n: ch.files.length }) }}</span>
                <span v-if="ch.files.every((f) => f.reverted)" class="dot">· {{ t('ui.changes.reverted') }}</span>
              </button>
            </template>
            <button
              v-if="m.trace"
              type="button"
              class="usage trace-chip"
              :title="t('ui.trace.open')"
              @click.stop="openTrace(m.trace)"
            >
              <Activity :size="13" />
              <span>{{ t('ui.trace.chip', { s: traceSeconds(m.trace) }) }}</span>
            </button>
            <template v-for="u in [turnUsage(m)]" :key="'u' + m.id">
              <span v-if="u" class="usage" :title="u.total ? usageTitle(u) : u.model">
                <Cpu :size="13" />
                <span v-if="u.model" class="usage-model">{{ u.model }}</span>
                <span v-if="u.model && u.total" class="dot">·</span>
                <span v-if="u.total">{{ t('ui.usage.tokens', { n: fmt.format(u.total) }) }}</span>
              </span>
            </template>
          </div>
          <!-- 效果排行（features/outcomes）：点 👎 后问一句哪里不好；IT 没打开时不出现 -->
          <OutcomeReasons v-if="outcomes.askingFor === m.id" :message-id="m.id" />
        </div>
        <template v-if="compactedAfter(m, start + j)">
          <div class="compacted" role="separator">
            <Archive :size="13" />
            <span>{{ t('ui.context.divider') }}</span>
            <button type="button" class="compacted-toggle" :aria-expanded="summaryShown !== null" @click="toggleSummary">
              {{ t(summaryShown !== null ? 'ui.context.hideSummary' : 'ui.context.showSummary') }}
            </button>
          </div>
          <div v-if="summaryShown !== null" class="compacted-summary prose" v-html="summaryShown ? renderMarkdown(summaryShown) : t('ui.context.summaryEmpty')" />
        </template>
      </template>

      <!-- 流式输出中的回答 -->
      <div v-if="s.busy" class="assistant live" :class="{ cont: visible.length > 0 && visible[visible.length - 1].role === 'assistant' }">
        <div v-if="s.draft?.sources == null && !hasDraftContent && !hasReasoning && state.app?.webSearch && current?.mode === 'chat'" class="searching">{{ t('message.searching') }}</div>
        <details v-if="s.draft?.sources?.length" class="sources" open>
          <summary>{{ t('message.searched', { n: s.draft.sources.length }) }} <ChevronRight :size="14" class="chev" /></summary>
          <a v-for="(src, si) in s.draft.sources" :key="si" class="source" :href="src.url" target="_blank" rel="noopener">{{ src.title || src.url }}</a>
        </details>
        <details v-if="hasReasoning" class="reasoning" open>
          <summary><Brain :size="14" /> {{ t('message.thinkingLive') }} <ChevronRight :size="14" class="chev" /></summary>
          <LiveDraft :conv="s" part="reasoning" />
        </details>
        <LiveDraft v-if="hasDraftText" :conv="s" part="content" />
        <div v-else-if="!hasReasoning && !s.draft?.sources?.length && !hasOrphans && !waiting && !expertRunning" class="dots" aria-label="…"><i /><i /><i /></div>
        <LiveTools :conv="s" :conversation-id="current!.id" />
        <p v-if="runUsage.steps > 0" class="run-usage">{{ t('message.runUsage', { n: wanOf(runUsage.tokens), k: kOf(runUsage.tokens), steps: runUsage.steps }) }}</p>
      </div>

      <div v-for="n in s.notices" :key="n" class="notice run-notice">
        <Info :size="15" />
        <span>{{ n }}</span>
      </div>

      <div v-if="s.notice" class="notice" :class="s.notice.kind">
        <OctagonAlert v-if="s.notice.kind === 'error'" :size="16" />
        <span>{{ s.notice.kind === 'error' ? `${t('message.error')}: ${s.notice.text}` : t(`message.${s.notice.kind}`, { used: s.notice.used ?? 0, limit: s.notice.limit ?? 0 }) }}</span>
      </div>
    </div>
    <!-- 往上翻看历史时：任务在跑显示三个点，鼠标放上去变成向下箭头；点一下回到底部 -->
    <div v-if="s && !stick && visible.length" class="jump-wrap">
      <button
        type="button"
        class="jump"
        :class="{ working: busy }"
        :title="busy ? `${t('message.working')} · ${t('message.toBottom')}` : t('message.toBottom')"
        :aria-label="t('message.toBottom')"
        @click="jumpToBottom"
      >
        <span v-if="busy" class="dots" aria-hidden="true"><i /><i /><i /></span>
        <ArrowDown class="arrow" :size="18" :stroke-width="2.2" />
      </button>
    </div>
    <RefHoverCard />
  </div>
</template>

<style scoped>
.run-usage {
  margin: 6px 0 0;
  font-size: calc(12px * var(--font-scale));
  color: var(--ink-faint, var(--ink-soft));
}
.earlier {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 4px;
  margin: 4px auto 14px;
  padding: 5px 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.earlier:hover {
  border-color: var(--line-strong);
  color: var(--ink);
}
.scroller {
  flex: 1;
  overflow-y: auto;
  scroll-behavior: auto;
}
/* 导航跳过来时别顶着可视区上沿 */
[data-mid] {
  scroll-margin-top: 16px;
}

/* 回到底部：贴在可视区底部（输入框正上方），不占内容的位置 */
.jump-wrap {
  position: sticky;
  bottom: 14px;
  z-index: 5;
  display: flex;
  justify-content: center;
  height: 0;
  pointer-events: none;
}
.jump {
  --dot: var(--indigo);
  position: relative;
  display: grid;
  place-items: center;
  width: 38px;
  height: 38px;
  transform: translateY(-100%);
  border: 1px solid var(--line-strong);
  border-radius: 50%;
  background: var(--cloth);
  color: var(--ink);
  box-shadow: var(--shadow-pop);
  pointer-events: auto;
  cursor: pointer;
  animation: jump-in 0.18s ease-out;
  transition: background 0.15s, border-color 0.15s;
}
.jump:hover {
  background: var(--chip);
}
.jump:focus-visible {
  outline: 2px solid var(--indigo);
  outline-offset: 2px;
}
@keyframes jump-in {
  from {
    opacity: 0;
    transform: translateY(calc(-100% + 6px));
  }
}
.jump .dots {
  display: flex;
  gap: 4px;
}
.jump .dots i {
  width: 5px;
  height: 5px;
  border-radius: 50%;
  background: var(--dot);
  animation: jump-dot 1.2s ease-in-out infinite;
}
.jump .dots i:nth-child(2) {
  background: var(--dot);
  animation-delay: 0.15s;
}
.jump .dots i:nth-child(3) {
  background: var(--dot);
  animation-delay: 0.3s;
}
@keyframes jump-dot {
  0%,
  60%,
  100% {
    opacity: 0.35;
    transform: translateY(0);
  }
  30% {
    opacity: 1;
    transform: translateY(-3px);
  }
}
/* 任务进行中默认显示三个点，鼠标放上去换成向下箭头 */
.jump.working .arrow {
  display: none;
}
.jump.working:hover .dots,
.jump.working:focus-visible .dots {
  display: none;
}
.jump.working:hover .arrow,
.jump.working:focus-visible .arrow {
  display: block;
}
@media (prefers-reduced-motion: reduce) {
  .jump,
  .jump .dots i {
    animation: none;
  }
}
.column {
  max-width: var(--column);
  margin: 0 auto;
  padding: 28px 32px 40px;
}
.skel-chat {
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.skel-user {
  display: flex;
  justify-content: flex-end;
  margin: 8px 0 6px;
}
.skel-assistant {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.load-error {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 10px;
  margin-top: 60px;
  color: var(--ink-soft);
  text-align: center;
}
.load-error p {
  margin: 0;
}
.user {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 6px;
  margin: 22px 0 18px;
}
.user:first-child {
  margin-top: 0;
}
.bubble {
  max-width: 82%;
  padding: 10px 14px;
  border-radius: 14px 14px 4px 14px;
  background: var(--indigo-wash);
  white-space: pre-wrap;
  word-break: break-word;
}
.files {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 6px;
  max-width: 82%;
}
.file {
  display: flex;
  align-items: center;
  gap: 8px;
  max-width: 260px;
  height: 40px;
  padding: 0 12px 0 6px;
  border-radius: var(--r-md);
  border: 1px solid var(--line);
  background: var(--cloth);
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.file svg {
  margin-left: 6px;
}
.paste-card {
  display: flex;
  flex-direction: column;
  gap: 4px;
  width: 136px;
  height: 116px;
  padding: 10px 11px 9px;
  border-radius: var(--r-md);
  border: 1px solid var(--line-strong);
  background: var(--cloth);
  text-align: left;
  overflow: hidden;
  transition: border-color 0.15s;
}
.paste-card:hover {
  border-color: color-mix(in srgb, var(--indigo) 45%, var(--line-strong));
}
.paste-name {
  font-size: var(--t-sm);
  font-weight: 500;
  color: var(--ink);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.paste-snippet {
  flex: 1;
  min-height: 0;
  overflow: hidden;
  font-size: 11px;
  line-height: 1.45;
  color: var(--ink-faint);
  white-space: pre-wrap;
  word-break: break-all;
}
.paste-foot {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-top: auto;
  font-size: 11px;
  color: var(--ink-faint);
}
.paste-badge {
  padding: 1px 6px;
  border-radius: 4px;
  background: var(--chip);
  font-weight: 600;
  color: var(--ink-soft);
}
.file img {
  width: 30px;
  height: 30px;
  object-fit: cover;
  border-radius: 6px;
}
.file span {
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.assistant {
  margin: 0 0 6px;
}
.assistant.cont {
  margin-top: -2px;
}
.translation .md {
  padding: 14px 16px;
  border-radius: var(--r-md);
  border: 1px solid var(--line);
  background: var(--cloth);
  font-size: var(--t-lg);
  line-height: 1.65;
}
.fold {
  display: flex;
  align-items: center;
  gap: 6px;
  max-width: 100%;
  margin: 0 0 8px;
  padding: 4px 8px 4px 6px;
  border-radius: var(--r-sm);
  color: var(--ink-faint);
  font-size: var(--t-sm);
  text-align: left;
}
.fold-row {
  display: flex;
  align-items: center;
  gap: 8px;
  max-width: 100%;
  margin: 0 0 8px;
}
.fold-row .fold {
  margin: 0;
  min-width: 0;
}
.fold-images {
  margin-left: auto;
}
.fold:hover {
  background: var(--cloth-sunk);
  color: var(--ink-soft);
}
.fold-text {
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.fold-bad {
  flex: none;
  color: var(--amber);
}
.fold-time {
  flex: none;
}
.fold .chev {
  flex: none;
  transition: transform 150ms;
}
.fold.open .chev {
  transform: rotate(90deg);
}
/* 展开后的过程：左边一条细线，和最终回答区分开 */
.assistant.in-fold {
  padding-left: 12px;
  border-left: 2px solid var(--line);
}
.sources {
  margin: 0 0 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.sources summary {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  cursor: pointer;
  list-style: none;
}
.sources summary::-webkit-details-marker {
  display: none;
}
.sources .chev {
  transition: transform 150ms;
}
.sources[open] .chev {
  transform: rotate(90deg);
}
.sources .source {
  display: block;
  margin: 4px 0 0 12px;
  color: var(--indigo);
  text-decoration: none;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 100%;
}
.sources .source:hover {
  text-decoration: underline;
}
.searching {
  margin: 0 0 8px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.reasoning {
  margin: 0 0 8px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.reasoning summary {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  cursor: pointer;
  list-style: none;
}
.reasoning summary::-webkit-details-marker {
  display: none;
}
.reasoning .chev {
  transition: transform 150ms;
}
.reasoning[open] .chev {
  transform: rotate(90deg);
}
.reasoning p {
  margin: 6px 0 0;
  padding-left: 12px;
  border-left: 2px solid var(--line);
  white-space: pre-wrap;
}
.actions {
  display: flex;
  gap: 2px;
  margin: 2px 0 12px -6px;
}
/* 按钮在鼠标悬停时显示；最后一条回答常驻显示；模型和用量始终显示 */
.actions .icon-btn {
  opacity: 0;
  transition: opacity 120ms;
}
.assistant:hover .actions .icon-btn,
.user:hover .actions .icon-btn,
.actions:focus-within .icon-btn,
.actions.pinned .icon-btn,
.actions .icon-btn.on {
  opacity: 1;
}
.user-actions {
  margin: 0 -6px 0 0;
}
.actions .icon-btn.on {
  color: var(--indigo);
  background: var(--indigo-wash);
}
.actions .icon-btn:disabled {
  color: var(--line-strong);
  cursor: default;
}
.usage {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-width: 0;
  margin-left: 6px;
  padding: 0 8px;
  height: 24px;
  align-self: center;
  border-radius: 12px;
  background: var(--cloth-sunk);
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}
.usage-model {
  max-width: 220px;
  overflow: hidden;
  text-overflow: ellipsis;
  color: var(--ink-soft);
}
.compacted {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 18px 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.compacted::before,
.compacted::after {
  content: '';
  flex: 1;
  height: 1px;
  background: var(--line);
}
.compacted-toggle {
  border: 0;
  background: none;
  padding: 0 2px;
  color: var(--indigo);
  font: inherit;
  cursor: pointer;
}
.compacted-toggle:hover {
  text-decoration: underline;
}
.compacted-summary {
  margin: -8px 0 18px;
  padding: 10px 14px;
  border: 1px solid var(--line);
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
  font-size: var(--t-sm);
  color: var(--ink-soft);
  max-height: 320px;
  overflow: auto;
}
.user.editing {
  align-items: stretch;
}
.edit-card {
  border: 1px solid color-mix(in srgb, var(--indigo) 55%, var(--line-strong));
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: 0 0 0 4px var(--indigo-wash);
}
.edit-card textarea {
  display: block;
  width: 100%;
  min-height: 48px;
  max-height: 320px;
  padding: 12px 14px 4px;
  border: 0;
  outline: 0;
  resize: none;
  background: transparent;
  line-height: 1.6;
}
.edit-actions {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 8px;
  padding: 6px 10px 10px;
}
.edit-hint {
  flex: 1;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.dots {
  display: flex;
  gap: 5px;
  padding: 10px 0;
}
.dots i {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--indigo);
  animation: bounce 1s infinite ease-in-out;
}
.dots i:nth-child(2) {
  animation-delay: 0.15s;
  background: var(--thread);
}
.dots i:nth-child(3) {
  animation-delay: 0.3s;
}
.notice {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 14px 0;
  font-size: var(--t-sm);
  color: var(--ink-faint);
}
.notice.error {
  padding: 10px 14px;
  border-radius: var(--r-md);
  background: var(--red-wash);
  color: var(--red);
}
@keyframes bounce {
  0%,
  80%,
  100% {
    transform: translateY(0);
    opacity: 0.5;
  }
  40% {
    transform: translateY(-5px);
    opacity: 1;
  }
}
@media (max-width: 720px) {
  .column {
    padding: 20px 16px 24px;
  }
  .bubble {
    max-width: 92%;
  }
}

/* ---------- Markdown 内容 ---------- */
.md :deep(p) {
  margin: 0 0 10px;
}
.md :deep(p:last-child) {
  margin-bottom: 0;
}
.md :deep(h1),
.md :deep(h2),
.md :deep(h3) {
  margin: 18px 0 8px;
  font-size: var(--t-lg);
  font-weight: 600;
  line-height: 1.35;
}
.md :deep(ul),
.md :deep(ol) {
  margin: 0 0 10px;
  padding-left: 22px;
}
.md :deep(li) {
  margin: 3px 0;
}
.md :deep(a) {
  color: var(--indigo);
}
.md :deep(strong) {
  font-weight: 600;
}
.md :deep(code) {
  padding: 1px 5px;
  border-radius: 4px;
  background: var(--cloth-sunk);
  font-family: var(--font-code);
  font-size: 0.88em;
}
/* 提到的文件：点一下在右侧面板打开（features/follow） */
.md :deep(code.file-ref) {
  cursor: pointer;
  text-decoration: underline dotted;
  text-underline-offset: 3px;
}
.md :deep(code.file-ref:hover) {
  color: var(--thread);
  background: var(--thread-wash);
}
/* 耗时芯片：和模型用量那颗长得一样，但它是可以点开看每一步的 */
.trace-chip {
  border: 1px solid transparent;
  font: inherit;
  font-size: var(--t-xs);
  cursor: pointer;
}
.trace-chip:hover,
.trace-chip:focus-visible {
  border-color: var(--indigo);
  color: var(--indigo);
  outline: none;
}

/* mermaid / dot / chart 渲染出来的块 */
.md :deep(pre.rich-block) {
  display: grid;
  place-items: center;
  margin: 12px 0;
  padding: 12px;
  overflow: auto;
  border: 1px solid var(--line);
  border-radius: var(--r-lg);
  background: var(--cloth);
}
/* ```ui 卡片自己带边框和底色，外面的代码块框去掉 */
.md :deep(pre.rich-block.ui-block) {
  display: block;
  padding: 0;
  overflow: visible;
  border: 0;
  background: transparent;
  font-family: inherit;
  white-space: normal;
}
/* 还在输出的图表块：固定高度，不随每个字跳动 */
.md :deep(pre.rich-block.pending) {
  min-height: 120px;
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
}
.md :deep(pre.rich-block.rendering)::after {
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
  content: '正在绘制…';
}
.md :deep(pre.rich-block svg) {
  max-width: 100%;
  height: auto;
}
.md :deep(pre.rich-block.failed) {
  display: block;
  place-items: initial;
}
.md :deep(pre.rich-block .rich-error) {
  margin-bottom: 8px;
  color: var(--amber-ink, #9a6b00);
  font-size: calc(12.5px * var(--font-scale));
}
.md :deep(pre.rich-block.failed details summary) {
  cursor: pointer;
  color: var(--ink-faint);
  font-size: calc(12.5px * var(--font-scale));
}
.md :deep(pre.rich-block.failed details[open] summary) {
  margin-bottom: 6px;
}
.md :deep(pre.rich-block.held) {
  display: block;
}
.md :deep(.rich-hold) {
  padding: 8px 12px;
  border: 1px dashed var(--line-strong);
  border-radius: var(--r-sm);
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
}
.md :deep(.rich-hold:hover) {
  border-color: var(--indigo);
  color: var(--ink);
}
.md :deep(pre.rich-block.failed code) {
  display: block;
  overflow-x: auto;
  font-size: calc(12.5px * var(--font-scale));
  white-space: pre;
}
.md :deep(pre.code) {
  margin: 10px 0;
  border-radius: var(--r-md);
  border: 1px solid var(--line);
  background: var(--cloth-sunk);
  overflow: hidden;
}
.md :deep(.code-head) {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 4px 8px 4px 12px;
  border-bottom: 1px solid var(--line);
  font-size: var(--t-xs);
  color: var(--ink-faint);
  font-family: var(--font);
}
.md :deep(.code-copy) {
  padding: 2px 8px;
  border-radius: 4px;
  font-size: var(--t-xs);
  color: var(--ink-soft);
}
.md :deep(.code-copy:hover) {
  background: var(--cloth);
}
.md :deep(pre.code code) {
  display: block;
  padding: 12px 14px;
  overflow-x: auto;
  background: none;
  font-size: calc(12.5px * var(--font-scale));
  line-height: 1.6;
}
.md :deep(table) {
  border-collapse: collapse;
  margin: 10px 0;
  font-size: var(--t-sm);
  display: block;
  overflow-x: auto;
}
.md :deep(th),
.md :deep(td) {
  padding: 6px 12px;
  border: 1px solid var(--line);
  text-align: left;
}
.md :deep(th) {
  background: var(--cloth-sunk);
  font-weight: 600;
}
.md :deep(blockquote) {
  margin: 10px 0;
  padding-left: 12px;
  border-left: 3px solid var(--line-strong);
  color: var(--ink-soft);
}
.queued-wait {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  margin: 18vh auto 0;
  max-width: 420px;
  color: var(--ink-soft);
  text-align: center;
}
.queued-wait strong {
  color: var(--ink);
  font-size: var(--t-md, 15px);
}
.queued-wait p {
  margin: 0;
  line-height: 1.6;
}
.queued-icon {
  color: var(--ink-faint);
}
.who {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 4px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.who-av {
  display: inline-grid;
  place-items: center;
  width: 24px;
  height: 24px;
  border-radius: 50%;
  background: var(--ink);
  color: var(--loom);
  font-size: 11px;
  font-weight: 600;
}
.actions .spin {
  animation: read-spin 900ms linear infinite;
}
@keyframes read-spin {
  to {
    transform: rotate(360deg);
  }
}
/* 朗读中的音波动画：4 根竖条错开节奏上下跳，表示「正在读」 */
.actions .wave {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  height: 15px;
}
.actions .wave i {
  display: block;
  width: 2.5px;
  height: 100%;
  border-radius: 2px;
  background: currentColor;
  transform-origin: center;
  animation: read-wave 1s ease-in-out infinite;
}
.actions .wave i:nth-child(1) {
  animation-delay: -0.45s;
}
.actions .wave i:nth-child(2) {
  animation-delay: -0.15s;
}
.actions .wave i:nth-child(3) {
  animation-delay: -0.6s;
}
.actions .wave i:nth-child(4) {
  animation-delay: -0.3s;
}
.actions .wave-stop {
  display: none;
}
.actions button:hover .wave {
  display: none;
}
.actions button:hover .wave-stop {
  display: block;
}
@keyframes read-wave {
  0%,
  100% {
    transform: scaleY(0.3);
  }
  50% {
    transform: scaleY(1);
  }
}
@media (prefers-reduced-motion: reduce) {
  .actions .wave i {
    animation: none;
    transform: scaleY(0.6);
  }
}
</style>
