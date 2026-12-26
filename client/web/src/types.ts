// 与 client/src/Flyknit.Client/Bridge/WebBridge.cs 中的 DTO 保持一致

export type Mode = 'chat' | 'translate' | 'agent'
export type UiLanguage = 'zh-CN' | 'vi-VN' | 'en-US'
export type Theme = 'system' | 'light' | 'dark'
export type Risk = 'auto' | 'confirm' | 'blocked'
export type Permission = 'readonly' | 'workspace' | 'full'

export interface Conversation {
  id: string
  title: string
  titleSource: 'auto' | 'manual'
  mode: Mode
  pinned: boolean
  translateFrom: string
  translateTo: string
  createdAt: string
  updatedAt: string
  deletedAt: string | null
  messageCount: number
  modelId: number | null
  workspace: string | null
  permission: Permission
  /** 较早对话已压缩为摘要，摘要覆盖到这条消息（含） */
  summaryUpto?: string | null
  /** 呼叫的专家。为空是普通助手 */
  expertId?: string | null
  /** 侧栏手动排序的位置（小的在前）。没拖过为空 */
  sortOrder?: number | null
  /** 长任务模式：步数上限放宽，走到上限自动接着做 */
  longMode?: boolean
  /** 沙箱任务：读写、命令、git 都在本机 Docker 容器里做，不弹确认；只有推分支建 PR 能带出容器 */
  sandbox?: boolean
  /** 团队任务的团队 ID（docs/team-mode.md） */
  teamId?: string | null
}

/** 一个对话的沙箱状态。off 没开；idle 开了还没起容器（第一次发话时起）；preparing 正在起；ready 容器在 */
export type SandboxState = 'off' | 'idle' | 'preparing' | 'ready'

export interface SandboxStatus {
  /** 这台电脑能不能开（IT 开关、Docker） */
  available?: boolean
  /** 不能开的原因 */
  problem?: string
  on?: boolean
  state: SandboxState
  /** 正在准备时的进度说明 */
  message?: string
  container: string
  /** 任务分支（flyknit/…） */
  branch: string
  base: string
}

/** 管理员发布的专家（界面只拿展示用的部分） */
export interface Expert {
  id: string
  name: string
  /** 一个 emoji，或图片链接 / data: URL */
  avatar: string
  tagline: string
  category: string
  tags: string[]
  /** 署名：谁维护这位专家 */
  author: string
  /** 名片：负责什么、适合什么、不负责什么、需要什么信息 */
  description: string
  examples: string[]
  readOnly: boolean
  version: number
  /** 全公司累计使用次数 */
  uses: number
  /** 用过的设备数 */
  users: number
  publishedAt: string | null
}

export type MemoryKind = 'preference' | 'fact' | 'success' | 'lesson'

export interface MemoryItem {
  id: string
  kind: MemoryKind
  text: string
  date: string | null
  /** 最近一次被再次确认的日期 */
  lastSeen?: string | null
  /** 被确认的次数 */
  proofCount?: number
  uses?: number
  feedback?: number
  source?: string
  /** 被取代的旧说法（从新到旧） */
  history?: string[]
  /** 置顶：用户要求一直遵守，每次都带上 */
  pinned?: boolean
  /** user_said / user_confirmed / inferred / ''（早期记下、来源不明） */
  origin?: string
  /** 依据：用户原话 */
  evidence?: string
  /** 偏好槽位：同一类只留最新的一条 */
  slot?: string | null
  slotLabel?: string | null
  /** 有效期到哪天（容易变的信息才有） */
  validUntil?: string | null
  /** 过了有效期，等用户确认 */
  expired?: boolean
}

export interface MemoryAddResult {
  outcome: 'added' | 'reinforced' | 'updated' | 'rejected'
  reason: string | null
}

export interface MemoryConsolidateResult {
  groups: number
  merged: number
  errors: string[]
}

export interface EpisodeInfo {
  id: string
  conversationId: string
  title: string
  task: string
  summary: string
  outcome: 'success' | 'partial' | 'failure'
  procedure: string
  lessons: string[]
  feedback: number
  uses: number
  createdAt: string
}

export type LearnedSkillStatus = 'candidate' | 'active' | 'retired'

export interface LearnedSkillInfo {
  name: string
  description: string
  path: string
  status: LearnedSkillStatus
  version: number
  uses: number
  successes: number
  failures: number
  /** 最近一次被用上的时间（ISO），从没用过为 null */
  lastUsed?: string | null
}

/** 记忆指标：注入量、利用率、新鲜度（最近 days 天） */
export interface MemoryMetrics {
  days: number
  active: number
  pinned: number
  inferred: number
  answers: number
  answersWithMemory: number
  avgItems: number
  avgTokens: number
  maxTokens: number
  usedRecently: number
  usedShare: number
  neverUsed: number
  liked: number
  disliked: number
  fresh30: number
  fresh90: number
  stale: number
  medianAgeDays: number
  episodes: number
  episodesReused: number
  episodesRecent: number
  skillsActive: number
  skillsCandidate: number
  skillsRetired: number
  /** 用了长期记忆的任务和没用的比一比（审计 M-05）；老宿主没有 */
  memoryEffect?: { with: MemoryEffectGroup; without: MemoryEffectGroup } | null
  /** 过了有效期、等确认的条数 */
  expired: number
  /** 语义检索最近一次是否可用（服务端配了向量模型） */
  semantic: boolean
  /** 办事任务的效果（最近 days 天） */
  runs: RunStats | null
}

export interface RunStats {
  total: number
  completed: number
  /** 步数用完、连续失败、原地打转被暂停的 */
  paused: number
  cancelled: number
  errors: number
  completionRate: number
  avgSteps: number
  disliked: number
  liked: number
  /** 过程中产出文件检查发现过问题的任务数 / 交付时仍有问题的 */
  outputProblems: number
  outputProblemsAtEnd: number
  planNudges: number
  /** 平均每次任务用掉的 token（输入 + 输出），最多的一次 */
  avgTokens?: number
  maxTokens?: number
  /** 超出预算 / 空转被暂停的次数，被提醒过空转或预算的任务数 */
  budgetStops?: number
  budgetTokenStops?: number
  budgetStalledStops?: number
  stuckStops?: number
  guardNudgeRuns?: number
}

export interface MemoryOverview {
  items: MemoryItem[]
  episodes: EpisodeInfo[]
  skills: LearnedSkillInfo[]
  learning: boolean
}

export interface WorkspaceInfo {
  path: string
  name: string
  exists: boolean
  isDefault: boolean
}

export interface ApprovalInfo {
  id: string
  tool: string
  shell: string
  /** 命令前缀，例如 "npm run" */
  prefix: string
  /** 适用的工作区，"*" 表示所有工作区 */
  scope: string
  display: string
  approvedAt: string
  lastUsedAt: string
  uses: number
}

/** 任务产出的一个文件 */
export interface OutputFile {
  path: string
  name: string
  extension: string
  size: number
  modifiedAt: string
  /** 能不能在右侧分屏里预览 */
  previewable: boolean
  exists: boolean
}

export type PreviewKind = 'text' | 'markdown' | 'table' | 'sections' | 'slides' | 'image' | 'pdf' | 'diagram' | 'listing' | 'html' | 'video' | 'audio' | 'none'

export interface PreviewSection {
  title: string
  text?: string | null
  rows?: string[][] | null
  /** kind=slides：这一页画好的完整 HTML（宿主生成，自带 CSP，只能放进不给任何权限的 sandbox iframe） */
  html?: string | null
  /** kind=slides：演讲者备注 */
  notes?: string | null
}

