/** 搜索面板（Ctrl+K，参照 Claude 桌面端）开没开。侧栏「搜索」和快捷键都改这里 */
import { reactive } from 'vue'

export const searchUi = reactive({ open: false })

export function openSearch() {
  searchUi.open = true
}

export function closeSearch() {
  searchUi.open = false
}
