/**
 * 浏览器预览用的模拟宿主（npm run dev）。
 * 模拟会话存储、流式回复、工具调用与确认流程，便于在没有 Windows 的情况下开发界面。
 */
import type { HostTransport } from './bridge'
import type { AttachmentRef, Conversation, Expert, HostEvent, McpVendor, McpRegistryItem, UserConnector, UserConnectorInput, MemoryItem, Notice, Mode, SubtaskDto, Team, TeamInput, TeamNote, TeamRunRecord, TerminalRun, UiMessage, WeeklyReport, AssetTemplate } from './types'
import { mockHomeScenes } from './mockHomeScenes'

// 个人周报、流程提示（features/insights）的模拟数据
let mockWeeklySeen = false
// 我的模板（features/assets）
const mockTemplates: AssetTemplate[] = [
  { id: 'tpl_1', name: '外贸报价单', usage: '换客户名、单价和交期', fileName: '报价单-ACME.xlsx', kind: 'sheet', size: 48211, libraryItemId: 'lib1', createdAt: new Date(Date.now() - 6 * 86400000).toISOString(), usedCount: 4, lastUsedAt: new Date(Date.now() - 86400000).toISOString(), exists: true },
  { id: 'tpl_2', name: '质检周报', usage: '', fileName: '质检周报-第48周.docx', kind: 'document', size: 31200, libraryItemId: 'lib2', createdAt: new Date(Date.now() - 20 * 86400000).toISOString(), usedCount: 2, lastUsedAt: null, exists: true },
]
let mockHintsOff = false
/** 自动审核开关（mock）：宿主 Security/AutoReviewFeature */
let mockAutoReview = false
const mockHinted = new Set<string>()
function mockWeekly(offset: number): WeeklyReport {
  const d = new Date()
  d.setDate(d.getDate() - ((d.getDay() + 6) % 7) + 7 * offset)
  const ymd = (x: Date) => `${x.getFullYear()}-${String(x.getMonth() + 1).padStart(2, '0')}-${String(x.getDate()).padStart(2, '0')}`
  const end = new Date(d)
  end.setDate(d.getDate() + 6)
  const k = Math.max(0, 3 + offset)
  const outputs = [
    { kind: 'document' as const, count: 5 + k, minutes: (5 + k) * 30 },
    { kind: 'sheet' as const, count: 4, minutes: 80 },
    { kind: 'slides' as const, count: 1, minutes: 45 },
  ]
  return {
    weekStart: ymd(d), weekEnd: ymd(end), tasks: 12 + k, completed: 11 + k, chats: 18, translations: 9,
    outputs, skills: [{ name: '表格整理', count: 4 }, { name: '会议纪要', count: 3 }, { name: '外贸邮件', count: 2 }],
    days: [3, 2, 4, 1, 2 + k, 0, 0], estimatedMinutes: outputs.reduce((a, o) => a + o.minutes, 0) + 2 * 10 + 9 * 3 + 18 * 2,
    files: outputs.reduce((a, o) => a + o.count, 0), empty: false,
    saved: { commands: 2, templates: 1, skills: 1, memories: 3, total: 7 },
  }
}

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms))

// 安全中心：锁住的那几项照着真实默认值来，开发预览里才看得出区别
const mockSecurity = [
  { key: 'developer_tools', value: false, locked: true, kind: 'bool', title: "开发者工具（写程序用）", risk: "打开后，办事模式下 AI 多了按内容搜代码（grep）、一次改多处（multi_edit）和 git 工具（查看状态 / 改动 / 历史、提交），这类任务走「编程任务」场景（后台没单独配模型时用「任务」的模型），输入框可以用 /init 生成项目说明 FLYKNIT.md。提交照样按权限和命令规则确认；推送、强制推送、删分支、丢弃修改等 git 操作按高危逐次确认。只给写程序的同事打开。默认关闭。", min: null, max: null },
  { key: 'computer_use', value: false, locked: true, kind: 'bool', title: "电脑操作（AI 操作 Windows 程序）", risk: "打开后，办事模式下 AI 能读取并操作 IT 允许的 Windows 程序窗口（ERP、WMS 等没有接口的老客户端）：按控件点击、填写、按键、滚动，读的是系统的无障碍信息，不截图。只能操作「允许的程序」名单里的程序（名单为空 = 一个都不能操作）；命令行、系统管理工具、资源管理器、浏览器、远程桌面和 FlyknitBuddy 自己永远不能操作。密码框不代填，会提交、保存、删除的操作先问员工，「仅可查看」权限下不能填写和提交；AI 操作时屏幕顶部有提示条，员工随时可以点「停止」。默认关闭。", min: null, max: null },
  { key: 'computer_guide', value: false, locked: true, kind: 'bool', title: "指给我看（AI 指出点哪里，员工自己操作）", risk: "打开后，办事模式下可以让 AI「教我怎么做」：AI 用绿色的 AI 鼠标指出下一步点哪里、填什么，由你自己操作。默认关闭。", min: null, max: null },
  { key: 'computer_vision', value: false, locked: true, kind: 'bool', title: "看图识别界面（电脑操作的视觉兜底）", risk: "读不到控件的程序，AI 截下这一个窗口交给识图模型认按钮，按位置点击每次都先问你。默认关闭。", min: null, max: null },
  { key: 'ask_user', value: true, locked: false, kind: 'bool', title: "AI 用选项向员工提问", risk: "关闭后 AI 缺信息时只能在回答里用文字提问，员工要自己打字回复，任务也要等下一条消息才能继续。", min: null, max: null },
  { key: 'sandbox', value: true, locked: true, kind: 'bool', title: '工作区隔离', risk: '关闭后 AI 可以在工作区之外读写文件。危险命令仍会拦截，但范围限制没有了。', min: null, max: null },
  { key: 'network_allowlist', value: true, locked: true, kind: 'bool', title: '网络访问白名单', risk: '关闭后 AI 可以访问任意网址。', min: null, max: null },
  { key: 'trusted_folders', value: true, locked: true, kind: 'bool', title: 'AI 专用文件夹（少弹确认）', risk: '开启后员工可以把一个文件夹标成 AI 专用，里面的普通操作不再逐个确认。', min: null, max: null },
  { key: 'system_tools', value: false, locked: false, kind: 'bool', title: '系统级工具（注册表 / 服务 / 计划任务 / WMI）', risk: '开启后 AI 可以调用这些工具，它们能绕过一部分文件和进程限制。', min: null, max: null },
  { key: 'delete_protection', value: true, locked: true, kind: 'bool', title: '删除保护（回收站）', risk: '关闭后 AI 删除的文件直接永久删除，不进回收站，无法恢复。', min: null, max: null },
  { key: 'auto_backup', value: true, locked: false, kind: 'bool', title: '修改文件前自动备份', risk: '关闭后 AI 覆盖文件将无法还原。删除仍会进回收站，但覆盖写不会。', min: null, max: null },
  { key: 'backup_quota_mb', value: 512, locked: false, kind: 'int', title: '备份容量上限（MB）', risk: '调小之后较早的备份会被提前清掉。', min: 64, max: 20480 },
  { key: 'batch_delete_threshold', value: 20, locked: true, kind: 'int', title: '批量删除确认阈值', risk: '调大之后，一次删除更多文件也不再额外确认。', min: 1, max: 10000 },
  { key: 'notifications', value: true, locked: false, kind: 'bool', title: '任务完成通知', risk: '关闭后任务跑完不会提醒，需要自己回来看。', min: null, max: null },
  { key: 'notification_sound', value: false, locked: false, kind: 'bool', title: '通知提示音', risk: '', min: null, max: null },
]

// 伪造录音的计时器（只在开发预览里用）
let speechTimer: number | null = null
let speechElapsed = 0
function stopSpeechTimer() {
  if (speechTimer !== null) clearInterval(speechTimer)
  speechTimer = null
}
const now = () => new Date().toISOString()
const uid = () => Math.random().toString(36).slice(2, 10)

/** 开发预览里的文档画布：AI「写」出来的文稿放在内存里 */
const MOCK_DOC = 'D:\\工作区\\CFT 会议发言稿.md'
const MOCK_DOC_TEXT = `# CFT 会议发言稿：AI 数据治理与落地

## 一、开场

我们这一年做 AI，最大的体会是：**AI 能不能进生产现场，不取决于模型多强**，取决于三件事——数据通不通、知识有没有沉淀、过程管不管得住。

## 二、数据治理怎么做

1. **统一接入**：每个系统先建「接入台账」，写清接口文档、负责人、维护窗口。
2. **统一权限**：身份、组织、密级由中台自己管，默认拒绝。
3. **统一审计**：每一次调用都记录是谁、代表哪个员工、用了哪个工具。

> 一句话收尾：不是把数据搬到一起，而是让数据可以被安全地、可追溯地重复使用。

| 项目 | 负责部门 | 上线时间 |
| --- | --- | --- |
| 考勤分析 | 人事部 | 11 月 |
| 质检周报 | 品管部 | 12 月 |
`
/** 编码模式的开发预览：工作区里的几个代码文件（相对路径 → 内容） */
  /** 开发预览：编码模式报给宿主的编辑器状态（测试里看） */
  const mockFocus: unknown[] = []
  /** 开发预览：正在整理交接摘要的新任务（点「不带了」就删掉） */
  const mockHandoffs = new Set<string>()
  /** 开发预览：源代码管理的改动（真实的是宿主跑 git status） */
  const mockScm = {
    branch: 'feature/login', ahead: 1, behind: 0,
    changes: [
      { path: 'README.md', workspacePath: 'README.md', status: 'M', staged: true, oldPath: '' },
      { path: 'src/report.py', workspacePath: 'src\\report.py', status: 'M', staged: false, oldPath: '' },
      { path: 'src/config.yaml', workspacePath: 'src\\config.yaml', status: 'M', staged: false, oldPath: '' },
      { path: 'src/new_util.py', workspacePath: 'src\\new_util.py', status: 'U', staged: false, oldPath: '' },
    ],
  }
  /** 开发预览：语言服务（真实的是宿主起的 pyright / typescript-language-server 等） */
  let mockLspTrusted = false
  const mockLspText = new Map<string, string>()
  /** 开发预览：开着计划模式的对话（这一轮只出方案） */
  const mockPlanMode = new Set<string>()
  ;(window as unknown as { __mockFocus: unknown[] }).__mockFocus = mockFocus
  /** 开发预览：员工在文件树里新建的文件 / 文件夹（父路径 → [名字, 是不是文件夹, 大小]） */
  const mockCreated: Record<string, [string, boolean, number][]> = {}
  let mockPtyCount = 0
  const mockPtyLine = new Map<string, string>()
  let mockReportOriginal = ''
  const mockCode = new Map<string, string>([
    ['src\\report.py', "# -*- coding: utf-8 -*-\n\"\"\"汇总 D:\\日报 下的产量日报，按日期排好写进汇总表\"\"\"\nfrom datetime import datetime\n\ndef parse_date(text):\n    return datetime.strptime(text, '%Y/%m/%d')\n\n\ndef summarize(rows):\n    out = {}\n    for row in rows:\n        day = parse_date(row['日期'])\n        out.setdefault(day, 0)\n        out[day] += int(row['产量'])\n    return dict(sorted(out.items()))\n"],
    ['src\\mail_stats.py', "import re, collections\n\nEMAIL_RE = re.compile(r'[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}')\n\ndef count_senders(lines):\n    return collections.Counter(m.group(0) for l in lines for m in EMAIL_RE.finditer(l))\n"],
    ['src\\config.yaml', "source: D:\\日报\noutput: D:\\报表\\产量汇总.xlsx\nshifts:\n  - 早班\n  - 夜班\n"],
    ['tests\\test_report.py', "from src.report import parse_date\n\ndef test_slash():\n    assert parse_date('2026/10/3').day == 3\n"],
    ['README.md', '# 产量报表脚本\n\n运行：`python -m src.report`\n'],
    ['vue3-login\\src\\App.vue', '<script setup>\nimport LoginForm from \'./components/LoginForm.vue\'\n</script>\n\n<template>\n  <LoginForm />\n</template>\n'],
    ['requirements.txt', 'openpyxl==3.1.5\npytest==8.3.3\n'],
  ])
  mockReportOriginal = mockCode.get('src\\report.py') ?? ''
  const mockDocs = new Map<string, string>()
/** 模拟宿主画好的一页 PPT（真宿主由 Flyknit.Core/Preview/Pptx 生成，结构相同：完整 HTML + CSP + cqw 排版） */
function mockSlide(n: number, title: string, lines: string[], cover = false, notes = '') {
  const esc = (x: string) => x.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
  const head =
    '<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; img-src data:; style-src \'unsafe-inline\'">' +
    '<style>html,body{margin:0;overflow:hidden;background:#fff}.slide{position:relative;width:100vw;aspect-ratio:16/9;container-type:inline-size;overflow:hidden;font-family:\'Microsoft YaHei\',sans-serif}</style></head><body>'
  const body = cover
    ? `<div class="slide" style="background:#1F4E79;color:#fff"><div style="position:absolute;left:8cqw;top:18cqw;font-size:4.4cqw;font-weight:700">${esc(title)}</div>` +
      `<div style="position:absolute;left:8cqw;top:27cqw;font-size:1.9cqw;line-height:1.6;opacity:.85">${lines.map(esc).join('<br>')}</div></div>`
    : `<div class="slide"><div style="position:absolute;left:0;top:0;width:1.2cqw;height:100%;background:#1F4E79"></div>` +
      `<div style="position:absolute;left:6cqw;top:4cqw;font-size:3.3cqw;font-weight:700;color:#1F2937">${esc(title)}</div>` +
      `<ul style="position:absolute;left:6cqw;top:12cqw;margin:0;padding-left:2.4cqw;font-size:2.2cqw;line-height:1.7;color:#1F2937">${lines.map((l) => `<li>${esc(l)}</li>`).join('')}</ul>` +
      `<div style="position:absolute;right:3cqw;bottom:2cqw;font-size:1.1cqw;color:#6B7280">${n}</div></div>`
  return { title: `第 ${n} 页 · ${title}`, text: [title, ...lines].join('\n') + (notes ? `\n【备注】${notes}` : ''), html: head + body + '</body></html>', notes: notes || null }
}

function docVersion(text: string): string {
  let h = 0
  for (let i = 0; i < text.length; i++) h = (h * 31 + text.charCodeAt(i)) | 0
  return (h >>> 0).toString(16)
}

/** 开发预览里的快捷指令 */
const mockItCommands = [
  { name: '周报', title: '写本周工作周报', description: '', template: '帮我写 {日期} 这一周的工作周报：完成了什么、遇到什么问题、下周计划，用表格列出关键数字' },
  { name: '质检汇总', title: '汇总车间质检数据', description: '', template: '汇总 {车间} {日期} 的质检数据，算出不良率，按缺陷类型排序并分析主要原因' },
]
const mockMyCommands: { name: string; title: string; description: string; template: string }[] = [
  { name: '润色', title: '把下面这段话改得更正式', description: '', template: '把下面这段话改得更正式、简洁，保留原意：{内容}' },
]

