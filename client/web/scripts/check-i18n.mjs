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
  if (bad.length) {
    console.error(`界面文字有 ${bad.length} 条问题（编译不过的：@ | { } 要写成 {'@'} 这样的字面量）：\n` + bad.join('\n'))
    process.exit(1)
  }
  console.log(`界面文字检查通过：${total} 条`)
} finally {
  rmSync(dir, { recursive: true, force: true })
}
