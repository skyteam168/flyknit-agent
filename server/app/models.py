import json
from datetime import datetime, timedelta, timezone

from sqlalchemy import JSON, Boolean, DateTime, ForeignKey, Index, Integer, String, Text, UniqueConstraint, false, text
from sqlalchemy.orm import Mapped, mapped_column, relationship

from .db import Base


def utcnow() -> datetime:
    return datetime.now(timezone.utc)


class Provider(Base):
    """模型提供方：内部推理服务、阿里云百炼等，统一按 OpenAI 兼容接口访问。"""

    __tablename__ = "providers"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    base_url: Mapped[str] = mapped_column(String(500))
    api_key_enc: Mapped[str] = mapped_column(Text, default="")
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)

    models: Mapped[list["ModelConfig"]] = relationship(back_populates="provider", cascade="all, delete-orphan")


class ModelConfig(Base):
    __tablename__ = "models"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    provider_id: Mapped[int] = mapped_column(ForeignKey("providers.id", ondelete="CASCADE"))
    name: Mapped[str] = mapped_column(String(100))  # 展示名
    model: Mapped[str] = mapped_column(String(200))  # 上游模型名
    supports_tools: Mapped[bool] = mapped_column(Boolean, default=True)
    supports_vision: Mapped[bool] = mapped_column(Boolean, default=False)
    context_length: Mapped[int] = mapped_column(Integer, default=131072)
    extra_body: Mapped[dict] = mapped_column(JSON, default=dict)  # 透传给上游的额外参数
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    # 「深度思考」开关怎么告诉这个模型（客户端统一发 enable_thinking，网关按这里换成各家的写法），见 model_router.THINKING_PARAMS
    thinking_param: Mapped[str] = mapped_column(String(32), default="enable_thinking")
    # 思考内容回传：auto 照客户端发来的转发；strip 转发前去掉 messages 里的 reasoning_content（上游不认这个字段时用）
    reasoning_echo: Mapped[str] = mapped_column(String(16), default="auto")
    # 提示词缓存：auto 不动（DeepSeek 这类自动缓存）；mark 给系统提示和最后一条消息加 cache_control 标记
    # （千问部分模型、Claude 这类要手动标记才缓存），见 model_router.mark_prompt_cache
    prompt_cache: Mapped[str] = mapped_column(String(16), default="auto")

    provider: Mapped[Provider] = relationship(back_populates="models", lazy="joined")


class RouteRule(Base):
    """场景 → 模型 的映射。scene: chat / agent / translate / title / vision"""

    __tablename__ = "routes"

    scene: Mapped[str] = mapped_column(String(32), primary_key=True)
    model_id: Mapped[int | None] = mapped_column(ForeignKey("models.id", ondelete="SET NULL"), nullable=True)
    fallback_model_id: Mapped[int | None] = mapped_column(
        ForeignKey("models.id", ondelete="SET NULL"), nullable=True
    )


class Device(Base):
    __tablename__ = "devices"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    machine_name: Mapped[str] = mapped_column(String(200))
    user_name: Mapped[str] = mapped_column(String(200), default="")
    os_version: Mapped[str] = mapped_column(String(200), default="")
    client_version: Mapped[str] = mapped_column(String(50), default="")
    ui_language: Mapped[str] = mapped_column(String(10), default="zh-CN")
    disabled: Mapped[bool] = mapped_column(Boolean, default=False)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    last_seen: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 看门狗心跳（docs/c3-watchdog.md 第 4 节）：员工端有任务在跑时每 2 分钟报一次。
    #: 只存任务编号和来源的 JSON（最多 20 条），不存标题和内容；没任务时报一次空的。
    running_tasks: Mapped[str] = mapped_column(Text, default="[]", server_default=text("'[]'"))
    heartbeat_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)

    #: 有任务在跑、却这么久没心跳，就算失联（心跳每 2 分钟一次，留足余量）
    HEARTBEAT_STALE_AFTER = timedelta(minutes=10)

    @property
    def running_count(self) -> int:
        try:
            items = json.loads(self.running_tasks or "[]")
        except ValueError:
            return 0
        return len(items) if isinstance(items, list) else 0

    @property
    def stalled(self) -> bool:
        """上次心跳时有任务在跑，之后超过 10 分钟没动静：电脑关机、断网或程序崩了。"""
        if self.running_count == 0 or self.heartbeat_at is None:
            return False
        at = self.heartbeat_at if self.heartbeat_at.tzinfo else self.heartbeat_at.replace(tzinfo=timezone.utc)
        return datetime.now(timezone.utc) - at > self.HEARTBEAT_STALE_AFTER

    # 资产台账：客户端定期重报，不是注册时采一次就完
    domain: Mapped[str] = mapped_column(String(200), default="")
    #: 客户端自己枚举的内网地址，逗号分隔（多网卡很常见）
    ip_addresses: Mapped[str] = mapped_column(String(300), default="")
    #: 服务端从连接上看到的地址。客户端伪造不了，跨 NAT 时和上面那列不一样
    observed_ip: Mapped[str] = mapped_column(String(64), default="")
    mac_address: Mapped[str] = mapped_column(String(64), default="")
    #: Windows 的 MachineGuid。员工端和运维代理各自注册，靠它对上是同一台电脑
    machine_guid: Mapped[str] = mapped_column(String(64), default="", index=True)
    #: 员工端怎么装的：managed（安装程序 + 运维代理）/ setup（安装程序，没装代理）/ portable（zip 免安装版）；
    #: 空 = 老版本没报。只用于展示和筛选，不影响任何权限。server_default 让升级时老行、老写法的插入都补成空串
    install_kind: Mapped[str] = mapped_column(String(16), default="", server_default=text("''"))
    #: 这台电脑的 WebView2 运行时版本（界面打不开、窗口拖不动时排查用）
    webview_version: Mapped[str] = mapped_column(String(50), default="", server_default=text("''"))

    # 管理员手工填写的台账信息。客户端心跳不会覆盖这几项（user_name 是 Windows 账号，自动上报）
    #: 使用者实名（和 Windows 账号区分开）
    owner: Mapped[str] = mapped_column(String(200), default="")
    #: 所属部门
    department: Mapped[str] = mapped_column(String(200), default="")
    #: 备注
    note: Mapped[str] = mapped_column(String(500), default="")
    #: 这台电脑每天的 token 上限。None 跟全局配额走；0 不限制；大于 0 用这个数
    #: （事情多的人单独调高，基本不用的调低）
    daily_tokens: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    #: 怎么登录的：domain（域账号，Windows 已验证）/ local（输入了本机账号密码）/ key（老办法：注册密钥）
    login_method: Mapped[str] = mapped_column(String(20), default="")
    #: 用哪张安装凭证注册的（安装包里带的）。凭证被吊销不影响已注册的电脑
    ticket_id: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    #: 登录时同意的用户协议和隐私政策版本（terms@v;privacy@v）。老办法注册的为空
    legal_agreed: Mapped[str] = mapped_column(String(200), default="")
    legal_agreed_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 员工在客户端点了「退出登录」的时间。令牌随之作废，再登录会注册成一条新设备
    signed_out_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True, default=None)
    #: 是谁（跨电脑同步，docs/roaming.md）：person_key 相同的几台电脑算同一个人。
    #: 域账号登录的自动填 domain:<域>\<账号>；本机账号 / Mac / 注册密钥的为空，要 IT 在后台手动关联。
    #: 只用于同步「跟人走」的数据，不影响用量、额度、安全设置（这些照旧按电脑）
    person_key: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"), index=True)
    #: IT 手动关联 / 解除过：以后注册、心跳不再按域账号自动改 person_key
    person_manual: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())