export interface PreviewDoc {
  path: string
  name: string
  kind: PreviewKind
  text?: string | null
  language?: string | null
  dataUrl?: string | null
  /** 视频 / 音频的流式地址（https://media.flyknit.local/{令牌}，宿主按 Range 分段提供） */
  url?: string | null
  mime?: string | null
  notice?: string | null
  error?: string | null
  sections: PreviewSection[]
  /** kind=slides：页面宽高比（宽 / 高） */
  aspect?: number | null
  /** kind=slides：页面 HTML 里的占位符 fkimg-N- → 图片 data URI（每张图只传一份，显示前替换） */
  images?: Record<string, string> | null
}

export interface TraceStep {
  index: number
  /** model / tool / compact / guard / verify / subtask（派遣专家：name 是专家名，detail 是子任务 ID） */
  kind: string
  name: string
  summary: string
  /** 补充说明：模型调用这一步输入 token 的构成（系统提示 / 工具定义 / 对话 / 工具输出） */
  detail?: string
  /** ok / error / blocked / stopped / skipped / warning */
  status: string
  startedAt: string
  durationMs: number
  promptTokens: number
  completionTokens: number
}

/** 一次任务的执行链路 */
export interface TraceInfo {
  id: string
  startedAt: string
  durationMs: number
  stopReason: string
  steps: number
  modelCalls: number
  toolCalls: number
  errors: number
  promptTokens: number
  completionTokens: number
  slowest: string | null
  items: TraceStep[]
}

/** 一条快捷键命令（表来自宿主） */
export interface ShortcutInfo {
  id: string
  /** task / chat / view / panel / window */
  group: string
  binding: string
  default: string
  global: boolean
  fixed: boolean
  customized: boolean
}

export interface StorageInfo {
  dataDir: string
  bytes: number
  files: number
  diskTotal: number
  diskUsed: number
  diskFree: number
  workspace: string
}

export interface ModelInfo {
  id: number
  name: string
  model: string
  provider: string
  supportsTools: boolean
  supportsVision: boolean
}

export type ScheduleKind = 'manual' | 'once' | 'hourly' | 'daily' | 'weekdays' | 'weekly' | 'monthly' | 'folder'

/** 定时任务。到点后 Agent 新建一个会话自动执行。 */
export interface ScheduledTask {
  id: string
  name: string
  instructions: string
  kind: ScheduleKind
  hour: number
  minute: number
  /** 周日 = 0 */
  weekday: number
  dayOfMonth: number
  at: string | null
  /** 文件夹触发：监视的文件夹、只看哪些文件（*.xlsx;*.csv，空 = 全部） */
  watchPath?: string
  pattern?: string
  enabled: boolean
  workspace: string | null
  permission: Permission
  modelId: number | null
  /** 错过的任务开机后补跑 */
  catchUp: boolean
  /** 预演：只读调研，列出会做的修改，不真的执行 */
  rehearsal: boolean
  /** 交给哪个团队做（空 = 普通办事）；到点后分工计划自动开始 */
  teamId?: string | null
  /**
   * 预先授权：到点自动跑时这些操作不再等人确认（宿主 Core/Scheduling/ScheduleAuthorization）。
   * workspace = 工作区按 AI 专用文件夹算；sites = 可以操作的网站（主机名）。范围外的到点时跳过、写进结果
   */
  authorization?: { enabled: boolean; workspace: boolean; sites: string[]; apps?: string[] }
  nextRunAt: string | null
  lastRunAt: string | null
  /** ok / rehearsed / failed / stopped / running */
  lastStatus: string
  lastSummary: string
  lastConversationId: string | null
  runCount: number
}

export interface SceneUsage {
  scene: string
  prompt: number
  completion: number
  total: number
  requests: number
}

export interface UsageStats {
  day: string
  todayTokens: number
  /** 0 表示管理员没有设上限 */
  dailyLimit: number
  remaining: number
  exceeded: boolean
  /** 今天的额度什么时候清零（ISO 时间）；老服务端没有时为 null */
  resetsAt?: string | null
  byScene: SceneUsage[]
  byDay: { day: string; tokens: number }[]
  contactName: string
  contactEmail: string
  contactPhone: string
}

export type SecurityDecision = 'blocked' | 'approved' | 'remembered' | 'rejected' | 'allowed' | 'changed' | 'reviewed'

export interface SecurityEvent {
  id: number
  conversationId: string
  title: string
  /** agent / chat / translate */
  scene: string
  tool: string
  detail: string
  decision: SecurityDecision
  reason: string
  createdAt: string
}

/** 网络白名单的当前内容，由服务端下发 */
export interface NetworkAllowlist {
  enabled: boolean
  domains: string[]
  allowPrivate: boolean
}

export interface ExportResult {
  ok: boolean
  cancelled: boolean
  message: string
  path: string
  count: number
}

export type SkillSourceKind = 'personal' | 'organization' | 'learned'

export interface SkillInfo {
  name: string
  description: string
  version: string
  /** 要用到的 MCP 连接器 ID（SKILL.md 的 mcp-servers） */
  mcpServers?: string[]
  author: string
  license: string
  homepage: string
  /** 安装来源：本地文件名、公司技能库、下载链接 */
  origin: string
  source: SkillSourceKind
  organization: boolean
  learned: boolean
  /** 企业要求安装，不能停用或卸载 */
  required: boolean
  enabled: boolean
  directory: string
  files: string[]
  scripts: string[]
  bytes: number
}

/** 公司技能库里的一个技能 */
export interface LibrarySkill {
  name: string
  description: string
  version: string
  author: string
  origin: string
  size: number
  required: boolean
  installed: boolean
  updatable: boolean
  /** IT 在后台选的分类（office / data / writing / design / research / production / dev / other），没选是空 */
  category?: string
}

/** 技能套件：IT 打包的一组技能，一键全部安装 */
export interface SkillSuite {
  id: string
  name: string
  description: string
  /** 封面配色：indigo / teal / amber / rose / sky / violet / emerald / slate */
  theme: string
  icon: string
  /** 这台电脑能装的技能名 */
  skills: string[]
}

// ---------- MCP 连接器 ----------
/** 连接器状态 */
export type McpStatus = 'disconnected' | 'connecting' | 'authorizing' | 'connected' | 'needsauth' | 'failed'

export interface McpField {
  key: string
  label: string
  secret: boolean
  required: boolean
  placeholder: string
  help: string
  /** 管理员已经统一填好了，员工不用填 */
  preset: boolean
  /** 员工以前填过（密钥不回显） */
  hasValue: boolean
  /** 不是密钥的项回显上次填的值 */
  value: string
}

export interface McpTool {
  name: string
  title: string
  description: string
  readOnly: boolean
}

/** 管理员上架的一个 MCP 连接器，以及它在这台电脑上的状态 */
export interface McpVendor {
  id: string
  name: string
  description: string
  detail: string
  icon: string
  publisher: string
  category: string
  /** global（IT 在后台建的）/ plugin（插件带来的）/ user（员工自己添加的） */
  sourceType?: 'global' | 'plugin' | 'user' | string
  plugin?: string
  sourcePluginVersion?: string
  homepage: string
  transport: string
  auth: 'none' | 'fields' | 'oauth' | string
  examples: string[]
  fields: McpField[]
  needsInput: string[]
  status: McpStatus
  error: string
  enabled: boolean
  serverName: string
  transportUsed: string
  connectedAt: string | null
  /** 最近一次健康检查的往返耗时（毫秒） */
  latencyMs?: number | null
  /** 有这个连接器的日志 */
  hasLog?: boolean
  tools: McpTool[]
}

