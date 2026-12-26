/**
 * 与 WPF 宿主通信。
 *
 * 请求：页面 → 宿主  { kind: 'request', id, method, params }
 * 响应：宿主 → 页面  { kind: 'response', id, ok, result | error }
 * 事件：宿主 → 页面  { kind: 'event', event: HostEvent }
 *
 * 在普通浏览器中运行（npm run dev）时，使用 mockHost 模拟宿主。
 */
import type { ProjectInfo } from './features/projects/types'
import type { VoicePrefs } from './features/voice/types'
import type { MeetingAttachment, MeetingDetail, MeetingReply, MeetingState, MeetingStatus, MeetingSummary } from './features/meeting/types'
import type { CodeSearchResult, LspDiagnostic, LspReply, LspStatus, ScmResult, ScmStatus } from './features/code/types'
import type { DemoDraftText, DemoStatus, DemoStep } from './features/demo/types'
import type { DocModel } from './documents'
import type {
  RepoInfo,
  RefCard,
  PrWatchView,
  SubscriptionView,
  SplitItemView,
  GroupView,
  QueuedView,
  TaskView,
  SandboxStatus,
  SlashCommand,
  PluginInfo,
  WorkspaceEntry,
  WorkspaceListing,
  CodeFile,
  DocumentInfo,
  DocumentSaveResult,
  ChannelsInfo,
  MobileInfo,
  MobilePairCode,
  NetworkReport,
  UpdateCheckResult,
  AppInfo,
  ApprovalInfo,
  UpdateInfo,
  MemoryAddResult,
  MemoryConsolidateResult,
  MemoryKind,
  LibrarySkill,
  SkillSuite,
  McpVendor,
  McpRegistryItem,
  UserConnector,
  UserConnectorInput,
  UserConnectorList,
  MemoryOverview,
  SkillActionResult,
  SkillInspection,
  SkillInstallOutcome,
  ScheduledTask,
  HomeSceneList,
  WeeklyReport,
  WorkflowHint,
  AssetTemplate,
  SecurityEvent,
  ExportResult,
  NetworkAllowlist,
  OutputFile,
  PreviewDoc,
  ShortcutInfo,
  StorageInfo,
  UsageStats,
  Permission,
  WorkspaceInfo,
  AttachmentRef,
  AskAnswerInput,
  ContextUsage,
  ConfirmChoice,
  Conversation,
  Expert,
  Team,
  Notice,
  SoundEvents,
  NoticeList,
  TeamInput,
  TeamNote,
  TeamRunRecord,
  HostEvent,
  Mode,
  ModelInfo,
  SecurityItem,
  SkillInfo,
  SpeechResult,
  Theme,
  UiLanguage,
  UiMessage,
  LibraryFolder,
  LibraryItem,
  LearnedSkillStatus,
  MemoryMetrics,
  PlanItem,
  KeepAwakeMode,
  PersonaInfo,
  PersonaUpdate,
  SubtaskDto,
  InterjectMode,
  PendingInput,
  RunsList,
  ChangeTurn,
  TerminalRun,
  RevertOutcome,
} from './types'
import { i18n } from './i18n'

type Pending = { resolve: (v: unknown) => void; reject: (e: Error) => void }
type Listener = (e: HostEvent) => void

export interface HostTransport {
  send(message: unknown): void
  sendWithFiles(message: unknown, files: File[]): void
  onMessage(handler: (data: unknown) => void): void
}

function webViewTransport(): HostTransport | null {
  const wv = window.chrome?.webview
  if (!wv) return null
  return {
    send: (m) => wv.postMessage(m),
    sendWithFiles: (m, files) => wv.postMessageWithAdditionalObjects(m, files),
    onMessage: (h) => wv.addEventListener('message', (e) => h(e.data)),
  }
}

/**
 * 没有宿主（npm run dev 在普通浏览器里跑）时用的模拟宿主。按需加载：正式版里永远有宿主，
 * 不用把两百多 KB 的模拟数据打进主包。加载完之前发出的消息先排队。
 */
function lazyMockTransport(): HostTransport {
  let host: HostTransport | null = null
  let handler: ((data: unknown) => void) | null = null
  const queued: ((t: HostTransport) => void)[] = []
  void import('./mockHost').then(({ createMockHost }) => {
    host = createMockHost()
    if (handler) host.onMessage(handler)
    for (const run of queued.splice(0)) run(host)
  })
  return {
    send: (m) => (host ? host.send(m) : void queued.push((t) => t.send(m))),
    sendWithFiles: (m, files) => (host ? host.sendWithFiles(m, files) : void queued.push((t) => t.sendWithFiles(m, files))),
    onMessage: (h) => {
      handler = h
      host?.onMessage(h)
    },
  }
}

class Bridge {
  private seq = 0
  private pending = new Map<string, Pending>()
  private listeners = new Set<Listener>()
  readonly isMock: boolean
  private transport: HostTransport

  constructor() {
    const real = webViewTransport()
    this.isMock = real === null
    this.transport = real ?? lazyMockTransport()
    this.transport.onMessage((data) => this.receive(data))
  }

  private receive(raw: unknown) {
    // 只在开发时打：正式环境长任务里每秒几十条，全进控制台缓冲白占内存
    if (import.meta.env.DEV) console.debug('[flyknit] host →', raw)
    const data = (typeof raw === 'string' ? JSON.parse(raw) : raw) as {
      kind: string
      id?: string
      ok?: boolean
      result?: unknown
      error?: string
      event?: HostEvent
    }
    if (data.kind === 'response' && data.id) {
      const p = this.pending.get(data.id)
      if (!p) return
      this.pending.delete(data.id)
      if (data.ok) p.resolve(data.result)
      else p.reject(new Error(data.error || 'Unknown error'))
    } else if (data.kind === 'event' && data.event) {
      for (const l of this.listeners) l(data.event)
    }
  }

  /** timeoutMs 为 0 表示不限时（弹系统对话框等用户操作的调用） */
  private call<T>(method: string, params: Record<string, unknown> = {}, files?: File[], timeoutMs = 20000): Promise<T> {
    const id = `r${++this.seq}`
    const message = { kind: 'request', id, method, params }
    return new Promise<T>((resolve, reject) => {
      // 宿主 20 秒未响应视为失败，避免界面一直空白；要等浏览器登录这类调用自己给更长的时间。
      // 给用户看的是一句友好的话，具体是哪个调用写到控制台里
      const timer =
        timeoutMs > 0
          ? window.setTimeout(() => {
              if (!this.pending.delete(id)) return
              console.warn(`[flyknit] host timeout: ${method} (${timeoutMs}ms)`)
              reject(new Error(i18n.global.t('ui.common.hostTimeout')))
            }, timeoutMs)
          : undefined
      this.pending.set(id, {
        resolve: (v) => {
          clearTimeout(timer)
          ;(resolve as (v: unknown) => void)(v)
        },
        reject: (e) => {
          clearTimeout(timer)
          reject(e)
        },
      })
      if (files && files.length) this.transport.sendWithFiles(message, files)
      else this.transport.send(message)
    })
  }

  on(listener: Listener): () => void {
    this.listeners.add(listener)
    return () => this.listeners.delete(listener)
  }