export function createMockHost(): HostTransport {
  let handler: (data: unknown) => void = () => {}
  /** 语音确认（?voiceconfirm）要按 requestId 找到确认卡片，所以记下发出去的确认 */
  const confirmCards = new Map<string, { conversationId: string; callId: string }>()
  const emit = (event: HostEvent) => {
    if (event.type === 'tool.confirm') confirmCards.set(event.requestId, { conversationId: event.conversationId, callId: event.callId })
    handler({ kind: 'event', event })
  }
  let demoTimer = 0
  let demoSteps: Record<string, unknown>[] = []
  let demoPaused = false
  let demoStartedAt = 0
  let voiceTurn = 0
  let voiceTimer = 0
  let bargeTimer = 0
  let bargedOnce = false
  /** 模拟员工说了一句：音量起伏、边说边出字、停一下算说完 */
  const hearVoice = (turn: number, said: string) => {
    clearInterval(voiceTimer)
    let i = 0
    voiceTimer = window.setInterval(() => {
      if (turn !== voiceTurn) return clearInterval(voiceTimer)
      i++
      emit({ type: 'voice.level', turn, level: i < 18 ? 0.2 + 0.5 * Math.abs(Math.sin(i / 2)) : 0.02 } as HostEvent)
      if (i % 3 === 0 && i <= 18) emit({ type: 'voice.partial', turn, text: said.slice(0, Math.ceil((said.length * i) / 18)) } as HostEvent)
      if (i === 26) {
        clearInterval(voiceTimer)
        emit({ type: 'voice.utterance', turn, text: said } as HostEvent)
      }
    }, 120)
  }
  /** 下一句模拟员工说的话（语音确认时说「确认」） */
  let voiceNext = ''
  const voicePrefs = { wake: false, bargeIn: true }
  const voicePrefsView = () => {
    const q = new URLSearchParams(location.search)
    return {
      ...voicePrefs,
      wakeAllowed: q.has('voicewake'),
      wakePhrase: '你好小飞',
      wakeProblem: voicePrefs.wake && q.has('wakeproblem') ? '这台电脑没有装中文或英文的语音识别（Windows 设置 › 时间和语言 › 语音），唤醒词用不了' : '',
      bargeInSupported: true,
      confirmAllowed: q.has('voiceconfirm'),
    }
  }

  // ---------- MCP 连接器（模拟管理员上架的几家） ----------
  const mcpVendor = (id: string, name: string, description: string, extra: Partial<McpVendor> = {}): McpVendor => ({
    id, name, description, detail: '', icon: '', publisher: '', category: '', homepage: '', transport: 'http', auth: 'none',
    examples: [], fields: [], needsInput: [], status: 'disconnected', error: '', enabled: false, serverName: '',
    transportUsed: '', connectedAt: null, tools: [], ...extra,
  })
  const mcpVendors: McpVendor[] = [
    mcpVendor('tencent-docs', '腾讯文档', '创建、编辑和协作腾讯文档。用自然语言管理在线表格、文档和幻灯片，轻松完成内容查询、数据整理和团队协同。', {
      publisher: '腾讯', category: '文档', auth: 'fields', icon: "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' width='120' height='40'%3E%3Crect width='120' height='40' rx='6' fill='%233b82f6'/%3E%3Ctext x='60' y='27' font-size='18' text-anchor='middle' fill='white'%3EDOCS%3C/text%3E%3C/svg%3E",
      detail: '连接后，AI 可以：\n\n- 新建在线表格、文档并填入内容\n- 读取、总结你最近编辑的文档\n- 在表格里按条件查找、排序数据',
      fields: [{ key: 'API_KEY', label: 'API Key', secret: true, required: true, placeholder: '在腾讯文档开放平台获取', help: '腾讯文档 → 设置 → 开放平台 → 创建密钥', preset: false, hasValue: false, value: '' }],
      needsInput: ['API_KEY'],
      examples: ['帮我在腾讯文档里新建一个在线表格，包含姓名、部门、入职日期三列，并填入示例数据', '打开我最近编辑的腾讯文档，帮我总结文档的主要内容和关键要点', '在腾讯文档的表格里查找所有【销售额】大于 10 万的记录，按金额从高到低排序', '帮我把这份会议纪要整理成腾讯文档，按议题分段并标注负责人和截止日期'],
    }),
    mcpVendor('wecom', '企业微信', '企业微信官方 CLI 套件，覆盖消息、邮件、文档、待办、日程、会议、微盘、通讯录等业务功能。', { publisher: '腾讯', category: '办公', icon: "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' width='24' height='36'%3E%3Ccircle cx='12' cy='10' r='8' fill='%23f24e1e'/%3E%3Ccircle cx='12' cy='26' r='8' fill='%230acf83'/%3E%3C/svg%3E", examples: ['给生产部群发一条明天停电检修的通知'] }),
    mcpVendor('tencent-meeting', '腾讯会议', '通过命令行创建、查询和管理腾讯会议。支持快速发起会议、查看日程安排、管理参会人员。', { publisher: '腾讯', auth: 'oauth', category: '会议' }),
    mcpVendor('qq-mail', 'QQ邮箱', '收发、搜索和整理 QQ 邮件。用自然语言读取邮件内容、汇总邮件线程、管理文件夹。', { publisher: '腾讯', category: '邮件' }),
    mcpVendor('feishu', '飞书', '通过命令行管理飞书/Lark 全产品能力：即时通讯、邮箱、日历、云文档、电子表格、多维表格（Base）、任务等。', { publisher: '字节跳动', category: '办公' }),
    mcpVendor('lexiang', '乐享知识库', '搜索、创建和管理乐享知识库中的文档。支持导入 Markdown、按标签整理内容、追踪团队文档的更新。', { category: '知识库' }),
  ]
  const myConnectors: UserConnector[] = []
  const mockRegistry: McpRegistryItem[] = [
    { name: 'app.linear/linear', title: 'Linear', description: '管理 Linear 里的任务、项目和迭代：新建、查询、更新任务状态。', homepage: 'https://linear.app', icon: '', version: '1.0.0', transport: 'http', needsKey: false },
    { name: 'com.notion/mcp', title: 'Notion', description: '搜索、读取和编辑 Notion 页面与数据库。', homepage: 'https://notion.so', icon: '', version: '1.2.0', transport: 'http', needsKey: false },
    { name: 'io.github.github/github-mcp-server', title: 'GitHub', description: '仓库、Issue、Pull Request、代码搜索。', homepage: 'https://github.com/github/github-mcp-server', icon: '', version: '0.9.0', transport: 'http', needsKey: true },
    { name: 'com.atlassian/atlassian-mcp-server', title: 'Atlassian', description: 'Jira 与 Confluence：查询和更新工单、搜索文档。', homepage: 'https://atlassian.com', icon: '', version: '1.0.0', transport: 'sse', needsKey: false },
    { name: 'com.stripe/mcp', title: 'Stripe', description: '查询付款、客户与订阅。', homepage: 'https://stripe.com', icon: '', version: '0.3.1', transport: 'http', needsKey: true },
  ]
  const conversations = new Map<string, Conversation>()
  const messages = new Map<string, UiMessage[]>()
  /** 开发预览：每个对话的后台命令（终端标签里能停） */
  const terminalRuns = new Map<string, TerminalRun[]>()
  const confirmWaiters = new Map<string, (choice: string) => void>()
  const mockCompacted = new Set<string>()
  const stopped = new Set<string>()
  /** 开发预览的插话：正在回答的对话、各对话待发的话 */
  const runningConvs = new Set<string>()
  /** 模拟：任务中心里停掉的任务 */
  const stoppedTasks = new Set<string>()
  /** 模拟：看门狗提醒后点了「不用管」的任务 */
  const watchdogDismissed = new Set<string>()
  /** 模拟：拆开的几组事（原对话 → 组） */
  const mockGroups = new Map<string, { groupId: string; items: { taskId: string; conversationId: string; title: string; state: string; stopReason: string; runs: number; tokensUsed: number; step: string; done: number; total: number }[] }[]>()
  const dismissedRuns = new Set<string>()
  const revertedMock = new Set<string>()
  const MOCK_XLSX = 'D:\\日报\\2026-09\\汇总.xlsx'
  const MOCK_MD = 'D:\\日报\\说明.md'
  const MOCK_NEW = 'D:\\日报\\10月计划.md'
  const MOCK_OLD = 'D:\\日报\\旧模板.xlsx'
  const changePreviews: Record<string, unknown> = {
    'mock:before.xlsx': { kind: 'table', sections: [{ title: '汇总', rows: [['车间', '产量', '良率'], ['A 车间', '1200', '96%'], ['B 车间', '980', '94%'], ['C 车间', '1100', '95%']] }] },
    [MOCK_XLSX]: { kind: 'table', sections: [{ title: '汇总', rows: [['车间', '产量', '良率'], ['A 车间', '1250', '96%'], ['B 车间', '980', '94%'], ['D 车间', '640', '92%'], ['C 车间', '1100', '97%']] }] },
    'mock:before.md': { kind: 'markdown', text: '# 日报整理说明\n\n每天的日报放在 D:\\日报 下。\n\n文件名格式：日报-YYYYMMDD.xlsx\n\n有问题找张三。' },
    [MOCK_MD]: { kind: 'markdown', text: '# 日报整理说明\n\n每天的日报按月份放在 D:\\日报\\YYYY-MM 下。\n\n文件名格式：日报-YYYYMMDD.xlsx\n\n汇总表见 2026-09\\汇总.xlsx。\n\n有问题找张三。' },
    [MOCK_NEW]: { kind: 'markdown', text: '# 10 月计划\n\n- 继续按月整理\n- 每周一出汇总' },
  }
  const inbox = new Map<string, { id: string; text: string; mode: 'steer' | 'queue'; at: string; files?: string[] }[]>()
  const emitInbox = (conversationId: string) =>
    emit({ type: 'chat.pending', conversationId, items: [...(inbox.get(conversationId) ?? [])] })

  /** 回答一轮；结束后有排队、插话没读到的，合成一句接着发（和宿主的 RunInbox.TakeNext 一样） */
  async function runTurn(c: Conversation, text: string, attachments: AttachmentRef[], messageId?: string) {
    runningConvs.add(c.id)
    try {
      await reply(c, text, attachments, messageId)
    } finally {
      runningConvs.delete(c.id)
    }
    const list = inbox.get(c.id) ?? []
    if (list.length === 0) return
    const steer = list.filter((x) => x.mode === 'steer')
    const next = steer.length > 0 ? steer : [list.find((x) => x.mode === 'queue')!]
    inbox.set(c.id, list.filter((x) => !next.includes(x)))
    emitInbox(c.id)
    const merged = next.map((x) => x.text).join('\n\n')
    const user: UiMessage = { id: next[0].id, role: 'user', content: merged, attachments: [], createdAt: now() }
    emit({ type: 'chat.message', conversationId: c.id, message: user })
    void runTurn(c, merged, [], next[0].id)
  }
  // 专家：管理员发布的。?experts=none 看没有专家时的样子
  const minutesAgo = (min: number) => new Date(Date.now() - min * 60000).toISOString()
  const mockExperts = (
    new URLSearchParams(location.search).get('experts') === 'none'
      ? []
      : [
          {
            id: 'mes_analyst', name: 'MES生产分析专家', avatar: '🏭', category: '生产',
            tagline: '生产数据查询、产量异常与设备停机分析', tags: ['产量分析', '设备停机', '工单进度'], author: 'IT 部 · 张工',
            description: '负责：MES 生产数据查询、产量异常、工单进度、设备停机、产能分析\n适合：查生产订单、分析产量下降、分析停机原因\n不负责：财务、人事、修改 ERP 订单\n需要的信息：车间 / 产线、日期范围、订单号（可选）',
            examples: ['昨天 A 车间产量为什么下降？', '本周 3 号线停机时间最长的设备是哪台？', '工单 WO-1001 现在到哪一步了？'],
            readOnly: true, version: 3, uses: 112100, users: 86, publishedAt: minutesAgo(60 * 24 * 3),
          },
          {
            id: 'quality', name: '质检数据分析', avatar: '🔬', category: '生产',
            tagline: '不良率趋势、批次追溯、8D 报告草稿', tags: ['不良率', '批次追溯'], author: '',
            description: '', examples: ['上个月哪个工序的不良率最高？'], readOnly: true, version: 1, uses: 8420, users: 23, publishedAt: minutesAgo(60 * 5),
          },
          {
            id: 'plan', name: '生产排程助手', avatar: '', category: '生产',
            tagline: '按订单交期和产能排周计划', tags: ['排程', '产能'], author: '计划部',
            description: '', examples: [], readOnly: false, version: 2, uses: 3100, users: 9, publishedAt: minutesAgo(60 * 24 * 10),
          },
          {
            id: 'it_ops', name: 'IT 运维专家', avatar: '🛠️', category: 'IT',
            tagline: '电脑、网络、打印机问题排查', tags: ['网络排障', '打印机'], author: 'IT 部',
            description: '负责：办公电脑、网络、打印机、常用软件的问题排查', examples: ['打印机打不出来', '电脑突然很卡'],
            readOnly: false, version: 1, uses: 16050000, users: 412, publishedAt: minutesAgo(60 * 24 * 30),
          },
          {
            id: 'erp_helper', name: 'ERP 操作指导', avatar: '🧾', category: 'IT',
            tagline: '一步步教你在 ERP 里查单、录单、出报表', tags: ['ERP', '操作指导'], author: '',
            description: '', examples: [], readOnly: true, version: 4, uses: 47130, users: 140, publishedAt: minutesAgo(60 * 24),
          },
          {
            id: 'report', name: '报表助手', avatar: '📊', category: '行政',
            tagline: '把 Excel 数据整理成周报、月报', tags: ['Excel', '周报'], author: '行政部',
            description: '', examples: ['把这周的考勤表做成部门汇总'], readOnly: false, version: 2, uses: 21900, users: 77, publishedAt: minutesAgo(60 * 24 * 2),
          },
        ]
  ) as Expert[]

  // ?lang=vi-VN / en-US 看其它语言下的排版
  let language = new URLSearchParams(location.search).get('lang') || 'zh-CN'

  // 更新条在浏览器里没法真的更新，用 ?update=ready / ?update=needsit 看样子
  const wanted = new URLSearchParams(location.search).get('update') ?? 'none'
  let lastNetwork: unknown = null
  const mockUpdate = {
    stage: wanted,
    version: '0.3.0',
    notes: '· 语音输入支持越南语\n· 修复了大表格偶尔卡住的问题\n· 安全中心可以看到最近被拦下来的操作',
    progress: 1,
    message: 'C:\\Program Files\\FlyknitBuddy',
  }
  const workspaces = [
    { path: 'C:\\Users\\demo\\Documents\\Flyknit', name: 'Flyknit', exists: true, isDefault: true },
    { path: 'D:\\agentwork', name: 'agentwork', exists: true, isDefault: false },
    { path: 'D:\\', name: 'D:\\', exists: true, isDefault: false },
  ]
  let defaultWorkspace = workspaces[1].path
  /** 开发预览：项目清单（宿主 Core/Projects 存在 projects.json） */
  const mockProjects = [
    { id: 'pj_demo1', name: 'restaurant-system', path: 'D:\\agentwork', goal: '餐厅点餐系统：先把下单接口的 p95 延迟降到 200 毫秒以内', notes: '后端 FastAPI，前端 Vue 3；用 pnpm', createdAt: '2026-10-30T09:00:00+08:00', openedAt: '2026-11-20T18:00:00+08:00', exists: true },
  ]
  let maximized = false
  const ago = (min: number) => new Date(Date.now() - min * 60000).toISOString()
  const securityEvents = [
    { id: 9, conversationId: '', title: '', scene: '', tool: 'security_settings', detail: '「任务完成通知」：开启 → 关闭', decision: 'changed', reason: '', createdAt: ago(1) },
    { id: 8, conversationId: '', title: '下载供应商报价', scene: 'agent', tool: 'run_shell', detail: 'Invoke-WebRequest https://pastebin.com/raw/abc -OutFile D:\\a.ps1', decision: 'blocked', reason: '要访问的 pastebin.com 不在网络白名单内，已阻止', createdAt: ago(2) },
    { id: 6, conversationId: '', title: '整理 D 盘的日报文件', scene: 'agent', tool: 'run_shell', detail: 'Get-ChildItem D:\\日报\\*.xlsx | ForEach-Object { … Move-Item … }', decision: 'approved', reason: '', createdAt: ago(3) },
    { id: 5, conversationId: '', title: '清理临时文件', scene: 'agent', tool: 'run_shell', detail: 'Remove-Item -Recurse -Force C:\\Windows\\Temp', decision: 'blocked', reason: '命中安全规则（Remove-Item -Recurse -Force），此类命令可能损害系统，已阻止', createdAt: ago(26) },
    { id: 4, conversationId: '', title: '质检数据周报', scene: 'agent', tool: 'write_file', detail: 'E:\\备份\\质检周报.xlsx', decision: 'rejected', reason: '', createdAt: ago(95) },
    { id: 7, conversationId: '', title: '打开 ERP 网页', scene: 'agent', tool: 'open_app', detail: 'msedge https://erp.shenzhougroup.com/report', decision: 'allowed', reason: '', createdAt: ago(150) },
    { id: 3, conversationId: '', title: '安装 ERP 客户端', scene: 'agent', tool: 'run_shell', detail: 'msiexec /i \\\\fileserver\\soft\\erp.msi /qn', decision: 'remembered', reason: '', createdAt: ago(180) },
    { id: 2, conversationId: '', title: 'Email gửi nhà cung cấp', scene: 'chat', tool: 'write_file', detail: 'D:\\草稿\\供应商邮件.txt', decision: 'approved', reason: '', createdAt: ago(3 * 1440) },
    { id: 1, conversationId: '', title: '车间排班表翻译成越南语', scene: 'translate', tool: 'delete_path', detail: 'D:\\排班\\旧排班表.docx', decision: 'approved', reason: '', createdAt: ago(12 * 1440) },
  ]
  // 资料库（演示数据）：图片用 SVG 渐变代替
  const svg = (c1: string, c2: string, w: number, h: number, label: string) =>
    'data:image/svg+xml;utf8,' +
    encodeURIComponent(
      `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="${c1}"/><stop offset="1" stop-color="${c2}"/></linearGradient></defs><rect width="100%" height="100%" fill="url(#g)"/><text x="50%" y="52%" font-size="${Math.round(w / 10)}" fill="white" text-anchor="middle" font-family="sans-serif">${label}</text></svg>`,
    )
  type MockLib = import('./types').LibraryItem
  const libItem = (id: string, name: string, kind: MockLib['kind'], source: string, days: number, extra: Partial<MockLib> = {}): MockLib => ({
    id, name, path: `C:\\Users\\demo\\Documents\\Flyknit\\${name}`, kind, mime: '', size: 1024 * (40 + id.length * 37), source,
    conversationId: null, folderId: null, favorite: false, managed: source !== 'output', hidden: false, exists: true,
    createdAt: new Date(Date.now() - days * 86400000).toISOString(), updatedAt: new Date(Date.now() - days * 86400000).toISOString(),
    deletedAt: null, url: '', thumbUrl: null, ...extra,
  })
  const libFolders: import('./types').LibraryFolder[] = [{ id: 'f1', name: '品牌素材', count: 0, createdAt: now(), updatedAt: now() }]
  const library: MockLib[] = [
    libItem('l1', 'FlyknitBuddy-logo.png', 'image', 'upload', 1, { thumbUrl: svg('#1d4ed8', '#60a5fa', 400, 400, 'Logo'), url: svg('#1d4ed8', '#60a5fa', 800, 800, 'Logo'), favorite: true }),
    libItem('l2', '安全海报.png', 'image', 'output', 2, { thumbUrl: svg('#0f172a', '#2563eb', 400, 560, '海报'), url: svg('#0f172a', '#2563eb', 800, 1120, '海报') }),
    libItem('l3', '录音.m4a', 'audio', 'upload', 4),
    libItem('l4', '粘贴的 markdown.md', 'document', 'library', 5),
    libItem('l5', '服装OEM产业AI数字化转型专家访谈准备稿.docx', 'document', 'output', 7),
    libItem('l6', '城市夜景.png', 'image', 'paste', 3, { thumbUrl: svg('#312e81', '#0ea5e9', 480, 300, '截图'), url: svg('#312e81', '#0ea5e9', 960, 600, '截图') }),
    libItem('l7', '九月产量汇总.xlsx', 'sheet', 'output', 8),
    libItem('l8', 'Q3 汇报.pptx', 'slides', 'output', 9),
    libItem('l9', '会议要点.md', 'note', 'note', 0),
    libItem('l10', 'run.py', 'code', 'output', 1, { hidden: true }),
  ]
  const libTrash: MockLib[] = []
  const persona = {
    preset: 'default',
    effective: 'default',
    custom: '耐心、礼貌、简洁、专业。',
    callName: '王工',
    assistantName: '',
    playfulAllowed: false,
    customAllowed: true,
    presets: [
      { key: 'default', playful: false }, { key: 'professional', playful: false }, { key: 'friendly', playful: false },
      { key: 'direct', playful: false }, { key: 'imaginative', playful: true }, { key: 'efficient', playful: false },
      { key: 'roast', playful: true }, { key: 'socratic', playful: false },
    ],
    about: { department: '质检部', position: '质检员', language: '', systems: 'ERP、MES', folders: 'D:\\报表', other: '' },
  }

  const memory = {
    items: [
      { id: 'm1', kind: 'preference', text: '报表默认保存到 D:\\报表，文件名带日期', date: '2026-09-28', lastSeen: '2026-10-05', proofCount: 3, history: ['报表保存到桌面'], slot: 'save_folder', slotLabel: '文件默认保存位置' },
      { id: 'm2', kind: 'preference', text: '给越南同事的通知用中越双语', date: '2026-10-02' },
      { id: 'm3', kind: 'fact', text: '日报放在 D:\\日报，按月份分文件夹', date: '2026-10-05' },
      { id: 'm6', kind: 'fact', text: 'ERP 测试环境地址是 http://10.2.0.15:8080', date: '2026-05-10', lastSeen: '2026-06-01', validUntil: '2026-08-30', expired: true },
      { id: 'm4', kind: 'success', text: '质检周报先按车间汇总再画折线图，阅读最清楚', date: '2026-10-01' },
      { id: 'm5', kind: 'lesson', text: '.xls 旧格式要先另存为 .xlsx 再读取，否则会乱码', date: '2026-09-30' },
    ] as MemoryItem[],
    episodes: [
      {
        id: 'e1', conversationId: '', title: '生成质检周报', task: '根据 9 月质检数据生成周报', summary: '读取 D:\\质检\\9月.xlsx，按车间汇总不良率，生成 Excel 周报并保存到 D:\\报表',
        outcome: 'success', procedure: '1. 读取质检数据\n2. 按车间汇总不良率\n3. 生成折线图\n4. 保存到 D:\\报表\\质检周报_日期.xlsx', lessons: [], feedback: 1, uses: 3, createdAt: '2026-10-01T10:00:00+08:00',
      },
      {
        id: 'e2', conversationId: '', title: '安装 ERP 客户端', task: '从共享盘安装 ERP 客户端', summary: '安装程序被杀毒软件拦截', outcome: 'failure',
        procedure: '1. 先暂停实时防护\n2. 以管理员身份运行安装包', lessons: ['安装前先确认杀毒软件不会拦截'], feedback: 0, uses: 0, createdAt: '2026-09-25T15:00:00+08:00',
      },
    ],
    skills: [{ name: 'qc-weekly-report', description: '生成质检周报（按车间汇总、折线图、保存到 D:\\报表）', path: 'C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\skills\\learned\\qc-weekly-report', status: 'active' as const, version: 2, uses: 5, successes: 4, failures: 1 },
      { name: 'erp-install', description: '安装 ERP 客户端（先关杀毒软件）', path: 'C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\skills\\learned\\erp-install', status: 'candidate' as const, version: 1, uses: 0, successes: 0, failures: 0 },
      { name: 'merge-invoices', description: '合并多张发票 PDF', path: 'C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\skills\\learned\\merge-invoices', status: 'retired' as const, version: 1, uses: 3, successes: 0, failures: 3 }],
  }
  const makeSkill = (name: string, description: string, extra: Record<string, any> = {}) => ({
    name,
    description,
    version: '1.0.0',
    author: 'IT',
    license: 'MIT',
    homepage: '',
    origin: '公司技能库',
    source: 'personal',
    organization: false,
    learned: false,
    required: false,
    enabled: true,
    directory: `C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\skills\\${name}`,
    files: ['references/template.xlsx'],
    scripts: [] as string[],
    bytes: 48000,
    ...extra,
  })
  let skills = [
    makeSkill('excel-report', '按公司模板生成 Excel 周报和月报。需要汇总质检或生产数据时使用。', {
      source: 'organization', organization: true, required: true, version: '1.2.0', origin: '公司技能库',
      files: ['references/周报模板.xlsx', 'scripts/build.py'], scripts: ['scripts/build.py'], bytes: 182000,
    }),
    makeSkill('factory-terms', '工厂专业术语中越柬对照表，翻译时保持用词统一。', {
      source: 'organization', organization: true, version: '3.1.0', files: ['references/terms.csv'], bytes: 96000,
    }),
    makeSkill('meeting-notes', '把会议录音转写的文字整理成结构化会议纪要。', { origin: 'meeting-notes.zip' }),
    makeSkill('qc-weekly-report', '生成质检周报（按车间汇总、折线图、保存到 D:\\报表）', {
      source: 'learned', learned: true, origin: '任务复盘自动总结', version: '', files: [], bytes: 3200,
    }),
  ]
  const libraryItems = [
    { name: 'excel-report', description: '按公司模板生成 Excel 周报和月报', version: '1.2.0', author: 'IT', origin: '上传：excel-report.zip', size: 182000, required: true, installed: true, updatable: false, category: 'office' },
    { name: 'pdf-toolkit', description: 'PDF 合并、拆分、提取文字和表格', version: '2.0.1', author: 'community', origin: 'https://github.com/acme/agent-skills', size: 64000, required: false, installed: false, updatable: false, category: 'office' },
    { name: 'erp-install', description: '在新电脑上安装并配置 ERP 客户端', version: '1.0.0', author: 'IT', origin: '上传：erp-install.zip', size: 24000, required: false, installed: false, updatable: false, category: 'dev' },
    { name: 'image-processing', description: '批量改尺寸、裁剪、压缩、转格式、加水印、拼图，原图不动', version: '1.0.0', author: 'Flyknit', origin: '内置', size: 18000, required: false, installed: false, updatable: false, category: 'design' },
    { name: 'ppt-outline', description: '把一段文字或会议纪要整理成 PPT 大纲和讲稿', version: '0.9.0', author: 'IT', origin: '上传：ppt-outline.zip', size: 12000, required: false, installed: false, updatable: true, category: '' },
    { name: 'quality-weekly', description: '汇总质检数据，按车间生成不良率周报和图表', version: '1.1.0', author: '品质部', origin: '上传：quality-weekly.zip', size: 40000, required: false, installed: false, updatable: false, category: 'production' },
    { name: 'mail-polish', description: '润色邮件和通知，支持中越英三语对照', version: '1.0.3', author: 'community', origin: 'https://github.com/acme/agent-skills', size: 9000, required: false, installed: false, updatable: false, category: 'writing' },
    { name: 'data-clean', description: '清洗 Excel / CSV：去重、补空、统一日期和单位，再做透视汇总', version: '1.4.0', author: 'IT', origin: '上传：data-clean.zip', size: 30000, required: false, installed: false, updatable: false, category: 'data' },
    { name: 'news-brief', description: '按关键词搜集行业资讯，整理成每日简报', version: '0.5.0', author: 'community', origin: 'https://github.com/acme/agent-skills', size: 8000, required: false, installed: false, updatable: false, category: '' },
    { name: '9f2c41ab7e03d5c8', description: '车间排产：按订单交期和机台产能排出一周生产计划', version: '1.0.0', author: '生产部', origin: '上传：schedule.zip', size: 22000, required: false, installed: false, updatable: false, category: '' },
  ]
  // 录音纪要（features/meeting）：模拟环境里按定时器吐转写，看界面用
  const meetingLines = [
    '好，我们开始今天的生产例会。',
    '先看上周的产量，A 车间完成了九十二%，比计划少了一点。',
    '主要是三号线周二停了半天换模具。',
    '这周的排产先按订单交期排，急单优先。',
    '物料那边张经理周五前确认一下鞋面纱线的库存。',
    '质检这周的不良率是一点八%，比上周下降了。',
  ]
  const meetingHistory: any[] = [
    { id: '20261203-1400-p9q8r7', title: '车间早会（手机录音）', startedAt: new Date(Date.now() - 3600000).toISOString(), durationMs: 2_460_000, chars: 3810, conversationId: null, audioPath: null, transcriptPath: 'C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\meetings\\20261203-1400-p9q8r7\\transcript.txt', phone: 'PDA-01', summarized: true },
    { id: '20261202-0930-a1b2c3', title: '12月2日 09:30', startedAt: new Date(Date.now() - 86400000).toISOString(), durationMs: 1_820_000, chars: 5320, conversationId: null, audioPath: 'C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\meetings\\20261202-0930-a1b2c3\\audio.wav', transcriptPath: 'C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\meetings\\20261202-0930-a1b2c3\\transcript.txt', group: '生产例会' },
    ...Array.from({ length: 14 }, (_, i) => ({
      id: `202611${String(28 - i).padStart(2, '0')}-0900-m${i}`,
      title: ['质量周会', '客户来访', '新人培训', '生产例会'][i % 4] + ` ${i + 1}`,
      startedAt: new Date(Date.now() - (3 + i * 4) * 86400000).toISOString(),
      durationMs: 1_200_000 + i * 60_000,
      chars: 2000 + i * 100,
      conversationId: null,
      audioPath: null,
      transcriptPath: null,
      group: i % 3 === 0 ? '生产例会' : i % 3 === 1 ? '客户' : '',
      template: ['quality', 'customer', 'training', 'production'][i % 4],
    })),
  ]
  let meetingLive: any = null
  let meetingReminder = false
  // 模拟环境的录音：1 分钟静音 WAV（播放器能拖、能跳）
  const silentWavUrl = (() => {
    const rate = 8000
    const n = rate * 60
    const buf = new ArrayBuffer(44 + n)
    const v = new DataView(buf)
    const str = (o: number, t: string) => [...t].forEach((c, i) => v.setUint8(o + i, c.charCodeAt(0)))
    str(0, 'RIFF'); v.setUint32(4, 36 + n, true); str(8, 'WAVE'); str(12, 'fmt ')
    v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 1, true); v.setUint32(24, rate, true)
    v.setUint32(28, rate, true); v.setUint16(32, 1, true); v.setUint16(34, 8, true); str(36, 'data'); v.setUint32(40, n, true)
    for (let i = 0; i < n; i++) v.setUint8(44 + i, 128)
    return URL.createObjectURL(new Blob([buf], { type: 'audio/wav' }))
  })()
  const meetingSegments: Record<string, any[]> = {
    '20261202-0930-a1b2c3': meetingLines.map((text, i) => ({ begin: i * 9000, end: i * 9000 + 7000, text, speaker: i % 2 ? 's1' : 's0', translations: {} })),
  }
  const meetingTemplates: Record<string, string> = {}
  const meetingEdits: Record<string, { notes: string; summary: string; attachments: { name: string; size: number; addedAt: string; path: string }[] }> = {}
  let meetingTimer = 0
  const meetingTick = () => {
    if (!meetingLive || meetingLive.status !== 'recording') return
    meetingLive.elapsedMs += 100
    emit({ type: 'meeting.level', level: 0.15 + Math.random() * 0.35, elapsedMs: meetingLive.elapsedMs })
    const n = meetingLive.segments.length
    const phase = meetingLive.elapsedMs % 2600
    if (n < meetingLines.length) {
      const line = meetingLines[n]
      if (phase === 1200) emit({ type: 'meeting.partial', text: line.slice(0, Math.ceil(line.length / 2)) })
      if (phase === 0) {
        const seg = { begin: meetingLive.elapsedMs - 2400, end: meetingLive.elapsedMs - 200, text: line, speaker: n % 3 === 0 ? 'me' : n % 3 === 1 ? 'remote' : '', translations: {} }
        meetingLive.segments.push(seg)
        emit({ type: 'meeting.segment', segment: seg, index: n })
      }
    }
  }
  const suiteItems = [
    { id: 'office-starter', name: '办公三件套', description: '报表、PDF、PPT 一次装好，日常文书够用', theme: 'indigo', icon: 'briefcase', skills: ['excel-report', 'pdf-toolkit', 'ppt-outline'] },
    { id: 'factory-floor', name: '车间管理', description: '质检周报、排产计划和数据清洗，给生产和品质岗', theme: 'emerald', icon: 'factory', skills: ['quality-weekly', '9f2c41ab7e03d5c8', 'data-clean'] },
    { id: 'creative', name: '图文宣传', description: '修图、写文案、做简报，宣传和行政常用', theme: 'rose', icon: 'palette', skills: ['image-processing', 'mail-polish', 'news-brief'] },
  ]
  let schedules: any[] = [
    {
      id: 's1', name: '整理日报', instructions: '把 D:\\日报 里的 Excel 文件按月份归档到对应的子文件夹，完成后告诉我整理了多少个文件。',
      kind: 'weekdays', hour: 8, minute: 30, weekday: 1, dayOfMonth: 1, at: null, enabled: true,
      workspace: null, permission: 'workspace', modelId: null, catchUp: true, rehearsal: false,
      nextRunAt: new Date(Date.now() + 9 * 3600000).toISOString(), lastRunAt: new Date(Date.now() - 60000).toISOString(),
      lastStatus: 'ok', lastSummary: '已整理 34 个文件', lastConversationId: null, runCount: 12,
    },
    {
      id: 's2', name: '生成质检周报', instructions: '汇总本周的质检数据，按车间做成 Excel 周报，保存到 D:\\报表，文件名带上日期。',
      kind: 'weekly', hour: 16, minute: 0, weekday: 5, dayOfMonth: 1, at: null, enabled: true,
      workspace: null, permission: 'workspace', modelId: null, catchUp: true, rehearsal: false,
      nextRunAt: new Date(Date.now() + 3 * 86400000).toISOString(), lastRunAt: new Date(Date.now() - 4 * 86400000).toISOString(),
      lastStatus: 'failed', lastSummary: '读取 9月.xls 失败：旧格式需要先另存为 .xlsx', lastConversationId: null, runCount: 3,
    },
    {
      id: 's3', name: '清理临时文件', instructions: '检查工作区里超过 30 天没有改动的临时文件，列出清单让我确认后再删除。',
      kind: 'monthly', hour: 9, minute: 0, weekday: 1, dayOfMonth: 1, at: null, enabled: false,
      workspace: null, permission: 'readonly', modelId: null, catchUp: false, rehearsal: true,
      nextRunAt: null, lastRunAt: null, lastStatus: '', lastSummary: '', lastConversationId: null, runCount: 0,
    },
  ]
  // 分享对话（share.*）：模拟服务端的分享表
  type MockShare = Record<string, any>
  const mockShares = new Map<string, MockShare>()
  const mockShareId = () => Array.from({ length: 22 }, () => 'abcdefghijkLMNOPQRS0123456789_-'[Math.floor(Math.random() * 31)]).join('')
  {
    const id = 'inboxDemoShare0000000001'
    mockShares.set(id, {
      id, title: 'AI 办公平台选型对比', owner: '杨晓伟', owner_department: '信息部', scope: 'invited', views: 3,
      role: 'reader', created_at: now(), updated_at: now(),
      settings: { allow_outside: false, outside_managers_only: true, member_admin: 'manager' }, members: [],
      expires_at: new Date(Date.now() + 7 * 86400_000).toISOString(),
      files: [{ id: 'a'.repeat(32), name: 'AI平台价格对比.xlsx', mime: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', size: 48_213 }],
      messages: [
        { role: 'user', content: '帮我比较几家 AI 办公平台，从价格和功能两方面', at: now() },
        { role: 'assistant', content: '## 对比结论\n\n| 平台 | 定位 | 价格 |\n|---|---|---|\n| 千问办公 | 生产力平台 | 98 元/人/月 |\n| WorkBuddy | 交付 | 198 元/人/月 |\n\n**选型建议**：先分清是「个人提效」还是「团队交付」。', at: now() },
      ],
      inbox: true,
    })
  }
  const mockDirectory = [
    { kind: 'person', key: 'flyknit\\li.na', display: '李娜', department: '质检部', account: 'FLYKNIT\\li.na' },
    { kind: 'person', key: 'flyknit\\tran.van.b', display: 'Trần Văn B', department: '质检部', account: 'FLYKNIT\\tran.van.b' },
    { kind: 'person', key: 'flyknit\\wang.qiang', display: '王强', department: '生产部', account: 'FLYKNIT\\wang.qiang' },
  ]
  const shareSummary = (x: MockShare) => ({
    id: x.id, title: x.title, owner: x.owner, owner_department: x.owner_department, scope: x.scope,
    message_count: x.messages.length, views: x.views, role: x.role, created_at: x.created_at, updated_at: x.updated_at,
    expires_at: x.expires_at ?? null, expired: !!x.expires_at && new Date(x.expires_at).getTime() < Date.now(),
  })
  // 真宿主回的是 JSON：这里也给副本，免得界面改到模拟数据本身、不触发刷新
  const shareOk = (data: unknown, id?: string) => ({ ok: true, data: data == null ? data : JSON.parse(JSON.stringify(data)), ...(id ? { link: `http://flyknit.local:8000/s/${id}` } : {}) })
  // AI 专用文件夹（trust.get / trust.set）
  const mockTrusted = new Set<string>()
  // 我的保护词（dlp.*）
  const mockMyTerms: { id: number; value: string; label: string; created_at: string }[] = [{ id: 1, value: '新配方A7', label: '配方', created_at: '2026-11-30T08:00:00Z' }]
  // 密码保管箱（vault.*）：模拟宿主同样不回密码
  const mockVault: { id: string; name: string; username: string; sites: string[]; apps: string[]; autoUse: boolean; createdAt: string; lastUsedAt: string | null }[] = [
    { id: 'a1b2c3d4e5f6', name: 'ERP 系统', username: 'nguyen.van.a', sites: ['erp.flyknit.local'], apps: ['erp'], autoUse: true, createdAt: '2026-12-01T08:00:00Z', lastUsedAt: null },
  ]
  // 迁移包（migration.*）
let mockRoamingMemory = false
let mockRoamingChats = true
const mockMigrationHistory: Record<string, unknown>[] = []
  // 开发预览用的假产出文件
  const mockOutputs = [
    { path: 'D:\\工作区\\日报\\营业部Q3需求沟通会.pptx', name: '营业部Q3需求沟通会.pptx', extension: 'pptx', size: 2_418_000, modifiedAt: now(), previewable: true, exists: true },
    { path: 'D:\\工作区\\日报\\九月产量汇总.xlsx', name: '九月产量汇总.xlsx', extension: 'xlsx', size: 184_000, modifiedAt: now(), previewable: true, exists: true },
    { path: 'D:\\工作区\\日报\\FlyknitBuddy_产品介绍页.html', name: 'FlyknitBuddy_产品介绍页.html', extension: 'html', size: 21_000, modifiedAt: now(), previewable: true, exists: true },
    { path: 'D:\\工作区\\日报\\说明.md', name: '说明.md', extension: 'md', size: 2_400, modifiedAt: now(), previewable: true, exists: true },
    { path: 'D:\\工作区\\日报\\产线巡检.webm', name: '产线巡检.webm', extension: 'webm', size: 606_000, modifiedAt: now(), previewable: true, exists: true },
  ]

  const mockChannelBindings: { id: number; channel: string; name: string; createdAt: string; lastUsed: string | null }[] = []
  const mockPhones: { id: number; name: string; appVersion: string; createdAt: string; lastSeen: string | null; connected: boolean }[] = []
  // 开发预览：输入里带「文档 / 发言稿 / 报告」就演示 AI 写了一篇文稿，在右侧文档画布里打开；带「改」就演示 AI 改了它
  function mockDocTrigger(conversationId: string, text: string) {
    if (!/文档|发言稿|报告|纪要|document/i.test(text)) return
    setTimeout(() => {
      const before = mockDocs.get(MOCK_DOC)
      mockDocs.set(MOCK_DOC, before && /改/.test(text) ? before.replace('## 一、开场', '## 一、开场白') : before ?? MOCK_DOC_TEXT)
      emit({ type: 'document.changed', conversationId, path: MOCK_DOC, name: 'CFT 会议发言稿.md', by: 'ai' })
    }, 1800)
  }

  const mockPreviews: Record<string, unknown> = {
    // 视频：真宿主给 https://media.flyknit.local/{令牌}，按 Range 分段从磁盘读。开发预览里这个地址取不到，会显示「用系统播放器打开」
    'D:\\工作区\\日报\\产线巡检.webm': { kind: 'video', url: 'https://media.flyknit.local/0123456789abcdef0123456789abcdef', mime: 'video/webm', notice: '592 KB' },
    'D:\\工作区\\日报\\FlyknitBuddy_产品介绍页.html': {
      kind: 'html',
      language: 'html',
      text: [
        '<!doctype html>',
        '<html lang="zh-CN">',
        '<head>',
        '  <meta charset="utf-8">',
        '  <!-- 产品介绍页：FlyknitBuddy -->',
        '  <style>',
        '    :root { --coral: #ff6b4a; --ink: #18181b; }',
        '    body { margin: 0; font-family: system-ui; color: var(--ink); }',
        '    .hero { padding: 48px 32px; background: linear-gradient(135deg, #eef2ff, #fff7ed); }',
        '    h1 { font-size: 30px; margin: 0 0 8px; }',
        '    .btn { display: inline-block; margin-top: 16px; padding: 10px 20px; border-radius: 8px; background: var(--coral); color: #fff; text-decoration: none; }',
        '    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: 12px; padding: 24px 32px; }',
        '    .card { padding: 16px; border: 1px solid #e4e4e7; border-radius: 10px; }',
        '  </style>',
        '</head>',
        '<body>',
        '  <section class="hero">',
        '    <h1>FlyknitBuddy</h1>',
        '    <p>工厂里的智能办公助手：报表、翻译、文件整理，一句话交给它。</p>',
        '    <a class="btn" href="https://example.com" target="_blank">了解更多</a>',
        '  </section>',
        '  <div class="grid">',
        '    <div class="card"><b>办事模式</b><p>自动操作电脑完成任务</p></div>',
        '    <div class="card"><b>多语言</b><p>中文 / 越南语 / 英文</p></div>',
        '    <div class="card" id="n"><b>今日处理</b><p>…</p></div>',
        '  </div>',
        '  <script>',
        '    // 脚本能运行',
        '    const done = 6 * 7',
        '    document.querySelector("#n p").textContent = `脚本已运行：${done} 个任务`',
        '  </script>',
        '</body>',
        '</html>',
      ].join('\n'),
    },
    'D:\\工作区\\日报\\营业部Q3需求沟通会.pptx': {
      kind: 'slides',
      aspect: 16 / 9,
      sections: [
        mockSlide(1, '营业部 Q3 需求沟通会', ['时间：9 月 30 日 15:25', '地点：三楼会议室', '参会：营业部、IT、生产计划'], true, '开场先感谢各部门配合。'),
        mockSlide(2, '本季度待解决的三件事', ['排班表翻译成越南语的时效', '质检数据周报自动化', '共享盘权限梳理']),
        mockSlide(3, '下一步', ['10 月 8 日前出方案', '10 月 20 日试点一条产线']),
      ],
    },
    'D:\\工作区\\日报\\九月产量汇总.xlsx': {
      kind: 'table',
      sections: [
        { title: '九月产量', rows: [['车间', '计划', '实际', '达成率'], ['一车间', '12000', '12480', '104%'], ['二车间', '9500', '9120', '96%'], ['三车间', '7800', '8010', '103%']] },
        { title: '异常明细', rows: [['日期', '车间', '原因'], ['09-12', '二车间', '设备检修半天']] },
      ],
    },
    'D:\\工作区\\日报\\说明.md': {
      kind: 'markdown',
      text:
        '# 九月产量汇总说明\n\n数据来自共享盘 `\\\\fs01\\报表\\九月`，按车间汇总。\n\n## 数据来源\n\n各车间每天 18:00 前上传日报。\n\n## 计算口径\n\n- 达成率 = 实际 / 计划\n\n### 异常处理\n\n- 二车间 09-12 设备检修，已在异常明细里标注\n\n## 下月计划\n\n继续按月整理，每周一出汇总。\n' +
        '\n'.repeat(1) + Array.from({ length: 30 }, (_, i) => `第 ${i + 1} 行补充说明。`).join('\n\n') + '\n\n## 附录\n\n联系人：生产部。\n',
    },
  }

  async function fakeCompaction(conversationId: string) {
    emit({ type: 'context.compacting', conversationId, phase: 'scanning', percent: 5, messages: 34 })
    for (let pct = 12; pct <= 95; pct += 7) {
      await sleep(260)
      emit({ type: 'context.compacting', conversationId, phase: 'summarizing', percent: pct, messages: 34 })
    }
    await sleep(300)
    emit({ type: 'context.compacting', conversationId, phase: 'done', percent: 100, messages: 34 })
  }

  const mockShortcuts = [{"id": "conversation.new", "group": "task", "binding": "Ctrl+N", "default": "Ctrl+N", "global": false, "fixed": false, "customized": false}, {"id": "conversation.prev", "group": "task", "binding": "Ctrl+[", "default": "Ctrl+[", "global": false, "fixed": false, "customized": false}, {"id": "conversation.next", "group": "task", "binding": "Ctrl+]", "default": "Ctrl+]", "global": false, "fixed": false, "customized": false}, {"id": "conversation.rename", "group": "task", "binding": "F2", "default": "F2", "global": false, "fixed": false, "customized": false}, {"id": "conversation.delete", "group": "task", "binding": "Ctrl+Delete", "default": "Ctrl+Delete", "global": false, "fixed": false, "customized": false}, {"id": "chat.send", "group": "chat", "binding": "Enter", "default": "Enter", "global": false, "fixed": true, "customized": false}, {"id": "chat.newline", "group": "chat", "binding": "Shift+Enter", "default": "Shift+Enter", "global": false, "fixed": true, "customized": false}, {"id": "chat.stop", "group": "chat", "binding": "Escape", "default": "Escape", "global": false, "fixed": false, "customized": false}, {"id": "chat.search", "group": "chat", "binding": "Ctrl+F", "default": "Ctrl+F", "global": false, "fixed": false, "customized": false}, {"id": "chat.regenerate", "group": "chat", "binding": "Ctrl+R", "default": "Ctrl+R", "global": false, "fixed": false, "customized": false}, {"id": "chat.focusInput", "group": "chat", "binding": "Ctrl+L", "default": "Ctrl+L", "global": false, "fixed": false, "customized": false}, {"id": "sidebar.toggle", "group": "view", "binding": "Ctrl+B", "default": "Ctrl+B", "global": false, "fixed": false, "customized": false}, {"id": "preview.toggle", "group": "view", "binding": "Ctrl+Shift+B", "default": "Ctrl+Shift+B", "global": false, "fixed": false, "customized": false}, {"id": "font.increase", "group": "view", "binding": "Ctrl+=", "default": "Ctrl+=", "global": false, "fixed": false, "customized": false}, {"id": "font.decrease", "group": "view", "binding": "Ctrl+-", "default": "Ctrl+-", "global": false, "fixed": false, "customized": false}, {"id": "font.reset", "group": "view", "binding": "Ctrl+0", "default": "Ctrl+0", "global": false, "fixed": false, "customized": false}, {"id": "search.open", "group": "panel", "binding": "Ctrl+K", "default": "Ctrl+K", "global": false, "fixed": false, "customized": false}, {"id": "settings.open", "group": "panel", "binding": "Ctrl+,", "default": "Ctrl+,", "global": false, "fixed": false, "customized": false}, {"id": "skills.open", "group": "panel", "binding": "Ctrl+Shift+S", "default": "Ctrl+Shift+S", "global": false, "fixed": false, "customized": false}, {"id": "memory.open", "group": "panel", "binding": "Ctrl+Shift+M", "default": "Ctrl+Shift+M", "global": false, "fixed": false, "customized": false}, {"id": "schedules.open", "group": "panel", "binding": "Ctrl+Shift+T", "default": "Ctrl+Shift+T", "global": false, "fixed": false, "customized": false}, {"id": "usage.open", "group": "panel", "binding": "Ctrl+Shift+U", "default": "Ctrl+Shift+U", "global": false, "fixed": false, "customized": false}, {"id": "panel.toggle", "group": "panel", "binding": "Ctrl+.", "default": "Ctrl+.", "global": false, "fixed": false, "customized": false}, {"id": "panel.activity", "group": "panel", "binding": "Ctrl+Shift+A", "default": "Ctrl+Shift+A", "global": false, "fixed": false, "customized": false}, {"id": "panel.overview", "group": "panel", "binding": "Ctrl+Shift+E", "default": "Ctrl+Shift+E", "global": false, "fixed": false, "customized": false}, {"id": "panel.changes", "group": "panel", "binding": "Ctrl+Shift+D", "default": "Ctrl+Shift+D", "global": false, "fixed": false, "customized": false}, {"id": "panel.browser", "group": "panel", "binding": "Ctrl+Shift+O", "default": "Ctrl+Shift+O", "global": false, "fixed": false, "customized": false}, {"id": "panel.files", "group": "panel", "binding": "Ctrl+Shift+F", "default": "Ctrl+Shift+F", "global": false, "fixed": false, "customized": false}, {"id": "panel.terminal", "group": "panel", "binding": "Ctrl+`", "default": "Ctrl+`", "global": false, "fixed": false, "customized": false}, {"id": "panel.sideChat", "group": "panel", "binding": "Ctrl+;", "default": "Ctrl+;", "global": false, "fixed": false, "customized": false}, {"id": "panel.expand", "group": "panel", "binding": "Ctrl+Shift+\\", "default": "Ctrl+Shift+\\", "global": false, "fixed": false, "customized": false}, {"id": "files.goto", "group": "panel", "binding": "Ctrl+P", "default": "Ctrl+P", "global": false, "fixed": false, "customized": false}, {"id": "window.fullscreen", "group": "window", "binding": "F11", "default": "F11", "global": false, "fixed": false, "customized": false}, {"id": "window.toggle", "group": "window", "binding": "Ctrl+Alt+Space", "default": "Ctrl+Alt+Space", "global": true, "fixed": false, "customized": false}, {"id": "selection.translate", "group": "window", "binding": "Ctrl+Alt+T", "default": "Ctrl+Alt+T", "global": true, "fixed": false, "customized": false}, {"id": "screenshot.ask", "group": "window", "binding": "Ctrl+Alt+S", "default": "Ctrl+Alt+S", "global": true, "fixed": false, "customized": false}, {"id": "meeting.toggle", "group": "window", "binding": "Ctrl+Alt+R", "default": "Ctrl+Alt+R", "global": true, "fixed": false, "customized": false}, {"id": "voice.toggle", "group": "window", "binding": "Ctrl+Alt+V", "default": "Ctrl+Alt+V", "global": true, "fixed": false, "customized": false}]

  const approvals: { id: string; tool: string; shell: string; prefix: string; scope: string; display: string; approvedAt: string; lastUsedAt: string; uses: number }[] = [
    { id: 'r1', tool: 'run_shell', shell: 'powershell', prefix: 'npm run', scope: 'D:\\工作区\\日报', display: 'npm run *', approvedAt: now(), lastUsedAt: now(), uses: 6 },
    { id: 'r2', tool: 'run_shell', shell: '*', prefix: 'git status', scope: '*', display: 'git status *', approvedAt: now(), lastUsedAt: now(), uses: 23 },
  ]

  const seed = (title: string, mode: Mode, daysAgo: number, pinned = false, workspace?: string) => {
    const c = makeConversation(mode)
    if (workspace !== undefined) c.workspace = workspace
    c.title = title
    c.pinned = pinned
    c.messageCount = 2
    c.updatedAt = new Date(Date.now() - daysAgo * 86400000).toISOString()
    conversations.set(c.id, c)
    messages.set(c.id, [
      { id: uid(), role: 'user', content: title, createdAt: c.updatedAt },
      { id: uid(), role: 'assistant', content: '这是一段历史对话的示例内容。测试 PR 已开好：https://github.com/skyteam168/flyknit-agent/pull/100 ，上一个是 https://github.com/skyteam168/flyknit-agent/pull/99 ，问题记在 https://github.com/skyteam168/flyknit-agent/issues/7 。', createdAt: c.updatedAt },
    ])
    return c.id
  }

  function makeConversation(mode: Mode): Conversation {
    return {
      id: uid(),
      title: '',
      titleSource: 'auto',
      mode,
      pinned: false,
      translateFrom: 'auto',
      translateTo: 'vi',
      createdAt: now(),
      updatedAt: now(),
      deletedAt: null,
      messageCount: 0,
      modelId: null,
      workspace: defaultWorkspace,
      permission: 'workspace',
    }
  }

  seed('车间排班表翻译成越南语', 'translate', 0, true)
  const dailyId = seed('整理 D 盘的日报文件', 'agent', 0)
  const qcId = seed('质检数据周报', 'agent', 1, false, 'D:\\')
  seed('Email gửi nhà cung cấp', 'chat', 3)
  seed('安装 ERP 客户端', 'agent', 12, false, 'C:\\Users\\demo\\Documents\\Flyknit')
  // 顶栏「本对话的文件」的演示数据：两个对话里有上传、截图和产出
  library.push(
    libItem('q1', '质检周报-第41周.zip', 'archive', 'output', 1, { conversationId: qcId, size: 2_380_000 }),
    libItem('q2', '质检周报-第41周.docx', 'document', 'output', 1, { conversationId: qcId }),
    libItem('q3', '不良率趋势.png', 'image', 'output', 1, { conversationId: qcId, thumbUrl: svg('#0e9a8e', '#3446c9', 400, 260, '不良率'), url: svg('#0e9a8e', '#3446c9', 1200, 780, '不良率趋势') }),
    libItem('q4', '各工序不良明细（按产线、班次、缺陷类型汇总）.xlsx', 'sheet', 'output', 1, { conversationId: qcId }),
    libItem('q5', 'analyze.py', 'code', 'output', 1, { conversationId: qcId, hidden: true }),
    libItem('q6', '九月质检记录.xlsx', 'sheet', 'upload', 1, { conversationId: qcId }),
    libItem('q7', '截图 2026-10-11 093012.png', 'image', 'paste', 1, { conversationId: qcId, thumbUrl: svg('#312e81', '#f0a43a', 400, 250, '截图'), url: svg('#312e81', '#f0a43a', 1280, 800, 'MES 截图') }),
    libItem('q8', '日报汇总.xlsx', 'sheet', 'output', 0, { conversationId: dailyId }),
  )

  // ---------- 专家派遣（docs/expert-delegation-contract.md 第 6 节） ----------
  // 主助手调用 ask_expert → expert.started → 若干 expert.step（含一次等待确认）→ expert.finished。
  // subtasks.list / subtasks.get 从这里取；另有几条历史记录，演示打开对话时的恢复
  const subtasks = new Map<string, SubtaskDto>()
  const mesExpert = { id: 'mes_analyst', name: 'MES生产分析专家', avatar: '🏭', version: 3 }

  // ---------- 团队任务（docs/team-mode.md 第 6 节）：计划卡 → 开工授权 → 成员按依赖并行 → 看板 → 报告 ----------
  async function teamTask(c: Conversation, list: UiMessage[], text: string) {
    const id = c.id
    const team = mockTeams.find((t) => t.id === c.teamId)!
    const runId = 'tr_' + uid().slice(0, 6)
    const callId = uid()
    const lead = `这件事要同时看生产、质量和排程，我按「${team.name}」的分工来做。下面是分工计划，你看一下。`
    await stream(id, lead)
    const items = [
      { expertId: 'mes_analyst', task: '查 10 月 A、B 车间工单进度和延期明细', done: '延期工单清单（单号、工序、延误小时）', dependsOn: [] as string[] },
      { expertId: 'quality', task: '查同期不良和返工，标出和延期工单重叠的', done: '返工单与延期单的重叠情况', dependsOn: [] as string[] },
      { expertId: 'plan', task: '结合前两位的结论，看排程变更的影响', done: '插单清单和对包装线产能的占用估算', dependsOn: ['mes_analyst', 'quality'] },
      { expertId: 'report', task: '把结论整理成 Excel 报告', done: 'Excel 三页：延期明细、返工、改进建议', dependsOn: ['plan'] },
    ].filter((i) => team.members.some((m) => m.expert_id === i.expertId && m.available !== false))
    const args = JSON.stringify({ goal: '找出 10 月 A 车间订单延期的主要原因', items: items.map((i) => ({ member: i.expertId, task: i.task, done: i.done, depends_on: i.dependsOn })) })
    list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: [{ id: callId, name: 'team_plan', arguments: args }], createdAt: now() })
    emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
    emit({ type: 'tool.started', conversationId: id, callId, name: 'team_plan', summary: '团队分工计划：找出 10 月 A 车间订单延期的主要原因', args, risk: 'auto' })
    const expertOf = (eid: string) => mockExperts.find((e) => e.id === eid)!
    // 计划卡
    const requestId = uid()
    const answer = await new Promise<string>((resolve) => {
      confirmWaiters.set(requestId, resolve)
      emit({
        type: 'team.plan', conversationId: id, requestId, callId, runId, round: 1, goal: '找出 10 月 A 车间订单延期的主要原因',
        items: items.map((i) => ({ ...i, name: expertOf(i.expertId).name, avatar: expertOf(i.expertId).avatar, readOnly: !!expertOf(i.expertId).readOnly })),
        skipped: team.members.filter((m) => m.available === false).map((m) => m.expert_id), estimateTokens: items.length * 130000, budgetTokens: 1000000,
      } as never)
    })
    emit({ type: 'team.planClosed', conversationId: id, requestId } as never)
    const { action, removed } = JSON.parse(answer) as { action: string; removed: string[]; text: string }
    const finishTool = (output: string) => {
      emit({ type: 'tool.finished', conversationId: id, callId, ok: true, output, decision: 'auto' })
      list.push({ id: uid(), role: 'tool', content: output, toolCallId: callId, createdAt: now() })
    }
    if (action !== 'start') {
      finishTool(action === 'revise' ? '员工要求修改计划' : '员工取消了这次团队任务')
      const reply = action === 'revise' ? '好的，我按你的意见改一下计划再给你看。（演示里到此为止）' : '好的，这次就不派成员了。'
      await stream(id, reply)
      list.push({ id: uid(), role: 'assistant', content: reply, createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed' })
      return
    }
    const plan = items.filter((i) => !removed.includes(i.expertId)).map((i) => ({ ...i, dependsOn: i.dependsOn.filter((d) => !removed.includes(d)) }))
    // 团队开工授权
    const grantLabels = ['MES · 查询工单', 'QMS · 查询返工单', 'APS · 查询排程变更']
    const grantChoice = await new Promise<string>((resolve) => {
      const grantId = uid()
      confirmWaiters.set(grantId, resolve)
      emit({
        type: 'tool.confirm', conversationId: id, requestId: grantId, callId,
        reason: '这次团队任务内这些操作直接执行，不再逐条问', rationale: '', rememberable: false, effect: 'write', ruleDisplay: '',
        bundle: grantLabels,
      } as never)
    })
    const granted = grantChoice !== 'reject'
    emit({ type: 'team.grant', conversationId: id, runId, labels: grantLabels, granted } as never)
    emit({ type: 'team.started', conversationId: id, runId, callId, round: 1, items: plan } as never)
    const status: Record<string, string> = Object.fromEntries(plan.map((i) => [i.expertId, i.dependsOn.length ? 'upstream' : 'waiting']))
    const member = (eid: string, st: string, note = '', subtaskId = '') => {
      status[eid] = st
      emit({ type: 'team.member', conversationId: id, runId, expertId: eid, status: st, note, subtaskId, callId: `${callId}#${eid}` } as never)
    }
    const boardItems: { expertId: string; name: string; kind: string; text: string; at: string }[] = []
    const board = (eid: string, kind: string, text2: string) => {
      const item = { expertId: eid, name: expertOf(eid).name, kind, text: text2, at: now() }
      boardItems.push(item)
      emit({ type: 'team.board', conversationId: id, runId, ...item } as never)
    }
    const steps: Record<string, string[][]> = {
      mes_analyst: [['mes.query_orders', '车间=A,B，月份=10'], ['mes.query_delay', '按工序统计']],
      quality: [['qms.query_rework', '月份=10'], ['qms.match', '和延期单比对']],
      plan: [['aps.query_changes', '月份=10'], ['analysis', '估算插单影响']],
      report: [['write_file', 'D:\\报表\\10月A车间延期分析.xlsx']],
    }
    const results: Record<string, string> = {
      mes_analyst: '延期 37 单，包装工序占 62%（平均晚 6.5 小时）',
      quality: '返工 11 单，其中 7 单和延期工单重叠，多为包装破损',
      plan: '15 日插入 2 张急单，占用包装线 9 小时产能',
      report: '已生成「10月A车间延期分析.xlsx」',
    }
    const t0 = Date.now()
    const doneAt: Record<string, number> = {}
    const runMember = async (eid: string) => {
      const subtaskId = stId()
      const mcall = `${callId}#${eid}`
      const e = expertOf(eid)
      const started = now()
      member(eid, 'running', '', subtaskId)
      let seq = 0
      emit({ type: 'expert.started', conversationId: id, callId: mcall, subtaskId, seq: ++seq, expert: { id: e.id, name: e.name, avatar: e.avatar, version: 1 }, task: plan.find((x) => x.expertId === eid)!.task, startedAt: started } as never)
      if (eid === 'quality') {
        await sleep(900)
        member(eid, 'retrying', 'QMS 查询超时，自动重试（1/1）', subtaskId)
        board(eid, 'progress', 'QMS 查询超时，调度器自动重试 1 次')
        await sleep(700)
        member(eid, 'running', '', subtaskId)
      }
      for (const [name, summary] of steps[eid] ?? []) {
        emit({ type: 'expert.step', conversationId: id, callId: mcall, subtaskId, seq: ++seq, kind: 'tool_started', name, summary } as never)
        await sleep(1100)
        if (eid === 'report' && name === 'write_file') {
          // 会改东西的成员：照常请员工确认（标明是哪位成员）
          const innerCall = uid()
          const req = uid()
          emit({ type: 'expert.step', conversationId: id, callId: mcall, subtaskId, seq: ++seq, kind: 'waiting_confirmation', name, summary } as never)
          await new Promise<string>((resolve) => {
            confirmWaiters.set(req, resolve)
            emit({
              type: 'tool.confirm', conversationId: id, requestId: req, callId: innerCall, reason: '会在 D:\\报表 新建一个文件', rationale: '把团队结论整理成 Excel 报告',
              rememberable: false, effect: 'write', ruleDisplay: '', actor: { kind: 'expert', id: e.id, name: e.name, avatar: e.avatar, subtaskId },
            } as never)
          })
        }
        emit({ type: 'expert.step', conversationId: id, callId: mcall, subtaskId, seq: ++seq, kind: 'tool_completed', name, summary, ok: true } as never)
      }
      const dto: SubtaskDto = {
        id: subtaskId, callId: mcall, conversationId: id, expert: { id: e.id, name: e.name, avatar: e.avatar, version: 1 }, task: plan.find((x) => x.expertId === eid)!.task,
        context: '', status: 'completed', summary: results[eid], findings: [{ id: 'F1', statement: results[eid], evidence: [], verification: 'supported', note: '' }],
        openQuestions: eid === 'plan' ? ['同期有没有备用封箱机？系统里没查到'] : [], nextSuggestions: [], artifacts: [], confidence: 0.8, toolCalls: [],
        tokens: { prompt: 98000, completion: 4200, estimated: false }, startedAt: started, finishedAt: now(), durationMs: 4000, errorCode: '', error: '', trace: null,
      }
      emit({ type: 'expert.finished', conversationId: id, callId: mcall, subtaskId, seq: ++seq, subtask: dto } as never)
      board(eid, 'finding', results[eid] + '（已核验）')
      if (eid === 'plan') board(eid, 'question', '同期有没有备用封箱机？系统里没查到')
      if (eid === 'report') board(eid, 'file', 'D:\\报表\\10月A车间延期分析.xlsx')
      doneAt[eid] = Math.round((Date.now() - t0) / 1000)
      member(eid, 'done', '达标', subtaskId)
    }
    // 按依赖调度：只读的同时开工，下游等上游
    const running = new Map<string, Promise<void>>()
    while (plan.some((i) => !['done', 'stopped'].includes(status[i.expertId]))) {
      for (const i of plan) {
        if (!['waiting', 'upstream'].includes(status[i.expertId]) || running.has(i.expertId)) continue
        if (!i.dependsOn.every((d) => status[d] === 'done')) continue
        if (i.dependsOn.length) board(i.expertId, 'read', `读取了 ${i.dependsOn.map((d) => expertOf(d).name).join('、')} 的结果`)
        running.set(i.expertId, runMember(i.expertId).finally(() => running.delete(i.expertId)))
      }
      if (!running.size) break
      await Promise.race(running.values())
    }
    emit({ type: 'team.round', conversationId: id, runId, results: plan.map((i) => ({ expertId: i.expertId, status: status[i.expertId], delivery: '达标', retries: i.expertId === 'quality' ? 1 : 0 })) } as never)
    finishTool('<团队执行结果>（演示）</团队执行结果>')
    // 队长用 team_report 交团队报告（界面画成报告卡），再用一两句话收尾
    const reportCall = uid()
    const reportArgs = JSON.stringify({
      title: '10 月 A 车间订单延期',
      conclusion: '延期主要卡在包装工序。15 日插入的 2 张急单占用了包装线 9 小时产能，叠加包装破损返工，造成 37 单延期中的 23 单。',
      checks: [
        { kind: 'consistent', text: 'MES 的延期单里有 7 张和质检的返工单重叠，两边单号对得上' },
        { kind: 'differs', text: 'MES 说包装平均晚 6.5 小时（每单），计划算的是占用 9 小时产能（总量），不矛盾' },
        { kind: 'met', text: '4 位成员都按完成标准交卷' },
      ],
      confirm: ['同期有没有备用封箱机？系统里没查到'],
      suggestions: ['插单后重算包装线产能', '包装破损单独设检验点', '急单优先排到 B 车间包装线'],
    })
    list.push({ id: uid(), role: 'assistant', content: '', toolCalls: [{ id: reportCall, name: 'team_report', arguments: reportArgs }], createdAt: now() })
    emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
    emit({ type: 'tool.started', conversationId: id, callId: reportCall, name: 'team_report', summary: '团队报告', args: reportArgs, risk: 'auto' })
    const reportOut = `团队报告已显示给员工（任务 ${runId}）。用一两句话收尾即可，不要再把报告全文写一遍。`
    emit({ type: 'tool.finished', conversationId: id, callId: reportCall, ok: true, output: reportOut, decision: 'auto' })
    list.push({ id: uid(), role: 'tool', content: reportOut, toolCallId: reportCall, toolName: 'team_report', createdAt: now() })
    const closing = '报告在上面。最该先处理的是插单后的包装线产能，备用封箱机的情况需要你确认一下。'
    await stream(id, closing)
    list.push({ id: uid(), role: 'assistant', content: closing, createdAt: now() })
    emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
    // 队长记一条团队经验（团队积累）
    const note = { id: 'tn_' + uid().slice(0, 6), team_id: team.id, text: '包装线产能要按插单后重算，不能用月初排程的数字', kind: 'pitfall' as const, source: 'leader' as const, author: '', created_at: now(), deletable: true }
    mockNotes[team.id] = [note, ...(mockNotes[team.id] ?? [])]
    board('report', 'progress', `队长记了一条团队经验：${note.text}`)
    // 一轮结束：宿主把存好的面板数据推给界面（关掉再打开、重启后照样能看）
    const record: TeamRunRecord = {
      runId, conversationId: id, teamId: team.id, teamName: team.name, goal: '找出 10 月 A 车间订单延期的主要原因',
      startedAt: now(), finishedAt: now(), finished: true, interrupted: false, autoStarted: false, rounds: 1, reassigned: false,
      tokens: 409000, rating: 0, feedback: '', notes: 1, budgetTokens: 1000000, grantLabels, granted,
      members: plan.map((i) => ({
        expertId: i.expertId, name: expertOf(i.expertId).name, status: status[i.expertId], note: '', callId: `${callId}#${i.expertId}`, subtaskId: '',
        task: i.task, done: i.done, dependsOn: i.dependsOn, delivery: '达标', retries: i.expertId === 'quality' ? 1 : 0, doneSeconds: doneAt[i.expertId] ?? null,
      })),
      board: boardItems,
    }
    mockTeamRuns[id] = record
    emit({ type: 'team.record', conversationId: id, record } as never)
    emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed' })
  }

  // ---------- 消息通知（docs/notices.md）：模拟服务端发布的通知。图片用画布现画的 PNG（真实环境走宿主代理） ----------
  const banner = (title: string, from: string, to: string) => {
    try {
      const c = document.createElement('canvas')
      c.width = 960
      c.height = 360
      const g = c.getContext('2d')!
      const grad = g.createLinearGradient(0, 0, 960, 360)
      grad.addColorStop(0, from)
      grad.addColorStop(1, to)
      g.fillStyle = grad
      g.fillRect(0, 0, 960, 360)
      g.fillStyle = '#fff'
      g.font = 'bold 52px sans-serif'
      g.fillText(title, 60, 200)
      return c.toDataURL('image/png')
    } catch {
      return ''
    }
  }
  const daysAgo = (d: number, h = 9) => {
    const t = new Date()
    t.setDate(t.getDate() - d)
    t.setHours(h, 30, 0, 0)
    return t.toISOString()
  }
  const mockNotices: Notice[] = [
    // 同事分享的对话（服务端按分享现算的通知，kind=share）
    {
      id: 'share-inboxDemoShare0000000001', kind: 'share', title: '杨晓伟 分享了对话「AI 办公平台选型对比」给你', important: false, read: false,
      summary: '2 条消息，请查看', action_label: '打开', action_url: '', published_at: daysAgo(0, 9), expire_at: null, body_html: '',
      share: { id: 'inboxDemoShare0000000001', owner: '杨晓伟', title: 'AI 办公平台选型对比', updated: false, messages: 2 },
    },
    {
      id: 'nt_sec', kind: 'security', title: '请勿把客户资料发到外部网盘', important: true, read: false,
      summary: '近期发现有同事把客户订单表上传到个人网盘，请立即删除并改用公司资料库。',
      action_label: '', action_url: '', published_at: daysAgo(0, 8), expire_at: null,
      body_html: '<p>近期发现有同事把<strong>客户订单表</strong>上传到个人网盘。请：</p><ol><li>立即删除外部网盘里的公司文件；</li><li>需要共享时用 FlyknitBuddy 的<mark>资料库</mark>；</li><li>不确定能不能发的，先问 IT。</li></ol><blockquote>违反《信息安全管理规定》第 7 条的，按制度处理。</blockquote>',
    },
    {
      id: 'nt_up', kind: 'upgrade', title: 'FlyknitBuddy 0.9 今晚 22:00 升级', important: false, read: false,
      summary: '升级约 10 分钟，期间办事任务会暂停，升级后自动恢复。',
      action_label: '查看更新说明', action_url: 'https://help.example.com/release-notes', published_at: daysAgo(1, 16), expire_at: null,
      body_html: '',
    },
    {
      id: 'nt_feat', kind: 'feature', title: '新功能：团队模式上线', important: false, read: false,
      summary: '几位专家组成团队一起干活：队长列计划、成员分头做、最后汇总成报告。',
      action_label: '', action_url: '', published_at: daysAgo(3, 10), expire_at: null, body_html: '',
    },
    {
      id: 'nt_mt', kind: 'maintenance', title: 'MES 周六 02:00–04:00 停机维护', important: false, read: true,
      summary: '维护期间 MES 连接器查不到数据，相关任务请避开这个时间。',
      action_label: '', action_url: '', published_at: daysAgo(5, 14), expire_at: null,
      body_html: '<p>维护期间 <b>MES 连接器</b>查不到数据。</p><table><thead><tr><th>系统</th><th>时间</th><th>影响</th></tr></thead><tbody><tr><td>MES</td><td>周六 02:00–04:00</td><td>查询、报工</td></tr><tr><td>QMS</td><td>不受影响</td><td>—</td></tr></tbody></table>',
    },
    {
      id: 'nt_tip', kind: 'tip', title: '小技巧：长按发送键可以选「先出方案」', important: false, read: true,
      summary: '复杂任务先看方案再执行，改起来更省事。',
      action_label: '', action_url: '', published_at: daysAgo(9, 11), expire_at: null,
      body_html: '<p>复杂任务先看方案再执行：长按发送键，选<strong>先出方案</strong>。</p>',
    },
  ]
  const fillNoticeBodies = () => {
    const up = mockNotices.find((n) => n.id === 'nt_up')!
    if (!up.body_html)
      up.body_html = `<p style="text-align: center"><img src="${banner('FlyknitBuddy 0.9', '#4f46e5', '#0ea5a4')}" alt="升级"></p><h2>这次升级有什么</h2><ul><li>团队模式：几位专家一起干活</li><li>消息中心：IT 的通知不再错过</li><li>右侧面板可以拖动调宽</li></ul><p>升级期间请<span style="color: #dc2626">不要关机</span>。有问题联系 IT（分机 7815）。</p>`
    const feat = mockNotices.find((n) => n.id === 'nt_feat')!
    if (!feat.body_html)
      feat.body_html = `<p>在左侧「团队」里选一个团队，告诉它要做的事：</p><figure><img src="${banner('团队模式', '#0ea5a4', '#22c55e')}" alt="团队模式"><figcaption>队长列计划 → 成员并行 → 交叉验证 → 团队报告</figcaption></figure><p>详细用法见 <a href="https://help.example.com/teams">帮助中心</a>。</p>`
  }
  const noticeUnread = () => mockNotices.filter((n) => !n.read).length
  setTimeout(() => emit({ type: 'notices.changed', unread: noticeUnread(), supported: true, popup: 'nt_sec' }), 1200)

  // ---------- 团队（docs/team-mode.md）：模拟服务端的范围和权限 ----------
  const teamStamp = () => new Date().toISOString()
  /** 本地存的团队面板数据（对话 ID → 最近一次）、团队经验（团队 ID → 列表） */
  const mockTeamRuns: Record<string, TeamRunRecord> = {}
  const mockNotes: Record<string, TeamNote[]> = {
    tm_d1: [
      { id: 'tn_1', team_id: 'tm_d1', text: 'MES 的延期按计划完工日算，不按客户交期算', kind: 'source', source: 'leader', author: '', created_at: teamStamp(), deletable: true },
      { id: 'tn_2', team_id: 'tm_d1', text: '查返工要先按批次号对齐，QMS 的工单号和 MES 不一样', kind: 'pitfall', source: 'employee', author: 'li.na', created_at: teamStamp(), deletable: false },
    ],
  }
  let mockTeams: Team[] = [
    {
      id: 'tm_it1', name: '月报小组', description: '每月 3 号前出上月经营报告', icon: 'chart', leader_note: '',
      members: [{ expert_id: 'mes_analyst', note: '' }, { expert_id: 'quality', note: '' }, { expert_id: 'report', note: '' }],
      model_id: null, disabled_tools: [], read_only: true, source: 'it', owner_name: 'IT', department: '', editable: false, runs: 41,
      leader_expert_id: '', leader_available: false, examples: ['出一份上个月的经营月报'],
      created_at: teamStamp(), updated_at: teamStamp(),
    },
    {
      id: 'tm_d1', name: '交付分析组', description: '查订单延期的原因，给出改进建议', icon: 'truck', leader_note: '结论先行，报告用表格。',
      members: [{ expert_id: 'mes_analyst', note: '只看 A、B 车间' }, { expert_id: 'quality', note: '' }, { expert_id: 'plan', note: '' }, { expert_id: 'report', note: '' }],
      model_id: null, disabled_tools: [], read_only: false, source: 'department', owner_name: 'nguyen.van.a', department: '质检部', editable: true, runs: 14,
      leader_expert_id: '', leader_available: false,
      examples: ['查一下 10 月 A 车间订单为什么延期这么多，给出主要原因和改进建议', '本周交期风险最高的 10 张订单卡在哪道工序'],
      created_at: teamStamp(), updated_at: teamStamp(),
    },
    {
      id: 'tm_d2', name: '客诉追溯组', description: '按客户投诉追到批次和发运', icon: 'search', leader_note: '',
      members: [{ expert_id: 'quality', note: '' }, { expert_id: 'erp_helper', note: '' }, { expert_id: 'ghost', note: '', available: false }],
      model_id: null, disabled_tools: ['shell'], read_only: false, source: 'department', owner_name: 'li.na', department: '质检部', editable: false, runs: 5,
      leader_expert_id: 'mes_analyst', leader_available: true, examples: [],
      created_at: teamStamp(), updated_at: teamStamp(),
    },
  ]
  function saveMockTeam(id: string, input: TeamInput): Team {
    const name = (input.name ?? '').trim()
    if (!name) throw new Error('给团队起个名字')
    if (input.members.length < 2 || input.members.length > 8) throw new Error('团队要 2～8 位专家')
    if (mockTeams.some((t) => t.name === name && t.id !== id && t.source === (input.share === 'personal' ? 'personal' : 'department')))
      throw new Error(`已经有叫「${name}」的团队了，换一个名字`)
    const base = mockTeams.find((t) => t.id === id)
    const team: Team = {
      id: id || 'tm_' + uid().slice(0, 8), name, description: input.description, icon: input.icon, leader_note: input.leader_note,
      members: input.members.map((m) => ({ expert_id: m.expert_id, note: m.note, available: true })), model_id: input.model_id,
      disabled_tools: input.disabled_tools, read_only: input.read_only, source: input.share === 'personal' ? 'personal' : 'department',
      owner_name: 'nguyen.van.a', department: input.share === 'personal' ? '' : '质检部', editable: true, runs: base?.runs ?? 0,
      leader_expert_id: input.leader_expert_id ?? '', leader_available: !!input.leader_expert_id, examples: input.examples ?? [],
      created_at: base?.created_at ?? teamStamp(), updated_at: teamStamp(),
    }
    if (team.leader_expert_id && team.members.some((m) => m.expert_id === team.leader_expert_id)) throw new Error('队长不能同时是成员')
    mockTeams = base ? mockTeams.map((t) => (t.id === id ? team : t)) : [...mockTeams, team]
    return team
  }
  const qcExpert = { id: 'quality', name: '质检数据分析', avatar: '🔬', version: 1 }
  const stId = () => 'st_' + Array.from({ length: 32 }, () => Math.floor(Math.random() * 16).toString(16)).join('')
  const step = (index: number, kind: string, name: string, summary: string, durationMs: number, extra: Record<string, unknown> = {}) => ({
    index, kind, name, summary, status: 'ok', startedAt: '', durationMs, promptTokens: 0, completionTokens: 0, ...extra,
  })
  /** 专家自己的执行记录 */
  const expertTrace = (id: string, durationMs: number, stopReason = 'Completed') =>
    JSON.stringify({
      id, startedAt: now(), durationMs, stopReason, steps: 6, modelCalls: 3, toolCalls: 3, errors: 0, promptTokens: 21840, completionTokens: 1460, slowest: 'mes.query_downtime',
      items: [
        step(1, 'model', 'Qwen3.5-397B', '决定先查 A 车间昨天的工单', 2100, { promptTokens: 5200, completionTokens: 180 }),
        step(2, 'tool', 'mes.query_orders', '车间=A，日期=10-11', 1240),
        step(3, 'tool', 'mes.query_downtime', '车间=A，日期=10-11', 2380),
        step(4, 'model', 'Qwen3.5-397B', '对比计划产量与停机记录', 3010, { promptTokens: 7900, completionTokens: 420 }),
        step(5, 'tool', 'write_file', 'D:\\报表\\A车间产量分析_10-11.xlsx', 310),
        step(6, 'model', 'Qwen3.5-397B', '交卷', 2600, { promptTokens: 8740, completionTokens: 860 }),
      ],
    })
  /** 主助手的执行记录：派遣是一步 subtask，detail 是子任务 ID */
  const mainTrace = (subtaskId: string, expertName: string, subtaskMs: number, status = 'ok') =>
    JSON.stringify({
      id: uid(), startedAt: now(), durationMs: subtaskMs + 5200, stopReason: 'Completed', steps: 3, modelCalls: 2, toolCalls: 1, errors: status === 'ok' ? 0 : 1,
      promptTokens: 6120, completionTokens: 540, slowest: 'ask_expert',
      items: [
        step(1, 'model', 'Qwen3.5-397B', '决定派给 MES 生产分析专家', 1900, { promptTokens: 2800, completionTokens: 120 }),
        step(2, 'subtask', expertName, '查昨天 A 车间产量下降的原因', subtaskMs, { detail: subtaskId, status }),
        step(3, 'model', 'Qwen3.5-397B', '整理专家的结论给出回答', 3300, { promptTokens: 3320, completionTokens: 420 }),
      ],
    })
  const mesFindings: SubtaskDto['findings'] = [
    {
      id: 'f1', statement: '昨天 A 车间实际产量 8,420 双，比计划 10,000 双少 15.8%。',
      evidence: [{ ref: 'call_q1', kind: 'tool', label: 'mes.query_orders：A 车间 10-11 工单汇总', check: 'ok' }],
      verification: 'supported', note: '',
    },
    {
      id: 'f2', statement: '3 号线飞织机 FK-07 停机 2 小时 40 分，是减产的主要原因（约 1,100 双）。',
      evidence: [
        { ref: 'call_q2', kind: 'tool', label: 'mes.query_downtime：FK-07 停机记录', check: 'ok' },
        { ref: 'call_q1', kind: 'tool', label: 'mes.query_orders：3 号线小时产量', check: 'ok' },
      ],
      verification: 'supported', note: '停机时段 14:05–16:45，与小时产量的缺口吻合。',
    },
    {
      id: 'f3', statement: '停机原因是纱线张力传感器故障，维修单 MR-2210 已关闭。',
      evidence: [{ ref: 'MES/维修单/MR-2210', kind: 'file', label: '维修单 MR-2210', check: 'ok' }],
      verification: 'source_verified', note: '维修单存在，但没有核对故障描述与停机记录是否对应。',
    },
    {
      id: 'f4', statement: '夜班换型多花了约 40 分钟，可能还少了 300 双左右。',
      evidence: [], verification: 'unverified', note: 'MES 里没有换型时长的记录，是根据班组长备注推测的。',
    },
  ]
  const mesResult = (o: { id: string; callId: string; conversationId: string; startedAt: string; durationMs: number }): SubtaskDto => ({
    ...o,
    expert: mesExpert,
    task: '查一下昨天（10-11）A 车间产量为什么比计划低，找出主要原因和影响的数量。',
    context: '员工原话：昨天 A 车间产量为什么下降？\n工作区：D:\\报表\n已知：A 车间 10-11 计划产量 10,000 双。',
    status: 'completed',
    summary: 'A 车间昨天少产 1,580 双，主要是 3 号线 FK-07 停机 2 小时 40 分（纱线张力传感器故障），夜班换型偏慢可能也有影响。',
    findings: mesFindings,
    openQuestions: ['夜班换型时长 MES 没有记录，要不要找班组长确认？'],
    nextSuggestions: ['让设备科检查同批次的张力传感器', '下周起在 MES 里记录换型开始和结束时间'],
    artifacts: [
      { path: 'D:\\报表\\A车间产量分析_10-11.xlsx', name: 'A车间产量分析_10-11.xlsx', exists: true },
      { path: 'D:\\报表\\停机明细_旧.csv', name: '停机明细_旧.csv', exists: false },
    ],
    confidence: 0.82,
    toolCalls: [
      { name: 'mes.query_orders', count: 2, failed: 0 },
      { name: 'mes.query_downtime', count: 1, failed: 0 },
      { name: 'write_file', count: 1, failed: 0 },
    ],
    tokens: { prompt: 21840, completion: 1460, estimated: false },
    finishedAt: new Date(Date.parse(o.startedAt) + o.durationMs).toISOString(),
    errorCode: '',
    error: '',
    trace: expertTrace(o.id, o.durationMs),
  })

  /** 历史对话里的派遣：消息里有 ask_expert 调用和结果，子任务记录在 subtasks 里 */
  function seedDelegation(title: string, daysAgo: number, calls: { dto: SubtaskDto | null; args: Record<string, unknown>; output: string }[], answer: string) {
    const convId = seed(title, 'agent', daysAgo)
    const at = conversations.get(convId)!.updatedAt
    const list: UiMessage[] = [{ id: uid(), role: 'user', content: title, createdAt: at }]
    const first = calls.find((x) => x.dto)?.dto
    for (const x of calls) {
      const callId = x.dto?.callId || uid()
      if (x.dto) {
        x.dto.callId = callId
        x.dto.conversationId = convId
        subtasks.set(x.dto.id, x.dto)
      }
      list.push({ id: uid(), role: 'assistant', content: '', toolCalls: [{ id: callId, name: 'ask_expert', arguments: JSON.stringify(x.args) }], createdAt: at })
      list.push({ id: uid(), role: 'tool', content: x.output, toolCallId: callId, toolName: 'ask_expert', createdAt: at })
    }
    list.push({
      id: uid(), role: 'assistant', content: answer, createdAt: at, modelName: 'Qwen3.5-397B', promptTokens: 6120, completionTokens: 540,
      trace: first ? mainTrace(first.id, first.expert.name, first.durationMs, first.status === 'completed' ? 'ok' : 'error') : null,
    })
    messages.set(convId, list)
    conversations.get(convId)!.messageCount = list.length
    return convId
  }

  // 恢复路径：打开这两个对话时卡片靠 subtasks.list 画出来
  {
    const startedAt = new Date(Date.now() - 86400000 - 3 * 60000).toISOString()
    seedDelegation(
      '昨天 A 车间产量为什么下降？',
      1,
      [{ dto: mesResult({ id: stId(), callId: '', conversationId: '', startedAt, durationMs: 148000 }), args: { expert: 'mes_analyst', task: '查一下昨天 A 车间产量为什么比计划低' }, output: '专家已完成：A 车间昨天少产 1,580 双，主要是 3 号线 FK-07 停机。' }],
      'MES 生产分析专家查过了：昨天 A 车间少产 **1,580 双**，主要原因是 3 号线 FK-07 停机 2 小时 40 分（纱线张力传感器故障）。详细结论和依据见上面的专家任务卡片。',
    )
    const t2 = new Date(Date.now() - 2 * 86400000).toISOString()
    const base = mesResult({ id: '', callId: '', conversationId: '', startedAt: t2, durationMs: 900000 })
    seedDelegation(
      '本周 3 号线停机排行',
      2,
      [
        {
          dto: {
            ...base, id: stId(), status: 'timed_out', task: '统计本周 3 号线各设备停机时长并排序', context: '',
            summary: '只查完了周一到周三的数据，超过 15 分钟的时限被停下。', findings: [mesFindings[1]], openQuestions: [], nextSuggestions: ['缩小时间范围后重新派遣'],
            artifacts: [], confidence: null, toolCalls: [{ name: 'mes.query_downtime', count: 5, failed: 2 }],
            tokens: { prompt: 88200, completion: 3900, estimated: true }, errorCode: 'timeout', error: '超过 15 分钟的时限，已自动停止', trace: expertTrace('t-timeout', 900000, 'Budget'),
          },
          args: { expert: 'mes_analyst', task: '统计本周 3 号线各设备停机时长并排序' },
          output: '专家超时：只查完了周一到周三的数据。',
        },
        {
          dto: {
            ...base, id: stId(), expert: qcExpert, status: 'failed', task: '查本周 3 号线停机期间的不良品数量', context: '',
            summary: '', findings: [], openQuestions: [], nextSuggestions: [], artifacts: [], confidence: null,
            toolCalls: [{ name: 'qms.query_defects', count: 2, failed: 2 }], tokens: { prompt: 4100, completion: 120, estimated: false },
            durationMs: 21000, errorCode: 'tool_unavailable', error: '质检系统（QMS）连接不上：连接超时', trace: null,
          },
          args: { expert: 'quality', task: '查本周 3 号线停机期间的不良品数量' },
          output: '专家执行失败：质检系统连接不上。',
        },
        { dto: null, args: { expert: 'plan', task: '按停机情况重排下周计划' }, output: '错误：这一轮已经派遣了 3 次专家，达到上限（delegation_limit）' },
      ],
      '停机排行只拿到了周一到周三的数据（专家超时），质检那边的系统也连不上。目前能确定的是 FK-07 停机最久。要不要缩小范围再查一次？',
    )
  }

  /** 演示一次完整的派遣：输入里带「专家」「派遣」「产量」时走这里 */
  async function delegate(c: Conversation, list: UiMessage[], text: string) {
    const id = c.id
    const lead = '这个问题交给 MES 生产分析专家来查，我把你的问题和已知信息一起给它。'
    await stream(id, lead)
    const callId = uid()
    const args = JSON.stringify({ expert: 'mes_analyst', task: '查一下昨天（10-11）A 车间产量为什么比计划低，找出主要原因和影响的数量。', context: `员工原话：${text}`, files: [] })
    list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: [{ id: callId, name: 'ask_expert', arguments: args }], createdAt: now() })
    emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
    emit({ type: 'tool.started', conversationId: id, callId, name: 'ask_expert', summary: 'MES生产分析专家', args, risk: 'auto' })
    // 派遣要先在服务端登记，这段时间卡片显示「正在派遣…」。?dispatch=毫秒 可以拉长
    await sleep(Number(new URLSearchParams(location.search).get('dispatch') ?? 1800))
    const subtaskId = stId()
    const startedAt = now()
    const t0 = Date.now()
    const running: SubtaskDto = { ...mesResult({ id: subtaskId, callId, conversationId: id, startedAt, durationMs: 0 }), status: 'running', summary: '', findings: [], openQuestions: [], nextSuggestions: [], artifacts: [], toolCalls: [], finishedAt: null, trace: null }
    subtasks.set(subtaskId, running)
    let seq = 0
    const base = { conversationId: id, callId, subtaskId }
    const stepEv = (kind: 'tool_started' | 'tool_completed' | 'waiting_confirmation' | 'thinking', name: string, summary: string, ok?: boolean) =>
      emit({ type: 'expert.step', ...base, seq: ++seq, kind, name, summary, ok })
    emit({ type: 'expert.started', ...base, seq: ++seq, expert: mesExpert, task: running.task, startedAt })
    // 派遣时的一次授权（docs/approval-p0.md 第 5 节）：专家可能要用的连接器工具开工前问一次
    if (c.permission !== 'full') {
      stepEv('waiting_confirmation', 'ask_expert', '派遣时一次授权')
      await new Promise<string>((resolve) => {
        const grantId = uid()
        confirmWaiters.set(grantId, resolve)
        emit({
          type: 'tool.confirm', conversationId: id, requestId: grantId, callId,
          reason: '这次派遣内这些操作直接执行，不再逐条问', rationale: '', rememberable: false, effect: 'write', ruleDisplay: '',
          actor: { kind: 'expert', id: mesExpert.id, name: mesExpert.name, avatar: mesExpert.avatar, subtaskId },
          bundle: ['MES · 查询工单', 'MES · 查询停机记录', 'ERP · 查询库存'],
        })
      })
    }
    const finish = (dto: SubtaskDto) => {
      subtasks.set(subtaskId, dto)
      emit({ type: 'expert.finished', ...base, seq: ++seq, subtask: { ...dto, trace: null } })
    }
    const cancelled = () => {
      if (!stopped.has(id)) return false
      finish({ ...running, status: 'cancelled', durationMs: Date.now() - t0, finishedAt: now(), summary: '员工停止了任务', errorCode: 'user', error: '' })
      emit({ type: 'tool.finished', conversationId: id, callId, ok: false, output: '专家任务已取消', decision: 'auto' })
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Cancelled' })
      return true
    }
    stepEv('thinking', '', '')
    await sleep(1200)
    if (cancelled()) return
    stepEv('tool_started', 'mes.query_orders', '车间=A，日期=10-11')
    await sleep(1500)
    stepEv('tool_completed', 'mes.query_orders', '42 张工单', true)
    const staleSeq = seq
    stepEv('tool_started', 'mes.query_downtime', '车间=A，日期=10-11')
    await sleep(1200)
    if (cancelled()) return
    stepEv('tool_completed', 'mes.query_downtime', '3 条停机记录', true)
    // 故意重发一条旧事件：界面要按 seq 丢掉它，卡片不能倒退回「正在调用 mes.query_orders」
    emit({ type: 'expert.step', ...base, seq: staleSeq, kind: 'tool_started', name: 'mes.query_orders', summary: '（重发的旧事件）' })
    await sleep(700)
    // 专家要写文件：走和主助手一样的确认，但带上 actor
    const innerCall = uid()
    const requestId = uid()
    const file = 'D:\\报表\\A车间产量分析_10-11.xlsx'
    stepEv('waiting_confirmation', 'write_file', file)
    const choice = c.permission === 'full'
      ? 'allowOnce'
      : await new Promise<string>((resolve) => {
          confirmWaiters.set(requestId, resolve)
          emit({
            type: 'tool.confirm', conversationId: id, requestId, callId: innerCall,
            reason: '会在 D:\\报表 新建一个文件', rationale: '把分析结果保存成 Excel，方便发给车间主任。',
            rememberable: false, effect: 'write', ruleDisplay: '',
            actor: { kind: 'expert', id: mesExpert.id, name: mesExpert.name, avatar: mesExpert.avatar, subtaskId },
          })
        })
    if (cancelled()) return
    const wrote = choice !== 'reject'
    stepEv('tool_completed', 'write_file', wrote ? file : '员工拒绝了这个操作', wrote)
    await sleep(500)
    stepEv('thinking', '', '')
    await sleep(1400)
    if (cancelled()) return
    const result = mesResult({ id: subtaskId, callId, conversationId: id, startedAt, durationMs: Date.now() - t0 })
    if (!wrote) {
      result.status = 'partial'
      result.artifacts = []
      result.summary += '（员工没有同意保存 Excel，结果只在这里。）'
    }
    finish(result)
    // 再故意晚到一条非终态事件（seq 更大）：已经结束的卡片不能被它改回「进行中」
    stepEv('thinking', '', '（结束后晚到的事件）')
    const output = `专家已完成：${result.summary}`
    emit({ type: 'tool.finished', conversationId: id, callId, ok: true, output, decision: 'auto' })
    list.push({ id: uid(), role: 'tool', content: output, toolCallId: callId, toolName: 'ask_expert', createdAt: now() })
    const answer = '专家查完了：昨天 A 车间少产 **1,580 双**，主要原因是 3 号线 FK-07 停机 2 小时 40 分（纱线张力传感器故障）。夜班换型偏慢可能也有影响，但 MES 里没有记录，需要找班组长确认。'
    await stream(id, answer)
    const assistant: UiMessage = { id: uid(), role: 'assistant', content: answer, createdAt: now(), modelName: 'Qwen3.5-397B', promptTokens: 6120, completionTokens: 540 }
    const trace = mainTrace(subtaskId, mesExpert.name, result.durationMs)
    list.push({ ...assistant, trace })
    emit({ type: 'chat.message', conversationId: id, message: assistant })
    emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed', modelName: 'Qwen3.5-397B' })
    emit({ type: 'chat.trace', conversationId: id, messageId: assistant.id, trace })
    c.messageCount = list.length
    c.updatedAt = now()
    if (!c.title) {
      c.title = text.slice(0, 14)
      emit({ type: 'conversation.updated', conversation: { ...c } })
    }
  }

  async function stream(conversationId: string, text: string) {
    for (const piece of text.match(/.{1,6}/gsu) ?? []) {
      if (stopped.has(conversationId)) return
      emit({ type: 'chat.delta', conversationId, text: piece })
      await sleep(18)
    }
  }

  async function reply(c: Conversation, text: string, attachments: AttachmentRef[], messageId?: string, addUser = true) {
    const id = c.id
    stopped.delete(id)
    const list = messages.get(id)!
    if (addUser) list.push({ id: messageId ?? uid(), role: 'user', content: text, attachments, createdAt: now() })
    // 开发预览：带邮箱 / 18 位证件号时，模拟服务端「已脱敏」的提示（真实的数在服务端算）
    const emails = text.match(/[\w.+-]+@[\w-]+\.[\w.]+/g)?.length ?? 0
    const ids = text.match(/\b\d{17}[\dXx]\b/g)?.length ?? 0
    if (emails || ids) emit({ type: 'privacy.masked', conversationId: id, counts: { ...(emails ? { email: emails } : {}), ...(ids ? { id_card: ids } : {}) } })

    if (c.teamId) {
      await teamTask(c, list, text)
      return
    }
    // 开发预览：语音对话默认是对话模式，员工要动手做事时 AI 只回记号，界面转办事重答（docs/voice-chat.md）
    if (c.mode === 'chat' && /帮我|整理|打开|新建/.test(text)) {
      await stream(id, '[[TASK]]')
      const msg: UiMessage = { id: uid(), role: 'assistant', content: '[[TASK]]', createdAt: now(), modelName: 'Qwen3.5-397B' }
      list.push(msg)
      emit({ type: 'chat.message', conversationId: id, message: msg })
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed', modelName: 'Qwen3.5-397B' })
      return
    }
    let finalText: string
    if (/网页|浏览器|browser/i.test(text)) {
      // 开发预览：AI 浏览器在操作内部网页，右侧出现「浏览器」标签
      emit({ type: 'browser.state', active: true, url: 'http://erp.company.local/report/daily', title: '生产日报 - ERP', action: '打开了网页' })
      await sleep(400)
      emit({ type: 'browser.state', active: true, url: 'http://erp.company.local/report/daily', title: '生产日报 - ERP', action: '在 [3] 填写' })
    }
    if (/调试|终端|debug|terminal/i.test(text)) {
      // 开发预览：AI 在后台启动开发服务器调试，右侧出现「终端」标签，输出一段段推过来
      const runId = `t${uid().slice(0, 4)}`
      const base = { id: runId, conversationId: id, command: 'npm run dev', shell: 'powershell', cwd: 'D:\\项目\\报表系统', background: true, startedAt: now(), running: true, stopped: false, pty: true }
      terminalRuns.set(id, [...(terminalRuns.get(id) ?? []), base])
      emit({ type: 'terminal.started', run: base })
      for (const line of ['> report@1.0.0 dev', '> vite', '', '  VITE v5.4.0  ready in 412 ms', '  ➜  Local:   http://localhost:5173/', '[vite] page reload src/App.vue']) {
        await sleep(200)
        emit({ type: 'terminal.output', conversationId: id, runId, text: line + '\n' })
        emit({ type: 'pty.runOutput', conversationId: id, runId, data: (line.includes('VITE') ? '\x1b[32m' + line + '\x1b[0m' : line.includes('Local') ? line.replace('http', '\x1b[36mhttp') + '\x1b[0m' : line) + '\r\n' })
      }
      const once = { ...base, id: `${runId}b`, command: 'npm test', background: false, startedAt: now() }
      emit({ type: 'terminal.started', run: once })
      emit({ type: 'terminal.output', conversationId: id, runId: once.id, text: ' ✓ src/report.test.ts (6 tests) 18ms\n Test Files  1 passed (1)\n' })
      emit({ type: 'terminal.ended', run: { ...once, running: false, exitCode: 0, endedAt: now() } })
    }
    if (/改代码|修.*bug|fix bug|编码/i.test(text)) {
      // 开发预览：AI 读代码、改代码（编码模式里能看到文件被打开、改动对比、底部 Trace）
      const steps: [string, string, string, string?][] = [
        ['read_file', '读取 src\\report.py', mockCode.get('src\\report.py') ?? ''],
        ['grep', '搜索 parse_date', 'src\\report.py:4: def parse_date(text):\nsrc\\report.py:12:     day = parse_date(row["日期"])'],
        ['edit_file', '修改 src\\report.py', '已修改 src\\report.py：替换 1 处', 'src\\report.py'],
        ['run_shell', 'python -m pytest tests', '3 passed in 0.21s'],
      ]
      const lead = '我先看一下报表脚本里日期是怎么解析的。'
      await stream(id, lead)
      for (const [name, summary, output, changed] of steps) {
        const callId = uid()
        const args = JSON.stringify(
          changed
            ? { path: 'D:\\工作区\\' + changed, old_text: "def parse_date(text):\n    return datetime.strptime(text, '%Y/%m/%d')", new_text: "def parse_date(text):\n    # 2026/10/3 和 2026-10-03 两种写法都认\n    return datetime.strptime(text.replace('/', '-'), '%Y-%m-%d')" }
            : { path: '' },
        )
        list.push({ id: uid(), role: 'assistant', content: '', toolCalls: [{ id: callId, name, arguments: args }], createdAt: now() })
        emit({ type: 'tool.started', conversationId: id, callId, name, summary, args, risk: 'auto' })
        await sleep(500)
        if (changed) {
          mockCode.set(changed, (mockCode.get(changed) ?? '').replace("    return datetime.strptime(text, '%Y/%m/%d')", "    # 2026/10/3 和 2026-10-03 两种写法都认\n    return datetime.strptime(text.replace('/', '-'), '%Y-%m-%d')"))
        }
        emit({ type: 'tool.finished', conversationId: id, callId, ok: true, output, decision: 'auto' })
        if (changed) emit({ type: 'code.changed', conversationId: id, paths: ['D:\\工作区\\' + changed], tool: name })
        if (changed) emit({ type: 'code.treeChanged', conversationId: id, tool: name })
      }
      finalText = '改好了：`parse_date` 现在同时认 `2026/10/3` 和 `2026-10-03` 两种写法，3 个测试都通过。改动在编辑器里能看到对比。'
      await stream(id, '\n\n' + finalText)
    } else if (/给建议|suggest/i.test(text)) {
      // 开发预览：AI 做事时顺带发现了范围外的问题，给一张「建议新任务」卡片
      const callId = uid()
      const args = JSON.stringify({
        title: '修正 10 月报表里同样的日期格式错误',
        reason: '整理 9 月日报时发现 10 月的几张表也用了 2026/10/3 这种格式，汇总时会排错顺序。',
        prompt: '把 D:\\日报\\2026-10 下所有 xlsx 里「日期」列统一改成 yyyy-MM-dd 格式，改之前先列出要改的文件让我确认。',
      })
      const lead = '9 月的日报整理好了。顺带发现 10 月的表有同样的问题，我先不动它，给你一个建议。'
      await stream(id, lead)
      list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: [{ id: callId, name: 'suggest_task', arguments: args }], createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({ type: 'tool.started', conversationId: id, callId, name: 'suggest_task', summary: '建议新任务：修正 10 月报表里同样的日期格式错误', args, risk: 'auto' })
      await sleep(200)
      emit({ type: 'tool.finished', conversationId: id, callId, ok: true, output: '已经作为「建议新任务」卡片展示给员工', decision: 'auto' })
      finalText = '9 月的 34 个日报已按月份整理完。10 月那几张表的日期格式问题，可以点上面的卡片另开一个任务处理。'
      await stream(id, '\n\n' + finalText)
    } else if (/卡片|演示|cards/i.test(text)) {
      await sleep(300)
      finalText = [
        '这是今天的考勤分析，主要结果如下。',
        '',
        "修复完成后，重点看这 3 个测试结果：",
        '',
        '```ui',
        JSON.stringify({"kind": "checklist", "items": [{"title": "G1：早班", "detail": "2026-10-13 13:44，标准上班时间 07:30，打卡缺失且 `qq=3`。预期进入缺勤名单。", "status": "ok"}, {"title": "G2：夜班", "detail": "同一天 13:44，标准上班时间 19:35。预期不算缺勤，显示尚未到岗。", "status": "ok"}, {"title": "完整报告", "detail": "三个输出文件全部成功生成，报告表格的表头与每一行列数相同。", "status": "warn"}]}),
        '```',
        '',
        "必须修复的 4 个问题：",
        '',
        '```ui',
        JSON.stringify({"kind": "callouts", "items": [{"title": "修复时区错误", "detail": "`start_dt` 不带时区，而 `now_dt` 用了 `Asia/Ho_Chi_Minh`，直接比较会触发 `TypeError`。", "level": "fail"}, {"title": "修复报告生成失败", "detail": "`summary['subdepartment_count']` 没有定义，生成 Markdown 报告时触发 `KeyError`。", "level": "fail"}, {"title": "修复 Markdown 表格列数", "detail": "部门汇总表表头 9 列，数据行却输出 11 列。", "level": "warn"}, {"title": "加强缺勤判定保护", "detail": "不能仅因为 `ontime` 为空就认定缺勤，防止夜班尚未开始就被误报。", "level": "tip"}]}),
        '```',
        '',
        "整个处理流程：",
        '',
        '```ui',
        JSON.stringify({"kind": "steps", "items": [{"title": "接收考勤日期", "detail": "例如 2026-10-13；大部门和在职状态保持固定", "icon": "calendar"}, {"title": "调用内部考勤接口", "detail": "POST 请求获取员工、部门、班次、打卡时间和国别", "icon": "database", "status": "ok"}, {"title": "班次识别与考勤分析", "detail": "识别早班、夜班、休息、孕妇班、哺乳班", "icon": "workflow", "status": "running"}, {"title": "按部门统计", "detail": "大部门 → 小部门 → 班次 → 员工明细", "icon": "chart"}, {"title": "输出分析报告", "detail": "部门汇总、打卡异常名单、CSV 明细、JSON 数据", "icon": "table"}]}),
        '```',
        '',
        "今天的关键数字：",
        '',
        '```ui',
        JSON.stringify({"kind": "stats", "items": [{"title": "应到人数", "value": "1,286", "unit": "人", "icon": "users"}, {"title": "全勤率", "value": "96.4", "unit": "%", "delta": "+1.2%", "trend": "up", "good": "up"}, {"title": "缺勤", "value": "46", "unit": "人", "delta": "+8", "trend": "up", "good": "down", "detail": "夜班未计入"}]}),
        '```',
        '',
        "各车间完成率：",
        '',
        '```ui',
        JSON.stringify({"kind": "progress", "items": [{"title": "6# 区域", "value": 92, "detail": "34 台，异常 4 台"}, {"title": "7# 区域", "value": 78, "status": "warn"}, {"title": "8# 区域", "value": 55, "status": "fail"}]}),
        '```',
        '',
        "两种统计口径：",
        '',
        '```ui',
        JSON.stringify({"kind": "compare", "items": [{"title": "按打卡记录", "detail": "有任意一次打卡就算出勤", "pros": ["实现简单", "数据齐全"], "cons": ["漏打卡会被算缺勤"], "tags": ["当前做法"]}, {"title": "按排班 + 打卡", "detail": "结合班次的标准上班时间判断", "pros": ["夜班不会误报", "更贴近实际"], "cons": ["需要排班数据"], "recommended": true}]}),
        '```',
        '',
        "今天的异常记录：",
        '',
        '```ui',
        JSON.stringify({"kind": "timeline", "items": [{"value": "07:30", "title": "早班开始", "detail": "应到 812 人"}, {"value": "07:45", "title": "12 人未打卡", "level": "warn"}, {"value": "13:44", "title": "生成缺勤名单", "level": "ok"}]}),
        '```',
        '',
        "接口参数：",
        '',
        '```ui',
        JSON.stringify({"kind": "facts", "items": [{"title": "接口", "value": "`POST /api/attendance/daily`"}, {"title": "时区", "value": "Asia/Ho_Chi_Minh"}, {"title": "输出", "value": "Markdown、CSV、JSON"}]}),
        '```',
        '',
        "接下来你想：",
        '',
        '```ui',
        JSON.stringify({"kind": "actions", "items": [{"title": "按新口径重算", "prompt": "按「排班 + 打卡」的口径重新计算今天的全勤率", "icon": "calculator"}, {"title": "只看缺勤名单", "prompt": "把今天的缺勤名单按部门列出来"}, {"title": "导出 Excel", "prompt": "把今天的考勤分析导出成 Excel", "icon": "file"}]}),
        '```',
        '',
      ].join('\n')
      await stream(id, finalText)
      const msg: UiMessage = { id: uid(), role: 'assistant', content: finalText, createdAt: now(), modelName: 'Qwen3.5-397B' }
      list.push(msg)
      emit({ type: 'chat.message', conversationId: id, message: msg })
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed', modelName: 'Qwen3.5-397B' })
      return
    }
    if (/给建议|suggest/i.test(text)) {
      // 上面已经回答过了
    } else if (/图表|chart|趋势|占比/i.test(text)) {
      await sleep(400)
      finalText = [
        '九月三个车间的产量对比如下：',
        '',
        '```chart',
        JSON.stringify({
          type: 'bar',
          title: '九月各车间产量（件）',
          categories: ['一车间', '二车间', '三车间'],
          series: [
            { name: '计划', data: [12000, 9500, 7800] },
            { name: '实际', data: [12480, 9120, 8010] },
          ],
        }),
        '```',
        '',
        '三个车间的产量占比：',
        '',
        '```chart',
        JSON.stringify({
          type: 'donut',
          title: '产量占比',
          categories: ['一车间', '二车间', '三车间'],
          series: [{ data: [12480, 9120, 8010] }],
        }),
        '```',
        '',
        '近七天的趋势：',
        '',
        '```chart',
        JSON.stringify({
          type: 'line',
          categories: ['9-24', '9-25', '9-26', '9-27', '9-28', '9-29', '9-30'],
          series: [{ name: '日产量', data: [980, 1020, 960, 1110, 1075, 1130, 1180] }],
          yLabel: '件',
        }),
        '```',
        '',
        '整个汇总流程是这样走的：',
        '',
        '```mermaid',
        'flowchart TD',
        '  A[共享盘日报] --> B{格式对吗}',
        '  B -- 对 --> C[提取产量]',
        '  B -- 不对 --> D[标记异常]',
        '  C --> E[按车间汇总]',
        '  D --> E',
        '  E --> F[(生成 Excel)]',
        '```',
        '',
        '涉及的几台机器：',
        '',
        '```dot',
        'digraph G { rankdir=LR; node [shape=box, style=rounded];',
        '  "本机" -> "fs01 共享盘" [label="读日报"];',
        '  "本机" -> "Flyknit 服务端" [label="模型调用"];',
        '  "Flyknit 服务端" -> "Qwen3.5-397B"; }',
        '```',
      ].join('\n')
      await stream(id, finalText)
      const msg: UiMessage = {
        id: uid(), role: 'assistant', content: finalText, createdAt: now(),
        modelName: 'Qwen3.5-397B', promptTokens: 1840, completionTokens: 620,
      }
      list.push(msg)
      emit({ type: 'chat.message', conversationId: id, message: msg })
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed', modelName: 'Qwen3.5-397B' })
      return
    }
    if (c.mode === 'translate') {
      await sleep(300)
      finalText =
        c.translateTo === 'zh-CN'
          ? '请各班组长在周五前提交下周的排班表。'
          : 'Đề nghị các tổ trưởng nộp bảng phân ca tuần sau trước thứ Sáu.'
      await stream(id, finalText)
    } else if (c.mode === 'agent' && /专家|派遣|产量|expert|chuyên gia/i.test(text)) {
      // 模拟一次专家派遣：派遣中 → 专家逐步执行（中间要员工确认）→ 交卷
      await delegate(c, list, text)
      return
    } else if (c.mode === 'agent' && /合并确认|batch/i.test(text)) {
      // 模拟同一步里三个要确认的操作合成一张卡（docs/approval-p0.md 第 7 节）
      const lead = '我把三个月的报表移到归档目录，再删掉临时文件夹。'
      await stream(id, lead)
      const calls = [
        { id: uid(), name: 'run_shell', summary: 'python D:\\工作区\\整理报表.py', reason: '这个命令的影响事先看不出来，需要确认', effect: 'unknown', mustTick: false },
        { id: uid(), name: 'mcp__tencent-docs__create_sheet', summary: 'title：归档清单，rows：36', reason: '腾讯文档 的操作会在对方系统里生效', effect: 'write', mustTick: false },
        { id: uid(), name: 'delete_path', summary: 'D:\\工作区\\临时', reason: '删除文件需要确认（会移入回收站）', effect: 'destructive', mustTick: true },
      ]
      list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: calls.map((x) => ({ id: x.id, name: x.name, arguments: '{}' })), createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      for (const x of calls) emit({ type: 'tool.started', conversationId: id, callId: x.id, name: x.name, summary: x.summary, risk: 'confirm' })
      const requestId = uid()
      const answer = await new Promise<string>((resolve) => {
        confirmWaiters.set(requestId, resolve)
        emit({
          type: 'tool.confirmBatch', conversationId: id, requestId, rationale: lead,
          items: calls.map((x) => ({ callId: x.id, toolName: x.name, summary: x.summary, reason: x.reason, effect: x.effect, mustTick: x.mustTick, sessionable: !x.mustTick })),
        })
      })
      const { allowed, rejected } = JSON.parse(answer) as { allowed: string[]; rejected: string[] }
      for (const x of calls) {
        const ok = allowed.includes(x.id)
        const no = rejected.includes(x.id)
        emit({ type: 'tool.finished', conversationId: id, callId: x.id, ok, output: ok ? '完成' : no ? '用户拒绝了这个操作' : '（执行到这里时会再单独问）', decision: ok ? 'approved' : no ? 'rejected' : 'rejected' })
      }
      finalText = `已执行 ${allowed.length} 项，拒绝 ${rejected.length} 项。`
      await stream(id, finalText)
    } else if (c.mode === 'agent' && /考勤|选一下|ask/i.test(text)) {
      // 模拟一次选项提问：AI 缺信息 → 选项卡片 → 员工点选 → 接着做
      const lead = '统计全勤率之前，有两个字段我需要先确认一下。'
      await stream(id, lead)
      const call = uid()
      const requestId = uid()
      const questions = [
        {
          header: '字段含义',
          question: '接口中的 qq、state 分别代表什么？',
          multiSelect: false,
          options: [
            { label: '暂时不知道（推荐）', description: '我先去查接口文档或系统代码' },
            { label: '代表考勤状态', description: '正常、缺勤等' },
            { label: '代表请假或审批状态', description: '' },
          ],
        },
        {
          header: '打卡字段',
          question: 'ontime、sb1、offtime、xb2 的实际含义是什么？',
          multiSelect: false,
          options: [
            { label: '暂时不知道', description: '' },
            { label: '上班打卡、上班刷卡、下班打卡、下班刷卡', description: '' },
          ],
        },
      ]
      const args = JSON.stringify({ questions })
      list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: [{ id: call, name: 'ask_user', arguments: args }], createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({ type: 'tool.started', conversationId: id, callId: call, name: 'ask_user', summary: questions[0].question + '（共 2 个问题）', args, risk: 'auto' })
      await sleep(200)
      const answer = await new Promise<string>((resolve) => {
        confirmWaiters.set(requestId, resolve)
        emit({ type: 'tool.ask', conversationId: id, requestId, callId: call, questions })
      })
      emit({ type: 'tool.askResolved', conversationId: id, callId: call })
      emit({ type: 'tool.finished', conversationId: id, callId: call, ok: true, output: answer, decision: 'auto' })
      list.push({ id: uid(), role: 'tool', content: answer, toolCallId: call, createdAt: now() })
      finalText = answer.startsWith('员工没有回答')
        ? '你跳过了这两个问题，我先按「字段含义待确认」处理：全勤率暂时按有打卡记录来算，等字段含义确认后再修正。'
        : `收到，按你的选择继续：\n\n${answer.replace(/^员工的回答：\n/, '')}\n\n接下来我按这个口径计算全勤率。`
      await stream(id, finalText)
    } else if (c.mode === 'agent' && /截图|screenshot/i.test(text)) {
      // 模拟 AI 看了三张截图（浏览器截图、读图片）：一轮做完后「已完成 N 步」那一行右边出现缩略图（imageGallery.ts）
      const shots = [
        { name: '登录页.png', path: 'C:\\Users\\demo\\AppData\\Local\\Temp\\flyknit\\shot-login.png', color: ['#1d4ed8', '#60a5fa'] },
        { name: '首页.png', path: 'C:\\Users\\demo\\AppData\\Local\\Temp\\flyknit\\shot-home.png', color: ['#065f46', '#34d399'] },
        { name: '报表页.png', path: 'C:\\Users\\demo\\AppData\\Local\\Temp\\flyknit\\shot-report.png', color: ['#7c2d12', '#fb923c'] },
      ]
      for (const sh of shots) mockPreviews[sh.path] = { kind: 'image', dataUrl: svg(sh.color[0], sh.color[1], 960, 600, sh.name.replace('.png', '')) }
      for (const sh of shots) {
        const call = uid()
        const args = JSON.stringify({ url: 'http://erp.local/' + sh.name })
        list.push({ id: uid(), role: 'assistant', content: '', toolCalls: [{ id: call, name: 'browser_read', arguments: args }], createdAt: now() })
        emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
        emit({ type: 'tool.started', conversationId: id, callId: call, name: 'browser_read', summary: sh.name, args, risk: 'auto' })
        await sleep(300)
        emit({ type: 'tool.finished', conversationId: id, callId: call, ok: true, output: '已截图：' + sh.name, decision: 'auto' })
        list.push({ id: uid(), role: 'tool', content: '已截图：' + sh.name, toolCallId: call, createdAt: now(),
          attachments: [{ fileName: sh.name, localPath: sh.path, mime: 'image/png', size: 120000 }] } as never)
        emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      }
      finalText = '三个页面都看过了：登录页、首页、报表页的布局正常，报表页右上角的导出按钮被遮住了一半。'
      await stream(id, finalText)
    } else if (c.mode === 'agent' && /^(使用连接器|Use the|Dùng)/.test(text)) {
      // 模拟一次 MCP 调用：看卡片上的厂商图标、参数和返回结果
      const lead = '好的，我在腾讯文档里新建这张表格。'
      await stream(id, lead)
      const call = uid()
      const args = JSON.stringify({ title: '新员工名单', columns: ['姓名', '部门', '入职日期'], rows: 3 })
      list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: [{ id: call, name: 'mcp__tencent-docs__create_sheet', arguments: args }], createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({ type: 'tool.started', conversationId: id, callId: call, name: 'mcp__tencent-docs__create_sheet', summary: 'title：新员工名单，columns：[3 项]，rows：3', args, risk: 'auto' })
      await sleep(900)
      const output = '已创建表格「新员工名单」\nhttps://docs.qq.com/sheet/DEMO123\n写入 3 行示例数据'
      emit({ type: 'tool.finished', conversationId: id, callId: call, ok: true, output, decision: 'auto' })
      list.push({ id: uid(), role: 'tool', content: output, toolCallId: call, createdAt: now() })
      finalText = '表格建好了：[新员工名单](https://docs.qq.com/sheet/DEMO123)，包含姓名、部门、入职日期三列和 3 行示例数据。'
      await stream(id, finalText)
    } else if (c.mode === 'agent' && mockPlanMode.has(id)) {
      // 计划模式：只调研、出方案（编码模式里显示方案卡片，可以在编辑器里改方案、点执行）
      emit({ type: 'chat.reasoning', conversationId: id, text: '先看登录页和用户接口，再给出分步方案，这一轮不改代码。' })
      await sleep(500)
      emit({
        type: 'plan.updated',
        conversationId: id,
        plan: [
          { step: '在 LoginForm.vue 加「记住密码」复选框', status: 'pending' },
          { step: 'auth store 里按勾选把 token 存 localStorage 或 sessionStorage', status: 'pending' },
          { step: '路由守卫启动时先从存储里恢复登录状态', status: 'pending' },
          { step: '补两条单元测试：勾选 / 不勾选', status: 'pending' },
          { step: '跑一遍测试和类型检查', status: 'pending' },
        ],
      } as never)
      finalText =
        '# 登录页加「记住密码」\n\n在 vue3-login 里给登录页加「记住密码」：勾选后把令牌存在 localStorage，下次打开自动登录；不勾选只存在 sessionStorage，关掉浏览器就失效。\n\n' +
        '**会改的文件**：`src/components/LoginForm.vue`、`src/stores/auth.ts`、`src/router/index.ts`，新增 `tests/auth.spec.ts`。\n\n' +
        '**风险**：localStorage 里的令牌能被页面脚本读到，建议令牌有效期不超过 7 天。需要你确认有效期。'
      await stream(id, finalText)
    } else if (c.mode === 'agent' && /三个模块|子代理|subagent/i.test(text)) {
      // 模拟主助手开三个只读子代理同时调研三个模块（编码模式的任务看板看计划进度和子代理状态）
      const plan = [
        { step: '梳理用户模块', status: 'in_progress' },
        { step: '梳理权限模块', status: 'in_progress' },
        { step: '梳理订单模块', status: 'in_progress' },
        { step: '汇总三个模块的关系和整体架构', status: 'pending' },
      ]
      const pushPlan = () => emit({ type: 'plan.updated', conversationId: id, plan: plan.map((x) => ({ ...x })) } as never)
      pushPlan()
      const lead = '我开三个只读子代理同时去看这三个模块，它们各自读代码、交回结论，我再汇总。'
      await stream(id, lead)
      const mods: [string, string, string][] = [
        ['梳理用户模块', 'src\\user', '用户注册、登录、资料维护；对外接口 UserService.login / register'],
        ['梳理权限模块', 'src\\auth', 'JWT 签发与校验、按角色的路由守卫；依赖用户模块取角色'],
        ['梳理订单模块', 'src\\order', '下单、改单、导出；写操作都先过权限模块的 can() 检查'],
      ]
      const calls = mods.map(([d, p]) => ({ id: uid(), name: 'spawn_agent', arguments: JSON.stringify({ description: d, prompt: `读 ${p} 下的代码，交回：职责、主要文件、对外接口`, context: 'fresh', read_only: true }) }))
      list.push({ id: uid(), role: 'assistant', content: lead, toolCalls: calls, createdAt: now() })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      for (const [i, call] of calls.entries()) emit({ type: 'tool.started', conversationId: id, callId: call.id, name: 'spawn_agent', summary: mods[i][0], args: call.arguments, risk: 'auto' })
      await Promise.all(
        calls.map(async (call, i) => {
          const [d, dir, finding] = mods[i]
          const subtaskId = stId()
          const expert = { id: 'subagent', name: d, avatar: '🤖', version: 0 }
          const started = now()
          let seq = 0
          emit({ type: 'expert.started', conversationId: id, callId: call.id, subtaskId, seq: ++seq, expert, task: `读 ${dir} 下的代码`, startedAt: started } as never)
          for (const [name, summary] of [['list_dir', dir], ['grep', 'export'], ['read_file', dir + '\\index.ts']]) {
            emit({ type: 'expert.step', conversationId: id, callId: call.id, subtaskId, seq: ++seq, kind: 'tool_started', name, summary } as never)
            await sleep(700 + i * 500)
            emit({ type: 'expert.step', conversationId: id, callId: call.id, subtaskId, seq: ++seq, kind: 'tool_completed', name, summary, ok: true } as never)
          }
          const dto: SubtaskDto = {
            id: subtaskId, callId: call.id, conversationId: id, expert, task: `读 ${dir} 下的代码`, context: '', status: 'completed', summary: finding,
            findings: [{ id: 'F1', statement: finding, evidence: [], verification: 'supported', note: '' }], openQuestions: [], nextSuggestions: [], artifacts: [],
            confidence: 0.8, toolCalls: [], tokens: { prompt: 42000, completion: 1800, estimated: false }, startedAt: started, finishedAt: now(), durationMs: 3000,
            errorCode: '', error: '', trace: null,
          }
          emit({ type: 'expert.finished', conversationId: id, callId: call.id, subtaskId, seq: ++seq, subtask: dto } as never)
          emit({ type: 'tool.finished', conversationId: id, callId: call.id, ok: true, output: finding, decision: 'auto' })
          list.push({ id: uid(), role: 'tool', content: finding, toolCallId: call.id, toolName: 'spawn_agent', createdAt: now() })
          plan[i].status = 'completed'
          pushPlan()
        }),
      )
      plan[3].status = 'in_progress'
      pushPlan()
      await sleep(600)
      plan[3].status = 'completed'
      pushPlan()
      finalText = '三个模块看完了：用户模块管账号和登录，权限模块用 JWT 和角色守卫，订单模块的写操作都先过权限检查。依赖关系是 订单 → 权限 → 用户。'
      await stream(id, finalText)
    } else if (c.mode === 'agent') {
      emit({ type: 'chat.reasoning', conversationId: id, text: '用户想整理文件。先查看目录，再列出计划，移动前需要确认。' })
      await sleep(400)
      emit({
        type: 'plan.updated',
        conversationId: id,
        plan: [
          { step: '查看 D:\\日报 目录', status: 'in_progress' },
          { step: '按月份新建文件夹', status: 'pending' },
          { step: '移动文件并汇报结果', status: 'pending' },
        ],
      })
      const skillCall = uid()
      emit({ type: 'tool.started', conversationId: id, callId: skillCall, name: 'load_skill', summary: 'excel-report', risk: 'auto' })
      await sleep(500)
      emit({ type: 'tool.finished', conversationId: id, callId: skillCall, ok: true, output: '# 技能：excel-report\n按公司模板生成周报…', decision: 'auto' })
      const lead = '我先看一下 D:\\日报 里有哪些文件。'
      await stream(id, lead)
      const call1 = uid()
      const call2 = uid()
      list.push({
        id: uid(),
        role: 'assistant',
        content: lead,
        toolCalls: [
          { id: skillCall, name: 'load_skill', arguments: '{"name":"excel-report"}' },
          { id: call1, name: 'list_dir', arguments: '{"path":"D:\\\\日报"}' },
        ],
        createdAt: now(),
      })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({ type: 'tool.started', conversationId: id, callId: call1, name: 'list_dir', summary: 'D:\\日报', risk: 'auto' })
      await sleep(600)
      const listing = '日报_2026-09-01.xlsx\t18 KB\n日报_2026-09-02.xlsx\t17 KB\n…共 34 个文件'
      emit({ type: 'tool.finished', conversationId: id, callId: call1, ok: true, output: listing, decision: 'auto' })
      emit({
        type: 'plan.updated',
        conversationId: id,
        plan: [
          { step: '查看 D:\\日报 目录', status: 'completed' },
          { step: '按月份新建文件夹', status: 'in_progress' },
          { step: '移动文件并汇报结果', status: 'pending' },
        ],
      })
      const lead2 = '共有 34 个日报，我按月份建立文件夹并移动进去。'
      await stream(id, lead2)
      list.push({
        id: uid(),
        role: 'assistant',
        content: lead2,
        toolCalls: [{ id: call2, name: 'run_shell', arguments: '{}' }],
        createdAt: now(),
      })
      emit({ type: 'chat.message', conversationId: id, message: list[list.length - 1] })
      emit({
        type: 'tool.started',
        conversationId: id,
        callId: call2,
        name: 'run_shell',
        summary: 'Get-ChildItem D:\\日报\\*.xlsx | ForEach-Object { … Move-Item … }',
        risk: 'confirm',
      })
      const requestId = uid()
      const command = 'Get-ChildItem D:\\日报\\*.xlsx | ForEach-Object { … Move-Item … }'
      const remembered = approvals.find((a) => command.toLowerCase().startsWith(a.prefix))
      const choice = c.permission === 'full' || remembered
        ? 'allowOnce'
        : c.permission === 'readonly'
          ? 'blocked'
          : await new Promise<string>((resolve) => {
              confirmWaiters.set(requestId, (choice) => {
                if (choice === 'allowAlways')
                  approvals.push({ id: uid(), tool: 'run_shell', shell: 'powershell', prefix: 'get-childitem', scope: c.workspace ?? '*', display: 'Get-ChildItem *', approvedAt: now(), lastUsedAt: now(), uses: 0 })
                resolve(choice)
              })
              emit({
                type: 'tool.confirm',
                conversationId: id,
                requestId,
                callId: call2,
                reason: 'Move-Item 会改动或丢失已有内容',
                rationale: lead2,
                rememberable: false,
                effect: 'destructive',
                ruleDisplay: '',
              })
            })
      if (remembered) remembered.uses++
      if (choice === 'blocked') {
        emit({ type: 'tool.finished', conversationId: id, callId: call2, ok: false, output: '已被安全策略阻止：当前是“仅可查看”权限，只能执行查询类命令。请不要尝试绕过', decision: 'blocked' })
        finalText = '当前是“仅可查看”权限，我不能移动文件。需要整理时请把权限切换为“工作区内修改”。'
      } else if (choice === 'reject') {
        emit({ type: 'tool.finished', conversationId: id, callId: call2, ok: false, output: '用户拒绝了这个操作', decision: 'rejected' })
        finalText = '好的，我没有移动任何文件。你希望按什么方式整理？'
      } else {
        await sleep(700)
        emit({ type: 'tool.finished', conversationId: id, callId: call2, ok: true, output: '退出码：0\n已移动 34 个文件', decision: remembered ? 'remembered' : c.permission === 'full' ? 'auto' : 'approved' })
        emit({
          type: 'plan.updated',
          conversationId: id,
          plan: [
            { step: '查看 D:\\日报 目录', status: 'completed' },
            { step: '按月份新建文件夹', status: 'completed' },
            { step: '移动文件并汇报结果', status: 'completed' },
          ],
        })
        finalText = '整理完成：\n\n| 文件夹 | 文件数 |\n| --- | --- |\n| 2026-08 | 12 |\n| 2026-09 | 22 |\n\n文件都在 `D:\\日报` 下对应的月份文件夹里。'
      }
      await stream(id, '\n\n' + finalText)
    } else {
      await sleep(250)
      finalText =
        '可以这样写这封邮件：\n\n**主题：** 关于十月面料交期的确认\n\n1. 说明需要确认的订单号和数量\n2. 给出期望的交货日期\n3. 请对方在周三前回复\n\n```text\nDear Supplier,\nPlease confirm the delivery date for PO-2026-1031.\n```'
      await stream(id, finalText)
    }

    if (stopped.has(id)) {
      emit({ type: 'chat.done', conversationId: id, stopReason: 'Cancelled' })
      return
    }
    const model = c.modelId === 2 ? 'qwen3.8-max' : 'Qwen3.5-397B'
    const assistant: UiMessage = {
      id: uid(), role: 'assistant', content: finalText, createdAt: now(),
      modelName: model, promptTokens: 2860 + text.length * 2, completionTokens: 180 + finalText.length,
    }
    // 和宿主一致：回答先推给界面（那会儿链路还没走完），整轮结束后才补发链路
    const traceJson = JSON.stringify({"id": "a1b2c3", "startedAt": "2026-10-06T13:05:00+08:00", "durationMs": 14820, "stopReason": "Completed", "steps": 7, "modelCalls": 3, "toolCalls": 2, "errors": 1, "promptTokens": 9840, "completionTokens": 612, "slowest": "run_shell", "items": [{"index": 1, "kind": "model", "name": "Qwen3.5-397B", "summary": "决定调用 list_dir", "detail": "输入 2,860：系统提示 21%（≈601） · 工具定义 63%（≈1,802） · 对话 11%（≈315） · 工具输出 5%（≈143）", "status": "ok", "startedAt": "", "durationMs": 1840, "promptTokens": 2860, "completionTokens": 96}, {"index": 2, "kind": "tool", "name": "list_dir", "summary": "查看目录 D:\\日报", "status": "ok", "startedAt": "", "durationMs": 62, "promptTokens": 0, "completionTokens": 0}, {"index": 3, "kind": "model", "name": "Qwen3.5-397B", "summary": "内容审核拦截，省略后重试", "status": "blocked", "startedAt": "", "durationMs": 2210, "promptTokens": 0, "completionTokens": 0}, {"index": 4, "kind": "compact", "name": "context", "summary": "压缩 18 条，41200 → 12800 tokens", "status": "ok", "startedAt": "", "durationMs": 2960, "promptTokens": 0, "completionTokens": 0}, {"index": 5, "kind": "guard", "name": "空转提醒", "summary": "重复调用 list_dir 没有进展", "status": "warning", "startedAt": "", "durationMs": 0, "promptTokens": 0, "completionTokens": 0}, {"index": 6, "kind": "tool", "name": "run_shell", "summary": "执行命令 Get-ChildItem … Move-Item …", "status": "ok", "startedAt": "", "durationMs": 6140, "promptTokens": 0, "completionTokens": 0}, {"index": 7, "kind": "model", "name": "Qwen3.5-397B", "summary": "给出回答", "detail": "输入 6,980：系统提示 9%（≈628） · 工具定义 26%（≈1,815） · 对话 8%（≈558） · 工具输出 57%（≈3,979）", "status": "ok", "startedAt": "", "durationMs": 1608, "promptTokens": 6980, "completionTokens": 516}]})
    list.push({ ...assistant, trace: traceJson })
    emit({ type: 'chat.message', conversationId: id, message: assistant })
    emit({ type: 'chat.done', conversationId: id, stopReason: 'Completed', modelName: model })
    emit({ type: 'chat.trace', conversationId: id, messageId: assistant.id, trace: traceJson })
    if (c.mode === 'agent') {
      setTimeout(() => emit({ type: 'memory.learned', conversationId: id, items: [{ kind: 'preference', text: '日报按月份整理' }, { kind: 'success', text: '先列目录再批量移动' }], skill: null }), 1500)
    }
    c.messageCount += 2
    c.updatedAt = now()
    if (!c.title) {
      await sleep(400)
      c.title = text.length > 14 ? text.slice(0, 14) : text
      emit({ type: 'conversation.updated', conversation: { ...c } })
    }
  }

  // 开发时看骨架屏：地址里加 ?slow=毫秒，列表和对话内容晚一点才返回
  const slow = Number(new URLSearchParams(location.search).get('slow') ?? 0)
  const slowMethods = new Set(['skills.list', 'mcp.list', 'experts.list', 'messages.load', 'subtasks.list'])
  const handle = async (method: string, p: Record<string, any>, files: File[]): Promise<unknown> => {
    if (slow > 0 && slowMethods.has(method)) await sleep(slow)
    switch (method) {
      case 'app.init':
        return {
          version: '0.1.0-dev',
          uiLanguage: language,
          theme: 'system',
          userName: 'nguyen.van.a',
          machineName: 'PC-QC-017',
          installKind: 'portable',
          serverUrl: 'http://10.0.0.5:8000',
          micAvailable: true,
          sandboxed: true,
          developerTools: true,
          routerSplit: true,
          teams: true,
          teamCreate: true,
          teamMaxMembers: 8,
          sandboxTasks: true,
          notificationSound: 'none',
          soundEvents: { done: true, attention: true, failed: true },
          fontScale: 1,
          autoStart: false,
          explorerMenu: true,
          keepAwake: 'tasks',
          keepAwakeAllowed: true,
          keepScreenAllowed: false,
          proxyMode: 'system',
          proxyUrl: '',
          proxyUser: '',
          dataDir: 'C:\\Users\\yangxiaowei\\AppData\\Roaming\\Flyknit',
          shortcuts: mockShortcuts,
          connected: true,
          serverMessage: '',
          modelName: 'Qwen3.5-397B',
          defaultModelId: null,
          defaultWorkspace,
          defaultPermission: 'workspace',
          workspaces,
          learning: true,
          maxSteps: 100,
          compactAt: 0,
          compactAuto: 20,
          compactChoices: [0, 10, 20, 40, 60, 80],
          notifications: true,
          maximized,
        }
      case 'schedules.list':
        // 返回副本：和真实宿主一样每次都是新数据
        return JSON.parse(JSON.stringify(schedules))
      case 'schedules.save': {
        const existing = schedules.find((x: any) => x.id === p.id)
        const task = existing ?? { id: uid(), lastRunAt: null, lastStatus: '', lastSummary: '', lastConversationId: null, runCount: 0 }
        Object.assign(task, p, { nextRunAt: new Date(Date.now() + 3600000).toISOString() })
        if (!existing) schedules.push(task)
        return task
      }
      case 'schedules.setEnabled': {
        const task = schedules.find((x: any) => x.id === p.id)
        if (task) task.enabled = p.enabled
        return task ?? null
      }
      case 'schedules.delete':
        schedules = schedules.filter((x: any) => x.id !== p.id)
        return
      case 'schedules.run': {
        const task = schedules.find((x: any) => x.id === p.id)
        if (task) {
          task.lastStatus = 'running'
          task.runCount++
        }
        return { ok: true, message: '', conversationId: null }
      }
      case 'files.preview': {
        await sleep(250)
        const base = { path: p.path, name: String(p.path).split('\\').pop(), sections: [], text: null, language: null, dataUrl: null, notice: null, error: null }
        if (String(p.path).includes('\\meetings\\') && String(p.path).endsWith('audio.wav')) return { ...base, kind: 'audio', url: silentWavUrl }
        // 工作区里其它 .pptx 也用同一份示例幻灯片，方便看 PPT 预览
        const fallback = /\.pptx$/i.test(String(p.path)) ? mockPreviews['D:\\工作区\\日报\\营业部Q3需求沟通会.pptx'] : null
        return { ...base, ...((changePreviews[p.path] as object | undefined) ?? mockPreviews[p.path] ?? fallback ?? { kind: 'none', error: '这种格式不能在这里预览' }) }
      }
      // 面板窗口：开发时用浏览器新窗口看样子（mock 各窗口各一份数据，不同步）
      case 'panelWindow.open': {
        const q = new URLSearchParams({ panel: String(p.conversationId), lang: new URLSearchParams(location.search).get('lang') ?? 'zh-CN' })
        if (p.tab) q.set('tab', String(p.tab))
        if (p.file) q.set('file', String(p.file))
        window.open(`${location.pathname}?${q}`, 'flyknit-panel', 'width=720,height=800')
        return true
      }
      case 'panelWindow.close':
        window.close()
        return null
      case 'files.saveCopy':
        return { ok: true, cancelled: false, path: 'C:\\Users\\me\\Downloads\\' + String(p.path).split('\\').pop(), message: '' }
      case 'files.launch':
      case 'files.reveal':
        return { ok: true, message: '' }
      case 'ui.activeConversation':
        return null
      case 'shortcuts.list':
        return mockShortcuts
      case 'shortcuts.set': {
        const hit = mockShortcuts.find((x) => x.id === p.id)
        if (hit) { hit.binding = String(p.binding); hit.customized = true }
        return { ok: true, reason: '', shortcuts: mockShortcuts }
      }
      // 语音输入：开发预览里用定时器伪造响度和时长，走的事件和真宿主完全一样
      case 'security.settings':
        return mockSecurity
      case 'security.setItem': {
        const item = mockSecurity.find((i) => i.key === p.key)
        if (!item) return { ok: false, message: '没有这一项设置', items: mockSecurity }
        if (item.locked) return { ok: false, message: '这一项由 IT 统一配置，本机不能修改', items: mockSecurity }
        const text = (v: unknown) => (typeof v === 'number' ? String(v) : v ? '开启' : '关闭')
        securityEvents.unshift({ id: Date.now(), conversationId: '', title: '', scene: '', tool: 'security_settings', detail: `「${item.title}」：${text(item.value)} → ${text(p.value)}`, decision: 'changed', reason: '', createdAt: ago(0) })
        item.value = p.value
        return { ok: true, message: '', items: mockSecurity }
      }
      case 'security.openBackups':
        return
      case 'speech.start':
        speechElapsed = 0
        speechTimer = setInterval(() => {
          speechElapsed += 100
          emit({
            type: 'speech.tick',
            level: 0.25 + 0.55 * Math.abs(Math.sin(speechElapsed / 420)),
            elapsedMs: speechElapsed,
            maxMs: 180000,
          })
        }, 100) as unknown as number
        return { ok: true }
      case 'speech.stop': {
        stopSpeechTimer()
        await sleep(700) // 装作在等服务端转写
        if (speechElapsed < 400) return { ok: false, text: '', reason: 'tooShort', message: '' }
        return { ok: true, text: '把九月的日报按月份整理到 D 盘', reason: '', message: '' }
      }
      case 'speech.cancel':
        stopSpeechTimer()
        return
      case 'shortcuts.reset': {
        for (const c of mockShortcuts) {
          if (!p.id || c.id === p.id) { c.binding = c.default; c.customized = false }
        }
        return mockShortcuts
      }
      case 'settings.setFontScale':
        return p.scale
      case 'settings.setNotificationSound':
        return { ok: true, message: '', sound: p.sound }
      case 'settings.setSoundEvents':
        return { done: p.done ?? true, attention: p.attention ?? true, failed: p.failed ?? true }
      case 'settings.previewSound':
        return
      case 'settings.setNotifications':
        return { ok: true, message: '', enabled: !!p.enabled }
      case 'settings.setExplorerMenu':
        return
      case 'settings.setAutoStart':
        return { ok: true, message: '', enabled: !!p.enabled }
      case 'settings.setKeepAwake':
        if (p.mode === 'screen') return { ok: false, message: '“保持屏幕常亮”已被 IT 关闭', mode: 'tasks' }
        return { ok: true, message: '', mode: p.mode }
      case 'persona.get':
        return persona
      case 'persona.set': {
        if (p.preset === 'roast') return { ok: false, message: '这个语气已被 IT 关闭', persona }
        if (p.preset) persona.preset = persona.effective = p.preset
        if (typeof p.custom === 'string') persona.custom = p.custom
        if (typeof p.callName === 'string') persona.callName = p.callName.trim()
        if (typeof p.assistantName === 'string') persona.assistantName = p.assistantName.trim()
        if (p.about) persona.about = p.about
        return { ok: true, message: '', persona }
      }
      case 'settings.setProxy':
        return { ok: true, message: '' }
      case 'settings.testProxy':
        await sleep(800)
        return { ok: true, message: '' }
      case 'storage.openDataFolder':
        return null
      case 'storage.info':
        await sleep(400)
        return {
          dataDir: 'C:\\Users\\yangxiaowei\\AppData\\Roaming\\Flyknit',
          bytes: 740_100_000, files: 18240,
          diskTotal: 512_000_000_000, diskUsed: 349_000_000_000, diskFree: 163_000_000_000,
          workspace: 'C:\\Users\\yangxiaowei\\Documents\\Flyknit',
        }
      case 'usage.stats':
        await sleep(300)
        return {
          day: now().slice(0, 10),
          todayTokens: 184300,
          dailyLimit: 200000,
          remaining: 15700,
          exceeded: false,
          resetsAt: (() => { const d = new Date(); d.setHours(24, 0, 0, 0); return d.toISOString() })(),
          byScene: [
            { scene: 'agent', prompt: 52100, completion: 6800, total: 58900, requests: 14 },
            { scene: 'chat', prompt: 14200, completion: 3900, total: 18100, requests: 9 },
            { scene: 'translate', prompt: 7600, completion: 1820, total: 9420, requests: 21 },
            { scene: 'background', prompt: 13200, completion: 1761, total: 14961, requests: 2 },
            { scene: 'embedding', prompt: 62906, completion: 0, total: 62906, requests: 60 },
            { scene: 'asr_realtime', prompt: 4100, completion: 0, total: 4100, requests: 1 },
          ],
          byDay: [
            { day: '2026-09-29', tokens: 42000 }, { day: '2026-09-30', tokens: 128000 },
            { day: '2026-10-01', tokens: 96000 }, { day: '2026-10-02', tokens: 151000 },
            { day: '2026-10-03', tokens: 23000 }, { day: '2026-10-04', tokens: 61000 },
            { day: '2026-10-05', tokens: 86420 },
          ],
          contactName: 'IT 管理员',
          contactEmail: 'jamesyang@shenzhougroup.com',
          contactPhone: '7815',
        }
      case 'security.list': {
        const all = securityEvents
        return p.decision ? all.filter((x) => x.decision === p.decision) : all
      }
      case 'security.clear':
        securityEvents.length = 0
        return
      case 'security.export':
        return { ok: true, cancelled: false, message: '', path: 'C:\\Users\\nguyen\\Documents\\flyknit-security-20261006-2200.csv', count: p.ids?.length ?? securityEvents.length }
      case 'security.network':
        return { enabled: true, domains: ['localhost', 'shenzhougroup.com', 'github.com'], allowPrivate: true }
      case 'window.startResize':
      case 'window.startDrag':
        return
      case 'window.toggleMaximize':
        maximized = !maximized
        return maximized
      case 'library.list': {
        const pool = p.tab === 'trash' ? libTrash : library
        let items = pool.filter((i) => p.hidden || !i.hidden || p.tab === 'trash')
        if (p.conversationId) items = items.filter((i) => i.conversationId === p.conversationId)
        if (p.folderId) items = items.filter((i) => i.folderId === p.folderId)
        if (p.tab === 'favorites') items = items.filter((i) => i.favorite)
        if (p.tab === 'images') items = items.filter((i) => i.kind === 'image')
        if (p.kind) items = items.filter((i) => i.kind === p.kind)
        if (p.search) items = items.filter((i) => i.name.toLowerCase().includes(String(p.search).toLowerCase()))
        if (p.sort === 'name') items = [...items].sort((a, b) => a.name.localeCompare(b.name))
        else if (p.sort === 'size') items = [...items].sort((a, b) => b.size - a.size)
        else items = [...items].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))
        for (const f of libFolders) f.count = library.filter((i) => i.folderId === f.id).length
        return { items, folders: libFolders }
      }
      case 'library.upload':
      case 'library.addDropped':
        return []
      case 'library.addNote': {
        const item = libItem(uid(), (p.title || '新备注') + '.md', 'note', 'note', 0, { folderId: p.folderId ?? null })
        library.unshift(item)
        return item
      }
      case 'library.updateNote':
        return true
      case 'library.rename': {
        const item = library.find((i) => i.id === p.id)
        if (item) item.name = p.name
        return !!item
      }
      case 'library.favorite':
        for (const i of library) if (p.ids.includes(i.id)) i.favorite = p.favorite
        return p.ids.length
      case 'library.move':
        for (const i of library) if (p.ids.includes(i.id)) i.folderId = p.folderId ?? null
        return p.ids.length
      case 'library.delete':
        for (const id of p.ids) {
          const i = library.findIndex((x) => x.id === id)
          if (i >= 0) libTrash.push({ ...library.splice(i, 1)[0], deletedAt: now() })
        }
        return p.ids.length
      case 'library.restore':
        for (const id of p.ids) {
          const i = libTrash.findIndex((x) => x.id === id)
          if (i >= 0) library.push({ ...libTrash.splice(i, 1)[0], deletedAt: null })
        }
        return p.ids.length
      case 'library.purge':
        for (const id of p.ids) {
          const i = libTrash.findIndex((x) => x.id === id)
          if (i >= 0) libTrash.splice(i, 1)
        }
        return p.ids.length
      case 'library.emptyTrash': {
        const n = libTrash.length
        libTrash.length = 0
        return n
      }
      case 'library.createFolder': {
        const f = { id: uid(), name: p.name, count: 0, createdAt: now(), updatedAt: now() }
        libFolders.push(f)
        return f
      }
      case 'library.renameFolder': {
        const f = libFolders.find((x) => x.id === p.id)
        if (f) f.name = p.name
        return !!f
      }
      case 'library.deleteFolder': {
        const i = libFolders.findIndex((x) => x.id === p.id)
        if (i >= 0) libFolders.splice(i, 1)
        for (const it of library) if (it.folderId === p.id) it.folderId = null
        return i >= 0
      }
      case 'library.download':
      case 'library.share':
        return p.ids.length
      case 'library.reveal':
        return { ok: true, message: '' }
      case 'library.preview': {
        const item = library.find((i) => i.id === p.id)
        const text = '# ' + (item?.name ?? '') + '\n\n下面是演示内容：\n\n- engine.py 76-84\n- build_ast → chunk → metadata\n\n```python\nast = build_ast(body)\nchunks = chunk_document(doc_id, body, ast=ast)\n```\n'
        if (item?.kind === 'sheet') {
          const rows = [['工序', '产线', '检验数', '不良数', '不良率'], ['裁剪', 'A1', '1,200', '18', '1.5%'], ['缝制', 'A2', '1,180', '41', '3.5%'], ['鞋面', 'B1', '960', '12', '1.3%'], ['成型', 'B2', '1,020', '27', '2.6%']]
          return { path: item.path, name: item.name, kind: 'table', sections: [{ title: 'Sheet1', rows }, { title: '汇总', rows: rows.slice(0, 2) }] }
        }
        if (item?.kind === 'archive') {
          const rows = [['名称', '大小'], ['质检周报-第41周.docx', '86 KB'], ['不良率趋势.png', '214 KB'], ['各工序不良明细.xlsx', '1.9 MB']]
          return { path: item.path, name: item.name, kind: 'listing', sections: [{ title: item.name, rows }] }
        }
        return { path: item?.path ?? '', name: item?.name ?? '', kind: item?.kind === 'note' || item?.kind === 'document' ? 'markdown' : 'text', text, sections: [] }
      }
      case 'library.attachments':
        return library.filter((i) => p.ids.includes(i.id)).map((i) => ({ fileName: i.name, localPath: i.path, mime: i.mime, size: i.size }))
      case 'window.setBackground':
        return
      case 'settings.setMaxSteps':
        return p.value
      case 'settings.setCompactAt':
        return { value: p.value, tokens: (p.value || 20) * 10000 }
      case 'memory.list':
        return { ...memory, learning: true }
      case 'memory.pin': {
        const item = memory.items.find((i) => i.id === p.id) as { pinned?: boolean } | undefined
        if (item) item.pinned = !!p.pinned
        return !!item
      }
      case 'memory.delete':
        memory.items = memory.items.filter((i) => i.id !== p.id)
        return
      case 'memory.renew': {
        const item = memory.items.find((i) => i.id === p.id) as { expired?: boolean; validUntil?: string } | undefined
        if (item) {
          item.expired = false
          item.validUntil = new Date(Date.now() + 90 * 864e5).toISOString().slice(0, 10)
        }
        return !!item
      }
      case 'memory.add':
        if (memory.items.some((i) => i.text === p.text)) return { outcome: 'reinforced', reason: null }
        memory.items.push({ id: uid(), kind: p.kind, text: p.text, date: now().slice(0, 10), proofCount: 1, lastSeen: now().slice(0, 10), history: [] })
        return { outcome: 'added', reason: null }
      case 'memory.consolidate':
        return { groups: 0, merged: 0, errors: [] }
      case 'episodes.delete':
        memory.episodes = memory.episodes.filter((e) => e.id !== p.id)
        return
      case 'skills.deleteLearned':
        memory.skills = memory.skills.filter((k) => k.name !== p.name)
        return
      case 'skills.setLearnedStatus': {
        const k = memory.skills.find((x) => x.name === p.name)
        if (k) k.status = p.status
        return !!k
      }
      case 'memory.metrics':
        return {
          days: 30, active: memory.items.length, pinned: 1, inferred: 2,
          answers: 42, answersWithMemory: 31, avgItems: 4.2, avgTokens: 310, maxTokens: 820,
          usedRecently: 3, usedShare: 0.6, neverUsed: 1, liked: 6, disliked: 1,
          fresh30: 4, fresh90: 1, stale: 1, medianAgeDays: 21,
          episodes: memory.episodes.length, episodesReused: 1, episodesRecent: 2,
          skillsActive: 1, skillsCandidate: 1, skillsRetired: 1,
          memoryEffect: {
            with: { runs: 21, completionRate: 0.9, dislikeRate: 0.05, avgSteps: 6.8, avgTokens: 41000 },
            without: { runs: 16, completionRate: 0.81, dislikeRate: 0.06, avgSteps: 8.1, avgTokens: 52000 },
          },
          expired: memory.items.filter((i) => (i as { expired?: boolean }).expired).length, semantic: true,
          runs: { total: 37, completed: 32, paused: 2, cancelled: 3, errors: 0, completionRate: 0.86, avgSteps: 7.4, disliked: 2, liked: 9, outputProblems: 4, outputProblemsAtEnd: 1, planNudges: 6, avgTokens: 412300, maxTokens: 2280231, budgetStops: 1, budgetTokenStops: 1, budgetStalledStops: 0, stuckStops: 1, guardNudgeRuns: 5 },
        }
      case 'conversations.plan':
        return []
      case 'roaming.memory':
        mockRoamingMemory = Boolean(p.on)
        return { allowed: true, memoryAllowed: true, memory: mockRoamingMemory, templatesAllowed: true, chatsAllowed: true, chats: mockRoamingChats, chatResult: null, enabled: true, devices: ['LAPTOP-02'], lastAt: new Date().toISOString(), uploaded: mockRoamingMemory ? 23 : 0, downloaded: mockRoamingMemory ? 15 : 0, removed: 0, failed: 0, error: '' }
      case 'roaming.chats':
        mockRoamingChats = Boolean(p.on)
      // falls through
      case 'roaming.status':
      case 'roaming.sync':
        return { allowed: true, memoryAllowed: true, memory: mockRoamingMemory, templatesAllowed: true, chatsAllowed: true, chats: mockRoamingChats, chatResult: mockRoamingChats ? { uploaded: 12, downloaded: 30, removed: 1, failed: 0, more: false, error: '' } : null, enabled: true, devices: ['LAPTOP-02'], lastAt: new Date().toISOString(), uploaded: 1, downloaded: 2, removed: 0, failed: 0, error: '' }
      case 'migration.status':
        return { allowed: true, history: mockMigrationHistory }
      case 'migration.export':
        if (String(p.password ?? '').length < 6) return { ok: false, message: '密码至少 6 位（迁移包里是聊天记录，必须加密）' }
        return { ok: true, message: '', path: 'D:\\FlyknitBuddy-迁移包-PC-QC-017-20261129.fkmig', conversations: conversations.size, schedules: schedules.length, projects: mockProjects.length, memories: p.memory ? 12 : 0 }
      case 'migration.import': {
        if (p.password !== 'factory2026') return { ok: false, message: '密码不对，或者迁移包已经损坏' }
        const entry = { at: new Date().toISOString(), fromMachine: 'PC-QC-OLD', exportedAt: new Date(Date.now() - 3600_000).toISOString(), file: 'FlyknitBuddy-迁移包.fkmig', conversations: 37, messages: 812, schedules: 3, projects: 2, workspaces: 1, memories: 0, skipped: 4 }
        mockMigrationHistory.unshift(entry)
        return { ok: true, message: '', result: entry }
      }
      // 敏感保护（features/privacy）：模拟服务端的企业字典 —— 合约号、款式、几个员工名字、我的保护词
      case 'dlp.check': {
        const text = String(p.text ?? '')
        const counts: Record<string, number> = {}
        const add = (k: string, n: number) => n && (counts[k] = (counts[k] ?? 0) + n)
        add('合约号', (text.match(/\bHT-\d{4}-\d{3,6}\b/g) ?? []).length)
        add('款式', (text.match(/vapor[\s_-]?17|hypervenom[\s_-]?elite[\s_-]?low/gi) ?? []).length)
        add('姓名', (text.match(/阮世明|张三|Nguyễn Văn A/g) ?? []).length)
        add('phone', (text.match(/\b(?:\+?84|0)\d{9}\b/g) ?? []).length)
        for (const term of mockMyTerms) add(term.label, text.split(term.value).length - 1)
        return { ok: true, data: { enabled: true, counts } }
      }
      case 'vault.list':
        return { enabled: true, items: JSON.parse(JSON.stringify(mockVault)) }
      case 'vault.save': {
        const name = String(p.name ?? '').trim()
        const sites = (p.sites as string[]) ?? []
        const apps = ((p.apps as string[]) ?? []).map((a) => a.replace(/\.exe$/i, ''))
        if (!name) return { ok: false, error: 'invalid_name' }
        if (!sites.length && !apps.length) return { ok: false, error: 'invalid_target' }
        const old = mockVault.find((x) => x.id === p.id)
        if (!old && !p.password) return { ok: false, error: 'need_password' }
        if (mockVault.some((x) => x !== old && x.name === name)) return { ok: false, error: 'exists' }
        const item = { id: old?.id ?? Math.random().toString(16).slice(2, 14), name, username: String(p.username ?? ''), sites, apps, autoUse: !!p.autoUse, createdAt: old?.createdAt ?? new Date().toISOString(), lastUsedAt: old?.lastUsedAt ?? null }
        if (old) Object.assign(old, item)
        else mockVault.push(item)
        return { ok: true, item }
      }
      case 'vault.delete': {
        const i = mockVault.findIndex((x) => x.id === p.id)
        if (i >= 0) mockVault.splice(i, 1)
        return { ok: i >= 0 }
      }
      case 'dlp.myTerms':
        return { ok: true, data: mockMyTerms }
      case 'dlp.addTerm': {
        const value = String(p.value ?? '').trim()
        if (mockMyTerms.some((x) => x.value === value)) return { ok: false, status: 400, message: '已经加过了' }
        mockMyTerms.unshift({ id: Date.now(), value, label: String(p.label ?? '').trim() || '敏感词', created_at: new Date().toISOString() })
        return { ok: true, data: mockMyTerms }
      }
      case 'dlp.removeTerm': {
        const i = mockMyTerms.findIndex((x) => x.id === p.id)
        if (i >= 0) mockMyTerms.splice(i, 1)
        return { ok: true, data: mockMyTerms }
      }
      case 'share.status':
        return shareOk({ allowed: true, outside_allowed: true, attachments_allowed: true, attachment_mb: 20, me: { key: 'flyknit\\nguyen.van.a', name: 'nguyen.van.a', department: '质检部' } })
      case 'share.parseLink': {
        const m = /(?:flyknit:\/\/share\/|\/s\/)([A-Za-z0-9_-]{16,40})/.exec(String(p.text ?? ''))
        return { id: m ? m[1] : null }
      }
      case 'share.directory': {
        const q = String(p.q ?? '').toLowerCase()
        return shareOk({
          people: mockDirectory.filter((x) => !q || (x.display + x.account + x.department).toLowerCase().includes(q)),
          departments: ['质检部', '生产部', '信息部'].filter((d) => !q || d.includes(q)).map((d) => ({ kind: 'department', key: d, display: d, department: d })),
        })
      }
      case 'share.create': {
        const conv = conversations.get(p.conversationId)
        const ids: string[] = p.messageIds ?? []
        const msgs = (messages.get(p.conversationId) ?? []).filter((m) => (m.role === 'user' || m.role === 'assistant') && m.content && (!ids.length || ids.includes(m.id)))
        if (!msgs.length) return { ok: false, message: '没有选中要分享的消息' }
        const id = mockShareId()
        mockShares.set(id, {
          id, title: p.title || conv?.title || '未命名对话', owner: 'nguyen.van.a', owner_department: '质检部', scope: 'invited', views: 0,
          role: 'owner', created_at: now(), updated_at: now(), conversation_id: p.conversationId,
          settings: { allow_outside: false, outside_managers_only: true, member_admin: 'manager' }, members: [],
          messages: msgs.map((m) => ({ role: m.role, content: m.content, at: m.createdAt })),
          expires_at: p.expiryDays ? new Date(Date.now() + p.expiryDays * 86400_000).toISOString() : null,
          files: p.attach
            ? msgs.flatMap((m) => m.attachments ?? []).map((a, i) => ({ id: String(i).padStart(32, 'f'), name: a.fileName, mime: 'application/octet-stream', size: a.size ?? 1024 }))
            : [],
        })
        return { ...shareOk(shareSummary(mockShares.get(id)!), id), files: { uploaded: (mockShares.get(id)!.files as MockShare[]).map((f) => f.name), skipped: [] } }
      }
      case 'share.mine':
        return shareOk([...mockShares.values()].filter((x) => x.role === 'owner').map(shareSummary))
      case 'share.inbox':
        return shareOk([...mockShares.values()].filter((x) => x.inbox).map(shareSummary))
      case 'share.open': {
        const x = mockShares.get(String(p.id))
        if (!x) return { ok: false, status: 404, message: '这条分享不存在或已经停止分享' }
        const canSee = x.role === 'owner' || x.role === 'manager' || x.settings.member_admin === 'reader'
        return shareOk({ ...shareSummary(x), messages: x.messages, settings: x.settings, files: x.files ?? [], members: canSee ? x.members : null, ...(x.role === 'owner' ? { conversation_id: x.conversation_id } : {}) }, x.id)
      }
      case 'share.patch': {
        const x = mockShares.get(String(p.id))
        if (!x) return { ok: false, message: '不存在' }
        if (p.scope === 'company' && !x.settings.allow_outside) return { ok: false, status: 403, message: '这条分享没有打开「允许分享到部门外」' }
        if (p.scope) x.scope = p.scope
        if (p.settings) Object.assign(x.settings, p.settings)
        if (typeof p.expiryDays === 'number') x.expires_at = p.expiryDays ? new Date(Date.now() + p.expiryDays * 86400_000).toISOString() : null
        return shareOk({ ...shareSummary(x), settings: x.settings })
      }
      case 'share.content': {
        const x = mockShares.get(String(p.id))
        const ids: string[] = p.messageIds ?? []
        if (x) x.messages = (messages.get(p.conversationId) ?? []).filter((m) => ids.includes(m.id)).map((m) => ({ role: m.role, content: m.content, at: m.createdAt }))
        return shareOk(x ? shareSummary(x) : null)
      }
      case 'share.addMember': {
        const x = mockShares.get(String(p.id))
        if (!x) return { ok: false, message: '不存在' }
        const found = x.members.find((m: MockShare) => m.kind === p.kind && m.key === p.key)
        if (found) found.role = p.role
        else x.members.push({ id: x.members.length + 1, kind: p.kind, key: p.key, role: p.role, display: p.kind === 'person' ? mockDirectory.find((d) => d.key === p.key)?.display ?? p.key : p.key })
        return shareOk(x.members)
      }
      case 'share.removeMember': {
        const x = mockShares.get(String(p.id))
        if (x) x.members = x.members.filter((m: MockShare) => m.id !== p.memberId)
        return shareOk(x?.members ?? [])
      }
      case 'share.image': {
        // 真宿主用 DevTools 协议截长图（MainWindow.CapturePageAsync）；开发预览里如果挂了 __fkCapture（Playwright 用）就照样截一次
        const h = Number(p.height ?? 0)
        if (h > 16000) return { ok: false, tooLong: true, message: '' }
        const hook = (window as unknown as { __fkCapture?: (w: number, h: number, s: number) => Promise<void> }).__fkCapture
        if (hook) await hook(Number(p.width), h, h * 2 <= 16000 ? 2 : 1)
        return p.action === 'copy' ? { ok: true, copied: true } : { ok: true, path: `C:\\Users\\nguyen.van.a\\Pictures\\${p.title}.png` }
      }
      case 'share.download':
        return { ok: true, path: `C:\\Users\\nguyen.van.a\\Downloads\\FlyknitBuddy 分享附件\\${p.name}` }
      case 'share.deleteFile': {
        const x = mockShares.get(String(p.id))
        if (x) x.files = (x.files ?? []).filter((f: MockShare) => f.id !== p.fileId)
        return shareOk(null)
      }
      case 'share.revoke':
        mockShares.delete(String(p.id))
        return shareOk(null)
      case 'share.copyToTask': {
        const x = mockShares.get(String(p.id))
        if (!x) return { ok: false, message: '这条分享不存在或已经停止分享' }
        const c = { ...[...conversations.values()][0], id: uid(), title: `${x.title}（${x.owner} 分享）`, mode: 'chat' as const, workspace: null, pinned: false, updatedAt: now(), messageCount: x.messages.length }
        conversations.set(c.id, c)
        messages.set(c.id, x.messages.map((m: MockShare) => ({ id: uid(), role: m.role, content: m.content, createdAt: now() })))
        return { ok: true, conversationId: c.id }
      }
      case 'review.get':
        return { ok: true, allowed: true, on: mockAutoReview }
      case 'review.set':
        mockAutoReview = Boolean(p.on)
        return { ok: true, allowed: true, on: mockAutoReview }
      case 'trust.get': {
        const ws = String(p.workspace ?? '')
        const root = /^[A-Za-z]:\\?$/.test(ws)
        return { allowed: true, trusted: mockTrusted.has(ws.toLowerCase()), reason: root ? '磁盘根目录不能设为 AI 专用，请在里面新建一个文件夹专门给 AI 用' : '' }
      }
      case 'trust.set': {
        const ws = String(p.workspace ?? '').toLowerCase()
        if (p.trusted) mockTrusted.add(ws)
        else mockTrusted.delete(ws)
        return { ok: true, message: '', trusted: !!p.trusted }
      }
      case 'project.list':
        // 返回副本：和真实宿主一样每次都是新数据（同一批对象改了属性，界面察觉不到）
        return JSON.parse(JSON.stringify(mockProjects.slice().sort((a, b) => b.openedAt.localeCompare(a.openedAt))))
      case 'project.create': {
        const name = String(p.name ?? '').trim()
        if (!name) return { ok: false, message: '项目名不能为空' }
        if (/[\\/:*?"<>|]/.test(name) && !p.path) return { ok: false, message: '项目名要用作文件夹名，不能带 \\ / : * ? " < > | 这些字符' }
        const path = p.path ? String(p.path) : String(p.parent).replace(/[\\/]+$/, '') + '\\' + name
        if (mockProjects.some((x) => x.path.toLowerCase() === path.toLowerCase())) return { ok: false, message: '这个文件夹已经是一个项目了' }
        const id = 'pj_' + uid().slice(0, 8)
        mockProjects.push({ id, name, path, goal: String(p.goal ?? ''), notes: String(p.notes ?? ''), createdAt: now(), openedAt: now(), exists: true })
        return { ok: true, message: '', id, path }
      }
      case 'project.update': {
        const x = mockProjects.find((y) => y.id === p.id)
        if (!x) return { ok: false, message: '项目不存在' }
        if (typeof p.name === 'string') x.name = p.name.trim()
        if (typeof p.goal === 'string') x.goal = p.goal.trim()
        if (typeof p.notes === 'string') x.notes = p.notes.trim()
        return { ok: true, message: '' }
      }
      case 'project.remove': {
        const i = mockProjects.findIndex((y) => y.id === p.id)
        if (i >= 0) mockProjects.splice(i, 1)
        return { ok: i >= 0 }
      }
      case 'project.addReference': {
        const x = mockProjects.find((y) => y.id === p.id) as (typeof mockProjects)[number] & { references?: { path: string; primary: boolean; exists: boolean }[] }
        if (!x) return { ok: false, message: '项目不存在' }
        const refs = (x.references ??= [])
        const path = String(p.path ?? ['D:\\设计规范\\Web 组件库', 'D:\\样例\\教师工作台', 'E:\\模板\\报表'][refs.length % 3])
        if (refs.some((r) => r.path === path)) return { ok: false, message: '这个文件夹已经加过了' }
        refs.push({ path, primary: refs.length === 0, exists: true })
        return { ok: true, message: '', path }
      }
      case 'project.removeReference': {
        const x = mockProjects.find((y) => y.id === p.id) as { references?: { path: string; primary: boolean }[] } | undefined
        if (x?.references) {
          x.references = x.references.filter((r) => r.path !== p.path)
          if (x.references.length && !x.references.some((r) => r.primary)) x.references[0].primary = true
        }
        return { ok: true }
      }
      case 'project.removeMemory': {
        const x = mockProjects.find((y) => y.id === p.id) as { memories?: { id: string }[] } | undefined
        if (x?.memories) x.memories = x.memories.filter((m) => m.id !== p.memoryId)
        return { ok: true }
      }
      case 'project.setPrimaryReference': {
        const x = mockProjects.find((y) => y.id === p.id) as { references?: { path: string; primary: boolean }[] } | undefined
        for (const r of x?.references ?? []) r.primary = r.path === p.path
        return { ok: true }
      }
      case 'project.open': {
        const x = mockProjects.find((y) => y.id === p.id)
        if (x) x.openedAt = now()
        return { ok: !!x }
      }
      case 'workspaces.list':
        return workspaces
      case 'workspaces.add': {
        const path = p.path ?? 'E:\\生产报表'
        if (!workspaces.some((w) => w.path === path)) workspaces.push({ path, name: path.split('\\').pop()!, exists: true, isDefault: false })
        return path
      }
      case 'workspaces.remove':
        workspaces.splice(workspaces.findIndex((w) => w.path === p.path && !w.isDefault) >>> 0, 1)
        return workspaces
      case 'workspaces.reorder': {
        const order = (p.paths as string[]).map((x) => workspaces.find((w) => w.path === x)!).filter(Boolean)
        workspaces.splice(0, workspaces.length, ...order, ...workspaces.filter((w) => !order.includes(w)))
        return workspaces
      }
      case 'conversations.reorder':
        ;(p.ids as string[]).forEach((id, i) => {
          const c = conversations.get(id)
          if (c) c.sortOrder = i
        })
        return
      case 'settings.setDefaultWorkspace':
        defaultWorkspace = p.path
        return
      case 'conversation.setWorkspace':
        conversations.get(p.id)!.workspace = p.path
        return
      case 'conversation.setPermission':
        conversations.get(p.id)!.permission = p.permission
        return
      case 'approvals.list':
        return approvals
      case 'approvals.revoke':
        approvals.splice(approvals.findIndex((a) => a.id === p.id) >>> 0, 1)
        return
      case 'approvals.clear':
        approvals.length = 0
        return
      case 'message.feedback':
        for (const list of messages.values()) for (const m of list) if (m.id === p.id) m.feedback = p.value
        return
      case 'chat.regenerate': {
        const list = messages.get(p.conversationId)!
        let i = list.length - 1
        while (i >= 0 && list[i].role !== 'user') i--
        const user = list[i]
        list.splice(i + 1)
        void reply(conversations.get(p.conversationId)!, user.content, user.attachments ?? [], user.id, false)
        return
      }
      case 'chat.edit': {
        const list = messages.get(p.conversationId)!
        const i = list.findIndex((m) => m.id === p.messageId)
        const attachments = list[i]?.attachments ?? []
        if (i >= 0) list.splice(i)
        void reply(conversations.get(p.conversationId)!, p.text, attachments, p.newMessageId)
        return
      }
      case 'models.list':
        return [
          { id: 1, name: 'Qwen3.5-397B', model: 'qwen3.5-397b', provider: '内部模型', supportsTools: true, supportsVision: false },
          { id: 2, name: 'qwen3.8-max', model: 'qwen3.8-max', provider: '阿里云百炼', supportsTools: true, supportsVision: false },
          { id: 3, name: 'qwen-plus', model: 'qwen-plus', provider: '阿里云百炼', supportsTools: true, supportsVision: false },
          { id: 4, name: 'qwen-vl-max', model: 'qwen-vl-max', provider: '阿里云百炼', supportsTools: true, supportsVision: true },
        ]
      case 'skills.list':
        return skills
      case 'skills.setEnabled': {
        const s = skills.find((x) => x.name === p.name)!
        if (s.required && !p.enabled) return { ok: false, message: '这是企业要求安装的技能，不能停用', skills }
        s.enabled = p.enabled
        return { ok: true, message: '', skills }
      }
      case 'skills.uninstall': {
        const s = skills.find((x) => x.name === p.name)!
        if (s.organization) return { ok: false, message: '企业下发的技能不能卸载', skills }
        skills = skills.filter((x) => x.name !== p.name)
        return { ok: true, message: `已卸载 ${p.name}`, skills }
      }
      case 'skills.install':
      case 'skills.installFolder':
      case 'skills.installFromUrl':
      case 'skills.installFromLibrary': {
        await sleep(900)
        const name = p.name ?? 'pdf-toolkit'
        const lib0 = libraryItems.find((x) => x.name === name)
        if (lib0?.updatable) lib0.updatable = false
        if (!skills.some((x) => x.name === name)) {
          skills = [...skills, makeSkill(name, lib0?.description ?? 'PDF 合并、拆分、提取文字和表格', { version: '2.0.1', origin: p.url ?? '公司技能库', scripts: ['scripts/merge.py'] })]
          const lib = libraryItems.find((x) => x.name === name)
          if (lib) lib.installed = true
        }
        return { ok: true, installed: [name], messages: [`已安装技能 ${name}`], warnings: ['包含 1 个脚本，运行时仍会按权限逐条确认'], skills }
      }
      case 'mcp.list':
        await sleep(200)
        return mcpVendors
      // 员工自己添加的连接器（开发预览：存在内存里，同时出现在连接器列表）
      case 'mcp.mine.list':
        return { enabled: true, max: 20, items: myConnectors }
      case 'mcp.mine.save': {
        const body = p.connector as UserConnectorInput
        if (!/^https:\/\//.test(body.url) && !/^http:\/\/(localhost|10\.|192\.168\.)/.test(body.url)) return { ok: false, message: '公网上的服务必须用 https://，http 会把你的密钥明文传出去' }
        const id = (p.id as string) || `my-${(body.name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'server').slice(0, 28)}-${Math.random().toString(16).slice(2, 6)}`
        const item: UserConnector = { ...body, id, createdAt: now(), updatedAt: now() }
        const i = myConnectors.findIndex((x) => x.id === id)
        if (i >= 0) myConnectors[i] = item
        else myConnectors.push(item)
        const vendor = mcpVendor(id, body.name, body.description ?? '', {
          sourceType: 'user', category: body.category ?? '', homepage: body.homepage ?? '', icon: body.icon ?? '', auth: body.auth, transport: body.transport,
          fields: body.fields.map((f) => ({ ...f, placeholder: f.placeholder ?? '', help: f.help ?? '', preset: false, hasValue: false, value: '' })),
          needsInput: body.fields.filter((f) => f.required).map((f) => f.key),
        })
        const j = mcpVendors.findIndex((x) => x.id === id)
        if (j >= 0) mcpVendors[j] = vendor
        else mcpVendors.push(vendor)
        return { ok: true, message: '', connector: item }
      }
      case 'mcp.mine.delete': {
        const i = myConnectors.findIndex((x) => x.id === p.id)
        if (i >= 0) myConnectors.splice(i, 1)
        const j = mcpVendors.findIndex((x) => x.id === p.id)
        if (j >= 0) mcpVendors.splice(j, 1)
        return { ok: true, message: '' }
      }
      case 'mcp.mine.search': {
        await sleep(500)
        const q = String(p.q ?? '').toLowerCase()
        return mockRegistry.filter((r) => !q || `${r.name} ${r.title} ${r.description}`.toLowerCase().includes(q))
      }
      case 'mcp.mine.registry': {
        await sleep(400)
        const r = mockRegistry.find((x) => x.name === p.name)!
        return {
          name: r.title, description: r.description, homepage: r.homepage, icon: '', transport: r.transport,
          url: `https://mcp.${r.name.split('/')[0].split('.').reverse().join('.')}/${r.transport === 'sse' ? 'sse' : 'mcp'}`,
          headers: r.needsKey ? { Authorization: 'Bearer ${API_KEY}' } : {}, auth: r.needsKey ? 'fields' : 'none',
          fields: r.needsKey ? [{ key: 'API_KEY', label: 'API Key', secret: true, required: true }] : [], source: 'registry', registryName: r.name,
        }
      }
      case 'mcp.connect': {
        const v = mcpVendors.find((x) => x.id === p.id)!
        const filled = Object.values((p.values ?? {}) as Record<string, string>).some((x) => x)
        if (v.fields.some((f) => f.required && !f.hasValue) && !filled) {
          return { ok: false, message: '请先填写：API Key', vendor: v }
        }
        v.status = v.auth === 'oauth' ? 'authorizing' : 'connecting'
        emit({ type: 'mcp.changed', id: v.id, vendor: { ...v } })
        await sleep(v.auth === 'oauth' ? 2500 : 900)
        for (const f of v.fields) if (filled) f.hasValue = true
        Object.assign(v, {
          status: 'connected', enabled: true, error: '', needsInput: [], connectedAt: now(), transportUsed: v.transport,
          tools: [
            { name: 'create_sheet', title: '新建在线表格', description: '新建一个在线表格并写入数据', readOnly: false },
            { name: 'search_docs', title: '搜索文档', description: '按标题和内容搜索文档', readOnly: true },
            { name: 'read_doc', title: '读取文档', description: '读取文档正文', readOnly: true },
          ],
        })
        return { ok: true, message: '', vendor: { ...v } }
      }
      case 'mcp.cancel':
        return
      case 'mcp.openLog':
        return false
      case 'mcp.disconnect': {
        const v = mcpVendors.find((x) => x.id === p.id)!
        Object.assign(v, { status: 'disconnected', enabled: false, tools: [], connectedAt: null })
        if (p.forget) for (const f of v.fields) f.hasValue = false
        return { ...v }
      }
      case 'skills.library':
        await sleep(500)
        return libraryItems
      // 朗读：?tts=1 时模拟服务端配了朗读模型（返回静音音频）
      // 语音对话（features/voice）：模拟听到一句话（有 ?voiceoff 时当没开）
      case 'voice.status':
        // ?voicenomic：没找到麦克风（浮层打开后显示原因）
        return { enabled: !new URLSearchParams(location.search).has('voiceoff'), configured: true, leftSeconds: 3600, mic: !new URLSearchParams(location.search).has('voicenomic'), prefs: voicePrefsView() }
      case 'voice.prefs':
        voicePrefs.wake = !!p.wake
        voicePrefs.bargeIn = !!p.bargeIn
        return voicePrefsView()
      case 'voice.quick':
        return { quick: /^(打开|点|点击|往下翻|往上翻)/.test(String(p.text ?? '')) }
      case 'voice.confirmable': {
        const ok = new URLSearchParams(location.search).has('voiceconfirm') && confirmCards.has(p.requestId)
        if (ok) voiceNext = '确认'
        return { voice: ok, reason: ok ? '' : 'disabled' }
      }
      case 'voice.confirm': {
        const card = confirmCards.get(p.requestId)
        if (!card || !confirmWaiters.has(p.requestId)) return { ok: false, answer: '', reason: 'gone' }
        const text = String(p.text ?? '').replace(/[。.!！,，\s]/g, '')
        const answer = /^(确认|确定|好的?|可以|yes|ok)$/i.test(text) ? 'yes' : /^(取消|不要?|算了|no|cancel)$/i.test(text) ? 'no' : 'none'
        if (answer === 'none') return { ok: true, answer, reason: '' }
        confirmWaiters.get(p.requestId)?.(answer === 'yes' ? 'allowOnce' : 'reject')
        confirmWaiters.delete(p.requestId)
        emit({ type: 'tool.confirmResolved', conversationId: card.conversationId, callId: card.callId, choice: answer === 'yes' ? 'allow' : 'reject' })
        return { ok: true, answer, reason: '' }
      }
      case 'voice.monitor':
        // ?bargein：AI 念了一会儿，模拟员工开口打断
        clearTimeout(bargeTimer)
        // ?bargefalse：像有人开口，其实是回声：先暂停，2 秒后宿主判定误打断，接着念
        if (p.on && new URLSearchParams(location.search).has('bargefalse') && !bargedOnce) {
          bargeTimer = window.setTimeout(() => {
            bargedOnce = true
            const turn = ++voiceTurn
            emit({ type: 'voice.bargein', turn, candidate: true } as HostEvent)
            window.setTimeout(() => emit({ type: 'voice.bargein.false', turn } as HostEvent), 2000)
          }, 500)
        }
        if (p.on && new URLSearchParams(location.search).has('bargein') && !bargedOnce) {
          bargeTimer = window.setTimeout(() => {
            bargedOnce = true
            const turn = ++voiceTurn
            // 先是疑似打断（AI 暂停），识别出员工的话才确认
            emit({ type: 'voice.bargein', turn, candidate: true } as HostEvent)
            window.setTimeout(() => {
              emit({ type: 'voice.bargein.confirm', turn } as HostEvent)
              hearVoice(turn, '等一下，先只整理九月的')
            }, 400)
          }, 500)
        }
        return { ok: true }
      case 'voice.listen': {
        const turn = ++voiceTurn
        const lines = ['帮我把这些日报按月份整理好', '今天车间三号线的产量是多少', '谢谢，没有了']
        const said = voiceNext || lines[(turn - 1) % lines.length]
        voiceNext = ''
        hearVoice(turn, said)
        return { ok: true, turn, kind: '', message: '' }
      }
      case 'voice.commit':
      case 'voice.cancel':
        if (method === 'voice.cancel') {
          voiceTurn++
          clearInterval(voiceTimer)
        }
        return { ok: true }
      case 'voice.session':
      case 'voice.speech':
        return { ok: true }
      case 'meeting.status':
        return { supported: true, enabled: true, configured: true, dailyMinutes: 240, leftSeconds: 13200, mic: true, system: true, state: meetingLive, reminder: meetingReminder, templates: ['general', 'production', 'quality', 'customer', 'training', 'interview'] }
      case 'meeting.start': {
        await sleep(500)
        const now = new Date()
        meetingLive = {
          active: true, id: 'm' + now.getTime(), title: `${now.getMonth() + 1}月${now.getDate()}日 ${String(now.getHours()).padStart(2, '0')}:${String(now.getMinutes()).padStart(2, '0')}`,
          status: 'recording', startedAt: now.toISOString(), elapsedMs: 0, language: p.language, mic: !!p.mic, system: !!p.system,
          notes: '', segments: [], partial: '', asr: 'live', asrMessage: '',
        }
        clearInterval(meetingTimer)
        meetingTimer = window.setInterval(meetingTick, 100)
        return { ok: true, state: { ...meetingLive } }
      }
      case 'meeting.pause':
        if (meetingLive) meetingLive.status = 'paused'
        return { ok: true, state: { ...meetingLive } }
      case 'meeting.resume':
        if (meetingLive) meetingLive.status = 'recording'
        return { ok: true, state: { ...meetingLive } }
      case 'meeting.sources':
        Object.assign(meetingLive, { mic: !!p.mic, system: !!p.system })
        return { ok: true, state: { ...meetingLive } }
      case 'meeting.notes':
        if (meetingLive) meetingLive.notes = p.text
        return { ok: true }
      case 'meeting.stop': {
        await sleep(600)
        clearInterval(meetingTimer)
        const m = meetingLive
        meetingLive = null
        const chars = m.segments.reduce((n: number, x: any) => n + x.text.length, 0)
        const dir = `C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\meetings\\${m.id}`
        meetingSegments[m.id] = m.segments
        meetingHistory.unshift({ id: m.id, title: m.title, startedAt: m.startedAt, durationMs: m.elapsedMs, chars, conversationId: null, audioPath: dir + '\\audio.wav', transcriptPath: dir + '\\transcript.txt' })
        return { ok: true, id: m.id, title: m.title, durationMs: m.elapsedMs, chars, segments: m.segments.length, transcriptPath: dir + '\\transcript.txt', audioPath: dir + '\\audio.wav' }
      }
      case 'meeting.list':
        return meetingHistory
      case 'meeting.get': {
        const h = meetingHistory.find((x) => x.id === p.id)
        if (!h) return { ok: false, kind: 'not_found', message: '找不到这条录音纪要' }
        const ed = meetingEdits[h.id] ?? (meetingEdits[h.id] = { notes: '张经理周五前确认物料', summary: '', attachments: [] })
        return { ok: true, ...h, language: 'zh-CN', template: meetingTemplates[h.id] ?? 'general', ...ed, segments: meetingSegments[h.id] ?? [] }
      }
      case 'meeting.update': {
        const h = meetingHistory.find((x) => x.id === p.id)
        if (!h) return { ok: false, kind: 'not_found', message: '找不到这条录音纪要' }
        const ed = meetingEdits[h.id] ?? (meetingEdits[h.id] = { notes: '', summary: '', attachments: [] })
        if (typeof p.title === 'string') {
          if (!p.title.trim()) return { ok: false, kind: 'bad_request', message: '标题不能为空' }
          h.title = p.title.trim().slice(0, 100)
        }
        if (typeof p.notes === 'string') ed.notes = p.notes
        if (typeof p.summary === 'string') ed.summary = p.summary
        return { ok: true, title: h.title, notes: ed.notes, summary: ed.summary }
      }
      case 'meeting.attach': {
        const ed = meetingEdits[p.id] ?? (meetingEdits[p.id] = { notes: '', summary: '', attachments: [] })
        const added: string[] = []
        for (const path of p.paths as string[]) {
          const name = path.split(/[\\/]/).pop() ?? path
          let n = name
          for (let i = 2; ed.attachments.some((a) => a.name === n); i++) n = name.replace(/(\.[^.]*)?$/, ` (${i})$1`)
          ed.attachments.push({ name: n, size: 284000, addedAt: new Date().toISOString(), path: `C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\meetings\\${p.id}\\attachments\\${n}` })
          added.push(n)
        }
        return { ok: true, added, errors: [], message: '', attachments: ed.attachments }
      }
      case 'meeting.detach': {
        const ed = meetingEdits[p.id]
        if (!ed?.attachments.some((a) => a.name === p.name)) return { ok: false, kind: 'not_found', message: '找不到这个附件' }
        ed.attachments = ed.attachments.filter((a) => a.name !== p.name)
        return { ok: true, attachments: ed.attachments }
      }
      case 'meeting.translate': {
        await sleep(400)
        const seg = (meetingLive?.id === p.id ? meetingLive.segments : meetingSegments[p.id] ?? [])[p.index]
        if (!seg) return { ok: false, kind: 'not_found', message: '找不到这一句' }
        const text = `[${p.target}] ${seg.text}`
        seg.translations = { ...(seg.translations ?? {}), [p.target]: text }
        return { ok: true, text }
      }
      case 'meeting.retemplate': {
        const h = meetingHistory.find((x) => x.id === p.id)
        if (!h) return { ok: false, kind: 'not_found', message: '找不到这条录音纪要' }
        meetingTemplates[h.id] = p.template
        return { ok: true, transcriptPath: h.transcriptPath, chars: h.chars, title: h.title, templateName: p.template }
      }
      case 'meeting.reminder':
        if (typeof p.on === 'boolean') meetingReminder = p.on
        return { ok: true, on: meetingReminder }
      case 'meeting.delete': {
        const ids: string[] = p.ids ?? []
        if (meetingLive && ids.includes(meetingLive.id)) return { ok: false, kind: 'busy', message: '这场还在录，结束后再删' }
        const before = meetingHistory.length
        for (let i = meetingHistory.length - 1; i >= 0; i--) if (ids.includes(meetingHistory[i].id)) meetingHistory.splice(i, 1)
        return { ok: true, deleted: before - meetingHistory.length }
      }
      case 'meeting.export': {
        // 浏览器里没有「另存为」：假装存到了下载目录
        const ext = p?.format === 'txt' ? 'txt' : 'docx'
        return { ok: true, cancelled: false, message: '', path: `C:\\Users\\me\\Downloads\\会议纪要.${ext}` }
      }
      case 'meeting.group': {
        const group = String(p.group ?? '').trim().replace(/\s+/g, ' ').slice(0, 30)
        let changed = 0
        for (const h of meetingHistory) if ((p.ids ?? []).includes(h.id)) ((h.group = group), changed++)
        return { ok: true, changed, group }
      }
      case 'meeting.link': {
        const h = meetingHistory.find((x) => x.id === p.id)
        if (h) h.conversationId = p.conversationId
        return { ok: true }
      }
      case 'search.conversations': {
        const q = String(p.query || '').toLowerCase()
        return [...conversations.values()]
          .filter((c) => !c.deletedAt && c.title.toLowerCase().includes(q))
          .map((c) => ({ id: c.id, title: c.title, mode: c.mode, workspace: c.workspace, expertId: c.expertId ?? null, updatedAt: c.updatedAt, snippet: '' }))
      }
      // 演示一遍（features/demo）：开始后每隔一会儿报一步，含一个密码框
      case 'demo.status':
        return {
          allowed: true,
          recording: !!demoTimer,
          paused: demoPaused,
          source: demoTimer ? 'browser' : '',
          title: '',
          elapsedSeconds: demoTimer ? Math.round((Date.now() - demoStartedAt) / 1000) : 0,
          maxSeconds: 1800,
          steps: demoSteps,
          sources: ['browser', 'desktop'],
        }
      case 'demo.start': {
        if (demoTimer) return { ok: false, error: 'busy' }
        demoSteps = []
        const src = String(p.source)
        const script = [
          { kind: 'open', label: '', url: 'https://erp.example.com/login', title: 'ERP 登录' },
          { kind: 'input', label: '用户名', role: 'textbox', value: 'zhangsan' },
          { kind: 'input', label: '密码', role: 'textbox', value: null, sensitive: true },
          { kind: 'click', label: '登录', role: 'button' },
          { kind: 'click', label: '订单查询', role: 'link' },
          { kind: 'select', label: '时间范围', role: 'combobox', value: '本周' },
          { kind: 'click', label: '导出 Excel', role: 'button' },
        ]
        if (src === 'desktop') await sleep(3000) // 宿主倒数 3 秒
        let i = 0
        demoPaused = false
        demoStartedAt = Date.now()
        emit({ type: 'demo.state', recording: true, paused: false, source: src, title: String(p.title ?? ''), reason: null } as unknown as HostEvent)
        demoTimer = window.setInterval(() => {
          if (demoPaused) return
          const x = script[i++]
          if (!x) return
          const step = { id: i, source: src, role: '', value: null, sensitive: false, url: '', title: '', app: src === 'desktop' ? 'ERP 客户端' : '', ...x }
          demoSteps.push(step)
          emit({ type: 'demo.step', step } as unknown as HostEvent)
        }, 900)
        return { ok: true }
      }
      case 'demo.pause':
        if (!demoTimer) return { ok: false, paused: false }
        demoPaused = !!p.paused
        emit({ type: 'demo.state', recording: true, paused: demoPaused, source: 'browser', title: '', reason: null } as unknown as HostEvent)
        return { ok: true, paused: demoPaused }
      case 'demo.undo': {
        const last = demoTimer ? demoSteps.pop() : undefined
        if (last) emit({ type: 'demo.removed', id: last.id } as unknown as HostEvent)
        return { ok: true, removed: last ? (last.id as number) : null }
      }
      case 'demo.stop':
      case 'demo.cancel':
        demoPaused = false
        clearInterval(demoTimer)
        demoTimer = 0
        if (method === 'demo.cancel') demoSteps = []
        return { ok: true, steps: demoSteps, dropped: 0 }
      case 'demo.draft': {
        await sleep(800)
        const steps = p.steps as { kind: string; label: string; value: string | null; sensitive: boolean }[]
        const title = String(p.title || '查本周订单')
        const lines = steps.map((x, n) => `${n + 1}. ${x.kind} ${x.label}${x.sensitive ? '（员工自己填）' : x.value ? `：${x.value}` : ''}`)
        return {
          ok: true,
          polished: !!p.polish,
          draft: {
            name: 'demo-20261209-1030',
            title,
            description: `${title}时使用`,
            body: `# ${title}\n\n${lines.join('\n')}\n\n每一步照常确认；标了「员工自己填」的让员工自己输入。`,
            shortcutName: title.slice(0, 12),
            shortcutTemplate: `按我演示过的步骤${title}：\n${lines.join('\n')}`,
          },
        }
      }
      case 'demo.saveSkill':
        // 存成待验证的技能，试跑后员工可以转正
        if (!memory.skills.some((x) => x.name === p.name))
          memory.skills.push({ name: String(p.name), description: String(p.description), path: '', status: 'candidate' as const, version: 1, uses: 0, successes: 0, failures: 0 })
        return { ok: true, name: p.name, error: null }
      case 'demo.saveShortcut':
        return { ok: true, error: null }
      case 'snapshot.status':
        return { enabled: new URLSearchParams(location.search).has('snapshots') }
      case 'snapshot.list':
        return [
          { id: 'b'.repeat(40), at: new Date().toISOString(), label: '这一轮开始前：把登录页改成新样式', conversationId: '' },
          { id: 'a'.repeat(40), at: new Date(Date.now() - 3600_000).toISOString(), label: '这一轮开始前：加单元测试', conversationId: '' },
        ]
      case 'snapshot.restore':
        return { ok: true, message: '已恢复', restored: 3, keptNewFiles: ['src/new.ts'], beforeRestore: 'c'.repeat(40) }
      case 'snapshot.clear':
        return { ok: true }
      case 'outcomes.status':
        return { enabled: true, reasons: ['wrong', 'incomplete', 'misunderstood', 'slow', 'unsafe', 'other'] }
      case 'outcomes.rate':
        return null
      case 'readAloud.status':
        return { enabled: new URLSearchParams(location.search).has('tts'), languages: ['zh', 'en'] }
      case 'readAloud.synthesize': {
        // 模拟环境：每段回一段 2 秒的静音 WAV，用来看朗读按钮的音波动画
        await sleep(600)
        const rate = 8000
        const n = rate * 2
        const buf = new ArrayBuffer(44 + n)
        const v = new DataView(buf)
        const w = (o: number, t: string) => [...t].forEach((c, i) => v.setUint8(o + i, c.charCodeAt(0)))
        w(0, 'RIFF'); v.setUint32(4, 36 + n, true); w(8, 'WAVE'); w(12, 'fmt ')
        v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 1, true)
        v.setUint32(24, rate, true); v.setUint32(28, rate, true); v.setUint16(32, 1, true); v.setUint16(34, 8, true)
        w(36, 'data'); v.setUint32(40, n, true)
        for (let i = 0; i < n; i++) v.setUint8(44 + i, 128)
        let bin = ''
        new Uint8Array(buf).forEach((b) => (bin += String.fromCharCode(b)))
        return { ok: true, mime: 'audio/wav', data: btoa(bin) }
      }
      case 'skills.suites':
        await sleep(300)
        return suiteItems
      case 'conversation.setModel':
        conversations.get(p.id)!.modelId = p.modelId
        return
      case 'settings.setDefaultModel':
        return
      case 'update.state':
        return mockUpdate
      case 'update.apply':
        return { ok: true, message: '' }
      case 'update.check':
        // 浏览器里调试更新条：?update=ready 或 ?update=needsit
        await sleep(800)
        if (mockUpdate.stage === 'ready') return { outcome: 'ready', version: mockUpdate.version, current: '0.3.0', message: '' }
        if (mockUpdate.stage === 'needsIt') return { outcome: 'needsIt', version: mockUpdate.version, current: '0.3.0', message: '' }
        return { outcome: 'upToDate', version: '', current: '0.3.0', message: '' }
      case 'account.logout':
        await sleep(800)
        location.reload()
        return
      case 'network.last':
        return lastNetwork
      case 'network.diagnose': {
        await sleep(2500)
        // ?net=fail 看失败的样子
        const fail = new URLSearchParams(location.search).get('net') === 'fail'
        lastNetwork = {
          at: new Date().toISOString(),
          endpoint: 'http://10.0.0.5:8000',
          host: '10.0.0.5',
          port: 8000,
          scheme: 'HTTP',
          proxyMode: 'system',
          proxyUrl: '',
          overall: fail ? 'fail' : 'warn',
          checks: [
            { id: 'proxy', status: 'pass', code: 'noProxy', value: 'No Proxy', ms: null, error: '' },
            { id: 'hosts', status: 'pass', code: 'ipLiteral', value: '10.0.0.5', ms: null, error: '' },
            { id: 'dns', status: 'pass', code: 'ipLiteral', value: '10.0.0.5', ms: null, error: '' },
            fail
              ? { id: 'http', status: 'fail', code: 'httpError', value: '', ms: 8002, error: 'timeout' }
              : { id: 'http', status: 'pass', code: 'httpOk', value: '200', ms: 141, error: '' },
            fail
              ? { id: 'auth', status: 'skip', code: 'skipped', value: '', ms: null, error: '' }
              : { id: 'auth', status: 'pass', code: 'authOk', value: '200', ms: 38, error: '' },
            fail
              ? { id: 'tcp', status: 'fail', code: 'tcpFail', value: '10.0.0.5:8000', ms: 8001, error: '由于目标计算机积极拒绝，无法连接。' }
              : { id: 'tcp', status: 'pass', code: 'tcpOk', value: '10.0.0.5:8000', ms: 20, error: '' },
            { id: 'loss', status: 'warn', code: 'icmpBlocked', value: '100%', ms: 6012, error: '' },
          ],
          reportPath: 'C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\logs\\network\\network-diagnostics-20261010-084030-754.txt',
          reportDir: 'C:\\Users\\nguyen\\AppData\\Roaming\\Flyknit\\logs\\network',
        }
        return lastNetwork
      }
      case 'network.openReports':
      case 'network.revealReport':
        return
      case 'network.exportReport':
        return { ok: true, path: 'C:\\Users\\nguyen\\Desktop\\network-diagnostics.txt' }
      case 'feedback.submit':
        await sleep(900)
        console.info('[mock] 反馈', { ...p, images: (p.images as string[]).map((u) => `${u.length} chars`) })
        return { ok: true, message: '' }
      case 'legal.get':
        await sleep(300)
        return {
          title: '隐私政策',
          content: '# 隐私政策\n\n## 一、我们收集哪些信息\n\n- 设备信息：计算机名、Windows 账号、系统版本\n- 你主动提交的反馈内容、截图和日志\n\n## 二、我们如何使用\n\n仅用于排查问题、改进产品，不会用于其他目的。',
        }
      case 'settings.setLanguage':
        language = p.language
        return
      case 'conversations.list': {
        const q = String(p.query || '').toLowerCase()
        return [...conversations.values()]
          .filter((c) => (p.trash ? c.deletedAt : !c.deletedAt))
          .filter((c) => !q || c.title.toLowerCase().includes(q))
          .sort((a, b) => Number(b.pinned) - Number(a.pinned) || b.updatedAt.localeCompare(a.updatedAt))
          .map((c) => ({ ...c }))
      }
      case 'prompt.enhance':
        await sleep(900)
        return {
          text:
            p.mode === 'agent'
              ? `${p.text}\n\n要求：\n1. 先列出要处理的文件，确认无误后再动手\n2. 结果整理成一张 Excel 表，放在工作区\n3. 如果有不确定的地方，请先问我`
              : `${p.text}\n\n请分条回答，先给结论，再说明原因。`,
        }
      case 'experts.list':
        return mockExperts.map((e) => ({ ...e }))
      case 'team.planAnswer':
        confirmWaiters.get(p.requestId)?.(JSON.stringify({ action: p.action, removed: p.removed ?? [], text: p.text ?? '' }))
        confirmWaiters.delete(p.requestId)
        return true
      case 'team.stopMember':
        return true
      case 'team.run':
        return mockTeamRuns[p.conversationId] ?? null
      case 'team.rate': {
        const r = mockTeamRuns[p.conversationId]
        if (!r || r.runId !== p.runId) return null
        r.rating = p.rating
        r.feedback = p.rating ? String(p.feedback ?? '').slice(0, 200) : ''
        return { ...r }
      }
      case 'team.notes':
        return [...(mockNotes[p.teamId] ?? [])]
      case 'team.addNote': {
        if (/密码|password|token/i.test(p.text)) throw new Error('经验里有密码，不能记')
        const note: TeamNote = { id: 'tn_' + uid().slice(0, 6), team_id: p.teamId, text: p.text, kind: p.kind, source: 'employee', author: 'nguyen.van.a', created_at: now(), deletable: true }
        mockNotes[p.teamId] = [note, ...(mockNotes[p.teamId] ?? [])]
        return note
      }
      case 'team.deleteNote':
        mockNotes[p.teamId] = (mockNotes[p.teamId] ?? []).filter((n) => n.id !== p.noteId)
        return
      case 'homeScenes.list':
        return { enabled: true, scenes: mockHomeScenes.map((x) => ({ ...x })), weekly_report: true, workflow_hints: true, personal_assets: true }
      case 'insights.weekly':
        return { report: mockWeekly(Number(p.offset ?? -1)), seen: Number(p.offset ?? -1) === -1 && mockWeeklySeen }
      case 'insights.weeklySeen':
        mockWeeklySeen = true
        return true
      case 'insights.hint':
        if (mockHintsOff || mockHinted.has(p.conversationId)) return null
        mockHinted.add(p.conversationId)
        return { reason: 'repeat', times: 3, title: '整理本周出货表', prompt: '把这周的出货明细整理成汇总表，按客户分组', cadence: 'weekly', skill: '表格整理', canSchedule: true }
      case 'assets.templates':
        return mockTemplates.map((x) => ({ ...x }))
      case 'assets.saveTemplate': {
        const fileName = String(p.path).split(/[\\/]/).pop() ?? 'file'
        const tpl: AssetTemplate = { id: 'tpl_' + uid().slice(0, 6), name: p.name || fileName, usage: p.usage ?? '', fileName, kind: 'document', size: 20000, libraryItemId: 'lib_' + uid().slice(0, 4), createdAt: now(), usedCount: 0, lastUsedAt: null, exists: true }
        mockTemplates.unshift(tpl)
        return { ok: true, message: '', template: tpl }
      }
      case 'assets.updateTemplate': {
        const x = mockTemplates.find((y) => y.id === p.id)
        if (x) Object.assign(x, { name: p.name, usage: p.usage })
        return !!x
      }
      case 'assets.deleteTemplate': {
        const i = mockTemplates.findIndex((y) => y.id === p.id)
        if (i >= 0) mockTemplates.splice(i, 1)
        return i >= 0
      }
      case 'assets.useTemplate': {
        const x = mockTemplates.find((y) => y.id === p.id)
        if (!x) return null
        x.usedCount++
        return { template: { ...x }, attachment: { fileName: x.fileName, localPath: `C:\\Users\\demo\\AppData\\Roaming\\Flyknit\\library\\files\\${x.fileName}`, mime: 'application/octet-stream', size: x.size } }
      }
      case 'insights.hintsOff':
        mockHintsOff = true
        return true
      case 'homeScenes.use': {
        const x = mockHomeScenes.find((y) => y.id === p.id)
        return !!x
      }
      case 'notices.status':
        return { supported: true, unread: noticeUnread() }
      case 'notices.list':
        return { items: mockNotices.map((n) => ({ ...n, body_html: '' })), unread: noticeUnread() }
      case 'notices.get': {
        fillNoticeBodies()
        const n = mockNotices.find((x) => x.id === p.id)
        return n ? { ...n } : null
      }
      case 'notices.read': {
        const n = mockNotices.find((x) => x.id === p.id)
        if (n) n.read = true
        emit({ type: 'notices.changed', unread: noticeUnread(), supported: true, popup: null })
        return true
      }
      case 'notices.readAll':
        for (const n of mockNotices) n.read = true
        emit({ type: 'notices.changed', unread: 0, supported: true, popup: null })
        return true
      case 'teams.list':
        return mockTeams.map((t) => ({ ...t, members: t.members.map((m) => ({ ...m })) }))
      case 'teams.save':
        return saveMockTeam(p.id, p.team)
      case 'teams.dissolve':
        mockTeams = mockTeams.filter((t) => t.id !== p.id)
        return
      case 'teams.copy': {
        const src = mockTeams.find((t) => t.id === p.id)
        if (!src) throw new Error('团队不存在或已解散')
        return saveMockTeam('', { ...src, name: `${src.name}（我的）`.slice(0, 30), members: src.members.filter((m) => m.available !== false), share: 'personal' })
      }
      case 'conversation.create': {
        const c = makeConversation(p.expertId ? 'agent' : p.mode)
        c.expertId = mockExperts.some((e) => e.id === p.expertId) ? p.expertId : null
        c.teamId = !c.expertId && mockTeams.some((t) => t.id === p.teamId) ? p.teamId : null
        if (c.teamId) c.mode = 'agent'
        c.modelId = p.modelId ?? null
        c.workspace = p.workspace ?? defaultWorkspace
        c.permission = p.permission ?? 'workspace'
        conversations.set(c.id, c)
        messages.set(c.id, [])
        return { ...c }
      }
      case 'conversation.rename': {
        const c = conversations.get(p.id)!
        c.title = p.title
        c.titleSource = 'manual'
        return
      }
      case 'conversation.delete':
        conversations.get(p.id)!.deletedAt = now()
        return
      case 'conversation.restore':
        conversations.get(p.id)!.deletedAt = null
        return
      case 'conversation.purge':
        conversations.delete(p.id)
        return
      case 'conversation.pin':
        conversations.get(p.id)!.pinned = p.pinned
        return
      case 'conversation.setMode':
        conversations.get(p.id)!.mode = p.mode
        return
      case 'conversation.setTranslate': {
        const c = conversations.get(p.id)!
        c.translateFrom = p.from
        c.translateTo = p.to
        return
      }
      case 'messages.load':
        return messages.get(p.id) ?? []
      case 'chat.send':
        // 开发预览：输入里带「压缩」就演示一次上下文压缩的进度条
        if (/压缩|compact/i.test(p.text ?? '')) void fakeCompaction(p.conversationId)
        if (/产出|交付|文件|ppt|报表/i.test(p.text ?? '')) {
          setTimeout(() => emit({ type: 'files.produced', conversationId: p.conversationId, files: mockOutputs }), 2600)
        }
        mockDocTrigger(p.conversationId, p.text ?? '')
        if (runningConvs.has(p.conversationId) && !(p.attachments?.length > 0)) {
          inbox.set(p.conversationId, [...(inbox.get(p.conversationId) ?? []), { id: p.messageId ?? uid(), text: p.text, mode: 'steer', at: now() }])
          emitInbox(p.conversationId)
          return { pending: true }
        }
        void runTurn(conversations.get(p.conversationId)!, p.text, p.attachments, p.messageId)
        return
      case 'chat.interject': {
        if (!runningConvs.has(p.conversationId)) return false
        mockDocTrigger(p.conversationId, p.text ?? '')
        const list = inbox.get(p.conversationId) ?? []
        const files = Array.isArray(p.attachments) ? p.attachments.map((a: { fileName?: string }) => a.fileName ?? '') : []
        const item = { id: p.messageId ?? uid(), text: p.text, mode: (p.mode === 'steer' ? 'steer' : 'queue') as 'steer' | 'queue', at: now(), files }
        if (p.mode === 'interrupt') {
          list.unshift(item)
          stopped.add(p.conversationId)
          // 和宿主停止任务一样：正在等的确认当拒绝
          for (const [rid, card] of confirmCards) {
            if (card.conversationId !== p.conversationId || !confirmWaiters.has(rid)) continue
            confirmWaiters.get(rid)?.('reject')
            confirmWaiters.delete(rid)
            emit({ type: 'tool.confirmResolved', conversationId: card.conversationId, callId: card.callId, choice: 'reject' })
          }
        } else list.push(item)
        inbox.set(p.conversationId, list)
        emitInbox(p.conversationId)
        return true
      }
      case 'sidechat.ask': {
        const requestId = p.requestId as string
        const answer = `按记录来看：${p.question.includes('哪') ? '数据是从 **D:\\日报** 里的 34 个 xlsx 读出来的，按文件名里的日期分到了 8 月和 9 月两个文件夹。' : '这一步是按计划里的第 2 步做的，没有跳过。'}\n\n（这段问答不会写进任务对话）`
        void (async () => {
          await sleep(300)
          for (const piece of answer.match(/.{1,6}/gsu) ?? []) {
            emit({ type: 'sidechat.delta', requestId, text: piece })
            await sleep(25)
          }
          emit({ type: 'sidechat.done', requestId })
        })()
        return
      }
      case 'browser.open':
        return { ok: true }
      case 'browser.show':
        return
      case 'document.open':
        if (!mockDocs.has(p.path)) mockDocs.set(p.path, (mockPreviews[p.path] as { text?: string } | undefined)?.text ?? '# ' + String(p.path).split('\\').pop() + '\n')
        return { ok: true }
      // 开发预览：员工自己的 PowerShell（真的在宿主里是 Windows 伪控制台，这里只回显几条常用命令）
      case 'pty.open': {
        const id = 'pty' + (++mockPtyCount)
        mockPtyLine.set(id, '')
        setTimeout(() => emit({ type: 'pty.output', id, data: 'Windows PowerShell\r\n\r\n\x1b[32mPS D:\\工作区>\x1b[0m ' }), 120)
        return { ok: true, id, title: 'PowerShell ' + mockPtyCount, cwd: 'D:\\工作区', message: '' }
      }
      case 'pty.write': {
        const id = String(p.id)
        const data = String(p.data ?? '')
        let line = mockPtyLine.get(id) ?? ''
        let out = ''
        for (const ch of data) {
          if (ch === '\r') {
            const cmd = line.trim()
            out += '\r\n'
            if (cmd === 'dir' || cmd === 'ls') out += '\r\n    目录: D:\\工作区\r\n\r\nMode   LastWriteTime     Name\r\n----   -------------     ----\r\nd----  2026/11/21 10:02  src\r\nd----  2026/11/21 10:02  tests\r\n-a---  2026/11/20 18:40  README.md\r\n\r\n'
            else if (cmd === 'git status') out += 'On branch main\r\n\x1b[31m\tmodified:   src/report.py\x1b[0m\r\n'
            else if (cmd) out += '\x1b[90m（开发预览：这里不真的执行「' + cmd + '」）\x1b[0m\r\n'
            out += '\x1b[32mPS D:\\工作区>\x1b[0m '
            line = ''
          } else if (ch === '\x7f') {
            if (line) {
              line = line.slice(0, -1)
              out += '\b \b'
            }
          } else if (ch >= ' ') {
            line += ch
            out += ch
          }
        }
        mockPtyLine.set(id, line)
        if (out) emit({ type: 'pty.output', id, data: out })
        return true
      }
      case 'pty.resize':
        return true
      case 'pty.close':
        mockPtyLine.delete(String(p.id))
        return true
      case 'code.create': {
        const parent = String(p.parent ?? '')
        const name = String(p.name ?? '').trim()
        if (!name || /[\\/:*?"<>|]/.test(name)) return { ok: false, path: '', message: '名字不能为空，也不能带 \\ / : * ? " < > | 这些字符' }
        const list = (mockCreated[parent] ??= [])
        if (list.some(([n]) => n === name)) return { ok: false, path: '', message: `已经有「${name}」了` }
        list.push([name, !!p.directory, 0])
        const path = parent ? parent + '\\' + name : name
        if (!p.directory) mockCode.set(path, '')
        return { ok: true, path, message: '' }
      }
      case 'lsp.status':
        return {
          enabled: true,
          trusted: mockLspTrusted,
          servers: [
            { id: 'typescript', name: 'TypeScript / JavaScript / React', extensions: ['.ts', '.tsx', '.js', '.jsx'], available: true, disabled: false, exe: 'C:\\Users\\demo\\AppData\\Roaming\\npm\\typescript-language-server.cmd', installHint: 'npm i -g typescript typescript-language-server', running: false },
            { id: 'vue', name: 'Vue', extensions: ['.vue'], available: true, disabled: false, exe: 'vue-language-server.cmd', installHint: 'npm i -g typescript @vue/language-server', running: false },
            { id: 'python', name: 'Python', extensions: ['.py', '.pyi'], available: true, disabled: false, exe: 'C:\\ProgramData\\FlyknitBuddy\\lsp\\node_modules\\.bin\\pyright-langserver.cmd', installHint: 'npm i -g pyright', running: mockLspTrusted },
            { id: 'go', name: 'Go', extensions: ['.go'], available: false, disabled: false, exe: '', installHint: 'go install golang.org/x/tools/gopls@latest', running: false },
            { id: 'java', name: 'Java', extensions: ['.java'], available: false, disabled: false, exe: '', installHint: 'Eclipse JDT Language Server', running: false },
            { id: 'csharp', name: 'C#', extensions: ['.cs'], available: false, disabled: true, exe: '', installHint: 'dotnet tool install -g csharp-ls', running: false },
          ],
        }
      case 'lsp.trust':
        mockLspTrusted = !!p.trust
        return { ok: true }
      case 'lsp.sync':
        if (!mockLspTrusted) return { ok: false, error: 'untrusted' }
        mockLspText.set(String(p.path), String(p.text ?? ''))
        return { ok: true }
      case 'lsp.close':
        return { ok: true }
      case 'lsp.diagnostics': {
        // 演示：parse_date 少了 import 时报错，TODO 报提示
        const text = mockLspText.get(String(p.path)) ?? ''
        const diagnostics = []
        for (const [i, line] of text.split('\n').entries()) {
          const todo = line.indexOf('TODO')
          if (todo >= 0) diagnostics.push({ range: { start: { line: i, character: todo }, end: { line: i, character: todo + 4 } }, severity: 3, message: '还有没做完的事', source: 'pyright' })
          const bad = line.indexOf('datetim(')
          if (bad >= 0) diagnostics.push({ range: { start: { line: i, character: bad }, end: { line: i, character: bad + 7 } }, severity: 1, message: '"datetim" is not defined', source: 'pyright', code: 'reportUndefinedVariable' })
        }
        return { ok: true, diagnostics }
      }
      case 'lsp.request': {
        if (!mockLspTrusted) return { ok: false, error: 'untrusted' }
        if (p.text != null) mockLspText.set(String(p.path), String(p.text))
        const range = (l: number, a: number, b: number) => ({ start: { line: l, character: a }, end: { line: l, character: b } })
        switch (p.method) {
          case 'textDocument/hover':
            return { ok: true, result: { contents: { kind: 'markdown', value: '```python\n(function) def parse_date(text: str) -> datetime\n```\n把「2026/10/3」这样的日期字符串转成 datetime' } } }
          case 'textDocument/completion':
            return { ok: true, result: { isIncomplete: false, items: [
              { label: 'parse_date', kind: 3, detail: '(text: str) -> datetime', insertText: 'parse_date' },
              { label: 'summarize', kind: 3, detail: '(rows) -> dict', insertText: 'summarize' },
              { label: 'datetime', kind: 7, detail: 'class datetime', insertText: 'datetime' },
            ] } }
          case 'textDocument/signatureHelp':
            return { ok: true, result: { signatures: [{ label: 'parse_date(text: str) -> datetime', parameters: [{ label: 'text: str' }] }], activeSignature: 0, activeParameter: 0 } }
          case 'textDocument/definition':
            return { ok: true, result: [{ uri: 'file:///d%3A/x', path: 'src\\report.py', range: range(4, 4, 14) }] }
          case 'textDocument/references':
            return { ok: true, result: [
              { uri: 'file:///d%3A/x', path: 'src\\report.py', range: range(4, 4, 14) },
              { uri: 'file:///d%3A/x', path: 'src\\report.py', range: range(11, 14, 24) },
              { uri: 'file:///d%3A/y', path: 'tests\\test_report.py', range: range(0, 23, 33) },
              { uri: 'file:///d%3A/y', path: 'tests\\test_report.py', range: range(3, 11, 21) },
            ] }
          case 'textDocument/documentSymbol':
            return { ok: true, result: [
              { name: 'parse_date', kind: 12, range: { start: { line: 4, character: 0 }, end: { line: 5, character: 50 } }, selectionRange: range(4, 4, 14) },
              { name: 'summarize', kind: 12, range: { start: { line: 8, character: 0 }, end: { line: 14, character: 40 } }, selectionRange: range(8, 4, 13) },
            ] }
          default:
            return { ok: true, result: null }
        }
      }
      case 'lsp.applyEdit':
        return { ok: true, error: '', changed: ((p.edits as { path: string }[]) ?? []).map((e) => e.path) }
      case 'scm.status':
        await sleep(80)
        return { isRepo: true, root: 'D:\\agentwork', branch: mockScm.branch, detached: false, ahead: mockScm.ahead, behind: mockScm.behind, hasUpstream: true, changes: mockScm.changes, error: '' }
      case 'scm.head': {
        const rel = String(p.path ?? '').replace(/\//g, '\\')
        if (rel === 'src\\new_util.py') return { ok: true, message: '', text: '', exists: false }
        const text = rel === 'src\\report.py' ? mockReportOriginal.replace('按日期排好', '按日期') : (mockCode.get(rel) ?? '').replace('source', '# 旧配置\nsource')
        return { ok: true, message: '', text, exists: true }
      }
      case 'scm.stage':
      case 'scm.unstage': {
        const paths = (p.paths as string[]) ?? []
        const to = method === 'scm.stage'
        mockScm.changes = mockScm.changes.map((c) => (paths.includes(c.path) ? { ...c, staged: to, status: to && c.status === 'U' ? 'A' : !to && c.status === 'A' ? 'U' : c.status } : c))
        return { ok: true, message: '' }
      }
      case 'scm.discard': {
        const paths = (p.paths as string[]) ?? []
        mockScm.changes = mockScm.changes.filter((c) => c.staged || !paths.includes(c.path))
        return { ok: true, message: '' }
      }
      case 'scm.commit':
        if (!String(p.message ?? '').trim()) return { ok: false, message: '先写提交说明' }
        mockScm.changes = p.stageAll ? [] : mockScm.changes.filter((c) => !c.staged)
        mockScm.ahead++
        return { ok: true, message: '' }
      case 'scm.push':
        await sleep(400)
        mockScm.ahead = 0
        return { ok: true, message: '' }
      case 'scm.pull':
        await sleep(300)
        return { ok: true, message: '' }
      case 'scm.message':
        await sleep(700)
        return { ok: true, message: '', text: '更新 README 的启动说明\n\n- 补上 pnpm 安装步骤\n- 说明 .env 示例文件的位置' }
      case 'code.search': {
        // 在开发预览的几个代码文件里找（宿主是在整个工作区里找）
        const query = String(p.query ?? '')
        if (!query) return { files: [], total: 0, truncated: false, error: '' }
        let re: RegExp
        try {
          let src = p.regex ? query : query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
          if (p.wholeWord) src = `(?<![\\p{L}\\p{N}_])${src}(?![\\p{L}\\p{N}_])`
          re = new RegExp(src, p.matchCase ? 'gu' : 'giu')
        } catch (e) {
          return { files: [], total: 0, truncated: false, error: '正则表达式写错了：' + (e as Error).message }
        }
        const words = (v: unknown) => String(v ?? '').split(',').map((x) => x.trim().replace(/^\*/, '')).filter(Boolean)
        const inc = words(p.include)
        const exc = words(p.exclude)
        const files: { path: string; hits: { line: number; column: number; length: number; text: string; textOffset: number }[] }[] = []
        let total = 0
        for (const [path, text] of mockCode) {
          const low = path.toLowerCase()
          if (inc.length && !inc.some((w) => low.includes(w.toLowerCase()))) continue
          if (exc.some((w) => low.includes(w.toLowerCase()))) continue
          const hits = []
          for (const [i, line] of text.split('\n').entries()) {
            for (const m of line.matchAll(re)) {
              if (!m[0]) continue
              hits.push({ line: i + 1, column: (m.index ?? 0) + 1, length: m[0].length, text: line, textOffset: 0 })
            }
          }
          if (hits.length) {
            files.push({ path, hits })
            total += hits.length
          }
        }
        await sleep(120)
        return { files, total, truncated: false, error: '' }
      }
      case 'code.handoff': {
        // 模拟整理摘要要等一会儿；点了「不带了」就取消
        const to = String(p.conversationId ?? '')
        mockHandoffs.add(to)
        await new Promise((r) => setTimeout(r, 900))
        if (!mockHandoffs.has(to)) return { ok: false, message: '没整理出摘要，这次不带了' }
        return {
          ok: true,
          message: '',
          summary: '## 任务目标\n修复 report.py 的统计 bug\n\n## 已完成\n- report.py：合计改成按车间分组\n\n## 还没做\n- 补单元测试',
        }
      }
      case 'code.handoffClear':
        mockHandoffs.delete(String(p.conversationId ?? ''))
        return { ok: true }
      case 'code.focus': {
        mockFocus.push(p)
        const file = String(p.activeFile ?? '')
        const inVue = file.toLowerCase().startsWith('vue3-login')
        return { projectRoot: inVue ? 'D:\\工作区\\vue3-login' : file ? 'D:\\工作区' : null, projectName: inVue ? 'vue3-login' : '工作区', workspace: 'D:\\工作区', narrower: inVue }
      }
      case 'code.openInVsCode':
        return { ok: true, message: '' }
      case 'pty.runWrite':
        emit({ type: 'pty.runOutput', conversationId: String(p.conversationId), runId: String(p.runId), data: String(p.data).replace('\r', '\r\n') })
        return true
      case 'pty.runResize':
        return true
      case 'code.load': {
        await sleep(80)
        const rel = String(p.path ?? '').replace(/\//g, '\\')
        const text = mockCode.get(rel)
        if (/\.(xlsx|docx|pptx)$/i.test(rel)) return { path: rel, fullPath: 'D:\\工作区\\' + rel, text: '', version: '', exists: true, readOnly: true, reason: 'binary' }
        return { path: rel, fullPath: 'D:\\工作区\\' + rel, text: text ?? '', version: docVersion(text ?? ''), exists: text != null, readOnly: false, reason: '' }
      }
      case 'code.save': {
        const rel = String(p.path ?? '')
        const cur = mockCode.get(rel) ?? ''
        if (mockCode.has(rel) && docVersion(cur) !== p.version) return { ok: false, conflict: true, version: docVersion(cur), currentText: cur, message: '' }
        mockCode.set(rel, p.text)
        return { ok: true, conflict: false, version: docVersion(p.text), currentText: '', message: '' }
      }
      case 'document.load': {
        const text = mockDocs.get(p.path)
        await sleep(150)
        return { ok: text != null, path: p.path, name: String(p.path).split('\\').pop(), text: text ?? '', version: docVersion(text ?? ''), exists: text != null, tooLarge: false }
      }
      case 'document.save': {
        const now = mockDocs.get(p.path) ?? ''
        if (docVersion(now) !== p.version) return { ok: false, conflict: true, version: docVersion(now), currentText: now, message: '' }
        mockDocs.set(p.path, p.text)
        return { ok: true, conflict: false, version: docVersion(p.text), currentText: '', message: '' }
      }
      case 'document.exportDocx':
        await sleep(400)
        return { ok: true, cancelled: false, path: 'D:\\文档\\' + String(p.path).split('\\').pop()!.replace(/\.md$/i, '.docx'), message: '' }
      case 'terminal.list':
        return []
      case 'terminal.stop': {
        const run = terminalRuns.get(p.conversationId)?.find((r) => r.id === p.runId)
        if (!run) return false
        emit({ type: 'terminal.ended', run: { ...run, running: false, stopped: true, endedAt: now() } })
        terminalRuns.set(p.conversationId, (terminalRuns.get(p.conversationId) ?? []).filter((r) => r.id !== p.runId))
        return true
      }
      case 'terminal.clear':
        return
      case 'sidechat.stop':
        return
      case 'changes.list': {
        // 开发预览：每个对话最后一轮都假装改了几个文件
        const list = messages.get(p.conversationId) ?? []
        const lastUser = [...list].reverse().find((m) => m.role === 'user')
        if (!lastUser) return []
        // 编码模式的「修 bug」演示：这一轮改了 report.py（保留 / 撤销 / 查看用）
        if (/修.*bug|fix bug|改代码/i.test(lastUser.content)) {
          const full = 'D:\\工作区\\src\\report.py'
          return [{ turnId: lastUser.id, at: now(), files: [{ path: full, name: 'report.py', kind: 'modified', source: 'edit_file', times: 1, backup: 'mock:before.py', restorable: true, exists: true, reverted: revertedMock.has(full) }] }]
        }
        return [{
          turnId: lastUser.id,
          at: now(),
          files: [
            { path: MOCK_XLSX, name: '汇总.xlsx', kind: 'modified', source: 'write_file', times: 2, backup: 'mock:before.xlsx', restorable: true, exists: true, reverted: revertedMock.has(MOCK_XLSX) },
            { path: MOCK_MD, name: '说明.md', kind: 'modified', source: 'write_file', times: 1, backup: 'mock:before.md', restorable: true, exists: true, reverted: revertedMock.has(MOCK_MD) },
            { path: MOCK_NEW, name: '10月计划.md', kind: 'created', source: 'write_file', times: 1, backup: null, restorable: true, exists: true, reverted: revertedMock.has(MOCK_NEW) },
            { path: MOCK_OLD, name: '旧模板.xlsx', kind: 'modified', source: 'run_shell', times: 1, backup: null, restorable: false, exists: true, reverted: false },
          ],
        }]
      }
      case 'changes.revert': {
        if (p.paths?.some?.((x: string) => x.endsWith('report.py')) || (!p.paths?.length && mockCode.get('src\\report.py')?.includes('两种写法都认'))) {
          const full = 'D:\\工作区\\src\\report.py'
          revertedMock.add(full)
          mockCode.set('src\\report.py', mockReportOriginal)
          return { reverted: [full], skipped: [] }
        }
        const targets: string[] = p.paths?.length ? p.paths : [MOCK_XLSX, MOCK_MD, MOCK_NEW, MOCK_OLD]
        const reverted = targets.filter((x) => x !== MOCK_OLD)
        reverted.forEach((x) => revertedMock.add(x))
        return { reverted, skipped: targets.includes(MOCK_OLD) ? [{ path: MOCK_OLD, reason: '这个文件是命令改的，改之前没有备份，无法自动还原' }] : [] }
      }
      case 'conversation.fork': {
        const src = conversations.get(p.conversationId ?? p.id)
        if (!src) return null
        const c = { ...src, id: uid(), title: p.title, pinned: false, updatedAt: now() }
        conversations.set(c.id, c)
        const msgs = messages.get(src.id) ?? []
        const cut = msgs.findIndex((m) => m.id === p.messageId)
        messages.set(c.id, (cut >= 0 ? msgs.slice(0, cut + 1) : msgs).map((m) => ({ ...m, id: uid() })))
        return c
      }
      case 'conversation.setPlanMode':
        if (p.on) mockPlanMode.add(String(p.id))
        else mockPlanMode.delete(String(p.id))
        return true
      case 'conversation.setLongMode': {
        const c = conversations.get(p.id)
        if (c) c.longMode = !!p.on
        return true
      }
      case 'runs.list': {
        const list = [...conversations.values()].filter((c) => !c.deletedAt)
        const pick = (title: string) => list.find((c) => c.title === title)
        const interrupted = pick('本周 3 号线停机排行')
        const done = list.slice(0, 4)
        return {
          running: [...runningConvs].map((id) => ({
            conversationId: id,
            title: conversations.get(id)?.title || '新任务',
            step: '按月份新建文件夹',
            done: 1,
            total: 3,
            paused: false,
            startedAt: new Date(Date.now() - 95000).toISOString(),
            remote: false,
          })),
          interrupted: interrupted && !dismissedRuns.has(interrupted.id)
            ? [{ conversationId: interrupted.id, title: interrupted.title, startedAt: new Date(Date.now() - 3 * 3600000).toISOString(), origin: 'ui' }]
            : [],
          recent: done.map((c, i) => ({
            conversationId: c.id,
            title: c.title,
            stopReason: ['Completed', 'Completed', 'Cancelled', 'MaxSteps'][i] ?? 'Completed',
            steps: [7, 12, 3, 100][i] ?? 5,
            toolCalls: [5, 9, 2, 80][i] ?? 4,
            finishedAt: c.updatedAt,
          })),
        }
      }
      case 'tasks.list': {
        const list = [...conversations.values()].filter((c) => !c.deletedAt)
        const ago = (ms: number) => new Date(Date.now() - ms).toISOString()
        const conv = (i: number) => list[i % Math.max(1, list.length)]
        const base = (id: string, i: number) => ({
          id,
          conversationId: conv(i)?.id ?? '',
          conversationTitle: conv(i)?.title ?? '',
          stopReason: '',
          createdAt: ago(3600_000 * (i + 1)),
          startedAt: ago(3600_000 * (i + 1)),
          finishedAt: null as string | null,
          live: false,
          grant: null as { permission: string; workspace: string } | null,
        })
        const tasks = [
          ...[...runningConvs].map((id, i) => ({
            ...base(`t-live-${i}`, 0), conversationId: id, conversationTitle: conversations.get(id)?.title ?? '',
            origin: 'ui', title: conversations.get(id)?.title || '新任务', requestedBy: '员工本人', state: 'running', runs: 1,
            tokensUsed: 18_400, tokenBudget: 0, startedAt: ago(95_000), live: true,
          })),
          { ...base('t-mobile', 1), origin: 'mobile', title: '把今天的产量表发给我', requestedBy: '手机：张工', state: 'waiting_confirm', runs: 1,
            tokensUsed: 9_200, tokenBudget: 500_000, grant: { permission: 'workspace', workspace: 'D:\\生产日报' } },
          { ...base('t-int', 2), origin: 'ui', title: '本周 3 号线停机排行', requestedBy: '员工本人', state: 'interrupted', runs: 2,
            tokensUsed: 64_000, tokenBudget: 0 },
          { ...base('t-loop', 6), origin: 'ui', title: '找出上个月所有异常停机的原因', requestedBy: '员工本人', state: 'running', runs: 2,
            tokensUsed: 182_000, tokenBudget: 0,
            watchdog: watchdogDismissed.has('t-loop') ? null : { stage: 'reminded', verdict: 'stalled', reason: '一直在反复列同几个目录，没有读到新的数据' } },
          { ...base('t-dog', 7), origin: 'schedule', title: '每周一整理质检记录', requestedBy: '定时任务：质检周报', state: 'failed',
            stopReason: '看门狗：长时间没有进展', runs: 1, tokensUsed: 96_000, tokenBudget: 0, finishedAt: ago(8 * 3600_000),
            watchdog: { stage: 'stopped', verdict: 'stalled', reason: '共享盘打不开，反复重试同一个路径' } },
          { ...base('t-sched', 3), origin: 'schedule', title: '每日 8 点汇总产量', requestedBy: '定时任务：每日产量', state: 'done', runs: 1,
            tokensUsed: 21_300, tokenBudget: 0, finishedAt: ago(5 * 3600_000), grant: { permission: 'workspace', workspace: 'D:\\生产日报' } },
          { ...base('t-pr', 4), origin: 'pr', title: 'PR #42 自动修复', requestedBy: '盯 PR #42', state: 'failed', stopReason: '任务额度用完', runs: 3,
            tokensUsed: 500_000, tokenBudget: 500_000, finishedAt: ago(26 * 3600_000), grant: { permission: 'workspace', workspace: 'D:\\repo\\report' } },
          { ...base('t-ins', 5), origin: 'instruction', title: '清点共享盘里的旧报表', requestedBy: '指令中心', state: 'stopped', stopReason: '已停止', runs: 1,
            tokensUsed: 3_100, tokenBudget: 0, finishedAt: ago(30 * 3600_000), grant: { permission: 'readonly', workspace: 'E:\\共享' } },
        ]
        return tasks.map((t) => (stoppedTasks.has(t.id) ? { ...t, state: 'stopped', stopReason: '员工在任务中心停止', live: false, finishedAt: now() } : t))
      }
      case 'tasks.stop':
        stoppedTasks.add(p.id)
        return true
      case 'router.suggestSplit': {
        // 模拟：编号列表的每一行算一件
        const lines = String(p.text).split('\n').map((l: string) => l.trim()).filter((l: string) => /^(\d+[.、)）]|[-*•])/.test(l))
        if (lines.length < 2) return null
        await sleep(400)
        const items = lines.map((l: string) => {
          const instruction = l.replace(/^(\d+[.、)）]|[-*•])\s*/, '')
          return { title: instruction.slice(0, 12), instruction }
        })
        // 最后一行像「汇总 / 报告」：当成最后一步
        const last = items[items.length - 1]
        const final = items.length > 2 && /汇总|报告|对比|总结/.test(last.instruction) ? items.pop()! : null
        return { items, final, isolation: 'worktree' }
      }
      case 'router.split': {
        const parent = conversations.get(p.conversationId)!
        const groupId = 'g' + uid()
        const items = (p.items as { title: string; instruction: string }[]).map((it, i, all) => {
          const c = makeConversation('agent')
          c.title = `${i + 1}/${all.length} · ${it.title}`
          c.titleSource = 'manual'
          c.workspace = parent.workspace
          conversations.set(c.id, c)
          messages.set(c.id, [])
          const states = ['running', 'pending', 'pending']
          return { taskId: 't' + uid(), conversationId: c.id, title: c.title, state: states[i] ?? 'pending', stopReason: '', runs: i === 0 ? 1 : 0,
            tokensUsed: i === 0 ? 8_400 : 0, step: i === 0 ? '读取 D:\\日报 里的表格' : '', done: i === 0 ? 1 : 0, total: i === 0 ? 3 : 0,
            isolation: 'worktree', branch: `flyknit/20261113-0930${i}0-a1b2c${i}`, prUrl: i === 0 ? 'https://github.com/acme/app/pull/42' : '', prId: i === 0 ? 'pw_mock' : '' }
        })
        mockGroups.set(parent.id, [...(mockGroups.get(parent.id) ?? []), { groupId, items }])
        const user: UiMessage = { id: uid(), role: 'user', content: p.text, attachments: [], createdAt: now() }
        const plan: UiMessage = { id: uid(), role: 'assistant', content: `这段话里有 ${items.length} 件事，分开来做：\n\n${items.map((x, i) => `${i + 1}. ${x.title.split(' · ')[1]}`).join('\n')}\n\n每件事在自己的对话里做，下面的卡片能看到各自的进度；全部做完后在这里汇总。`, attachments: [], createdAt: now() }
        messages.get(parent.id)!.push(user, plan)
        // 第一件要确认一个写操作：汇总卡里出现合并确认
        setTimeout(() => {
          const first = items[0]
          emit({ type: 'tool.started', conversationId: first.conversationId, callId: 'cf1', name: 'write_file', summary: '写入 D:\\日报\\10月汇总.xlsx', risk: 'confirm' } as never)
          emit({ type: 'tool.confirm', conversationId: first.conversationId, requestId: 'rq1', callId: 'cf1', reason: '会新建文件', effect: 'write', groupId } as never)
          emit({ type: 'tool.started', conversationId: first.conversationId, callId: 'cf2', name: 'delete_path', summary: '删除 D:\\日报\\临时', risk: 'confirm' } as never)
          emit({ type: 'tool.confirm', conversationId: first.conversationId, requestId: 'rq2', callId: 'cf2', reason: '会删除文件', effect: 'destructive', groupId } as never)
          emit({ type: 'group.updated', conversationId: parent.id, groupId })
        }, 300)
        return groupId
      }
      case 'router.groups':
        return mockGroups.get(p.conversationId) ?? []
      case 'router.queued':
        return [...mockGroups.entries()].flatMap(([parentId, groups]) =>
          groups.flatMap((g) => g.items.filter((i) => i.state === 'pending').map((i) => ({
            conversationId: i.conversationId,
            index: g.items.indexOf(i) + 1,
            total: g.items.length,
            parentId,
            parentTitle: conversations.get(parentId)?.title || '新对话',
          }))),
        )
      case 'tasks.watchdogDismiss':
        watchdogDismissed.add(p.id)
        return true
      case 'runs.dismiss':
        dismissedRuns.add(p.conversationId)
        return
      case 'runs.resume': {
        dismissedRuns.add(p.conversationId)
        const c = conversations.get(p.conversationId)!
        const text = '继续上次没做完的任务（程序上次在执行中被关闭了）。'
        const message: UiMessage = { id: uid(), role: 'user', content: text, attachments: [], createdAt: now() }
        emit({ type: 'chat.message', conversationId: c.id, message })
        void runTurn(c, text, [], message.id)
        return
      }
      case 'chat.pause':
      case 'chat.resume': {
        if (!runningConvs.has(p.conversationId)) return false
        emit({ type: 'chat.paused', conversationId: p.conversationId, paused: method === 'chat.pause' })
        return true
      }
      case 'chat.pending':
        return inbox.get(p.conversationId) ?? []
      case 'chat.pending.update': {
        const item = (inbox.get(p.conversationId) ?? []).find((x) => x.id === p.id)
        if (!item) return false
        item.text = p.text
        if (p.mode) item.mode = p.mode
        emitInbox(p.conversationId)
        return true
      }
      case 'chat.pending.remove': {
        const list = inbox.get(p.conversationId) ?? []
        if (!list.some((x) => x.id === p.id)) return false
        inbox.set(p.conversationId, list.filter((x) => x.id !== p.id))
        emitInbox(p.conversationId)
        return true
      }
      case 'chat.stop':
        stopped.add(p.conversationId)
        return
      case 'subtasks.list':
        return [...subtasks.values()].filter((x) => x.conversationId === p.conversationId).map((x) => ({ ...x, trace: null }))
      case 'subtasks.get': {
        const x = subtasks.get(p.id)
        if (!x) throw new Error('子任务不存在')
        return { ...x }
      }
      case 'tool.confirm':
        confirmWaiters.get(p.requestId)?.(p.choice)
        confirmWaiters.delete(p.requestId)
        return
      case 'tool.confirmBatch':
        confirmWaiters.get(p.requestId)?.(JSON.stringify({ allowed: p.allowed ?? [], rejected: p.rejected ?? [] }))
        confirmWaiters.delete(p.requestId)
        return
      case 'context.summary':
        return '## 已完成\n- 读了 3 份报价单，整理出交期对比\n\n## 还剩\n- 写成表格发给采购'
      case 'context.usage': {
        // 会话信息面板：一份接近真实的拆分（翻译对话不带上下文）
        const c = conversations.get(p.conversationId)
        if (!c || c.messageCount === 0) return null
        const part = (key: string, label: string, tokens: number, items: unknown[] = []) => ({ key, label, tokens, items })
        const tools = (prefix: string, names: [string, number][]) => names.map(([n, t]) => part(prefix + n, n, t))
        const compacted = mockCompacted.has(c.id)
        const parts = [
          part('messages', '对话消息', compacted ? 6200 : 58440, compacted ? [] : [part('assistant', 'AI 的回答', 40210), part('user', '你说的话', 18230)]),
          part('tool_outputs', '工具结果', compacted ? 2100 : 31200, compacted ? [] : [
            part('read_file', 'read_file', 22600, [part('c1', '日期,车间,班次,计划产量,实际产量,良品数,不良数,停机分钟…', 18400), part('c2', '# 质检周报模板 本周抽检 2,140 件…', 4200)]),
            part('run_shell', 'run_shell', 6800, [part('c3', '退出码：0 Directory: D:\\日报 Mode LastWriteTime…', 5100), part('c4', '退出码：0 已移动 34 个文件', 1700)]),
            part('mcp__tencent-docs__read_sheet', 'mcp__tencent-docs__read_sheet', 1800, [part('c5', '{"rows":[["工号","姓名","出勤"]…', 1800)]),
          ]),
          part('tools', '工具定义', 21640, [
            part('builtin', '内置工具', 9800, tools('', [['run_shell', 2100], ['write_file', 1400], ['read_file', 1200], ['update_plan', 900], ['ask_user', 820]])),
            part('mcp:tencent-docs', '腾讯文档', 7400, tools('', [['create_sheet', 1900], ['read_sheet', 1700], ['append_rows', 1500]])),
            part('mcp:wecom', '企业微信', 4440, tools('', [['send_message', 2400], ['list_contacts', 2040]])),
          ]),
          part('system', '系统提示', compacted ? 13600 : 11000, [
            part('base', '基础规则', 2600), part('guide', '图表与界面卡片说明', 2400), part('memory', '记忆', 2100),
            part('skills', '技能清单', 1900), part('mcp', '连接器说明', 1400), part('episodes', '相似的历史任务', 600),
            ...(compacted ? [part('summary', '较早对话的摘要', 2600)] : []),
          ]),
        ]
        return { contextLength: 131072, reserveOutput: 8192, compactAt: 92160, parts, used: parts.reduce((a, x) => a + x.tokens, 0), lastPromptTokens: compacted ? null : 118430, measuredAt: now(), lastRun: { steps: 9, promptTokens: 912400, cachedTokens: 801300, completionTokens: 6120 }, compactions: 2, suggestNewTask: !compacted }
      }
      case 'plugins.list':
        return {
          ok: true,
          items: [
            {
              id: 'qc', name: '质检部插件', version: '1.2.0', description: '质检日报、来料检验分析、QMS 查询', author: 'IT 部',
              required: true, counts: { skills: 2, commands: 1, experts: 1, connectors: 1, rules: 1 },
              skills: ['qc-report', 'iqc-sampling'], commands: ['质检日报'], experts: ['来料检验专家'], connectors: ['QMS'],
            },
          ],
        }
      case 'commands.list':
        return { it: mockItCommands, mine: mockMyCommands }
      case 'commands.save': {
        const items = (p.items ?? []) as { name: string; title: string; description: string; template: string }[]
        const bad = items.find((c) => !/^[\w\-\u4e00-\u9fff]{1,20}$/.test(c.name.trim().replace(/^\//, '')))
        if (bad) return { ok: false, message: `指令名「${bad.name}」只能用中文、字母、数字、- 和 _，不超过 20 个字，不能有空格` }
        mockMyCommands.splice(0, mockMyCommands.length, ...items.map((c) => ({ ...c, name: c.name.trim().replace(/^\//, '') })))
        return { ok: true, message: '' }
      }
      // 沙箱任务：开了先 idle，模拟准备两秒后 ready
      case 'sandbox.status': {
        const c = conversations.get(p.conversationId)
        const on = !!c?.sandbox
        return { available: true, problem: '', on, state: on ? 'ready' : 'off', container: on ? 'flyknit-sbx-1a2b3c' : '', branch: on ? 'flyknit/20261108-0930-1a2b3c' : '', base: on ? 'main' : '' }
      }
      case 'sandbox.set': {
        const c = conversations.get(p.conversationId)
        if (!c) return { ok: false, message: '对话不存在' }
        c.sandbox = !!p.on
        const id = c.id
        if (p.on) {
          emit({ type: 'sandbox.state', conversationId: id, state: 'preparing', message: '复制仓库到容器…', container: '', branch: '', base: '' })
          setTimeout(() => emit({ type: 'sandbox.state', conversationId: id, state: 'ready', message: '', container: 'flyknit-sbx-1a2b3c', branch: 'flyknit/20261108-0930-1a2b3c', base: 'main' }), 2000)
        } else {
          await sleep(400)
        }
        return { ok: true, message: '' }
      }
      // 仓库和盯着的 PR（开发者工具）
      case 'repo.info':
        return {
          root: 'C:\\Users\\yangxiaowei\\Documents\\Flyknit', name: 'skyteam168/flyknit-agent', branch: 'claude/trusting-cannon-qmkq7q',
          detached: false, remoteUrl: 'https://github.com/skyteam168/flyknit-agent.git', webUrl: 'https://github.com/skyteam168/flyknit-agent',
          branchUrl: 'https://github.com/skyteam168/flyknit-agent/tree/claude/trusting-cannon-qmkq7q', host: 'github.com', isGitHub: true,
          defaultBranch: 'main', changed: 3, ahead: 1, behind: 0,
        }
      case 'repo.branches':
        return ['claude/trusting-cannon-qmkq7q', 'main', 'feature/quota-ring']
      case 'repo.branch':
        await sleep(300)
        return { ok: true, message: '' }
      case 'repo.open':
        return true
      case 'repo.card': {
        await sleep(300)
        const m = /\/(pull|issues)\/(\d+)/.exec(String(p.url ?? ''))
        if (!m) return null
        const n = Number(m[2])
        const repo = String(p.url).split('/').slice(3, 5).join('/')
        if (m[1] === 'issues') {
          return { kind: 'issue', state: n % 2 ? 'open' : 'closed', repo, number: n, title: '悬浮球在副屏上位置不对', author: 'yangxiaowei', url: p.url, at: new Date(Date.now() - 5 * 3600_000).toISOString(), additions: 0, deletions: 0, files: 0, comments: 3 }
        }
        const states = ['merged', 'open', 'closed', 'draft'] as const
        return { kind: 'pr', state: states[n % 4], repo, number: n, title: 'docs：PR #93～#99 的验收测试清单', author: 'skyteam168', url: p.url, at: new Date(Date.now() - 4 * 60_000).toISOString(), additions: 273, deletions: 0, files: 1, comments: 0 }
      }
      case 'pr.list': {
        const base = {
          conversationId: p.conversationId, draft: false, head: 'claude/trusting-cannon-qmkq7q', base: 'main', autoFix: true, autoFixes: 1,
          maxAutoFixes: 5, intervalMinutes: 50, lastCheckedAt: now(), lastError: '', active: true, endedReason: '',
          nextCheckAt: new Date(Date.now() + 50 * 60_000).toISOString(), review: 'REVIEW_REQUIRED', mergeable: 'MERGEABLE',
        }
        return [
          { ...base, id: 'pw1', number: 93, title: '软件工程与逆向重建能力：阶段 0–5', url: 'https://github.com/skyteam168/flyknit-agent/pull/93', state: 'OPEN', ci: 'failure',
            checks: [{ name: 'client', state: 'fail', url: '' }, { name: 'server', state: 'pass', url: '' }] },
          { ...base, id: 'pw0', number: 92, title: '技能 / 连接器页面铺满整宽', url: 'https://github.com/skyteam168/flyknit-agent/pull/92', state: 'MERGED', ci: 'success',
            checks: [], active: false, endedReason: 'merged', nextCheckAt: null },
        ]
      }
      case 'pr.check':
      case 'pr.stop':
      case 'pr.autoFix':
        return null
      case 'subscriptions.list':
        return [
          { id: 's1', kind: 'pr', label: 'PR #42 修复日报导出', createdAt: new Date(Date.now() - 3600_000).toISOString(), active: true, endedAt: null, endedReason: '' },
          { id: 's0', kind: 'pr', label: 'PR #37 加月报模板', createdAt: new Date(Date.now() - 86400_000 * 3).toISOString(), active: false, endedAt: new Date(Date.now() - 86400_000).toISOString(), endedReason: 'merged' },
        ]
      case 'subscriptions.cancel':
        return true
      case 'workspace.list': {
        await sleep(120)
        const tree: Record<string, [string, boolean, number][]> = {
          '': [['vue3-login', true, 0], ['src', true, 0], ['tests', true, 0], ['日报', true, 0], ['报表', true, 0], ['node_modules', true, 0], ['README.md', false, 820], ['requirements.txt', false, 64], ['说明.md', false, 2310], ['产量汇总.xlsx', false, 48120], ['汇报.pptx', false, 183400], ['run.log', false, 920]],
          '日报': [['8月', true, 0], ['9月', true, 0], ['2026-10-31.xlsx', false, 15320]],
          '日报\\9月': [['2026-09-30.xlsx', false, 15102], ['2026-09-29.xlsx', false, 14980]],
          '报表': [['质检周报.docx', false, 33100], ['CFT 会议发言稿.md', false, 1840]],
          'src': [['report.py', false, 1320], ['mail_stats.py', false, 2410], ['config.yaml', false, 210]],
          'tests': [['test_report.py', false, 640]],
          'vue3-login': [['src', true, 0], ['package.json', false, 410], ['vite.config.js', false, 220]],
          'vue3-login\\src': [['App.vue', false, 1800], ['main.js', false, 160]],
        }
        const rel = String(p.path ?? '')
        const entries = [...(tree[rel] ?? []), ...(mockCreated[rel] ?? [])].map(([name, isDir, size]) => {
          const path = rel ? rel + '\\' + name : name
          return { name, path, fullPath: 'D:\\工作区\\' + path, isDir, size, modifiedAt: ago(30), noise: name === 'node_modules', previewable: !isDir && /\.(md|xlsx|docx|pptx|log|txt)$/i.test(name) }
        })
        return { root: 'D:\\工作区', exists: true, truncated: false, error: '', entries }
      }
      case 'workspace.search': {
        await sleep(200)
        const all = [['2026-10-31.xlsx', '日报\\2026-10-31.xlsx'], ['2026-09-30.xlsx', '日报\\9月\\2026-09-30.xlsx'], ['产量汇总.xlsx', '产量汇总.xlsx'], ['质检周报.docx', '报表\\质检周报.docx']]
        const q = String(p.query ?? '').toLowerCase()
        return { truncated: false, entries: all.filter(([n]) => n.toLowerCase().includes(q)).map(([name, path]) => ({ name, path, fullPath: 'D:\\工作区\\' + path, isDir: false, size: 15000, modifiedAt: ago(60), noise: false, previewable: true })) }
      }
      case 'workspace.attach':
        return { fileName: String(p.path).split('\\').pop(), localPath: 'D:\\工作区\\' + p.path, mime: 'application/octet-stream', size: 15000 }
      case 'conversation.exportMarkdown': {
        const c = conversations.get(p.id)
        const path = `D:\\工作区\\对话导出-${(c?.title ?? '对话').replace(/[\\/:*?"<>|]/g, '_')}.md`
        mockPreviews[path] = { kind: 'markdown', text: `# ${c?.title ?? '对话'}\n\n> 从 FlyknitBuddy 导出（开发预览）\n\n## 我\n\n……` }
        return { ok: true, path, message: '' }
      }
      case 'context.compact': {
        await sleep(1200)
        mockCompacted.add(p.conversationId)
        emit({ type: 'context.compacted', conversationId: p.conversationId, uptoMessageId: '', tokensBefore: 122280, tokensAfter: 43540 })
        return { ok: true, message: `已整理 18 条较早的消息${p.focus ? `（重点保留：${p.focus}）` : ''}` }
      }
      case 'tool.answer': {
        // 和宿主一样把回答整理成交给 AI 的文字
        const answers = (p.answers ?? []) as { selected: string[]; other: string }[]
        const text = p.skip
          ? '员工没有回答（选择了跳过）'
          : '员工的回答：\n' + answers.map((a, i) => `${i + 1}. ${[a.selected.join('、'), a.other ? '员工补充：' + a.other : ''].filter(Boolean).join('；') || '（没有回答）'}`).join('\n')
        confirmWaiters.get(p.requestId)?.(text)
        confirmWaiters.delete(p.requestId)
        return
      }
      case 'files.pick':
        return [{ fileName: '9月质检数据.xlsx', localPath: 'D:\\质检\\9月质检数据.xlsx', mime: 'application/vnd.ms-excel', size: 284000 }]
      case 'files.dropped':
        return files.map((f) => ({
          fileName: f.name,
          localPath: `C:\\Users\\demo\\Downloads\\${f.name}`,
          mime: f.type || 'application/octet-stream',
          size: f.size,
        }))
      // 钉钉通道：生成绑定码 4 秒后假装员工在钉钉里绑好了
      case 'channels.get':
        return { dingtalk: true, wecom: true, online: true, bindings: mockChannelBindings.map((x) => ({ ...x })) }
      case 'channels.bindCode':
        setTimeout(() => {
          if (!mockChannelBindings.length) mockChannelBindings.push({ id: 1, channel: 'dingtalk', name: '阮文安', createdAt: new Date().toISOString(), lastUsed: null })
        }, 4000)
        return { code: '482913', expiresAt: new Date(Date.now() + 600_000).toISOString() }
      case 'channels.unbind': {
        const i = mockChannelBindings.findIndex((b) => b.id === p.id)
        if (i >= 0) mockChannelBindings.splice(i, 1)
        return null
      }
      // 手机：生成二维码 5 秒后假装手机扫好了
      case 'mobile.get':
        return { enabled: true, online: true, phones: mockPhones.map((x) => ({ ...x })), app: { versionName: '0.1.1', url: 'http://10.0.0.5:8000/api/v1/mobile/app/Xk2pQ9demo/FlyknitBuddy-0.1.1.apk' } }
      case 'mobile.pairCode':
        setTimeout(() => {
          if (!mockPhones.length) mockPhones.push({ id: 1, name: 'PDA-03', appVersion: '0.1.0', createdAt: new Date().toISOString(), lastSeen: new Date().toISOString(), connected: true })
        }, 5000)
        return { code: 'K7P3M9QX', expiresAt: new Date(Date.now() + 300_000).toISOString(), payload: 'flyknit://pair?c=K7P3M9QX&s=http://10.0.0.5:8000', server: 'http://10.0.0.5:8000' }
      case 'mobile.unpair': {
        const i = mockPhones.findIndex((b) => b.id === p.id)
        if (i >= 0) mockPhones.splice(i, 1)
        return null
      }
      case 'files.saveBlob': {
        // 和真宿主一样每次一个子目录；文本记下来，点开查看时能读到
        const localPath = `C:\\Users\\demo\\AppData\\Local\\Temp\\paste\\${Math.random().toString(16).slice(2, 14)}\\${p.fileName}`
        if (String(p.mime).startsWith('text/')) {
          const bytes = Uint8Array.from(atob(p.base64), (c) => c.charCodeAt(0))
          mockPreviews[localPath] = { kind: 'text', text: new TextDecoder().decode(bytes), language: null }
        }
        if (String(p.mime).startsWith('image/')) {
          // 真宿主在任务运行时可能要过一会才处理完：界面不该等它才显示缩略图
          await sleep(1500)
          mockPreviews[localPath] = { kind: 'image', dataUrl: `data:${p.mime};base64,${p.base64}` }
        }
        return { fileName: p.fileName, localPath, mime: p.mime, size: Math.round((p.base64.length * 3) / 4) }
      }
      case 'window.toggleTopmost':
        return true
      default:
        return
    }
  }

  const dispatch = (message: any, files: File[] = []) => {
    void (async () => {
      try {
        const result = await handle(message.method, message.params ?? {}, files)
        handler({ kind: 'response', id: message.id, ok: true, result })
      } catch (e) {
        handler({ kind: 'response', id: message.id, ok: false, error: String(e) })
      }
    })()
  }

  return {
    send: (m) => dispatch(m),
    sendWithFiles: (m, files) => dispatch(m, files),
    onMessage: (h) => {
      handler = h
    },
  }
}