/** 员工自己添加的连接器（docs/user-connectors.md）：只收在线服务，密钥只写成 ${KEY} 占位符 */
export interface UserConnectorInput {
  name: string
  description?: string
  icon?: string
  category?: string
  homepage?: string
  transport: 'http' | 'sse' | string
  url: string
  headers: Record<string, string>
  auth: 'none' | 'fields' | 'oauth' | string
  fields: { key: string; label: string; secret: boolean; required: boolean; placeholder?: string; help?: string }[]
  source?: 'manual' | 'registry' | string
  registryName?: string
}

export interface UserConnector extends UserConnectorInput {
  id: string
  createdAt: string
  updatedAt: string
}

export interface UserConnectorList {
  /** IT 给这台电脑打开了「自己添加连接器」没有 */
  enabled: boolean
  max: number
  items: UserConnector[]
}

/** MCP 官方目录里的一项（只列有在线地址的） */
export interface McpRegistryItem {
  name: string
  title: string
  description: string
  homepage: string
  icon: string
  version: string
  transport: string
  needsKey: boolean
}

/** 安装前的检查结果 */
export interface SkillInspection {
  ok: boolean
  error: string | null
  name: string
  description: string
  version: string
  files: string[]
  scripts: string[]
  bytes: number
  warnings: string[]
  replaces: boolean
}

export interface SkillInstallOutcome {
  ok: boolean
  installed: string[]
  messages: string[]
  warnings: string[]
  skills: SkillInfo[]
}

export interface SkillActionResult {
  ok: boolean
  message: string
  skills: SkillInfo[]
}

export type LibraryKind = 'image' | 'document' | 'sheet' | 'slides' | 'pdf' | 'audio' | 'video' | 'archive' | 'code' | 'note' | 'other'
export type LibraryTab = 'recent' | 'favorites' | 'folders' | 'images' | 'all' | 'trash'

/** 资料库里的一个文件 */
export interface LibraryItem {
  id: string
  name: string
  /** 文件在磁盘上的位置 */
  path: string
  kind: LibraryKind
  mime: string
  size: number
  /** upload / paste / output / library / note */
  source: string
  conversationId: string | null
  folderId: string | null
  favorite: boolean
  managed: boolean
  hidden: boolean
  exists: boolean
  createdAt: string
  updatedAt: string
  deletedAt: string | null
  /** 原文件地址（宿主拦截 files.flyknit.local 提供） */
  url: string
  /** 图片缩略图地址 */
  thumbUrl: string | null
}

export interface LibraryFolder {
  id: string
  name: string
  count: number
  createdAt: string
  updatedAt: string
}

export interface AttachmentRef {
  fileName: string
  localPath: string
  mime: string
  size: number
  /** 图片缩略图（data URL），仅用于界面显示 */
  preview?: string
  /** 员工粘贴的长文本：界面上是卡片，发给模型时整段放进消息 */
  pasted?: boolean
  /** 粘贴的图片还在后台存成文件（界面先显示缩略图，存好之前不能发送、不能打开） */
  saving?: boolean
  /** 粘贴的全文，只在本机界面里用（编辑、查看），不发给宿主；从历史加载的消息没有，要看时向宿主读 */
  pasteText?: string
}

export interface ToolCallRef {
  id: string
  name: string
  arguments: string
}

export interface WebSource {
  title: string
  url: string
  snippet?: string
}

export interface UiMessage {
  id: string
  role: 'user' | 'assistant' | 'tool'
  content: string
  reasoning?: string | null
  attachments?: AttachmentRef[]
  toolCalls?: ToolCallRef[]
  toolCallId?: string | null
  toolName?: string | null
  createdAt: string
  feedback?: number | null
  /** 助手消息：使用的模型与本次调用的 token 用量 */
  modelName?: string | null
  promptTokens?: number | null
  completionTokens?: number | null
  /** 这条回答产出的文件 */
  outputs?: OutputFile[] | null
  /** 这一轮的执行链路（JSON 字符串） */
  trace?: string | null
  /** 联网搜索来源 */
  sources?: WebSource[] | null
}

export interface PlanItem {
  step: string
  status: 'pending' | 'in_progress' | 'completed'
}

export interface AppInfo {
  version: string
  uiLanguage: UiLanguage
  theme: Theme
  userName: string
  machineName: string
  /** 怎么装的：managed（安装程序 + 运维代理）/ setup（安装程序，没代理）/ portable（免安装版）/ mac（Mac 版，暂不自动升级） */
  installKind?: 'managed' | 'setup' | 'portable' | 'mac'
  /** 连接的服务器地址 */
  serverUrl?: string
  /** 版本：enterprise（企业版，连公司服务器，现在只有这一种）/ personal（以后的个人版）。宿主没给按企业版 */
  edition?: 'enterprise' | 'personal'
  department?: string
  owner?: string
  connected: boolean
  serverMessage: string
  modelName: string
  defaultModelId: number | null
  defaultWorkspace: string
  defaultPermission: Permission
  workspaces: WorkspaceInfo[]
  learning: boolean
  /** 办事模式每轮最多步数 */
  maxSteps: number
  /** 自动压缩线（万 token）：员工选的（0 = 自动）、IT 定的「自动」档、能选的档位（只有 [0] 时不让选） */
  compactAt?: number
  compactAuto?: number
  compactChoices?: number[]
  notifications: boolean
  notificationSound: string
  /** 哪些时刻响：做完、要你处理、出错 */
  soundEvents?: SoundEvents
  /** IT 锁住了完成通知 / 提示音，本机改不了 */
  notificationsLocked?: boolean
  soundLocked?: boolean
  fontScale: number
  autoStart: boolean
  /** 资源管理器右键菜单里的 FlyknitBuddy */
  explorerMenu?: boolean
  /** 锁屏运行：off / tasks / awake / screen */
  keepAwake: KeepAwakeMode
  /** IT 允不允许阻止睡眠、允不允许屏幕常亮 */
  keepAwakeAllowed: boolean
  /** 会话信息面板能不能展开详细拆分（IT 可以关） */
  contextDetails?: boolean
  keepScreenAllowed: boolean
  proxyMode: string
  proxyUrl: string
  proxyUser: string
  dataDir: string
  shortcuts: ShortcutInfo[]
  maximized: boolean
  /** 这台机器有没有麦克风。没有就不显示语音按钮 */
  micAvailable: boolean
  /** 工作区隔离是否生效。开着时「完全权限」不可选 */
  sandboxed: boolean
  /** IT 允不允许开长任务模式 */
  longTasks?: boolean
  /** IT 打开了「一句话里的几件事分开做」（docs/c2-router.md 3.3） */
  routerSplit?: boolean
  /** IT 打开了团队模式（docs/team-mode.md）：侧栏显示「团队」 */
  teams?: boolean
  /** 员工能不能自己建团队 */
  teamCreate?: boolean
  /** 一个团队最多几位成员（2～8） */
  teamMaxMembers?: number
  /** IT 打开了「开发者工具」：办事模式有 grep / git 工具，输入框能用 /init */
  developerTools?: boolean
  /** IT 打开了「沙箱任务」（还要开发者工具）：输入框显示「沙箱」开关 */
  sandboxTasks?: boolean
  /** 后台联网搜索已就绪 */
  webSearchEnabled?: boolean
  /** 本地偏好：深度思考 */
  deepThinking?: boolean
  /** 本地偏好：联网搜索（仅对话） */
  webSearch?: boolean
}

/** 任务中心：正在跑的任务 */
export interface RunningRun {
  conversationId: string
  title: string
  step: string
  done: number
  total: number
  paused: boolean
  startedAt: string
  remote: boolean
}

