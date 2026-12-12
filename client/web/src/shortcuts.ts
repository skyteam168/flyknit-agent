import { bridge } from './bridge'
import { state } from './store'
import type { ShortcutInfo } from './types'

/**
 * 快捷键分派。
 *
 * 命令表来自宿主（Flyknit.Core/Settings/Shortcuts.cs），这里只负责：
 * 把一次按键翻成统一写法 → 查表找到命令 id → 执行注册的处理函数。
 *
 * 加一条快捷键 = 宿主表里加一行 + 这里注册一个 handler + i18n 加个名字，
 * 不用动设置面板，也不用在各个组件里散落 keydown 判断。
 */

type Handler = () => void

const handlers = new Map<string, Handler>()

export function registerShortcut(id: string, run: Handler) {
  handlers.set(id, run)
}

export function hasHandler(id: string) {
  return handlers.has(id)
}

const PunctuationCodes: Record<string, string> = {
  Backquote: '`', Backslash: '\\', Period: '.', Comma: ',', Semicolon: ';', Slash: '/',
  BracketLeft: '[', BracketRight: ']', Minus: '-', Equal: '=', Quote: "'",
}

/** 浏览器 KeyboardEvent → "Ctrl+Shift+B"，和宿主的 Normalize 保持同一种写法 */
export function describeEvent(e: KeyboardEvent): string {
  const parts: string[] = []
  if (e.ctrlKey) parts.push('Ctrl')
  if (e.altKey) parts.push('Alt')
  if (e.shiftKey) parts.push('Shift')
  if (e.metaKey) parts.push('Meta')

  // 标点按 e.code 认：按住 Shift 时 e.key 是上档字符（\\ 变 |、` 变 ~），表里写的是下档那个
  let key = PunctuationCodes[e.code] ?? e.key
  // Mac 上按住 Option 时 e.key 是特殊字符（⌥S 是 ß、⌥T 是 †，⌥E 是 Dead），改快捷键会记成「Ctrl+Alt+ß」，
  // 宿主认不出就不注册 —— 看起来就是「按了没反应」。按住 Option 时字母、数字按物理键认
  if (e.altKey && /^Key[A-Z]$/.test(e.code)) key = e.code.slice(3)
  else if (e.altKey && /^Digit[0-9]$/.test(e.code)) key = e.code.slice(5)
  if (key === ' ') key = 'Space'
  else if (key === 'Escape') key = 'Escape'
  else if (key.startsWith('Arrow')) key = key.slice(5)
  else if (key === '+') key = '='
  else if (key.length === 1) key = key.toUpperCase()
  else key = key.charAt(0).toUpperCase() + key.slice(1)

  // 只按住修饰键不算一个快捷键
  if (['Control', 'Alt', 'Shift', 'Meta'].includes(e.key)) return ''
  parts.push(key)
  return parts.join('+')
}

/** Mac 外壳（macHost.ts 在 <html> 上标了 data-host="mac"） */
export function isMacHost(): boolean {
  return document.documentElement.dataset.host === 'mac'
}

/** Mac 上按键用系统的符号显示，和菜单栏、访达里的写法一样 */
const MacSymbols: Record<string, string> = {
  Meta: '⌘',
  Ctrl: '⌃',
  Alt: '⌥',
  Shift: '⇧',
  Backspace: '⌫',
  Delete: '⌦',
  Enter: '↩',
  Escape: 'esc',
  Up: '↑',
  Down: '↓',
  Left: '←',
  Right: '→',
}

/** 显示用：把 "Shift+Meta+B" 拆成一个个按键（Mac 上换成符号）。存、比较一律用原来的写法 */
export function keyParts(binding: string): string[] {
  if (!binding) return []
  const parts = binding.split('+')
  return isMacHost() ? parts.map((p) => MacSymbols[p] ?? p) : parts
}

/** 显示用：一整串。Windows 照原样 "Ctrl+K"，Mac 是 "⌘K" */
export function displayKeys(binding: string): string {
  return isMacHost() ? keyParts(binding).join('') : binding
}

/** 正在输入框里打字时，除了带修饰键的快捷键都让给输入 */
function isTyping(target: EventTarget | null): boolean {
  const el = target as HTMLElement | null
  if (!el) return false
  const tag = el.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || el.isContentEditable
}

let bindings: ShortcutInfo[] = []

export function setBindings(list: ShortcutInfo[]) {
  bindings = list
}

/** 某个命令现在绑的键（员工可能改过），菜单里提示用；没绑是空串 */
export function keysFor(id: string): string {
  return bindings.find((b) => b.id === id)?.binding ?? ''
}

/** 正在录制新按键时，所有快捷键暂停，否则按下的键会被当成命令执行 */
let capturing = false

export function setCapturing(on: boolean) {
  capturing = on
}

/** 编码模式的代码编辑器（Monaco）里自己用的键：添加到对话、快速修改、保存。焦点在编辑器里时让给编辑器 */
const EditorKeys = new Set(['ctrl+l', 'ctrl+k', 'ctrl+s', 'meta+l', 'meta+k', 'meta+s'])

function onKeyDown(e: KeyboardEvent) {
  if (capturing) return
  const pressed = describeEvent(e)
  if (!pressed) return
  if (EditorKeys.has(pressed.toLowerCase()) && (e.target as HTMLElement | null)?.closest?.('.monaco-editor')) return

  const hit = bindings.find((b) => b.binding && b.binding.toLowerCase() === pressed.toLowerCase())
  if (!hit) return

  // Enter / Shift+Enter 由输入框自己处理，这里不抢
  if (hit.fixed) return

  const bare = !e.ctrlKey && !e.altKey && !e.metaKey
  if (isTyping(e.target) && bare) return

  const run = handlers.get(hit.id)
  if (!run) return
  e.preventDefault()
  e.stopPropagation()
  run()
}

export function startShortcuts() {
  window.addEventListener('keydown', onKeyDown, { capture: true })
}

export async function loadShortcuts() {
  const list = await bridge.listShortcuts().catch(() => [])
  state.shortcuts = list
  setBindings(list)
}
