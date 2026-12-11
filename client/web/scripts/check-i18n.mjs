// 构建前检查所有界面文字能不能被 vue-i18n 编译。
// 文字里直接写 @ | { } 这类符号会被当成语法，生产包里一渲染到就整页报 SyntaxError（开发模式下不一定暴露）。
// 要原样显示这些符号，写成 {'@'} 这样的字面量。
// esbuild 随 vite、@intlify/message-compiler 随 vue-i18n 一起装好，不用另加依赖
import { build } from 'esbuild'
import { baseCompile } from '@intlify/message-compiler'
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { pathToFileURL, fileURLToPath } from 'node:url'
import { coreBlockReasons, coreConfirmReasons, shape } from './block-reasons.mjs'

const dir = mkdtempSync(join(tmpdir(), 'i18n-check-'))
const out = join(dir, 'messages.mjs')
try {
  await build({
    entryPoints: [fileURLToPath(new URL('../src/i18n/messages.ts', import.meta.url))],
    bundle: true,
    platform: 'node',
    format: 'esm',
    outfile: out,
    logLevel: 'warning',
  })
  const { messages } = await import(pathToFileURL(out).href)
  const bad = []
  let total = 0
  const walk = (obj, path) => {
    for (const [k, v] of Object.entries(obj)) {
      const p = path ? `${path}.${k}` : k
      if (typeof v === 'string') {
        total++
        baseCompile(v, { onError: (e) => bad.push(`${p}: ${e.message}（${JSON.stringify(v).slice(0, 60)}）`) })
      } else if (v && typeof v === 'object') walk(v, p)
    }
  }
  walk(messages, '')

  // 安全中心的条目由服务端下发，标题和说明只有中文；界面按 key 找三语翻译，找不到就显示服务端的中文。
  // 服务端加了新条目而这里没跟上，越南语、英语界面就会冒出整段中文，所以构建时对一遍。
  const settingsFile = fileURLToPath(new URL('../../../server/app/services/security_settings.py', import.meta.url))
  if (existsSync(settingsFile)) {
    const keys = [...readFileSync(settingsFile, 'utf8').matchAll(/^\s+key="([a-z0-9_]+)"/gm)].map((m) => m[1])
    for (const [lang, msg] of Object.entries(messages)) {
      const items = msg?.ui?.security?.items ?? {}
      for (const key of keys) {
        const it = items[key]
        if (!it || typeof it.title !== 'string' || !it.title || typeof it.risk !== 'string') {
          bad.push(`${lang}.ui.security.items.${key}: 服务端安全设置有这一项，界面缺 title / risk 翻译`)
        }
      }
    }
  }
  // 拦截 / 确认原因：Core 里每一句 PolicyDecision.Blocked("…")、Confirm("…")、命令分级和间接执行规则表的原因
  // 都要在 ui.blockReasons / ui.confirmReasons 有中文模板（界面靠它认回来翻译），三种语言的占位 {名字} 要一致
  const zhUi = messages['zh-CN']?.ui ?? {}
  const zhReasons = { ...zhUi.blockReasons, ...zhUi.confirmReasons }
  const coreDir = fileURLToPath(new URL('../../src/Flyknit.Core', import.meta.url))
  if (existsSync(coreDir)) {
    const known = new Set(Object.values(zhReasons).map(shape))
    const check = (list, group) => {
      for (const r of list) {
        // 「{}{}」这种整句都是拼进来的，没有自己的文字，靠拼进来的那几段各自的模板
        if (shape(r.text).replace(/\{\}/g, '').trim() === '') continue
        if (!known.has(shape(r.text))) bad.push(`ui.${group}: ${r.file.split(/[\\/]src[\\/]/).pop()} 的原因没有模板：${r.text}`)
      }
    }
    check(coreBlockReasons(coreDir), 'blockReasons')
    check(coreConfirmReasons(coreDir), 'confirmReasons')
  }
  const slots = (s) => [...String(s).matchAll(/\{([a-zA-Z0-9_]+)\}/g)].map((m) => m[1]).sort().join(',')
  for (const [lang, msg] of Object.entries(messages)) {
    for (const group of ['blockReasons', 'blockReasonTerms', 'confirmReasons']) {
      const zh = messages['zh-CN']?.ui?.[group] ?? {}
      const mine = msg?.ui?.[group] ?? {}
      for (const [key, text] of Object.entries(zh)) {
        if (typeof mine[key] !== 'string' || !mine[key]) bad.push(`${lang}.ui.${group}.${key}: 缺翻译`)
        else if (slots(mine[key]) !== slots(text)) bad.push(`${lang}.ui.${group}.${key}: 占位和中文不一致（${slots(text)}）`)
      }
    }
  }
  if (bad.length) {
    console.error(`界面文字有 ${bad.length} 条问题（编译不过的：@ | { } 要写成 {'@'} 这样的字面量）：\n` + bad.join('\n'))
    process.exit(1)
  }
  console.log(`界面文字检查通过：${total} 条`)
} finally {
  rmSync(dir, { recursive: true, force: true })
}
