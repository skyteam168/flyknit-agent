from datetime import datetime
from typing import Annotated, Literal

from pydantic import AfterValidator, BeforeValidator, BaseModel, ConfigDict, Field, HttpUrl

Scene = Literal["chat", "agent", "code", "translate", "title", "vision", "asr"]
# asr 是语音转文字，和对话模型不通用，所以它没有回退场景
# embedding：把文字转成向量，员工端用来按意思检索记忆；没配置时员工端只按字面匹配
# code：开了「开发者工具」的办事任务（读代码、改代码、跑 git）；没单独配置时回退到 agent
SCENES: tuple[str, ...] = ("chat", "agent", "code", "translate", "title", "vision", "asr", "embedding", "background", "image", "image_edit", "tts", "asr_realtime", "asr_file", "guard")

# 「深度思考」开关的写法（客户端统一发 enable_thinking: bool，网关按模型配置换成上游认的参数）：
#   enable_thinking       原样转发（通义千问 / 百炼等）
#   thinking              换成 thinking: {"type": "enabled" | "disabled"}（DeepSeek、智谱 GLM、火山方舟等）
#   chat_template_kwargs  换成 chat_template_kwargs: {"enable_thinking": bool}（vLLM / SGLang 自建）
#   none                  去掉（模型没有思考开关，或上游不认这个参数）
ThinkingParam = Literal["enable_thinking", "thinking", "chat_template_kwargs", "none"]
# 思考内容回传：auto 照客户端发来的转发（只有模型返回过思考内容时客户端才会带）；strip 转发前去掉
ReasoningEcho = Literal["auto", "strip"]
PromptCache = Literal["auto", "mark"]


def Clip(n: int):  # noqa: N802  当类型用
    """员工端上报的字符串：超过数据库列宽就截断，不拒收。
    PostgreSQL 对超长值直接报错（SQLite 不管），拒收的话老版本员工端会一直重试同一批。"""
    return Annotated[str, AfterValidator(lambda v: v[:n])]


def ClipOrEmpty(n: int):  # noqa: N802  当类型用
    """同 Clip，另外把 null 当空字符串（员工端有的版本对「没有」传 null，不能因此整批拒收）。"""
    return Annotated[str, BeforeValidator(lambda v: "" if v is None else v), AfterValidator(lambda v: v[:n])]


# ---------- 模型提供方 ----------
class ProviderIn(BaseModel):
    name: str = Field(min_length=1, max_length=100)
    base_url: HttpUrl
    api_key: str = ""
    enabled: bool = True


class ProviderPatch(BaseModel):
    name: str | None = None
    base_url: HttpUrl | None = None
    api_key: str | None = None  # 传空字符串表示清空，不传表示不修改
    enabled: bool | None = None


class ProviderOut(BaseModel):
    id: int
    name: str
    base_url: str
    api_key_masked: str
    enabled: bool
    created_at: datetime


# ---------- 模型 ----------
class ModelIn(BaseModel):
    provider_id: int
    name: str = Field(min_length=1, max_length=100)
    model: str = Field(min_length=1, max_length=200)
    supports_tools: bool = True
    supports_vision: bool = False
    context_length: int = 131072
    extra_body: dict = Field(default_factory=dict)
    enabled: bool = True
    thinking_param: ThinkingParam = "enable_thinking"
    reasoning_echo: ReasoningEcho = "auto"
    prompt_cache: PromptCache = "auto"


class ModelPatch(BaseModel):
    name: str | None = None
    model: str | None = None
    supports_tools: bool | None = None
    supports_vision: bool | None = None
    context_length: int | None = None
    extra_body: dict | None = None
    enabled: bool | None = None
    thinking_param: ThinkingParam | None = None
    reasoning_echo: ReasoningEcho | None = None
    prompt_cache: PromptCache | None = None


class ModelOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    provider_id: int
    name: str
    model: str
    supports_tools: bool
    supports_vision: bool
    context_length: int
    extra_body: dict
    enabled: bool
    thinking_param: str = "enable_thinking"
    reasoning_echo: str = "auto"
    prompt_cache: str = "auto"


# ---------- 路由 ----------
class RouteIn(BaseModel):
    # model_ 是 pydantic 的保留前缀；这几个字段名是对的，关掉这条检查，
    # 免得每次启动刷三条 UserWarning 把真正要紧的告警挤下去
    model_config = ConfigDict(protected_namespaces=())

    model_id: int | None
    fallback_model_id: int | None = None


class RouteOut(BaseModel):
    model_config = ConfigDict(protected_namespaces=())

    scene: str
    model_id: int | None
    fallback_model_id: int | None


# ---------- 设备 ----------
class DeviceRegisterIn(BaseModel):
    #: 老办法：手填的注册密钥。和 ticket 二选一
    enrollment_key: str = ""
    #: 安装包里带的安装凭证
    ticket: str = ""
    #: domain / local：客户端怎么确认的员工身份（见 EnrollmentTicket）
    login_method: str = Field(default="", max_length=20)
    #: 域名（域账号登录时）
    domain: str = Field(default="", max_length=200)
    #: 同意的协议版本，原样回传 GET /legal 给的 versions
    agreed_legal: str = Field(default="", max_length=200)
    machine_name: str = Field(min_length=1, max_length=200)
    user_name: Clip(200) = ""
    os_version: Clip(200) = ""
    client_version: Clip(50) = ""
    ui_language: Clip(10) = "zh-CN"
    #: 系统标识（HKLM MachineGuid）。同一台电脑上同一个员工重新登录时，沿用原来那条设备记录
    machine_guid: str = Field(default="", max_length=64)


