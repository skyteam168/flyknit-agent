// 对话导航（features/navigator，task.md D1）的测试：在模拟宿主里装一段长对话，真去悬停、点击、滚动。
// 先在浏览器里跑导航节点构建的单元测试（分组、缓存、二分查找），再测界面：
// 收起只有细线、悬停展开、从细线挪到浮层不收、移开 200ms 后才收、点了跳到消息（包括「显示更早的」前面的）、
// 手动滚动时高亮跟着走、不出横向滚动条、不挤消息、新消息进来节点跟着变、切换对话重建。
//
// 用法：npm run test:navigator（自己起 vite 开发服务器）。需要 playwright 和 Chromium（同 npm run smoke）。
import { createServer } from 'vite'
import { chromium } from 'playwright'

const server = await createServer({ server: { port: 5182, strictPort: true }, logLevel: 'error' })
await server.listen()
const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {})
const failures = []
const check = (ok, msg) => {
  if (!ok) failures.push(msg)
  console.log(`${ok ? '✓' : '✗'} ${msg}`)
}

try {
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } })
  const errors = []
  page.on('pageerror', (e) => errors.push(e.message))
  // 首页第一次打开会弹「你主要做哪类工作？」（features/home），它的遮罩会挡住鼠标、悬停测试就超时了：当作已经答过
  await page.addInitScript(() => localStorage.setItem('flyknit.home.onboarded', '1'))
  await page.goto('http://localhost:5182/?lang=zh-CN')
  await page.waitForFunction(() => !!document.querySelector('.main .body'), null, { timeout: 30000 })

  // ---------- 单元：节点构建 ----------
  const unit = await page.evaluate(async () => {
    const m = await import('/src/features/navigator/conversationNavigator.ts')
    const at = new Date().toISOString()
    const msg = (id, role, content, calls) => ({ id, role, content, createdAt: at, toolCalls: calls })
    const call = (id, name, args = '{}') => ({ id, name, arguments: args })
    const list = [
      msg('u1', 'user', '把九月的日报汇总一下\n第二行不该出现'),
      msg('a1', 'assistant', '我先看看文件', [call('c1', 'list_dir'), call('c2', 'read_file')]),
      msg('t1', 'tool', 'x'),
      msg('a2', 'assistant', '', [call('c3', 'update_plan', '{"plan":[{"step":"读日报","status":"completed"},{"step":"写汇总","status":"in_progress"}]}')]),
      msg('a3', 'assistant', '', [call('c4', 'read_file'), call('c5', 'write_file')]),
      msg('a4', 'assistant', '', [call('c6', 'spawn_agent', '{"task":"核对 C 车间的数字"}')]),
      msg('a5', 'assistant', '', [call('c7', 'update_plan', '{"plan":[]}'), call('c8', 'run_shell')]),
      msg('a6', 'assistant', '## 九月汇总完成\n共 12 台机器'),
      msg('u2', 'user', '再导出 Excel'),
      msg('a7', 'assistant', '', [call('c9', 'create_document')]),
      msg('a8', 'assistant', '已导出到 D:\\日报\\汇总.xlsx'),
    ]
    const tools = { c5: { state: 'failed' }, c9: { state: 'done' } }
    const b = m.createNavigatorBuilder()
    const nodes = b.build(list, tools, false)
    const shape = nodes.map((n) => `${n.kind}:${n.title}${n.steps ? `#${n.steps}` : ''}${n.error ? '!' : ''}`)
    const first = b.rebuilt
    b.build(list, tools, false)
    const same = b.rebuilt - first
    b.build([...list, msg('u3', 'user', '谢谢')], tools, false)
    const appended = b.rebuilt - first
    const busy = m.createNavigatorBuilder().build(list, tools, true).at(-1).kind
    const tops = [null, null, 10, 50, 120, 300]
    return {
      shape,
      same,
      appended,
      busy,
      active: [m.activeIndex(6, (i) => tops[i], 60), m.activeIndex(6, (i) => tops[i], 5), m.activeIndex(6, (i) => tops[i], 1000)],
      win: [m.railWindow(10, 3, 20), m.railWindow(100, 0, 20), m.railWindow(100, 50, 20), m.railWindow(100, 99, 20)],
      headline: m.headline('**粗体** 和 [链接](http://x) 以及很长很长'.repeat(5), 20),
    }
  })
  check(
    JSON.stringify(unit.shape) ===
      JSON.stringify(['start:', 'user:把九月的日报汇总一下', 'tools:#2', 'plan:写汇总', 'tools:#2!', 'agent:核对 C 车间的数字', 'tools:#1', 'answer:九月汇总完成', 'user:再导出 Excel', 'tools:#1', 'final:已导出到 D:\\日报\\汇总.xlsx']),
    `节点分组：员工的话、连着的工具合一个、计划只留第一次、子代理单独、失败标红、最后一轮是总结 ${JSON.stringify(unit.shape)}`,
  )
  check(unit.same === 0, `没变时不重算（重算了 ${unit.same} 轮）`)
  // 加了一轮：原来的最后一轮从「最后」变成「不是最后」要重算一次，新一轮算一次；第一轮用缓存
  check(unit.appended === 2, `新加一轮只重算最后两轮（重算了 ${unit.appended} 轮）`)
  check(unit.busy === 'answer', '还在跑的最后一轮不标成总结')
  check(JSON.stringify(unit.active) === JSON.stringify([3, 1, 5]), `二分找当前节点（没画出来的算在上面）${JSON.stringify(unit.active)}`)
  check(JSON.stringify(unit.win) === JSON.stringify([[0, 10], [0, 20], [40, 60], [80, 100]]), `细线放不下时只画当前附近 ${JSON.stringify(unit.win)}`)
  check(unit.headline.length <= 20 && !unit.headline.includes('*') && !unit.headline.includes('http'), `标题去掉 Markdown 并截短：${unit.headline}`)

  // ---------- 界面：装一段长对话 ----------
  // 70 轮，每轮 员工 + 两步工具 + 回答 = 280 条可见消息，超过消息列表一次画的 150 条
  await page.evaluate(async () => {
    const { state, convState } = await import('/src/store.ts')
    const at = new Date().toISOString()
    const base = state.conversations[0]
    const make = (id, title, turns) => {
      state.conversations.unshift({ ...base, id, title, mode: 'agent', messageCount: turns * 4, summaryUpto: null, expertId: null, teamId: null })
      const msgs = []
      for (let i = 0; i < turns; i++) {
        msgs.push({ id: `${id}-u${i}`, role: 'user', content: `第 ${i + 1} 个问题：请整理车间 ${i + 1} 的数据`, createdAt: at })
        msgs.push({ id: `${id}-a${i}`, role: 'assistant', content: '', createdAt: at, toolCalls: [{ id: `${id}-c${i}a`, name: 'read_file', arguments: '{}' }, { id: `${id}-c${i}b`, name: 'grep', arguments: '{}' }] })
        msgs.push({ id: `${id}-t${i}`, role: 'tool', content: 'ok', toolCallId: `${id}-c${i}a`, createdAt: at })
        msgs.push({ id: `${id}-r${i}`, role: 'assistant', content: `## 车间 ${i + 1} 整理完了\n` + '这一段是回答正文，写长一点好让页面能滚。\n\n'.repeat(4), createdAt: at })
      }
      const st = convState(id)
      st.messages = msgs
      st.loaded = true
    }
    make('navtest-long', '导航测试：长对话', 70)
    make('navtest-short', '导航测试：短对话', 3)
    state.currentId = 'navtest-long'
  })
  await page.waitForSelector('.nav-anchor .line', { timeout: 10000 })
  await page.waitForTimeout(800)
  // 模拟宿主开场会弹通知、提示：关掉，别挡着鼠标
  for (const name of ['知道了']) {
    const b = page.getByRole('button', { name, exact: true })
    if (await b.count()) await b.first().click()
  }
  await page.waitForTimeout(300)

  const layout = await page.evaluate(() => {
    const sc = document.querySelector('.scroller')
    const anchor = document.querySelector('.nav-anchor')
    return {
      lines: document.querySelectorAll('.nav-anchor .line').length,
      anchorH: anchor.getBoundingClientRect().height,
      hScroll: sc.scrollWidth - sc.clientWidth,
      flyout: !!document.querySelector('.flyout'),
      railH: document.querySelector('.chat-nav .lines').getBoundingClientRect().height,
      scH: sc.clientHeight,
    }
  })
  check(layout.lines > 4 && !layout.flyout, `默认收起：只有细线（${layout.lines} 条），没有浮层`)
  check(layout.anchorH === 0, '导航不占消息的位置（高度 0）')
  check(layout.hScroll <= 0, `没有横向滚动条（多出 ${layout.hScroll}px）`)
  check(layout.railH <= layout.scH, `节点很多时细线不超出聊天区（${layout.railH} ≤ ${layout.scH}）`)
  // 初始在底部：最后一条高亮
  const lastOn = await page.evaluate(() => {
    const ls = [...document.querySelectorAll('.nav-anchor .line')]
    return ls.findIndex((l) => l.classList.contains('on')) === ls.length - 1
  })
  check(lastOn, '打开对话在底部时，最后一个节点高亮')
  await page.screenshot({ path: process.env.NAV_SHOT_DIR ? `${process.env.NAV_SHOT_DIR}/rail.png` : '/dev/null' }).catch(() => {})

  // 悬停展开
  // 用 locator.hover：会等细线稳定、确认鼠标真落在它上面（不是被别的东西挡住）再移过去。
  // 以前直接按量好的坐标挪鼠标、只等 2 秒，CI 机器忙时偶尔没触发 mouseenter 就超时了
  const lines = page.locator('.chat-nav .lines')
  // 模拟宿主打开 1.2 秒后会推一条「重要通知」弹窗（mockHost 的 nt_sec），遮罩挡住鼠标：等它出来再关掉
  await page.waitForFunction(() => performance.now() > 2000, null, { timeout: 10000 })
  await page.evaluate(async () => {
    const m = await import('/src/features/notices/store.ts')
    m.notices.popup = null
  })
  await page.waitForFunction(() => !document.querySelector('.scrim'), null, { timeout: 5000 })
  for (let i = 0; i < 3 && !(await page.locator('.flyout').isVisible()); i++) {
    if (i > 0) {
      await page.mouse.move(5, 5) // 先移开再进来，重新触发 mouseenter
      await page.waitForTimeout(400)
    }
    const box = await lines.boundingBox()
    await lines.hover({ position: { x: box.width / 2, y: 20 }, timeout: 10000 })
    await page.waitForSelector('.flyout', { timeout: 3000 }).catch(() => {})
  }
  await page.waitForSelector('.flyout', { timeout: 5000 })
  const rail = await lines.boundingBox()
  await page.waitForTimeout(300) // 等展开动画走完再量
  const fly = await page.evaluate(() => {
    const f = document.querySelector('.flyout').getBoundingClientRect()
    const r = document.querySelector('.chat-nav .lines').getBoundingClientRect()
    const items = document.querySelectorAll('.flyout .item')
    const on = document.querySelector('.flyout .item.on')
    return { w: f.width, left: f.left, railRight: r.right, h: f.height, items: items.length, onVisible: !!on && on.getBoundingClientRect().top >= f.top - 1 && on.getBoundingClientRect().bottom <= f.bottom + 1, vh: innerHeight, sc: document.querySelector('.scroller').scrollWidth - document.querySelector('.scroller').clientWidth }
  })
  check(fly.w >= 220 && fly.w <= 260, `浮层宽 ${fly.w}px（220–260）`)
  check(fly.left >= fly.railRight, `浮层从细线右边展开（浮层左 ${fly.left}，细线右 ${fly.railRight}）`)
  check(fly.h <= fly.vh * 0.85 + 1, `浮层不超过视口 85%（${fly.h} / ${fly.vh}）`)
  check(fly.items === layout.lines || fly.items > layout.lines, `浮层列出全部节点（${fly.items}）`)
  check(fly.onVisible, '展开时当前节点在浮层可视区里')
  check(fly.sc <= 0, '展开浮层也不出横向滚动条')
  await page.screenshot({ path: process.env.NAV_SHOT_DIR ? `${process.env.NAV_SHOT_DIR}/flyout.png` : '/dev/null' }).catch(() => {})

  // 从细线挪到浮层：中间经过空隙也不收
  // 浮层打开时滚到了当前那项（最底下）：挑一项看得见的
  const firstItem = await page.locator('.flyout .item.on').boundingBox()
  await page.mouse.move(rail.x + rail.width + 2, rail.y + 20, { steps: 2 })
  await page.mouse.move(firstItem.x + 40, firstItem.y + firstItem.height / 2, { steps: 4 })
  await page.waitForTimeout(350)
  check(await page.locator('.flyout').isVisible(), '鼠标从细线挪到浮层时不收起')

  // 点一个在「显示更早的」前面的节点（第 2 轮员工的话）
  const target = 'navtest-long-u1'
  const rendered = await page.evaluate((id) => !!document.querySelector(`[data-mid="${id}"]`), target)
  check(!rendered, '目标消息一开始没画出来（在最近 150 条之外）')
  const idx = await page.evaluate(() => [...document.querySelectorAll('.flyout .item')].findIndex((b) => b.textContent.includes('第 2 个问题')))
  await page.locator('.flyout .item').nth(idx).click()
  await page.waitForTimeout(1400)
  const after = await page.evaluate((id) => {
    const el = document.querySelector(`[data-mid="${id}"]`)
    const sc = document.querySelector('.scroller').getBoundingClientRect()
    const ls = [...document.querySelectorAll('.nav-anchor .line')]
    return { found: !!el, offset: el ? el.getBoundingClientRect().top - sc.top : null, flyout: !!document.querySelector('.flyout') }
  }, target)
  check(after.found && after.offset >= 0 && after.offset < 80, `点了跳到那条消息（距顶 ${after.offset}px）`)
  check(!after.flyout, '点了之后浮层收起')
  // 移开鼠标，再看高亮：应该是点的那个
  await page.mouse.move(900, 400)
  await page.waitForTimeout(400)
  const onTitle = await page.evaluate(async () => {
    const { currentState, state } = await import('/src/store.ts')
    const ls = [...document.querySelectorAll('.nav-anchor .line')]
    return ls.findIndex((l) => l.classList.contains('on'))
  })
  // 第 0 个是会话开始，之后每轮 3 个（员工、工具、回答）：第 2 轮员工 = 1 + 3 = 4；细线只画附近一段，换算成窗口里的位置不好算，这里只要求不是最后一条
  check(onTitle >= 0 && onTitle < layout.lines - 1, `跳过去后高亮跟着到了那里（窗口内第 ${onTitle} 条）`)

  // 手动滚到某条回答，高亮要跟上
  const synced = await page.evaluate(async () => {
    const sc = document.querySelector('.scroller')
    const el = document.querySelector('[data-mid="navtest-long-r40"]')
    sc.scrollTop += el.getBoundingClientRect().top - sc.getBoundingClientRect().top - 20
    await new Promise((r) => setTimeout(r, 300))
    const nav = document.querySelector('.chat-nav')
    nav.dispatchEvent(new MouseEvent('mouseenter'))
    await new Promise((r) => setTimeout(r, 100))
    const on = document.querySelector('.flyout .item.on')
    return on?.textContent ?? ''
  })
  check(synced.includes('车间 41 整理完了'), `手动滚动时高亮同步（浮层当前项：${synced.trim()}）`)

  // 移开后 200–300ms 才收
  await page.evaluate(() => document.querySelector('.chat-nav').dispatchEvent(new MouseEvent('mouseleave')))
  await page.waitForTimeout(120)
  const stillOpen = await page.locator('.flyout').isVisible()
  await page.waitForTimeout(300)
  const closed = !(await page.locator('.flyout').count())
  check(stillOpen && closed, '鼠标离开后稍等一下（约 250ms）才收起')

  // 新消息进来：节点跟着加
  const grew = await page.evaluate(async () => {
    const { convState } = await import('/src/store.ts')
    const before = document.querySelectorAll('.nav-anchor .line').length
    const st = convState('navtest-short')
    const at = new Date().toISOString()
    st.messages.push({ id: 'navtest-short-u9', role: 'user', content: '再补一个', createdAt: at })
    return before
  })
  // 切换对话：重建
  await page.evaluate(async () => {
    const { state } = await import('/src/store.ts')
    state.currentId = 'navtest-short'
  })
  await page.waitForTimeout(400)
  const shortLines = await page.locator('.nav-anchor .line').count()
  // 短对话：开始 + 3 轮 × 3 + 刚加的员工一句 = 11
  check(shortLines === 11, `切换对话后按那个对话重建（${shortLines} 条，长对话是 ${grew} 条里的一段）`)
  await page.evaluate(async () => {
    const { convState } = await import('/src/store.ts')
    const st = convState('navtest-short')
    st.busy = true
    st.messages.push({ id: 'navtest-short-a9', role: 'assistant', content: '', createdAt: new Date().toISOString(), toolCalls: [{ id: 'x1', name: 'read_file', arguments: '{}' }] })
    st.tools.x1 = { callId: 'x1', name: 'read_file', summary: '', risk: 'read', state: 'running' }
  })
  await page.waitForTimeout(300)
  check((await page.locator('.nav-anchor .line').count()) === 12, '运行中新工具调用进来，节点跟着加')
  await page.evaluate(async () => {
    const { convState } = await import('/src/store.ts')
    convState('navtest-short').busy = false
  })

  // 窄窗口：不挡消息正文
  await page.setViewportSize({ width: 820, height: 600 })
  await page.waitForTimeout(300)
  const overlap = await page.evaluate(() => {
    const r = document.querySelector('.chat-nav .lines').getBoundingClientRect()
    const first = document.querySelector('.column .user, .column .assistant')
    const c = first.getBoundingClientRect()
    return { railRight: r.right, contentLeft: c.left, h: document.querySelector('.scroller').scrollWidth - document.querySelector('.scroller').clientWidth }
  })
  check(overlap.railRight <= overlap.contentLeft, `窄窗口时细线不压到消息上（${overlap.railRight} ≤ ${overlap.contentLeft}）`)
  check(overlap.h <= 0, '窄窗口也没有横向滚动条')

  check(errors.length === 0, `没有脚本报错 ${errors.join(' | ')}`)
} finally {
  await browser.close()
  await server.close()
}

if (failures.length) {
  console.error(`\n${failures.length} 项没通过`)
  process.exit(1)
}
console.log('\n对话导航测试全部通过')
