"""模型网关的几道关和收尾记账（从 routers/gateway.py 的 chat_completions 拆出来，审计 P1-01）。

路由只管 HTTP：读请求体、脱敏和联网、开上游、转发；这里管两件事——
1. ``admit``：转发之前的几道关（执行池、专家子任务、AI 审核员、带图改走 vision、配额、选模型）；
2. ``CallRecorder``：转发之后的记账（存档、每日用量、子任务预算）。

逻辑和拆之前逐行一致，日志仍记在 ``flyknit.gateway`` 下。
"""

import logging
from dataclasses import dataclass

from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_sessionmaker
from ..models import ChatRecord, Device
from . import chat_archive, device_security, model_router, subtask_store, telemetry, usage_store

log = logging.getLogger("flyknit.gateway")

#: 员工端标明的发起方。不认识的值忽略，免得随便一个字符串就在统计里多出一个场景
USAGE_SOURCES = {"schedule", "channel", "instruction", "mobile"}
#: 执行池任务的短期令牌能用的场景（办事、整理上下文、标题、看图）
RUNNER_SCENES = {"agent", "code", "title", "background", "vision"}


class Rejected(Exception):
    """过不了某道关：路由按 OpenAI 风格回 ``{"error": {"message", "type"}}``。"""

    def __init__(self, status: int, message: str, kind: str = "flyknit_error"):
        super().__init__(message)
        self.status, self.message, self.kind = status, message, kind


@dataclass
class Admission:
    """过了所有关之后，这次调用怎么走、怎么记。"""

    scene: str
    usage_scene: str
    purpose: str
    targets: list
    subtask_id: str
    #: 上游不报用量时按字符估算（每日额度和子任务预算都用），提示部分要在转发前数
    request_chars: int
    subtask_prompt_chars: int


async def admit(session: AsyncSession, device: Device, body: dict, runner_task) -> Admission:
    """转发之前的几道关。会改 body（去掉派遣工具、取走内部字段）。过不了抛 ``Rejected``。"""
    if runner_task is not None:
        # 执行池里的任务（docs/server-runner-design.md）：只能用办事类场景，不能派专家、不能用 AI 审核员
        if str(body.get("scene") or body.get("model") or "") not in RUNNER_SCENES:
            raise Rejected(403, "执行池里的任务只能用办事类场景", "runner_scene_denied")
        body.pop("flyknit_subtask_id", None)
        subtask_store.strip_tool(body, subtask_store.DELEGATE_TOOL)

    # 专家派遣的子任务：先过子任务的几道闸（已结束、超时、开关关了、预算用完），再走下面的配额和转发
    subtask_id = body.pop("flyknit_subtask_id", None)
    subtask_id = str(subtask_id)[:64] if subtask_id not in (None, "") else ""
    if subtask_id:
        try:
            await subtask_store.admit(session, device.id, subtask_id)
        except subtask_store.Rejected as exc:
            log.info("subtask rejected device=%s subtask=%s: %s", device.id, subtask_id, exc.kind)
            raise Rejected(exc.status, exc.message, exc.kind) from exc
        # 专家不能再派遣
        subtask_store.strip_tool(body, subtask_store.DELEGATE_TOOL)
    elif subtask_store.has_tool(body, subtask_store.DELEGATE_TOOL) and not await subtask_store.delegation_enabled(
            session, device.id):
        # 开关关着时主助手也不该有这个工具（员工端没来得及拉新配置、或者老版本）
        subtask_store.strip_tool(body, subtask_store.DELEGATE_TOOL)
    request_chars = subtask_store.prompt_chars(body)
    subtask_prompt_chars = request_chars if subtask_id else 0

    scene = str(body.get("scene") or body.get("model") or "chat")
    if scene == "guard":
        # AI 审核员只给 IT 打开了「自动审核」的电脑用：开关在服务端核对，员工端被改过、老配置没刷新也拿不到放行
        # （拿不到审核结果时员工端一律照旧问员工）
        merged = await device_security.effective_for(session, device)
        if not bool(merged.get("auto_review", {}).get("value")):
            raise Rejected(403, "IT 没有打开「自动审核」，这台电脑不能使用 AI 审核员", "auto_review_disabled")
        if body.get("tools"):
            raise Rejected(400, "AI 审核员的请求不能带工具")
    model_id = body.get("flyknit_model_id")
    model_id = model_id if isinstance(model_id, int) and scene != "title" else None
    if scene not in ("vision",) and model_router.has_image(body["messages"]):
        # 带图片的请求：若选中的模型不支持图片，则改走 vision 场景
        try:
            primary = (await model_router.resolve(session, scene, model_id))[0]
            if not primary.supports_vision:
                scene, model_id = "vision", None
        except model_router.NoRouteError:
            scene, model_id = "vision", None

    # 谁发起的：定时任务、钉钉/企业微信、IT 指令。只影响用量统计里记成哪个场景，选模型照旧按 scene
    source = body.get("flyknit_source")
    usage_scene = source if source in USAGE_SOURCES else scene
    if runner_task is not None:
        usage_scene = "runner"  # 执行池里跑的：单独一类统计，用量仍然记在发起的设备上
    # 这次调用干什么用：正常对话 / 压缩 / 复盘 / 标题……只用于按用途统计用量
    purpose = usage_store.clean_purpose(body.get("flyknit_purpose"))

    # 配额：超出当天上限后直接拒绝，客户端会提示联系 IT
    quota = await usage_store.get_quota(session)
    limit = usage_store.limit_for(quota, device)
    if limit:
        used = await usage_store.used_today(session, device.id)
        if used >= limit:
            log.info("quota exceeded device=%s used=%s limit=%s", device.id, used, limit)
            raise Rejected(
                429,
                f"今天的 token 用量已达上限（{used:,}/{limit:,}）。"
                f"请联系 {quota['contact_name']} 增加额度：{quota['contact_email']}，电话 {quota['contact_phone']}。",
                "quota_exceeded",
            )

    # 后台调用（压缩、复盘、整理记忆……）：IT 配了「后台整理」场景就走便宜模型，不占主模型（见 model_router.background_route）
    targets = await model_router.background_route(session, purpose, body)
    if targets is not None:
        scene, usage_scene = "background", "background"
    else:
        try:
            targets = await model_router.resolve(session, scene, model_id)
        except model_router.NoRouteError as exc:
            raise Rejected(503, str(exc)) from exc

    return Admission(scene=scene, usage_scene=usage_scene, purpose=purpose, targets=targets, subtask_id=subtask_id,
                     request_chars=request_chars, subtask_prompt_chars=subtask_prompt_chars)


