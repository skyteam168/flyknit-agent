export interface AdminUser {
  id: number
  username: string
  display_name: string
  can_read_chats: boolean
  can_dispatch: boolean
  /** 超级管理员：能建号改权限、能改安全策略 */
  is_owner: boolean
  must_change_password: boolean
  disabled: boolean
  created_at: string
  last_login: string | null
}

export interface LoginResult {
  token: string
  display_name: string
  can_read_chats: boolean
  must_change_password: boolean
}

export interface Provider {
  id: number
  name: string
  base_url: string
  api_key_masked: string
  enabled: boolean
  created_at: string
}

export interface ModelConfig {
  id: number
  provider_id: number
  name: string
  model: string
  supports_tools: boolean
  supports_vision: boolean
  context_length: number
  extra_body: Record<string, unknown>
  enabled: boolean
  thinking_param: 'enable_thinking' | 'thinking' | 'chat_template_kwargs' | 'none'
  reasoning_echo: 'auto' | 'strip'
  /** 提示词缓存：auto 不动；mark 加 cache_control 标记 */
  prompt_cache?: 'auto' | 'mark'
}

export interface RouteRule {
  scene: string
  model_id: number | null
  fallback_model_id: number | null
}

export interface Quota {
  daily_tokens: number
  contact_name: string
  contact_email: string
  contact_phone: string
  /** 缓存命中的输入按一成计入每日额度 */
  cached_discount?: boolean
}

export interface DeviceUsage {
  device_id: number | null
  machine_name: string
  user_name: string
  owner?: string
  department?: string
  disabled?: boolean
  tokens: number
  requests: number
  today_tokens: number
  /** 单独设置的每日上限；null 表示跟全局走，0 表示不限 */
  daily_tokens: number | null
  /** 实际生效的每日上限，0 表示不限 */
  daily_limit: number
}

export interface SkillFile {
  path: string
  content: string | null
  binary?: boolean
  size?: number
}

export interface SkillSource {
  name: string
  skill_md: string
  files: SkillFile[]
}

export interface SkillDraft {
  name: string
  skill_md: string
  files: { path: string; content: string }[]
  notes: string[]
}

export interface Skill {
  name: string
  description: string
  version: string
  author: string
  origin: string
  size: number
  file_count: number
  required: boolean
  enabled: boolean
  /** 分类（空 = 员工端自动归类） */
  category?: string
  updated_at: string
  /** 服务器上的技能包文件不在了（数据库搬了、data 目录没拷）：员工端下载会失败 */
  file_missing?: boolean
}

/** MCP 连接器里员工连接时要填的一项 */
export interface McpField {
  key: string
  label: string
  secret: boolean
  required: boolean
  placeholder: string
  help: string
}

/** 管理员引入的一个 MCP 厂商 */
export interface McpVendor {
  id: string
  /** global（在这里手工建的）/ plugin（插件导入的） */
  source_type?: 'global' | 'plugin' | string
  plugin?: string
  source_plugin_version?: string
  source_mcp_config?: string
  source_server_name?: string
  name: string
  description: string
  detail: string
  icon: string
  publisher: string
  category: string
  homepage: string
  transport: 'http' | 'sse' | 'stdio'
  url: string
  command: string
  args: string[]
  env: Record<string, string>
  headers: Record<string, string>
  auth: 'none' | 'fields' | 'oauth'
  fields: McpField[]
  preset_masked: Record<string, string>
  oauth: Record<string, string>
  examples: string[]
  timeout_ms: number
  /** 内网自签 HTTPS：跳过证书校验。正式公网证书请保持 false */
  skip_tls_verify: boolean
  /** 标成只读的工具（对方工具原名）：员工端用它们不再每次确认；对方声明会删改数据的标了也不生效 */
  readonly_tools: string[]
  /** 本任务内同意一次：对方声明会删改数据的操作，员工在一个任务里同意一次即可（还要安全中心 mcp_task_approval） */
  task_approval?: boolean
  sort_order: number
  enabled: boolean
  updated_at: string
}

/** 保存时提交的内容：预填值传明文，不传表示不改，传空字符串表示清掉 */
export type McpVendorIn = Omit<McpVendor, 'preset_masked' | 'updated_at'> & { preset?: Record<string, string> }

export interface McpDraft {
  id: string
  name: string
  transport: 'http' | 'sse' | 'stdio'
  url: string
  command: string
  args: string[]
  env: Record<string, string>
  headers: Record<string, string>
  auth: 'none' | 'fields' | 'oauth'
  fields: McpField[]
  preset: Record<string, string>
  exists: boolean
  description: string
  homepage: string
  icon: string
  /** config / page / endpoint / registry / server.json */
  source: string
  notes: string[]
}

