/**
 * 分享对话（宿主 Core/Sharing，服务端 routers/shares.py，docs/conversation-share.md）。
 *
 * - 回答下面点「分享」→ 勾选消息（默认整段）→ 生成链接，在分享弹窗里设范围、邀请人和部门、权限设置；
 * - 同事点链接（flyknit://share/编号）或在「分享」页粘贴链接 → 只读打开，可以「复制到我的任务」接着问；
 * - 谁能看、谁能管全在服务端判断；这里只按服务端回的角色显示按钮。
 *
 * 认人按域账号；「部门外」= 全公司范围、邀请别的部门的人或部门（IT 开 share_outside_department 才行）。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { openConversation, openPath, refreshList, registerFeature, state, toast } from '../../store'
import { i18n } from '../../i18n'
import type { HostEvent } from '../../types'
import { registerPage } from '../../pages'
import { registerPanelAction } from '../../panels'
import PanelShareButton from './PanelShareButton.vue'

export type ShareScope = 'invited' | 'department' | 'company'
export type ShareRole = 'owner' | 'manager' | 'reader'

export interface ShareSettings {
  allow_outside: boolean
  outside_managers_only: boolean
  member_admin: 'manager' | 'reader'
}

export interface ShareMember {
  id: number
  kind: 'person' | 'department'
  key: string
  display: string
  role: 'reader' | 'manager'
}

export interface ShareSummary {
  id: string
  title: string
  owner: string
  owner_department: string
  scope: ShareScope
  message_count: number
  views: number
  role: ShareRole | ''
  created_at: string
  updated_at: string
  /** 到期时间（空 = 一直有效）；过期后只有分享人和可管理的人还能打开 */
  expires_at?: string | null
  expired?: boolean
}

export interface ShareFile {
  id: string
  name: string
  mime: string
  size: number
}

export interface ShareDetail extends ShareSummary {
  messages: { role: 'user' | 'assistant'; content: string; at: string }[]
  settings: ShareSettings
  members: ShareMember[] | null
  /** 只有分享人打开时才有：来自本机哪个对话（「更新内容」用） */
  conversation_id?: string
  files?: ShareFile[]
}

/** 附件上传结果（宿主 ShareFeature.FileUploadResult） */
interface FileUploadResult {
  uploaded: string[]
  skipped: { name: string; reason: string }[]
}

export interface DirectoryEntry {
  kind: 'person' | 'department'
  key: string
  display: string
  department: string
  account?: string
}

interface Reply<T> {
  ok: boolean
  data?: T
  link?: string
  status?: number
  message?: string
}

const SeenKey = 'flyknit.share.seen'

function readSeen(): string[] {
  try {
    const v = JSON.parse(localStorage.getItem(SeenKey) ?? '[]')
    return Array.isArray(v) ? v.filter((x) => typeof x === 'string') : []
  } catch {
    return []
  }
}

export const share = reactive({
  loaded: false,
  allowed: false,
  outsideAllowed: false,
  attachmentsAllowed: false,
  attachmentMb: 0,
  me: null as { key: string; name: string; department: string } | null,
  /** 勾选要分享的消息 */
  picking: null as { conversationId: string; preselect: string | null; shareId: string | null } | null,
  /** 分享弹窗（刚建好的，或者从「我分享的」里点开管理） */
  managing: null as { id: string; link: string } | null,
  /** 分享图片（第三期）：勾选的消息排成长图预览，保存 / 复制 */
  poster: null as { conversationId: string; ids: string[] } | null,
  /** 只读查看 */
  viewing: null as { id: string; loading: boolean; error: string; data: ShareDetail | null; link: string } | null,
  mine: [] as ShareSummary[],
  inbox: [] as ShareSummary[],
  seen: readSeen(),
})

export async function call<T>(method: string, params: Record<string, unknown> = {}): Promise<Reply<T>> {
  try {
    return await bridge.share<Reply<T>>(method, params)
  } catch (e) {
    return { ok: false, message: e instanceof Error ? e.message : String(e) }
  }
}

export async function loadShareStatus() {
  const r = await call<{
    allowed: boolean
    outside_allowed: boolean
    attachments_allowed?: boolean
    attachment_mb?: number
    me: { key: string; name: string; department: string }
  }>('status')
  share.loaded = true
  share.allowed = !!r.ok && !!r.data?.allowed
  share.outsideAllowed = !!r.ok && !!r.data?.outside_allowed
  share.attachmentsAllowed = !!r.ok && !!r.data?.attachments_allowed
  share.attachmentMb = r.data?.attachment_mb ?? 0
  share.me = r.data?.me ?? null
  if (r.ok) void loadInbox()
}

export async function loadMine() {
  const r = await call<ShareSummary[]>('mine')
  if (r.ok) share.mine = r.data ?? []
}

export async function loadInbox() {
  const r = await call<ShareSummary[]>('inbox')
  if (r.ok) share.inbox = r.data ?? []
}

