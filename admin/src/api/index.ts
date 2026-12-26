import { del, download, downloadPost, get, patch, post, put, request, upload } from './http'
import type { RoamingPerson, ObservabilityConfig, ObservabilityIn, EvalLibraryImport, EvalLibraryItem, EvalRunDetail, EvalRunSummary, EvalSuite, EvalSuiteIn, RunnerNode, HookCallRow, HookIn, HookItem, HookTestResult, Department, DeviceAccess, ItemScope, LayerPolicy, ScopeKind, SlashCommand, ToolRule, PluginItem, PluginMarket, PluginPreview, TaskGrant, EventTrigger, EventRun, UnattendedJob, UnattendedJobIn, UnattendedRun,
  ChannelBinding,
  ChannelMessageRow,
  DingTalkConfig,
  MobileConfig,
  MobileWebSearchConfig,
  MobilePhone,
  MobileRelease,
  ReleasePlatform,
  WeComConfig,
  Notice,
  NoticeIn,
  HomeScene,
  HomeSceneIn,
  HomeSceneMeta,
  HomeSceneSettings,
  NoticeMedia,
  NoticeReader,
  Team,
  TeamIn,
  TeamNote,
  TeamRunRow,
  TeamStat,
  TeamTemplate,
  Expert,
  ExpertDraft,
  ExpertFields,
  ExpertIn,
  ExpertOptions,
  ExpertVersion,
  Subtask,
  SubagentRuns,
  SubtaskStatus,
  EnrollmentTicket,
  FeedbackItem,
  FeedbackPage,
  FeedbackStatus,
  LegalDoc,
  LegalKind,
  AdminUser,
  Release,
  AgentJob,
  AgentJobDetail,
  AgentRun,
  AgentTaskKind,
  AsrConfig,
  AsrProbe,
  AuditLog,
  ChatAccess,
  ChatConversation,
  ChatRecord,
  Dashboard,
  Device,
  DeviceUsage,
  LoginResult,
  MachineAgent,
  MachineAgentDetail,
  ModelConfig,
  Provider,
  Quota,
  RemoteInstruction,
  RemoteInstructionDetail,
  InstructionTemplate,
  RouteRule,
  SecurityCatalogItem,
  SecurityDefaults,
  LandingDownload,
  McpRuntimeConf,
  Skill,
  SkillDraft,
  SkillSource,
  McpDraft,
  UserConnectorAdmin,
  McpTestResult,
  McpVendor,
  McpVendorIn,
  SoftwarePackage,
} from './types'

/** 改名导入：插件里的服务名 → 新的连接器标识，查询参数写成 rename=原名=新标识 */
const renameQuery = (renames: Record<string, string>) =>
  Object.entries(renames).filter(([, v]) => v.trim()).map(([k, v]) => `${k}=${v.trim()}`)

