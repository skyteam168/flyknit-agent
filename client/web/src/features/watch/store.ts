/**
 * 并排看（对比报告 G4，轻量方案）：在侧面板里看着另一个任务，手上的任务照常做。
 *
 * - 看的那个任务只读：消息、AI 的步骤、计划进度跟着宿主事件实时更新（state.byId 本来就按对话收事件）；
 * - 它要确认 / 提问时面板顶上提示，点「切过去」两个任务对调（确认只在任务自己的对话里点，不在这里替员工点）；
 * - 不新开窗口、不改宿主：只是界面上换个地方看，关掉标签就不再看。
 */
import { reactive, watch } from 'vue'
import { Columns2 } from '@lucide/vue'
import { ensureLoaded, openTask, state } from '../../store'
import { openPanel, registerPanelTab } from '../../panels'
import WatchPanel from './WatchPanel.vue'

export const watchView = reactive({ id: '' })

/** 开始并排看一个任务。还没打开任何任务时，直接打开它（没有「旁边」可言） */
export function watchSideBySide(id: string) {
  if (!state.currentId || state.currentId === id) {
    void openTask(id)
    return
  }
  watchView.id = id
  void ensureLoaded(id)
  state.view = 'chat'
  openPanel('watch')
}

/** 切过去：看的任务变成当前任务，刚才手上的任务放到旁边接着看 */
export async function swapWatched() {
  const target = watchView.id
  if (!target) return
  const prev = state.currentId
  await openTask(target)
  watchView.id = prev && prev !== target ? prev : ''
  if (watchView.id) void ensureLoaded(watchView.id)
}

// 看的任务被删了：清掉
watch(
  () => state.conversations.map((c) => c.id).join(),
  () => {
    if (watchView.id && !state.conversations.some((c) => c.id === watchView.id)) watchView.id = ''
  },
)

registerPanelTab({
  id: 'watch',
  icon: Columns2,
  component: WatchPanel,
  label: 'ui.watch.title',
  onClose: () => {
    watchView.id = ''
  },
})