class Setting(Base):
    """键值配置：policy、smb 等。"""

    __tablename__ = "settings"

    key: Mapped[str] = mapped_column(String(100), primary_key=True)
    value: Mapped[dict] = mapped_column(JSON, default=dict)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UsageDaily(Base):
    """Token 用量：每台电脑、每天、每个场景一行。"""

    __tablename__ = "usage_daily"
    __table_args__ = (UniqueConstraint("device_id", "day", "scene", name="uq_usage_device_day_scene"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), nullable=True, index=True)
    day: Mapped[str] = mapped_column(String(10), index=True)  # YYYY-MM-DD（本地时区）
    scene: Mapped[str] = mapped_column(String(20))
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    #: 输入里命中提示词缓存的部分（包含在 prompt_tokens 里）。额度设置打开「缓存命中按一成计」时用它折算。
    #: server_default：升级时没跟着更新的写法（老版本、迁移脚本里的原始 INSERT）不写这一列也能插入
    cached_tokens: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    requests: Mapped[int] = mapped_column(Integer, default=0)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UsageModelDaily(Base):
    """
    Token 用量按模型分：每天、每个模型、每个场景一行。

    usage_daily 按「电脑 + 天 + 场景」记，回答不了「钱花在哪个模型上」；网关每次转发都知道这次实际用的是哪个模型
    （主模型不可用时走的备用模型也算在备用模型头上），顺手在这里也记一笔。
    模型可能被删掉或改名，所以存的是当时的名字，model_id 只作参考、不建外键。
    """

    __tablename__ = "usage_model_daily"
    __table_args__ = (UniqueConstraint("day", "model_name", "scene", name="uq_usage_model_day_scene"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    day: Mapped[str] = mapped_column(String(10), index=True)  # YYYY-MM-DD（本地时区）
    model_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    model_name: Mapped[str] = mapped_column(String(200))
    scene: Mapped[str] = mapped_column(String(20))
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    #: 输入里命中模型服务商提示词缓存的部分（包含在 prompt_tokens 里）。上游不报就是 0
    cached_tokens: Mapped[int] = mapped_column(Integer, default=0)
    requests: Mapped[int] = mapped_column(Integer, default=0)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UsagePurposeDaily(Base):
    """
    Token 用量按用途分：每天、每个用途、每个场景、每个模型一行。

    场景只说明走的哪套模型配置；同样走「办事」场景的，可能是员工的正常任务，也可能是客户端在后台做的
    压缩上下文、复盘、整理记忆、生成标题。客户端在请求里带 flyknit_purpose，这里分开记，后台才看得出
    token 花在哪。不带的（正常对话、旧版客户端）记成 turn。只用于统计，不参与配额。
    """

    __tablename__ = "usage_purpose_daily"
    __table_args__ = (UniqueConstraint("day", "purpose", "scene", "model_name", name="uq_usage_purpose_day"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    day: Mapped[str] = mapped_column(String(10), index=True)  # YYYY-MM-DD（本地时区）
    purpose: Mapped[str] = mapped_column(String(20), default="turn")
    scene: Mapped[str] = mapped_column(String(20), default="chat")
    model_name: Mapped[str] = mapped_column(String(200), default="")
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    cached_tokens: Mapped[int] = mapped_column(Integer, default=0)
    requests: Mapped[int] = mapped_column(Integer, default=0)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UsageConversationDaily(Base):
    """
    Token 用量按对话分：每天、每台电脑、每个对话一行，只有数字、不存内容。

    AI 每走一步都要把整段对话重发一遍，钱往往花在少数几个很长的对话上。按电脑统计看不出来，
    这里按客户端的会话 id 累加，后台「最费 token 的对话」用它找出这些对话：请求次数（步数）、
    平均每次发多少、缓存命中多少。只用于统计，不参与配额。没带会话 id 的调用（压缩、标题等）不记。
    """

    __tablename__ = "usage_conversation_daily"
    __table_args__ = (UniqueConstraint("day", "device_id", "conversation_id", name="uq_usage_conversation_day"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    day: Mapped[str] = mapped_column(String(10), index=True)  # YYYY-MM-DD（本地时区）
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), nullable=True, index=True)
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    cached_tokens: Mapped[int] = mapped_column(Integer, default=0)
    requests: Mapped[int] = mapped_column(Integer, default=0)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class SkillPackage(Base):
    """公司技能库里的一个技能包（zip 存在磁盘上，这里只存元数据）。"""

    __tablename__ = "skill_packages"

    name: Mapped[str] = mapped_column(String(64), primary_key=True)
    description: Mapped[str] = mapped_column(Text, default="")
    version: Mapped[str] = mapped_column(String(50), default="")
    author: Mapped[str] = mapped_column(String(100), default="")
    origin: Mapped[str] = mapped_column(String(500), default="")  # 导入来源（链接或上传的文件名）
    size: Mapped[int] = mapped_column(Integer, default=0)
    file_count: Mapped[int] = mapped_column(Integer, default=0)
    required: Mapped[bool] = mapped_column(Boolean, default=False)  # 所有电脑必装
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 由哪个插件装进来的（plugins.id）。空 = 管理员直接导入。插件卸载时一起删
    plugin: Mapped[str] = mapped_column(String(40), default="")
    #: 使用范围：哪些部门（departments.name）、哪些电脑（devices.id）能用。两个都空 = 全公司（老数据升级上来是 NULL，按空处理）。
    #: 插件带来的条目还要同时在插件的下发范围里。范围在服务端算，见 services/item_scope.py
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 分类（services/skill_market.CATEGORIES 的键，空 = 员工端按名字和说明自动归类）
    category: Mapped[str] = mapped_column(String(32), default="", server_default=text("''"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class SkillSuite(Base):
    """
    技能套件：IT 把几个技能打成一包（「质检员」「跟单员」「设计部」……），员工在技能广场一键全部安装。
    套件只是一份清单，技能本身还在 skill_packages 里，范围照旧按技能自己的算（看不到的技能不会因为在套件里就能装）。
    """

    __tablename__ = "skill_suites"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(100), default="")
    description: Mapped[str] = mapped_column(Text, default="")
    #: 封面配色（services/skill_market.THEMES）和图标（员工端认得的图标名）
    theme: Mapped[str] = mapped_column(String(20), default="indigo")
    icon: Mapped[str] = mapped_column(String(32), default="package")
    skills: Mapped[list] = mapped_column(JSON, default=list)
    sort: Mapped[int] = mapped_column(Integer, default=0)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 只给这些部门看（空 = 全公司）
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class Plugin(Base):
    """
    插件包：一包技能 + 专家 + 连接器 + 快捷指令 + 工具规则（目录结构同 Claude Code plugins）。

    安装时把内容落进各自的表（skill_packages / experts / mcp_vendors 的 plugin 列记来源），
    快捷指令和工具规则存在 manifest 里。下发给员工端时按 departments 过滤：
    不在范围内的电脑看不到这个插件带来的任何东西（服务端过滤，不靠员工端自觉）。
    """

    __tablename__ = "plugins"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(100), default="")
    version: Mapped[str] = mapped_column(String(50), default="")
    description: Mapped[str] = mapped_column(Text, default="")
    author: Mapped[str] = mapped_column(String(100), default="")
    homepage: Mapped[str] = mapped_column(String(500), default="")
    origin: Mapped[str] = mapped_column(String(500), default="")
    #: 解析出来的清单：skills / commands / experts / connectors / rules / warnings
    manifest: Mapped[dict] = mapped_column(JSON, default=dict)
    #: 下发给哪些部门（devices.department）。空 = 全公司
    departments: Mapped[list] = mapped_column(JSON, default=list)
    #: 必装：范围内的电脑自动安装插件里的技能
    required: Mapped[bool] = mapped_column(Boolean, default=False)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    installed_by: Mapped[str] = mapped_column(String(100), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UnattendedJob(Base):
    """
    无人值守任务（docs/unattended-jobs.md）：服务端按时间表把任务派到一台常开的执行机（装了 FlyknitBuddy 的专用电脑），
    做完的结果作为一条「定时报告」发到指定部门 / 电脑的消息中心。员工电脑关机也照常跑。

    - 派发复用通道消息（ChannelMessage，channel=unattended）：执行机领取、没人确认的操作一律拒绝、权限按 permission 封顶；
    - 时间表 schedule：{"kind": daily|weekdays|weekly|monthly|hourly, "time": "HH:MM", "days": [1..7], "day": 1..28, "every": 1..12}；
    - 时区用固定的 UTC 偏移（分钟）：越南、中国都没有夏令时，不需要时区库。
    """

    __tablename__ = "unattended_jobs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    prompt: Mapped[str] = mapped_column(Text, default="")
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    #: 权限上限：readonly / workspace（没人在场，不给 full）
    permission: Mapped[str] = mapped_column(String(20), default="readonly")
    #: 只预演：只读调研、列出会做的修改，不真的改（新建默认开）
    rehearsal: Mapped[bool] = mapped_column(Boolean, default=True)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    schedule: Mapped[dict | None] = mapped_column(JSON, nullable=True, default=dict)
    utc_offset: Mapped[int] = mapped_column(Integer, default=420)
    #: 结果发给谁（消息中心）：部门 ∪ 电脑；两个都空 = 不发，只在后台看（不会变成全公司）
    notify_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    notify_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    next_run_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True, index=True)
    last_run_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    run_count: Mapped[int] = mapped_column(Integer, default=0)
    #: 上一次因为前一次还没做完而跳过的时间（后台提示）
    skipped_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class Hook(Base):
    """
    钩子（docs/hooks.md）：IT 配置的 HTTP 地址，AI 调用工具前（pre_tool）、工具做完（post_tool）、一轮任务结束（stop）时，
    服务端把这件事发给它。pre_tool 的回答只能收紧：allow（照旧）/ ask（必须员工确认，不能记成以后自动）/ deny（拦下）。

    地址和签名密钥只在服务端，员工端只拿到「哪些事件、哪些工具」用来判断要不要问（/client/config 的 hooks）。
    """

    __tablename__ = "hooks"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    #: pre_tool / post_tool / stop 的子集
    events: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 工具名，逗号分开，支持 * 通配（mcp__erp__*）；空或 * 表示所有工具。stop 不看这一项
    tools: Mapped[str] = mapped_column(String(500), default="*")
    #: 参数（JSON 原文）要匹配的正则；空表示不看参数
    match: Mapped[str] = mapped_column(String(500), default="")
    url: Mapped[str] = mapped_column(String(1000), default="")
    #: 签名密钥（加密存储）：请求带 X-Flyknit-Signature: sha256=HMAC(密钥, 请求体)
    secret_enc: Mapped[str] = mapped_column(Text, default="")
    timeout_ms: Mapped[int] = mapped_column(Integer, default=3000)
    #: pre_tool 时钩子没回应 / 出错怎么办：ask（默认，改成要员工确认）/ deny（拦下）/ allow（照旧）
    on_error: Mapped[str] = mapped_column(String(10), default="ask")
    #: 内网自签 HTTPS 时勾上
    skip_tls_verify: Mapped[bool] = mapped_column(Boolean, default=False)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 使用范围：部门 ∪ 电脑；两个都空 = 全公司（services/item_scope.py）
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 由哪个插件装进来的（plugins.id）。空 = 管理员直接建的；插件的钩子还要在插件的下发范围里
    plugin: Mapped[str] = mapped_column(String(40), default="")
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class HookCall(Base):
    """钩子的调用记录（后台「钩子」页看最近的；和审计日志同一保留期）。不存参数原文，只存工具名和结果。"""

    __tablename__ = "hook_calls"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    hook_id: Mapped[int | None] = mapped_column(ForeignKey("hooks.id", ondelete="CASCADE"), nullable=True, index=True)
    event: Mapped[str] = mapped_column(String(20), default="")
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    tool_name: Mapped[str] = mapped_column(String(100), default="")
    #: pre_tool：allow / ask / deny；post_tool、stop：sent
    decision: Mapped[str] = mapped_column(String(10), default="")
    reason: Mapped[str] = mapped_column(String(500), default="")
    #: 出错时的原因（超时、连不上、回答看不懂）；空 = 正常
    error: Mapped[str] = mapped_column(String(300), default="")
    latency_ms: Mapped[int] = mapped_column(Integer, default=0)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class EvalSuite(Base):
    """
    回归评测的题集（docs/evals.md）：一组固定的问题，派到一台执行机上用某位专家（或普通办事助手）回答，
    服务端按每题的检查项（必须包含 / 不能包含 / 正则）和评分标准（模型打分）判分。改了专家、技能、模型、提示词之后跑一遍，
    和上一次比，看哪些题变差了。只预演、只读，不会真的改任何东西。
    """

    __tablename__ = "eval_suites"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    description: Mapped[str] = mapped_column(String(500), default="")
    #: 用哪位专家回答；空 = 普通办事助手
    expert_id: Mapped[str] = mapped_column(String(40), default="")
    #: 在哪台电脑上跑（执行机）
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    #: 权限上限：readonly / workspace（反正只预演，不会真的改）
    permission: Mapped[str] = mapped_column(String(20), default="readonly")
    #: 有评分标准的题，模型打分不低于这个算通过（0-100）
    pass_score: Mapped[int] = mapped_column(Integer, default=60)
    #: [{id, prompt, must_include: [..], must_not_include: [..], regex, rubric}]
    cases: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 从内置题库导入的：题库里的题集编号（app/eval_library），自己建的为空
    library_id: Mapped[str] = mapped_column(String(40), default="")
    #: 定时自动跑（和无人值守任务同一种时间表）；空 = 只手动跑
    schedule: Mapped[dict | None] = mapped_column(JSON, nullable=True, default=dict)
    utc_offset: Mapped[int] = mapped_column(Integer, default=420)
    next_run_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 掉分（有题上次过、这次没过）时发提醒到这些部门 / 电脑的消息中心；两个都空就只在后台看
    notify_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    notify_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 交给服务端执行池跑（docs/server-runner-design.md）；这时 device_id 只用来记用量、按它的安全设置和可见范围
    use_runner: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class EvalRun(Base):
    """题集跑的一次。results 里每题一条；全部出结果后 status=done，算出通过数、平均分、和上一次比变差的题。"""

    __tablename__ = "eval_runs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    suite_id: Mapped[int | None] = mapped_column(ForeignKey("eval_suites.id", ondelete="CASCADE"), nullable=True, index=True)
    #: running / done
    status: Mapped[str] = mapped_column(String(20), default="running")
    #: 这次跑之前改了什么（管理员写的备注，比如「专家改到 v3」）
    note: Mapped[str] = mapped_column(String(300), default="")
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    expert_id: Mapped[str] = mapped_column(String(40), default="")
    total: Mapped[int] = mapped_column(Integer, default=0)
    passed: Mapped[int] = mapped_column(Integer, default=0)
    #: 平均分（0-100），全部出结果后才有
    score: Mapped[int | None] = mapped_column(Integer, nullable=True)
    #: 上一次通过、这一次没通过的题（题目 id）
    regressions: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class EvalResult(Base):
    """一题的结果：AI 的回答、每个检查项、模型打分。"""

    __tablename__ = "eval_results"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    run_id: Mapped[int] = mapped_column(ForeignKey("eval_runs.id", ondelete="CASCADE"), index=True)
    case_id: Mapped[str] = mapped_column(String(40), default="")
    prompt: Mapped[str] = mapped_column(Text, default="")
    message_id: Mapped[int | None] = mapped_column(ForeignKey("channel_messages.id", ondelete="SET NULL"), nullable=True, index=True)
    #: pending（等执行机）/ judging（等模型打分）/ done
    status: Mapped[str] = mapped_column(String(20), default="pending")
    answer: Mapped[str] = mapped_column(Text, default="")
    error: Mapped[str] = mapped_column(String(2000), default="")
    #: [{name, ok, detail}]
    checks: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    judge_score: Mapped[int | None] = mapped_column(Integer, nullable=True)
    judge_reason: Mapped[str] = mapped_column(String(1000), default="")
    score: Mapped[int] = mapped_column(Integer, default=0)
    passed: Mapped[bool] = mapped_column(Boolean, default=False)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class EventTrigger(Base):
    """
    事件触发：外部系统（ERP、MES、共享盘的同步脚本……）带密钥 POST 到 /api/v1/hooks/{id}，
    就在指定的那台电脑上开一个任务（走通道消息那条路，channel=event）。

    推来的内容是数据不是指令：包在 <事件数据> 里交给 AI。需要确认的操作一律不放行（没人在电脑前），
    权限按 permission 封顶（服务端核对授权记录时也查），新建的默认先预演。总开关在设置表 event_triggers，默认关。
    """

    __tablename__ = "event_triggers"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(100), default="")
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    #: 交给 AI 的要求，{payload} 处放推来的数据；没写 {payload} 时数据接在后面
    template: Mapped[str] = mapped_column(Text, default="")
    permission: Mapped[str] = mapped_column(String(20), default="readonly")
    #: 只预演：只读调研、列出会做的修改，不真的执行
    rehearsal: Mapped[bool] = mapped_column(Boolean, default=True)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 推送密钥的 sha256（明文只在创建 / 换密钥时给一次）
    token_hash: Mapped[str] = mapped_column(String(64), default="")
    token_prefix: Mapped[str] = mapped_column(String(12), default="")
    created_by: Mapped[str] = mapped_column(String(100), default="")
    fire_count: Mapped[int] = mapped_column(Integer, default=0)
    last_fired_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class TaskGrant(Base):
    """
    任务授权记录：不是员工坐在电脑前发起的任务（手机、钉钉 / 企业微信、IT 指令、定时任务、事件触发），
    开始前记一份「谁让做、做到哪」：来源、发起人、原话、权限上限、工作区。

    只插入、不修改、不删除（没有改和删的接口）。同一个对话后面再来的远程消息另记一份，
    权限上限不会超过这个对话上一份的（员工端按这个封顶，见 TaskGrant.cs）。
    来自通道和指令中心的，发起人和原话由服务端按自己的记录填，不信员工端报上来的（verified=True）。
    """

    __tablename__ = "task_grants"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True, index=True)
    conversation_id: Mapped[str] = mapped_column(String(64), default="", index=True)
    #: mobile / dingtalk / wecom / instruction / schedule / event
    origin: Mapped[str] = mapped_column(String(20), default="")
    #: 来源里的编号：通道消息 ID、指令执行 ID、定时任务 ID、事件触发器 ID
    reference: Mapped[str] = mapped_column(String(100), default="")
    requested_by: Mapped[str] = mapped_column(String(200), default="")
    instruction: Mapped[str] = mapped_column(Text, default="")
    #: readonly / workspace / full：这次任务最多能做到哪
    permission: Mapped[str] = mapped_column(String(20), default="readonly")
    workspace: Mapped[str] = mapped_column(String(500), default="")
    #: 发起人和原话是服务端按自己的记录核对过的
    verified: Mapped[bool] = mapped_column(Boolean, default=False)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class AuditLog(Base):
    __tablename__ = "audit_logs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    machine_name: Mapped[str] = mapped_column(String(200), default="")
    user_name: Mapped[str] = mapped_column(String(200), default="")
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    tool_name: Mapped[str] = mapped_column(String(100))
    arguments: Mapped[str] = mapped_column(Text, default="")
    scene: Mapped[str] = mapped_column(String(20), default="")  # agent / chat / translate
    risk: Mapped[str] = mapped_column(String(20))  # blocked / confirm / auto
    decision: Mapped[str] = mapped_column(String(20))  # blocked / approved / remembered / rejected / auto / reviewed（AI 审核员放行）
    status: Mapped[str] = mapped_column(String(20), default="")  # ok / error / skipped
    summary: Mapped[str] = mapped_column(Text, default="")
    #: 专家执行时的子任务 ID（subtasks.id）；主助手自己的调用为空
    subtask_id: Mapped[str] = mapped_column(String(40), default="")
    #: 谁调的工具：main（主助手）或 expert:<专家 ID>
    actor: Mapped[str] = mapped_column(String(60), default="")
    #: 不是员工在电脑前发起的任务（手机、钉钉、定时、事件……）所依据的授权记录（task_grants.id）
    grant_id: Mapped[str] = mapped_column(String(40), default="")
    #: 所属任务（员工端本机任务账本的 tasks.id，见 docs/c1-unified-tasks.md）；老员工端不报时为空
    task_id: Mapped[str] = mapped_column(String(40), default="", server_default=text("''"), index=True)
    #: MCP 工具调用当时的连接器来源：global，或 plugin:<插件>@<版本>。服务端收到时按连接器表填，员工端报的不算
    mcp_source: Mapped[str] = mapped_column(String(120), default="")
    occurred_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    #: 防篡改哈希链（services/audit_chain.py）：上一条的 row_hash、本条的 HMAC。写入几秒后由后台按 id 顺序补上，空 = 还没封
    prev_hash: Mapped[str] = mapped_column(String(64), default="", server_default=text("''"))
    row_hash: Mapped[str] = mapped_column(String(64), default="", server_default=text("''"), index=True)


class ChatRecord(Base):
    """
    聊天记录。内容本来就从网关过，所以在那里落库，客户端不用再传一份。

    只存用户说的话和 AI 的回答——系统提示词、记忆注入、工具输出每轮都在重复，
    存了只会把库撑大，后台要查工具调用有 audit_logs。
    """

    __tablename__ = "chat_records"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    machine_name: Mapped[str] = mapped_column(String(200), default="")
    user_name: Mapped[str] = mapped_column(String(200), default="")
    #: 客户端的会话 id，用来把一轮一轮归到一次对话下
    conversation_id: Mapped[str] = mapped_column(String(64), default="", index=True)
    scene: Mapped[str] = mapped_column(String(20), default="")
    model: Mapped[str] = mapped_column(String(100), default="")
    user_content: Mapped[str] = mapped_column(Text, default="")
    assistant_content: Mapped[str] = mapped_column(Text, default="")
    #: 附件只记数量，不存内容——base64 图片动辄几百 KB，存了也没法看
    attachments: Mapped[int] = mapped_column(Integer, default=0)
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class AdminUser(Base):
    """
    管理端的账号。

    员工端不需要登录（Windows 账号就是身份边界），但管理端需要：聊天内容进了
    后台之后，「谁看了谁的对话」必须答得上来，一个全组共用的 token 答不了。
    """

    __tablename__ = "admin_users"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    username: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    display_name: Mapped[str] = mapped_column(String(100), default="")
    password_hash: Mapped[str] = mapped_column(String(255), default="")
    #: 首次登录强制改密，否则建号的人一直知道所有人的密码，审计就失去意义
    must_change_password: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 能不能查看聊天正文。默认不能——看内容是额外授予的，不是当管理员就自带的
    can_read_chats: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 能不能给员工电脑下发运维任务（装软件、系统修复、重启……）。同样默认不能
    can_dispatch: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 超级管理员：建号、改权限、改安全策略。上面两项权限都由他授予，所以他必须更难当
    is_owner: Mapped[bool] = mapped_column(Boolean, default=False)
    disabled: Mapped[bool] = mapped_column(Boolean, default=False)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    last_login: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class AdminSession(Base):
    """管理端登录后的会话令牌。"""

    __tablename__ = "admin_sessions"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    user_id: Mapped[int] = mapped_column(ForeignKey("admin_users.id", ondelete="CASCADE"))
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    expires_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))