  // ---------- 应用 ----------
  init = () => this.call<AppInfo>('app.init')
  setLanguage = (language: UiLanguage) => this.call<void>('settings.setLanguage', { language })
  setTheme = (theme: Theme) => this.call<void>('settings.setTheme', { theme })
  openMemoryFolder = () => this.call<void>('settings.openMemoryFolder')
  hideWindow = () => this.call<void>('window.hide')
  minimizeWindow = () => this.call<void>('window.minimize')
  toggleTopmost = () => this.call<boolean>('window.toggleTopmost')
  toggleMaximize = () => this.call<boolean>('window.toggleMaximize')
  /** 从窗口边缘开始调整大小（无边框窗口自己实现） */
  startResize = (direction: string) => this.call<void>('window.startResize', { direction })
  /** WebView2 运行时太旧、页面拖动区域不可用时由宿主拖动窗口（appRegion.ts） */
  startDrag = () => this.call<void>('window.startDrag')
  setLearning = (enabled: boolean) => this.call<void>('settings.setLearning', { enabled })
  setMaxSteps = (value: number) => this.call<number>('settings.setMaxSteps', { value })
  /** 自动压缩线（万 token，0 = 自动）；返回实际生效的 token 数（0 = 按模型上下文长度的比例） */
  setCompactAt = (value: number) => this.call<{ value: number; tokens: number }>('settings.setCompactAt', { value })
  setWindowBackground = (color: string) => this.call<void>('window.setBackground', { color })
  setNotifications = (enabled: boolean) =>
    this.call<{ ok: boolean; message: string; enabled: boolean }>('settings.setNotifications', { enabled })

  // ---------- 记忆 ----------
  memoryOverview = () => this.call<MemoryOverview>('memory.list')
  deleteMemory = (id: string) => this.call<void>('memory.delete', { id })
  pinMemory = (id: string, pinned: boolean) => this.call<boolean>('memory.pin', { id, pinned })
  /** 过期的记忆仍然有效：从今天起重新算有效期 */
  renewMemory = (id: string) => this.call<boolean>('memory.renew', { id })
  addMemory = (kind: MemoryKind, text: string) => this.call<MemoryAddResult>('memory.add', { kind, text })
  // 整理要请求模型好几次，宿主那边最多等 8 分钟，这里多留一点
  consolidateMemory = () => this.call<MemoryConsolidateResult>('memory.consolidate', {}, undefined, 9 * 60_000)
  deleteEpisode = (id: string) => this.call<void>('episodes.delete', { id })
  deleteLearnedSkill = (name: string) => this.call<void>('skills.deleteLearned', { name })
  setLearnedSkillStatus = (name: string, status: LearnedSkillStatus) =>
    this.call<boolean>('skills.setLearnedStatus', { name, status })
  memoryMetrics = () => this.call<MemoryMetrics>('memory.metrics')

  // ---------- 会话 ----------
  listConversations = (query = '', trash = false) =>
    this.call<Conversation[]>('conversations.list', { query, trash })
  createConversation = (mode: Mode, modelId: number | null, workspace: string | null, permission: Permission, expertId: string | null = null, teamId: string | null = null) =>
    this.call<Conversation>('conversation.create', { mode, modelId, workspace, permission, expertId, teamId })
  listExperts = () => this.call<Expert[]>('experts.list')
  listTeams = () => this.call<Team[]>('teams.list')
  // ---------- 消息通知（docs/notices.md）----------
  /** 朗读（features/readaloud）：服务端配没配朗读模型；一段文字换成音频（base64）。失败时 kind 告诉界面要不要改用本机语音 */
  readAloudStatus = () => this.call<{ enabled: boolean; languages: string[] }>('readAloud.status')
  readAloudSynthesize = (text: string, language: string) =>
    this.call<{ ok: true; mime: string; data: string } | { ok: false; kind: string; message: string }>('readAloud.synthesize', { text, language }, undefined, 90_000)
  /** 语音对话（features/voice）：听一句、交给对话；浮层开着的对话这一轮回答口语化 */
  voiceStatus = () =>
    this.call<{ enabled: boolean; configured: boolean; leftSeconds: number; mic: boolean; prefs?: VoicePrefs }>('voice.status', {}, undefined, 20_000)
  voiceListen = (language: string) =>
    this.call<{ ok: boolean; turn: number; kind: string; message: string }>('voice.listen', { language }, undefined, 40_000)
  voiceCommit = () => this.call<{ ok: boolean }>('voice.commit', {})
  voiceCancel = () => this.call<{ ok: boolean }>('voice.cancel', {})
  voiceSession = (conversationId: string, active: boolean) => this.call<{ ok: boolean }>('voice.session', { conversationId, active })
  /** 第二期：唤醒词、说话打断的个人开关；语音确认；AI 念的时候听员工有没有开口 */
  voicePrefs = (wake: boolean, bargeIn: boolean) => this.call<VoicePrefs>('voice.prefs', { wake, bargeIn }, undefined, 30_000)
  /** 这句是不是本机快捷命令（打开程序 / 点按钮 / 翻页）：是的话语音浮层先转成办事再发，宿主这一轮自己再认一遍 */
  voiceQuick = (text: string) => this.call<{ quick: boolean }>('voice.quick', { text })
  voiceConfirmable = (requestId: string) => this.call<{ voice: boolean; reason: string }>('voice.confirmable', { requestId })
  voiceConfirm = (requestId: string, text: string) =>
    this.call<{ ok: boolean; answer: '' | 'yes' | 'no' | 'none'; reason: string }>('voice.confirm', { requestId, text })
  voiceMonitor = (on: boolean, language = '') => this.call<{ ok: boolean }>('voice.monitor', { on, language }, undefined, 20_000)
  /** 告诉宿主念到哪了（语音控制层用来认回声、念的时候不收声）：say = 开始念这一句；quiet = 念完了、停了 */
  voiceSpeech = (state: 'say' | 'quiet', text = '') => this.call<{ ok: boolean }>('voice.speech', { state, text })
  /** 录音纪要（features/meeting） */
  meetingStatus = () => this.call<MeetingStatus>('meeting.status', {}, undefined, 20_000)
  meetingStart = (language: string, mic: boolean, system: boolean, template = 'general') =>
    this.call<MeetingReply<{ state: MeetingState }>>('meeting.start', { language, mic, system, template }, undefined, 40_000)
  meetingPause = () => this.call<MeetingReply<{ state: MeetingState }>>('meeting.pause', {}, undefined, 20_000)
  meetingResume = () => this.call<MeetingReply<{ state: MeetingState }>>('meeting.resume', {}, undefined, 40_000)
  meetingSources = (mic: boolean, system: boolean) => this.call<MeetingReply<{ state: MeetingState }>>('meeting.sources', { mic, system })
  meetingNotes = (text: string) => this.call<{ ok: boolean }>('meeting.notes', { text })
  meetingStop = (notes: string) =>
    this.call<MeetingReply<{ id: string; title: string; durationMs: number; chars: number; segments: number; transcriptPath: string; audioPath: string }>>(
      'meeting.stop',
      { notes },
      undefined,
      40_000,
    )
  meetingList = () => this.call<MeetingSummary[]>('meeting.list')
  meetingLink = (id: string, conversationId: string) => this.call<{ ok: boolean }>('meeting.link', { id, conversationId })
  meetingGet = (id: string) => this.call<MeetingReply<MeetingDetail>>('meeting.get', { id })
  meetingTranslate = (id: string, index: number, target: string) =>
    this.call<MeetingReply<{ text: string }>>('meeting.translate', { id, index, target }, undefined, 60_000)
  meetingRetemplate = (id: string, template: string) =>
    this.call<MeetingReply<{ transcriptPath: string; chars: number; title: string; templateName: string }>>('meeting.retemplate', { id, template })
  /** 导出纪要：Word 传界面按 markdown 拆好的块，TXT 传文字；保存位置由员工在「另存为」里选 */
  meetingExport = (id: string, format: 'docx' | 'txt', content: { doc?: DocModel; text?: string }) =>
    this.call<{ ok: boolean; cancelled: boolean; kind?: string; message: string; path: string }>('meeting.export', { id, format, ...content }, undefined, 120_000)
  meetingUpdate = (id: string, fields: { title?: string; notes?: string; summary?: string; aiSummary?: string }) =>
    this.call<MeetingReply<{ title: string; notes: string; summary: string }>>('meeting.update', { id, ...fields })
  meetingAttach = (id: string, paths: string[]) =>
    this.call<MeetingReply<{ added: string[]; errors: string[]; message: string; attachments: MeetingAttachment[] }>>('meeting.attach', { id, paths }, undefined, 120_000)
  meetingDetach = (id: string, name: string) => this.call<MeetingReply<{ attachments: MeetingAttachment[] }>>('meeting.detach', { id, name })
  meetingDelete = (ids: string[]) => this.call<MeetingReply<{ deleted: number }>>('meeting.delete', { ids })
  meetingGroup = (ids: string[], group: string) => this.call<MeetingReply<{ changed: number; group: string }>>('meeting.group', { ids, group })
  meetingReminder = (on?: boolean) => this.call<{ ok: boolean; on: boolean }>('meeting.reminder', on === undefined ? {} : { on })
  /** 搜索面板（features/search）：按标题和内容找任务，内容命中的带片段 */
  searchConversations = (query: string, limit = 30) =>
    this.call<{ id: string; title: string; mode: Mode; workspace: string | null; expertId: string | null; updatedAt: string; snippet: string }[]>(
      'search.conversations',
      { query, limit },
    )
  noticeStatus = () => this.call<{ supported: boolean; unread: number }>('notices.status')
  listNotices = () => this.call<NoticeList>('notices.list')
  getNotice = (id: string) => this.call<Notice | null>('notices.get', { id })
  readNotice = (id: string) => this.call<boolean>('notices.read', { id })
  readAllNotices = () => this.call<boolean>('notices.readAll')
  // ---------- 首页场景卡片（features/home，docs/home-scenes.md）----------
  listHomeScenes = () => this.call<HomeSceneList>('homeScenes.list', {}, undefined, 15_000)
  useHomeScene = (id: string) => this.call<boolean>('homeScenes.use', { id })
  // 个人周报、做完后的流程提示（features/insights，docs/personal-insights.md）：IT 没开时宿主返回 null
  insightsWeekly = (offset: number) => this.call<{ report: WeeklyReport; seen: boolean } | null>('insights.weekly', { offset })
  insightsWeeklySeen = (week: string) => this.call<boolean>('insights.weeklySeen', { week })
  insightsHint = (conversationId: string) => this.call<WorkflowHint | null>('insights.hint', { conversationId })
  insightsHintsOff = () => this.call<boolean>('insights.hintsOff', {})
  // 我的模板（features/assets，docs/personal-assets.md）：IT 没开时 templates 返回 null，其余返回 ok=false
  assetTemplates = () => this.call<AssetTemplate[] | null>('assets.templates', {})
  assetSaveTemplate = (path: string, name: string, usage: string) =>
    this.call<{ ok: boolean; message: string; template: AssetTemplate | null }>('assets.saveTemplate', { path, name, usage })
  assetUpdateTemplate = (id: string, name: string, usage: string) => this.call<boolean>('assets.updateTemplate', { id, name, usage })
  assetDeleteTemplate = (id: string) => this.call<boolean>('assets.deleteTemplate', { id })
  assetUseTemplate = (id: string) => this.call<{ template: AssetTemplate; attachment: AttachmentRef } | null>('assets.useTemplate', { id })
  saveTeam = (id: string | null, team: TeamInput) => this.call<Team>('teams.save', { id: id ?? '', team })
  dissolveTeam = (id: string) => this.call<void>('teams.dissolve', { id })
  copyTeam = (id: string) => this.call<Team>('teams.copy', { id })
  /** 这个对话最近一次团队任务（本地存的面板数据） */
  getTeamRun = (conversationId: string) => this.call<TeamRunRecord | null>('team.run', { conversationId })
  rateTeamRun = (conversationId: string, runId: string, rating: number, feedback: string) =>
    this.call<TeamRunRecord | null>('team.rate', { conversationId, runId, rating, feedback })
  listTeamNotes = (teamId: string) => this.call<TeamNote[]>('team.notes', { teamId })
  addTeamNote = (teamId: string, text: string, kind: TeamNote['kind']) => this.call<TeamNote>('team.addNote', { teamId, text, kind })
  deleteTeamNote = (teamId: string, noteId: string) => this.call<void>('team.deleteNote', { teamId, noteId })
  /** 计划卡：start（removed = 去掉的成员）/ revise（text = 让队长怎么改）/ cancel */
  teamPlanAnswer = (requestId: string, action: 'start' | 'revise' | 'cancel', removed: string[], text: string) =>
    this.call<boolean>('team.planAnswer', { requestId, action, removed, text })
  stopTeamMember = (conversationId: string, expertId: string) => this.call<boolean>('team.stopMember', { conversationId, expertId })
  enhancePrompt = (text: string, mode: Mode, conversationId: string | null, expertId: string | null) =>
    this.call<{ text: string }>('prompt.enhance', { text, mode, conversationId, expertId }, undefined, 90_000)
  setWorkspace = (id: string, path: string | null) => this.call<void>('conversation.setWorkspace', { id, path })
  setPermission = (id: string, permission: Permission) => this.call<void>('conversation.setPermission', { id, permission })
  setModel = (id: string, modelId: number | null) => this.call<void>('conversation.setModel', { id, modelId })
  renameConversation = (id: string, title: string) => this.call<void>('conversation.rename', { id, title })
  deleteConversation = (id: string) => this.call<void>('conversation.delete', { id })
  restoreConversation = (id: string) => this.call<void>('conversation.restore', { id })
  purgeConversation = (id: string) => this.call<void>('conversation.purge', { id })
  pinConversation = (id: string, pinned: boolean) => this.call<void>('conversation.pin', { id, pinned })
  setMode = (id: string, mode: Mode) => this.call<void>('conversation.setMode', { id, mode })
  setTranslate = (id: string, from: string, to: string) =>
    this.call<void>('conversation.setTranslate', { id, from, to })
  loadMessages = (id: string) => this.call<UiMessage[]>('messages.load', { id })
  /** 对话保存的任务计划（重新打开对话时显示） */
  loadPlan = (id: string) => this.call<PlanItem[]>('conversations.plan', { id })

