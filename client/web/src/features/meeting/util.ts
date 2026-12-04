/** 录音纪要的小工具：说话人标注、从 AI 纪要里取章节（纯函数，单独放方便复用） */

/** 说话人 → i18n 键（ui.meeting.speaker.*）和发言人序号；分不出返回 null */
export function speakerKey(speaker: string | undefined | null): { key: 'me' | 'remote' | 'n'; n: number } | null {
  if (speaker === 'me') return { key: 'me', n: 0 }
  if (speaker === 'remote') return { key: 'remote', n: 0 }
  const m = /^s(\d+)$/.exec(speaker ?? '')
  return m ? { key: 'n', n: Number(m[1]) + 1 } : null
}

/** 标签颜色：我 / 对方 / 发言人按序号轮换三种颜色 */
export function speakerClass(speaker: string | undefined | null) {
  const k = speakerKey(speaker)
  if (!k) return ''
  return k.key === 'n' ? `n${k.n % 3}` : k.key
}

/** [mm:ss] / [h:mm:ss] → 毫秒 */
export function parseClock(text: string): number | null {
  const parts = text.split(':').map((x) => Number(x))
  if (parts.length < 2 || parts.length > 3 || parts.some((x) => !Number.isFinite(x) || x < 0)) return null
  const [h, m, s] = parts.length === 3 ? parts : [0, parts[0], parts[1]]
  if (s >= 60 || (parts.length === 3 && m >= 60)) return null
  return ((h * 60 + m) * 60 + s) * 1000
}

const CHAPTER_HEADING = /^#{1,6}\s*(章节|chương|chapters?|mục lục|phân đoạn)/i
const LINE = /^\s*(?:[-*+]|\d+[.)、])?\s*\**\[?\s*((?:\d{1,2}:)?\d{1,2}:\d{2})\s*\]?\**\s*[-–—:：]?\s*(.+?)\s*$/

/**
 * 从 AI 纪要里取章节：优先取「## 章节」这一节里的「[03:15] 标题」行；
 * 没有这一节时，整篇里像这样开头的行也算（AI 有时会换个标题名）。
 */
export function parseChapters(markdown: string): { ms: number; title: string }[] {
  const lines = (markdown ?? '').replace(/\r\n/g, '\n').split('\n')
  const start = lines.findIndex((l) => CHAPTER_HEADING.test(l.trim()))
  const scope = start >= 0 ? sectionAfter(lines, start) : lines
  const out: { ms: number; title: string }[] = []
  for (const line of scope) {
    const m = LINE.exec(line)
    if (!m) continue
    const ms = parseClock(m[1])
    const title = m[2].replace(/\*\*/g, '').trim()
    if (ms === null || !title) continue
    out.push({ ms, title })
  }
  return out
}

function sectionAfter(lines: string[], i: number) {
  const level = (/^#+/.exec(lines[i].trim()) ?? ['##'])[0].length
  const rest: string[] = []
  for (const line of lines.slice(i + 1)) {
    const h = /^(#+)\s/.exec(line.trim())
    if (h && h[1].length <= level) break
    rest.push(line)
  }
  return rest
}

/** 导出用的几段文字（界面按当前语言给） */
export interface ExportLabels {
  /** 「2026-12-04 09:00 · 45:12」这样的一行 */
  meta: string
  summary: string
  notes: string
  attachments: string
}

/**
 * 导出 Word / TXT 的正文（Markdown）：标题、时间，AI 纪要（员工改过的优先，和面板上看到的一致），再接笔记和附件名。
 * 纪要里自己的标题往下降一级，放在「会议纪要」这一节下面；笔记是纯文字，按原样逐行放。
 */
export function exportMarkdown(title: string, summary: string, notes: string, attachments: string[], labels: ExportLabels): string {
  const parts = [`# ${title}`, labels.meta]
  const body = summary.trim()
  if (body) {
    parts.push(`## ${labels.summary}`, body.replace(/^(#{1,5})(\s)/gm, '#$1$2'))
  }
  const note = notes.trim()
  if (note) {
    // 笔记不是 Markdown：每行单独成段，开头的 # - 1. 之类不要被当成标题、列表
    parts.push(`## ${labels.notes}`, note.split(/\r?\n/).map((l) => l.replace(/^(\s*)([#>*+-])/, '$1\\$2').replace(/^(\s*\d+)([.)])/, '$1\\$2')).join('  \n'))
  }
  if (attachments.length) {
    parts.push(`## ${labels.attachments}`, attachments.map((a) => `- ${a}`).join('\n'))
  }
  return parts.join('\n\n') + '\n'
}

/** Markdown → 记事本里好读的纯文字：去掉 # ** ` 之类的标记，列表留「•」，表格留「|」分隔 */
export function markdownToPlain(text: string): string {
  return text
    .split(/\r?\n/)
    .filter((l) => !/^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$/.test(l)) // 表格的分隔行
    .map((l) =>
      l
        .replace(/^(#{1,6})\s+(.*)$/, (_m, h: string, s: string) => (h.length <= 2 ? `【${s}】` : s))
        .replace(/^(\s*)[-*+]\s+\[( |x|X)\]\s+/, (_m, sp: string, c: string) => `${sp}${c === ' ' ? '☐' : '☑'} `)
        .replace(/^(\s*)[-*+]\s+/, '$1• ')
        .replace(/^\s*>\s?/, '')
        .replace(/\*\*(.+?)\*\*|__(.+?)__/g, '$1$2')
        .replace(/(^|[^*])\*(?!\s)(.+?)\*(?!\*)/g, '$1$2')
        .replace(/~~(.+?)~~/g, '$1')
        .replace(/`([^`]+)`/g, '$1')
        .replace(/!\[([^\]]*)\]\([^)]*\)/g, '$1')
        .replace(/\[([^\]]+)\]\(([^)]+)\)/g, '$1（$2）')
        .replace(/\\([\\`*_{}[\]()#+\-.!>|])/g, '$1')
        .replace(/ {2}$/, ''),
    )
    .filter((l) => !/^\s*(-{3,}|\*{3,}|_{3,})\s*$/.test(l))
    .join('\n')
    .replace(/\n{3,}/g, '\n\n')
    .trim()
}
