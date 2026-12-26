import { reactive } from 'vue'
import { i18n } from '../../i18n'
import { state } from '../../store'
import { registerPanelAction, tabLabelKey } from '../../panels'
import AskAiBubble from './AskAiBubble.vue'

/**
 * 选中内容「问 AI」（task.md B3，参照 Claude Code）：在右侧面板里（预览、终端、改动……）选中一段，
 * 旁边冒出「问 AI」小按钮，点一下这段作为引用放进输入框，光标停在「你的问题」上。
 * 只往输入框里放文字，不自动发送；员工自己看过、改过再发。
 * 文档画布有自己的「让 AI 改这段」按钮，这里不管画布；输入框、文本框里的选中也不管。
 */

const MaxChars = 4000

export const ask = reactive({
  /** 选中的文字；空 = 不显示按钮 */
  text: '',
  /** 从哪选的（文件名、「终端」……） */
  source: '',
  x: 0,
  y: 0,
})

export function clearAsk() {
  ask.text = ''
}

/** 把选中的这段作为引用放进输入框 */
export function askAboutSelection() {
  let text = ask.text.trim()
  if (!text) return
  if (text.length > MaxChars) text = text.slice(0, MaxChars) + '\n' + i18n.global.t('ui.askai.truncated')
  const quoted = text.split('\n').map((l) => '> ' + l).join('\n')
  const value = i18n.global.t('ui.askai.fill', { source: ask.source, text: quoted })
  window.dispatchEvent(new CustomEvent('flyknit:insert-quote', { detail: value }))
  clearAsk()
  document.getSelection()?.removeAllRanges()
}

let lastPointer = { x: 0, y: 0 }

/** 选区在面板的哪一块：预览里用文件名，其它用标签名 */
function sourceOf(node: Node): string | null {
  const el = (node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement) as HTMLElement | null
  if (!el || !el.closest('.right')) return null
  // 画布自己有按钮；可编辑的地方（输入框、编辑器）不弹
  if (el.closest('.doc, input, textarea, [contenteditable="true"], .monaco-editor')) return null
  if (el.closest('.preview')) return state.preview?.file.name ?? i18n.global.t('ui.right.preview')
  return i18n.global.t(tabLabelKey(state.rightTab || 'preview'))
}

function onSelectionDone() {
  const sel = document.getSelection()
  const text = sel?.toString() ?? ''
  if (!sel || sel.rangeCount === 0 || !text.trim()) {
    // 终端（xterm）的选中不在 DOM 里，由它自己报；这里不清
    if (ask.source !== i18n.global.t('ui.right.terminal') || !ask.text) clearAsk()
    return
  }
  const source = sourceOf(sel.anchorNode!)
  if (!source || sourceOf(sel.focusNode!) === null) {
    clearAsk()
    return
  }
  const rect = sel.getRangeAt(0).getBoundingClientRect()
  ask.text = text
  ask.source = source
  // 按钮放在选区末尾下方；选区算不出位置（比如跨了隐藏元素）就放在鼠标松开的地方
  ask.x = rect.width || rect.height ? rect.right : lastPointer.x
  ask.y = rect.width || rect.height ? rect.bottom : lastPointer.y
}

if (typeof document !== 'undefined') {
  document.addEventListener('pointerup', (e) => {
    lastPointer = { x: e.clientX, y: e.clientY }
    // 等浏览器把选区更新完
    setTimeout(onSelectionDone, 0)
  })
  document.addEventListener('keyup', (e) => {
    if (e.shiftKey || e.key === 'Shift') onSelectionDone()
    if (e.key === 'Escape') clearAsk()
  })
  // 面板里滚动：按钮位置对不上了，先收起来
  document.addEventListener('scroll', (e) => {
    if ((e.target as HTMLElement | null)?.closest?.('.right')) clearAsk()
  }, true)
  // 编码终端（xterm）选中文字时报上来（features/code/XTermView.vue）
  window.addEventListener('flyknit:terminal-selection', (e) => {
    const text = (e as CustomEvent<string>).detail ?? ''
    if (!text.trim()) {
      if (ask.source === i18n.global.t('ui.right.terminal')) clearAsk()
      return
    }
    ask.text = text
    ask.source = i18n.global.t('ui.right.terminal')
    ask.x = lastPointer.x
    ask.y = lastPointer.y
  })
}

// 按钮本身挂在面板顶栏的扩展点上（只渲染一个传送到 body 的浮动按钮，顶栏里不占位置）
registerPanelAction({ id: 'askai', component: AskAiBubble, order: 999 })