class AdminAccess(Base):
    """
    管理员查看聊天正文的记录。

    列表页只给元数据不记这里；点开某台机器的某段对话才记。没有这张表，
    「谁看了谁的对话」就查无对证，那样的后台不该拿到聊天内容。
    """

    __tablename__ = "admin_access"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    user_id: Mapped[int | None] = mapped_column(ForeignKey("admin_users.id", ondelete="SET NULL"), nullable=True)
    username: Mapped[str] = mapped_column(String(64), default="")
    action: Mapped[str] = mapped_column(String(40), default="")  # read_chat / export_chat
    target: Mapped[str] = mapped_column(String(200), default="")  # 会话 id 或设备
    detail: Mapped[str] = mapped_column(String(300), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class Department(Base):
    """
    部门清单。设备的部门、技能 / 专家 / 连接器 / 插件的使用范围都从这里选，
    避免「行政」「行政部」写法不一样导致隔离失效。设备上的部门仍然存名字（devices.department），
    改名时一起改（见 services/department_store.py）。
    """

    __tablename__ = "departments"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(200), unique=True, index=True)
    note: Mapped[str] = mapped_column(String(300), default="")
    sort_order: Mapped[int] = mapped_column(Integer, default=0)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class DepartmentPolicy(Base):
    """
    某个部门单独的安全设置（比如研发部默认打开开发者工具）。
    优先级：这台机器 > 部门 > 全厂 > 代码默认值。只存和全厂不一样的项。
    """

    __tablename__ = "department_policies"

    department_id: Mapped[int] = mapped_column(
        ForeignKey("departments.id", ondelete="CASCADE"), primary_key=True
    )
    overrides: Mapped[dict] = mapped_column(JSON, default=dict)
    locks: Mapped[dict] = mapped_column(JSON, default=dict)
    note: Mapped[str] = mapped_column(String(300), default="")
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class DevicePolicy(Base):
    """
    某台机器单独的安全设置。

    「后台统一配置 + 可以给某台机器单独设置」——全厂的默认值存在 settings 表里，
    这张表只存某台机器和全厂不一样的那几项，所以改全厂默认值时，没被单独设过的
    机器会自动跟着变。
    """

    __tablename__ = "device_policies"

    device_id: Mapped[int] = mapped_column(
        ForeignKey("devices.id", ondelete="CASCADE"), primary_key=True
    )
    #: 只存和全厂不一样的项
    overrides: Mapped[dict] = mapped_column(JSON, default=dict)
    #: 只存锁状态和全厂不一样的项。给某台机器放开某一项，就写在这里
    locks: Mapped[dict] = mapped_column(JSON, default=dict)
    note: Mapped[str] = mapped_column(String(300), default="")
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class MachineAgent(Base):
    """
    装在员工电脑上的运维代理（Windows 服务，SYSTEM 权限）。

    和员工端分开注册：员工端跟着 Windows 账号走、只在有人登录时运行；代理跟着
    电脑走、开机就在。两边靠 machine_guid 对上是同一台电脑。
    """

    __tablename__ = "machine_agents"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    machine_guid: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    machine_name: Mapped[str] = mapped_column(String(200), default="")
    os_version: Mapped[str] = mapped_column(String(200), default="")
    agent_version: Mapped[str] = mapped_column(String(50), default="")
    disabled: Mapped[bool] = mapped_column(Boolean, default=False)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    last_seen: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 最近一次「采集电脑信息」的结果：硬件、系统、软件清单……
    inventory: Mapped[dict] = mapped_column(JSON, default=dict)
    inventory_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 代理自升级失败、已回滚时报上来的那个版本（空 = 没失败过，或之后升级成功了）
    self_update_failed: Mapped[str] = mapped_column(String(50), default="", server_default=text("''"))