/** 上次没跑完就被关掉的任务。origin：ui / remote / headless */
export interface InterruptedRunInfo {
  conversationId: string
  title: string
  startedAt: string
  origin: string
  /** 断点里的当前阶段（计划里进行中的那一步） */
  stage?: string
}

/** 最近跑完的一轮 */
export interface RecentRunInfo {
  conversationId: string
  title: string
  stopReason: string
  steps: number
  toolCalls: number
  finishedAt: string
}

/** 拆分建议里的一件事 */
export interface SplitItemView {
  title: string
  instruction: string
}

/** 排队中的拆分子对话：还没轮到 */
export interface QueuedView {
  conversationId: string
  index: number
  total: number
  parentId: string
  parentTitle: string
}

/** 原对话的汇总卡：一句话拆开的一组事 */
export interface GroupView {
  groupId: string
  items: {
    taskId: string
    conversationId: string
    title: string
    state: TaskState
    stopReason: string
    runs: number
    tokensUsed: number
    step: string
    done: number
    total: number
    /** 隔离并行写：sandbox / worktree / 空 */
    isolation?: string
    branch?: string
    prUrl?: string
    /** 盯 PR 的记录编号：打开链接时交给宿主（宿主只打开自己算出来的地址） */
    prId?: string
  }[]
}

/** 任务中心的一条任务（任务账本，docs/c1-unified-tasks.md） */
export type TaskState = 'pending' | 'running' | 'waiting_confirm' | 'interrupted' | 'done' | 'failed' | 'stopped'
export interface TaskView {
  id: string
  conversationId: string
  conversationTitle: string
  /** ui / mobile / dingtalk / wecom / instruction / schedule / folder / event / pr */
  origin: string
  title: string
  requestedBy: string
  state: TaskState
  stopReason: string
  runs: number
  tokensUsed: number
  /** 0 = 不限 */
  tokenBudget: number
  createdAt: string
  startedAt: string | null
  finishedAt: string | null
  /** 这个对话里正在跑的就是它（合上实时进度） */
  live: boolean
  grant: { permission: string; workspace: string } | null
  /** 看门狗提醒过 / 停下的（docs/c3-watchdog.md）；没提醒过为 null */
  watchdog?: { stage: 'reminded' | 'notified' | 'stopped' | 'dismissed'; verdict: string; reason: string } | null
}

export interface RunsList {
  running: RunningRun[]
  interrupted: InterruptedRunInfo[]
  recent: RecentRunInfo[]
}

/** 自动更新的状态 */
export interface UpdateInfo {
  /** none / downloading / ready / needsit */
  stage: string
  version: string
  /** 更新日志 */
  notes: string
  /** 0~1，下载进度 */
  progress: number
  /** needsit 时是程序所在目录，用来告诉 IT 哪里写不了 */
  message: string
}

/** 安全中心里的一项 */
export interface SecurityItem {
  key: string
  value: boolean | number
  /** true = 由 IT 统一配置，本机改不了 */
  locked: boolean
  /** bool / int */
  kind: string
  title: string
  /** 关掉它的后果。用户要关时原样显示 */
  risk: string
  min: number | null
  max: number | null
}

/** 一次语音输入的结果。失败时 reason 说明原因，界面据此给不同的提示 */
export interface SpeechResult {
  ok: boolean
  text: string
  /** device / tooShort / silent / empty / cancelled / failed */
  reason: string
  message: string
}

/** 界面上的工具卡片状态 */
export interface ToolActivity {
  callId: string
  name: string
  summary: string
  risk: Risk
  state: 'running' | 'waiting' | 'done' | 'failed' | 'blocked' | 'rejected'
  output?: string
  /** 调用参数（JSON 原文），展开卡片时逐项显示 */
  args?: string
  confirm?: ConfirmPrompt
  /** AI 用选项向员工提问（ask_user），等员工点选 */
  ask?: AskPrompt
  /** 之前授权过的同样操作，本次自动通过 */
  remembered?: boolean
  /** AI 审核员放行的（自动审核） */
  reviewed?: boolean
  /** 专家执行时请求确认的那一步（不是主助手自己的调用）：不单独画卡片，显示在专家任务卡片里 */
  actor?: ConfirmActor
}

/** 上下文里的一块（会话信息面板） */
export interface ContextPart {
  key: string
  label: string
  tokens: number
  items: ContextPart[]
}

/** 一个对话最近一次回答时上下文的用量（宿主按字数估算） */
export interface ContextUsage {
  contextLength: number
  reserveOutput: number
  compactAt: number
  parts: ContextPart[]
  used: number
  lastPromptTokens: number | null
  measuredAt: string
  /** 最近一次回答实际花了多少（模型服务报的）。老版本宿主没有 */
  lastRun?: { steps: number; promptTokens: number; cachedTokens: number; completionTokens: number } | null
  /** 办事过程中自动整理过几次 */
  compactions?: number
  /** 对话太长了，提醒员工换个新对话（只提醒不拦） */
  suggestNewTask?: boolean
}

/** AI 用选项提问：一次 1～4 个问题，每个 2～4 个选项；界面自动加「其他（自己输入）」 */
export interface AskPrompt {
  requestId: string
  questions: AskQuestionView[]
}

export interface AskQuestionView {
  header: string
  question: string
  multiSelect: boolean
  options: { label: string; description: string }[]
}

/** 员工对一个问题的回答 */
export interface AskAnswerInput {
  selected: string[]
  other: string
}

/** 谁在请求确认：专家派遣时是哪位专家 */
export interface ConfirmActor {
  kind: 'expert'
  id: string
  name: string
  avatar: string
  subtaskId: string
}

// ---------- 专家派遣（docs/expert-delegation-contract.md 第 6 节） ----------
export type SubtaskStatus =
  | 'running'
  | 'waiting_confirmation'
  | 'completed'
  | 'partial'
  | 'needs_input'
  | 'failed'
  | 'cancelled'
  | 'timed_out'

/** 终态：到了这几种就不会再变 */
export const SubtaskFinal: SubtaskStatus[] = ['completed', 'partial', 'needs_input', 'failed', 'cancelled', 'timed_out']

export interface SubtaskExpert {
  id: string
  name: string
  avatar: string
  version: number
}

export type FindingVerification = 'supported' | 'source_verified' | 'unverified' | 'verification_failed'

export interface SubtaskFinding {
  id: string
  statement: string
  evidence: { ref: string; kind: 'tool' | 'file'; label: string; check: 'ok' | 'missing' | 'failed_call' }[]
  verification: FindingVerification
  note: string
}

/** 一次专家派遣（子任务）的结果，宿主 subtasks.list / subtasks.get / expert.finished 给的 */
export interface SubtaskDto {
  id: string
  callId: string
  conversationId: string
  expert: SubtaskExpert
  task: string
  context: string
  status: SubtaskStatus
  summary: string
  /** 完整的文字结果（专家、子代理最后那段回答） */
  report?: string
  findings: SubtaskFinding[]
  openQuestions: string[]
  nextSuggestions: string[]
  artifacts: { path: string; name: string; exists: boolean }[]
  confidence: number | null
  toolCalls: { name: string; count: number; failed: number }[]
  tokens: { prompt: number; completion: number; estimated: boolean }
  /** 分到的额度、计入预算的用量（缓存命中的输入按一成计）。老版本宿主没有 */
  tokenCap?: number
  budgetTokens?: number
  startedAt: string
  finishedAt: string | null
  durationMs: number
  errorCode: string
  error: string
  /** TraceDto JSON，和消息上的 trace 同格式。list 不带，get 才带 */
  trace: string | null
}

export type ExpertStepKind = 'tool_started' | 'tool_completed' | 'waiting_confirmation' | 'thinking'