class MachineInfoIn(BaseModel):
    """客户端定期上报的本机信息。全部可选——采不到的字段不该让整次上报失败。"""

    machine_name: Clip(200) = ""
    user_name: Clip(200) = ""
    domain: Clip(200) = ""
    os_version: Clip(200) = ""
    client_version: Clip(50) = ""
    ui_language: Clip(10) = ""
    ip_addresses: list[str] = Field(default_factory=list, max_length=16)
    mac_address: Clip(64) = ""
    machine_guid: Clip(64) = ""
    #: managed / setup / portable；认不出的值存成空（见 client.heartbeat）
    install_kind: Clip(16) = ""
    webview_version: Clip(50) = ""


class DeviceRegisterOut(BaseModel):
    device_id: int
    token: str


class LegalDocOut(BaseModel):
    kind: str
    title: str
    content: str
    version: str
    updated_at: str | None = None
    updated_by: str = ""
    customized: bool = False


class LegalIndexOut(BaseModel):
    #: 当前版本，登录时带回 agreed_legal
    versions: str
    docs: list[LegalDocOut]


class LegalIn(BaseModel):
    content: str = Field(min_length=20, max_length=100_000)


class TicketIn(BaseModel):
    #: 员工电脑访问服务端用的地址，写进安装包
    server_url: str = Field(min_length=8, max_length=500)
    label: str = Field(default="", max_length=200)
    #: exe：安装程序（IT 双击一次，员工端和运维代理一起装好）；zip：解压即用（只有员工端）
    format: Literal["zip", "exe"] = "zip"
    #: windows：上面两种格式；macos-*：Mac 开通包（程序 + 「双击开通」文件的 zip），format 不看
    platform: Literal["windows", "macos-arm64", "macos-x64"] = "windows"


class TicketOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    label: str
    server_url: str
    created_by: str
    created_at: datetime
    revoked: bool
    uses: int
    last_used_at: datetime | None = None


class DeviceOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    machine_name: str
    user_name: str
    os_version: str
    client_version: str
    ui_language: str
    disabled: bool
    created_at: datetime
    last_seen: datetime | None
    domain: str = ""
    ip_addresses: str = ""
    observed_ip: str = ""
    mac_address: str = ""
    machine_guid: str = ""
    install_kind: str = ""
    webview_version: str = ""
    owner: str = ""
    department: str = ""
    note: str = ""
    #: domain / local / key：这台电脑是怎么登录注册的
    login_method: str = ""
    legal_agreed: str = ""
    #: 员工在客户端退出了登录（这条设备记录不会再上线）
    signed_out_at: datetime | None = None
    #: 看门狗心跳：正在跑的任务个数、最后一次心跳；有任务在跑却超过 10 分钟没心跳 = 失联
    running_count: int = 0
    heartbeat_at: datetime | None = None
    stalled: bool = False
    #: 跨电脑同步（docs/roaming.md）：person_key 相同的算同一个人；person_manual = IT 手动关联 / 解除过
    person_key: str = ""
    person_manual: bool = False


class DevicePatch(BaseModel):
    disabled: bool | None = None
    owner: str | None = None
    department: str | None = None
    note: str | None = None


# ---------- SMB ----------
class SmbIn(BaseModel):
    domain: str = ""
    username: str
    password: str | None = None  # 不传表示保持原密码
    share_root: str = ""  # 例如 \\fileserver\software


class SmbOut(BaseModel):
    domain: str
    username: str
    password_set: bool
    share_root: str


# ---------- 看门狗心跳 ----------
class HeartbeatTask(BaseModel):
    model_config = ConfigDict(extra="ignore")
    task_id: Clip(40)
    origin: Clip(20) = "ui"


class HeartbeatIn(BaseModel):
    """员工端有任务在跑时每 2 分钟一次：只带任务编号和来源，不带标题和内容（多余字段丢掉）。"""
    model_config = ConfigDict(extra="ignore")
    running: list[HeartbeatTask] = Field(default_factory=list, max_length=20)


# ---------- 审计 ----------
class AuditItem(BaseModel):
    conversation_id: Clip(64) = ""
    tool_name: Clip(100)
    arguments: str = ""
    risk: Literal["blocked", "confirm", "auto"]
    scene: Clip(20) = ""
    #: session：员工点了「本次对话都允许」；reviewed：AI 审核员（自动审核）放行
    decision: Literal["blocked", "approved", "remembered", "session", "rejected", "auto", "reviewed"]
    status: Clip(20) = ""
    summary: str = ""
    #: 专家执行时的子任务 ID；主助手自己的调用为空
    subtask_id: ClipOrEmpty(40) = ""
    #: main 或 expert:<专家 ID>
    actor: ClipOrEmpty(60) = ""
    #: 依据的任务授权记录（远程 / 定时 / 事件任务）；员工自己发起的为空
    grant_id: ClipOrEmpty(40) = ""
    task_id: ClipOrEmpty(40) = ""
    occurred_at: datetime | None = None


class AuditBatchIn(BaseModel):
    items: list[AuditItem] = Field(max_length=500)


class AuditOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    device_id: int | None
    machine_name: str
    user_name: str
    conversation_id: str
    tool_name: str
    arguments: str
    scene: str = ""
    risk: str
    decision: str
    status: str
    summary: str
    subtask_id: str = ""
    actor: str = ""
    grant_id: str = ""
    task_id: str = ""
    mcp_source: str = ""
    occurred_at: datetime
    created_at: datetime


# ---------- 客户端配置 ----------
class SceneInfo(BaseModel):
    model_config = ConfigDict(protected_namespaces=())

    scene: str
    available: bool
    model_name: str = ""
    supports_tools: bool = False
    supports_vision: bool = False
    context_length: int = 0


class ClientConfigOut(BaseModel):
    server_version: str
    scenes: list[SceneInfo]
    policy: dict
    #: 安全中心每一项的最终值和锁状态（全厂默认叠加这台机器的单独设置）
    security: dict = Field(default_factory=dict)
    #: 配置版本号，客户端用它做长轮询，一变就立刻拉新配置
    revision: int = 0
    #: 管理员在后台填的台账：使用者实名、部门。客户端界面上显示
    owner: str = ""
    department: str = ""
    #: 后台已开启联网搜索且密钥就绪；桌面「对话」可显示联网开关
    web_search_enabled: bool = False
    #: IT 写的工具规则（拦截 / 必须确认 / 提醒 / 结果打码），只带启用的
    tool_rules: list[dict] = Field(default_factory=list)
    #: 钩子的匹配条件（docs/hooks.md）：只有事件、工具、参数匹配、出错怎么办，没有地址和密钥。总开关关着时为空
    hooks: list[dict] = Field(default_factory=list)
    #: 运行环境包（docs/runtime-pack.md）：IT 上传的 Python / Node / Git，员工端自动下载、加进命令的 PATH。关着时 enabled=false
    runtimes: dict = Field(default_factory=dict)


class DevicePolicyIn(BaseModel):
    """给某台机器单独放开或锁死某几项。只传要改的，没传的跟全厂走。"""

    overrides: dict = Field(default_factory=dict)
    locks: dict = Field(default_factory=dict)
    note: str = ""


class SecurityDefaultsIn(BaseModel):
    """全厂默认。"""

    values: dict = Field(default_factory=dict)
    locks: dict = Field(default_factory=dict)


class ClientModelOut(BaseModel):
    id: int
    name: str
    model: str
    provider: str
    supports_tools: bool
    supports_vision: bool


class QuotaIn(BaseModel):
    daily_tokens: int | None = Field(default=None, ge=0)
    contact_name: str | None = None
    contact_email: str | None = None
    contact_phone: str | None = None
    #: 缓存命中的输入按一成计入每日额度
    cached_discount: bool | None = None


class QuotaOut(BaseModel):
    daily_tokens: int = 0
    contact_name: str = ""
    contact_email: str = ""
    contact_phone: str = ""
    cached_discount: bool = False


class SceneUsage(BaseModel):
    scene: str
    prompt: int = 0
    completion: int = 0
    total: int = 0
    requests: int = 0


class DayUsage(BaseModel):
    day: str
    tokens: int = 0


class UsageOut(BaseModel):
    day: str
    today_tokens: int = 0
    daily_limit: int = 0
    remaining: int = 0
    exceeded: bool = False
    #: 今天的额度什么时候清零（明天 0 点，和服务端算「今天」用同一个时区）
    resets_at: datetime | None = None
    by_scene: list[SceneUsage] = []
    by_day: list[DayUsage] = []
    contact_name: str = ""
    contact_email: str = ""
    contact_phone: str = ""
    #: 今天用了多少是不是按「缓存命中按一成」折算过的
    cached_discount: bool = False


class DeviceUsageOut(BaseModel):
    device_id: int | None = None
    machine_name: str = ""
    user_name: str = ""
    owner: str = ""
    department: str = ""
    disabled: bool = False
    tokens: int = 0
    requests: int = 0
    today_tokens: int = 0
    #: 单独设置的每日上限；None 表示跟全局走
    daily_tokens: int | None = None
    #: 实际生效的每日上限，0 表示不限
    daily_limit: int = 0


class DeviceQuotaIn(BaseModel):
    #: None 恢复跟全局走；0 不限制；大于 0 为这台电脑每天的上限
    daily_tokens: int | None = Field(default=None, ge=0, le=1_000_000_000)


class SkillOut(BaseModel):
    name: str
    description: str = ""
    version: str = ""
    author: str = ""
    origin: str = ""
    size: int = 0
    file_count: int = 0
    required: bool = False
    enabled: bool = True
    #: 由哪个插件带来的（空 = 管理员直接导入）
    plugin: str = ""
    #: 分类（空 = 员工端自动归类）
    category: str = ""
    updated_at: datetime

    model_config = ConfigDict(from_attributes=True)


class AdminSkillOut(SkillOut):
    """后台技能库列表：多一项「技能包文件在不在」（数据库搬了、data 目录没拷时会丢，员工端就下载不了）。"""

    file_missing: bool = False


class SkillImportIn(BaseModel):
    """从链接导入：GitHub 仓库/子目录页面链接，或任意技能包 zip 的下载链接；或者从推荐来源（source）导入。"""

    url: str = ""
    required: bool = False
    #: 推荐来源的 id（app/skill_sources.json）。填了就不看 url
    source: str = ""
    #: 只导入这几个（先浏览再勾选）。不填 = 全部导入（老调用方不受影响）
    names: list[str] | None = None
    #: False = 导入后先停用，IT 看过再打开下发
    enabled: bool = True


