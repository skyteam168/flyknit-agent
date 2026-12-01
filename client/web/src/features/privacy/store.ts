/**
 * 数据保护提示（docs/data-protection.md）。
 *
 * 服务端把要发给外部模型的身份证、银行卡、手机号、邮箱，以及企业字典里的姓名、工号、款式、合约号……
 * 换成 [姓名_1] 这样的代号、密码密钥直接隐藏，回答回来时再换回真实值。这里负责让员工知道：
 * 1. 发出去之前（beforeSend）：问服务端「这段话里有几处会被换掉」，有就弹个提示。只有「继续发送」和「不发了」，
 *    没有「原样发送」——替换在网关里做，员工端没有办法也不应该让原值出去。问不到（断网、没开脱敏）就照常发。
 * 2. 发出去之后：这次对话里一共换了哪些（宿主的 privacy.masked 事件）。
 *
 * 员工端每次发的是完整历史，同一个邮箱每一步都会再数一遍，所以按类型取「这个对话里见过的最大数」，不累加。
 * 类型是内置的（id_card……）或企业字典、规则的代号名（姓名、合约号、IT 起的名字），认得的翻译，认不得的原样显示。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { registerFeature, state } from '../../store'
import type { HostEvent } from '../../types'

/** 翻译得了的类型（界面三语）。代号名是服务端字典的类别名，见 server/app/services/dlp_index.py CATEGORIES */
export const KNOWN_KINDS = ['id_card', 'bank_card', 'phone', 'email', 'secret', 'person', 'employee_id', 'model', 'contract', 'partner', 'custom'] as const
const LABEL_KIND: Record<string, string> = {
  姓名: 'person', 工号: 'employee_id', 款式: 'model', 合约号: 'contract', 客户: 'partner', 敏感词: 'custom',
  手机号: 'phone', 身份证: 'id_card', 银行卡: 'bank_card', 邮箱: 'email',
}
/** 类型 → i18n 键（ui.privacy.kind.xxx）；认不得的返回 null，界面原样显示代号名 */
export function kindKey(kind: string): string | null {
  const k = LABEL_KIND[kind] ?? kind
  return (KNOWN_KINDS as readonly string[]).includes(k) ? k : null
}
/** 排序：常见的在前，IT 起的名字在后 */
export function sortedKinds(counts: Record<string, number>): string[] {
  const order = (k: string) => {
    const i = (KNOWN_KINDS as readonly string[]).indexOf(kindKey(k) ?? '')
    return i < 0 ? 99 : i
  }
  return Object.keys(counts).filter((k) => (counts[k] ?? 0) > 0).sort((a, b) => order(a) - order(b))
}

interface ConversationPrivacy {
  counts: Record<string, number>
  /** 员工点了「知道了」时的总数；之后又出现新的敏感内容（总数变大）才再显示 */
  dismissedAt: number
}

interface Precheck {
  counts: Record<string, number>
  resolve: (send: boolean) => void
}

export const privacy = reactive<{
  byConversation: Record<string, ConversationPrivacy>
  /** 正在等员工看的发送前提示 */
  precheck: Precheck | null
  /** 「这个对话不再提示」的对话；还没建对话时先记在 newConversation 上，第一轮结束时挪过去 */
  quiet: Record<string, true>
  quietNew: boolean
  /** 服务端说没开数据脱敏：一段时间内不再问（省请求），到点再问一次 */
  offUntil: number
}>({ byConversation: {}, precheck: null, quiet: {}, quietNew: false, offUntil: 0 })

export function totalOf(p: ConversationPrivacy): number {
  return Object.values(p.counts).reduce((n, c) => n + (c ?? 0), 0)
}

/** 当前对话要不要显示提示 */
export function visibleFor(conversationId: string | null | undefined): ConversationPrivacy | null {
  const p = conversationId ? privacy.byConversation[conversationId] : undefined
  if (!p) return null
  return totalOf(p) > p.dismissedAt ? p : null
}

