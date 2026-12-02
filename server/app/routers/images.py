"""生图（docs/image-generation.md）：员工端 → 这里 → 百炼等上游。模型和密钥只在服务端。"""

from __future__ import annotations

import base64
import logging

from fastapi import APIRouter, Depends, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import require_device
from ..models import AuditLog, Device
from ..services import device_security, dlp, dlp_store, image_gen, model_router, usage_store

log = logging.getLogger("flyknit.images")
router = APIRouter(prefix="/api/v1", tags=["images"])


class GenerateIn(BaseModel):
    prompt: str = Field(max_length=4000)
    negative_prompt: str = Field(default="", max_length=2000)
    #: square / landscape / portrait；改图时 keep（默认）= 按原图尺寸
    shape: str = "square"
    #: 改图：参考图（base64，1–3 张，单张 ≤ 10 MB）。有参考图就走「AI 改图」场景
    images: list[str] = Field(default_factory=list, max_length=image_gen.MAX_REFERENCES)
    n: int = Field(default=1, ge=1, le=image_gen.MAX_N)
    conversation_id: str = Field(default="", max_length=64)
    task_id: str = Field(default="", max_length=40)


def _error(status: int, message: str, kind: str) -> JSONResponse:
    return JSONResponse({"error": {"message": message, "type": kind}}, status_code=status)


def _value(security: dict, key: str, default):
    item = security.get(key)
    value = item.get("value") if isinstance(item, dict) else item
    return default if value is None else value


async def build_target(session: AsyncSession, scene: str = "image") -> image_gen.ImageTarget:
    target = (await model_router.resolve(session, scene))[0]
    extra = target.extra_body or {}
    return image_gen.ImageTarget(
        model=target.upstream_model,
        base_url=target.url.rsplit("/chat/completions", 1)[0],
        api_key=target.api_key,
        display_name=target.display_name,
        api=str(extra.get("image_api") or "auto"),
        parameters=extra.get("image_parameters") if isinstance(extra.get("image_parameters"), dict) else None,
    )


async def edit_target(session: AsyncSession) -> image_gen.ImageTarget | None:
    """改图用哪个模型：「AI 改图」场景配了就用它；没配但「AI 生图」的模型本身能改图（wan2.6-image 等）也行。"""
    try:
        return await build_target(session, "image_edit")
    except model_router.NoRouteError:
        pass
    try:
        target = await build_target(session, "image")
    except model_router.NoRouteError:
        return None
    return target if image_gen.can_edit(target) else None


@router.get("/images/status")
async def image_status(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """员工端问：这台电脑能不能生图、今天还能生成几张。"""
    security = await device_security.effective_for(session, device)
    enabled = bool(_value(security, "image_generation", False))
    try:
        target = await build_target(session) if enabled else None
    except model_router.NoRouteError:
        target = None
    editor = await edit_target(session) if enabled else None
    limit = int(_value(security, "image_daily_limit", 20))
    used = await usage_store.requests_today(session, device.id, "image")
    return {"enabled": enabled and target is not None, "switch": enabled, "configured": target is not None,
            "edit_enabled": editor is not None, "edit_model": editor.display_name if editor else "",
            "daily_limit": limit, "used_today": used, "remaining": max(0, limit - used),
            "model": target.display_name if target else ""}


@router.post("/images/generate")
async def generate_image(body: GenerateIn, request: Request, device: Device = Depends(require_device),
                         session: AsyncSession = Depends(get_session)):
    security = await device_security.effective_for(session, device)
    if not _value(security, "image_generation", False):
        return _error(403, "AI 生图没有打开，请联系 IT 在安全中心打开「AI 生图」", "image_disabled")
    editing = bool(body.images)
    if editing:
        target = await edit_target(session)
        if target is None:
            return _error(503, "还没有配置改图模型，请联系 IT 在「模型路由」给「AI 改图」选一个模型（如百炼 qwen-image-edit-plus）",
                          "image_not_configured")
    else:
        try:
            target = await build_target(session)
        except model_router.NoRouteError:
            return _error(503, "还没有配置生图模型，请联系 IT 在「模型路由」给「生图」选一个模型", "image_not_configured")
    try:
        references = [image_gen.reference_uri(_b64(x)) for x in body.images]
    except image_gen.ImageGenError as exc:
        return _error(exc.status, exc.args[0], exc.kind)

    # 每台电脑每天最多几张（按要的张数先占，生成失败的退回）
    limit = int(_value(security, "image_daily_limit", 20))
    used = await usage_store.requests_today(session, device.id, "image")
    if used + body.n > limit:
        left = max(0, limit - used)
        return _error(429, f"今天生图的次数快用完了（每天最多 {limit} 张，还剩 {left} 张）。明天再来，或者联系 IT 调高",
                      "quota_exceeded")

    # 数据脱敏：描述里的姓名、手机号、合约号……照样不出公司（换成代号，图里不需要原值）
    policy = await dlp_store.policy_for(session, device)
    prompt, negative = body.prompt, body.negative_prompt
    if policy.enabled:
        (prompt, negative), _vault = dlp.protect_texts([prompt, negative], policy)

    try:
        result = await image_gen.generate(request.app.state.http, target, prompt, negative=negative,
                                          shape=body.shape if not editing or body.shape != "square" else "keep",
                                          n=body.n, references=references)
    except image_gen.ImageGenError as exc:
        _audit(session, device, body, "error", exc.args[0])
        await session.commit()
        return _error(exc.status, exc.args[0], exc.kind)

    await usage_store.record_requests(session, device.id, "image", len(result.images))
    _audit(session, device, body, "ok", f"{'改图' if editing else '生成'} {len(result.images)} 张（{result.model}"
                                        f"{'，参考图 ' + str(len(body.images)) + ' 张' if editing else '，' + body.shape}）")
    await session.commit()
    log.info("生图 device=%s model=%s n=%s ok=%s", device.id, result.model, body.n, len(result.images))
    return {
        "model": result.model,
        "note": result.note,
        "images": [{"mime": img.mime, "data": base64.b64encode(img.data).decode("ascii")} for img in result.images],
    }


def _b64(value: str) -> bytes:
    """员工端发来的 base64（也认 data:...;base64, 开头的）。解不开按空图处理（后面会报「参考图是空的」）。"""
    raw = value.split(",", 1)[1] if value.startswith("data:") and "," in value else value
    try:
        return base64.b64decode(raw, validate=True)
    except (ValueError, base64.binascii.Error):
        return b""


def _audit(session: AsyncSession, device: Device, body: GenerateIn, status: str, summary: str) -> None:
    """每次生成记一条审计。描述放 arguments（和聊天内容同一档权限才能看），摘要里只有张数和模型。"""
    import json

    session.add(AuditLog(
        device_id=device.id, machine_name=device.machine_name, user_name=device.user_name,
        conversation_id=body.conversation_id, tool_name="image.generate",
        arguments=json.dumps({"prompt": body.prompt[:2000], "shape": body.shape, "n": body.n, "references": len(body.images)},
                             ensure_ascii=False),
        scene="image", risk="auto", decision="auto", status=status, summary=summary[:500], task_id=body.task_id,
    ))
