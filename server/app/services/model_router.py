"""根据场景选择模型，并把请求转发到上游 OpenAI 兼容接口。"""

import logging
import re
from dataclasses import dataclass

import httpx
from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession
from sqlalchemy.orm import joinedload

from ..crypto import decrypt
from ..models import ModelConfig, RouteRule
from ..schemas import SCENES

log = logging.getLogger("flyknit.router")

# 这些状态码视为“上游不可用”，会切换到备用模型
RETRYABLE_STATUS = {408, 429, 500, 502, 503, 504}

# 向量、语音、图像生成等非对话模型（按上游模型名判断）：可以配到场景路由，但不出现在员工端的对话模型列表里
NON_CHAT_MODEL = re.compile(
    r"embed|rerank|tts|asr|whisper|audio|speech|paraformer|sensevoice|cosyvoice|sambert|wanx|wan2|image|flux"
    r"|stable-diffusion|video|realtime|ocr|moderation|livetranslate|captioner|character",
    re.I,
)


@dataclass(frozen=True)
class Target:
    model_id: int
    display_name: str
    upstream_model: str
    url: str
    api_key: str
    extra_body: dict
    supports_vision: bool
    context_length: int = 131072
    thinking_param: str = "enable_thinking"
    reasoning_echo: str = "auto"
    prompt_cache: str = "auto"


class NoRouteError(Exception):
    pass


def _to_target(m: ModelConfig) -> Target | None:
    """密钥解不开（FLYKNIT_SECRET_KEY 改过）就返回 None，调用方跳过这个模型。"""
    base = m.provider.base_url.rstrip("/")
    try:
        api_key = decrypt(m.provider.api_key_enc)
    except ValueError:
        log.error("模型提供方「%s」(#%s) 的密钥无法解密，已跳过；请在管理后台重新填写", m.provider.name, m.provider.id)
        return None
    return Target(
        model_id=m.id,
        display_name=m.name,
        upstream_model=m.model,
        url=f"{base}/chat/completions",
        api_key=api_key,
        extra_body=dict(m.extra_body or {}),
        supports_vision=m.supports_vision,
        context_length=m.context_length or 131072,
        thinking_param=m.thinking_param or "enable_thinking",
        reasoning_echo=m.reasoning_echo or "auto",
        prompt_cache=m.prompt_cache or "auto",
    )


def _usable(m: ModelConfig | None) -> bool:
    return m is not None and m.enabled and m.provider.enabled


async def load_model(session: AsyncSession, model_id: int | None) -> ModelConfig | None:
    if model_id is None:
        return None
    return await session.scalar(
        select(ModelConfig).options(joinedload(ModelConfig.provider)).where(ModelConfig.id == model_id)
    )


def has_image(messages: list) -> bool:
    for msg in messages or []:
        content = msg.get("content") if isinstance(msg, dict) else None
        if isinstance(content, list):
            for part in content:
                if isinstance(part, dict) and part.get("type") == "image_url":
                    return True
    return False


# 手机端默认优先：快模型。名字或上游型号对得上就用它，避免路由到会长时间思考的大模型
PREFERRED_MOBILE = re.compile(r"deepseek-v4\.?1-flash|deepseek.*flash", re.I)


async def list_chat_models(session: AsyncSession) -> list[ModelConfig]:
    """员工 / 手机可选的对话模型（启用、非向量语音类）。"""
    rows = (
        await session.scalars(
            select(ModelConfig).options(joinedload(ModelConfig.provider)).order_by(ModelConfig.provider_id, ModelConfig.name)
        )
    ).unique().all()
    return [m for m in rows if _usable(m) and not NON_CHAT_MODEL.search(m.model)]


async def prefer_mobile(session: AsyncSession, scene: str, model_id: int | None = None) -> list[Target]:
    """手机选模型：指定了就用指定的；否则优先 deepseek flash，再退回场景路由。"""
    if model_id is not None:
        return await resolve(session, scene, model_id)
    for m in await list_chat_models(session):
        if PREFERRED_MOBILE.search(m.model) or PREFERRED_MOBILE.search(m.name):
            return await resolve(session, scene, m.id)
    return await resolve(session, scene)