export interface McpTestResult {
  ok: boolean
  server_name: string
  server_version: string
  /** read_only / destructive：对方自己在工具上的声明（老服务端没有） */
  tools: { name: string; description: string; read_only?: boolean; destructive?: boolean }[]
  error: string
}

export interface Device {
  id: number
  machine_name: string
  user_name: string
  os_version: string
  client_version: string
  ui_language: string
  disabled: boolean
  created_at: string
  last_seen: string | null
  signed_out_at?: string | null
  /** 看门狗心跳：正在跑的任务个数；有任务在跑却超过 10 分钟没心跳 = 失联（stalled） */
  running_count?: number
  heartbeat_at?: string | null
  stalled?: boolean
  domain: string
  ip_addresses: string
  observed_ip: string
  mac_address: string
  machine_guid: string
  /** 员工端怎么装的：managed（安装程序 + 代理）/ setup（安装程序，没代理）/ portable（免安装版）；空 = 老版本没报 */
  install_kind?: '' | 'managed' | 'setup' | 'portable'
  /** WebView2 运行时版本 */
  webview_version?: string
  owner: string
  department: string
  note: string
  /** 跨电脑同步：person_key 相同的算同一个人；person_manual = IT 手动关联 / 解除过 */
  person_key?: string
  person_manual?: boolean
}

/** 跨电脑同步（docs/roaming.md）：这台电脑算谁、和哪些电脑是同一个人 */
export interface RoamingPerson {
  person_key: string
  manual: boolean
  /** 按域账号自动认出来的；本机账号为空 */
  auto_key: string
  devices: { id: number; machine_name: string; user_name: string; last_seen: string | null }[]
}

// ---------- 运维代理与下发任务 ----------

/** 装了运维代理（Windows 服务）的电脑。machine_guid 与设备台账对应同一台机器。 */
export interface MachineAgent {
  id: number
  machine_guid: string
  machine_name: string
  os_version: string
  agent_version: string
  disabled: boolean
  created_at: string
  last_seen: string | null
  inventory_at: string | null
  /** 比已发布的最新员工端版本旧（员工端包里带的代理和员工端同一个版本号） */
  outdated?: boolean
  /** 自升级失败、已回滚时那个版本 */
  self_update_failed?: string
}

export interface MachineAgentDetail extends MachineAgent {
  inventory: Record<string, unknown>
}

export type AgentTaskKind = 'collect_info' | 'clean' | 'optimize' | 'install' | 'repair' | 'restart'

export type RunStatus = 'pending' | 'running' | 'succeeded' | 'failed' | 'cancelled' | 'expired'

export interface AgentJob {
  id: number
  kind: AgentTaskKind
  title: string
  params: Record<string, unknown>
  created_by: string
  created_at: string
  cancelled_by: string
  total: number
  counts: Partial<Record<RunStatus, number>>
}

export interface AgentRun {
  id: number
  job_id: number
  agent_id: number
  machine_name: string
  status: RunStatus
  created_at: string
  started_at: string | null
  finished_at: string | null
  exit_code: number | null
  output: string
  result: Record<string, unknown>
  kind: string
  title: string
}

export interface AgentJobDetail extends AgentJob {
  runs: AgentRun[]
}

export interface SoftwarePackage {
  id: number
  name: string
  version: string
  filename: string
  kind: 'msi' | 'exe'
  size: number
  sha256: string
  silent_args: string
  uploaded_by: string
  created_at: string
}

// ---------- 下发给员工端 AI agent 的远程指令 ----------

/** 一条自然语言指令，下发给若干台电脑的 AI agent 去理解并执行。 */
export interface RemoteInstruction {
  id: number
  prompt: string
  title: string
  created_by: string
  created_at: string
  cancelled_by: string
  total: number
  counts: Partial<Record<RunStatus, number>>
}

/** 指令在某一台电脑上的执行记录。 */
export interface InstructionRun {
  id: number
  instruction_id: number
  device_id: number
  machine_name: string
  user_name: string
  status: RunStatus
  created_at: string
  started_at: string | null
  finished_at: string | null
  answer: string
  error: string
  conversation_id: string
}

export interface RemoteInstructionDetail extends RemoteInstruction {
  runs: InstructionRun[]
}

export interface InstructionTemplate {
  id: number
  name: string
  prompt: string
  created_by: string
  created_at: string
}

// ---------- 安全中心（IT 配置，下发到员工端） ----------

/** 安全中心一项的目录定义（来自服务端 /security/catalog）。 */
export interface SecurityCatalogItem {
  key: string
  kind: 'bool' | 'int'
  default: boolean | number
  locked_by_default: boolean
  title: string
  risk: string
}

/** 某一项最终生效的值与锁状态。 */
export interface SecurityEffectiveItem {
  value: boolean | number
  locked: boolean
  kind: 'bool' | 'int'
  title: string
  risk: string
  default: boolean | number
  min?: number
  max?: number
}