export interface ExpertStep {
  kind: ExpertStepKind
  name: string
  summary: string
  ok?: boolean
}

/** 界面上一张专家任务卡片的状态（按主助手那次 ask_expert 的 callId 记） */
export interface SubtaskView {
  callId: string
  subtaskId: string
  /** 已收到的最大 seq，不大于它的事件丢掉 */
  seq: number
  status: SubtaskStatus
  expert: SubtaskExpert | null
  task: string
  startedAt: string | null
  /** 最近一步：卡片上显示「正在调用 xx…」 */
  step: ExpertStep | null
  /** 结束后的完整结果 */
  result: SubtaskDto | null
}

export interface ConfirmPrompt {
  requestId: string
  reason: string
  rationale: string
  /** 能否“以后同样的操作自动允许” */
  rememberable: boolean
  ruleDisplay?: string
  effect?: string
  /** 专家在请求确认（主助手自己的调用为空） */
  actor?: ConfirmActor
  /** 派遣时的一次授权：这位专家这次可能要用的工具（docs/approval-p0.md 第 5 节） */
  bundle?: string[]
}

/** 合并卡里的一项（docs/approval-p0.md 第 7 节） */
export interface BatchConfirmItem {
  callId: string
  toolName: string
  summary: string
  reason: string
  /** read / write / destructive / unknown */
  effect: string
  /** 高危、读到可疑内容之后、IT 规定必须确认的：默认不勾，「全部允许」不替员工勾 */
  mustTick: boolean
  /** 能记进「本任务内同类不再询问」 */
  sessionable: boolean
}

/** 同一步里几个要确认的操作合成的一张卡 */
export interface BatchConfirm {
  requestId: string
  rationale: string
  items: BatchConfirmItem[]
}

export type ConfirmChoice = 'allowOnce' | 'allowForSession' | 'allowAlways' | 'reject'

// ---------- 宿主推送的事件 ----------
export type HostEvent =
  // 语音对话（features/voice）：turn 是第几次聆听，界面只认当前这次
  | { type: 'voice.hotkey' }
  | { type: 'voice.listening'; turn: number }
  | { type: 'voice.level'; turn: number; level: number }
  | { type: 'voice.partial'; turn: number; text: string }
  | { type: 'voice.utterance'; turn: number; text: string; answer?: '' | 'yes' | 'no' | 'end' }
  | { type: 'voice.wake'; phrase: string }
  | { type: 'voice.bargein'; turn: number; candidate?: boolean }
  /** 疑似打断确认是员工在说话 / 不是（回声、咳嗽）：接着念 */
  | { type: 'voice.bargein.confirm'; turn: number }
  | { type: 'voice.bargein.false'; turn: number }
  /** 听到的是 AI 自己刚念的话：丢掉，接着听 */
  | { type: 'voice.echo'; turn: number }
  | { type: 'voice.timeout'; turn: number }
  | { type: 'voice.error'; turn: number; kind: string; message: string }
  // 录音纪要（features/meeting）
  | { type: 'meeting.state'; state: unknown }
  | { type: 'meeting.segment'; segment: { begin: number; end: number; text: string; speaker?: string; translations?: Record<string, string> }; index?: number }
  | { type: 'meeting.hotkey' }
  | { type: 'meeting.open' }
  | { type: 'meeting.partial'; text: string }
  | { type: 'meeting.level'; level: number; elapsedMs: number }
  | { type: 'meeting.error'; kind: string; message: string }
  | { type: 'chat.delta'; conversationId: string; text: string }
  | { type: 'chat.reasoning'; conversationId: string; text: string }
  | { type: 'chat.sources'; conversationId: string; sources: WebSource[] }
  | { type: 'chat.message'; conversationId: string; message: UiMessage }
  | { type: 'tool.started'; conversationId: string; callId: string; name: string; summary: string; args?: string; risk: Risk }
  | {
      type: 'tool.confirm'
      conversationId: string
      requestId: string
      callId: string
      reason: string
      rationale: string
      rememberable?: boolean
      /** 勾选「以后自动执行」后生效的规则说明 */
      ruleDisplay?: string
      /** read / write / destructive / unknown */
      effect?: string
      /** 专家执行时请求的确认 */
      actor?: ConfirmActor
      /** 派遣时的一次授权：列出的工具 */
      bundle?: string[]
    }
  | { type: 'tool.confirmBatch'; conversationId: string; requestId: string; rationale: string; items: BatchConfirmItem[]; groupId?: string }
  | { type: 'tool.confirmBatchResolved'; conversationId: string; requestId: string }
  | ({ type: 'team.plan'; conversationId: string } & TeamPlanPending)
  | { type: 'team.planClosed'; conversationId: string; requestId: string }
  | { type: 'team.started'; conversationId: string; runId: string; callId: string; round: number; goal?: string; autoStarted?: boolean; items: { expertId: string; task: string; done: string; dependsOn: string[] }[] }
  | { type: 'team.record'; conversationId: string; record: TeamRunRecord }
  | { type: 'team.grant'; conversationId: string; runId: string; labels: string[]; granted: boolean }
  | { type: 'notices.changed'; unread: number; supported: boolean; popup: string | null }
  /** IT 改了首页场景卡片（服务端推「配置变了」）：重新拉（features/home） */
  | { type: 'homeScenes.changed' }
  /** 点了分享链接（flyknit://share/编号）把员工端拉起来：打开那条分享（features/share） */
  | { type: 'share.open'; id: string }
  /** 数据保护：服务端把发给模型的内容里的敏感信息换成了占位符（只有类型和数量，没有原值） */
  | { type: 'privacy.masked'; conversationId: string; counts: Record<string, number> }
  /** 编码模式底部终端：员工自己的 PowerShell 的一段输出（VT 序列）、结束 */
  | { type: 'pty.output'; id: string; data: string }
  | { type: 'pty.exit'; id: string; exitCode: number }
  /** 编码模式：AI 用 write_file / edit_file / multi_edit 改了这些文件（完整路径） */
  | { type: 'code.changed'; conversationId: string; paths: string[]; tool: string }
  /** 编码模式：AI 可能新建 / 删除了文件，文件树重新列一遍 */
  | { type: 'code.treeChanged'; conversationId: string; tool: string }
  /** 编码模式：AI 的后台命令在伪控制台里的原始输出（带颜色） */
  | { type: 'pty.runOutput'; conversationId: string; runId: string; data: string }
  | { type: 'team.member'; conversationId: string; runId: string; expertId: string; status: TeamMemberState; note: string; subtaskId: string; callId: string }
  | ({ type: 'team.board'; conversationId: string; runId: string } & TeamBoardItem)
  | { type: 'team.round'; conversationId: string; runId: string; results: { expertId: string; status: string; delivery: string; retries: number }[] }
  | {
      type: 'expert.started'
      conversationId: string
      callId: string
      subtaskId: string
      seq: number
      expert: SubtaskExpert
      task: string
      startedAt: string
    }
  | ({ type: 'expert.step'; conversationId: string; callId: string; subtaskId: string; seq: number } & ExpertStep)
  | { type: 'expert.finished'; conversationId: string; callId: string; subtaskId: string; seq: number; subtask: SubtaskDto }
  | { type: 'tool.finished'; conversationId: string; callId: string; ok: boolean; output: string; decision: string }
  | { type: 'plan.updated'; conversationId: string; plan: PlanItem[] }
  | { type: 'files.produced'; conversationId: string; files: OutputFile[] }
  | { type: 'chat.trace'; conversationId: string; messageId: string; trace: string }
  | { type: 'speech.tick'; level: number; elapsedMs: number; maxMs: number }
  | { type: 'speech.autoStop' }
  | { type: 'chat.notice'; conversationId: string; text: string }
  | { type: 'chat.pending'; conversationId: string; items: PendingInput[] }
  | { type: 'pr.updated'; conversationId: string; watch: PrWatchView }
  | { type: 'group.updated'; conversationId: string; groupId: string; finished?: boolean }
  | { type: 'task.watchdog'; conversationId: string; taskId: string; watchdog: TaskView['watchdog'] }
  | { type: 'sandbox.state'; conversationId: string; state: SandboxState; message: string; container: string; branch: string; base: string }
  | { type: 'chat.paused'; conversationId: string; paused: boolean }
  | { type: 'runs.changed' }
  | { type: 'browser.state'; active: boolean; url: string; title: string; action?: string; shot?: string }
  | { type: 'terminal.started'; run: TerminalRun }
  /** AI 写了 / 改了 Markdown 文稿：在文档画布里打开或刷新 */
  | { type: 'document.changed'; conversationId: string; path: string; name: string; by: 'ai' }
  | { type: 'terminal.output'; conversationId: string; runId: string; text: string }
  | { type: 'terminal.ended'; run: TerminalRun }
  | { type: 'sidechat.delta'; requestId: string; text: string }
  | { type: 'sidechat.done'; requestId: string; content?: string; stopped?: boolean }
  | { type: 'sidechat.error'; requestId: string; message: string }
  | {
      type: 'context.compacting'
      conversationId: string
      /** scanning / summarizing / done */
      phase: string
      percent: number
      messages: number
    }
  | {
      type: 'chat.done'
      conversationId: string
      stopReason: string
      /** 因预算停下时：true 是 token 到了上限，false 是连续没有进展 */
      budgetByTokens?: boolean
      budgetTokens?: number
      budgetLimit?: number
      /** 哪个上限卡住的：run = 单次任务上限；team = 团队任务上限；task = 这个任务的总额度 */
      budgetSource?: 'run' | 'team' | 'task'
      longMode?: boolean
      modelName?: string
      usage?: { promptTokens: number; completionTokens: number } | null
    }
  | { type: 'tool.confirmResolved'; conversationId: string; callId: string; choice: 'allow' | 'reject' }
  | { type: 'tool.ask'; conversationId: string; requestId: string; callId: string; questions: AskQuestionView[] }
  | { type: 'tool.askResolved'; conversationId: string; callId: string }
  | { type: 'context.usage'; conversationId: string; usage: ContextUsage }
  | { type: 'context.compacted'; conversationId: string; uptoMessageId: string; tokensBefore: number; tokensAfter: number }
  /** 比压缩轻的整理：tool_outputs 较早的工具输出只留开头；earlier_runs 去掉较早几轮的资料和思考（这时没有 token 数） */
  | { type: 'context.trimmed'; conversationId: string; kind: 'tool_outputs' | 'earlier_runs'; count: number; tokensBefore: number; tokensAfter: number }
  | { type: 'memory.learned'; conversationId: string; items: { kind: MemoryKind; text: string }[]; skill: string | null }
  | { type: 'app.openConversation'; conversationId: string }
  /** fullscreen：只有 Mac 版报（进出系统全屏，红绿灯藏起来 / 回来） */
  | { type: 'window.state'; maximized: boolean; fullscreen?: boolean }
  | { type: 'skills.changed' }
  | { type: 'experts.changed' }
  | { type: 'mcp.changed'; id: string; vendor: McpVendor | null }
  | { type: 'schedules.changed' }
  | { type: 'chat.error'; conversationId: string; message: string }
  | { type: 'conversation.updated'; conversation: Conversation }
  | { type: 'files.added'; attachments: AttachmentRef[] }
  | { type: 'screenshot.taken'; attachment: AttachmentRef }
  /** 资源管理器右键菜单：文件发过来提问 / 总结 / 翻译，或者在某个文件夹里办事 */
  | { type: 'shell.request'; action: 'ask' | 'summarize' | 'translate' | 'workspace'; attachments?: AttachmentRef[]; path?: string }
  | { type: 'library.changed' }
  | ({ type: 'app.status'; connected: boolean; serverMessage: string; modelName: string; department?: string; owner?: string } & Partial<
      Pick<AppInfo, 'sandboxed' | 'notifications' | 'notificationSound' | 'soundEvents' | 'notificationsLocked' | 'soundLocked' | 'keepAwakeAllowed' | 'keepScreenAllowed' | 'contextDetails' | 'longTasks' | 'routerSplit' | 'teams' | 'teamCreate' | 'teamMaxMembers' | 'developerTools' | 'sandboxTasks' | 'webSearchEnabled' | 'deepThinking' | 'webSearch'>
    >)
  | { type: 'app.focusInput' }
  /** 托盘菜单点了「设置」 */
  | { type: 'app.openSettings' }
  | { type: 'app.translate'; text: string; from: string; to: string }
  | ({ type: 'update.state' } & UpdateInfo)

