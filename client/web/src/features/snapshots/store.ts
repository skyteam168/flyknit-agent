/**
 * 工作区快照（审计 S-04，安全中心 workspace_snapshots 默认关）：开发者工具的任务每轮开始前宿主给工作区拍一张，
 * 侧面板「快照」标签里列出来，员工点「回到这里」恢复（AI 没有恢复的工具）。开关关着、对话没有工作区时这个标签不出现。
 */
import { reactive } from 'vue'
import { History } from '@lucide/vue'
import { bridge } from '../../bridge'
import { current, registerFeature } from '../../store'
import { registerPanelTab } from '../../panels'
import SnapshotsPanel from './SnapshotsPanel.vue'

export interface SnapshotItem {
  id: string
  at: string
  label: string
  conversationId: string
}

export const snapshots = reactive<{ enabled: boolean; list: SnapshotItem[]; loading: boolean; workspace: string }>({
  enabled: false,
  list: [],
  loading: false,
  workspace: '',
})

export async function refreshStatus() {
  snapshots.enabled = (await bridge.snapshotStatus().catch(() => null))?.enabled ?? false
}

export async function loadSnapshots() {
  const ws = current.value?.workspace ?? ''
  snapshots.workspace = ws
  if (!ws) {
    snapshots.list = []
    return
  }
  snapshots.loading = true
  try {
    snapshots.list = await bridge.snapshotList(ws)
  } catch {
    snapshots.list = []
  } finally {
    snapshots.loading = false
  }
}

export async function restoreSnapshot(id: string) {
  const r = await bridge.snapshotRestore(snapshots.workspace, id)
  await loadSnapshots()
  return r
}

export async function clearSnapshots() {
  await bridge.snapshotClear(snapshots.workspace)
  await loadSnapshots()
}

void refreshStatus()

registerFeature({
  id: 'snapshots',
  // 一轮跑完多了一张；安全设置可能也变了
  onRunFinished() {
    void refreshStatus()
    if (snapshots.workspace) void loadSnapshots()
  },
})

registerPanelTab({
  id: 'snapshots',
  icon: History,
  component: SnapshotsPanel,
  label: 'ui.snapshots.title',
  available: () => snapshots.enabled && !!current.value?.workspace,
})
