import { reactive } from 'vue'

/** 「转到文件」（Ctrl+P，参照 Claude Code / VS Code）：在当前对话的工作区里按文件名找，回车打开 */
export const quickOpen = reactive({
  visible: false,
  open() {
    quickOpen.visible = true
  },
  close() {
    quickOpen.visible = false
  },
})