export function dismissPrivacy(conversationId: string) {
  const p = privacy.byConversation[conversationId]
  if (p) p.dismissedAt = totalOf(p)
}

export function noteMasked(conversationId: string, counts: Record<string, number>) {
  const p = (privacy.byConversation[conversationId] ??= { counts: {}, dismissedAt: 0 })
  for (const [k, v] of Object.entries(counts)) {
    const n = Number(v ?? 0)
    if (n > (p.counts[k] ?? 0)) p.counts[k] = n
  }
}

// ---------- 发送前提示 ----------

const OFF_RECHECK_MS = 10 * 60_000
let currentConversation: string | null = null

interface Reply<T> {
  ok: boolean
  status?: number
  message?: string
  data?: T
}

/** 问服务端这段话会换掉什么。问不到返回 null（照常发） */
export async function checkText(text: string): Promise<Record<string, number> | null> {
  if (Date.now() < privacy.offUntil) return null
  try {
    // 最多等 5 秒：服务器慢的时候不能把发送卡住，网关照样会换
    const r = await bridge.dlp<Reply<{ enabled: boolean; counts: Record<string, number> }>>('check', { text }, 5_000)
    if (!r?.ok || !r.data) return null
    if (!r.data.enabled) {
      privacy.offUntil = Date.now() + OFF_RECHECK_MS
      return null
    }
    return r.data.counts ?? {}
  } catch {
    return null
  }
}

/** 员工在提示里点了：继续发送 / 不发了；quiet = 这个对话不再提示 */
export function answerPrecheck(send: boolean, quiet = false) {
  const p = privacy.precheck
  if (!p) return
  if (send && quiet) {
    if (currentConversation) privacy.quiet[currentConversation] = true
    else privacy.quietNew = true
  }
  privacy.precheck = null
  p.resolve(send)
}

async function beforeSend(text: string, conversationId: string | null): Promise<boolean> {
  if (conversationId && privacy.quiet[conversationId]) return true
  if (!conversationId && privacy.quietNew) return true
  const counts = await checkText(text)
  if (!counts || sortedKinds(counts).length === 0) return true
  privacy.precheck?.resolve(false)
  currentConversation = conversationId
  return new Promise<boolean>((resolve) => {
    privacy.precheck = { counts, resolve }
  })
}

// ---------- 我的保护词 ----------

export interface MyTerm {
  id: number
  value: string
  label: string
  created_at: string
}

export async function loadMyTerms(): Promise<Reply<MyTerm[]>> {
  try {
    return await bridge.dlp<Reply<MyTerm[]>>('myTerms')
  } catch (e) {
    return { ok: false, message: e instanceof Error ? e.message : String(e) }
  }
}

export async function addMyTerm(value: string, label: string): Promise<Reply<MyTerm[]>> {
  try {
    return await bridge.dlp<Reply<MyTerm[]>>('addTerm', { value, label })
  } catch (e) {
    return { ok: false, message: e instanceof Error ? e.message : String(e) }
  }
}

export async function removeMyTerm(id: number): Promise<Reply<MyTerm[]>> {
  try {
    return await bridge.dlp<Reply<MyTerm[]>>('removeTerm', { id })
  } catch (e) {
    return { ok: false, message: e instanceof Error ? e.message : String(e) }
  }
}

registerFeature({
  id: 'privacy',
  eventPrefix: 'privacy.',
  onEvent(e: HostEvent) {
    if (e.type !== 'privacy.masked') return
    noteMasked(e.conversationId, e.counts)
  },
  onRunFinished(conversationId: string) {
    // 新对话里选了「不再提示」：对话建好、第一轮结束后记到这个对话上
    if (privacy.quietNew && conversationId === state.currentId) {
      privacy.quiet[conversationId] = true
      privacy.quietNew = false
    }
  },
  onAppChanged() {
    privacy.offUntil = 0 // IT 可能刚打开了数据脱敏
  },
  beforeSend,
})