class SkillSourceBrowseIn(BaseModel):
    source: str


class SkillPatch(BaseModel):
    required: bool | None = None
    enabled: bool | None = None
    category: str | None = Field(default=None, max_length=32)


class SkillFileIn(BaseModel):
    path: str = Field(min_length=1, max_length=200)
    content: str = ""


class SkillSourceIn(BaseModel):
    """后台编写的技能：SKILL.md 和其他文本文件。不能编辑的文件（图片等）保存时原样保留，除非列在 remove 里。"""

    skill_md: str = Field(min_length=1, max_length=256 * 1024)
    files: list[SkillFileIn] = Field(default_factory=list, max_length=50)
    remove: list[str] = Field(default_factory=list)
    required: bool | None = None


class SkillCreateIn(SkillSourceIn):
    name: str = Field(min_length=2, max_length=64)
    #: 后台手写 / AI 生成，记在来源里
    origin: str = Field(default="后台编写", max_length=100)


class SkillSourceFile(BaseModel):
    path: str
    content: str | None = None
    binary: bool = False
    size: int = 0


class SkillSourceOut(BaseModel):
    name: str
    skill_md: str
    files: list[SkillSourceFile] = []


class SkillDraftIn(BaseModel):
    text: str = Field(min_length=2, max_length=4000)
    #: 在已有技能上按描述修改
    name: str | None = None


class SkillDraftOut(BaseModel):
    name: str
    skill_md: str
    files: list[SkillFileIn] = []
    notes: list[str] = []


class SkillImportResult(BaseModel):
    imported: list[str] = []
    skipped: list[str] = []


class SyncResult(BaseModel):
    total: int
    added: list[str]
    skipped: int


# ---------- 管理端账号与聊天记录 ----------
class AdminUserIn(BaseModel):
    username: str = Field(min_length=3, max_length=64)
    password: str = Field(min_length=8, max_length=200)
    display_name: str = ""
    #: 看聊天正文是额外授予的权限，默认不给
    can_read_chats: bool = False
    can_dispatch: bool = False
    #: 超级管理员：能建号改权限、能改安全策略。只有超级管理员能授予
    is_owner: bool = False


class AdminUserOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    username: str
    display_name: str
    can_read_chats: bool
    can_dispatch: bool = False
    is_owner: bool = False
    must_change_password: bool
    disabled: bool
    created_at: datetime
    last_login: datetime | None


class AdminUserPatch(BaseModel):
    display_name: str | None = None
    can_read_chats: bool | None = None
    can_dispatch: bool | None = None
    is_owner: bool | None = None
    disabled: bool | None = None
    #: 重置成新的初始密码，对方下次登录必须再改
    password: str | None = Field(default=None, min_length=8, max_length=200)


class AdminLoginIn(BaseModel):
    username: str
    password: str


class AdminLoginOut(BaseModel):
    token: str
    display_name: str
    can_read_chats: bool
    must_change_password: bool


class ChangePasswordIn(BaseModel):
    old_password: str
    new_password: str = Field(min_length=8, max_length=200)


class ChatConversationOut(BaseModel):
    """会话列表项：只有元数据，没有正文。"""

    model_config = ConfigDict(from_attributes=True)

    conversation_id: str
    device_id: int | None = None
    machine_name: str
    user_name: str
    scene: str
    #: 用户发言次数（任务模式里调工具产生的中间回答不算）
    turns: int
    tokens: int = 0
    model: str = ""
    started_at: datetime
    last_at: datetime


class ChatRecordOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    conversation_id: str
    machine_name: str
    user_name: str
    scene: str
    model: str
    user_content: str
    assistant_content: str
    attachments: int
    prompt_tokens: int
    completion_tokens: int
    created_at: datetime


class ReleaseOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: int
    version: str
    notes: str
    filename: str
    size: int
    sha256: str
    published: bool
    uploaded_by: str
    created_at: datetime
    #: 记录还在、服务器上的 zip 却没了（data 目录被清过、换了部署目录之类）：这个版本发不出去，要重新上传
    file_missing: bool = False
    #: windows / macos-arm64 / macos-x64
    platform: str = "windows"


class ReleasePatch(BaseModel):
    #: 置 True 之后所有电脑会自己发现并装上，所以上传和发布分两步
    published: bool | None = None
    notes: str | None = Field(default=None, max_length=20000)


class ClientUpdateOut(BaseModel):
    """有没有新版本。available=False 时其余字段都不用看。"""

    available: bool
    version: str = ""
    notes: str = ""
    size: int = 0
    #: 客户端下完自己算一遍，对不上就不装
    sha256: str = ""
    #: 这个包是哪个系统的。Mac 版只装和自己一样的（老服务端不回这个字段，Mac 版就当没有更新）
    platform: str = "windows"


# ---------- MCP 连接器 ----------
class McpField(BaseModel):
    """员工连接时要填的一项，例如 API Key。key 对应配置里的 ${KEY}。"""

    key: str = Field(min_length=1, max_length=41)
    label: str = ""
    secret: bool = True
    required: bool = True
    placeholder: str = ""
    help: str = ""


