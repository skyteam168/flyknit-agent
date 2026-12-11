// 从员工端 Core 的 C# 源码里找出所有 PolicyDecision.Blocked("…") / Confirm("…") 等处的原因文字，插值部分换成 {}。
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

// 读一次调用的参数表：每个参数在最外层、用 + 连起来的字面量拼成一句；不是字面量的参数为 null
function readArgs(src, i) {
  const args = []
  let depth = 0
  let text = ''
  let literal = false
  const push = () => { args.push(literal ? text : null); text = ''; literal = false }
  while (i < src.length) {
    const c = src[i]
    if (c === '@' && src[i + 1] === '"') {
      // 逐字字符串（正则）：跳过，"" 是转义
      i += 2
      while (i < src.length && !(src[i] === '"' && src[i + 1] !== '"')) i += src[i] === '"' ? 2 : 1
      i++
      continue
    }
    if (c === '"' || (c === '$' && src[i + 1] === '"')) {
      const s = readString(src, i)
      if (!s) break
      if (depth === 0) { text += s[0]; literal = true }
      i = s[1]
      continue
    }
    if (c === '(' || c === '[' || c === '{') depth++
    else if (c === ')' || c === ']' || c === '}') { if (depth === 0) { push(); break } depth-- }
    else if (c === ',' && depth === 0) push()
    i++
  }
  return args
}

function calls(coreDir, marker, pick) {
  const found = []
  for (const file of csFiles(coreDir)) {
    const src = readFileSync(file, 'utf8')
    let at = 0
    while ((at = src.indexOf(marker, at)) >= 0) {
      at += marker.length
      const args = readArgs(src, at)
      const text = pick(args)
      if (typeof text === 'string') found.push({ file, text })
    }
  }
  return found
}

/** PolicyDecision.Blocked("…") 的原因 */
export function coreBlockReasons(coreDir) {
  return calls(coreDir, 'PolicyDecision.Blocked(', (a) => a[0])
}

/**
 * 要确认时给员工看的原因：PolicyDecision.Confirm("…")、命令分级 new CommandSegment(…, 原因)、
 * 间接执行规则表里的原因（(new Regex(…), "原因")）
 */
export function coreConfirmReasons(coreDir) {
  return [
    ...calls(coreDir, 'PolicyDecision.Confirm(', (a) => a[0]),
    ...calls(coreDir, 'new CommandSegment(', (a) => (a.length >= 5 ? a[a.length - 1] : null)),
    ...ruleTables(coreDir),
  ]
}

// 规则表：一行一条 (new Regex(@"…", …), "原因")，原因是行尾的中文字面量
function ruleTables(coreDir) {
  const found = []
  for (const file of csFiles(coreDir)) {
    for (const line of readFileSync(file, 'utf8').split('\n')) {
      if (!line.includes('(new Regex(')) continue
      const m = /\),\s*"([^"]*[\u4e00-\u9fff][^"]*)"\),?\s*$/.exec(line)
      if (m) found.push({ file, text: m[1] })
    }
  }
  return found
}

/** 模板里的 {名字} 统一成 {}，好跟源码比 */
export const shape = (s) => s.replace(/\{[a-zA-Z0-9_]*\}/g, '{}')

if (import.meta.url === `file://${process.argv[1]}`) {
  const list = process.argv[3] === 'confirm' ? coreConfirmReasons(process.argv[2]) : coreBlockReasons(process.argv[2])
  for (const r of list) console.log(r.file.split('/src/')[1] + ' | ' + r.text)
}