export interface SecurityDefaults {
  values: Record<string, boolean | number>
  locks: Record<string, boolean>
  effective: Record<string, SecurityEffectiveItem>
}

export interface AuditLog {
  id: number
  device_id: number | null
  machine_name: string
  user_name: string
  conversation_id: string
  tool_name: string
  arguments: string
  scene: string
  risk: string
  decision: string
  status: string
  summary: string
  /** 专家执行时的子任务 ID；主助手自己的调用为空 */
  subtask_id?: string
  /** main 或 expert:<专家 ID> */
  actor?: string
  /** 远程 / 定时 / 事件任务依据的授权记录 */
  grant_id?: string
  /** 员工端任务账本的任务编号（同一件事跨好几轮）；老员工端为空 */
  task_id?: string
  /** MCP 工具当时的连接器来源：global / plugin:<插件>@<版本> / unknown */
  mcp_source?: string
  occurred_at: string
  created_at: string
}

export interface UsageTotals {
  prompt: number
  completion: number
  requests: number
  tokens: number
}

export interface UserUsage {
  device_id: number | null
  machine_name: string
  user_name: string
  label: string
  tokens: number
  requests: number
  today_tokens: number
}

export interface Dashboard {
  generated_at: string
  day: string
  online_minutes: number
  online_devices: number
  total_devices: number
  disabled_devices: number
  active_today: number
  daily_limit: number
  /** 单独设置了每日上限的电脑数 */
  custom_limits?: number
  today: UsageTotals
  yesterday: UsageTotals
  days: string[]
  daily: ({ day: string } & UsageTotals)[]
  users: UserUsage[]
  user_series: (Omit<UserUsage, 'tokens' | 'requests' | 'today_tokens'> & { data: number[] })[]
  scenes_today: { scene: string; tokens: number; requests: number }[]
  scenes: { scene: string; tokens: number; requests: number }[]
  /** 按模型：近 N 天合计（按 token 从多到少），每个模型分场景 */
  models?: ModelUsage[]
  /** 每日按模型的 token，前几个模型分开，其余并成「其他」 */
  model_series?: { model: string; data: number[] }[]
  /** 按用途：正常对话 / 压缩 / 复盘 / 标题……近 N 天合计（按 token 从多到少） */
  purposes?: PurposeUsage[]
  /** 最费 token 的对话（近 N 天，只有数字不含内容） */
  conversations?: ConversationUsage[]
  /** 「后台整理」场景有没有配模型；没配时压缩、复盘这些后台调用按办事模型算 */
  background_configured?: boolean
  /** 近 N 天会改走「后台整理」的那些后台调用用了多少 */
  background_tokens?: number
  online: { device_id: number; machine_name: string; user_name: string; client_version: string; last_seen: string }[]
}

export interface ConversationUsage {
  device_id: number | null
  machine_name: string
  user_name: string
  label: string
  conversation_id: string
  tokens: number
  prompt: number
  completion: number
  cached: number
  /** 调了几次模型（步数） */
  requests: number
  /** 平均每次发多少：对话越长越大 */
  avg_prompt: number
  first_day: string
  last_day: string
}

export interface PurposeUsage {
  purpose: string
  tokens: number
  prompt: number
  completion: number
  cached: number
  requests: number
  today_tokens: number
}

export interface ModelUsage {
  model: string
  tokens: number
  prompt: number
  completion: number
  requests: number
  /** 输入里命中模型服务商提示词缓存的部分（上游不报就是 0） */
  cached?: number
  today_tokens: number
  today_requests: number
  scenes: { scene: string; tokens: number }[]
}

export interface ChatConversation {
  conversation_id: string
  device_id: number | null
  machine_name: string
  user_name: string
  scene: string
  turns: number
  tokens: number
  model: string
  started_at: string
  last_at: string
}

export interface ChatRecord {
  id: number
  conversation_id: string
  machine_name: string
  user_name: string
  scene: string
  model: string
  user_content: string
  assistant_content: string
  attachments: number
  prompt_tokens: number
  completion_tokens: number
  created_at: string
}

export interface ChatAccess {
  username: string
  action: string
  target: string
  detail: string
  created_at: string
}

export interface AsrConfig {
  model_id: number | null
  model_name: string
  upstream_model: string
  provider: string
  base_url: string
  transport: string
  language: string
  hotwords: string
  vocabulary_id: string
  shared_hotwords: string[]
}

export interface AsrProbe {
  ok: boolean
  transport: string | null
  notes: Record<string, string>
  saved: boolean
}