class McpVendorIn(BaseModel):
    id: str = Field(min_length=2, max_length=40)
    name: str = Field(min_length=1, max_length=100)
    description: str = Field(default="", max_length=300)
    detail: str = ""
    icon: str = ""
    publisher: str = Field(default="", max_length=100)
    category: str = Field(default="", max_length=50)
    homepage: str = Field(default="", max_length=500)
    transport: Literal["http", "sse", "stdio"] = "http"
    url: str = Field(default="", max_length=1000)
    command: str = Field(default="", max_length=500)
    args: list[str] = []
    env: dict[str, str] = {}
    headers: dict[str, str] = {}
    auth: Literal["none", "fields", "oauth"] = "none"
    fields: list[McpField] = []
    #: 管理员统一填的值。更新时不传 = 不改；某一项传空字符串 = 清掉这一项
    preset: dict[str, str] | None = None
    oauth: dict[str, str] = {}
    examples: list[str] = []
    timeout_ms: int = Field(default=60000, ge=5000, le=600000)
    skip_tls_verify: bool = False
    #: 管理员标成只读的工具（对方工具原名）。不传 = 不改（老后台保存时不会把标注清掉）
    readonly_tools: list[str] | None = None
    #: 不传 = 不改（老后台保存表单时不带这个字段）
    task_approval: bool | None = None
    sort_order: int = 0
    enabled: bool = True


class McpVendorPatch(BaseModel):
    enabled: bool | None = None
    sort_order: int | None = None
    readonly_tools: list[str] | None = None
    task_approval: bool | None = None


class McpVendorOut(BaseModel):
    """后台看到的：预填的值只露掩码。"""

    id: str
    plugin: str = ""
    #: global / plugin；老服务端没有这些字段，员工端按默认值处理
    source_type: str = "global"
    source_plugin_version: str = ""
    source_manifest: str = ""
    source_mcp_config: str = ""
    source_server_name: str = ""
    name: str
    description: str = ""
    detail: str = ""
    icon: str = ""
    publisher: str = ""
    category: str = ""
    homepage: str = ""
    transport: str = "http"
    url: str = ""
    command: str = ""
    args: list[str] = []
    env: dict[str, str] = {}
    headers: dict[str, str] = {}
    auth: str = "none"
    fields: list[McpField] = []
    preset_masked: dict[str, str] = {}
    oauth: dict[str, str] = {}
    examples: list[str] = []
    timeout_ms: int = 60000
    skip_tls_verify: bool = False
    readonly_tools: list[str] = []
    task_approval: bool = False
    sort_order: int = 0
    enabled: bool = True
    updated_at: datetime


class McpClientVendorOut(BaseModel):
    """员工端看到的：预填的值是明文——员工电脑要拿它去连接，本来就得知道。"""

    id: str
    plugin: str = ""
    #: global / plugin；老服务端没有这些字段，员工端按默认值处理
    source_type: str = "global"
    source_plugin_version: str = ""
    source_manifest: str = ""
    source_mcp_config: str = ""
    source_server_name: str = ""
    name: str
    description: str = ""
    detail: str = ""
    icon: str = ""
    publisher: str = ""
    category: str = ""
    homepage: str = ""
    transport: str = "http"
    url: str = ""
    command: str = ""
    args: list[str] = []
    env: dict[str, str] = {}
    headers: dict[str, str] = {}
    auth: str = "none"
    fields: list[McpField] = []
    preset: dict[str, str] = {}
    #: 员工还得自己填的项；为空表示点「连接」就能连
    needs_input: list[str] = []
    oauth: dict[str, str] = {}
    examples: list[str] = []
    timeout_ms: int = 60000
    skip_tls_verify: bool = False
    #: 管理员标成只读的工具；老员工端不认这个字段，照旧每次确认
    readonly_tools: list[str] = []
    task_approval: bool = False
    updated_at: datetime


class UserConnectorIn(BaseModel):
    """员工自己添加的连接器（docs/user-connectors.md）：只收在线服务，密钥只能写成 ${KEY} 占位符。"""

    name: str = Field(min_length=1, max_length=100)
    description: str = Field(default="", max_length=300)
    icon: str = Field(default="", max_length=2000)
    category: str = Field(default="", max_length=50)
    homepage: str = Field(default="", max_length=500)
    transport: str = "http"
    url: str = Field(min_length=1, max_length=1000)
    headers: dict[str, str] = {}
    auth: str = "none"
    fields: list[McpField] = []
    source: str = "manual"
    registry_name: str = Field(default="", max_length=200)


class UserConnectorOut(BaseModel):
    id: str
    name: str
    description: str = ""
    icon: str = ""
    category: str = ""
    homepage: str = ""
    transport: str = "http"
    url: str = ""
    headers: dict[str, str] = {}
    auth: str = "none"
    fields: list[McpField] = []
    source: str = "manual"
    registry_name: str = ""
    created_at: datetime
    updated_at: datetime


class UserConnectorListOut(BaseModel):
    #: IT 给这台电脑打开了没有：没打开时 items 为空，界面不显示「添加连接器」
    enabled: bool
    max: int
    items: list[UserConnectorOut] = []


class UserConnectorAdminOut(UserConnectorOut):
    device_id: int
    machine_name: str = ""
    user_name: str = ""
    department: str = ""


class UserConnectorAdoptIn(BaseModel):
    #: 收进公司目录后的标识（工具名前缀）；不填用去掉 my- 和随机尾巴的名字
    id: str = ""


