import { messages } from './i18n/messages'

// 拦截原因、要确认的原因由员工端 Core 用中文写出（服务端审计、发给模型的也是这份），界面要按当前语言显示。
// 不改存储格式：按 ui.blockReasons / ui.confirmReasons 里的中文模板把原因认回来，{名字} 处的值原样带过去；
// 值本身又是一条认得出的原因（「不能递归删除 X：这是用户主目录」里的后半句）也一起翻。
// IT 自己写的规则说明、命中的规则原文这类认不出的，原样显示。
// 几条原因用「；」连在一起的（疑似注入 + 原来的原因、公司检查 + 原来的原因）分开翻再连回去。
// Core 新加原因而这里没有模板时，scripts/check-i18n.mjs 会让构建失败。

type Translate = (key: string, values?: Record<string, unknown>) => string

interface Pattern {
  /** 完整的消息路径，如 ui.blockReasons.badPath */
  key: string
  names: string[]
  re: RegExp
  /** 去掉占位后的字数：越长越具体，先试 */
  weight: number
}

let patterns: Pattern[] | null = null
let terms: Map<string, string> | null = null

function compile(): Pattern[] {
  const ui = messages['zh-CN'].ui
  const groups = { blockReasons: ui.blockReasons, confirmReasons: ui.confirmReasons } as Record<string, Record<string, string>>
  return Object.entries(groups)
    .flatMap(([group, zh]) => Object.entries(zh).map(([key, template]) => [`ui.${group}.${key}`, template] as const))
    .map(([key, template]) => {
      const names: string[] = []
      const source = template
        .split(/(\{[a-zA-Z0-9_]+\})/)
        .map((part) => {
          const m = /^\{([a-zA-Z0-9_]+)\}$/.exec(part)
          if (m) {
            names.push(m[1])
            // 可以是空的：「在{where}填写…」里没认出控件名时 where 就是空
            return '([\\s\\S]*?)'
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

/** 把一条拦截 / 确认原因换成当前语言；认不出的原样返回 */
export function policyReason(reason: string, t: Translate, depth = 0): string {
  const text = reason.trim()
  if (!text || depth > 2) return reason
  const whole = match(text, t, depth)
  if (whole !== null) return whole
  // 「原因 A；原因 B」：整句认不出时分开试，至少有一段认得出才换
  const parts = text.split('；')
  if (parts.length > 1) {
    const done = parts.map((part) => match(part.trim(), t, depth))
    if (done.some((x) => x !== null)) return done.map((x, i) => x ?? parts[i]).join(t('ui.policyReasonSeparator'))
  }
  return reason
}

function match(text: string, t: Translate, depth: number): string | null {
  patterns ??= compile()
  for (const p of patterns) {
    const m = p.re.exec(text)
    if (!m) continue
    const values: Record<string, string> = {}
    p.names.forEach((name, i) => {
      values[name] = value(name, m[i + 1], t, depth)
    })
    return t(p.key, values)
  }
  return null
}

// 这几个占位是 Core 用「、」连起来的清单
const lists = new Set(['paths', 'sites', 'apps'])

/** 占位里的值：本身是原因就再翻一层；「」引号、「、」清单换成当前语言的写法；控件名为空时补一个说法 */
function value(name: string, raw: string, t: Translate, depth: number): string {
  if (!raw) return name === 'where' ? t('ui.policyReasonField') : raw
  const quoted = /^「([^「」]*)」$/.exec(raw)
  if (quoted) return t('ui.policyReasonQuote', { text: quoted[1] })
  if (lists.has(name)) return raw.split('、').join(t('ui.policyReasonList'))
  return term(policyReason(raw, t, depth + 1), t)
}

/** 旧名字：拦截原因 */
export const blockReason = policyReason

/** 工具卡片里被拦下的输出：「已被安全策略阻止：原因。请不要……」，取出原因再翻 */
export function blockedOutputReason(output: string, t: Translate): string {
  const reason = output.replace(/^已被安全策略阻止：/, '').replace(/。请不要尝试用其他方式绕过，向用户说明原因即可。$/, '')
  // 原因里写给 AI 的后半句（「请不要换别的方式绕过……」）员工不用看，中文界面照旧截掉
  return blockReason(reason, t).split('。请不要')[0]
}