/** 员工端的一个版本。发布之后全厂电脑会自己装上 */
export interface Release {
  id: number
  version: string
  notes: string
  filename: string
  size: number
  sha256: string
  published: boolean
  uploaded_by: string
  created_at: string
  /** 服务器上的 zip 没了：发不出去，要重新上传 */
  file_missing?: boolean
  /** windows / macos-arm64 / macos-x64（老服务端不回，当 windows） */
  platform?: ReleasePlatform
}

export type ReleasePlatform = 'windows' | 'macos-arm64' | 'macos-x64'

/** 安装凭证：每下载一次员工端安装包生成一张，吊销后用那个包新装的电脑注册不上 */
export interface EnrollmentTicket {
  id: number
  label: string
  server_url: string
  created_by: string
  created_at: string
  revoked: boolean
  uses: number
  last_used_at: string | null
}

export type LegalKind = 'terms' | 'privacy'

/** 用户协议 / 隐私政策（Markdown） */
export interface LegalDoc {
  kind: LegalKind
  title: string
  content: string
  version: string
  updated_at: string | null
  updated_by: string
  /** 改过（不是默认文本） */
  customized: boolean
}

export type FeedbackStatus = 'open' | 'done'

export interface FeedbackItem {
  id: number
  device_id: number | null
  machine_name: string
  user_name: string
  client_version: string
  content: string
  images: string[]
  logs_size: number
  status: FeedbackStatus
  note: string
  handled_by: string
  handled_at: string | null
  created_at: string
}

export interface FeedbackPage {
  items: FeedbackItem[]
  total: number
  open: number
}

// ---------- 专家 ----------
export interface ExpertFields {
  name: string
  avatar: string
  tagline: string
  category: string
  tags: string[]
  author: string
  description: string
  instructions: string
  knowledge: string
  examples: string[]
  preferred_skills: string[]
  mcp_servers: string[]
  disallowed_tools: string[]
  read_only: boolean
  model_id: number | null
  allow_direct: boolean
  allow_delegate: boolean
  /** 通用辅助：总在主助手的候选专家里（不看和问题相不相关） */
  helper: boolean
  sort_order: number
}

export interface ExpertIn extends ExpertFields {
  id: string
}

export interface Expert extends ExpertIn {
  status: 'draft' | 'published' | 'offline'
  version: number
  uses: number
  users: number
  dirty: boolean
  published_at: string | null
  published_by: string
  updated_by: string
  updated_at: string | null
}

// ---------- 专家派遣 ----------
export type SubtaskStatus = 'running' | 'completed' | 'partial' | 'needs_input' | 'failed' | 'cancelled' | 'timed_out'

/** 一次子代理（spawn_agent，审计 A-03）：员工端跑完报的数字，没有任务说明和回答 */
export interface SubagentRun {
  id: string
  device_id: number | null
  machine_name: string
  user_name: string
  department: string
  run_id: string
  context: 'fork' | 'fresh' | ''
  read_only: boolean
  status: 'completed' | 'partial' | 'failed' | 'cancelled' | 'timed_out'
  error_code: string
  tool_calls: number
  tool_failures: number
  prompt_tokens: number
  completion_tokens: number
  token_cap: number
  duration_ms: number
  created_at: string
}

export interface SubagentRuns {
  items: SubagentRun[]
  summary: { runs: number; tokens: number; by_status: Record<string, { runs: number; tokens: number }> }
}

/** 一次派遣。task / summary / error 属于聊天内容，没有查看聊天内容的权限时为空 */
export interface Subtask {
  id: string
  device_id: number | null
  machine_name: string
  user_name: string
  owner: string
  conversation_id: string
  run_id: string
  seq: number
  expert_id: string
  expert_name: string
  expert_version: number
  published_version: number
  task: string
  status: SubtaskStatus
  token_cap: number
  prompt_tokens: number
  completion_tokens: number
  estimated_calls: number
  tool_calls: number
  local_tokens: number
  summary: string
  error_code: string
  error: string
  cancel_reason: string
  result_truncated: boolean
  created_at: string
  finished_at: string | null
  deadline_at: string
  duration_ms: number | null
}

export interface ExpertDraft extends ExpertFields {
  id: string
  notes: string[]
}

export interface ExpertVersion {
  version: number
  note: string
  published_by: string
  published_at: string
  snapshot: ExpertFields
}

export interface ExpertOption {
  value: string
  label: string
  detail: string
}

export interface ExpertOptions {
  tools: ExpertOption[]
  skills: ExpertOption[]
  mcp: ExpertOption[]
  models: ExpertOption[]
}

/** 产品页（落地页）下载 */
export interface LandingDownload {
  enabled: boolean
  server_url: string
  ticket_id: number | null
  ticket_uses: number
  version: string
  /** 只提供安装程序（隐藏 zip 免安装版：没有运维代理、不能自动升级） */
  installer_only: boolean
}