class RegistryItemOut(BaseModel):
    name: str
    title: str
    description: str = ""
    homepage: str = ""
    icon: str = ""
    version: str = ""
    transport: str = "http"
    needs_key: bool = False


class RegistryDraftIn(BaseModel):
    name: str = Field(min_length=3, max_length=200)


class McpImportIn(BaseModel):
    #: 一段配置、一行命令，或者一个链接 / 注册表里的服务名
    text: str = Field(min_length=1, max_length=50000)


class McpDraftOut(BaseModel):
    id: str
    name: str
    transport: str
    url: str = ""
    command: str = ""
    args: list[str] = []
    env: dict[str, str] = {}
    headers: dict[str, str] = {}
    auth: str = "none"
    fields: list[McpField] = []
    #: 从配置里挪出来的密钥，前端回填到「管理员预填」里，保存时一起加密
    preset: dict[str, str] = {}
    exists: bool = False
    #: 从页面或注册表顺带拿到的展示信息，前端回填到表单
    description: str = ""
    homepage: str = ""
    icon: str = ""
    #: config / page / endpoint / registry / server.json
    source: str = ""
    #: 给管理员的提示，例如「对方要求登录，已设为浏览器授权登录」
    notes: list[str] = []


class McpTestIn(BaseModel):
    #: 临时填的值（例如管理员自己的 API Key），只用于这次测试，不保存
    values: dict[str, str] = {}


class McpTestOut(BaseModel):
    ok: bool
    server_name: str = ""
    server_version: str = ""
    tools: list[dict] = []
    error: str = ""


# ---------- 专家 ----------
EXPERT_ID_PATTERN = r"^[a-z][a-z0-9_-]{1,39}$"


class ExpertFields(BaseModel):
    """专家的可编辑内容（草稿和发布的快照都是这一套）。"""

    # model_id 是「这个专家用哪个模型」，和 pydantic 自己的 model_ 前缀无关；不关掉的话启动时每个子类报一条警告
    model_config = ConfigDict(protected_namespaces=())

    name: str = Field(min_length=1, max_length=100)
    avatar: str = Field(default="", max_length=400_000)
    tagline: str = Field(default="", max_length=200)
    category: str = Field(default="", max_length=50)
    tags: list[str] = []
    author: str = Field(default="", max_length=100)
    description: str = Field(default="", max_length=4000)
    instructions: str = Field(default="", max_length=20000)
    knowledge: str = Field(default="", max_length=20000)
    examples: list[str] = []
    preferred_skills: list[str] = []
    mcp_servers: list[str] = []
    disallowed_tools: list[str] = []
    read_only: bool = False
    model_id: int | None = None
    allow_direct: bool = True
    allow_delegate: bool = True
    #: 通用辅助：总在主助手的候选专家里（不看和问题相不相关）
    helper: bool = False
    sort_order: int = 0


class ExpertIn(ExpertFields):
    id: str = Field(pattern=EXPERT_ID_PATTERN)


class ExpertOut(ExpertFields):
    id: str
    plugin: str = ""
    status: str
    version: int
    uses: int = 0
    users: int = 0
    #: 草稿和已发布的不一样（改了还没发布）
    dirty: bool = False
    published_at: datetime | None = None
    published_by: str = ""
    updated_by: str = ""
    updated_at: datetime | None = None


class ExpertPublishIn(BaseModel):
    note: str = Field(default="", max_length=300)


class ExpertVersionOut(BaseModel):
    version: int
    note: str = ""
    published_by: str = ""
    published_at: datetime
    snapshot: dict


class ExpertDraftIn(BaseModel):
    """一句话描述想要什么专家，由 AI 起草。"""

    text: str = Field(min_length=2, max_length=2000)


class ExpertDraftOut(ExpertFields):
    id: str = ""
    #: 给管理员的提示，例如「没有找到和 MES 相关的技能」
    notes: list[str] = []


class ExpertOption(BaseModel):
    value: str
    label: str
    detail: str = ""


class ExpertOptionsOut(BaseModel):
    """编辑专家时可选的工具、技能、连接器、模型。"""

    tools: list[ExpertOption]
    skills: list[ExpertOption]
    mcp: list[ExpertOption]
    models: list[ExpertOption]


class ExpertClientOut(ExpertFields):
    """员工端拿到的：已发布的快照，加上使用量。"""

    id: str
    plugin: str = ""
    version: int
    uses: int = 0
    users: int = 0
    published_at: datetime | None = None


# ---------- 专家派遣 ----------
class ExpertDelegationIn(BaseModel):
    enabled: bool


class ExpertDelegationOut(BaseModel):
    enabled: bool


class SubtaskCreateIn(BaseModel):
    run_id: str = Field(min_length=1, max_length=64)
    conversation_id: Clip(64) = ""
    expert_id: str = Field(min_length=1, max_length=40)
    expert_version: int = 0
    #: 任务说明。超长截断，不拒收
    task: Clip(20000) = ""
    #: 服务端会夹到 [1000, 400000]
    token_cap: int = 400_000
    #: 服务端会夹到 [60, 900]
    timeout_seconds: int = 900
    #: 团队派遣（docs/team-mode.md）：带上团队 ID 时看团队模式开关、成员资格，次数按团队人数算
    team_id: Clip(40) = ""


class SubtaskExpertOut(BaseModel):
    id: str
    version: int
    published_version: int
    name: str