  // ---------- 模型与技能 ----------
  listModels = (refresh = false) => this.call<ModelInfo[]>('models.list', { refresh })
  setDefaultModel = (modelId: number | null) => this.call<void>('settings.setDefaultModel', { modelId })
  listSkills = () => this.call<SkillInfo[]>('skills.list')
  /** 不传路径时弹文件夹选择框 */
  openSkillsFolder = (path?: string) => this.call<void>('skills.openFolder', path ? { path } : {}, undefined, path ? undefined : 0)
  setSkillEnabled = (name: string, enabled: boolean) => this.call<SkillActionResult>('skills.setEnabled', { name, enabled })
  uninstallSkill = (name: string) => this.call<SkillActionResult>('skills.uninstall', { name })
  /** 选择 zip 文件安装；取消选择返回 null */
  inspectSkill = (path?: string) =>
    this.call<{ path: string; inspection: SkillInspection } | null>('skills.inspect', path ? { path } : {}, undefined, path ? 60_000 : 0)
  installSkill = (path?: string) => this.call<SkillInstallOutcome | null>('skills.install', path ? { path } : {}, undefined, path ? 180_000 : 0)
  installSkillFolder = (path?: string) =>
    this.call<SkillInstallOutcome | null>('skills.installFolder', path ? { path } : {}, undefined, path ? 180_000 : 0)
  installSkillFromUrl = (url: string) => this.call<SkillInstallOutcome>('skills.installFromUrl', { url }, undefined, 200_000)
  skillLibrary = () => this.call<LibrarySkill[]>('skills.library')
  /** 技能广场的套件（旧服务端没有：空列表） */
  skillSuites = () => this.call<SkillSuite[]>('skills.suites')