/** MCP 运行环境（便携版 Node.js / uv / Python）与 npm、PyPI 缓存代理 */
export interface McpRuntimeItem {
  name: 'node' | 'uv' | 'python'
  title: string
  version: string
  url: string
  cached: boolean
  size: number
}
export interface McpRuntimeConf {
  enabled: boolean
  npm: 'official' | 'npmmirror'
  pypi: 'official' | 'tuna'
  node_dist: 'official' | 'npmmirror'
  overrides: Record<string, { version?: string; url?: string }>
  runtimes: McpRuntimeItem[]
  mirror_size: number
}

// ---------- 通道（钉钉） ----------

export interface DingTalkConfig {
  enabled: boolean
  client_id: string
  /** 打码后的值 */
  client_secret: string
  robot_code: string
  connected: boolean
  connected_since: string | null
  last_error: string
  received: number
  last_message_at: string | null
  bindings: number
}

export interface WeComConfig {
  enabled: boolean
  bot_id: string
  /** 打码后的值 */
  secret: string
  connected: boolean
  connected_since: string | null
  last_error: string
  received: number
  last_message_at: string | null
  bindings: number
}

export interface ChannelBinding {
  id: number
  channel: string
  external_name: string
  created_at: string
  last_used: string | null
  device_id: number
  machine_name: string
  user_name: string
}

export interface ChannelMessageRow {
  id: number
  channel: string
  external_name: string
  machine_name: string
  text: string
  status: 'pending' | 'running' | 'succeeded' | 'failed' | 'expired'
  answer: string
  error: string
  replied: boolean
  created_at: string
  finished_at: string | null
}

/** 手机端（安卓 App）的开关和策略 */
export interface MobileConfig {
  enabled: boolean
  /** 电脑上执行到需要确认的操作时，允许在手机上批准 */
  allow_approval: boolean
  /** 手机多久没回答就当拒绝 */
  approval_timeout_min: number
  phones: number
  connected: number
}

/** 手机对话联网搜索（博查 / Serper / Tavily） */
export interface MobileWebSearchConfig {
  enabled: boolean
  provider: 'bocha' | 'serper' | 'tavily' | string
  count: number
  api_key_masked: string
  api_key_set: boolean
  ready: boolean
}

/** 绑定到员工电脑的一部手机 */
export interface MobilePhone {
  id: number
  name: string
  platform: string
  app_version: string
  created_at: string
  last_seen: string | null
  connected: boolean
  device_id: number
  machine_name: string
  user_name: string
}

/** 手机 App 的一个版本（APK） */
export interface MobileRelease {
  id: number
  version_name: string
  version_code: number
  notes: string
  filename: string
  size: number
  sha256: string
  published: boolean
  uploaded_by: string
  created_at: string
  /** 相对服务器地址的下载路径（不需要登录，靠链接里的随机串） */
  download_path: string
  file_missing: boolean
}

/** 快捷指令：员工输入 /name 参数… 时把模板里的 {参数} 按顺序替换 */
export interface SlashCommand {
  name: string
  title: string
  description: string
  template: string
}

/** 工具规则：只能收紧（拦下、必须确认），或者加提醒、给结果打码 */
export interface ToolRule {
  name: string
  enabled: boolean
  tools: string
  match: string
  action: 'block' | 'confirm' | 'note' | 'none'
  message: string
  redact: string
}

/** 插件包（目录结构同 Claude Code plugins） */
export interface PluginManifest {
  skills: { name: string; description: string }[]
  commands: SlashCommand[]
  experts: { id: string; name: string; description: string }[]
  connectors: PluginConnector[]
  rules: ToolRule[]
  /** HTTP 钩子（装进来是关着的，超级管理员在「钩子」页审核后打开） */
  hooks?: { name: string; events: string[]; tools: string; match: string; url: string }[]
  warnings: string[]
}

export interface PluginCounts {
  skills: number
  commands: number
  experts: number
  connectors: number
  rules: number
  /** HTTP 钩子（旧版服务端没有这一项） */
  hooks?: number
}

export interface PluginItem {
  id: string
  name: string
  version: string
  description: string
  author: string
  homepage: string
  origin: string
  manifest: PluginManifest
  counts: PluginCounts
  departments: string[]
  required: boolean
  enabled: boolean
  installed_by: string
  updated_at: string
}

/** 插件市场里的一项（routers/plugins.py marketplace） */
export interface PluginMarketItem {
  id: string
  name: string
  description: string
  version: string
  category: string
  /** 导入时用的目录；supported 为 false 时为空 */
  subdir: string
  supported: boolean
  /** 不能直接导入的原因 */
  reason: string
  /** 已经装过的版本；没装过为 null */
  installed_version: string | null
}

export interface PluginMarket {
  name: string
  owner: string
  items: PluginMarketItem[]
}

