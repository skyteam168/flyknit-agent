/**
 * 把 AI 的回答（Markdown）整理成适合念出来的文字，再按句子切段。
 * 纯函数，不碰界面，方便单独检查。
 */

export type SpeechLang = 'zh-CN' | 'vi-VN' | 'en-US'

export interface SpeakLabels {
  /** 代码块念成这句话（不念代码本身） */
  code: string
  /** 表格念成这句话 */
  table: string
}

/** 去掉 Markdown 符号：代码块、表格、图片、链接、标题井号、加粗星号、列表符号 */
export function toSpeakable(markdown: string, labels: SpeakLabels): string {
  let s = markdown.replace(/\r\n/g, '\n')
  // 代码块：只说「这里有一段代码」
  s = s.replace(/```[\s\S]*?(```|$)/g, `\n${labels.code}\n`)
  // 表格：连续的 | 行换成一句话
  s = s.replace(/(^\|.*\|[ \t]*$\n?)+/gm, `${labels.table}\n`)
  // 图片不念；链接只念文字
  s = s.replace(/!\[[^\]]*\]\([^)]*\)/g, '')
  s = s.replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
  // 裸网址不念
  s = s.replace(/https?:\/\/\S+/g, '')
  // 文件路径只念文件名：C:\a\b\报表.xlsx → 报表.xlsx
  s = s.replace(/(?:[A-Za-z]:)?(?:[\\/][^\\/\s，。；、]+)+[\\/]([^\\/\s，。；、]+\.[A-Za-z0-9]{1,6})/g, '$1')
  // 行内代码去掉反引号
  s = s.replace(/`([^`]*)`/g, '$1')
  // 标题、引用、列表符号、分割线
  s = s.replace(/^\s{0,3}#{1,6}\s+/gm, '')
  s = s.replace(/^\s{0,3}>\s?/gm, '')
  s = s.replace(/^\s*[-*+]\s+(\[[ xX]\]\s+)?/gm, '')
  s = s.replace(/^\s*([-*_]\s*){3,}$/gm, '')
  // 加粗、斜体、删除线
  s = s.replace(/(\*\*|__)(.+?)\1/g, '$2')
  s = s.replace(/(^|[^*\w])\*(?!\s)([^*\n]+?)\*(?!\w)/g, '$1$2')
  s = s.replace(/~~(.+?)~~/g, '$1')
  // HTML 标签
  s = s.replace(/<[^>]+>/g, '')
  // 多余空白
  s = s.replace(/[ \t]+/g, ' ').replace(/\n{2,}/g, '\n').trim()
  return s
}

/**
 * 按句子切段，每段不超过 max 个字。浏览器内核的朗读一段太长会念到一半停掉，所以切短一点、一段接一段念。
 */
export function splitSentences(text: string, max = 180): string[] {
  const parts = text
    .split(/(?<=[。！？!?；;\n])|(?<=[.](?=\s))/)
    .map((p) => p.trim())
    .filter(Boolean)
  const out: string[] = []
  let buf = ''
  for (const p of parts) {
    if (p.length > max) {
      if (buf) out.push(buf)
      buf = ''
      // 一句特别长（没有标点）：按逗号或硬切
      for (let i = 0; i < p.length; i += max) out.push(p.slice(i, i + max))
      continue
    }
    if ((buf + ' ' + p).length > max) {
      out.push(buf)
      buf = p
    } else {
      buf = buf ? `${buf} ${p}` : p
    }
  }
  if (buf) out.push(buf)
  return out
}

/** 看内容是哪种语言：有汉字按中文，有越南语声调字母按越南语，其他按英语；分不出来用界面语言 */
export function detectLang(text: string, fallback: SpeechLang): SpeechLang {
  const sample = text.slice(0, 600)
  const han = (sample.match(/[\u4e00-\u9fff]/g) ?? []).length
  const vi = (sample.match(/[ăâđêôơưạảấầẩẫậắằẳẵặẹẻẽếềểễệỉịọỏốồổỗộớờởỡợụủứừửữựỳỵỷỹ]/gi) ?? []).length
  const latin = (sample.match(/[A-Za-z]/g) ?? []).length
  if (han > 0 && han >= vi) return 'zh-CN'
  if (vi >= 3) return 'vi-VN'
  if (latin > 20) return 'en-US'
  return fallback
}
