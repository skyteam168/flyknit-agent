import { nextTick, reactive, watch } from 'vue'
import { registerPanelAction } from '../../panels'
import { asOutputFile, openPreview, registerFeature, state } from '../../store'
import { openPanel } from '../../panels'
import { panelWindow } from '../../windowMode'
import DetachButton from './DetachButton.vue'

/**
 * 面板拆成独立窗口（task.md B5）——主窗口这一边：
 * 顶栏「在新窗口打开」→ 宿主开一个面板窗口（同一个宿主、同一份对话，见 WebBridge.AttachView），主窗口的面板收起；
 * 面板窗口关掉（或点了「放回主窗口」）时宿主发 panelWindow.closed，主窗口把面板放回来。
 */
export const detached = reactive({
  conversationId: null as string | null,
  /** 拆出去时看的标签 / 文件：放回来时照原样打开 */
  tab: null as string | null,
  file: null as string | null,
})

if (!panelWindow) {
  registerPanelAction({ id: 'detach', component: DetachButton, order: 900 })

  registerFeature({
    id: 'panelwindow',
    observe(e) {
      if ((e as { type: string }).type !== 'panelWindow.closed') return
      const id = (e as { conversationId?: string }).conversationId ?? null
      if (detached.conversationId !== id) return
      const { tab, file } = detached
      detached.conversationId = null
      if (state.currentId !== id) return
      state.rightClosed = false
      if (file) void openPreview(asOutputFile({ path: file, name: file.split(/[\\/]/).pop() ?? file, exists: true }))
      else openPanel(tab || 'session')
    },
  })

  // 切回拆出去的那个对话：主窗口的面板保持收起（面板在另一个窗口里）
  watch(
    () => state.currentId,
    (id) => {
      if (id && id === detached.conversationId) void nextTick(() => (state.rightClosed = true))
    },
  )
}
