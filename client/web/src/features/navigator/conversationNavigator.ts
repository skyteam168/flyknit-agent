import type { ToolActivity, UiMessage } from '../../types'
import { stripToolMarkup } from '../../markdown'

/**
 * 对话导航（task.md D1，参照 Claude Code 左边那列细横线）：从真实消息和工具状态算出导航节点。
 * 不是每条消息一个节点：一轮里员工的话一个、连着的工具调用合成一个、派出去的专家 / 子代理各一个、
 * 计划一个、回答一个；最后一轮的最终回答标成「总结」。
 * 消息只有 currentState.messages 这一份，这里不另存，只按轮缓存算好的节点：
 * 流式输出时消息列表不动，跑工具时只有最后一轮变，前面各轮直接用缓存。
 */
export type NavKind = 'start' | 'user' | 'tools' | 'agent' | 'plan' | 'answer' | 'final'

export interface NavNode {
  /** 节点自己的 key（稳定，用作列表 key） */
  key: string
  kind: NavKind
  /** 跳转目标：这条消息的 id（MessageList 上的 data-mid；折叠了就落到折叠行） */
  messageId: string
  /** 标题（已截短）；工具节点留空，由界面按 tools 拼文案 */
  title: string
  /** 工具节点：这几步用到的工具名（去重，保持顺序） */
  tools?: string[]
  /** 工具节点：一共几步 */
  steps?: number
  /** 有没做成的（失败 / 被拦 / 被拒） */
  error?: boolean
  /** 还在跑 / 等确认 */
  running?: boolean
}

const AgentTools = new Set(['ask_expert', 'spawn_agent'])
const QuietTools = new Set(['memory_write', 'suggest_task'])
const Failed = new Set(['failed', 'blocked', 'rejected'])

