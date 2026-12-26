import { reactive } from 'vue'
import { registerPanelAction } from '../../panels'
import { registerShortcut } from '../../shortcuts'
import { state } from '../../store'
import ActivityButton from './ActivityButton.vue'

/**
 * 活动浮层（task.md B6，参照 Claude Code 的活动面板）：面板顶栏一个按钮（Ctrl+Shift+E），
 * 弹出这个对话的概况——环境（工作区、权限、项目 / 分支）、连接器、输出内容、更改（含盯着的 PR），
 * 每块点进去打开对应的面板标签；点外面就关。只读，不改任何东西。
 */
export const activity = reactive({ open: false })

export function toggleActivity(open = !activity.open) {
  activity.open = open
}

registerPanelAction({ id: 'activity', component: ActivityButton, order: 20 })
registerShortcut('panel.overview', () => {
  if (state.view !== 'chat' || !state.currentId) return
  // 面板收着时先打开面板，按钮在面板顶栏上
  state.rightClosed = false
  toggleActivity()
})