export type KeepAwakeMode = 'off' | 'tasks' | 'awake' | 'screen'

export interface AboutMe {
  department: string
  position: string
  language: string
  systems: string
  folders: string
  other: string
}

/** 个性化：回复语气、称呼和名字、关于我 */
export interface PersonaInfo {
  /** 选的语气（default / 各预设 / custom） */
  preset: string
  /** 实际生效的（IT 关掉了选中的那个时退回 default） */
  effective: string
  /** 自定义语气的文字（soul.md） */
  custom: string
  callName: string
  assistantName: string
  playfulAllowed: boolean
  customAllowed: boolean
  presets: { key: string; playful: boolean }[]
  about: AboutMe
}

export interface PersonaUpdate {
  preset?: string
  custom?: string
  callName?: string
  assistantName?: string
  about?: AboutMe
}

/** 「检查更新」的结果 */
export interface UpdateCheckResult {
  outcome: 'upToDate' | 'downloading' | 'ready' | 'needsIt' | 'failed' | 'manual'
  version: string
  current: string
  message: string
}

export type CheckStatus = 'pass' | 'warn' | 'fail' | 'skip'

/** 设置 → 网络检测的一项结果。code 是结果代号，界面按它翻译 */
export interface NetworkCheck {
  id: 'proxy' | 'hosts' | 'dns' | 'http' | 'auth' | 'tcp' | 'loss' | 'endpoint'
  status: CheckStatus
  code: string
  value: string
  ms: number | null
  error: string
}

export interface NetworkReport {
  at: string
  endpoint: string
  host: string
  port: number
  scheme: string
  proxyMode: string
  proxyUrl: string
  overall: CheckStatus
  checks: NetworkCheck[]
  /** 本机报告文件，写失败时为空 */
  reportPath: string
  reportDir: string
}

/** 钉钉通道：这台电脑绑定的钉钉账号 */
export interface ChannelBindingInfo {
  id: number
  channel: string
  name: string
  createdAt: string
  lastUsed: string | null
}

export interface ChannelsInfo {
  /** 管理员开了钉钉通道 */
  dingtalk: boolean
  /** 管理员开了企业微信通道 */
  wecom: boolean
  /** 连着公司服务器 */
  online: boolean
  bindings: ChannelBindingInfo[]
}

/** 绑定在这台电脑上的一部手机（FlyknitBuddy 安卓 App） */
export interface MobilePhone {
  id: number
  name: string
  appVersion: string
  createdAt: string
  lastSeen: string | null
  /** App 现在连着服务器 */
  connected: boolean
}

export interface MobileInfo {
  /** 管理员开了手机端 */
  enabled: boolean
  /** 连着公司服务器 */
  online: boolean
  phones: MobilePhone[]
  /** 后台发布过的最新 App：下载地址（扫码直接下载） */
  app: { versionName: string; url: string } | null
}