class SoftwarePackage(Base):
    """后台上传的安装包。文件按 sha256 存在磁盘上，代理下载后先校验再安装。"""

    __tablename__ = "software_packages"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    version: Mapped[str] = mapped_column(String(50), default="")
    filename: Mapped[str] = mapped_column(String(255))
    kind: Mapped[str] = mapped_column(String(10))  # msi / exe
    size: Mapped[int] = mapped_column(Integer, default=0)
    sha256: Mapped[str] = mapped_column(String(64), index=True)
    #: exe 的静默安装参数（上传时定好，下发时不能改）。msi 固定用 /qn /norestart
    silent_args: Mapped[str] = mapped_column(String(300), default="")
    uploaded_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class ClientRelease(Base):
    """
    员工端的一个版本。上传的是 publish 出来的整个文件夹打成的 zip。

    发布之后所有电脑会自己发现、自己下载、自己装上——这是这套系统里影响面最大的
    动作，所以发布这件事限超级管理员。上传完还要显式 published=True 才下发，
    传错了可以先不发布。
    """

    __tablename__ = "client_releases"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    version: Mapped[str] = mapped_column(String(50), unique=True, index=True)
    #: 更新日志。员工点「更新日志」看到的就是这段
    notes: Mapped[str] = mapped_column(Text, default="")
    filename: Mapped[str] = mapped_column(String(255), default="")
    size: Mapped[int] = mapped_column(Integer, default=0)
    sha256: Mapped[str] = mapped_column(String(64), index=True)
    #: 没发布的版本客户端看不到。上传和发布分开，传错了还有回头的机会
    published: Mapped[bool] = mapped_column(Boolean, default=False)
    uploaded_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class PlatformRelease(Base):
    """
    Windows 以外的员工端版本（目前是 Mac：Apple 芯片 macos-arm64、Intel macos-x64 各传各的）。
    上传的是打好的 FlyknitBuddy.app 压成的 zip。和 ClientRelease 分表：那张表的版本号全局唯一、
    运维代理和安装包都只认它；两边用同一个版本号很常见，放一张表会撞。
    同样分「上传」和「发布」两步。
    """

    __tablename__ = "client_platform_releases"
    __table_args__ = (UniqueConstraint("platform", "version", name="uq_platform_release_version"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    platform: Mapped[str] = mapped_column(String(32), index=True)
    version: Mapped[str] = mapped_column(String(50))
    notes: Mapped[str] = mapped_column(Text, default="")
    filename: Mapped[str] = mapped_column(String(255), default="")
    size: Mapped[int] = mapped_column(Integer, default=0)
    sha256: Mapped[str] = mapped_column(String(64), index=True)
    published: Mapped[bool] = mapped_column(Boolean, default=False)
    uploaded_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class EnrollmentTicket(Base):
    """
    安装凭证：IT 在后台下载员工端安装包时生成一张，写进包里的 flyknit.provision.json。
    员工装完直接点「登录」，客户端拿它向服务端注册，不用再问员工服务器地址和注册密钥。

    只存哈希。包泄露了就在后台吊销这一张：已经注册的电脑不受影响，用这个包新装的注册不上。
    """

    __tablename__ = "enrollment_tickets"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    label: Mapped[str] = mapped_column(String(200), default="")
    #: 写进包里的服务器地址（员工电脑访问服务端用的那个）
    server_url: Mapped[str] = mapped_column(String(500), default="")
    created_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    revoked: Mapped[bool] = mapped_column(Boolean, default=False)
    uses: Mapped[int] = mapped_column(Integer, default=0)
    last_used_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class AgentJob(Base):
    """一次下发：同一个任务发给一批电脑。每台电脑的执行情况在 AgentRun 里。"""

    __tablename__ = "agent_jobs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    kind: Mapped[str] = mapped_column(String(40))
    params: Mapped[dict] = mapped_column(JSON, default=dict)
    title: Mapped[str] = mapped_column(String(200), default="")
    created_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    cancelled_by: Mapped[str] = mapped_column(String(64), default="")


class AgentRun(Base):
    """某个任务在某台电脑上的执行。"""

    __tablename__ = "agent_runs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    job_id: Mapped[int] = mapped_column(ForeignKey("agent_jobs.id", ondelete="CASCADE"), index=True)
    agent_id: Mapped[int] = mapped_column(ForeignKey("machine_agents.id", ondelete="CASCADE"), index=True)
    #: pending → running → succeeded / failed；还有 cancelled（后台取消）、expired（太久没被领走）
    status: Mapped[str] = mapped_column(String(20), default="pending", index=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    started_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    exit_code: Mapped[int | None] = mapped_column(Integer, nullable=True)
    #: 执行过程的摘要（命令输出截断后存这里）
    output: Mapped[str] = mapped_column(Text, default="")
    #: 结构化结果，例如清理释放了多少空间、是否需要重启
    result: Mapped[dict] = mapped_column(JSON, default=dict)


class InstructionTemplate(Base):
    """常用指令模板：把一段自然语言指令存起来，下发时直接选。"""

    __tablename__ = "instruction_templates"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    prompt: Mapped[str] = mapped_column(Text, default="")
    created_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class RemoteInstruction(Base):
    """
    一次自然语言指令下发：把一段意图发给一批员工电脑，由电脑里的 AI agent 自行理解执行。

    和 AgentJob 分开：AgentJob 走运维代理（SYSTEM 服务）按固定目录执行；这里走员工端里的
    对话式 agent，内容是自由文本，执行结果是一段回答，不是退出码。
    """

    __tablename__ = "remote_instructions"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    prompt: Mapped[str] = mapped_column(Text)
    title: Mapped[str] = mapped_column(String(200), default="")
    created_by: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    cancelled_by: Mapped[str] = mapped_column(String(64), default="")


class InstructionRun(Base):
    """某条指令在某台员工电脑上的执行。"""

    __tablename__ = "instruction_runs"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    instruction_id: Mapped[int] = mapped_column(ForeignKey("remote_instructions.id", ondelete="CASCADE"), index=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    #: pending → running → succeeded / failed；还有 cancelled（后台取消）、expired（太久没被领走）
    status: Mapped[str] = mapped_column(String(20), default="pending", index=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    started_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: agent 跑完后给出的最终回答（做了什么、结论）
    answer: Mapped[str] = mapped_column(Text, default="")
    #: 失败原因
    error: Mapped[str] = mapped_column(Text, default="")
    #: 对应员工端本地的会话 ID，便于在那台电脑上回溯完整对话
    conversation_id: Mapped[str] = mapped_column(String(64), default="")


class McpVendor(Base):
    """
    MCP 连接器：管理员引入的一家厂商的 MCP 服务（腾讯文档、企业微信……）。

    和技能库是两套东西：技能是一包说明文字和脚本，装在员工电脑上由模型按需阅读；
    MCP 是一个在线服务（或本机进程），员工点「连接」后它的工具直接出现在 AI 的工具列表里。
    两边的表、接口、员工端的存储和界面都分开，互不影响。

    url / headers / env / args 里可以写 ${KEY} 占位符，对应 fields 里定义的一项；
    值由员工在连接时填写，或由管理员在 preset_enc 里统一填好（加密存储）。
    """

    __tablename__ = "mcp_vendors"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)  # 例如 tencent-docs，也是工具名前缀
    name: Mapped[str] = mapped_column(String(100))
    description: Mapped[str] = mapped_column(String(300), default="")  # 卡片上的一两句话
    detail: Mapped[str] = mapped_column(Text, default="")  # 点开后的详细介绍
    icon: Mapped[str] = mapped_column(Text, default="")  # 图片链接或 data: URL
    publisher: Mapped[str] = mapped_column(String(100), default="")
    category: Mapped[str] = mapped_column(String(50), default="")
    homepage: Mapped[str] = mapped_column(String(500), default="")
    #: http（Streamable HTTP）/ sse（旧版 HTTP+SSE）/ stdio（在员工电脑上起一个进程）
    transport: Mapped[str] = mapped_column(String(10), default="http")
    url: Mapped[str] = mapped_column(String(1000), default="")
    command: Mapped[str] = mapped_column(String(500), default="")
    args: Mapped[list] = mapped_column(JSON, default=list)
    env: Mapped[dict] = mapped_column(JSON, default=dict)
    headers: Mapped[dict] = mapped_column(JSON, default=dict)
    #: none（不用登录）/ fields（填 API Key 之类）/ oauth（跳浏览器授权）
    auth: Mapped[str] = mapped_column(String(10), default="none")
    #: 连接时要填的项：[{key, label, secret, required, placeholder, help}]
    fields: Mapped[list] = mapped_column(JSON, default=list)
    #: 管理员统一填好的值（加密的 JSON），员工就不用自己填
    preset_enc: Mapped[str] = mapped_column(Text, default="")
    #: OAuth 设置：{client_id, scopes}；不填 client_id 时走动态注册
    oauth: Mapped[dict] = mapped_column(JSON, default=dict)
    #: 「试试这样用」的示例问题
    examples: Mapped[list] = mapped_column(JSON, default=list)
    timeout_ms: Mapped[int] = mapped_column(Integer, default=60000)
    #: 仅 http/sse：对方是内网自签 HTTPS 时勾上，跳过证书校验。正式公网证书请保持关闭。
    skip_tls_verify: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 管理员标成只读的工具（对方工具原名）：对方没声明 readOnlyHint 的查询类工具，员工端不再每次确认。
    #: 对方声明了 destructiveHint 的员工端不认这个标注。老行升级后是 NULL，按空处理（docs/approval-p0.md 第 6 节）
    readonly_tools: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 「本任务内同意一次」（docs/approval-p0.md 第 11 节）：对方声明会删改数据（destructiveHint）的工具，
    #: 员工在同一个任务里选过「本任务内不再询问」就不再问；不会永久记住。还要安全中心 mcp_task_approval 打开才生效。
    #: 给本机浏览器自动化这类连接器用（playwright 把打开网址、点击都标成会删改数据）
    task_approval: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    sort_order: Mapped[int] = mapped_column(Integer, default=0)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 由哪个插件装进来的（plugins.id）。空 = 管理员直接配置
    plugin: Mapped[str] = mapped_column(String(40), default="")
    #: 使用范围：哪些部门（departments.name）、哪些电脑（devices.id）能用。两个都空 = 全公司（老数据升级上来是 NULL，按空处理）。
    #: 插件带来的条目还要同时在插件的下发范围里。范围在服务端算，见 services/item_scope.py
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 来源：global（管理员在「连接器」里建的）/ plugin（插件导入的）。老行升级后是 global
    source_type: Mapped[str] = mapped_column(String(10), default="global")
    #: 插件来源的细节（global 的都是空）：插件版本、清单文件、MCP 配置文件（包内相对路径）、插件里写的服务原名
    source_plugin_version: Mapped[str] = mapped_column(String(50), default="")
    source_manifest: Mapped[str] = mapped_column(String(200), default="")
    source_mcp_config: Mapped[str] = mapped_column(String(200), default="")
    source_server_name: Mapped[str] = mapped_column(String(100), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class UserMcpConnector(Base):
    """
    员工自己添加的连接器（docs/user-connectors.md）：安全中心 user_connectors 打开的电脑才能加，只属于这一台电脑。

    只收在线服务（http / sse）：本机程序（npx / uvx）等于在员工电脑上跑别人写的代码，这一期不开放。
    员工端照样只从 GET /client/mcp/vendors 拿（source_type=user），连接、确认、工具规则、审计和公司下发的走同一条路；
    密钥只写成 ${KEY} 占位符，值由员工连接时填、只存在员工电脑上（DPAPI），服务端不收也不存。
    """

    __tablename__ = "user_mcp_connectors"

    #: 员工端工具名的前缀（mcp__<id>__…），一律以 my- 开头，不会和公司下发的重名
    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    device_id: Mapped[int] = mapped_column(Integer, ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    name: Mapped[str] = mapped_column(String(100))
    description: Mapped[str] = mapped_column(String(300), default="")
    icon: Mapped[str] = mapped_column(Text, default="")
    category: Mapped[str] = mapped_column(String(50), default="")
    homepage: Mapped[str] = mapped_column(String(500), default="")
    #: http / sse
    transport: Mapped[str] = mapped_column(String(10), default="http")
    url: Mapped[str] = mapped_column(String(1000), default="")
    headers: Mapped[dict] = mapped_column(JSON, default=dict)
    #: none / fields / oauth
    auth: Mapped[str] = mapped_column(String(10), default="none")
    fields: Mapped[list] = mapped_column(JSON, default=list)
    #: manual（自己填的网址）/ registry（从 MCP 官方目录搜到的）
    source: Mapped[str] = mapped_column(String(20), default="manual")
    registry_name: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class PersonAsset(Base):
    """
    跟人走的个人资产（跨电脑同步，docs/roaming.md）：同一个人（person_key 相同）的几台电脑共用一份。

    kind：command（我的快捷指令）/ skill（AI 学会的技能，只有 SKILL.md）/ library_skill（从公司技能库装的，只记名字，
    新电脑上照常经 /client/skills 下载，范围检查不变）。删除留墓碑（deleted=True），免得另一台电脑又传回来。
    """

    __tablename__ = "person_assets"
    __table_args__ = (UniqueConstraint("person_key", "kind", "name", name="uq_person_asset"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    person_key: Mapped[str] = mapped_column(String(200), index=True)
    kind: Mapped[str] = mapped_column(String(20))
    name: Mapped[str] = mapped_column(String(100))
    #: 内容的 JSON（快捷指令的字段 / 技能的 SKILL.md）。墓碑为空
    data: Mapped[str] = mapped_column(Text, default="")
    #: 内容的 SHA-256（员工端据此判断哪边改过）
    digest: Mapped[str] = mapped_column(String(64), default="")
    deleted: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 最后是哪台电脑传的
    device_id: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class PersonChat(Base):
    """
    跟人走的对话记录（跨电脑同步第三期，docs/roaming.md）：一个对话一份快照（对话标题 + 全部消息），
    gzip 后用服务器密钥加密存。员工端按 digest 判断哪边改过；两边都改了由员工端合并（两边的消息都留），带 base 写回，
    base 对不上回 409。删除（进回收站）留墓碑。用量、权限、工作区不在快照里。
    """

    __tablename__ = "person_chats"
    __table_args__ = (UniqueConstraint("person_key", "chat_id", name="uq_person_chat"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    person_key: Mapped[str] = mapped_column(String(200), index=True)
    #: 员工端的对话 ID
    chat_id: Mapped[str] = mapped_column(String(64))
    #: gzip + 加密后的快照（Fernet 令牌）。墓碑为空
    data: Mapped[str] = mapped_column(Text, default="")
    #: 快照原文的 SHA-256
    digest: Mapped[str] = mapped_column(String(64), default="")
    #: 快照原文的字节数（算每个人的总量）
    size: Mapped[int] = mapped_column(Integer, default=0)
    deleted: Mapped[bool] = mapped_column(Boolean, default=False)
    device_id: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class PersonFile(Base):
    """
    跟人走的模板文件（跨电脑同步第四期，docs/roaming.md「模板」）：模板的名字、用法记在 PersonAsset（kind=template），
    文件本身按内容的 SHA-256 存一份，加密后放在 data_dir/roaming/files/<id>。同一个人同样内容只存一份；
    没有模板再用到的（删了、换了文件）由 roaming_file_service 清掉。
    """

    __tablename__ = "person_files"
    __table_args__ = (UniqueConstraint("person_key", "sha256", name="uq_person_file"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    person_key: Mapped[str] = mapped_column(String(200), index=True)
    sha256: Mapped[str] = mapped_column(String(64))
    #: 原文件字节数
    size: Mapped[int] = mapped_column(Integer, default=0)
    device_id: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class Expert(Base):
    """
    专家：管理员在后台定义、发布的垂直场景智能体（MES 生产分析专家、IT 运维专家……）。

    这一行里存的是**草稿**，管理员随便改不影响员工端；点「发布」时把草稿拍成快照写进 published、
    版本号 +1、历史留一份到 expert_versions。员工端只看得到 published 里的内容。

    专家不是一套新的引擎：员工端用同一个智能体循环，只是换上专家的工作方式和知识、
    按专家的限制筛一遍工具。技能、MCP、工具默认全部沿用，以后新加的自动可用。
    """

    __tablename__ = "experts"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)  # 例如 mes_analyst
    name: Mapped[str] = mapped_column(String(100))
    avatar: Mapped[str] = mapped_column(Text, default="")  # 一个 emoji，或图片链接 / data: URL
    tagline: Mapped[str] = mapped_column(String(200), default="")  # 卡片上的一句话介绍
    category: Mapped[str] = mapped_column(String(50), default="")
    #: 卡片上的几个标签（全栈开发、架构设计……）
    tags: Mapped[list] = mapped_column(JSON, default=list)
    #: 署名：谁维护这位专家（显示在详情里），例如「IT 部 · 张工」
    author: Mapped[str] = mapped_column(String(100), default="")
    #: 名片：负责什么、适合什么任务、不负责什么、需要什么信息。主智能体以后靠它判断派给谁
    description: Mapped[str] = mapped_column(Text, default="")
    #: 工作方式：专家的提示词
    instructions: Mapped[str] = mapped_column(Text, default="")
    #: 专家知识：管理员维护的固定信息（产线和车间的对应、编码规则……），每次都带给专家
    knowledge: Mapped[str] = mapped_column(Text, default="")
    examples: Mapped[list] = mapped_column(JSON, default=list)  # 示例问题
    #: 优先使用的技能（名字）。只是提示，不是限制：别的技能照样能找到、能用
    preferred_skills: Mapped[list] = mapped_column(JSON, default=list)
    #: 只用这些 MCP 连接器（id）。空 = 员工连上的全部都能用
    mcp_servers: Mapped[list] = mapped_column(JSON, default=list)
    #: 不让专家用的工具。空 = 全部沿用
    disallowed_tools: Mapped[list] = mapped_column(JSON, default=list)
    #: 只读：员工端权限压到「仅可查看」，去掉写文件、删文件；命令只放行查询类
    read_only: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 指定用哪个模型（models.id，不设外键：模型删了专家照样能用，回到默认）。空 = 和普通「办事」一样
    model_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    allow_direct: Mapped[bool] = mapped_column(Boolean, default=True)  # 员工可以直接呼叫
    allow_delegate: Mapped[bool] = mapped_column(Boolean, default=True)  # 主助手可以派任务给它（还要安全设置里的 expert_delegation 开着）
    #: 通用辅助（信息调查、文件理解、交付评审这类）：总在主助手的候选专家里，不看名片和问题相不相关。
    #: server_default 让升级时老行补成 false
    helper: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    sort_order: Mapped[int] = mapped_column(Integer, default=0)
    #: draft（还没发布过）/ published / offline（下线：员工端不再显示）
    status: Mapped[str] = mapped_column(String(10), default="draft")
    version: Mapped[int] = mapped_column(Integer, default=0)  # 已发布的版本号，0 = 还没发布过
    published: Mapped[dict] = mapped_column(JSON, default=dict)  # 已发布的快照
    published_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    published_by: Mapped[str] = mapped_column(String(100), default="")
    #: 由哪个插件装进来的（plugins.id）。空 = 管理员在后台建的
    plugin: Mapped[str] = mapped_column(String(40), default="")
    #: 使用范围：哪些部门（departments.name）、哪些电脑（devices.id）能用。两个都空 = 全公司（老数据升级上来是 NULL，按空处理）。
    #: 插件带来的条目还要同时在插件的下发范围里。范围在服务端算，见 services/item_scope.py
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    updated_by: Mapped[str] = mapped_column(String(100), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class ExpertUsageDaily(Base):
    """专家的使用次数：员工每向专家发一句话记一次，按天、按设备累计（列表上的「使用量」和「用过的人数」）。"""

    __tablename__ = "expert_usage_daily"
    __table_args__ = (UniqueConstraint("expert_id", "device_id", "day", name="uq_expert_usage_day"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    #: 不设外键：专家删了用量照样留着，也不挡删除
    expert_id: Mapped[str] = mapped_column(String(40), index=True)
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    day: Mapped[str] = mapped_column(String(10), index=True)
    uses: Mapped[int] = mapped_column(Integer, default=0)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class ExpertVersion(Base):
    """专家每次发布的快照，用来看历史、回滚。"""

    __tablename__ = "expert_versions"
    __table_args__ = (UniqueConstraint("expert_id", "version", name="uq_expert_version"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    expert_id: Mapped[str] = mapped_column(String(40), ForeignKey("experts.id", ondelete="CASCADE"), index=True)
    version: Mapped[int] = mapped_column(Integer)
    snapshot: Mapped[dict] = mapped_column(JSON, default=dict)
    note: Mapped[str] = mapped_column(String(300), default="")
    published_by: Mapped[str] = mapped_column(String(100), default="")
    published_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class Feedback(Base):
    """
    员工在客户端「设置 → 意见反馈」里提交的问题。

    截图和日志包存在 data_dir/feedback/{id}/ 下，表里只记文件名。日志里可能有对话记录，
    下载它按聊天正文的规矩来：要有查看聊天内容的权限，并留访问记录。
    """

    __tablename__ = "feedback"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True, index=True)
    #: 提交时的计算机名和 Windows 账号。设备删了也知道是谁提的
    machine_name: Mapped[str] = mapped_column(String(200), default="")
    user_name: Mapped[str] = mapped_column(String(200), default="")
    client_version: Mapped[str] = mapped_column(String(50), default="")
    content: Mapped[str] = mapped_column(Text, default="")
    #: 截图的文件名，按上传顺序
    images: Mapped[list] = mapped_column(JSON, default=list)
    #: 日志包大小（字节），0 表示员工没勾选上传日志
    logs_size: Mapped[int] = mapped_column(Integer, default=0)
    #: open（待处理）/ done（已处理）
    status: Mapped[str] = mapped_column(String(10), default="open", index=True)
    #: 处理备注（IT 内部看）
    note: Mapped[str] = mapped_column(String(1000), default="")
    handled_by: Mapped[str] = mapped_column(String(64), default="")
    handled_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class Subtask(Base):
    """
    专家派遣：主助手把一个子任务交给专家执行，这里登记一次。

    员工端负责执行，服务端只管授权、计数、预算上限和审计：登记时查开关和专家，模型网关按这一行
    拦超时、超预算和已结束的请求，用量也累加在这里。属于审计数据，员工删对话不删，和审计日志同一保留期。
    """

    __tablename__ = "subtasks"
    __table_args__ = (
        # 同一设备同一次主任务最多派 3 次：并发登记靠它兜底，撞了就重算 seq
        UniqueConstraint("device_id", "run_id", "seq", name="uq_subtask_device_run_seq"),
        Index("ix_subtasks_expert_created", "expert_id", "created_at"),
        Index("ix_subtasks_status_created", "status", "created_at"),
    )

    id: Mapped[str] = mapped_column(String(40), primary_key=True)  # st_<32 位十六进制>
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True, index=True)
    #: 登记时的计算机名和 Windows 账号。设备删了也知道是谁派的
    machine_name: Mapped[str] = mapped_column(String(200), default="")
    user_name: Mapped[str] = mapped_column(String(200), default="")
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    #: 主任务运行 ID：员工端每次主助手跑一轮生成一个
    run_id: Mapped[str] = mapped_column(String(64), default="")
    #: 这一轮里的第几次派遣（1~3）
    seq: Mapped[int] = mapped_column(Integer, default=1)
    #: 不设外键：专家删了记录照样留着
    expert_id: Mapped[str] = mapped_column(String(40), default="")
    expert_name: Mapped[str] = mapped_column(String(100), default="")
    #: 团队派遣时的团队 ID（docs/team-mode.md）；普通派遣为空
    team_id: Mapped[str] = mapped_column(String(40), default="", server_default=text("''"))
    #: 员工端请求时手里的版本，和登记时服务端已发布的版本。两个不一样说明员工端还没拉到新版
    expert_version: Mapped[int] = mapped_column(Integer, default=0)
    published_version: Mapped[int] = mapped_column(Integer, default=0)
    task: Mapped[str] = mapped_column(Text, default="")
    #: running → completed / partial / needs_input / failed / cancelled / timed_out，终态不再改
    status: Mapped[str] = mapped_column(String(20), default="running")
    token_cap: Mapped[int] = mapped_column(Integer, default=0)
    #: 网关累加的用量（服务端自己解析的，不听员工端的）
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0)
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0)
    #: 上游没返回用量、按字符估算的次数
    estimated_calls: Mapped[int] = mapped_column(Integer, default=0)
    deadline_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    cancel_requested_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    cancel_reason: Mapped[str] = mapped_column(String(20), default="")
    error_code: Mapped[str] = mapped_column(String(40), default="")
    error: Mapped[str] = mapped_column(Text, default="")
    summary: Mapped[str] = mapped_column(Text, default="")
    #: 交卷全文（JSON），序列化后超过 64KB 的截断，并标在 result_truncated 上
    result: Mapped[str] = mapped_column(Text, default="")
    result_truncated: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 员工端上报的工具调用次数和本机算的 token（仅供参考，预算按上面服务端的数）
    tool_calls: Mapped[int] = mapped_column(Integer, default=0)
    local_tokens: Mapped[int] = mapped_column(Integer, default=0)


# ---------------------------------------------------------------------
# 通道：员工在钉钉（以后还有企业微信、飞书）里给机器人发消息，转到自己电脑上的员工端执行
# ---------------------------------------------------------------------


class ChannelBinding(Base):
    """钉钉账号 ↔ 员工电脑。一个钉钉账号同一时间只绑一台电脑，换电脑重新绑即可。"""

    __tablename__ = "channel_bindings"
    __table_args__ = (UniqueConstraint("channel", "external_id", name="uq_channel_binding_user"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    #: dingtalk（以后 wecom / feishu）
    channel: Mapped[str] = mapped_column(String(20), default="dingtalk")
    #: 钉钉的 staffId（企业内员工 ID）。机器人消息里的 senderStaffId，由钉钉签发，员工自己改不了
    external_id: Mapped[str] = mapped_column(String(100))
    external_name: Mapped[str] = mapped_column(String(100), default="")
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    #: 员工端里给这个钉钉账号用的那个对话：连着发的消息接着上下文聊
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    last_used: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class ChannelBindCode(Base):
    """员工端生成的绑定码：员工在钉钉里给机器人发「绑定 123456」，就把发消息的人绑到这台电脑。"""

    __tablename__ = "channel_bind_codes"

    code: Mapped[str] = mapped_column(String(12), primary_key=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    expires_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))


class ChannelMessage(Base):
    """从通道进来的一条消息，以及它在员工电脑上的执行结果。"""

    __tablename__ = "channel_messages"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    channel: Mapped[str] = mapped_column(String(20), default="dingtalk")
    binding_id: Mapped[int | None] = mapped_column(ForeignKey("channel_bindings.id", ondelete="SET NULL"), nullable=True, index=True)
    device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True, index=True)
    external_id: Mapped[str] = mapped_column(String(100), default="")
    external_name: Mapped[str] = mapped_column(String(100), default="")
    #: 钉钉的消息 ID，重复投递时去重
    external_msg_id: Mapped[str] = mapped_column(String(100), default="", index=True)
    text: Mapped[str] = mapped_column(Text, default="")
    #: pending → running → succeeded / failed；电脑一直不在线的 expired
    status: Mapped[str] = mapped_column(String(20), default="pending", index=True)
    answer: Mapped[str] = mapped_column(Text, default="")
    error: Mapped[str] = mapped_column(Text, default="")
    #: 回消息用：钉钉给的会话 webhook 和过期时间（过期了改用机器人单聊接口）
    reply_webhook: Mapped[str] = mapped_column(String(500), default="")
    reply_webhook_expires: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 回复是否已经发回钉钉
    replied: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 事件触发（channel=event）：这次任务的权限上限和是否只预演；别的通道为空 / False
    permission: Mapped[str] = mapped_column(String(20), default="")
    rehearsal: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    #: 回归评测（channel=eval）：用哪位专家回答；空 = 普通办事助手。别的通道为空
    expert_id: Mapped[str] = mapped_column(String(40), default="")
    #: 谁来领：device = 上面 device_id 那台电脑；runner = 服务端执行池（docs/server-runner-design.md），
    #: 这时 device_id 是「发起的设备」，用量、安全设置、可见范围都按它算
    target: Mapped[str] = mapped_column(String(10), default="device", server_default="device", index=True)
    #: 执行池里领走它的节点
    runner_node_id: Mapped[int | None] = mapped_column(ForeignKey("runner_nodes.id", ondelete="SET NULL"), nullable=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
    started_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    finished_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class RunnerNode(Base):
    """
    执行池里的一个节点（一台 Linux 服务器上的 flyknit runner，docs/server-runner-design.md）。

    后台生成一次性登记码，节点拿登记码换长期令牌；令牌只能领任务、回报结果，不能调网关、不能读配置。
    停用或删除后令牌立刻作废，它领走还没做完的任务的短期令牌也一起作废。
    """

    __tablename__ = "runner_nodes"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    name: Mapped[str] = mapped_column(String(100), default="")
    token_hash: Mapped[str] = mapped_column(String(64), default="", index=True)
    register_code_hash: Mapped[str] = mapped_column(String(64), default="", index=True)
    register_expires: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 同时最多跑几个任务（每个任务一个容器）
    max_parallel: Mapped[int] = mapped_column(Integer, default=2)
    version: Mapped[str] = mapped_column(String(40), default="")
    last_seen: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    disabled: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    created_by: Mapped[str] = mapped_column(String(100), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class RunnerTaskToken(Base):
    """
    执行池里一个任务的短期令牌：容器里的 AI 拿它调网关、报审计，别的接口一律不认。
    用量和安全设置按 device_id（发起的设备）算；任务结束、节点停用、过期（1 小时）都作废。
    """

    __tablename__ = "runner_task_tokens"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    node_id: Mapped[int] = mapped_column(ForeignKey("runner_nodes.id", ondelete="CASCADE"), index=True)
    message_id: Mapped[int] = mapped_column(Integer, index=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"))
    expires_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))
    revoked: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class MobileDevice(Base):
    """
    绑定到某台员工电脑的手机（FlyknitBuddy 安卓 App）。

    手机没有自己的账号：扫电脑上的二维码绑定，继承那台电脑那位员工的身份和额度。
    一台电脑可以绑几部手机；手机丢了在电脑或后台上删掉，令牌立刻作废。
    """

    __tablename__ = "mobile_devices"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    #: 手机型号或员工起的名字，列表里显示
    name: Mapped[str] = mapped_column(String(100), default="")
    platform: Mapped[str] = mapped_column(String(20), default="android")
    app_version: Mapped[str] = mapped_column(String(50), default="")
    token_hash: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    #: App 装好后自己生成的一串随机编号（解绑也不清）。同一部手机重新扫同一台电脑时沿用原来那一行，
    #: 只换令牌：录音纪要、办事绑定都还在。老版本 App 不报，为空
    install_id: Mapped[str] = mapped_column(String(64), default="", server_default=text("''"), index=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    last_seen: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)


class MobileMeeting(Base):
    """
    手机上录的会（docs/meeting-minutes.md「手机录音」）。

    手机分段上传录音 → 服务端拼成一段、用「录音文件转写」（asr_file 场景）转成文字 →
    绑定的电脑领走录音和转写、在电脑上出纪要 → 纪要回传，手机上能看。
    录音和转写只在服务端中转：电脑领走后立刻删掉，没人领的 7 天后清掉；留下的只有标题、状态和纪要。
    """

    __tablename__ = "mobile_meetings"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    mobile_id: Mapped[int] = mapped_column(ForeignKey("mobile_devices.id", ondelete="CASCADE"), index=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    title: Mapped[str] = mapped_column(String(200), default="")
    #: 纪要模板（和电脑端 MeetingTemplates 一致）
    template: Mapped[str] = mapped_column(String(20), default="general")
    language: Mapped[str] = mapped_column(String(10), default="zh-CN")
    #: recording（还在传）/ queued（等转写）/ transcribing / ready（等电脑领）/ delivered（电脑已领）/ failed
    status: Mapped[str] = mapped_column(String(20), default="recording", index=True)
    error: Mapped[str] = mapped_column(String(500), default="")
    #: 已收到的分段数（拼接时按 0..parts-1 顺序）
    parts: Mapped[int] = mapped_column(Integer, default=0)
    duration_seconds: Mapped[int] = mapped_column(Integer, default=0)
    size_bytes: Mapped[int] = mapped_column(Integer, default=0)
    #: 转写结果 [{begin, end, text, speaker}]（毫秒）；电脑领走后清空
    segments: Mapped[list] = mapped_column(JSON, default=list)
    #: 电脑上那场会的编号（领走时回报）
    local_id: Mapped[str] = mapped_column(String(64), default="")
    #: 电脑整理好的纪要（Markdown），手机上看
    summary: Mapped[str] = mapped_column(Text, default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class MobilePairCode(Base):
    """电脑上生成、放进二维码里的一次性配对码。"""

    __tablename__ = "mobile_pair_codes"

    code: Mapped[str] = mapped_column(String(16), primary_key=True)
    device_id: Mapped[int] = mapped_column(ForeignKey("devices.id", ondelete="CASCADE"), index=True)
    expires_at: Mapped[datetime] = mapped_column(DateTime(timezone=True))


class MobileRelease(Base):
    """
    手机 App 的一个版本（Android APK）。和员工端版本一样分两步：上传后显式发布才下发。

    App 打开时按 version_code（Android 的整数版本号）比较，有更新就提示员工下载安装。
    download_token 是这个版本的下载链接里的随机串：没装 App 的手机扫电脑上的二维码就能下载，
    用不着登录；链接只出现在后台、已绑定的电脑和手机上。
    """

    __tablename__ = "mobile_releases"

    id: Mapped[int] = mapped_column(Integer, primary_key=True)
    version_name: Mapped[str] = mapped_column(String(50))
    version_code: Mapped[int] = mapped_column(Integer, unique=True, index=True)
    notes: Mapped[str] = mapped_column(Text, default="")
    filename: Mapped[str] = mapped_column(String(255), default="")
    size: Mapped[int] = mapped_column(Integer, default=0)
    sha256: Mapped[str] = mapped_column(String(64), default="")
    download_token: Mapped[str] = mapped_column(String(64), unique=True, index=True)
    published: Mapped[bool] = mapped_column(Boolean, default=False)
    uploaded_by: Mapped[str] = mapped_column(String(100), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class Team(Base):
    """
    团队（docs/team-mode.md）：2～8 位专家组成，主助手当队长。

    来源三种：
      it         IT 在后台建，按 scope_departments / scope_devices 下发（两个都空 = 全公司）
      department 员工建、本部门共享：department 是建的人那台电脑在服务端登记的部门（不信客户端传的）
      personal   员工建、只自己用：只有 owner_device_id 那台电脑看得到

    团队只能在成员专家原有配置上收紧（模型、禁用工具、只读），不会放宽任何东西。
    解散 = 软删除（dissolved_at）：正在跑的任务照常跑完，对话和审计保留，IT 可以恢复。
    """

    __tablename__ = "teams"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(60))
    description: Mapped[str] = mapped_column(String(300), default="")
    icon: Mapped[str] = mapped_column(String(20), default="team")
    #: 给队长的补充要求（报告格式、口径……）
    leader_note: Mapped[str] = mapped_column(Text, default="")
    #: [{expert_id, note}]，按顺序
    members: Mapped[list] = mapped_column(JSON, default=list)
    #: models.id；空 = 和普通办事一样。成员被 IT 指定了模型时仍用指定的
    model_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    #: 这个团队不用的工具类别（shell / write / browser / mcp / developer）；只能收紧
    disabled_tools: Mapped[list] = mapped_column(JSON, default=list)
    read_only: Mapped[bool] = mapped_column(Boolean, default=False)
    source: Mapped[str] = mapped_column(String(12), default="it")
    owner_device_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    owner_name: Mapped[str] = mapped_column(String(200), default="")
    department: Mapped[str] = mapped_column(String(200), default="")
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 被选来开始任务的次数（只算次数，不存内容）
    runs: Mapped[int] = mapped_column(Integer, default=0)
    #: 当队长的专家（空 = 主助手自己当）：队长带上这位专家的工作方式和限制（只收紧），不是成员
    leader_expert_id: Mapped[str] = mapped_column(String(40), default="", server_default=text("''"))
    #: 示例任务（最多 5 条），员工点一下就带着这句话开始
    examples: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    dissolved_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    dissolved_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class TeamRun(Base):
    """
    一次团队任务的结果数字（docs/team-mode.md 第 10 节「怎样保证它有价值」）：给后台统计页用。
    只存数字和员工的评价、一句话反馈，不存对话正文、成员交卷和看板（那些只在员工电脑本地）。
    run_id 是员工端这一轮的编号，同一台电脑上唯一；同一轮多次上报按最后一次算。
    """

    __tablename__ = "team_runs"
    __table_args__ = (UniqueConstraint("device_id", "run_id", name="uq_team_runs_device_run"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    run_id: Mapped[str] = mapped_column(String(40))
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    team_id: Mapped[str] = mapped_column(String(40), index=True)
    #: 上报时这台电脑登记的部门（统计按部门看）
    department: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    #: 计划里的成员数、交卷（含部分达标）、没完成、被停止
    planned: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    completed: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    failed: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    stopped: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    #: 有没有补派（第 2 轮）
    reassigned: Mapped[bool] = mapped_column(Boolean, default=False, server_default=false())
    #: 成员用掉的 token（不含队长）
    tokens: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    duration_seconds: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    #: finished / stopped / failed / interrupted
    status: Mapped[str] = mapped_column(String(16), default="finished", server_default=text("'finished'"))
    #: 员工评价：1 = 👍，-1 = 👎，0 = 没评
    rating: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    feedback: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class TeamNote(Base):
    """
    团队经验（团队积累）：做法、数据口径、数据源、踩过的坑。下次这个团队开工时作为参考资料给队长。

    - 谁能看：看得到这个团队的电脑（和团队同一个范围）；
    - 谁能写：队长（team_note 工具）、员工、IT；写入前服务端再查一遍密码、密钥、令牌，查到整条拒收；
    - 谁能删：写的那台电脑、团队的创建人、IT。
    只记可复用的经验，不记业务数据结果（结果在员工本地的对话里）。
    """

    __tablename__ = "team_notes"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    team_id: Mapped[str] = mapped_column(String(40), index=True)
    #: 经验正文（属性不叫 text：会挡住类里用到的 sqlalchemy.text）
    content: Mapped[str] = mapped_column(String(300))
    #: method（做法）/ source（数据源、口径）/ pitfall（坑）/ other
    kind: Mapped[str] = mapped_column(String(12), default="method", server_default=text("'method'"))
    #: leader（队长记的）/ employee（员工加的）/ it
    source: Mapped[str] = mapped_column(String(12), default="employee", server_default=text("'employee'"))
    device_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    author: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class Notice(Base):
    """
    消息通知（docs/notices.md）：IT 在后台编写、发布，员工端左下角铃铛里看。

    - 正文是富文本 HTML，保存前服务端按白名单清洗（services/notice_service.sanitize_html）；
      图片、视频只认本服务器上传的媒体（/api/v1/notices/media/{id}），不引用外部地址。
    - 范围和技能、专家一样：使用部门 ∪ 电脑，两个都空 = 全公司（services/item_scope）。
    - 状态：draft 草稿 → published 已发布 → withdrawn 已撤回。已发布的员工端看得到，
      还要在 publish_at 之后、expire_at 之前。
    """

    __tablename__ = "notices"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    #: upgrade / feature / maintenance / security / policy / event / tip / general / report（notice_service.KINDS；report = 无人值守任务的结果）
    kind: Mapped[str] = mapped_column(String(20), default="general")
    title: Mapped[str] = mapped_column(String(120))
    #: 列表里的一行摘要；空 = 从正文取
    summary: Mapped[str] = mapped_column(String(300), default="")
    body_html: Mapped[str] = mapped_column(Text, default="")
    #: 重要：员工端置顶，打开程序时没读过的直接弹出来
    important: Mapped[bool] = mapped_column(Boolean, default=False)
    #: 详情页底部的按钮（可选）：文字 + 地址（只认 http / https）
    action_label: Mapped[str] = mapped_column(String(30), default="")
    action_url: Mapped[str] = mapped_column(String(500), default="")
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    status: Mapped[str] = mapped_column(String(12), default="draft", index=True)
    #: 定时发布：空 = 点发布时就发
    publish_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    #: 过期后员工端不再显示（比如停机维护通知）
    expire_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    published_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    author: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class NoticeRead(Base):
    """哪台电脑读过哪条通知（只记时间，给后台看阅读情况）。"""

    __tablename__ = "notice_reads"
    __table_args__ = (UniqueConstraint("notice_id", "device_id", name="uq_notice_read"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    notice_id: Mapped[str] = mapped_column(String(40), index=True)
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    read_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class NoticeMedia(Base):
    """通知里用的图片、视频。文件在 data/notice_media/{id}，类型按文件头判断，不信上传时的扩展名。"""

    __tablename__ = "notice_media"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    mime: Mapped[str] = mapped_column(String(60))
    size: Mapped[int] = mapped_column(Integer, default=0)
    filename: Mapped[str] = mapped_column(String(200), default="")
    uploaded_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class DlpEvent(Base):
    """
    数据脱敏记录（docs/data-protection.md）：哪台电脑、哪个场景、换掉 / 拦下了几处什么类型的数据。
    只记数量，不记原值、不记占位符对照表。
    """

    __tablename__ = "dlp_events"

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    scene: Mapped[str] = mapped_column(String(32), default="")
    #: masked（换成占位符后发出）/ blocked（旧版拦截档留下的记录，现在不再产生）
    action: Mapped[str] = mapped_column(String(12), default="masked")
    #: {"id_card": 2, "bank_card": 1, ...}
    counts: Mapped[dict] = mapped_column(JSON, default=dict)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class ConversationShare(Base):
    """
    分享出去的对话（docs/conversation-share.md）。对话本身只在员工电脑上，分享时员工端把选中的消息传一份快照上来；
    别人打开看到的是这份快照（只读），不是分享人电脑上的实时对话。

    id 就是链接里的编号：22 位随机串，猜不到。权限全在服务端判断（services/share_service.py）。
    """

    __tablename__ = "conversation_shares"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    owner_device_id: Mapped[int | None] = mapped_column(ForeignKey("devices.id", ondelete="SET NULL"), nullable=True)
    #: 分享人（按域账号认人，见 share_service.person_key）
    owner_person: Mapped[str] = mapped_column(String(300), index=True)
    owner_name: Mapped[str] = mapped_column(String(200), default="")
    #: 分享时分享人所在部门：「本部门」范围、「部门外」都按它算
    owner_department: Mapped[str] = mapped_column(String(200), default="")
    conversation_id: Mapped[str] = mapped_column(String(64), default="")
    title: Mapped[str] = mapped_column(String(200), default="")
    #: [{"role": "user"|"assistant", "content": "...", "at": "..."}]
    messages: Mapped[list] = mapped_column(JSON, default=list)
    message_count: Mapped[int] = mapped_column(Integer, default=0)
    #: invited（只有邀请的人）/ department（分享人部门里拿到链接的人）/ company（全公司拿到链接的人）
    scope: Mapped[str] = mapped_column(String(20), default="invited")
    #: 权限设置：允许分享到部门外、只有「可管理」的人能把范围扩大到部门外、谁能看 / 加 / 移除协作者（manager / reader）
    allow_outside: Mapped[bool] = mapped_column(Boolean, default=False)
    outside_managers_only: Mapped[bool] = mapped_column(Boolean, default=True)
    member_admin: Mapped[str] = mapped_column(String(20), default="manager")
    revoked: Mapped[bool] = mapped_column(Boolean, default=False)
    views: Mapped[int] = mapped_column(Integer, default=0)
    #: 到期时间（第二期）。空 = 一直有效；过期后只有分享人和可管理的人还能打开（好延期）
    expires_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True, default=None)
    #: 分享人最近一次「更新内容」的时间：协作者的通知会重新变成未读、标题写「更新了」
    content_updated_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True, default=None)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class ShareFile(Base):
    """
    随分享一起给出的附件（第二期）。文件在 data/share_files/{id}，类型按文件头 + 扩展名白名单判断，
    大小按安全中心 share_attachment_mb；能不能带附件按 share_attachments（都按分享人的电脑算）。
    """

    __tablename__ = "share_files"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    share_id: Mapped[str] = mapped_column(ForeignKey("conversation_shares.id", ondelete="CASCADE"), index=True)
    name: Mapped[str] = mapped_column(String(200), default="")
    mime: Mapped[str] = mapped_column(String(100), default="application/octet-stream")
    size: Mapped[int] = mapped_column(Integer, default=0)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class ShareMember(Base):
    """分享的协作者：一个人（域账号）或一个部门，可阅读（reader）或可管理（manager）。"""

    __tablename__ = "share_members"
    __table_args__ = (UniqueConstraint("share_id", "kind", "member_key", name="uq_share_member"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    share_id: Mapped[str] = mapped_column(ForeignKey("conversation_shares.id", ondelete="CASCADE"), index=True)
    #: person / department
    kind: Mapped[str] = mapped_column(String(20))
    #: person：share_service.person_key；department：部门名
    member_key: Mapped[str] = mapped_column(String(300), index=True)
    display: Mapped[str] = mapped_column(String(200), default="")
    role: Mapped[str] = mapped_column(String(20), default="reader")
    added_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class DlpRule(Base):
    """
    企业检测规则（敏感保护，docs/data-protection.md）：IT 加的正则 + 关键词 + 熵值（gitleaks 格式兼容）。
    系统预置的 gitleaks 规则不在这张表里（随服务端发版，services/dlp_rules/gitleaks.toml），关掉哪几条记在设置里。
    """

    __tablename__ = "dlp_rules"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(120))
    description: Mapped[str] = mapped_column(String(500), default="")
    regex: Mapped[str] = mapped_column(Text)
    keywords: Mapped[list] = mapped_column(JSON, default=list)
    entropy: Mapped[float | None] = mapped_column(nullable=True, default=None)
    secret_group: Mapped[int | None] = mapped_column(Integer, nullable=True, default=None)
    #: hide：隐藏不还原（密码、密钥）；replace：换成代号 [label_n]，回答时换回原值（合约号这类）
    action: Mapped[str] = mapped_column(String(12), default="replace")
    label: Mapped[str] = mapped_column(String(12), default="敏感词")
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 只对这些部门生效；空 = 全公司
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class DlpTerm(Base):
    """
    企业字典的一条（敏感保护）：员工姓名、工号、手机、身份证、银行卡、款式 / 型号、合约号、客户……发给模型前换成代号。
    owner 不为空的是员工自己加的「我的保护词」，只对他自己的请求生效。字典只在服务端，员工端拿不到。
    """

    __tablename__ = "dlp_terms"

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    category: Mapped[str] = mapped_column(String(20), index=True)
    value: Mapped[str] = mapped_column(String(200))
    #: 代号名（custom 类自己起；别的类按类别）
    label: Mapped[str] = mapped_column(String(12), default="")
    #: 要附近有相关字样才换：null = 自动（短英文词、两个字的中文名要），true / false = IT 指定
    context: Mapped[bool | None] = mapped_column(Boolean, nullable=True, default=None)
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    owner: Mapped[str] = mapped_column(String(300), default="", index=True)
    note: Mapped[str] = mapped_column(String(200), default="")
    created_by: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)


class HomeScene(Base):
    """
    首页场景卡片（docs/home-scenes.md）：IT 在后台配置，员工端首页「我想…」里按分类显示，点了把提示词放进输入框。

    - 只是一段提示词和展示信息，不带任何权限：点了以后照常走办事流程、确认和审计；
    - 范围和技能、专家一样：使用部门 ∪ 电脑，两个都空 = 全公司（services/item_scope），员工端拿不到范围外的卡片；
    - 中文必填；越南语 / 英语可选（i18n：{"vi": {"title", "description", "prompt", "needs"}, "en": {...}}），没填的员工端用中文。
    """

    __tablename__ = "home_scenes"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    #: office / write / design / shop / trade / factory / other（services/home_scene_service.CATEGORIES）
    category: Mapped[str] = mapped_column(String(20), default="office")
    #: skill / expert / suite / schedule / prompt：卡片上显示的形态，只是标签
    kind: Mapped[str] = mapped_column(String(12), default="prompt")
    icon: Mapped[str] = mapped_column(String(20), default="doc")
    tone: Mapped[str] = mapped_column(String(12), default="indigo")
    title: Mapped[str] = mapped_column(String(40))
    description: Mapped[str] = mapped_column(String(120), default="")
    #: 放进输入框的提示词；[方括号] 里是要员工换成自己内容的地方
    prompt: Mapped[str] = mapped_column(Text, default="")
    #: 要准备什么（比如「Excel 文件」）
    needs: Mapped[str] = mapped_column(String(40), default="")
    i18n: Mapped[dict | None] = mapped_column(JSON, nullable=True, default=dict)
    #: 同时显示成输入框上面的快捷按钮（每台电脑最多显示 3 个）
    quick: Mapped[bool] = mapped_column(Boolean, default=False)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    sort_order: Mapped[int] = mapped_column(Integer, default=0)
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 点卡片时直接进这位专家的新对话（experts.id，空 = 填进普通输入框）。
    #: 员工端只拿得到自己看得到的已发布专家，看不到时当普通卡片（services/home_scene_service.visible_expert_ids）
    expert_id: Mapped[str] = mapped_column(String(40), default="")
    #: 从内置模板导入的记下模板 ID（再次导入时跳过）
    template: Mapped[str] = mapped_column(String(40), default="")
    author: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class HomeSceneUse(Base):
    """哪台电脑哪天用过哪张场景卡片：算「本部门 N 人在用」（最近 30 天、同部门、按电脑去重）。只记次数，不记内容。"""

    __tablename__ = "home_scene_uses"
    __table_args__ = (UniqueConstraint("scene_id", "device_id", "day", name="uq_home_scene_use"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    scene_id: Mapped[str] = mapped_column(String(40), index=True)
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    day: Mapped[str] = mapped_column(String(10), index=True)
    count: Mapped[int] = mapped_column(Integer, default=1)


class BrandKit(Base):
    """
    品牌素材库（docs/brand-kits.md）：IT 在后台配好公司 / 部门的 Logo、标准色、字体和规范，员工端做图、写文案时照着来。

    - 总开关在 settings 表的 brand_kits（默认关），关着时员工端拿不到；
    - 范围和技能、专家一样：使用部门 ∪ 电脑，两个都空 = 全公司（services/item_scope），员工端拿不到范围外的素材；
    - 只是参考资料，不带任何权限；文件存在 data_dir/brand/<id>/，只收 PNG / JPG / WEBP / SVG。
    """

    __tablename__ = "brand_kits"

    id: Mapped[str] = mapped_column(String(40), primary_key=True)
    name: Mapped[str] = mapped_column(String(60), default="")
    description: Mapped[str] = mapped_column(String(300), default="")
    #: [{"name": "主色", "hex": "#1D4ED8", "usage": "标题、按钮"}]
    colors: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: [{"name": "思源黑体", "usage": "标题", "fallback": "Microsoft YaHei"}]
    fonts: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: 规范要点（Logo 用法、语气、禁用做法），纯文字
    guidelines: Mapped[str] = mapped_column(Text, default="")
    #: [{"id", "name", "kind": logo|image, "file", "mime", "size", "width", "height", "sha256"}]
    assets: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    sort_order: Mapped[int] = mapped_column(Integer, default=0)
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    author: Mapped[str] = mapped_column(String(200), default="")
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class DataSource(Base):
    """
    业务数据库连接器（docs/data-sources.md）：IT 登记一个公司数据库（ERP / MES / WMS 的报表库），
    员工端看到的是一个普通的 MCP 连接器，但查询在**服务端**执行：数据库账号密码只存在这里（加密），不下发到员工电脑；
    只放行只读的 SELECT、只能查 allowed_objects 里列出的表 / 视图、每次有行数和时间上限，每次查询都记审计。
    """

    __tablename__ = "data_sources"

    #: 标识（小写字母、数字、-），员工端连接器 id 是 db-<标识>，工具名 mcp__db-<标识>__query
    id: Mapped[str] = mapped_column(String(32), primary_key=True)
    name: Mapped[str] = mapped_column(String(100))
    description: Mapped[str] = mapped_column(String(300), default="")
    #: 给 AI 看的业务说明：每个视图是什么、字段含义、口径（list_tables 里原样给出）
    detail: Mapped[str] = mapped_column(Text, default="")
    #: postgres / mysql / sqlserver
    kind: Mapped[str] = mapped_column(String(16), default="postgres")
    host: Mapped[str] = mapped_column(String(255), default="")
    port: Mapped[int] = mapped_column(Integer, default=0)
    database: Mapped[str] = mapped_column(String(128), default="")
    username: Mapped[str] = mapped_column(String(128), default="")
    password_enc: Mapped[str] = mapped_column(Text, default="")
    #: 不写 schema 的表名按这个 schema 找（PostgreSQL 默认 public、SQL Server 默认 dbo、MySQL 是库名）
    default_schema: Mapped[str] = mapped_column(String(128), default="")
    #: 允许查的表 / 视图：["v_sales", "rpt.v_stock", "rpt.*"]。空 = 什么都查不了
    allowed_objects: Mapped[list] = mapped_column(JSON, default=list)
    max_rows: Mapped[int] = mapped_column(Integer, default=200)
    timeout_seconds: Mapped[int] = mapped_column(Integer, default=15)
    #: 连接加密：PostgreSQL / MySQL 走 TLS，SQL Server 走加密连接
    use_tls: Mapped[bool] = mapped_column(Boolean, default=False)
    examples: Mapped[list] = mapped_column(JSON, default=list)
    enabled: Mapped[bool] = mapped_column(Boolean, default=True)
    #: 使用范围（同技能 / 专家 / 连接器，services/item_scope.py）：两个都空 = 全公司
    scope_departments: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    scope_devices: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class RunOutcome(Base):
    """
    一轮办事任务的效果（docs/run-outcomes.md）：后台「效果排行」按技能 / 专家 / 团队算成功率、平均轮数、点踩原因。
    只存数字、用到的技能 / 专家 / 团队编号和员工点踩时选的原因、一句话，不存对话正文。
    message_id 是员工端这一轮回答的编号，同一台电脑上唯一；同一轮多次上报按最后一次算。
    """

    __tablename__ = "run_outcomes"
    __table_args__ = (UniqueConstraint("device_id", "message_id", name="uq_run_outcomes_device_message"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    device_id: Mapped[int] = mapped_column(Integer, index=True)
    message_id: Mapped[str] = mapped_column(String(64))
    #: 上报时这台电脑登记的部门
    department: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    #: 只留服务端认识的：公司技能库的技能、已有的专家、IT / 部门团队（员工自己的东西不上报名字）
    expert_id: Mapped[str] = mapped_column(String(40), default="", server_default=text("''"), index=True)
    team_id: Mapped[str] = mapped_column(String(40), default="", server_default=text("''"), index=True)
    skills: Mapped[list | None] = mapped_column(JSON, nullable=True, default=list)
    #: Completed / MaxSteps / TooManyFailures / Cancelled / Stuck / Failed / Budget（员工端 AgentStopReason），认不出的记 Other。
    #: 新员工端停在预算时分开记 BudgetTokens（token 用完）/ BudgetStalled（连续几轮没进展），老员工端仍是 Budget
    stop_reason: Mapped[str] = mapped_column(String(24), default="", server_default=text("''"))
    steps: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    tool_calls: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    tokens: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    #: 员工评价：1 = 👍，-1 = 👎，0 = 没评
    rating: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    #: 点踩原因（services/run_outcome_service.REASONS）和一句话（手机号、身份证号打码）
    reason: Mapped[str] = mapped_column(String(20), default="", server_default=text("''"))
    comment: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    day: Mapped[str] = mapped_column(String(10), index=True)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow)
    updated_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, onupdate=utcnow)


class LoginFailure(Base):
    """
    管理端登录失败一次记一行（services/login_guard.py）：同一个用户名 / 来源地址 10 分钟内错太多次就先挡住。
    以前记在进程内存里，开多个 worker 时每个进程各数各的，爆破上限变成 N 倍（审计 P1-04）。只存键和时间，不存密码。
    """

    __tablename__ = "login_failures"

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    #: u:<小写用户名> 或 ip:<来源地址>
    key: Mapped[str] = mapped_column(String(160), index=True)
    at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)


class SubagentRun(Base):
    """
    一次子代理（spawn_agent）的登记（services/subagent_service.py，审计 A-03）：子代理在员工电脑上跑完后报一次，
    后台在「专家」页的派遣记录下面能看到谁开了子代理、结果怎样、花了多少 token。
    只存数字和状态：不存任务说明、不存子代理的回答（对话正文不出员工电脑）。
    和专家子任务（Subtask）分开：子代理不经服务端派遣、不按子任务限额，用量照常按设备和场景计。
    id 是员工端的子代理编号（sa_ 开头）；同一台电脑重复报按最后一次算。
    """

    __tablename__ = "subagent_runs"
    __table_args__ = (UniqueConstraint("device_id", "run_ref", name="uq_subagent_runs_device_ref"),)

    id: Mapped[int] = mapped_column(Integer, primary_key=True, autoincrement=True)
    device_id: Mapped[int | None] = mapped_column(Integer, index=True, nullable=True)
    machine_name: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    user_name: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    department: Mapped[str] = mapped_column(String(200), default="", server_default=text("''"))
    #: 员工端的子代理编号
    run_ref: Mapped[str] = mapped_column(String(64))
    conversation_id: Mapped[str] = mapped_column(String(64), default="", server_default=text("''"))
    #: 主任务这一轮的编号（同一轮开的几个子代理一样）
    run_id: Mapped[str] = mapped_column(String(64), default="", server_default=text("''"), index=True)
    #: fork（带上前面的对话）/ fresh（只带任务说明）
    context: Mapped[str] = mapped_column(String(8), default="", server_default=text("''"))
    read_only: Mapped[bool] = mapped_column(Boolean, default=True)
    #: completed / partial / failed / cancelled / timed_out
    status: Mapped[str] = mapped_column(String(16), default="", server_default=text("''"), index=True)
    error_code: Mapped[str] = mapped_column(String(48), default="", server_default=text("''"))
    tool_calls: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    tool_failures: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    prompt_tokens: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    completion_tokens: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    token_cap: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    duration_ms: Mapped[int] = mapped_column(Integer, default=0, server_default=text("0"))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), default=utcnow, index=True)
