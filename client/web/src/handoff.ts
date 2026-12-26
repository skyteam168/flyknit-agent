import { reactive } from 'vue'
import { bridge } from './bridge'
import { convState, registerFeature, state, toast } from './store'

/**
 * 带上摘要新建任务：新任务开头带上旧任务整理出的交接摘要（做过什么、改了哪些文件、还剩什么）。
 * 编码模式（features/code 的「新任务」）和普通办事对话太长时的提示条（LongChatHint）共用这一份。
 * 摘要由宿主整理（code.handoff，经服务端网关调模型），第一句话发出时放进参考资料，第一轮做完就收起。
 */
export interface Handoff {
  from: string
  fromTitle: string
  status: 'working' | 'ready'
  summary: string
}

/** 新任务 id → 带过来的交接摘要 */
export const handoffs = reactive<Record<string, Handoff>>({})

export async function startHandoff(to: string, from: string) {
  const fromTitle = state.conversations.find((x) => x.id === from)?.title ?? ''
  handoffs[to] = { from, fromTitle, status: 'working', summary: '' }
  try {
    const r = await bridge.codeHandoff(to, from)
    const h = handoffs[to]
    if (!h || h.from !== from) return // 员工点了「不带了」
    if (r.ok && r.summary) {
      h.status = 'ready'
      h.summary = r.summary
    } else {
      delete handoffs[to]
      if (r.message) toast(r.message)
    }
  } catch (e) {
    delete handoffs[to]
    toast(String((e as Error)?.message ?? e))
  }
}

export function dropHandoff(to: string) {
  delete handoffs[to]
  void bridge.codeHandoffClear(to).catch(() => {})
}

/**
 * 普通办事对话太长了：新开一个任务（同一个工作区、同样的权限和模型），带上这个对话的交接摘要。
 * 新任务马上切过去，摘要在输入框上面整理，员工可以先看一眼再说话，也可以点「不带了」。
 */
export async function newTaskWithSummary(fromId: string) {
  const from = state.conversations.find((x) => x.id === fromId)
  if (!from) return
  try {
    const c = await bridge.createConversation('agent', from.modelId, from.workspace, from.permission, null, null)
    state.conversations.unshift(c)
    state.currentId = c.id
    convState(c.id).loaded = true
    void startHandoff(c.id, fromId)
    window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
  } catch (e) {
    toast(String((e as Error)?.message ?? e))
  }
}

registerFeature({
  id: 'handoff',
  onRunFinished(conversationId: string) {
    // 交接摘要已经跟着第一句话交给 AI 了
    if (handoffs[conversationId]?.status === 'ready') delete handoffs[conversationId]
  },
})