class SubtaskCreatedOut(BaseModel):
    id: str
    seq: int
    status: str
    expert: SubtaskExpertOut
    token_cap: int
    deadline_at: datetime


class SubtaskFinishIn(BaseModel):
    status: Literal["completed", "partial", "needs_input", "failed", "cancelled", "timed_out"]
    summary: Clip(2000) = ""
    #: 交卷全文，序列化后超过 64KB 截断并标记
    result: dict | list | str | None = None
    error_code: Clip(40) = ""
    error: Clip(2000) = ""
    tool_calls: int = Field(default=0, ge=0)
    local_tokens: int = Field(default=0, ge=0)


class SubtaskCancelIn(BaseModel):
    reason: Literal["user", "disabled", "parent", "timeout"] = "user"


class SubtaskTokens(BaseModel):
    prompt: int = 0
    completion: int = 0
    estimated_calls: int = 0


class SubtaskStateOut(BaseModel):
    """登记以外的三个接口统一返回这个。"""

    id: str
    status: str
    final: bool
    #: 这次请求之前就已经是终态，请求没有改动它
    already_final: bool = False
    tokens: SubtaskTokens
    error_code: str = ""


class SubtaskAdminOut(BaseModel):
    """后台「派遣记录」的一行。task / summary / error 属于聊天内容，没有查看权限时为空。"""

    id: str
    device_id: int | None
    machine_name: str
    user_name: str
    #: 后台填的使用者实名
    owner: str = ""
    conversation_id: str
    run_id: str
    seq: int
    expert_id: str
    expert_name: str
    expert_version: int
    published_version: int
    task: str
    status: str
    token_cap: int
    prompt_tokens: int
    completion_tokens: int
    estimated_calls: int
    tool_calls: int
    local_tokens: int
    summary: str
    error_code: str
    error: str
    cancel_reason: str
    result_truncated: bool
    created_at: datetime
    finished_at: datetime | None
    deadline_at: datetime
    #: 结束时间 - 开始时间；还在跑的为 None
    duration_ms: int | None


# ---------- 团队（docs/team-mode.md）----------
TEAM_TOOL_KINDS = ("shell", "write", "browser", "mcp", "developer", "desktop")


class TeamMember(BaseModel):
    expert_id: str = Field(min_length=1, max_length=40)
    #: 在这个团队里的职责补充（可选）
    note: ClipOrEmpty(200) = ""


class TeamIn(BaseModel):
    """员工建 / 改团队。部门由服务端按这台电脑登记的部门填，不收客户端传的。"""

    # model_id 是团队用的模型，和 pydantic 自己的 model_ 前缀无关；不关掉的话启动时每个类报一条警告
    model_config = ConfigDict(protected_namespaces=())

    name: str = Field(min_length=1, max_length=30)
    description: ClipOrEmpty(300) = ""
    icon: ClipOrEmpty(20) = "team"
    leader_note: ClipOrEmpty(1000) = ""
    members: list[TeamMember] = Field(min_length=2, max_length=8)
    model_id: int | None = None
    disabled_tools: list[Literal["shell", "write", "browser", "mcp", "developer", "desktop"]] = []
    read_only: bool = False
    #: 当队长的专家（空 = 主助手）；不能同时是成员
    leader_expert_id: ClipOrEmpty(40) = ""
    #: 示例任务，最多 5 条
    examples: list[ClipOrEmpty(200)] = Field(default=[], max_length=5)
    #: department = 本部门共享；personal = 只我自己
    share: Literal["department", "personal"] = "department"
    #: 改的时候带上读到的 updated_at，防止两个人同时改互相覆盖；新建不用
    updated_at: datetime | None = None


class TeamAdminIn(BaseModel):
    """IT 建 / 改团队：多一项使用范围。"""

    # model_id 是团队用的模型，和 pydantic 自己的 model_ 前缀无关；不关掉的话启动时每个类报一条警告
    model_config = ConfigDict(protected_namespaces=())

    name: str = Field(min_length=1, max_length=30)
    description: ClipOrEmpty(300) = ""
    icon: ClipOrEmpty(20) = "team"
    leader_note: ClipOrEmpty(1000) = ""
    members: list[TeamMember] = Field(min_length=2, max_length=8)
    model_id: int | None = None
    disabled_tools: list[Literal["shell", "write", "browser", "mcp", "developer", "desktop"]] = []
    read_only: bool = False
    leader_expert_id: ClipOrEmpty(40) = ""
    examples: list[ClipOrEmpty(200)] = Field(default=[], max_length=5)
    scope_departments: list[str] = []
    scope_devices: list[int] = []


class TeamMemberOut(BaseModel):
    expert_id: str
    note: str = ""
    #: 这台电脑现在能不能用这位专家（下线、不在范围内 = false，开工时跳过）
    available: bool = True


class TeamOut(BaseModel):
    # model_id 是团队用的模型，和 pydantic 自己的 model_ 前缀无关；不关掉的话启动时每个类报一条警告
    model_config = ConfigDict(protected_namespaces=())

    id: str
    name: str
    description: str = ""
    icon: str = "team"
    leader_note: str = ""
    members: list[TeamMemberOut] = []
    model_id: int | None = None
    disabled_tools: list[str] = []
    read_only: bool = False
    #: it / department / personal
    source: str
    owner_name: str = ""
    department: str = ""
    #: 这台电脑能不能改、解散（员工端：只有建的人）
    editable: bool = False
    runs: int = 0
    leader_expert_id: str = ""
    #: 队长专家这台电脑现在能不能用（不能用时由主助手当队长）
    leader_available: bool = False
    examples: list[str] = []
    created_at: datetime
    updated_at: datetime