  // ---------- MCP 连接器（和技能是两组调用，互不影响） ----------
  listMcp = (refresh = false) => this.call<McpVendor[]>('mcp.list', { refresh })
  /** 可能要等浏览器登录，最长几分钟；结果（成功或原因）在返回值里 */
  connectMcp = (id: string, values: Record<string, string>) =>
    this.call<{ ok: boolean; message: string; vendor: McpVendor | null }>('mcp.connect', { id, values }, undefined, 6 * 60_000)
  cancelMcp = (id: string) => this.call<void>('mcp.cancel', { id })
  disconnectMcp = (id: string, forget: boolean) => this.call<McpVendor | null>('mcp.disconnect', { id, forget })
  /** 员工自己添加的连接器（docs/user-connectors.md）：开关和检查在服务端 */
  listMyConnectors = () => this.call<UserConnectorList>('mcp.mine.list')
  saveMyConnector = (connector: UserConnectorInput, id?: string) =>
    this.call<{ ok: boolean; message: string; connector?: UserConnector }>('mcp.mine.save', { id: id ?? null, connector })
  deleteMyConnector = (id: string) => this.call<{ ok: boolean; message: string }>('mcp.mine.delete', { id })
  searchMcpRegistry = (q: string) => this.call<McpRegistryItem[]>('mcp.mine.search', { q }, undefined, 30_000)
  mcpRegistryDraft = (name: string) => this.call<UserConnectorInput>('mcp.mine.registry', { name }, undefined, 30_000)
  openMcpLog = (id: string) => this.call<boolean>('mcp.openLog', { id })
  // 从技能库下载安装，宿主最多等 3 分钟
  installSkillFromLibrary = (name: string) => this.call<SkillInstallOutcome>('skills.installFromLibrary', { name }, undefined, 200_000)

  // ---------- 工作区与权限 ----------
  listWorkspaces = () => this.call<WorkspaceInfo[]>('workspaces.list')
  /** 不传 path 时弹出文件夹选择框；取消返回 null */
  addWorkspace = (path?: string) => this.call<string | null>('workspaces.add', path ? { path } : {}, undefined, path ? undefined : 0)
  removeWorkspace = (path: string) => this.call<WorkspaceInfo[]>('workspaces.remove', { path })
  reorderWorkspaces = (paths: string[]) => this.call<WorkspaceInfo[]>('workspaces.reorder', { paths })
  reorderConversations = (ids: string[]) => this.call<void>('conversations.reorder', { ids })
  setDefaultWorkspace = (path: string | null) => this.call<void>('settings.setDefaultWorkspace', { path })
  setDefaultPermission = (permission: Permission) => this.call<void>('settings.setDefaultPermission', { permission })
  // ---------- 定时任务 ----------
  listSchedules = () => this.call<ScheduledTask[]>('schedules.list')
  saveSchedule = (task: Partial<ScheduledTask>) => this.call<ScheduledTask>('schedules.save', task as Record<string, unknown>)
  setScheduleEnabled = (id: string, enabled: boolean) => this.call<ScheduledTask | null>('schedules.setEnabled', { id, enabled })
  deleteSchedule = (id: string) => this.call<void>('schedules.delete', { id })
  runSchedule = (id: string) => this.call<{ ok: boolean; message: string; conversationId: string | null }>('schedules.run', { id })

  usageStats = () => this.call<UsageStats>('usage.stats')

  setFontScale = (scale: number) => this.call<number>('settings.setFontScale', { scale })
  setNotificationSound = (sound: string) =>
    this.call<{ ok: boolean; message: string; sound: string }>('settings.setNotificationSound', { sound })
  previewSound = (sound: string, cue: 'done' | 'attention' | 'failed' = 'done') => this.call<void>('settings.previewSound', { sound, cue })
  setSoundEvents = (events: Partial<SoundEvents>) => this.call<SoundEvents>('settings.setSoundEvents', events)
  setAutoStart = (enabled: boolean) => this.call<{ ok: boolean; message: string; enabled: boolean }>('settings.setAutoStart', { enabled })
  setExplorerMenu = (enabled: boolean) => this.call<void>('settings.setExplorerMenu', { enabled })
  setKeepAwake = (mode: KeepAwakeMode) => this.call<{ ok: boolean; message: string; mode: KeepAwakeMode }>('settings.setKeepAwake', { mode })
  getPersona = () => this.call<PersonaInfo>('persona.get')
  setPersona = (update: PersonaUpdate) =>
    this.call<{ ok: boolean; message: string; persona: PersonaInfo | null }>('persona.set', update as Record<string, unknown>)
  setProxy = (mode: string, url: string, user: string, password: string) =>
    this.call<{ ok: boolean; message: string }>('settings.setProxy', { mode, url, user, password })
  testProxy = () => this.call<{ ok: boolean; message: string }>('settings.testProxy')
  storageInfo = () => this.call<StorageInfo>('storage.info')
  openDataFolder = () => this.call<void>('storage.openDataFolder')
  listShortcuts = () => this.call<ShortcutInfo[]>('shortcuts.list')
  setShortcut = (id: string, binding: string) =>
    this.call<{ ok: boolean; reason: string; conflictsWith?: string; shortcuts?: ShortcutInfo[] }>('shortcuts.set', { id, binding })
  resetShortcuts = (id?: string) => this.call<ShortcutInfo[]>('shortcuts.reset', { id })

  /** 安全中心：读取全部条目 / 改一项（锁住的会被宿主拒绝） */
  securitySettings = () => this.call<SecurityItem[]>('security.settings', {})
  setSecurityItem = (key: string, value: boolean | number) =>
    this.call<{ ok: boolean; message: string; items: SecurityItem[] }>('security.setItem', { key, value })
  openBackupFolder = () => this.call<void>('security.openBackups', {})

  /** 语音输入：开始录音 / 停止并转写 / 放弃 */
  startSpeech = () => this.call<{ ok: boolean; reason?: string; message?: string }>('speech.start', {})
  stopSpeech = (language: string) => this.call<SpeechResult>('speech.stop', { language })
  cancelSpeech = () => this.call<void>('speech.cancel', {})

  /** 用系统默认应用打开 */
  launchFile = (path: string) => this.call<{ ok: boolean; message: string }>('files.launch', { path })
  /** 在资源管理器中定位 */
  /** 面板拆成独立窗口（task.md B5）：tab / file 带过去，打开后显示同一个标签 / 文件 */
  openPanelWindow = (conversationId: string, tab: string | null, file: string | null) =>
    this.call<boolean>('panelWindow.open', { conversationId, tab, file })
  closePanelWindow = () => this.call<void>('panelWindow.close')
  revealFile = (path: string) => this.call<{ ok: boolean; message: string }>('files.reveal', { path })
  /** 读取预览内容 */
  /** 预览里点「下载」：员工在保存框里选位置，复制一份过去 */
  saveFileCopy = (path: string) =>
    this.call<{ ok: boolean; cancelled: boolean; path: string; message: string }>('files.saveCopy', { path }, undefined, 10 * 60_000)
  previewFile = (path: string) => this.call<PreviewDoc>('files.preview', { path }, undefined, 40_000)
  /** 告诉宿主当前打开的是哪个任务（决定要不要弹系统通知） */
  setActiveConversation = (id: string | null) => this.call<void>('ui.activeConversation', { id })
  securityEvents = (decision = '', limit?: number) => this.call<SecurityEvent[]>('security.list', { decision, limit })
  clearSecurityEvents = () => this.call<void>('security.clear')
  /** 把本机安全记录导出成 CSV（宿主弹另存为对话框） */
  exportSecurityEvents = (ids?: number[]) => this.call<ExportResult>('security.export', ids ? { ids } : {}, undefined, 0)
  networkAllowlist = () => this.call<NetworkAllowlist>('security.network')
  listApprovals = () => this.call<ApprovalInfo[]>('approvals.list')
  revokeApproval = (id: string) => this.call<void>('approvals.revoke', { id })
  clearApprovals = () => this.call<void>('approvals.clear')

  /** 深度思考 / 联网开关（写本地，下一轮生效） */
  setChatPrefs = (prefs: { deepThinking?: boolean; webSearch?: boolean }) =>
    this.call<void>('settings.setChatPrefs', prefs)

