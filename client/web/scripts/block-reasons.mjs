// 从员工端 Core 的 C# 源码里找出所有 PolicyDecision.Blocked("…") 的原因文字，插值部分换成 {}。
// 拦截原因由 Core 用中文写入记录（服务端审计也是这份），界面按 ui.blockReasons 里的中文模板认回来再翻译；
// check-i18n 用这里的结果核对：Core 新加的拦截原因没进模板表，构建就失败。
import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'

function* csFiles(dir) {
  for (const name of readdirSync(dir)) {
    const p = join(dir, name)
    if (name === 'bin' || name === 'obj') continue
    if (statSync(p).isDirectory()) yield* csFiles(p)
    else if (name.endsWith('.cs')) yield p
  }
}

// 读一个 C# 字符串字面量（普通或 $ 插值），返回 [模板, 结束位置]；插值 {…} 换成 {}
function readString(src, i) {
  let interp = false
  if (src[i] === '$') { interp = true; i++ }
  if (src[i] !== '"') return null
  i++
  let out = ''
  while (i < src.length) {
    const c = src[i]
    if (c === '\\') { out += src[i + 1] === 'n' ? '\n' : src[i + 1]; i += 2; continue }
    if (c === '"') return [out, i + 1]
    if (interp && c === '{') {
      if (src[i + 1] === '{') { out += '{'; i += 2; continue }
      // 跳过插值表达式：里面可能有字符串、括号
      let depth = 1
      i++
      while (i < src.length && depth > 0) {
        if (src[i] === '"' || (src[i] === '$' && src[i + 1] === '"')) {
          const s = readString(src, src[i] === '$' ? i : i)
          i = s ? s[1] : i + 1
          continue
        }
        if (src[i] === '{') depth++
        else if (src[i] === '}') depth--
        i++
      }
      out += '{}'
      continue
    }
    if (interp && c === '}' && src[i + 1] === '}') { out += '}'; i += 2; continue }
    out += c
    i++
  }
  return null
}

/** Blocked( 参数里在最外层、用 + 连起来的字面量拼成一句；参数是变量（why、reason…）的跳过 */
export function coreBlockReasons(coreDir) {
  const found = []
  for (const file of csFiles(coreDir)) {
    const src = readFileSync(file, 'utf8')
    let at = 0
    while ((at = src.indexOf('Blocked(', at)) >= 0) {
      const before = src.slice(Math.max(0, at - 16), at)
      at += 'Blocked('.length
      if (!/PolicyDecision\.$/.test(before)) continue
      let i = at
      let depth = 0
      let text = ''
      let literal = false
      while (i < src.length) {
        const c = src[i]
        if (c === '"' || (c === '$' && src[i + 1] === '"')) {
          const s = readString(src, i)
          if (!s) break
          if (depth === 0) { text += s[0]; literal = true }
          i = s[1]
          continue
        }
        if (c === '(') depth++
        else if (c === ')') { if (depth === 0) break; depth-- }
        else if (c === ',' && depth === 0) break
        i++
      }
      if (literal) found.push({ file, text })
    }
  }
  return found
}

/** 模板里的 {名字} 统一成 {}，好跟源码比 */
export const shape = (s) => s.replace(/\{[a-zA-Z0-9_]*\}/g, '{}')

if (import.meta.url === `file://${process.argv[1]}`) {
  for (const r of coreBlockReasons(process.argv[2])) console.log(r.file.split('/src/')[1] + ' | ' + r.text)
}