/** 一段话的标题：先找 Markdown 标题，没有就取第一行有字的，截到 max 个字 */
export function headline(text: string, max = 48): string {
  const plain = stripToolMarkup(text ?? '')
  const lines = plain.split(/\r?\n/).map((l) => l.trim()).filter(Boolean)
  const heading = lines.find((l) => /^#{1,6}\s+\S/.test(l))
  let line = (heading ?? lines[0] ?? '').replace(/^#{1,6}\s+/, '').replace(/^[-*>]\s+/, '')
  line = line.replace(/[*_`~]/g, '').replace(/\[([^\]]*)\]\([^)]*\)/g, '$1').trim()
  return line.length > max ? line.slice(0, max - 1) + '…' : line
}

function argOf(json: string, keys: string[]): string {
  try {
    const o = JSON.parse(json || '{}') as Record<string, unknown>
    for (const k of keys) if (typeof o[k] === 'string' && (o[k] as string).trim()) return o[k] as string
  } catch {
    /* 参数还在流式拼，不是完整 JSON */
  }
  return ''
}

/** 计划节点的标题：正在做的那步，没有就第一步 */
function planTitle(json: string): string {
  try {
    const o = JSON.parse(json || '{}') as { plan?: { step?: string; status?: string }[]; steps?: { step?: string; status?: string }[] }
    const items = o.plan ?? o.steps ?? []
    const cur = items.find((x) => x.status === 'in_progress') ?? items[0]
    return cur?.step ? headline(cur.step) : ''
  } catch {
    return ''
  }
}

/** 一轮：员工的一句话（可能没有，比如对话开头就是助手）+ 后面的助手消息 */
function buildTurn(turn: UiMessage[], tools: Record<string, ToolActivity>, isLast: boolean, busy: boolean): NavNode[] {
  const out: NavNode[] = []
  let i = 0
  if (turn[0]?.role === 'user') {
    const u = turn[0]
    const files = u.attachments?.map((a) => a.fileName).join('、') ?? ''
    out.push({ key: u.id, kind: 'user', messageId: u.id, title: headline(u.content) || files })
    i = 1
  }
  let group: NavNode | undefined
  let planned = false
  const assistants = turn.slice(i)
  // 这一轮最后一条有字、没工具调用的消息就是回答
  let answerIdx = -1
  for (let k = assistants.length - 1; k >= 0; k--) {
    const m = assistants[k]
    if (m.content.trim() && !m.toolCalls?.length) {
      answerIdx = k
      break
    }
  }
  assistants.forEach((m, k) => {
    for (const c of m.toolCalls ?? []) {
      const st = tools[c.id]?.state
      const error = !!st && Failed.has(st)
      const running = st === 'running' || st === 'waiting'
      if (AgentTools.has(c.name)) {
        group = undefined
        const task = argOf(c.arguments, ['task', 'description', 'prompt', 'question'])
        out.push({ key: c.id, kind: 'agent', messageId: m.id, title: headline(task), tools: [c.name], error, running })
        continue
      }
      if (c.name === 'update_plan') {
        // 一轮里计划改很多次，只留第一次（定计划的地方）
        if (planned) continue
        planned = true
        group = undefined
        out.push({ key: c.id, kind: 'plan', messageId: m.id, title: planTitle(c.arguments) })
        continue
      }
      if (QuietTools.has(c.name)) continue
      if (!group) {
        group = { key: c.id, kind: 'tools', messageId: m.id, title: '', tools: [], steps: 0 }
        out.push(group)
      }
      group.steps = (group.steps ?? 0) + 1
      if (!group.tools!.includes(c.name)) group.tools!.push(c.name)
      if (error) group.error = true
      if (running) group.running = true
    }
    if (k === answerIdx) {
      group = undefined
      const final = isLast && !busy
      out.push({ key: m.id, kind: final ? 'final' : 'answer', messageId: m.id, title: headline(m.content) })
    }
  })
  return out
}

/** 一轮的指纹：消息 id + 内容长度 + 工具调用状态；没变就直接用缓存 */
function turnSig(turn: UiMessage[], tools: Record<string, ToolActivity>, isLast: boolean, busy: boolean): string {
  let s = isLast ? (busy ? 'L1|' : 'L0|') : '|'
  for (const m of turn) {
    s += m.id + ':' + m.content.length
    for (const c of m.toolCalls ?? []) s += ',' + c.id + '=' + (tools[c.id]?.state ?? '') + c.arguments.length
    s += ';'
  }
  return s
}

/**
 * 按轮缓存的导航构建器：每个对话一个。build 每次传进完整消息列表，但只有指纹变了的轮才重新算。
 */
export function createNavigatorBuilder() {
  let cache = new Map<string, { sig: string; nodes: NavNode[] }>()
  let builds = 0
  return {
    /** 重新算过多少轮（给测试看缓存是否生效） */
    get rebuilt() {
      return builds
    },
    build(messages: UiMessage[], tools: Record<string, ToolActivity>, busy: boolean): NavNode[] {
      const list = messages.filter((m) => m.role !== 'tool' && !(m.role === 'assistant' && !m.content.trim() && !(m.toolCalls?.length ?? 0)))
      if (!list.length) return []
      const turns: UiMessage[][] = []
      for (const m of list) {
        if (m.role === 'user' || !turns.length) turns.push([m])
        else turns[turns.length - 1].push(m)
      }
      const next = new Map<string, { sig: string; nodes: NavNode[] }>()
      const out: NavNode[] = [{ key: '__start', kind: 'start', messageId: list[0].id, title: '' }]
      turns.forEach((turn, idx) => {
        const isLast = idx === turns.length - 1
        const key = turn[0].id
        const sig = turnSig(turn, tools, isLast, busy)
        let hit = cache.get(key)
        if (!hit || hit.sig !== sig) {
          hit = { sig, nodes: buildTurn(turn, tools, isLast, busy) }
          builds++
        }
        next.set(key, hit)
        out.push(...hit.nodes)
      })
      cache = next
      return out
    },
  }
}

/**
 * 读到哪个节点：最后一个顶端已经到了可视区上沿（留 offset 余量）的节点。
 * 节点在页面上的顺序和数组顺序一样，所以二分查找，几千个节点也只量十几次位置。
 * top(i) 返回 null 表示这个节点没画出来（在「显示更早的」前面），当成在上面。
 */
export function activeIndex(count: number, top: (i: number) => number | null, edge: number): number {
  let lo = 0
  let hi = count - 1
  let ans = 0
  while (lo <= hi) {
    const mid = (lo + hi) >> 1
    const t = top(mid)
    if (t === null || t <= edge) {
      ans = mid
      lo = mid + 1
    } else hi = mid - 1
  }
  return ans
}

/** 细线太多放不下时，只显示当前节点附近的一段 */
export function railWindow(count: number, active: number, capacity: number): [number, number] {
  if (count <= capacity) return [0, count]
  const from = Math.min(Math.max(0, active - Math.floor(capacity / 2)), count - capacity)
  return [from, from + capacity]
}
