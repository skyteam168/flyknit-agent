import { reactive } from 'vue'

/** 对话内查找（⌘F / Ctrl+F）：只是开关，查找本身用浏览器自带的 window.find（WebView2、WKWebView 都有） */
export const findUi = reactive({ open: false, text: '', missed: false })

export function openFind() {
  findUi.open = true
  findUi.missed = false
  window.dispatchEvent(new CustomEvent('flyknit:find-focus'))
}

export function closeFind() {
  findUi.open = false
  findUi.missed = false
  window.getSelection()?.removeAllRanges()
}

type FindFn = (text: string, caseSensitive: boolean, backwards: boolean, wrap: boolean) => boolean

/** 找下一个 / 上一个，找不到返回 false。window.find 不在 TS 的类型里，非标准但两个内核都支持 */
export function findNext(backwards = false): boolean {
  const text = findUi.text.trim()
  if (!text) return true
  const find = (window as unknown as { find?: FindFn }).find
  const ok = typeof find === 'function' ? find.call(window, text, false, backwards, true) : false
  findUi.missed = !ok
  return ok
}
