import { reactive } from 'vue'
import { asOutputFile, current, openPreview, registerFeature, state } from '../../store'
import type { HostEvent } from '../../types'
import { registerPanelAction } from '../../panels'
import { filePathIn, resolvePath } from '../../filePaths'
import FollowToggle from './FollowToggle.vue'

/**
 * 右侧面板「跟着 AI 走」+ 点对话里的文件在面板打开（docs/architecture-audit/task.md B1，参照 Claude Code）。
 *
 * - 对话里提到的文件（AI 回答里的行内路径、工具卡片上的文件）点一下在面板里预览；
 * - 跟随（默认开、可关，记在本机）：AI 改完一个文件，面板换成那个文件；AI 开始跑命令，面板切到终端。
 *   只在面板开着的时候跟（员工关了面板不强行弹出来）；员工刚在面板里点过、滚过（8 秒内）不抢，
 *   免得正看着东西被换走。
 * 只看、只打开预览，不改任何文件，也不碰确认 / 权限。
 */

const Key = 'flyknit.followAi'
const TouchQuietMs = 8000

export const follow = reactive({
  on: localStorage.getItem(Key) !== '0',
})

export function setFollow(on: boolean) {
  follow.on = on
  localStorage.setItem(Key, on ? '1' : '0')
}

/** AI 改文件的工具（改完就跟过去） */
const WriteTools = new Set(['write_file', 'edit_file', 'multi_edit', 'edit_document', 'create_document', 'convert_document'])
/** 工具卡片上能点开的文件（读、写都算） */
const FileTools = new Set([...WriteTools, 'read_file', 'read_document'])

/** 工具参数里的文件路径（path / file_path / output_path） */
export function toolPath(name: string, args: string | undefined): string | null {
  if (!FileTools.has(name) || !args) return null
  try {
    const a = JSON.parse(args) as Record<string, unknown>
    const p = [a.path, a.file_path, a.output_path, a.output].find((x) => typeof x === 'string' && x.trim())
    return typeof p === 'string' ? p.trim() : null
  } catch {
    return null
  }
}

/** 在面板里打开一个文件（相对路径按当前对话的工作区补全）。认不出返回 false */
export function openInPanel(raw: string): boolean {
  const path = resolvePath(raw, current.value?.workspace)
  if (!path) return false
  const name = path.split(/[\\/]/).pop() || path
  void openPreview({ ...asOutputFile({ path, name, exists: true }), previewable: true })
  return true
}

let lastTouch = 0

function quiet(): boolean {
  return Date.now() - lastTouch < TouchQuietMs
}

/** 现在能不能跟：开着跟随、面板开着、事件是当前对话的、员工没在面板里忙 */
function mayFollow(conversationId: string): boolean {
  return follow.on && !state.rightClosed && conversationId === state.currentId && state.view === 'chat' && !quiet()
}

function observe(e: HostEvent) {
  if (e.type === 'tool.finished') {
    if (!e.ok || !mayFollow(e.conversationId)) return
    const t = state.byId[e.conversationId]?.tools[e.callId]
    if (!t || !WriteTools.has(t.name)) return
    const p = toolPath(t.name, t.args)
    // 正在看的就是这个文件：重新读一遍，显示改完的样子
    if (p) openInPanel(p)
    return
  }
  if (e.type === 'terminal.started') {
    if (mayFollow(e.run.conversationId)) state.rightTab = 'terminal'
  }
}

if (typeof document !== 'undefined') {
  // 点对话里的文件路径（markdown.ts 给行内路径加了 data-path；工具卡片自己调 openInPanel）
  document.addEventListener('click', (ev) => {
    const el = (ev.target as HTMLElement | null)?.closest?.('[data-path]') as HTMLElement | null
    if (!el || !el.closest('.scroller')) return
    const raw = el.dataset.path ?? ''
    if (!filePathIn(raw)) return
    if (openInPanel(raw)) {
      ev.preventDefault()
      ev.stopPropagation()
    }
  })
  // 员工在面板里点、滚、打字：一会儿内不跟，免得正看着的东西被换走
  const touch = (ev: Event) => {
    if ((ev.target as HTMLElement | null)?.closest?.('.right')) lastTouch = Date.now()
  }
  document.addEventListener('pointerdown', touch, true)
  document.addEventListener('wheel', touch, { capture: true, passive: true })
  document.addEventListener('keydown', touch, true)
}

registerFeature({ id: 'follow', observe })
registerPanelAction({ id: 'follow', component: FollowToggle, order: 10 })