export interface PluginPreview {
  id: string
  name: string
  version: string
  description: string
  author: string
  manifest: PluginManifest
  counts: PluginCounts
  conflicts: string[]
  upgrade_from: string | null
}

/** 任务授权记录：不是员工坐在电脑前发起的任务，「谁让做、做到哪」 */
export interface TaskGrant {
  id: string
  device_id: number | null
  conversation_id: string
  origin: 'mobile' | 'dingtalk' | 'wecom' | 'instruction' | 'schedule' | 'event'
  reference: string
  requested_by: string
  /** 原话；没有聊天查看权限时为空 */
  instruction: string
  permission: 'readonly' | 'workspace' | 'full'
  workspace: string
  verified: boolean
  created_at: string
}

/** 事件触发：外部系统推一个事件，就在指定电脑上开一个任务 */
export interface EventTrigger {
  id: string
  name: string
  device_id: number | null
  device_name: string
  template: string
  permission: 'readonly' | 'workspace' | 'full'
  rehearsal: boolean
  enabled: boolean
  token_prefix: string
  fire_count: number
  last_fired_at: string | null
  created_by: string
  url: string
  /** 只在创建时返回一次 */
  token?: string
}

export interface EventRun {
  id: number
  trigger_id: string
  status: string
  error: string
  answer: string
  rehearsal: boolean
  created_at: string
  finished_at: string | null
}

/** 插件里的一个 MCP 服务落成连接器的结果 */
export interface PluginConnector {
  server: string
  id: string
  transport: string
  command: string
  args: string[]
  url: string
  source_manifest: string
  source_mcp_config: string
  vendor_id: string
  result: 'NEW' | 'UPDATE' | 'REUSE_EXISTING' | 'CONFLICT' | 'RENAMED'
  reason: string
  suggested_rename: string
}

// ---------- 部门与隔离 ----------

/** 部门清单里的一项。 */
export interface Department {
  id: number
  name: string
  note: string
  sort_order: number
  /** 这个部门的电脑（不含已停用的） */
  devices: number
  /** 部门单独设置了几项安全设置 */
  policy_items: number
}

/** 某一层（部门 / 单台电脑）单独的安全设置：只存和上一层不一样的项。 */
export interface LayerPolicy {
  overrides: Record<string, boolean | number>
  locks: Record<string, boolean>
  note: string
  effective: Record<string, SecurityEffectiveItem>
}

/** 使用范围：部门名 + 电脑 id，两个都空 = 全公司。 */
export interface ItemScope {
  departments: string[]
  devices: number[]
}

export type ScopeKind = 'skill' | 'expert' | 'mcp'

/** 一台电脑现在能用什么、安全设置每项来自哪一层。 */
export interface DeviceAccess {
  department: string
  department_known: boolean
  skills: string[]
  experts: { id: string; name: string }[]
  mcp: { id: string; name: string }[]
  security: Record<string, SecurityEffectiveItem>
  security_sources: Record<string, 'device' | 'department' | 'global' | 'default'>
}

// ---------- 团队（docs/team-mode.md）----------
export type TeamToolKind = 'shell' | 'write' | 'browser' | 'mcp' | 'developer' | 'desktop'
export interface TeamMember {
  expert_id: string
  note: string
  available?: boolean
}
export interface TeamIn {
  name: string
  description: string
  icon: string
  leader_note: string
  members: TeamMember[]
  model_id: number | null
  disabled_tools: TeamToolKind[]
  read_only: boolean
  scope_departments: string[]
  scope_devices: number[]
  /** 当队长的专家（空 = 主助手）；不能同时是成员 */
  leader_expert_id: string
  /** 示例任务，最多 5 条 */
  examples: string[]
}
export interface TeamNote {
  id: string
  team_id: string
  text: string
  kind: 'method' | 'source' | 'pitfall' | 'other'
  source: 'leader' | 'employee' | 'it'
  author: string
  created_at: string
  deletable: boolean
}
export interface TeamStat {
  team_id: string
  name: string
  source: 'it' | 'department' | 'personal'
  department: string
  dissolved: boolean
  runs: number
  planned: number
  completed: number
  completion_rate: number
  reassign_rate: number
  avg_tokens: number
  avg_seconds: number
  up: number
  down: number
  notes: number
}
export interface TeamRunRow {
  run_id: string
  device_id: number
  device_name: string
  department: string
  planned: number
  completed: number
  failed: number
  stopped: number
  reassigned: boolean
  tokens: number
  duration_seconds: number
  status: 'finished' | 'stopped' | 'failed' | 'interrupted'
  rating: number
  feedback: string
  created_at: string
}
export interface TeamTemplate {
  key: string
  name: string
  description: string
  icon: string
  leader_note: string
  roles: { role: string; note: string }[]
  examples: string[]
  disabled_tools: TeamToolKind[]
  read_only: boolean
}
export interface Team extends TeamIn {
  id: string
  /** it / department / personal */
  source: 'it' | 'department' | 'personal'
  owner_name: string
  owner_device_id: number | null
  department: string
  runs: number
  created_at: string
  updated_at: string
  dissolved_at: string | null
  dissolved_by: string
}