#: 员工看不到结果、只是给主任务打下手的调用（用途见 usage_store.PURPOSES）：IT 配了「后台整理」场景就改走那里（便宜模型）
BACKGROUND_PURPOSES = frozenset({"compact", "session_memory", "reflect", "memory", "watchdog", "router"})


def estimate_tokens(body: dict) -> int:
    """粗估请求有多少 token（中文一个字约一个 token，英文约四个字母一个）：按字符数 / 2 取个偏大的数，再加上要生成的。"""
    chars = 0
    for m in body.get("messages") or []:
        content = m.get("content") if isinstance(m, dict) else None
        if isinstance(content, str):
            chars += len(content)
        elif isinstance(content, list):
            chars += sum(len(p.get("text") or "") for p in content if isinstance(p, dict))
    out = body.get("max_tokens")
    return chars // 2 + (out if isinstance(out, int) and out > 0 else 2048)


async def background_route(session: AsyncSession, purpose: str, body: dict) -> list[Target] | None:
    """
    压缩、复盘、整理记忆、看门狗、调度这类后台调用：IT 在「场景路由」里给「后台整理」配了模型，就走那里。
    没配、请求带工具或图片、请求比那个模型的上下文还长：返回 None，照原来的路由走（不能因为省钱把压缩做坏）。
    """
    if purpose not in BACKGROUND_PURPOSES or body.get("tools") or has_image(body.get("messages") or []):
        return None
    try:
        targets = await resolve(session, "background")
    except NoRouteError:
        return None
    need = estimate_tokens(body)
    fit = [t for t in targets if need <= t.context_length * 0.9]
    return fit or None


async def resolve(session: AsyncSession, scene: str, model_id: int | None = None) -> list[Target]:
    """返回按优先级排列的候选模型（主模型、备用模型）。chat 场景未配置时回退到 agent，反之亦然。

    model_id：用户在客户端选择的模型，可用时排在最前，场景配置的模型作为备用。
    """
    if scene not in SCENES:
        raise NoRouteError(f"未知场景：{scene}")

    if model_id is not None:
        chosen = await load_model(session, model_id)
        first = _to_target(chosen) if _usable(chosen) else None
        if first is not None:
            targets = [first]
            try:
                for t in await resolve(session, scene):
                    if t.model_id != chosen.id and len(targets) < 2:
                        targets.append(t)
            except NoRouteError:
                pass
            return targets

    order = [scene]
    if scene in ("translate", "title", "vision"):
        order.append("chat")
    if scene == "chat":
        order.append("agent")
    if scene in ("code", "guard"):
        # AI 审核员（自动审核）没单独配模型时用「任务」的模型
        order.append("agent")
    # background 不回退：没配就由调用方照原来的场景走（见 background_route）
    if scene in ("agent", "code", "guard"):
        order.append("chat")

    for s in order:
        rule = await session.get(RouteRule, s)
        if rule is None:
            continue
        targets: list[Target] = []
        for mid in (rule.model_id, rule.fallback_model_id):
            m = await load_model(session, mid)
            if _usable(m) and (t := _to_target(m)) is not None:
                targets.append(t)
        if targets:
            return targets
    raise NoRouteError(f"场景 {scene} 尚未配置可用模型，请在管理后台配置路由")


def adapt_thinking(out: dict, style: str) -> None:
    """把客户端统一发的 enable_thinking 换成这个模型认的写法（就地修改）。客户端没发就不动，按模型的 extra_body 默认。"""
    if "enable_thinking" not in out or style == "enable_thinking":
        return
    on = bool(out.pop("enable_thinking"))
    if style == "thinking":
        out["thinking"] = {"type": "enabled" if on else "disabled"}
    elif style == "chat_template_kwargs":
        kwargs = out.get("chat_template_kwargs")
        out["chat_template_kwargs"] = {**(kwargs if isinstance(kwargs, dict) else {}), "enable_thinking": on}
    # none：去掉就行


def strip_reasoning(messages):
    """去掉历史消息里的 reasoning_content（返回新列表，不改调用方的原始请求——归档还要用）。"""
    if not isinstance(messages, list):
        return messages
    return [
        {k: v for k, v in m.items() if k != "reasoning_content"} if isinstance(m, dict) and "reasoning_content" in m else m
        for m in messages
    ]