/** 手机扫的二维码：服务器地址 + 一次性配对码 */
export interface MobilePairCode {
  code: string
  expiresAt: string
  payload: string
  server: string
}

/** 运行中又发的话：插话 steer（下一步交给 AI）/ 排队 queue（这一轮结束后再发）。AI 读到之前能改、能撤回 */
export interface PendingInput {
  id: string
  text: string
  mode: 'steer' | 'queue'
  at: string
  /** 随这句一起的截图、文件名（老宿主没有） */
  files?: string[]
}

export type InterjectMode = 'steer' | 'queue' | 'interrupt'

/** 一轮任务改动的一个文件。kind：created 新建 / modified 修改 / deleted 删除 */
export interface FileChangeInfo {
  path: string
  name: string
  kind: 'created' | 'modified' | 'deleted'
  /** 哪个工具改的：write_file / delete_path / run_shell */
  source: string
  /** 这一轮里改了几次 */
  times: number
  /** 改之前那一份的备份（对比、还原用） */
  backup?: string | null
  emptyBefore?: boolean
  restorable: boolean
  exists: boolean
  reverted: boolean
}

/** 一轮任务（一句话引起的）改动的文件。turnId 是那条用户消息的 ID */
export interface ChangeTurn {
  turnId: string
  at: string
  files: FileChangeInfo[]
}

/** 终端里的一条命令（AI 执行的；后台命令一直跑到被停掉） */
export interface TerminalRun {
  id: string
  conversationId: string
  command: string
  shell: string
  cwd: string
  background: boolean
  startedAt: string
  endedAt?: string | null
  running: boolean
  stopped: boolean
  exitCode?: number | null
  /** 在伪控制台里跑的（后台命令，Windows）：编码模式终端里用 xterm 画、员工能往里敲字 */
  pty?: boolean
  /** 伪控制台的原始输出（terminal.list 时带着，重放用） */
  raw?: string | null
  /** terminal.list 时带着；事件里没有，靠 terminal.output 一段段拼 */
  output?: string | null
}

export interface RevertOutcome {
  reverted: string[]
  skipped: { path: string; reason: string }[]
}

/** 文档画布里打开的文档（宿主 document.load） */
export interface DocumentInfo {
  ok: boolean
  path: string
  name: string
  text: string
  /** 内容指纹：保存时带上，文件在这期间被改过就不覆盖 */
  version: string
  exists: boolean
  tooLarge: boolean
}

export interface DocumentSaveResult {
  ok: boolean
  /** 文件在编辑期间被改过（多半是 AI 用 edit_file 改的）：currentText / version 是现在的内容 */
  conflict: boolean
  version: string
  currentText: string
  message: string
}

/** 编码模式：代码编辑器里打开的一个工作区文件（宿主 code.load，Core/Code/CodeFeature） */
export interface CodeFile {
  /** 工作区里的相对路径 */
  path: string
  fullPath: string
  text: string
  /** 内容指纹：保存时带上，期间被 AI 改过就不覆盖 */
  version: string
  exists: boolean
  /** 只能看不能存 */
  readOnly: boolean
  /** binary / tooLarge / outside，或者一句错误说明 */
  reason: string
}

/** 右侧「文件」标签里工作区的一项（宿主 workspace.list / workspace.search） */
/** 工作区所在的 git 仓库（开发者工具开着时） */
export interface RepoInfo {
  root: string
  /** owner/repo，没有远端时是目录名 */
  name: string
  branch: string
  detached: boolean
  remoteUrl: string
  webUrl: string
  branchUrl: string
  host: string
  isGitHub: boolean
  defaultBranch: string
  /** 未提交的改动有几处 */
  changed: number
  ahead: number
  behind: number
}

/** 聊天里 PR / Issue 链接的悬停卡片（宿主用 gh 查的） */
export interface RefCard {
  kind: 'pr' | 'issue'
  state: 'open' | 'draft' | 'merged' | 'closed'
  /** owner/repo */
  repo: string
  number: number
  title: string
  author: string
  url: string
  /** 合并 / 关闭的时间；还开着时是创建时间 */
  at: string
  additions: number
  deletions: number
  files: number
  comments: number
}

export type PrCheckState = 'pass' | 'fail' | 'pending' | 'skip'

/** 盯着的一个 PR */
/** 对话订阅的外部事件（会话信息里列出、能取消）。本期只有盯着的 PR（kind = 'pr'） */
export interface SubscriptionView {
  id: string
  kind: string
  label: string
  createdAt: string
  active: boolean
  endedAt: string | null
  /** merged / closed / stopped / expired */
  endedReason: string
}

export interface PrWatchView {
  id: string
  conversationId: string
  number: number
  title: string
  url: string
  state: 'OPEN' | 'MERGED' | 'CLOSED'
  draft: boolean
  ci: 'none' | 'pending' | 'success' | 'failure'
  checks: { name: string; state: PrCheckState; url: string }[]
  mergeable: 'MERGEABLE' | 'CONFLICTING' | 'UNKNOWN'
  review: '' | 'APPROVED' | 'CHANGES_REQUESTED' | 'REVIEW_REQUIRED'
  head: string
  base: string
  autoFix: boolean
  autoFixes: number
  maxAutoFixes: number
  intervalMinutes: number
  nextCheckAt: string | null
  lastCheckedAt: string | null
  lastError: string
  active: boolean
  endedReason: string
}

export interface WorkspaceEntry {
  name: string
  /** 工作区里的相对路径（展开文件夹时传回去） */
  path: string
  fullPath: string
  isDir: boolean
  size: number
  modifiedAt: string
  /** 依赖、编译输出这类文件夹：标灰 */
  noise: boolean
  previewable: boolean
}

export interface WorkspaceListing {
  root: string
  exists: boolean
  truncated: boolean
  error: string
  entries: WorkspaceEntry[]
}

/** 快捷指令：输入框里打 / 选的提示词模板。模板里的 {参数} 按顺序替换 */
export interface SlashCommand {
  name: string
  title: string
  description: string
  template: string
  /** IT 指令里由哪个插件带来的（插件名） */
  source?: string
}

/** IT 按部门下发的插件（设置 →「插件」只读展示） */
export interface PluginInfo {
  id: string
  name: string
  version: string
  description: string
  author: string
  required: boolean
  counts: { skills: number; commands: number; experts: number; connectors: number; rules: number }
  skills: string[]
  commands: string[]
  experts: string[]
  connectors: string[]
}

// ---------- 团队（docs/team-mode.md）：字段和服务端一致（下划线命名） ----------
export type TeamToolKind = 'shell' | 'write' | 'browser' | 'mcp' | 'developer' | 'desktop'
export interface TeamMember {
  expert_id: string
  note: string
  /** 这台电脑现在能不能用这位专家（下线、不在范围内 = false，开工时跳过） */
  available?: boolean
}
export interface Team {
  id: string
  name: string
  description: string
  icon: string
  leader_note: string
  members: TeamMember[]
  model_id: number | null
  disabled_tools: TeamToolKind[]
  read_only: boolean
  /** it（IT 下发）/ department（本部门共享）/ personal（只我自己） */
  source: 'it' | 'department' | 'personal'
  owner_name: string
  department: string
  /** 这台电脑能不能改、解散（只有建的人） */
  editable: boolean
  runs: number
  /** 当队长的专家（空 = 主助手） */
  leader_expert_id: string
  /** 队长专家这台电脑现在能不能用 */
  leader_available: boolean
  /** 示例任务（最多 5 条） */
  examples: string[]
  created_at: string
  updated_at: string
}

