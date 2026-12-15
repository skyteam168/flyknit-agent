// 界面冒烟测试：在模拟宿主（mockHost）下把左侧导航的每个整页用三种语言各打开一遍。
// 检查：页面能加载出来、没有脚本报错、没有缺的文案（vue-i18n 找不到 / 回退到中文）、
// 内容超出窗口时有地方能滚（团队页不能滚动的那类问题）、无障碍（axe-core，WCAG 2.1 AA）。
// 无障碍：按钮没名字、标签属性用错、可点的东西套可点的东西这类「读屏 / 键盘用不了」的问题直接算失败；
// 文字对比度只统计不算失败（分类色标签、关掉的条目故意淡一些）。
//
// 用法：npm run smoke（会自己起一个 vite 开发服务器）。需要 playwright 和 Chromium：
// CI 里 `npx playwright install --with-deps chromium`；本机装过就直接跑。
import { createServer } from 'vite'
import { chromium } from 'playwright'
import { createRequire } from 'node:module'
import { readFileSync } from 'node:fs'

const axeSource = readFileSync(createRequire(import.meta.url).resolve('axe-core/axe.min.js'), 'utf8')
// 只统计、不算失败的规则
const AXE_REPORT_ONLY = new Set(['color-contrast'])

const LANGS = ['zh-CN', 'vi-VN', 'en-US']
// 矮一点的窗口：大多数页面内容都会超出，才测得出滚动
const VIEWPORT = { width: 1100, height: 420 }

const server = await createServer({ server: { port: 5181, strictPort: true }, logLevel: 'error' })
await server.listen()
const base = 'http://localhost:5181/'
const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {})
const failures = []
const contrast = new Map()

try {
  for (const lang of LANGS) {
    const page = await browser.newPage({ viewport: VIEWPORT })
    const problems = []
    page.on('pageerror', (e) => problems.push(`脚本报错：${e.message}`))
    page.on('console', (m) => {
      const text = m.text()
      if (m.type() === 'error') problems.push(`控制台错误：${text}`)
      else if (/Not found '.+' key|Fall back to translate/.test(text)) problems.push(`缺文案：${text}`)
    })
    await page.goto(`${base}?lang=${lang}`)
    await page.waitForFunction(() => !!document.querySelector('.main .body'), null, { timeout: 30000 })

    const views = await page.evaluate(async () => (await import('/src/pages.ts')).registeredPages())
    if (views.length < 10) failures.push(`[${lang}] 登记的页面只有 ${views.length} 个，像是没登记全：${views.join(', ')}`)

    for (const view of views) {
      problems.length = 0
      await page.evaluate(async (v) => {
        const { state } = await import('/src/store.ts')
        state.view = v
      }, view)
      const loaded = await page
        .waitForFunction(
          (v) => {
            const host = document.querySelector(`.page-host[data-page="${v}"]`)
            const root = host?.firstElementChild
            return !!root && !root.classList.contains('page-loading') && root.getBoundingClientRect().height > 0
          },
          view,
          { timeout: 15000 },
        )
        .then(() => true, () => false)
      if (!loaded) {
        failures.push(`[${lang}] ${view}：页面没有加载出来`)
        continue
      }
      await page.waitForTimeout(400)

      const clipped = await page.evaluate((v) => {
        const host = document.querySelector(`.page-host[data-page="${v}"]`)
        const root = host.firstElementChild
        const out = []
        for (const el of root.querySelectorAll('*')) {
          const r = el.getBoundingClientRect()
          if (r.height === 0 || r.bottom <= innerHeight + 1) continue
          // 往上找：先碰到能滚的容器 → 滚得到；先碰到页面里面的 hidden 容器 → 有意裁（省略号、轮播）；
          // 一直到页面最外层 / 外壳都没有能滚的 → 看不到了
          let reachable = false
          for (let p = el.parentElement; p; p = p.parentElement) {
            const oy = getComputedStyle(p).overflowY
            if (oy === 'auto' || oy === 'scroll') { reachable = true; break }
            if ((oy === 'hidden' || oy === 'clip') && p !== root && p !== host) { reachable = true; break }
            if (p === host) break
          }
          if (!reachable) out.push(el.className?.toString().slice(0, 40) || el.tagName)
        }
        return out.slice(0, 3)
      }, view)
      if (clipped.length) failures.push(`[${lang}] ${view}：内容超出窗口但滚不到（${clipped.join(' / ')}）`)

      // 界面上露出文案的 key（ui.xxx.yyy），说明哪种语言少写了
      const rawKeys = await page.evaluate((v) => {
        const text = document.querySelector(`.page-host[data-page="${v}"]`)?.innerText ?? ''
        return text.match(/\bui\.[a-zA-Z]+\.[a-zA-Z.]+/g)?.slice(0, 3) ?? []
      }, view)
      if (rawKeys.length) failures.push(`[${lang}] ${view}：界面上露出了文案 key ${rawKeys.join(', ')}`)

      // 无障碍检查只在中文跑一遍：三种语言结构一样，没必要跑三次
      let axeBad = 0
      if (lang === LANGS[0]) {
        await page.addScriptTag({ content: axeSource })
        const violations = await page.evaluate(async () => {
          const r = await window.axe.run(document, {
            resultTypes: ['violations'],
            runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'] },
          })
          return r.violations.map((x) => ({ id: x.id, impact: x.impact, n: x.nodes.length, where: x.nodes[0]?.target.join(' ') }))
        })
        for (const x of violations) {
          if (AXE_REPORT_ONLY.has(x.id)) { contrast.set(view, x.n); continue }
          axeBad++
          failures.push(`[${lang}] ${view}：无障碍 ${x.id}（${x.impact}，${x.n} 处，例如 ${x.where}）`)
        }
      }

      for (const p of problems) failures.push(`[${lang}] ${view}：${p}`)
      console.log(`  ${lang} ${view.padEnd(11)} ${problems.length || clipped.length || rawKeys.length || axeBad ? '✗' : '✓'}`)
    }
    await page.close()
  }
} finally {
  await browser.close()
  await server.close()
}

if (contrast.size) {
  const total = [...contrast.values()].reduce((a, b) => a + b, 0)
  console.log(`\n文字对比度不足（只提示）：共 ${total} 处，${[...contrast].map(([v, n]) => `${v} ${n}`).join('、')}`)
}

if (failures.length) {
  console.error(`\n冒烟测试发现 ${failures.length} 个问题：`)
  for (const f of failures) console.error(' - ' + f)
  process.exit(1)
}
console.log('\n冒烟测试通过')
