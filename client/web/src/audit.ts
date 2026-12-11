import type { SecurityEvent } from './types'
import { messages } from './i18n/messages'

// 审计记录的分类。本机只存了工具名、命令原文和拦截原因，类型从这几样推出来：
// 原因由客户端用中文写入（不随界面语言变），所以按中文关键字认网络拦截是稳的。
export type AuditType = 'command' | 'file' | 'network' | 'config' | 'other'

export const auditTypes: AuditType[] = ['command', 'file', 'network', 'config', 'other']

const fileTools = new Set(['write_file', 'edit_file', 'delete_path', 'read_file', 'list_dir', 'search_files'])
const hasUrl = (s: string) => /\b(https?|ftp):\/\//i.test(s)

export function auditType(e: SecurityEvent): AuditType {
  if (e.tool === 'security_settings') return 'config'
  if (e.decision === 'allowed' || /网络白名单|网址|访问网络/.test(e.reason) || (e.tool === 'open_app' && hasUrl(e.detail))) return 'network'
  if (fileTools.has(e.tool)) return 'file'
  if (e.tool === 'run_shell' || e.tool === 'open_app') return 'command'
  return 'other'
}

export type AuditRange = 'today' | 'week' | 'month'

export function inRange(e: SecurityEvent, range: '' | AuditRange) {
  if (!range) return true
  const at = new Date(e.createdAt).getTime()
  if (range === 'today') {
    const start = new Date()
    start.setHours(0, 0, 0, 0)
    return at >= start.getTime()
  }
  const days = range === 'week' ? 7 : 30
  return at >= Date.now() - days * 86400000
}

type Translate = (key: string, values?: Record<string, unknown>) => string
let zhTitleToKey: Map<string, string> | null = null

/**
 * 记录正文按界面语言显示。安全设置的改动由宿主写成「中文标题」：开启 → 关闭 存下来（服务端审计也是这份），
 * 越南语、英语界面直接显示就是整句中文；这里按中文标题认回是哪一项，换成当前语言。认不出就原样显示。
 */
export function auditDetail(e: SecurityEvent, t: Translate): string {
  if (e.tool !== 'security_settings') return e.detail
  const m = /^「(.+)」：(.*) → (.*)$/.exec(e.detail)
  if (!m) return e.detail
  if (!zhTitleToKey) {
    const items = messages['zh-CN'].ui.security.items as Record<string, { title: string }>
    zhTitleToKey = new Map(Object.entries(items).map(([k, v]) => [v.title, k]))
  }
  const key = zhTitleToKey.get(m[1])
  const name = key ? t(`ui.security.items.${key}.title`) : m[1]
  const value = (v: string) => (v === '开启' ? t('ui.security.valueOn') : v === '关闭' ? t('ui.security.valueOff') : v)
  return t('ui.security.changeDetail', { name, from: value(m[2]), to: value(m[3]) })
}