/** 团队经验（团队积累）：做法、口径、注意事项；开工时作为参考资料给队长 */
export interface TeamNote {
  id: string
  team_id: string
  text: string
  kind: 'method' | 'source' | 'pitfall' | 'other'
  /** leader（队长记的）/ employee / it */
  source: 'leader' | 'employee' | 'it'
  author: string
  created_at: string
  deletable: boolean
}

/** 宿主存在本地的一次团队任务（关掉再打开、重启后面板照样能看） */
export interface TeamRunRecord {
  runId: string
  conversationId: string
  teamId: string
  teamName: string
  goal: string
  startedAt: string
  finishedAt: string | null
  finished: boolean
  interrupted: boolean
  autoStarted: boolean
  rounds: number
  reassigned: boolean
  tokens: number
  rating: number
  feedback: string
  notes: number
  budgetTokens: number
  grantLabels: string[]
  granted: boolean | null
  members: (Omit<TeamMemberView, 'status'> & { status: string; name: string; reused?: boolean })[]
  board: TeamBoardItem[]
}
export interface TeamInput {
  name: string
  description: string
  icon: string
  leader_note: string
  members: TeamMember[]
  model_id: number | null
  disabled_tools: TeamToolKind[]
  read_only: boolean
  leader_expert_id: string
  examples: string[]
  share: 'department' | 'personal'
  updated_at?: string | null
}

// ---------- 团队执行（docs/team-mode.md 第 6、7 节）----------
export interface TeamPlanCardItem {
  expertId: string
  name: string
  avatar: string
  readOnly: boolean
  task: string
  done: string
  dependsOn: string[]
}
/** 等员工回答的计划卡 */
export interface TeamPlanPending {
  requestId: string
  callId: string
  runId: string
  /** 1 = 分工计划，2 = 补派 */
  round: number
  goal: string
  items: TeamPlanCardItem[]
  skipped: string[]
  estimateTokens: number
  budgetTokens: number
}
export type TeamMemberState = 'waiting' | 'upstream' | 'running' | 'retrying' | 'done' | 'failed' | 'stopped'
export interface TeamMemberView {
  expertId: string
  status: TeamMemberState
  note: string
  callId: string
  subtaskId: string
  task: string
  done: string
  dependsOn: string[]
  delivery?: string
  retries?: number
  /** 沿用了中断前已交卷的结果 */
  reused?: boolean
  /** 交卷时离开工过了多少秒（面板上「已交卷 0:08」） */
  doneSeconds?: number
}
export interface TeamBoardItem {
  expertId: string
  name: string
  /** finding / file / question / progress / read */
  kind: string
  text: string
  at: string
}
/** 一次团队任务在界面上的状态（右侧「团队」标签、计划卡） */
export interface TeamRunView {
  runId: string
  pending: TeamPlanPending | null
  members: Record<string, TeamMemberView>
  order: string[]
  board: TeamBoardItem[]
  startedAt: string
  finished: boolean
  goal?: string
  /** 程序中途关掉、没有正常收尾 */
  interrupted?: boolean
  /** 定时任务：没人确认，计划自动开始 */
  autoStarted?: boolean
  rating?: number
  feedback?: string
  tokens?: number
  /** 这次队长记的团队经验条数 */
  notes?: number
  /** 这次团队任务的 token 上限（面板上的预算条） */
  budgetTokens?: number
  /** 团队开工授权：卡上列的操作、员工的回答（undefined = 没问） */
  grantLabels?: string[]
  granted?: boolean
  teamName?: string
}

/** 消息通知（docs/notices.md）。正文只在详情里有，已经过服务端和界面两道清洗 */
export type NoticeKind = 'upgrade' | 'feature' | 'maintenance' | 'security' | 'policy' | 'event' | 'tip' | 'general' | 'report' | 'share'
export interface Notice {
  id: string
  kind: NoticeKind
  title: string
  summary: string
  important: boolean
  action_label: string
  action_url: string
  published_at: string | null
  expire_at: string | null
  read: boolean
  body_html: string
  /** kind=share：同事分享给我的对话（features/share）。标题按界面语言拼，点了打开分享 */
  share?: { id: string; owner: string; title: string; updated: boolean; messages: number } | null
}
export interface NoticeList {
  items: Notice[]
  unread: number
}

/** 首页场景卡片（features/home，docs/home-scenes.md）：IT 在后台配的「我想…」卡片。只是一段提示词，不带任何权限 */
export type HomeSceneKind = 'prompt' | 'skill' | 'expert' | 'suite' | 'schedule'
export interface HomeSceneText {
  title: string
  description: string
  prompt: string
  needs: string
}
export interface HomeScene extends HomeSceneText {
  id: string
  /** office / write / design / shop / trade / factory / other */
  category: string
  kind: HomeSceneKind | string
  /** 点了直接进这位专家的新对话（服务端只给这台电脑看得到的已发布专家；老服务端没有） */
  expert_id?: string
  icon: string
  /** indigo / teal / amber / rose */
  tone: string
  /** 越南语、英语（缺的字段用中文） */
  i18n: Partial<Record<'vi' | 'en', HomeSceneText>>
  /** IT 标了「放到快捷按钮」 */
  quick: boolean
  /** 上架两周内 */
  is_new: boolean
  /** 本部门最近 30 天用过的电脑数（服务端算） */
  department_users: number
}
export interface HomeSceneList {
  /** IT 的总开关（默认关）。关着时首页照旧 */
  enabled: boolean
  scenes: HomeScene[]
  /** 个人周报（docs/personal-insights.md），和卡片分开开关，默认关；老宿主没有这个字段 */
  weekly_report?: boolean
  /** 做完后提示存成快捷指令 / 定时任务，默认关 */
  workflow_hints?: boolean
  /** 「我的」页面、存为我的模板（docs/personal-assets.md），默认关 */
  personal_assets?: boolean
}

/** 我的模板：资料库里的一份副本 + 一句什么时候用（只在本机） */
export interface AssetTemplate {
  id: string
  name: string
  usage: string
  fileName: string
  kind: LibraryKind
  size: number
  libraryItemId: string
  createdAt: string
  usedCount: number
  lastUsedAt: string | null
  /** 资料库里那份还在（员工在资料库里删了就是 false） */
  exists: boolean
}

/** 这一周新攒下的（个人周报里的「本周新存了…」） */
export interface NewAssets {
  commands: number
  templates: number
  skills: number
  memories: number
  total: number
}

/** 个人周报：一周（周一到周日）里 AI 帮员工做了什么，全在本机算。省下的时间是按经验值估算的 */
export interface WeeklyReport {
  weekStart: string
  weekEnd: string
  tasks: number
  completed: number
  chats: number
  translations: number
  outputs: { kind: 'document' | 'sheet' | 'slides' | 'pdf' | 'image' | 'other'; count: number; minutes: number }[]
  skills: { name: string; count: number }[]
  /** 周一到周日每天的办事任务数 */
  days: number[]
  estimatedMinutes: number
  files: number
  empty: boolean
  /** 老宿主没有 */
  saved?: NewAssets | null
}

/** 做完一件事后的提示：同类事做过好几次（repeat），或本来就是定期的事（periodic） */
export interface WorkflowHint {
  reason: 'repeat' | 'periodic'
  times: number
  title: string
  prompt: string
  cadence: 'daily' | 'weekly' | 'monthly'
  skill: string
  canSchedule: boolean
}

export interface SoundEvents {
  done: boolean
  attention: boolean
  failed: boolean
}

export interface MemoryEffectGroup {
  runs: number
  completionRate: number
  dislikeRate: number
  avgSteps: number
  avgTokens: number
}