  // ---------- 对话 ----------
  send = (conversationId: string, text: string, attachments: AttachmentRef[], messageId: string) =>
    this.call<{ pending?: boolean } | null>('chat.send', { conversationId, text, attachments, messageId })
  regenerate = (conversationId: string) => this.call<void>('chat.regenerate', { conversationId })
  editMessage = (conversationId: string, messageId: string, text: string, newMessageId: string) =>
    this.call<void>('chat.edit', { conversationId, messageId, text, newMessageId })
  feedback = (conversationId: string, id: string, value: number | null) =>
    this.call<void>('message.feedback', { conversationId, id, value })
  /** 演示一遍，AI 学会（docs/demonstrations.md） */
  demoStatus = () => this.call<DemoStatus>('demo.status')
  /** 桌面程序会先倒数 3 秒（员工在倒数时取消 → error: 'cancelled'），所以超时放宽 */
  demoStart = (source: 'browser' | 'desktop', title: string) =>
    this.call<{ ok: boolean; error?: string }>('demo.start', { source, title }, undefined, 60_000)
  demoPause = (paused: boolean) => this.call<{ ok: boolean; paused: boolean }>('demo.pause', { paused })
  demoUndo = () => this.call<{ ok: boolean; removed?: number | null }>('demo.undo')
  demoStop = () => this.call<{ ok: boolean; steps?: DemoStep[]; dropped?: number; error?: string }>('demo.stop')
  demoCancel = () => this.call<{ ok: boolean }>('demo.cancel')
  demoDraft = (steps: DemoStep[], title: string, lang: string, polish: boolean) =>
    this.call<{ ok: boolean; draft?: DemoDraftText; polished?: boolean; error?: string }>('demo.draft', { steps, title, lang, polish }, undefined, 90_000)
  demoSaveSkill = (name: string, description: string, body: string) =>
    this.call<{ ok: boolean; name?: string | null; error?: string | null }>('demo.saveSkill', { name, description, body })
  demoSaveShortcut = (name: string, title: string, template: string) =>
    this.call<{ ok: boolean; error?: string | null }>('demo.saveShortcut', { name, title, template })
  /** 效果排行（docs/run-outcomes.md）：IT 开没开、点踩原因有哪些 */
  // 工作区快照（features/snapshots，审计 S-04）
  snapshotStatus = () => this.call<{ enabled: boolean }>('snapshot.status')
  snapshotList = (workspace: string) =>
    this.call<{ id: string; at: string; label: string; conversationId: string }[]>('snapshot.list', { workspace })
  snapshotRestore = (workspace: string, id: string) =>
    this.call<{ ok: boolean; message: string; restored: number; keptNewFiles: string[]; beforeRestore: string | null }>('snapshot.restore', { workspace, id }, undefined, 120000)
  snapshotClear = (workspace: string) => this.call<{ ok: boolean }>('snapshot.clear', { workspace })
  outcomesStatus = () => this.call<{ enabled: boolean; reasons: string[] }>('outcomes.status')
  /** 点踩时选的原因和一句话（👍 / 取消评价由 message.feedback 记） */
  outcomesRate = (messageId: string, rating: number, reason: string, comment: string) =>
    this.call<void>('outcomes.rate', { messageId, rating, reason, comment })
  stop = (conversationId: string) => this.call<void>('chat.stop', { conversationId })
  /** 运行中又发一句。返回 false：已经不在运行了，照常发送 */
  interject = (conversationId: string, text: string, mode: InterjectMode, messageId: string, attachments: AttachmentRef[] = []) =>
    this.call<boolean>('chat.interject', { conversationId, text, mode, messageId, attachments })
  /** 把 AI 浏览器窗口叫到前面 */
  showBrowser = () => this.call<void>('browser.show')
  /** 员工自己在浏览器窗口里打开网址（侧面板「浏览器」）。AI 正在操作时 ok=false（只把窗口叫到前面） */
  openBrowser = (url: string) => this.call<{ ok: boolean; error?: string | null }>('browser.open', { url })
  /** 侧聊：顺便问一句，读任务对话、不写回。答案通过 sidechat.delta / done / error 事件推回来 */
  askSide = (conversationId: string, requestId: string, question: string, history: { role: string; content: string }[]) =>
    this.call<void>('sidechat.ask', { conversationId, requestId, question, history })
  stopSide = (requestId: string) => this.call<void>('sidechat.stop', { requestId })
  /** 终端：这个对话里 AI 执行过的命令（带输出） */
  listTerminal = (conversationId: string) => this.call<TerminalRun[]>('terminal.list', { conversationId })
  /** 快捷指令：IT 发布的 + 自己的 */
  listCommands = () => this.call<{ it: SlashCommand[]; mine: SlashCommand[] }>('commands.list', {}, undefined, 15_000)
  listPlugins = () => this.call<{ ok: boolean; items: PluginInfo[] }>('plugins.list', {}, undefined, 15_000)
  saveCommands = (items: SlashCommand[]) => this.call<{ ok: boolean; message: string }>('commands.save', { items })
  /** 右侧「文件」标签：列工作区里的一个文件夹（path 是相对工作区的路径，空 = 工作区本身） */
  listWorkspace = (conversationId: string, path: string) => this.call<WorkspaceListing>('workspace.list', { conversationId, path })
  /** 编码模式底部终端：员工自己的 PowerShell（宿主 pty.*，开发者工具开着、Windows 上才能开） */
  openPty = (conversationId: string, cols: number, rows: number) =>
    this.call<{ ok: boolean; id: string; title: string; cwd?: string; message: string }>('pty.open', { conversationId, cols, rows })
  writePty = (id: string, data: string) => this.call<boolean>('pty.write', { id, data })
  resizePty = (id: string, cols: number, rows: number) => this.call<boolean>('pty.resize', { id, cols, rows })
  closePty = (id: string) => this.call<boolean>('pty.close', { id })
  /** 员工往 AI 的后台命令（伪控制台里跑的）敲字、调整大小 */
  writePtyRun = (conversationId: string, runId: string, data: string) => this.call<boolean>('pty.runWrite', { conversationId, runId, data })
  resizePtyRun = (conversationId: string, runId: string, cols: number, rows: number) =>
    this.call<boolean>('pty.runResize', { conversationId, runId, cols, rows })
  /** 编码模式：在项目文件树里新建文件 / 文件夹（只在工作区里，已经有同名的不覆盖） */
  createCode = (conversationId: string, parent: string, name: string, directory: boolean) =>
    this.call<{ ok: boolean; path: string; message: string }>('code.create', { conversationId, parent, name, directory })
  /** 编码模式：告诉宿主员工现在在看什么（AI 每轮据此知道「这个项目」「这个文件」指哪个）；返回推断出的当前项目 */
  codeFocus = (conversationId: string, focus: { activeFile: string; line: number; selectionFrom: number; selectionTo: number; openFiles: string[] }) =>
    this.call<{ projectRoot: string | null; projectName: string; workspace: string; narrower: boolean }>('code.focus', { conversationId, ...focus })
  /** 新任务带上旧任务的交接摘要：等摘要整理好才返回；第一句话发出时宿主放进参考资料（只给一次） */
  /** 编码模式的全局搜索：只在这个任务的工作区里找（宿主最多找 20 秒，匹配太多时截断） */
  codeSearch = (conversationId: string, q: { query: string; regex: boolean; matchCase: boolean; wholeWord: boolean; include: string; exclude: string }) =>
    this.call<CodeSearchResult>('code.search', { conversationId, ...q }, undefined, 30_000)
  // ---------- 源代码管理（编码模式左栏，宿主 Core/Git/SourceControl） ----------
  scmStatus = (conversationId: string) => this.call<ScmStatus>('scm.status', { conversationId }, undefined, 30_000)
  /** 文件在上次提交里的内容（对比用）；新文件 exists=false */
  scmHead = (conversationId: string, path: string) => this.call<{ ok: boolean; message: string; text: string; exists: boolean }>('scm.head', { conversationId, path })
  scmStage = (conversationId: string, paths: string[]) => this.call<ScmResult>('scm.stage', { conversationId, paths }, undefined, 60_000)
  scmUnstage = (conversationId: string, paths: string[]) => this.call<ScmResult>('scm.unstage', { conversationId, paths }, undefined, 60_000)
  /** 丢弃改动（界面先确认）：跟踪的恢复原样，没跟踪的新文件删掉 */
  scmDiscard = (conversationId: string, paths: string[]) => this.call<ScmResult>('scm.discard', { conversationId, paths }, undefined, 60_000)
  scmCommit = (conversationId: string, message: string, stageAll: boolean) => this.call<ScmResult>('scm.commit', { conversationId, message, stageAll }, undefined, 60_000)
  /** 推送（界面先确认） */
  scmPush = (conversationId: string) => this.call<ScmResult>('scm.push', { conversationId }, undefined, 120_000)
  scmPull = (conversationId: string) => this.call<ScmResult>('scm.pull', { conversationId }, undefined, 120_000)
  /** AI 根据改动写提交说明（经服务端网关） */
  scmMessage = (conversationId: string) => this.call<ScmResult & { text?: string }>('scm.message', { conversationId }, undefined, 90_000)
  // ---------- 语言服务（编码模式，宿主 Core/Lsp） ----------
  lspStatus = (conversationId: string) => this.call<LspStatus>('lsp.status', { conversationId })
  /** 信任 / 不再信任这个项目（语言服务会运行项目里的部分代码） */
  lspTrust = (conversationId: string, trust: boolean) => this.call<{ ok: boolean }>('lsp.trust', { conversationId, trust })
  /** 把编辑器里现在的内容告诉语言服务 */
  lspSync = (conversationId: string, path: string, text: string) => this.call<LspReply>('lsp.sync', { conversationId, path, text }, undefined, 60_000)
  lspClose = (conversationId: string, path: string) => this.call<LspReply>('lsp.close', { conversationId, path })
  /** 转发一个只读请求（补全、悬停、跳转……）；带上 text 时先同步内容 */
  lspRequest = (conversationId: string, path: string, method: string, params: Record<string, unknown>, text?: string) =>
    this.call<LspReply & { result?: unknown }>('lsp.request', { conversationId, path, method, params, text }, undefined, 30_000)
  lspDiagnostics = (conversationId: string, path: string, wait = true) =>
    this.call<LspReply & { diagnostics?: LspDiagnostic[] }>('lsp.diagnostics', { conversationId, path, wait }, undefined, 30_000)
  /** 重命名在没打开的文件里的改动：宿主写进工作区里的文件 */
  lspApplyEdit = (conversationId: string, edits: { path: string; edits: unknown[] }[]) =>
    this.call<LspReply & { changed?: string[] }>('lsp.applyEdit', { conversationId, edits }, undefined, 60_000)
  // ---------- 跨电脑同步（features/roaming，宿主 Core/Roaming，docs/roaming.md） ----------
  roamingStatus = () => this.call<RoamingStatus>('roaming.status')
  roamingSync = () => this.call<RoamingStatus>('roaming.sync', {}, undefined, 5 * 60_000)
  /** 员工自己勾 / 取消「同步长期记忆」（还要 IT 打开 roaming_memory），勾上后马上同步一次 */
  roamingMemory = (on: boolean) => this.call<RoamingStatus>('roaming.memory', { on }, undefined, 2 * 60_000)
  /** 员工自己取消 / 恢复「同步对话记录」（IT 打开 roaming_chats 后默认同步），改完马上同步一次 */
  roamingChats = (on: boolean) => this.call<RoamingStatus>('roaming.chats', { on }, undefined, 5 * 60_000)