export const api = {
  // 账号
  login: (username: string, password: string) =>
    request<LoginResult>('/login', { method: 'POST', body: { username, password }, silent: true }),
  logout: () => request<void>('/logout', { method: 'POST', silent: true }),
  me: () => get<AdminUser>('/me'),
  changePassword: (old_password: string, new_password: string) =>
    request<void>('/password', { method: 'POST', body: { old_password, new_password }, silent: true }),
  users: () => get<AdminUser[]>('/users'),
  createUser: (body: { username: string; password: string; display_name: string; can_read_chats: boolean; can_dispatch: boolean; is_owner: boolean }) =>
    post<AdminUser>('/users', body),
  updateUser: (id: number, body: Partial<{ display_name: string; can_read_chats: boolean; can_dispatch: boolean; is_owner: boolean; disabled: boolean; password: string }>) =>
    patch<AdminUser>(`/users/${id}`, body),

  // 首页
  dashboard: (days: number) => get<Dashboard>('/dashboard', { days }),

  // 模型
  providers: () => get<Provider[]>('/providers'),
  createProvider: (body: { name: string; base_url: string; api_key: string; enabled: boolean }) =>
    post<Provider>('/providers', body),
  updateProvider: (id: number, body: Partial<{ name: string; base_url: string; api_key: string; enabled: boolean }>) =>
    patch<Provider>(`/providers/${id}`, body),
  deleteProvider: (id: number) => del(`/providers/${id}`),
  syncModels: (id: number) => post<{ total: number; added: string[]; skipped: number }>(`/providers/${id}/sync-models`),
  models: () => get<ModelConfig[]>('/models'),
  createModel: (body: Omit<ModelConfig, 'id'>) => post<ModelConfig>('/models', body),
  updateModel: (id: number, body: Partial<Omit<ModelConfig, 'id'>>) => patch<ModelConfig>(`/models/${id}`, body),
  deleteModel: (id: number) => del(`/models/${id}`),
  testModel: (id: number) =>
    post<{ ok: boolean; status?: number; error?: string; elapsed_ms?: number; kind?: string; languages?: string[]; mime?: string; audio?: string }>(`/models/${id}/test`),
  routes: () => get<RouteRule[]>('/routes'),
  setRoute: (scene: string, model_id: number | null, fallback_model_id: number | null) =>
    put<RouteRule>(`/routes/${scene}`, { model_id, fallback_model_id }),

  // 配额与用量
  quota: () => get<Quota>('/quota'),
  setQuota: (body: Partial<Quota>) => put<Quota>('/quota', body),
  usage: (days: number) => get<DeviceUsage[]>('/usage', { days }),
  /** 单独设置一台电脑的每日上限：null 跟全局走，0 不限制 */
  setDeviceQuota: (deviceId: number, daily_tokens: number | null) =>
    put<DeviceUsage>(`/devices/${deviceId}/quota`, { daily_tokens }),

  // 技能库
  skills: () => get<Skill[]>('/skills'),
  importSkill: (url: string, required: boolean) => post<{ imported: string[] }>('/skills/import', { url, required }),
  uploadSkill: (file: File, required: boolean) => {
    const form = new FormData()
    form.append('file', file)
    return request<{ imported: string[] }>('/skills/upload', { method: 'POST', body: form, query: { required } })
  },
  updateSkill: (name: string, body: Partial<{ required: boolean; enabled: boolean; category: string }>) =>
    patch<Skill>(`/skills/${encodeURIComponent(name)}`, body),
  deleteSkill: (name: string) => del(`/skills/${encodeURIComponent(name)}`),
  mcpRuntime: () => get<McpRuntimeConf>('/mcp-runtime'),
  saveMcpRuntime: (body: Omit<McpRuntimeConf, 'runtimes' | 'mirror_size'>) => put<McpRuntimeConf>('/mcp-runtime', body),
  prefetchMcpRuntime: (name: string) => post<McpRuntimeConf>(`/mcp-runtime/${name}/prefetch`),
  uploadMcpRuntime: (name: string, file: File) => {
    const form = new FormData()
    form.append('file', file)
    return request<McpRuntimeConf>(`/mcp-runtime/${name}/upload`, { method: 'POST', body: form })
  },
  landing: () => get<LandingDownload>('/landing'),
  setLanding: (enabled: boolean, server_url: string, installer_only?: boolean) =>
    put<LandingDownload>('/landing', { enabled, server_url, installer_only }),
  rotateLanding: () => post<LandingDownload>('/landing/rotate'),
  skillSource: (name: string) => get<SkillSource>(`/skills/${encodeURIComponent(name)}/source`),
  draftSkill: (text: string, name?: string) => post<SkillDraft>('/skills/draft', { text, name: name || null }),
  createSkill: (body: { name: string; skill_md: string; files: { path: string; content: string }[]; required: boolean; origin: string }) =>
    post<Skill>('/skills', body),
  saveSkillSource: (name: string, body: { skill_md: string; files: { path: string; content: string }[]; remove: string[] }) =>
    put<Skill>(`/skills/${encodeURIComponent(name)}/source`, body),

  // 专家
  experts: () => get<Expert[]>('/experts'),
  expertOptions: () => get<ExpertOptions>('/experts/options'),
  draftExpert: (text: string) => post<ExpertDraft>('/experts/draft', { text }),
  createExpert: (body: ExpertIn) => post<Expert>('/experts', body),
  updateExpert: (id: string, body: ExpertFields) => put<Expert>(`/experts/${encodeURIComponent(id)}`, body),
  publishExpert: (id: string, note: string) => post<Expert>(`/experts/${encodeURIComponent(id)}/publish`, { note }),
  offlineExpert: (id: string) => post<Expert>(`/experts/${encodeURIComponent(id)}/offline`),
  discardExpert: (id: string) => post<Expert>(`/experts/${encodeURIComponent(id)}/discard`),
  expertVersions: (id: string) => get<ExpertVersion[]>(`/experts/${encodeURIComponent(id)}/versions`),
  restoreExpert: (id: string, version: number) => post<Expert>(`/experts/${encodeURIComponent(id)}/versions/${version}/restore`),
  deleteExpert: (id: string) => del(`/experts/${encodeURIComponent(id)}`),
  // 专家派遣：开关存在安全中心的全厂设置里（限超级管理员），派遣记录和审计日志同一保留期
  expertDelegation: () => get<{ enabled: boolean }>('/experts/delegation'),
  setExpertDelegation: (enabled: boolean) => put<{ enabled: boolean }>('/experts/delegation', { enabled }),
  subtasks: (query: { limit: number; expert_id?: string; status?: SubtaskStatus | '' }) => get<Subtask[]>('/subtasks', query),
  // 子代理登记（安全中心「子代理」开着的电脑才报，只有数字）
  subagentRuns: (query: { days: number; limit: number; status?: string }) => get<SubagentRuns>('/subagents', query),

  // MCP 连接器（和技能库是两套接口）
  mcpVendors: () => get<McpVendor[]>('/mcp/vendors'),
  createMcpVendor: (body: McpVendorIn) => post<McpVendor>('/mcp/vendors', body),
  updateMcpVendor: (id: string, body: McpVendorIn) => put<McpVendor>(`/mcp/vendors/${encodeURIComponent(id)}`, body),
  patchMcpVendor: (id: string, body: Partial<{ enabled: boolean; sort_order: number; readonly_tools: string[] }>) =>
    patch<McpVendor>(`/mcp/vendors/${encodeURIComponent(id)}`, body),
  deleteMcpVendor: (id: string) => del(`/mcp/vendors/${encodeURIComponent(id)}`),
  parseMcpConfig: (text: string) => post<McpDraft[]>('/mcp/parse', { text }),
  userConnectors: () => get<UserConnectorAdmin[]>('/mcp/user-connectors'),
  deleteUserConnector: (id: string) => del(`/mcp/user-connectors/${encodeURIComponent(id)}`),
  adoptUserConnector: (id: string, newId: string) =>
    post<McpVendor>(`/mcp/user-connectors/${encodeURIComponent(id)}/adopt`, { id: newId }),
  testMcpVendor: (id: string, values: Record<string, string>) => post<McpTestResult>(`/mcp/vendors/${encodeURIComponent(id)}/test`, { values }),

  // 员工端版本（自动更新）
  releases: () => get<Release[]>('/releases'),
  uploadRelease: (file: File, version: string, notes: string, onProgress?: (p: number) => void, platform: ReleasePlatform = 'windows') => {
    const form = new FormData()
    form.append('file', file)
    form.append('version', version)
    form.append('notes', notes)
    form.append('platform', platform)
    return upload<Release>('/releases', form, onProgress)
  },
  // Windows 和 Mac 的版本存在两张表里，编号会重复：改 / 删要带上系统
  updateRelease: (id: number, body: Partial<{ published: boolean; notes: string }>, platform: ReleasePlatform = 'windows') =>
    patch<Release>(`/releases/${id}?platform=${platform}`, body),
  deleteRelease: (id: number, platform: ReleasePlatform = 'windows') => del(`/releases/${id}?platform=${platform}`),
  /** 员工端安装包：最新发布的版本 + 服务器地址 + 一张新的安装凭证，员工装完点「登录」就行 */
  /** exe：安装程序（员工端 + 运维代理，IT 双击一次装好）；zip：解压即用（只有员工端） */
  /** Mac（platform 是 macos-*）：Mac 开通包，程序 + 旁边一个「双击开通」文件，format 不看 */
  downloadClientPackage: (server_url: string, label: string, format: 'exe' | 'zip', platform: ReleasePlatform = 'windows') =>
    downloadPost('/client-package', { server_url, label, format, platform },
      platform !== 'windows' ? `FlyknitBuddy-${platform}.zip` : format === 'exe' ? 'FlyknitBuddy-Setup.exe' : 'FlyknitBuddy.zip'),
  tickets: () => get<EnrollmentTicket[]>('/tickets'),

  // 工具规则：AI 调用工具前后的拦截 / 必须确认 / 提醒 / 结果打码
  plugins: () => get<{ items: PluginItem[]; departments: string[] }>('/plugins'),
  previewPlugin: (file: File, renames: Record<string, string> = {}) => {
    const form = new FormData()
    form.append('file', file)
    return request<PluginPreview>('/plugins/preview', { method: 'POST', body: form, query: { rename: renameQuery(renames) } })
  },
  uploadPlugin: (file: File, departments: string[], required: boolean, renames: Record<string, string> = {}, hold = false) => {
    const form = new FormData()
    form.append('file', file)
    return request<PluginItem>('/plugins/upload', {
      method: 'POST', body: form, query: { departments, required, rename: renameQuery(renames), hold },
    })
  },
  /** 浏览插件市场（Claude Code 的 marketplace 仓库）：只列出来，不安装 */
  pluginMarket: (url: string) => post<PluginMarket>('/plugins/marketplace', { url }),
  previewPluginUrl: (url: string, subdir: string, renames: Record<string, string> = {}) =>
    post<PluginPreview>('/plugins/preview-url', { url, subdir, renames }),
  importPlugin: (url: string, departments: string[], required: boolean, renames: Record<string, string> = {}, subdir = '', hold = false) =>
    post<PluginItem>('/plugins/import', { url, departments, required, renames, subdir, hold }),
  updatePlugin: (id: string, body: Partial<{ enabled: boolean; required: boolean; departments: string[] }>) =>
    patch<PluginItem>(`/plugins/${encodeURIComponent(id)}`, body),
  deletePlugin: (id: string) => del(`/plugins/${encodeURIComponent(id)}`),
  toolRules: () => get<{ items: ToolRule[] }>('/tool-rules'),
  saveToolRules: (items: ToolRule[]) => put<{ items: ToolRule[] }>('/tool-rules', { items }),

  // 快捷指令：员工端输入框里打 / 选出来的提示词模板
  commands: () => get<{ items: SlashCommand[] }>('/commands'),
  saveCommands: (items: SlashCommand[]) => put<{ items: SlashCommand[] }>('/commands', { items }),

  // 用户协议与隐私政策（员工端登录界面上显示）
  legal: (kind: LegalKind) => get<LegalDoc>(`/legal/${kind}`),
  saveLegal: (kind: LegalKind, content: string) => put<LegalDoc>(`/legal/${kind}`, { content }),
  resetLegal: (kind: LegalKind) => del<LegalDoc>(`/legal/${kind}`),
  revokeTicket: (id: number) => post<EnrollmentTicket>(`/tickets/${id}/revoke`),

  // 语音
  dingtalk: () => get<DingTalkConfig>('/channels/dingtalk'),
  saveDingtalk: (body: { enabled: boolean; client_id: string; client_secret: string; robot_code: string }) =>
    put<DingTalkConfig>('/channels/dingtalk', body),
  wecom: () => get<WeComConfig>('/channels/wecom'),
  saveWecom: (body: { enabled: boolean; bot_id: string; secret: string }) => put<WeComConfig>('/channels/wecom', body),
  channelBindings: () => get<ChannelBinding[]>('/channels/bindings'),
  removeChannelBinding: (id: number) => del<{ ok: boolean }>(`/channels/bindings/${id}`),
  channelMessages: (limit = 100) => get<ChannelMessageRow[]>('/channels/messages', { limit }),
  mobile: () => get<MobileConfig>('/mobile'),
  saveMobile: (body: { enabled: boolean; allow_approval: boolean; approval_timeout_min: number }) => put<MobileConfig>('/mobile', body),
  mobileWebSearch: () => get<MobileWebSearchConfig>('/mobile/web-search'),
  saveMobileWebSearch: (body: { enabled: boolean; provider: string; count: number; api_key?: string | null }) =>
    put<MobileWebSearchConfig>('/mobile/web-search', body),
  mobilePhones: () => get<MobilePhone[]>('/mobile/phones'),
  revokeMobilePhone: (id: number) => del<{ ok: boolean }>(`/mobile/phones/${id}`),
  mobileReleases: () => get<MobileRelease[]>('/mobile/releases'),
  uploadMobileRelease: (file: File, versionName: string, versionCode: number, notes: string, onProgress?: (p: number) => void) => {
    const form = new FormData()
    form.append('file', file)
    form.append('version_name', versionName)
    form.append('version_code', String(versionCode))
    form.append('notes', notes)
    return upload<MobileRelease>('/mobile/releases', form, onProgress)
  },
  updateMobileRelease: (id: number, body: Partial<{ published: boolean; notes: string }>) =>
    patch<MobileRelease>(`/mobile/releases/${id}`, body),
  deleteMobileRelease: (id: number) => del(`/mobile/releases/${id}`),
  asr: () => get<AsrConfig>('/asr'),
  setAsrHotwords: (hotwords: string[]) => put<{ shared_hotwords: string[] }>('/asr/hotwords', { hotwords }),
  probeAsr: (save: boolean) => post<AsrProbe>('/asr/probe', undefined, { save }),

  // 设备与审计
  devices: () => get<Device[]>('/devices'),
  setDeviceDisabled: (id: number, disabled: boolean) => patch<Device>(`/devices/${id}`, { disabled }),
  deleteDevice: (id: number) => del(`/devices/${id}`),
  updateDevice: (id: number, body: Partial<{ disabled: boolean; owner: string; department: string; note: string }>) =>
    patch<Device>(`/devices/${id}`, body),
  // 无人值守任务：服务端按时间表派到常开的执行机，结果发到消息中心
  unattended: () => get<{ enabled: boolean; items: UnattendedJob[]; runs: UnattendedRun[] }>('/unattended'),
  setUnattendedSwitch: (enabled: boolean) => put<{ enabled: boolean }>('/unattended/switch', { enabled }),
  createUnattended: (body: UnattendedJobIn) => post<UnattendedJob>('/unattended', body),
  updateUnattended: (id: number, body: Partial<UnattendedJobIn>) => patch<UnattendedJob>(`/unattended/${id}`, body),
  deleteUnattended: (id: number) => del(`/unattended/${id}`),
  runUnattended: (id: number) => post<{ message_id: number }>(`/unattended/${id}/run`, {}),
  hooks: () => get<{ enabled: boolean; items: HookItem[]; calls: HookCallRow[] }>('/hooks'),
  setHooksSwitch: (enabled: boolean) => put<{ enabled: boolean }>('/hooks/switch', { enabled }),
  createHook: (body: HookIn) => post<HookItem>('/hooks', body),
  updateHook: (id: number, body: Partial<HookIn>) => patch<HookItem>(`/hooks/${id}`, body),
  deleteHook: (id: number) => del(`/hooks/${id}`),
  testHook: (id: number) => post<HookTestResult>(`/hooks/${id}/test`, {}),
  evals: () => get<{ items: EvalSuite[] }>('/evals'),
  runners: () => get<{ items: RunnerNode[]; queued: number }>('/runners'),
  createRunner: (body: { name: string; max_parallel: number }) => post<RunnerNode>('/runners', body),
  runnerCode: (id: number) => post<RunnerNode>(`/runners/${id}/code`, {}),
  updateRunner: (id: number, body: { name?: string; max_parallel?: number; disabled?: boolean }) => patch<RunnerNode>(`/runners/${id}`, body),
  deleteRunner: (id: number) => del(`/runners/${id}`),
  createEval: (body: EvalSuiteIn) => post<EvalSuite>('/evals', body),
  updateEval: (id: number, body: Partial<EvalSuiteIn>) => patch<EvalSuite>(`/evals/${id}`, body),
  deleteEval: (id: number) => del(`/evals/${id}`),
  runEval: (id: number, note: string) => post<EvalRunSummary>(`/evals/${id}/run`, { note }),
  evalRuns: (id: number) => get<{ items: EvalRunSummary[] }>(`/evals/${id}/runs`),
  evalRun: (runId: number) => get<EvalRunDetail>(`/evals/runs/${runId}`),
  evalLibrary: () => get<{ items: EvalLibraryItem[] }>('/evals/library'),
  importEvalLibrary: (ids: string[], deviceId: number | null) =>
    post<EvalLibraryImport>('/evals/library/import', { ids, device_id: deviceId }),
  observability: () => get<ObservabilityConfig>('/observability'),
  saveObservability: (body: ObservabilityIn) => put<ObservabilityConfig>('/observability', body),
  testObservability: () => post<{ ok: boolean; error: string; latency_ms: number }>('/observability/test', {}),
  eventTriggers: () => get<{ enabled: boolean; items: EventTrigger[]; runs: EventRun[] }>('/event-triggers'),
  setEventSwitch: (enabled: boolean) => put<{ enabled: boolean }>('/event-triggers/switch', { enabled }),
  createEventTrigger: (body: Omit<EventTrigger, 'device_name' | 'token_prefix' | 'fire_count' | 'last_fired_at' | 'created_by' | 'url' | 'token'>) =>
    post<EventTrigger>('/event-triggers', body),
  updateEventTrigger: (id: string, body: Partial<Pick<EventTrigger, 'name' | 'device_id' | 'template' | 'permission' | 'rehearsal' | 'enabled'>>) =>
    patch<EventTrigger>(`/event-triggers/${encodeURIComponent(id)}`, body),
  rotateEventToken: (id: string) => post<{ token: string; token_prefix: string }>(`/event-triggers/${encodeURIComponent(id)}/rotate`),
  deleteEventTrigger: (id: string) => del(`/event-triggers/${encodeURIComponent(id)}`),
  grants: (query: { device_id?: number; conversation_id?: string; origin?: string; limit?: number }) =>
    get<TaskGrant[]>('/grants', query),
  audit: (query: { decision?: string; device_id?: number | null; conversation_id?: string; task_id?: string; limit: number; offset: number }) =>
    get<AuditLog[]>('/audit', query),

  // 聊天记录：列表只有元数据；取正文会在服务端留痕
  chats: (query: { days: number; device_id?: number | null; scene?: string; keyword?: string; limit: number; offset: number }) =>
    get<ChatConversation[]>('/chats', query),
  readChat: (conversationId: string) => get<ChatRecord[]>(`/chats/${encodeURIComponent(conversationId)}`),
  chatAccess: (limit = 200) => get<ChatAccess[]>('/chat-access', { limit }),
  exportAudit: (query: { decision?: string; device_id?: number | null; task_id?: string; since?: string; until?: string }) =>
    download('/audit/export', query, 'audit.csv'),

  // 运维代理与下发任务
  agents: () => get<MachineAgent[]>('/agents'),
  agent: (id: number) => get<MachineAgentDetail>(`/agents/${id}`),
  agentRuns: (id: number, limit = 20) => get<AgentRun[]>(`/agents/${id}/runs`, { limit }),
  setAgentDisabled: (id: number, disabled: boolean) => patch<MachineAgent>(`/agents/${id}`, { disabled }),
  jobs: (query: { limit: number; offset: number }) => get<AgentJob[]>('/jobs', query),
  job: (id: number) => get<AgentJobDetail>(`/jobs/${id}`),
  createJob: (body: { kind: AgentTaskKind; params?: Record<string, unknown>; agent_ids: number[] }) =>
    post<AgentJob>('/jobs', body),
  cancelJob: (id: number) => post<AgentJob>(`/jobs/${id}/cancel`),
  packages: () => get<SoftwarePackage[]>('/packages'),
  uploadPackage: (file: File, body: { name: string; version: string; silent_args: string }) => {
    const form = new FormData()
    form.append('file', file)
    form.append('name', body.name)
    form.append('version', body.version)
    form.append('silent_args', body.silent_args)
    return request<SoftwarePackage>('/packages', { method: 'POST', body: form })
  },
  deletePackage: (id: number) => del(`/packages/${id}`),

  // 下发给员工端 AI agent 的远程指令
  instructions: (query: { limit: number; offset: number }) =>
    get<RemoteInstruction[]>('/instructions', query),
  instruction: (id: number) => get<RemoteInstructionDetail>(`/instructions/${id}`),
  createInstruction: (body: { prompt: string; title?: string; device_ids: number[] }) =>
    post<RemoteInstruction>('/instructions', body),
  cancelInstruction: (id: number) => post<RemoteInstruction>(`/instructions/${id}/cancel`),
  instructionTemplates: () => get<InstructionTemplate[]>('/instruction-templates'),
  createInstructionTemplate: (body: { name: string; prompt: string }) =>
    post<InstructionTemplate>('/instruction-templates', body),
  deleteInstructionTemplate: (id: number) => del(`/instruction-templates/${id}`),

  // 安全中心（IT 配置，下发到员工端）
  // 命令策略（禁止规则、网络白名单、电脑操作允许的程序等），整份读写
  policy: () => get<Record<string, unknown>>('/policy'),
  savePolicy: (policy: Record<string, unknown>) => put<Record<string, unknown>>('/policy', policy),
  securityCatalog: () => get<SecurityCatalogItem[]>('/security/catalog'),
  security: () => get<SecurityDefaults>('/security'),
  setSecurity: (values: Record<string, boolean | number>, locks: Record<string, boolean>) =>
    put<SecurityDefaults>('/security', { values, locks }),

  // 员工端「意见反馈」
  feedback: (query: { status?: FeedbackStatus | ''; q?: string; limit: number; offset: number }) =>
    get<FeedbackPage>('/feedback', query),
  /** 截图要带登录令牌才能取，取回来转成 blob 地址给 <img> 用 */
  feedbackImage: async (id: number, name: string) =>
    URL.createObjectURL(await (await request<Response>(`/feedback/${id}/images/${encodeURIComponent(name)}`, { raw: true })).blob()),
  feedbackLogs: (id: number) => download(`/feedback/${id}/logs`, undefined, `feedback-${id}.zip`),
  // 部门与隔离：部门清单、部门 / 单台电脑的安全设置、技能 / 专家 / 连接器的使用范围
  departments: () => get<Department[]>('/departments'),
  // 首页场景卡片（docs/home-scenes.md）
  homeSceneSettings: () => get<HomeSceneSettings>('/home-scenes/settings'),
  setHomeSceneSettings: (body: Partial<HomeSceneSettings>) => put<HomeSceneSettings>('/home-scenes/settings', body),
  homeSceneMeta: () => get<HomeSceneMeta>('/home-scenes/meta'),
  homeScenes: () => get<HomeScene[]>('/home-scenes'),
  createHomeScene: (body: HomeSceneIn) => post<HomeScene>('/home-scenes', body),
  updateHomeScene: (id: string, body: HomeSceneIn) => put<HomeScene>(`/home-scenes/${encodeURIComponent(id)}`, body),
  deleteHomeScene: (id: string) => del<void>(`/home-scenes/${encodeURIComponent(id)}`),
  importHomeScenes: (ids: string[] = []) => post<HomeScene[]>('/home-scenes/import', { ids }),
  // 消息通知（docs/notices.md）
  notices: () => get<Notice[]>('/notices'),
  createNotice: (body: NoticeIn) => post<Notice>('/notices', body),
  updateNotice: (id: string, body: NoticeIn) => put<Notice>(`/notices/${encodeURIComponent(id)}`, body),
  publishNotice: (id: string) => post<Notice>(`/notices/${encodeURIComponent(id)}/publish`),
  withdrawNotice: (id: string) => post<Notice>(`/notices/${encodeURIComponent(id)}/withdraw`),
  deleteNotice: (id: string) => del<void>(`/notices/${encodeURIComponent(id)}`),
  noticeReads: (id: string) => get<NoticeReader[]>(`/notices/${encodeURIComponent(id)}/reads`),
  uploadNoticeMedia: (file: File, onProgress?: (p: number) => void) => {
    const form = new FormData()
    form.append('file', file)
    return upload<NoticeMedia>('/notices/media', form, onProgress)
  },
  teams: () => get<Team[]>('/teams'),
  createTeam: (body: TeamIn) => post<Team>('/teams', body),
  updateTeam: (id: string, body: TeamIn) => put<Team>(`/teams/${encodeURIComponent(id)}`, body),
  dissolveTeam: (id: string) => post<Team>(`/teams/${encodeURIComponent(id)}/dissolve`),
  restoreTeam: (id: string) => post<Team>(`/teams/${encodeURIComponent(id)}/restore`),
  teamTemplates: () => get<TeamTemplate[]>('/teams/templates'),
  teamStats: (days = 30) => get<TeamStat[]>(`/teams/stats?days=${days}`),
  teamRuns: (id: string) => get<TeamRunRow[]>(`/teams/${encodeURIComponent(id)}/runs`),
  teamNotes: (id: string) => get<TeamNote[]>(`/teams/${encodeURIComponent(id)}/notes`),
  addTeamNote: (id: string, body: { text: string; kind: TeamNote['kind'] }) => post<TeamNote>(`/teams/${encodeURIComponent(id)}/notes`, body),
  deleteTeamNote: (id: string, noteId: string) => del<void>(`/teams/${encodeURIComponent(id)}/notes/${encodeURIComponent(noteId)}`),
  createDepartment: (body: { name: string; note?: string }) => post<Department>('/departments', body),
  updateDepartment: (id: number, body: Partial<{ name: string; note: string; sort_order: number }>) =>
    patch<Department>(`/departments/${id}`, body),
  deleteDepartment: (id: number) => del(`/departments/${id}`),
  departmentPolicy: (id: number) => get<LayerPolicy>(`/departments/${id}/policy`),
  setDepartmentPolicy: (id: number, body: { overrides: Record<string, boolean | number>; locks: Record<string, boolean>; note?: string }) =>
    put<LayerPolicy>(`/departments/${id}/policy`, body),
  clearDepartmentPolicy: (id: number) => del(`/departments/${id}/policy`),
  devicePolicy: (id: number) => get<LayerPolicy>(`/devices/${id}/policy`),
  setDevicePolicy: (id: number, body: { overrides: Record<string, boolean | number>; locks: Record<string, boolean>; note?: string }) =>
    put<LayerPolicy>(`/devices/${id}/policy`, body),
  clearDevicePolicy: (id: number) => del(`/devices/${id}/policy`),
  deviceAccess: (id: number) => get<DeviceAccess>(`/devices/${id}/access`),
  // 跨电脑同步（docs/roaming.md）：一台电脑和哪些电脑算同一个人、手动关联 / 解除 / 恢复自动认人
  roamingPerson: (id: number) => get<RoamingPerson>(`/roaming/devices/${id}`),
  roamingLink: (id: number, otherId: number) => post<RoamingPerson>(`/roaming/devices/${id}/link`, { other_id: otherId }),
  roamingUnlink: (id: number) => post<RoamingPerson>(`/roaming/devices/${id}/unlink`, {}),
  roamingAuto: (id: number) => post<RoamingPerson>(`/roaming/devices/${id}/auto`, {}),
  scopes: () => get<Record<ScopeKind, Record<string, ItemScope>>>('/scopes'),
  setScope: (kind: ScopeKind, id: string, body: ItemScope) =>
    put<ItemScope>(`/scopes/${kind}/${encodeURIComponent(id)}`, body),
  updateFeedback: (id: number, body: { status?: FeedbackStatus; note?: string }) => patch<FeedbackItem>(`/feedback/${id}`, body),
  deleteFeedback: (id: number) => del(`/feedback/${id}`),
}
