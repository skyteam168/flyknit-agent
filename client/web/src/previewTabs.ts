import { reactive, watch } from 'vue'
import { closePreview, openPreview, state } from './store'
import type { OutputFile } from './types'

/**
 * 预览里一次开多个文件（task.md B2，参照 Claude Code 的文件标签）：
 * 打开过的文件按打开顺序排成一排标签，点一下切过去（重新读，看到最新内容），× 关掉。
 * 只在界面这边记，最多 10 个，换对话不清（文件和对话无关）。
 */
const Max = 10

export const previewTabs = reactive<{ files: OutputFile[] }>({ files: [] })

watch(
  () => state.preview?.file,
  (f) => {
    if (!f || previewTabs.files.some((x) => x.path === f.path)) return
    previewTabs.files.push(f)
    if (previewTabs.files.length > Max) previewTabs.files.splice(0, previewTabs.files.length - Max)
  },
)

export function switchPreviewTab(f: OutputFile) {
  if (state.preview?.file.path !== f.path) void openPreview(f)
}

/** 关掉一个标签：关的是正在看的就换到旁边那个，一个都不剩就关预览 */
export function closePreviewTab(path: string) {
  const i = previewTabs.files.findIndex((x) => x.path === path)
  if (i < 0) return
  previewTabs.files.splice(i, 1)
  if (state.preview?.file.path !== path) return
  const next = previewTabs.files[Math.min(i, previewTabs.files.length - 1)]
  if (next) void openPreview(next)
  else closePreview()
}

/** 预览整个关掉时标签也清掉 */
watch(
  () => !!state.preview,
  (open) => {
    if (!open) previewTabs.files = []
  },
)