CACHE_MARK = {"type": "ephemeral"}


def _with_cache_mark(message: dict) -> dict:
    """给一条消息的正文加 cache_control（返回新的消息）。字符串正文换成一段 text；已经是分段的，标在最后一段文字上。"""
    content = message.get("content")
    if isinstance(content, str):
        if not content:
            return message
        return {**message, "content": [{"type": "text", "text": content, "cache_control": CACHE_MARK}]}
    if isinstance(content, list):
        parts = list(content)
        for i in range(len(parts) - 1, -1, -1):
            part = parts[i]
            if isinstance(part, dict) and part.get("type") == "text":
                parts[i] = {**part, "cache_control": CACHE_MARK}
                return {**message, "content": parts}
    return message


def mark_prompt_cache(messages):
    """
    要手动标记才缓存的模型（千问部分模型、Claude 这类）：给系统提示和最后一条消息加 cache_control。

    客户端已经保证「系统提示 + 历史」每一步都一样、只在后面追加。标在最后一条上，这次请求就把到这里为止的内容
    存进缓存，下一步的请求开头一样，就能命中；系统提示单独标一次，换了话题也能命中这一段。
    返回新列表，不改调用方的原始请求（归档还要用）。
    """
    if not isinstance(messages, list) or not messages:
        return messages
    out = list(messages)
    system = next((i for i, m in enumerate(out) if isinstance(m, dict) and m.get("role") == "system"), None)
    if system is not None:
        out[system] = _with_cache_mark(out[system])
    last = len(out) - 1
    if last != system and isinstance(out[last], dict):
        out[last] = _with_cache_mark(out[last])
    return out


def build_body(body: dict, target: Target) -> dict:
    # flyknit_* 都是给网关自己看的（选模型、子任务 ID……），上游不认，有的还会因为多出来的字段报 400
    out = {k: v for k, v in body.items() if k != "scene" and not k.startswith("flyknit_")}
    adapt_thinking(out, target.thinking_param)
    if target.reasoning_echo == "strip" and "messages" in out:
        out["messages"] = strip_reasoning(out["messages"])
    if target.prompt_cache == "mark" and "messages" in out:
        out["messages"] = mark_prompt_cache(out["messages"])
    for k, v in target.extra_body.items():
        out.setdefault(k, v)
    out["model"] = target.upstream_model
    return out


def embeddings_url(target: Target) -> str:
    """同一个服务的 /embeddings 地址（Target.url 是 /chat/completions）。"""
    return target.url.removesuffix("/chat/completions") + "/embeddings"


def headers_for(target: Target) -> dict:
    # 不让上游压缩：流式回答是一边生成一边转给员工端的，压缩的 SSE 要攒够一块才吐（字一卡一卡），
    # 而且转发时一旦漏了解压，员工端收到的就是乱码、显示「回答被中断了」（DeepSeek 官方接口会压缩）
    h = {"Content-Type": "application/json", "Accept-Encoding": "identity"}
    if target.api_key:
        h["Authorization"] = f"Bearer {target.api_key}"
    return h


async def open_upstream(
    client: httpx.AsyncClient, targets: list[Target], body: dict
) -> tuple[httpx.Response, Target]:
    """依次尝试候选模型，返回第一个可用的（已开始的）流式响应。

    只有在尚未收到任何输出时才会切换备用模型，因此不会出现半截回答拼接的问题。
    """
    last_error: Exception | None = None
    for i, target in enumerate(targets):
        is_last = i == len(targets) - 1
        req = client.build_request("POST", target.url, json=build_body(body, target), headers=headers_for(target))
        try:
            resp = await client.send(req, stream=True)
        except httpx.TransportError as exc:
            last_error = exc
            continue
        if resp.status_code in RETRYABLE_STATUS and not is_last:
            await resp.aclose()
            continue
        return resp, target
    raise UpstreamUnavailable(str(last_error) if last_error else "上游模型不可用")


class UpstreamUnavailable(Exception):
    pass
