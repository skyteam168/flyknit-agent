import MarkdownIt from 'markdown-it'
import DOMPurify from 'dompurify'
import { i18n } from './i18n'
import { encodeBlockCode, hasBlockRenderer } from './render/blocks'
import { highlightCode } from './highlight'
import { filePathIn } from './filePaths'

const md: MarkdownIt = new MarkdownIt({
  html: false,
  linkify: true,
  breaks: true,
  highlight(code, lang) {
    // 有渲染器的语言（mermaid / dot / chart）留个占位符，挂载后由 RichBlocks 画出来；
    // 这里只放数据，不放任何可执行内容，渲染仍然要过 DOMPurify
    if (lang && hasBlockRenderer(lang)) {
      return `<pre class="rich-block" data-lang="${md.utils.escapeHtml(lang.toLowerCase())}" data-code="${encodeBlockCode(code)}"></pre>`
    }
    const body = highlightCode(code, lang)
    const label = md.utils.escapeHtml(lang || 'text')
    return `<pre class="code"><div class="code-head"><span>${label}</span><button class="code-copy" type="button" data-copy>${md.utils.escapeHtml(i18n.global.t('message.copy'))}</button></div><code>${body}</code></pre>`
  },
})

// 流式输出时，最后一个还没写完的图表 / 流程图代码块（没有结尾的 ```）：先放一个「正在生成」的占位，
// 写完了再画。半截的代码画不出来，每来一个字报一次错、换一次样子，看起来就是一直在闪
const defaultFence = md.renderer.rules.fence!
md.renderer.rules.fence = (tokens, idx, options, env, self) => {
  const token = tokens[idx]
  const lang = token.info.trim().split(/\s+/)[0] ?? ''
  if (env?.streaming && lang && hasBlockRenderer(lang) && !fenceClosed(token.map, token.markup, env.lines)) {
    return `<pre class="rich-block pending" data-lang="${md.utils.escapeHtml(lang.toLowerCase())}"><span>${md.utils.escapeHtml(i18n.global.t('message.chartPending'))}</span></pre>`
  }
  return defaultFence(tokens, idx, options, env, self)
}

function fenceClosed(map: [number, number] | null, markup: string, lines: string[] | undefined): boolean {
  if (!map || !lines) return true
  const last = map[1] - 1
  return last > map[0] && (lines[last] ?? '').trim().startsWith(markup)
}

// PR / Issue 地址（和宿主 RefLink.Parse 同一个格式）：显示成带图标的「#12」，鼠标停上去弹卡片（MessageList 里的 RefHoverCard）
const REF_LINK = /^https:\/\/[A-Za-z0-9.-]+\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+\/(pull|issues)\/(\d{1,9})(?:[/?#].*)?$/

/** 认得出的 PR / Issue 链接：类型和编号；否则 null */
export function parseRefLink(href: string): { kind: 'pr' | 'issue'; number: number } | null {
  const m = REF_LINK.exec(href)
  if (!m || Number(m[2]) <= 0) return null
  return { kind: m[1] === 'pull' ? 'pr' : 'issue', number: Number(m[2]) }
}

// 行内代码里的文件路径（`C:\\报表\\6月.xlsx`、`src/app.ts`）：点一下在右侧面板打开（features/follow）
md.renderer.rules.code_inline = (tokens, idx) => {
  const content = tokens[idx].content
  const path = filePathIn(content)
  const attr = path ? ` class="file-ref" data-path="${md.utils.escapeHtml(path)}"` : ''
  return `<code${attr}>${md.utils.escapeHtml(content)}</code>`
}

// 链接在系统浏览器中打开
const defaultLink = md.renderer.rules.link_open ?? ((tokens, idx, options, _env, self) => self.renderToken(tokens, idx, options))
md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
  const token = tokens[idx]
  token.attrSet('target', '_blank')
  token.attrSet('rel', 'noopener')
  const href = token.attrGet('href') ?? ''
  const ref = parseRefLink(href)
  if (ref) {
    token.attrSet('data-ref', ref.kind)
    token.attrJoin('class', 'ref-link')
    // 链接文字就是地址本身（模型直接贴的网址）时才换成「#12」；模型自己写了文字就保留
    const text = tokens[idx + 1]
    const bare = href.replace(/^https:\/\//, '')
    if (text?.type === 'text' && tokens[idx + 2]?.type === 'link_close' && (text.content === href || text.content === bare)) {
      text.content = `#${ref.number}`
    }
  }
  return defaultLink(tokens, idx, options, env, self)
}

// 模型把工具调用写进正文时的标记（DeepSeek DSML、DeepSeek V3 特殊记号、Qwen/Hermes 的 <tool_call>）。
// 客户端会把它们识别出来执行或去掉（见 ToolMarkup.cs），这里只管显示：流式输出途中和旧消息里都不让用户看到这些标记。
const TOOL_MARKUP = /<\s*[｜|]\s*DSML\s*[｜|]|<\s*[｜|]\s*tool[▁_ ]calls?[▁_ ]begin\s*[｜|]\s*>|<tool_call>/i

// 语音对话里对话模式的 AI 回「要动手做」的记号（见 features/voice/store.ts 的 HANDOFF）：界面会转办事重答，这行不给人看
const HANDOFF_MARK = /^\s*\[\[\s*TASK\s*\]\]\s*/i

/** 从第一个工具调用标记起截掉。没有标记时原样返回 */
export function stripToolMarkup(text: string): string {
  if (HANDOFF_MARK.test(text)) text = text.replace(HANDOFF_MARK, '')
  const m = TOOL_MARKUP.exec(text)
  return m ? text.slice(0, m.index).trimEnd() : text
}

/** streaming：正在输出的回答，没写完的图表块先显示占位 */
/**
 * 写完的消息内容不会再变：渲染结果按原文缓存。消息列表每次重画（来了工具事件、确认……）
 * 都要对每条历史消息调一次，长任务里几百上千条，每次都跑 markdown-it + DOMPurify 会把界面线程占满。
 */
const rendered = new Map<string, string>()
const CACHE_MAX = 400

export function renderMarkdown(text: string, opts?: { streaming?: boolean }): string {
  if (opts?.streaming) {
    return DOMPurify.sanitize(md.render(text, { streaming: true, lines: text.split('\n') }), { ADD_ATTR: ['target', 'data-copy', 'data-lang', 'data-code', 'data-ref', 'data-path'] })
  }
  const hit = rendered.get(text)
  if (hit !== undefined) {
    // 最近用过的挪到最后，淘汰时从最早的删
    rendered.delete(text)
    rendered.set(text, hit)
    return hit
  }
  const html = DOMPurify.sanitize(md.render(text, {}), { ADD_ATTR: ['target', 'data-copy', 'data-lang', 'data-code', 'data-ref', 'data-path'] })
  rendered.set(text, html)
  if (rendered.size > CACHE_MAX) rendered.delete(rendered.keys().next().value as string)
  return html
}