/** 「分享给我的」里还没打开过的条数（左侧菜单的小红点） */
export function unseenCount(): number {
  return share.inbox.filter((s) => !share.seen.includes(s.id)).length
}

function markSeen(id: string) {
  if (share.seen.includes(id)) return
  share.seen = [...share.seen, id].slice(-500)
  try {
    localStorage.setItem(SeenKey, JSON.stringify(share.seen))
  } catch {
    // 存不了只是小红点多亮一会
  }
}

export function startShare(conversationId: string, preselect: string | null = null) {
  share.picking = { conversationId, preselect, shareId: null }
}

const t = (key: string, args?: Record<string, unknown>) => i18n.global.t(key, args ?? {})

export interface ShareOptions {
  expiryDays: number
  attach: boolean
}

/** 附件有没传上去的：说一声是哪几个、为什么 */
function reportFiles(files: FileUploadResult | undefined) {
  if (files?.skipped.length) {
    toast(t('ui.share.filesSkipped', { list: files.skipped.map((f) => `${f.name}（${f.reason}）`).join('；') }))
  }
}

export async function createShare(conversationId: string, title: string, messageIds: string[], opts: ShareOptions): Promise<boolean> {
  const r = await call<ShareSummary>('create', {
    conversationId, title, messageIds, scope: 'invited',
    expiryDays: opts.expiryDays, attach: opts.attach && share.attachmentsAllowed, attachmentMb: share.attachmentMb,
  }) as Reply<ShareSummary> & { files?: FileUploadResult }
  if (!r.ok || !r.data) {
    toast(r.message || t('ui.share.failed'))
    return false
  }
  reportFiles(r.files)
  share.picking = null
  share.managing = { id: r.data.id, link: r.link ?? '' }
  void loadMine()
  return true
}

export async function replaceContent(id: string, conversationId: string, title: string, messageIds: string[], attach = false) {
  const r = await call<ShareSummary>('content', {
    id, conversationId, title, messageIds, attach: attach && share.attachmentsAllowed, attachmentMb: share.attachmentMb,
  }) as Reply<ShareSummary> & { files?: FileUploadResult }
  if (!r.ok) {
    toast(r.message || t('ui.share.failed'))
    return false
  }
  reportFiles(r.files)
  share.picking = null
  toast(t('ui.share.updated'))
  void loadMine()
  return true
}

export async function openShare(idOrLink: string) {
  let id = idOrLink.trim()
  if (!/^[A-Za-z0-9_-]{16,40}$/.test(id)) {
    const r = await bridge.share<{ id: string | null }>('parseLink', { text: id }).catch(() => ({ id: null }))
    if (!r.id) {
      toast(t('ui.share.badLink'))
      return
    }
    id = r.id
  }
  share.viewing = { id, loading: true, error: '', data: null, link: '' }
  const r = await call<ShareDetail>('open', { id })
  if (share.viewing?.id !== id) return
  share.viewing.loading = false
  if (!r.ok || !r.data) {
    share.viewing.error = r.message || t('ui.share.cannotOpen')
    return
  }
  share.viewing.data = r.data
  share.viewing.link = r.link ?? ''
  markSeen(id)
}

export async function copyToTask(id: string) {
  type R = { ok: boolean; conversationId?: string; message?: string }
  const r: R = await bridge.share<R>('copyToTask', { id }).catch((e) => ({ ok: false, message: String(e) }))
  if (!r.ok || !r.conversationId) {
    toast(r.message || t('ui.share.failed'))
    return
  }
  share.viewing = null
  state.view = 'chat'
  await refreshList()
  await openConversation(r.conversationId)
  toast(t('ui.share.copied'))
}

/** 下载附件到「下载\FlyknitBuddy 分享附件」，下好了在资源管理器里定位（不直接运行别人发来的文件） */
export async function downloadFile(id: string, file: ShareFile) {
  const r = await bridge.share<{ ok: boolean; path?: string; message?: string }>('download', { id, fileId: file.id, name: file.name })
    .catch((e) => ({ ok: false, message: String(e) }) as { ok: boolean; path?: string; message?: string })
  if (!r.ok || !r.path) {
    toast(r.message || t('ui.share.failed'))
    return
  }
  toast(t('ui.share.downloaded', { name: file.name }))
  await openPath(r.path)
}

export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} KB`
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`
}

export async function copyLink(link: string) {
  try {
    await navigator.clipboard.writeText(link)
    toast(t('ui.share.linkCopied'))
  } catch {
    toast(link)
  }
}

registerFeature({
  id: 'share',
  eventPrefix: 'share.',
  onEvent: (e: HostEvent) => {
    if (e.type === 'share.open') void openShare(e.id)
  },
  onAppChanged: () => void loadShareStatus(),
})

// 左侧导航的整页：用到时才加载（src/pages.ts）
registerPage('shares', () => import('./SharesPage.vue'))

// 面板顶栏的「分享」（task.md B7）
registerPanelAction({ id: 'share', component: PanelShareButton, order: 5 })
