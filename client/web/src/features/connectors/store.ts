/**
 * 员工自己添加的连接器（docs/user-connectors.md）。
 * IT 在安全中心打开 user_connectors（默认关）的电脑，「连接器」页才有「添加连接器」按钮；
 * 开关和全部检查在服务端，这里只记界面状态。存好后连接器列表（state.mcp）由宿主刷新，这里再拉一次。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { loadMcp } from '../../store'
import type { UserConnector, UserConnectorInput } from '../../types'

export const myConnectors = reactive({
  enabled: false,
  max: 0,
  items: [] as UserConnector[],
  loaded: false,
})

export async function loadMyConnectors() {
  try {
    const r = await bridge.listMyConnectors()
    myConnectors.enabled = !!r.enabled
    myConnectors.max = r.max ?? 0
    myConnectors.items = r.items ?? []
  } catch {
    // 老宿主没有这个接口：当作没打开
    myConnectors.enabled = false
    myConnectors.items = []
  }
  myConnectors.loaded = true
}

export const isMine = (id: string) => myConnectors.items.some((x) => x.id === id)
export const findMine = (id: string) => myConnectors.items.find((x) => x.id === id) ?? null

/** 保存；成功返回新的连接器 id，失败抛出服务端给的原因 */
export async function saveMyConnector(input: UserConnectorInput, id?: string): Promise<string> {
  const r = await bridge.saveMyConnector(input, id)
  if (!r.ok) throw new Error(r.message)
  await Promise.all([loadMyConnectors(), loadMcp(true)])
  return r.connector?.id ?? id ?? ''
}

export async function deleteMyConnector(id: string) {
  const r = await bridge.deleteMyConnector(id)
  if (!r.ok) throw new Error(r.message)
  await Promise.all([loadMyConnectors(), loadMcp(true)])
}