  // ---------- 换电脑的迁移包（features/migration，宿主 Core/Migration） ----------
  migrationStatus = () => this.call<{ allowed: boolean; history: import('./features/migration/store').MigrationHistoryEntry[] }>('migration.status')
  /** 宿主弹「保存到哪」：等员工选，超时放长 */
  migrationExport = (password: string, memory: boolean) =>
    this.call<{ ok: boolean; message: string; path?: string; conversations?: number; schedules?: number; projects?: number; memories?: number }>(
      'migration.export', { password, memory }, undefined, 10 * 60_000)
  migrationImport = (password: string) =>
    this.call<{ ok: boolean; message: string; result?: import('./features/migration/store').MigrationHistoryEntry }>('migration.import', { password }, undefined, 10 * 60_000)
  // ---------- 密码保管箱（features/vault，宿主 Core/Credentials）：方法名 vault.xxx，永远拿不到密码 ----------
  vault = <T>(method: string, params: Record<string, unknown> = {}) => this.call<T>(`vault.${method}`, params)
  // ---------- 敏感保护（features/privacy，宿主 Core/Dlp）：发送前检查、我的保护词 ----------
  dlp = <T>(method: string, params: Record<string, unknown> = {}, timeoutMs = 20_000) => this.call<T>(`dlp.${method}`, params, undefined, timeoutMs)
  // ---------- 分享对话（features/share，宿主 Core/Sharing）：方法名 share.xxx，回应原样交给 features/share/store ----------
  share = <T>(method: string, params: Record<string, unknown> = {}) => this.call<T>(`share.${method}`, params, undefined, 30_000)
  // ---------- AI 专用文件夹（features/trust，宿主 Security/TrustedFolders.cs） ----------
  /** 自动审核（权限菜单的开关，宿主 Security/AutoReviewFeature）。IT 没打开 auto_review 时 allowed=false */
  reviewGet = () => this.call<{ ok: boolean; allowed: boolean; on: boolean }>('review.get', {})
  reviewSet = (on: boolean) => this.call<{ ok: boolean; allowed: boolean; on: boolean }>('review.set', { on })
  trustGet = (workspace: string) => this.call<{ allowed: boolean; trusted: boolean; reason: string }>('trust.get', { workspace })
  trustSet = (workspace: string, trusted: boolean) => this.call<{ ok: boolean; message: string; trusted: boolean }>('trust.set', { workspace, trusted })
  // ---------- 项目（左侧「项目」，features/projects） ----------
  projectList = () => this.call<ProjectInfo[]>('project.list')
  projectCreate = (p: { name: string; goal: string; notes: string; path?: string; parent?: string }) =>
    this.call<{ ok: boolean; message: string; id?: string; path?: string }>('project.create', p)
  projectUpdate = (id: string, patch: { name?: string; goal?: string; notes?: string }) => this.call<{ ok: boolean; message: string }>('project.update', { id, ...patch })
  projectRemove = (id: string) => this.call<{ ok: boolean }>('project.remove', { id })
  projectOpen = (id: string) => this.call<{ ok: boolean }>('project.open', { id })
  /** 参考文件夹：不传 path 时宿主弹出选文件夹（只选，不加进工作区） */
  projectAddReference = (id: string, path?: string) =>
    this.call<{ ok: boolean; message: string; path?: string }>('project.addReference', { id, path }, undefined, 10 * 60_000)
  projectRemoveReference = (id: string, path: string) => this.call<{ ok: boolean }>('project.removeReference', { id, path })
  projectSetPrimaryReference = (id: string, path: string) => this.call<{ ok: boolean }>('project.setPrimaryReference', { id, path })
  projectRemoveMemory = (id: string, memoryId: string) => this.call<{ ok: boolean }>('project.removeMemory', { id, memoryId })
  codeHandoff = (conversationId: string, from: string) => this.call<{ ok: boolean; message: string; summary?: string }>('code.handoff', { conversationId, from })
  /** 不带了（还在整理的也取消） */
  codeHandoffClear = (conversationId: string) => this.call<{ ok: boolean }>('code.handoffClear', { conversationId })
  /** 用员工自己装的 VS Code 打开这个对话的工作区（带了文件就跳过去） */
  openInVsCode = (conversationId: string, path = '', line = 0) =>
    this.call<{ ok: boolean; message: string }>('code.openInVsCode', { conversationId, path, line })
  /** 编码模式：读工作区里的一个文件（只读工作区里的；二进制、太大的只读） */
  loadCode = (conversationId: string, path: string) => this.call<CodeFile>('code.load', { conversationId, path })
  /** 编码模式：保存。version 是打开时的版本，期间被 AI 改过返回 conflict（不覆盖） */
  saveCode = (conversationId: string, path: string, text: string, version: string) =>
    this.call<DocumentSaveResult>('code.save', { conversationId, path, text, version })
  // 仓库和 PR（开发者工具开着时）
  repoInfo = (conversationId: string) => this.call<RepoInfo | null>('repo.info', { conversationId })
  repoBranches = (conversationId: string) => this.call<string[]>('repo.branches', { conversationId })
  repoBranch = (conversationId: string, name: string, create: boolean) =>
    this.call<{ ok: boolean; message: string }>('repo.branch', { conversationId, name, create }, undefined, 60_000)
  /** 聊天里 PR / Issue 链接的悬停卡片；开发者工具没开、gh 查不到时返回 null */
  refCard = (url: string) => this.call<RefCard | null>('repo.card', { url }, undefined, 30_000)
  repoOpen = (conversationId: string, what: 'repo' | 'branch' | 'pr', id = '') => this.call<boolean>('repo.open', { conversationId, what, id })
  // 沙箱任务（本机 Docker）
  sandboxStatus = (conversationId: string) => this.call<SandboxStatus>('sandbox.status', { conversationId }, undefined, 30_000)
  /** 关的时候要删容器，可能要几秒 */
  setSandbox = (conversationId: string, on: boolean) =>
    this.call<{ ok: boolean; message: string }>('sandbox.set', { conversationId, on }, undefined, 60_000)
  prList = (conversationId: string) => this.call<PrWatchView[]>('pr.list', { conversationId })
  prCheck = (id: string) => this.call<PrWatchView | null>('pr.check', { id }, undefined, 120_000)
  prStop = (id: string) => this.call<PrWatchView | null>('pr.stop', { id })
  /** 会话信息：这个对话订阅的外部事件（本期只有盯着的 PR） */
  subscriptions = (conversationId: string) => this.call<SubscriptionView[]>('subscriptions.list', { conversationId })
  cancelSubscription = (conversationId: string, id: string) => this.call<boolean>('subscriptions.cancel', { conversationId, id })
  prAutoFix = (id: string, on: boolean) => this.call<PrWatchView | null>('pr.autoFix', { id, on })
  searchWorkspace = (conversationId: string, query: string) =>
    this.call<{ truncated: boolean; entries: WorkspaceEntry[] }>('workspace.search', { conversationId, query }, undefined, 30_000)
  /** 工作区里的文件加进输入框（成为附件） */
  attachWorkspaceFile = (conversationId: string, path: string) => this.call<AttachmentRef | null>('workspace.attach', { conversationId, path })
  /** 文档画布：员工从对话的文件里打开一篇 Markdown（只认这个对话改过的、或工作区里的文件） */
  openDocument = (conversationId: string, path: string) => this.call<{ ok: boolean }>('document.open', { conversationId, path })
  loadDocument = (conversationId: string, path: string) => this.call<DocumentInfo>('document.load', { conversationId, path })
  saveDocument = (conversationId: string, path: string, text: string, version: string) =>
    this.call<DocumentSaveResult>('document.save', { conversationId, path, text, version })
  /** 导出 Word：宿主弹「另存为」，按块写成 .docx */
  exportDocx = (path: string, doc: DocModel) =>
    this.call<{ ok: boolean; cancelled: boolean; path: string; message: string }>('document.exportDocx', { path, doc }, undefined, 120_000)
  /** 停掉终端里还在跑的命令 */
  stopTerminal = (conversationId: string, runId: string) => this.call<boolean>('terminal.stop', { conversationId, runId })
  /** 清掉已经结束的命令记录 */
  clearTerminal = (conversationId: string) => this.call<void>('terminal.clear', { conversationId })
  /** 这个对话里每一轮任务改动的文件 */
  listChanges = (conversationId: string) => this.call<ChangeTurn[]>('changes.list', { conversationId })
  /** 把某一轮的改动退回到那一轮之前；paths 为空表示全部 */
  revertChanges = (conversationId: string, turnId: string, paths?: string[]) =>
    this.call<RevertOutcome>('changes.revert', { conversationId, turnId, paths }, undefined, 60_000)
  /** 长任务模式开关。IT 关掉了这个功能时打不开（返回 false） */
  setLongMode = (id: string, on: boolean) => this.call<boolean>('conversation.setLongMode', { id, on })
  /** 输入框 /export：宿主把对话存成 Markdown 放进工作区，返回文件路径 */
  exportConversation = (id: string) => this.call<{ ok: boolean; path: string; message: string }>('conversation.exportMarkdown', { id }, undefined, 60_000)
  /** 从某条消息分叉出新对话（复制到那条为止） */
  forkConversation = (id: string, messageId: string, title: string) => this.call<Conversation | null>('conversation.fork', { id, messageId, title })
  /** 计划模式（先出方案）：只在这次打开程序期间有效 */
  setPlanMode = (id: string, on: boolean) => this.call<boolean>('conversation.setPlanMode', { id, on })
  /** 任务中心：正在跑的、上次没跑完的、最近跑完的 */
  listRuns = () => this.call<RunsList>('runs.list')
  /** 任务中心：按任务列（来源、发起人、授权、轮数、token） */
  listTasks = () => this.call<TaskView[]>('tasks.list')
  stopTask = (id: string) => this.call<boolean>('tasks.stop', { id })
  /** 看门狗提醒后点「不用管」：这个任务后面不再提醒 */
  dismissWatchdog = (id: string) => this.call<boolean>('tasks.watchdogDismiss', { id })
  /** 调度：一句话像有好几件事时的拆分建议（null = 不建议拆） */
  /** isolation：拆开后每件在哪改（sandbox / worktree / 空 = 不隔离），见 docs/c4-parallel-writes.md */
  suggestSplit = (text: string, where: { conversationId?: string; workspace?: string; sandbox?: boolean } = {}) =>
    this.call<{ items: SplitItemView[]; final: SplitItemView | null; isolation?: string } | null>('router.suggestSplit', { text, ...where }, undefined, 45_000)
  /** 员工点了「分开做」：返回组编号。final = 等前面几件做完后在原对话里做的最后一步（汇总、报告） */
  startSplit = (conversationId: string, text: string, items: SplitItemView[], final: SplitItemView | null) =>
    this.call<string>('router.split', { conversationId, text, items, final })
  routerGroups = (conversationId: string) => this.call<GroupView[]>('router.groups', { conversationId })
  /** 排队中（还没轮到）的拆分子对话 */
  routerQueued = () => this.call<QueuedView[]>('router.queued')
  /** 接着做上次没做完的任务 */
  resumeRun = (conversationId: string) => this.call<void>('runs.resume', { conversationId })
  /** 上次没做完的任务：不用了，不再提示 */
  dismissRun = (conversationId: string) => this.call<void>('runs.dismiss', { conversationId })
  /** 暂停：正在做的这一步做完后停住；继续后接着往下走 */
  pause = (conversationId: string) => this.call<boolean>('chat.pause', { conversationId })
  resume = (conversationId: string) => this.call<boolean>('chat.resume', { conversationId })
  pendingInputs = (conversationId: string) => this.call<PendingInput[]>('chat.pending', { conversationId })
  /** AI 读到之前改一句；已经被读走返回 false */
  updatePending = (conversationId: string, id: string, text: string, mode?: 'steer' | 'queue') =>
    this.call<boolean>('chat.pending.update', { conversationId, id, text, mode })
  removePending = (conversationId: string, id: string) => this.call<boolean>('chat.pending.remove', { conversationId, id })
  confirm = (requestId: string, choice: ConfirmChoice) => this.call<void>('tool.confirm', { requestId, choice })
  /** 合并卡的回答：allowed 允许、rejected 拒绝，都不在里面的执行到时再单独问；session = 本任务内同类不再询问 */
  confirmBatch = (requestId: string, allowed: string[], rejected: string[], session: boolean) =>
    this.call<void>('tool.confirmBatch', { requestId, allowed, rejected, session })
  /** 会话信息面板：最近一次回答时的上下文用量（没回答过返回 null） */
  contextUsage = (conversationId: string) => this.call<ContextUsage | null>('context.usage', { conversationId })
  /** 较早对话压缩成的摘要（对话里压缩分隔线点开看）；老宿主没有这个请求，按没有摘要处理 */
  contextSummary = (conversationId: string) => this.call<string | null>('context.summary', { conversationId }).catch(() => null)
  /** 手动整理对话：较早的内容压成摘要 */
  /** focus：/compact 后面附的「重点保留什么」，可选 */
  compactContext = (conversationId: string, focus?: string) =>
    this.call<{ ok: boolean; message: string }>('context.compact', focus ? { conversationId, focus } : { conversationId }, undefined, 0)
  /** 回答 AI 的选项提问；answers 为 null 表示跳过 */
  answerAsk = (requestId: string, answers: AskAnswerInput[] | null) =>
    this.call<void>('tool.answer', answers ? { requestId, answers } : { requestId, skip: true })
  /** 对话里派给专家的子任务（不含执行记录）：打开对话、页面重载时恢复专家任务卡片 */
  subtasksList = (conversationId: string) => this.call<SubtaskDto[]>('subtasks.list', { conversationId })
  /** 一个子任务的完整结果（含专家的执行记录） */
  subtasksGet = (id: string) => this.call<SubtaskDto>('subtasks.get', { id })

