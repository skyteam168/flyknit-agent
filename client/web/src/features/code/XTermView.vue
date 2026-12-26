<script setup lang="ts">
/**
 * 一个终端画面（xterm.js）：员工自己的 PowerShell（id），或者 AI 在伪控制台里跑的后台命令（run）。
 * 键盘输入原样交给宿主；跟着面板大小调行列数。
 */
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import '@xterm/xterm/css/xterm.css'
import { bridge } from '../../bridge'
import { attachPty, attachRun, detachPty, detachRun } from './pty'
import { editorPrefs } from './prefs'
import { isMacHost } from '../../shortcuts'

const props = defineProps<{ id?: string; run?: { conversationId: string; runId: string; seed?: string | null; ended?: boolean } }>()

const send = (data: string) =>
  props.run
    ? !props.run.ended && void bridge.writePtyRun(props.run.conversationId, props.run.runId, data).catch(() => {})
    : props.id && void bridge.writePty(props.id, data).catch(() => {})
const resizeHost = (cols: number, rows: number) =>
  props.run
    ? void bridge.resizePtyRun(props.run.conversationId, props.run.runId, cols, rows).catch(() => {})
    : props.id && void bridge.resizePty(props.id, cols, rows).catch(() => {})
const host = ref<HTMLElement>()
let term: Terminal | null = null
let fit: FitAddon | null = null
let resize: ResizeObserver | null = null
let observer: MutationObserver | null = null
let timer = 0
let stopPrefs: (() => void) | null = null

const css = (name: string) => getComputedStyle(document.documentElement).getPropertyValue(name).trim()

/**
 * 16 色：浅色底用深一档的颜色（参照 VS Code 浅色主题）。xterm 自带的是给黑底配的，
 * 在白底上「白 / 亮白」几乎看不见——PowerShell 把敲的数字、参数染成亮白，屏幕上就只剩淡淡的影子。
 */
const lightAnsi = {
  black: '#000000', red: '#cd3131', green: '#107c10', yellow: '#949800', blue: '#0451a5', magenta: '#bc05bc', cyan: '#0598bc', white: '#555555',
  brightBlack: '#666666', brightRed: '#cd3131', brightGreen: '#14ce14', brightYellow: '#b5ba00', brightBlue: '#0451a5', brightMagenta: '#bc05bc', brightCyan: '#0598bc', brightWhite: '#a5a5a5',
}
const darkAnsi = {
  black: '#000000', red: '#cd3131', green: '#0dbc79', yellow: '#e5e510', blue: '#2472c8', magenta: '#bc3fbc', cyan: '#11a8cd', white: '#e5e5e5',
  brightBlack: '#666666', brightRed: '#f14c4c', brightGreen: '#23d18b', brightYellow: '#f5f543', brightBlue: '#3b8eea', brightMagenta: '#d670d6', brightCyan: '#29b8db', brightWhite: '#e5e5e5',
}
/** 背景亮不亮：看实际算出来的背景色，不猜主题设置（跟随系统时 data-theme 不一定有） */
function isLight(color: string) {
  const m = color.match(/\d+(\.\d+)?/g)
  if (!m || m.length < 3) return true
  const [r, g, b] = m.map(Number)
  return 0.299 * r + 0.587 * g + 0.114 * b > 140
}
const theme = () => {
  const bg = host.value ? getComputedStyle(host.value).backgroundColor : ''
  return {
    ...(isLight(bg) ? lightAnsi : darkAnsi),
    background: css('--cloth') || '#ffffff',
    foreground: css('--ink') || '#18181b',
    cursor: css('--indigo') || '#1e66fd',
    cursorAccent: css('--cloth') || '#ffffff',
    selectionBackground: 'rgba(30, 102, 253, 0.28)',
  }
}

/**
 * Windows 的终端是系统伪控制台（ConPTY）：窗口变宽变窄时它自己重排、重画一遍。
 * 不告诉 xterm 的话两边一起重排，光标位置对不上——拖面板之后再打字，字会盖到提示符上（「PS 11 AIworks>」）。
 * Win10 的 ConPTY 旧（< 21376），xterm 不重排、用它的换行规则；Win11 两边都能正确重排。
 * 系统版本从 WebView2 的 userAgentData 拿（13 及以上是 Win11），拿不到按 Win10 处理（宁可少重排，不能错位）。
 */
async function windowsPty(): Promise<{ backend: 'conpty'; buildNumber: number } | null> {
  if (isMacHost()) return null
  let build = 19045
  try {
    const data = (navigator as Navigator & { userAgentData?: { platform?: string; getHighEntropyValues(h: string[]): Promise<{ platformVersion?: string }> } }).userAgentData
    if (data && data.platform && data.platform !== 'Windows') return null
    const v = data ? await data.getHighEntropyValues(['platformVersion']) : null
    if (v?.platformVersion && Number(v.platformVersion.split('.')[0]) >= 13) build = 22000
  } catch {
    // 拿不到版本：按 Win10 处理
  }
  return { backend: 'conpty', buildNumber: build }
}

function refit() {
  if (!term || !fit || !host.value?.clientWidth) return
  fit.fit()
  // 拖动面板时别每一像素都告诉宿主
  clearTimeout(timer)
  timer = window.setTimeout(() => term && resizeHost(term.cols, term.rows), 120)
}

onMounted(() => {
  term = new Terminal({
    fontFamily: "'Cascadia Mono', 'Cascadia Code', Consolas, 'Courier New', monospace",
    // 字号跟着编辑器外观里设的走（员工把代码字调大了，终端也一起大）
    fontSize: editorPrefs.fontSize,
    cursorBlink: true,
    scrollback: 5000,
    allowProposedApi: false,
    // 程序自己挑的颜色和背景太接近时自动调深 / 调浅（VS Code 同样的默认值）
    minimumContrastRatio: 4.5,
    theme: theme(),
  })
  fit = new FitAddon()
  term.loadAddon(fit)
  term.open(host.value!)
  refit()
  // 第一次的大小马上告诉宿主（终端是按 120 列开的），别让提示符先按错的宽度画出来
  clearTimeout(timer)
  if (term.cols && term.rows) resizeHost(term.cols, term.rows)
  void windowsPty().then((pty) => {
    if (pty && term) term.options.windowsPty = pty
  })
  const write = (data: string) => term?.write(data)
  if (props.run) attachRun(props.run.conversationId, props.run.runId, props.run.seed, write)
  else if (props.id) attachPty(props.id, write)
  term.onData(send)
  // 选中文字时报给「问 AI」（features/askai）：xterm 的选中不在页面 DOM 里，页面自己看不到
  term.onSelectionChange(() => window.dispatchEvent(new CustomEvent('flyknit:terminal-selection', { detail: term?.getSelection() ?? '' })))
  resize = new ResizeObserver(refit)
  resize.observe(host.value!)
  observer = new MutationObserver(() => term && (term.options.theme = theme()))
  observer.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] })
  term.focus()
  stopPrefs = watch(() => editorPrefs.fontSize, (n) => {
    if (!term) return
    term.options.fontSize = n
    refit()
  })
})

onBeforeUnmount(() => {
  stopPrefs?.()
  clearTimeout(timer)
  if (props.run) detachRun(props.run.conversationId, props.run.runId)
  else if (props.id) detachPty(props.id)
  resize?.disconnect()
  observer?.disconnect()
  term?.dispose()
})
</script>

<template>
  <div ref="host" class="xterm-host" />
</template>

<style scoped>
.xterm-host {
  flex: 1;
  min-width: 0;
  min-height: 0;
  padding: 4px 0 0 8px;
  background: var(--cloth);
}
</style>
