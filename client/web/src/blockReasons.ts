import { messages } from './i18n/messages'

// 拦截原因由员工端 Core 用中文写进记录（服务端审计、发给模型的也是这份），界面要按当前语言显示。
// 不改存储格式：按 ui.blockReasons 里的中文模板把原因认回来，{名字} 处的值原样带过去；
// 值本身又是一条认得出的原因（「不能递归删除 X：这是用户主目录」里的后半句）也一起翻。
// IT 自己写的规则说明、命中的规则原文这类认不出的，原样显示。
// Core 新加拦截原因而这里没有模板时，scripts/check-i18n.mjs 会让构建失败。

type Translate = (key: string, values?: Record<string, unknown>) => string

interface Pattern {
  key: string
  names: string[]
  re: RegExp
  /** 去掉占位后的字数：越长越具体，先试 */
  weight: number
}

let patterns: Pattern[] | null = null
let terms: Map<string, string> | null = null

function compile(): Pattern[] {
  const zh = messages['zh-CN'].ui.blockReasons as Record<string, string>
  return Object.entries(zh)
    .map(([key, template]) => {
      const names: string[] = []
      const source = template
        .split(/(\{[a-zA-Z0-9_]+\})/)
        .map((part) => {
          const m = /^\{([a-zA-Z0-9_]+)\}$/.exec(part)
          if (m) {
            names.push(m[1])
            return '([\\s\\S]+?)'
          }
          return part.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
        })
        .join('')
      return { key, names, re: new RegExp(`^${source}$`), weight: template.replace(/\{[a-zA-Z0-9_]+\}/g, '').length }
    })
    .sort((a, b) => b.weight - a.weight)
}

function term(value: string, t: Translate): string {
  if (!terms) {
    const zh = messages['zh-CN'].ui.blockReasonTerms as Record<string, string>
    terms = new Map(Object.entries(zh).map(([k, v]) => [v, k]))
  }
  const key = terms.get(value)
  return key ? t(`ui.blockReasonTerms.${key}`) : value
}

/** 把一条拦截原因换成当前语言；认不出的原样返回 */
export function blockReason(reason: string, t: Translate, depth = 0): string {
  const text = reason.trim()
  if (!text || depth > 2) return reason
  patterns ??= compile()
  for (const p of patterns) {
    const m = p.re.exec(text)
    if (!m) continue
    const values: Record<string, string> = {}
    p.names.forEach((name, i) => {
      const v = m[i + 1]
      values[name] = term(blockReason(v, t, depth + 1), t)
    })
    return t(`ui.blockReasons.${p.key}`, values)
  }
  return reason
}

/** 工具卡片里被拦下的输出：「已被安全策略阻止：原因。请不要……」，取出原因再翻 */
export function blockedOutputReason(output: string, t: Translate): string {
  const reason = output.replace(/^已被安全策略阻止：/, '').replace(/。请不要尝试用其他方式绕过，向用户说明原因即可。$/, '')
  // 原因里写给 AI 的后半句（「请不要换别的方式绕过……」）员工不用看，中文界面照旧截掉
  return blockReason(reason, t).split('。请不要')[0]
}