  // ---------- 文件 ----------
  pickFiles = () => this.call<AttachmentRef[]>('files.pick', {}, undefined, 0)
  /** 拖入窗口的文件：WebView2 通过 additionalObjects 把真实路径交给宿主 */
  addDroppedFiles = (files: File[]) => this.call<AttachmentRef[]>('files.dropped', {}, files)

  // ---------- 资料库 ----------
  libraryList = (q: { tab: string; folderId?: string | null; conversationId?: string | null; search?: string; kind?: string; sort?: string; hidden?: boolean }) =>
    this.call<{ items: LibraryItem[]; folders: LibraryFolder[] }>('library.list', q)
  // 先弹文件选择框，再上传：等用户选文件的时间不限
  libraryUpload = (folderId: string | null, accept?: 'image') => this.call<LibraryItem[]>('library.upload', { folderId, accept }, undefined, 0)
  libraryAddDropped = (files: File[], folderId: string | null) => this.call<LibraryItem[]>('library.addDropped', { folderId }, files, 10 * 60_000)
  libraryAddNote = (title: string, text: string, folderId: string | null) => this.call<LibraryItem>('library.addNote', { title, text, folderId })
  libraryUpdateNote = (id: string, text: string) => this.call<boolean>('library.updateNote', { id, text })
  libraryRename = (id: string, name: string) => this.call<boolean>('library.rename', { id, name })
  libraryFavorite = (ids: string[], favorite: boolean) => this.call<number>('library.favorite', { ids, favorite })
  libraryMove = (ids: string[], folderId: string | null) => this.call<number>('library.move', { ids, folderId })
  libraryDelete = (ids: string[]) => this.call<number>('library.delete', { ids })
  libraryRestore = (ids: string[]) => this.call<number>('library.restore', { ids })
  libraryPurge = (ids: string[]) => this.call<number>('library.purge', { ids }, undefined, 60_000)
  libraryEmptyTrash = () => this.call<number>('library.emptyTrash', {}, undefined, 60_000)
  libraryCreateFolder = (name: string) => this.call<LibraryFolder>('library.createFolder', { name })
  libraryRenameFolder = (id: string, name: string) => this.call<boolean>('library.renameFolder', { id, name })
  libraryDeleteFolder = (id: string) => this.call<boolean>('library.deleteFolder', { id })
  // 弹另存为对话框后再复制文件，不限时
  libraryDownload = (ids: string[]) => this.call<number>('library.download', { ids }, undefined, 0)
  libraryShare = (ids: string[]) => this.call<number>('library.share', { ids })
  channels = () => this.call<ChannelsInfo>('channels.get')
  channelBindCode = () => this.call<{ code: string; expiresAt: string }>('channels.bindCode')
  channelUnbind = (id: number) => this.call<void>('channels.unbind', { id })
  mobile = () => this.call<MobileInfo>('mobile.get')
  mobilePairCode = () => this.call<MobilePairCode>('mobile.pairCode')
  mobileUnpair = (id: number) => this.call<void>('mobile.unpair', { id })
  libraryReveal = (id: string) => this.call<{ ok: boolean; message: string }>('library.reveal', { id })
  libraryPreview = (id: string) => this.call<PreviewDoc>('library.preview', { id }, undefined, 40_000)
  libraryAttachments = (ids: string[]) => this.call<AttachmentRef[]>('library.attachments', { ids })
  /** 粘贴的截图等没有路径的内容，以 base64 交给宿主保存为临时文件 */
  saveBlob = (fileName: string, mime: string, base64: string) =>
    this.call<AttachmentRef>('files.saveBlob', { fileName, mime, base64 })
  /** 文件不存在时宿主返回 ok=false 和原因 */
  openPath = (path: string) => this.call<{ ok: boolean; message?: string } | void>('files.open', { path })

