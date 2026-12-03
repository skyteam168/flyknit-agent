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