// ---------- 消息通知（docs/notices.md）----------
export type NoticeKind = 'upgrade' | 'feature' | 'maintenance' | 'security' | 'policy' | 'event' | 'tip' | 'general'
export interface NoticeIn {
  kind: NoticeKind
  title: string
  summary: string
  body_html: string
  important: boolean
  action_label: string
  action_url: string
  scope_departments: string[]
  scope_devices: number[]
  publish_at: string | null
  expire_at: string | null
}
export interface Notice extends NoticeIn {
  id: string
  status: 'draft' | 'published' | 'withdrawn'
  published_at: string | null
  author: string
  created_at: string
  updated_at: string
  reads: number
  audience: number
  scheduled: boolean
  expired: boolean
}
export interface NoticeMedia {
  id: string
  mime: string
  size: number
  src: string
  preview: string
}
export interface NoticeReader {
  device_id: number
  machine_name: string
  user_name: string
  department: string
  read_at: string
}

// 无人值守任务（docs/unattended-jobs.md）
export type UnattendedKind = 'daily' | 'weekdays' | 'weekly' | 'monthly' | 'hourly'
export interface UnattendedSchedule {
  kind: UnattendedKind
  time: string
  days?: number[]
  day?: number
  every?: number
}
export interface UnattendedJob {
  id: number
  name: string
  prompt: string
  device_id: number | null
  device_name: string
  device_online: boolean
  permission: 'readonly' | 'workspace'
  rehearsal: boolean
  enabled: boolean
  schedule: UnattendedSchedule
  schedule_text: string
  utc_offset: number
  notify_departments: string[]
  notify_devices: number[]
  next_run_at: string | null
  last_run_at: string | null
  run_count: number
  skipped_at: string | null
  created_by: string
  created_at: string
}
export type UnattendedJobIn = Omit<UnattendedJob, 'id' | 'device_name' | 'device_online' | 'schedule_text' | 'next_run_at' | 'last_run_at' | 'run_count' | 'skipped_at' | 'created_by' | 'created_at'> & { device_id: number }
export interface UnattendedRun {
  id: number
  job_id: number | null
  job_name: string
  status: string
  error: string
  answer: string
  rehearsal: boolean
  delivered: boolean
  created_at: string
  finished_at: string | null
}

/** 钩子（docs/hooks.md）：AI 调用工具前后、任务结束时通知 IT 的 HTTP 地址 */
export type HookEvent = 'pre_tool' | 'post_tool' | 'stop'
export interface HookItem {
  id: number
  name: string
  events: HookEvent[]
  tools: string
  match: string
  url: string
  has_secret: boolean
  timeout_ms: number
  on_error: 'ask' | 'deny' | 'allow'
  skip_tls_verify: boolean
  enabled: boolean
  scope_departments: string[]
  scope_devices: number[]
  /** 由哪个插件装进来的；空 = 管理员直接建的 */
  plugin?: string
  created_by: string
  created_at: string
  updated_at: string
}
/** secret：undefined = 不改；'' = 去掉签名 */
export type HookIn = Omit<HookItem, 'id' | 'has_secret' | 'plugin' | 'created_by' | 'created_at' | 'updated_at'> & { secret?: string }
export interface HookCallRow {
  id: number
  hook_id: number | null
  hook_name: string
  event: HookEvent
  device_id: number | null
  tool_name: string
  decision: string
  reason: string
  error: string
  latency_ms: number
  created_at: string
}
export interface HookTestResult {
  ok: boolean
  decision: string | null
  reason: string
  error: string
  latency_ms: number
}