class CallRecorder:
    """一次成功打开上游之后的记账：存档、每日用量、子任务预算。每样失败都不能影响对话本身。

    流式回复在生成器里收尾，那时请求的数据库会话和 Device 对象可能已经不能用了，所以这里只留下纯数据，
    每次记账各开一个新会话。
    """

    def __init__(self, device: Device, body: dict, admission: Admission, target, started_ns: int):
        self.device_id = device.id
        self.machine_name, self.user_name = device.machine_name, device.user_name
        self.telemetry_device = telemetry.snapshot(device)
        self.conversation_id = str(body.get("conversation_id") or "")[:64]
        # 请求体带的是整段历史，每轮重发一遍；只取这一轮新增的那条用户消息
        self.user_text, self.attachments = chat_archive.new_user_message(body["messages"])
        self.a = admission
        self.target = target
        self.started_ns = started_ns

    async def save_chat(self, answer: str, prompt: int, completion: int) -> None:
        """把这一轮存档。失败绝不能影响对话本身。"""
        if not self.conversation_id or self.a.subtask_id:
            # 没有会话 id 的都是派生调用：压缩上下文、复盘、生成标题。
            # 专家子任务的「用户消息」是主助手写的任务书，也不是员工说的话。都不进归档
            # （专家做了什么在派遣记录和审计里）。
            return
        if not self.user_text and not answer:
            return
        try:
            async with get_sessionmaker()() as s3:
                s3.add(
                    ChatRecord(
                        device_id=self.device_id,
                        machine_name=self.machine_name,
                        user_name=self.user_name,
                        conversation_id=self.conversation_id,
                        scene=self.a.scene,
                        model=self.target.display_name,
                        user_content=chat_archive.clip(self.user_text),
                        assistant_content=chat_archive.clip(answer),
                        attachments=self.attachments,
                        prompt_tokens=max(0, prompt),
                        completion_tokens=max(0, completion),
                    )
                )
                await s3.commit()
        except Exception:  # noqa: BLE001  存档失败不能让用户的对话失败
            log.warning("归档聊天记录失败 device=%s", self.device_id, exc_info=True)

    async def save_usage(self, prompt: int, completion: int, cached: int = 0, answer_chars: int | None = None) -> None:
        """用量记在服务端自己解析出来的数字上，和客户端上报无关。

        上游没报用量（中途断开、员工点停止、上游不发 usage）时不能当 0：上游照样按 token 收了钱，
        每日额度却不涨（审计 G-02）。这时按字符估算（和子任务预算同一套 estimate），只记进额度和统计。
        """
        a = self.a
        # OpenTelemetry：一次成功的模型调用（只有用量和耗时，没有内容）。流式在流结束时才到这里，耗时含生成时间
        telemetry.model_call(device=self.telemetry_device, scene=a.scene, purpose=a.purpose, model=self.target.display_name,
                             start_ns=self.started_ns, status=200, prompt=prompt, completion=completion, cached=cached,
                             conversation_id=self.conversation_id, subtask=bool(a.subtask_id))
        if prompt <= 0 and completion <= 0:
            if answer_chars is None:
                return
            prompt, completion, _ = subtask_store.estimate(0, 0, a.request_chars, answer_chars)
            cached = 0
            log.info("上游没报用量，按字符估算 device=%s scene=%s prompt≈%s completion≈%s",
                     self.device_id, a.usage_scene, prompt, completion)
            if prompt <= 0 and completion <= 0:
                return
        try:
            async with get_sessionmaker()() as s2:
                await usage_store.record(s2, self.device_id, a.usage_scene, prompt, completion,
                                         model_id=self.target.model_id, model_name=self.target.display_name, cached=cached,
                                         purpose=a.purpose, conversation_id=self.conversation_id)
        except Exception:  # noqa: BLE001  统计失败不能影响对话
            log.warning("记录用量失败 device=%s", self.device_id, exc_info=True)

    async def save_subtask(self, prompt: int, completion: int, answer_chars: int, cached: int = 0) -> None:
        """用量累加到子任务上，预算靠它。上游没给用量就估算。失败绝不能影响对话本身。

        和员工端的任务预算同一个口径：输入里命中缓存的部分按一成计（每调一次都要重发整段上下文，
        前面没变的部分上游按缓存价收费）。每日额度、用量统计照旧按原始用量记（save_usage）。
        """
        subtask_id = self.a.subtask_id
        if not subtask_id:
            return
        try:
            prompt = subtask_store.budget_prompt(prompt, cached)
            p, c, estimated = subtask_store.estimate(prompt, completion, self.a.subtask_prompt_chars, answer_chars)
            async with get_sessionmaker()() as s4:
                await subtask_store.add_usage(s4, subtask_id, p, c, estimated)
        except Exception:  # noqa: BLE001  统计失败不能影响对话
            log.warning("记录子任务用量失败 device=%s subtask=%s", self.device_id, subtask_id, exc_info=True)