class TeamRunIn(BaseModel):
    """员工端上报一次团队任务的结果数字（不含任何正文）。"""

    run_id: str = Field(min_length=1, max_length=40)
    planned: int = Field(default=0, ge=0, le=50)
    completed: int = Field(default=0, ge=0, le=50)
    failed: int = Field(default=0, ge=0, le=50)
    stopped: int = Field(default=0, ge=0, le=50)
    reassigned: bool = False
    tokens: int = Field(default=0, ge=0, le=1_000_000_000)
    duration_seconds: int = Field(default=0, ge=0, le=7 * 86400)
    status: Literal["finished", "stopped", "failed", "interrupted"] = "finished"


class TeamRatingIn(BaseModel):
    #: 1 = 👍，-1 = 👎，0 = 撤回评价
    rating: Literal[-1, 0, 1]
    feedback: ClipOrEmpty(200) = ""


class TeamNoteIn(BaseModel):
    text: str = Field(min_length=2, max_length=300)
    kind: Literal["method", "source", "pitfall", "other"] = "method"
    #: leader = 队长用 team_note 记的；employee = 员工自己加的
    source: Literal["leader", "employee"] = "employee"


class TeamNoteOut(BaseModel):
    id: str
    team_id: str
    text: str
    kind: str
    source: str
    author: str = ""
    created_at: datetime
    #: 这台电脑能不能删（写的人、团队创建人；管理端总是能）
    deletable: bool = False


class TeamStatOut(BaseModel):
    """一个团队在统计区间里的表现（后台统计页）。"""

    team_id: str
    name: str
    source: str
    department: str = ""
    dissolved: bool = False
    #: 上报过结果的团队任务数
    runs: int = 0
    planned: int = 0
    completed: int = 0
    #: 交卷成员 / 计划成员
    completion_rate: float = 0
    #: 补派过的任务占比
    reassign_rate: float = 0
    avg_tokens: int = 0
    avg_seconds: int = 0
    up: int = 0
    down: int = 0
    notes: int = 0


class TeamRunAdminOut(BaseModel):
    run_id: str
    device_id: int
    device_name: str = ""
    department: str = ""
    planned: int
    completed: int
    failed: int
    stopped: int
    reassigned: bool
    tokens: int
    duration_seconds: int
    status: str
    rating: int
    feedback: str = ""
    created_at: datetime


class TeamTemplateRole(BaseModel):
    #: 这个位置要什么样的专家（IT 照着挑）
    role: str
    note: str = ""


class TeamTemplateOut(BaseModel):
    key: str
    name: str
    description: str
    icon: str
    leader_note: str
    roles: list[TeamTemplateRole]
    examples: list[str]
    disabled_tools: list[str] = []
    read_only: bool = False


class TeamAdminOut(TeamOut):
    scope_departments: list[str] = []
    scope_devices: list[int] = []
    owner_device_id: int | None = None
    dissolved_at: datetime | None = None
    dissolved_by: str = ""


# ---------- 消息通知（docs/notices.md）----------


class NoticeIn(BaseModel):
    kind: Literal["upgrade", "feature", "maintenance", "security", "policy", "event", "tip", "general"] = "general"
    title: str = Field(min_length=1, max_length=120)
    summary: str = Field(default="", max_length=300)
    body_html: str = Field(default="", max_length=200_000)
    important: bool = False
    action_label: str = Field(default="", max_length=30)
    action_url: str = Field(default="", max_length=500)
    scope_departments: list[str] = Field(default_factory=list, max_length=200)
    scope_devices: list[int] = Field(default_factory=list, max_length=2000)
    publish_at: datetime | None = None
    expire_at: datetime | None = None


class NoticeAdminOut(BaseModel):
    id: str
    kind: str
    title: str
    summary: str
    body_html: str
    important: bool
    action_label: str
    action_url: str
    scope_departments: list[str]
    scope_devices: list[int]
    status: str
    publish_at: datetime | None
    expire_at: datetime | None
    published_at: datetime | None
    author: str
    created_at: datetime
    updated_at: datetime
    #: 已读电脑数 / 范围内的电脑数（只算没停用的）
    reads: int = 0
    audience: int = 0
    #: 已发布但还没到发布时间 / 已过期
    scheduled: bool = False
    expired: bool = False


class NoticeReaderOut(BaseModel):
    device_id: int
    machine_name: str
    user_name: str
    department: str
    read_at: datetime


class NoticeOut(BaseModel):
    """员工端列表项。body_html 只在详情里给。"""

    id: str
    kind: str
    title: str
    summary: str
    important: bool
    action_label: str
    action_url: str
    published_at: datetime | None
    expire_at: datetime | None
    read: bool
    body_html: str = ""
    #: kind=share 时：哪条分享、谁分享的、是不是「更新了」（员工端按界面语言拼标题，点了打开分享）
    share: dict | None = None


class NoticeListOut(BaseModel):
    items: list[NoticeOut]
    unread: int


class NoticeMediaOut(BaseModel):
    id: str
    mime: str
    size: int
    #: 正文里引用的地址（保存时用这个）
    src: str
    #: 后台编辑器里直接能显示的临时地址
    preview: str