/** 回归评测（docs/evals.md） */
export interface EvalCase {
  id: string
  prompt: string
  must_include: string[]
  must_not_include: string[]
  regex: string
  rubric: string
}
export interface EvalRunSummary {
  id: number
  suite_id: number
  status: 'running' | 'done'
  note: string
  device_id: number | null
  expert_id: string
  total: number
  passed: number
  score: number | null
  regressions: string[]
  created_by: string
  created_at: string
  finished_at: string | null
}
export interface EvalSuite {
  id: number
  name: string
  description: string
  expert_id: string
  expert_name: string
  device_id: number | null
  device_name: string
  device_online: boolean
  permission: 'readonly' | 'workspace'
  pass_score: number
  cases: EvalCase[]
  created_by: string
  updated_at: string
  last_run: EvalRunSummary | null
  /** 从内置题库导入的：题库里的编号 */
  library_id: string
  /** 定时自动跑；空对象 = 只手动跑 */
  schedule: Partial<UnattendedSchedule>
  schedule_text: string
  utc_offset: number
  next_run_at: string | null
  /** 掉分时提醒发到这些部门 / 电脑 */
  notify_departments: string[]
  notify_devices: number[]
  /** 交给服务端执行池跑（docs/server-runner-design.md）；这时 device_id 只用来记用量、按它的安全设置 */
  use_runner: boolean
  /** 有执行节点在线（只在 use_runner 时算） */
  runner_online: boolean
}
export type EvalSuiteIn = Pick<EvalSuite, 'name' | 'description' | 'expert_id' | 'device_id' | 'permission' | 'pass_score' | 'cases'
  | 'schedule' | 'utc_offset' | 'notify_departments' | 'notify_devices' | 'use_runner'>
/** 服务端执行池的一个节点（运维 → 执行池） */
export interface RunnerNode {
  id: number
  name: string
  /** 已经拿登记码换过令牌 */
  registered: boolean
  online: boolean
  last_seen: string | null
  version: string
  max_parallel: number
  disabled: boolean
  running: number
  register_expires: string | null
  created_by: string
  created_at: string
  /** 只在新建 / 重新登记时返回一次 */
  register_code?: string
}
export interface EvalLibraryItem {
  id: string
  name: string
  description: string
  expert_id: string
  expert_name: string
  /** 指定的专家还没导入：导入后先用普通办事助手 */
  expert_missing: boolean
  cases: number
  imported: boolean
}
export interface EvalLibraryImport {
  created: string[]
  skipped: string[]
  missing_experts: string[]
}
export interface EvalCheck {
  name: string
  ok: boolean
  detail: string
}
export interface EvalResultRow {
  id: number
  case_id: string
  prompt: string
  status: 'pending' | 'judging' | 'done'
  answer: string
  error: string
  checks: EvalCheck[]
  judge_score: number | null
  judge_reason: string
  score: number
  passed: boolean
  finished_at: string | null
}
export interface EvalRunDetail extends EvalRunSummary {
  results: EvalResultRow[]
}

/** OpenTelemetry 导出（docs/observability.md） */
export interface ObservabilityConfig {
  enabled: boolean
  endpoint: string
  headers: { name: string; has_value: boolean }[]
  service_name: string
  include_identity: boolean
  timeout_ms: number
  traces_url: string
  stats: {
    queued: number
    sent: number
    dropped: number
    failed_batches: number
    last_error: string
    last_error_at: string | null
    last_sent_at: string | null
  }
}
/** value 不传 = 保持原来的值；'' = 清空 */
export interface ObservabilityIn {
  enabled: boolean
  endpoint: string
  headers: { name: string; value?: string }[]
  service_name: string
  include_identity: boolean
  timeout_ms: number
}

// ---------- 首页场景卡片（docs/home-scenes.md） ----------
export interface HomeSceneText {
  title: string
  description: string
  prompt: string
  needs: string
}
export interface HomeSceneIn extends HomeSceneText {
  category: string
  kind: string
  /** 点卡片直接进这位专家的对话（空 = 填进普通输入框） */
  expert_id: string
  icon: string
  tone: string
  i18n: Partial<Record<'vi' | 'en', HomeSceneText>>
  quick: boolean
  enabled: boolean
  sort_order: number
  scope_departments: string[]
  scope_devices: number[]
}
export interface HomeScene extends HomeSceneIn {
  id: string
  template: string
  author: string
  uses_30d: number
  created_at: string
  updated_at: string
}
/** 首页场景设置；个人周报、流程提示和卡片分开开关（docs/personal-insights.md），都默认关 */
export interface HomeSceneSettings {
  enabled: boolean
  weekly_report: boolean
  workflow_hints: boolean
  /** 「我的」页面、存为我的模板（docs/personal-assets.md） */
  personal_assets: boolean
}
export interface HomeSceneMeta {
  categories: { value: string; label: string }[]
  kinds: { value: string; label: string }[]
  icons: string[]
  tones: string[]
  templates: { id: string; category: string; title: string }[]
}

/** 员工自己添加的连接器（安全中心 user_connectors 打开的电脑才能加），后台只能看、删、收进公司目录 */
export interface UserConnectorAdmin {
  id: string
  name: string
  description: string
  icon: string
  category: string
  homepage: string
  transport: 'http' | 'sse'
  url: string
  headers: Record<string, string>
  auth: 'none' | 'fields' | 'oauth'
  fields: McpField[]
  source: 'manual' | 'registry'
  registry_name: string
  created_at: string
  updated_at: string
  device_id: number
  machine_name: string
  user_name: string
  department: string
}