  // ---------- 自动更新 ----------
  updateState = () => this.call<UpdateInfo>('update.state')
  /** 立刻装上。宿主会在更新器起来之后让程序退出 */
  applyUpdate = () => this.call<{ ok: boolean; message: string }>('update.apply')
  /** 设置里「检查更新」：等服务器回话，告诉用户结果。下载在后台继续 */
  /** 退出登录：服务端作废令牌，宿主清掉本机令牌后重启到登录窗口 */
  logout = () => this.call<void>('account.logout')
  /** 网络检测：最近一次的结果（没测过为 null）/ 重新检测 / 报告目录 / 导出 / 定位 */
  lastNetworkReport = () => this.call<NetworkReport | null>('network.last')
  diagnoseNetwork = () => this.call<NetworkReport>('network.diagnose', {}, undefined, 90_000)
  openNetworkReports = () => this.call<void>('network.openReports')
  revealNetworkReport = () => this.call<void>('network.revealReport')
  exportNetworkReport = () => this.call<{ ok: boolean; path: string }>('network.exportReport', {}, undefined, 0)
  checkUpdate = () => this.call<UpdateCheckResult>('update.check')
  /** 意见反馈。images 是 data: URL；logs 为 true 时宿主把最近几天的日志打包一起传 */
  submitFeedback = (req: { content: string; images: string[]; logs: boolean }) =>
    this.call<{ ok: boolean; message: string }>('feedback.submit', { ...req }, undefined, 90_000)
  /** 服务器上 IT 维护的用户协议 / 隐私政策（Markdown） */
  legal = (kind: 'terms' | 'privacy') => this.call<{ title: string; content: string } | null>('legal.get', { kind })
}

export const bridge = new Bridge()

/** 跨电脑同步的状态（宿主 RoamingFeature.Status）。allowed：IT 开没开；enabled：服务端认出了这个人并且同意同步 */
export interface RoamingStatus {
  allowed: boolean
  /** IT 允许同步长期记忆（显示勾选框）；旧版宿主没有这个字段 */
  memoryAllowed?: boolean
  /** 员工自己勾了「同步长期记忆」 */
  memory?: boolean
  /** IT 打开了模板同步、个人资产也开着（显示一句说明；模板随「立即同步」一起） */
  templatesAllowed?: boolean
  /** IT 允许同步对话记录（显示勾选框） */
  chatsAllowed?: boolean
  /** 员工没取消「同步对话记录」（默认同步） */
  chats?: boolean
  /** 上次对话同步的结果；more = 还有没处理完的，下次接着 */
  chatResult?: { uploaded: number; downloaded: number; removed: number; failed: number; more: boolean; error: string } | null
  enabled: boolean
  devices: string[]
  lastAt: string | null
  uploaded: number
  downloaded: number
  removed: number
  failed: number
  error: string
}
