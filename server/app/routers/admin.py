import base64
import logging
"""管理后台接口。所有请求需带 Authorization: Bearer <FLYKNIT_ADMIN_TOKEN>。"""

import csv
import io
import ipaddress
import re
import time
from datetime import date, datetime, time as dtime, timedelta, timezone
from pathlib import Path

import httpx
from fastapi import APIRouter, Depends, File, HTTPException, Query, Request, UploadFile, status
from fastapi.responses import StreamingResponse
from sqlalchemy import desc, select
from sqlalchemy.ext.asyncio import AsyncSession
from sqlalchemy.orm import joinedload

from ..config import get_settings
from ..crypto import decrypt, encrypt, mask
from ..db import get_session, get_sessionmaker
from ..deps import admin_name, chat_reader_or_none, require_admin, require_owner
from ..models import (
    AdminAccess,
    AdminUser,
    AuditLog,
    Device,
    DevicePolicy,
    ModelConfig,
    Provider,
    RouteRule,
    SkillPackage,
)
from ..schemas import (
    LegalDocOut,
    LegalIn,
    SCENES,
    AuditOut,
    DeviceOut,
    DevicePatch,
    DevicePolicyIn,
    ModelIn,
    ModelOut,
    ModelPatch,
    ProviderIn,
    ProviderOut,
    ProviderPatch,
    RouteIn,
    SecurityDefaultsIn,
    RouteOut,
    DeviceQuotaIn,
    DeviceUsageOut,
    QuotaIn,
    QuotaOut,
    SkillCreateIn,
    SkillDraftIn,
    SkillDraftOut,
    SkillImportIn,
    SkillImportResult,
    SkillSourceBrowseIn,
    SkillOut,
    AdminSkillOut,
    SkillPatch,
    SkillSourceIn,
    SkillSourceOut,
    SmbIn,
    SmbOut,
    SyncResult,
)
from ..services import config_events, skill_market, department_store, device_identity, device_security, expert_registry, legal_store, security_settings, settings_store, skill_author, skill_library, skill_sources, tts, usage_store
from ..services.model_router import NON_CHAT_MODEL, Target, build_body, headers_for

log = logging.getLogger("flyknit.admin")
router = APIRouter(prefix="/api/v1/admin", tags=["admin"], dependencies=[Depends(require_admin)])


#: 密钥解不开时列表里显示这句，别让整个提供方列表 500
UNDECRYPTABLE_KEY = "（密钥无法解密，请重新填写）"


def _provider_out(p: Provider) -> ProviderOut:
    try:
        masked = mask(decrypt(p.api_key_enc))
    except ValueError:
        masked = UNDECRYPTABLE_KEY
    return ProviderOut(
        id=p.id,
        name=p.name,
        base_url=p.base_url,
        api_key_masked=masked,
        enabled=p.enabled,
        created_at=p.created_at,
    )


async def _get_or_404(session: AsyncSession, model, key):
    obj = await session.get(model, key)
    if obj is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "记录不存在")
    return obj


# ---------- 模型提供方 ----------
@router.get("/providers", response_model=list[ProviderOut])
async def list_providers(session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(Provider).order_by(Provider.id))).all()
    return [_provider_out(p) for p in rows]


@router.post("/providers", response_model=ProviderOut, status_code=201)
async def create_provider(data: ProviderIn, session: AsyncSession = Depends(get_session)):
    p = Provider(
        name=data.name,
        base_url=str(data.base_url).rstrip("/"),
        api_key_enc=encrypt(data.api_key) if data.api_key else "",
        enabled=data.enabled,
    )
    session.add(p)
    await session.commit()
    return _provider_out(p)


@router.patch("/providers/{provider_id}", response_model=ProviderOut)
async def update_provider(provider_id: int, data: ProviderPatch, session: AsyncSession = Depends(get_session)):
    p = await _get_or_404(session, Provider, provider_id)
    if data.name is not None:
        p.name = data.name
    if data.base_url is not None:
        p.base_url = str(data.base_url).rstrip("/")
    if data.api_key is not None:
        p.api_key_enc = encrypt(data.api_key) if data.api_key else ""
    if data.enabled is not None:
        p.enabled = data.enabled
    await session.commit()
    return _provider_out(p)


@router.delete("/providers/{provider_id}", status_code=204)
async def delete_provider(provider_id: int, session: AsyncSession = Depends(get_session)):
    p = await _get_or_404(session, Provider, provider_id)
    await session.delete(p)
    await session.commit()


# 同步模型时默认只排除带日期的快照版本（如 qwen3.8-max-0902、qwen-plus-2025-12-01），只保留主版本
DEFAULT_SYNC_EXCLUDE = r"-\d{4}-\d{2}-\d{2}$|-\d{4}$"


@router.post("/providers/{provider_id}/sync-models", response_model=SyncResult)
async def sync_models(
    provider_id: int,
    request: Request,
    include: str = "",
    exclude: str = DEFAULT_SYNC_EXCLUDE,
    session: AsyncSession = Depends(get_session),
):
    """从提供方的 /models 接口拉取模型列表，新增的模型默认启用，已存在的保持不变。"""
    p = await _get_or_404(session, Provider, provider_id)
    try:
        key = decrypt(p.api_key_enc)
    except ValueError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "该提供方的密钥无法解密，请重新填写") from exc
    headers = {"Authorization": f"Bearer {key}"} if key else {}
    try:
        resp = await request.app.state.http.get(f"{p.base_url.rstrip('/')}/models", headers=headers, timeout=30)
    except httpx.HTTPError as exc:
        raise HTTPException(status.HTTP_502_BAD_GATEWAY, f"无法访问模型列表：{exc}") from exc
    if resp.status_code >= 400:
        raise HTTPException(status.HTTP_502_BAD_GATEWAY, f"模型列表接口返回 {resp.status_code}：{resp.text[:300]}")
    try:
        data = resp.json()
    except ValueError as exc:
        raise HTTPException(status.HTTP_502_BAD_GATEWAY, "模型服务返回的不是 JSON") from exc
    items = data.get("data") if isinstance(data, dict) else None
    ids = sorted({str(item.get("id")) for item in items or [] if isinstance(item, dict) and item.get("id")})

    try:
        inc = re.compile(include, re.I) if include else None
        exc_re = re.compile(exclude, re.I) if exclude else None
    except re.error as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"筛选正则无效：{exc}") from exc
    existing = set((await session.scalars(select(ModelConfig.model).where(ModelConfig.provider_id == p.id))).all())
    added, skipped = [], 0
    for model_id in ids:
        if (inc and not inc.search(model_id)) or (exc_re and exc_re.search(model_id)):
            skipped += 1
            continue
        if model_id in existing:
            continue
        lowered = model_id.lower()
        session.add(
            ModelConfig(
                provider_id=p.id,
                name=model_id,
                model=model_id,
                supports_tools=not NON_CHAT_MODEL.search(model_id),
                supports_vision="vl" in lowered or "omni" in lowered or "qvq" in lowered,
            )
        )
        added.append(model_id)
    await session.commit()
    return SyncResult(total=len(ids), added=added, skipped=skipped)


# ---------- 模型 ----------
@router.get("/models", response_model=list[ModelOut])
async def list_models(session: AsyncSession = Depends(get_session)):
    return (await session.scalars(select(ModelConfig).order_by(ModelConfig.id))).unique().all()


@router.post("/models", response_model=ModelOut, status_code=201)
async def create_model(data: ModelIn, session: AsyncSession = Depends(get_session)):
    await _get_or_404(session, Provider, data.provider_id)
    m = ModelConfig(**data.model_dump())
    session.add(m)
    await session.commit()
    return m


@router.patch("/models/{model_id}", response_model=ModelOut)
async def update_model(model_id: int, data: ModelPatch, session: AsyncSession = Depends(get_session)):
    m = await _get_or_404(session, ModelConfig, model_id)
    for k, v in data.model_dump(exclude_none=True).items():
        setattr(m, k, v)
    await session.commit()
    return m


@router.delete("/models/{model_id}", status_code=204)
async def delete_model(model_id: int, session: AsyncSession = Depends(get_session)):
    m = await _get_or_404(session, ModelConfig, model_id)
    await session.delete(m)
    await session.commit()


@router.post("/models/{model_id}/test")
async def test_model(model_id: int, request: Request, session: AsyncSession = Depends(get_session)):
    """向模型发一条简短请求，检查连通性和耗时。"""
    m = await session.scalar(
        select(ModelConfig).options(joinedload(ModelConfig.provider)).where(ModelConfig.id == model_id)
    )
    if m is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "记录不存在")
    try:
        api_key = decrypt(m.provider.api_key_enc)
    except ValueError:
        return {"ok": False, "error": "该提供方的密钥无法解密，请重新填写"}
    target = Target(
        model_id=m.id,
        display_name=m.name,
        upstream_model=m.model,
        url=f"{m.provider.base_url.rstrip('/')}/chat/completions",
        api_key=api_key,
        extra_body=dict(m.extra_body or {}),
        supports_vision=m.supports_vision,
        thinking_param=m.thinking_param or "enable_thinking",
        reasoning_echo=m.reasoning_echo or "auto",
        prompt_cache=m.prompt_cache or "auto",
    )
    if await _is_tts_model(session, m):
        return await _test_tts(request, target)
    body = build_body({"messages": [{"role": "user", "content": "ping"}], "max_tokens": 8}, target)
    started = time.perf_counter()
    try:
        resp = await request.app.state.http.post(target.url, json=body, headers=headers_for(target), timeout=60)
    except httpx.HTTPError as exc:
        return {"ok": False, "error": str(exc)}
    elapsed = round((time.perf_counter() - started) * 1000)
    if resp.status_code >= 400:
        return {"ok": False, "status": resp.status_code, "error": resp.text[:500], "elapsed_ms": elapsed}
    return {"ok": True, "status": resp.status_code, "elapsed_ms": elapsed}


_TTS_NAME = re.compile(r"tts|cosyvoice|sambert", re.IGNORECASE)


async def _is_tts_model(session: AsyncSession, m: ModelConfig) -> bool:
    """语音合成模型不能拿对话请求测（一定报错，或者通了也不代表能念）：配在「朗读」场景上的、名字像 TTS 的按朗读测。"""
    r = await session.get(RouteRule, "tts")
    if r is not None and m.id in (r.model_id, r.fallback_model_id):
        return True
    return bool(_TTS_NAME.search(m.model or ""))


async def _test_tts(request: Request, target: Target) -> dict:
    """真的合成一句话：和员工端朗读走同一段代码（音色、协议、额外参数都一样），能念才算通。"""
    from ..services.speech_targets import tts_target_from

    t = tts_target_from(target)
    langs = [lang for lang in ("zh", "en", "vi") if t.voice_for(lang)]
    if not langs:
        return {
            "ok": False,
            "kind": "tts",
            "error": '这个语音模型没有配音色，员工端会一直用电脑自带的声音。请在模型的「额外参数」里写 tts_voices，例如 {"tts_voices": {"zh": "音色名"}}',
        }
    lang = langs[0]
    sample = {"zh": "你好，我是 FlyknitBuddy，这是朗读测试。", "en": "Hello, this is a FlyknitBuddy read-aloud test.", "vi": "Xin chào, đây là thử nghiệm đọc to."}[lang]
    started = time.perf_counter()
    try:
        audio = await tts.synthesize(request.app.state.http, t, sample, lang)
    except tts.TtsError as exc:
        return {"ok": False, "kind": "tts", "error": exc.args[0], "languages": langs}
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "kind": "tts", "error": str(exc)[:300], "languages": langs}
    elapsed = round((time.perf_counter() - started) * 1000)
    return {
        "ok": True,
        "kind": "tts",
        "elapsed_ms": elapsed,
        "languages": langs,
        "mime": audio.mime,
        "audio": base64.b64encode(audio.data).decode(),
    }


# ---------- 场景路由 ----------
@router.get("/routes", response_model=list[RouteOut])
async def list_routes(session: AsyncSession = Depends(get_session)):
    out = []
    for scene in SCENES:
        r = await session.get(RouteRule, scene)
        out.append(
            RouteOut(
                scene=scene,
                model_id=r.model_id if r else None,
                fallback_model_id=r.fallback_model_id if r else None,
            )
        )
    return out


@router.put("/routes/{scene}", response_model=RouteOut)
async def set_route(scene: str, data: RouteIn, session: AsyncSession = Depends(get_session)):
    if scene not in SCENES:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"场景必须是 {', '.join(SCENES)} 之一")
    for mid in (data.model_id, data.fallback_model_id):
        if mid is not None:
            await _get_or_404(session, ModelConfig, mid)
    r = await session.get(RouteRule, scene)
    if r is None:
        r = RouteRule(scene=scene)
        session.add(r)
    r.model_id = data.model_id
    r.fallback_model_id = data.fallback_model_id
    await session.commit()
    return RouteOut(scene=scene, model_id=r.model_id, fallback_model_id=r.fallback_model_id)


# ---------- 命令策略 ----------
@router.get("/policy")
async def get_policy(session: AsyncSession = Depends(get_session)):
    return await settings_store.get_policy(session)


_DOMAIN = re.compile(r"^(\*|(\*\.)?[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*)$")


_APP_NAME = re.compile(r"^[A-Za-z0-9_.\- ]{1,80}$")


def _normalize_app(raw: object) -> str:
    """程序白名单的一项：只留进程名（去掉路径），统一小写、补上 .exe；不像进程名的返回空。"""
    if not isinstance(raw, str):
        return ""
    name = raw.strip().replace("/", "\\").split("\\")[-1].strip().lower()
    if name and not name.endswith(".exe"):
        name += ".exe"
    return name if _APP_NAME.match(name) and name != ".exe" else ""


def _normalize_domain(raw: str) -> str:
    """管理员多半会直接粘网址进来，把协议、路径、端口剥掉只留主机名。"""
    text = str(raw).strip().lower()
    text = re.sub(r"^[a-z][a-z0-9+.-]*://", "", text)
    text = re.split(r"[/?#]", text, maxsplit=1)[0]
    text = text.rsplit("@", 1)[-1].split(":", 1)[0]
    return text.rstrip(".")


_HOSTNAME = re.compile(r"^(\*\.|\.)?[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$")


def _normalize_confirm_host(raw) -> str:
    """浏览器「打开前要确认」的地址：主机名、后缀、IPv4、IPv4 网段。不合法返回空串。"""
    text = str(raw).strip().lower()
    if "/" in text and re.fullmatch(r"[0-9./]+", text):
        try:
            return str(ipaddress.IPv4Network(text, strict=False))
        except ValueError:
            return ""
    text = _normalize_domain(text)
    try:
        return str(ipaddress.IPv4Address(text))
    except ValueError:
        pass
    return text if _HOSTNAME.match(text) and text not in ("*", ".") else ""


@router.put("/policy")
async def put_policy(policy: dict, session: AsyncSession = Depends(get_session)):
    patterns = policy.get("blocked_patterns", [])
    if not isinstance(patterns, list) or not all(isinstance(p, str) for p in patterns):
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "blocked_patterns 必须是字符串列表")
    for pattern in patterns:
        try:
            re.compile(pattern)
        except re.error as exc:
            raise HTTPException(status.HTTP_400_BAD_REQUEST, f"正则无效：{pattern}（{exc}）") from exc
    if "allowed_domains" in policy:
        if not isinstance(policy["allowed_domains"], list):
            raise HTTPException(status.HTTP_400_BAD_REQUEST, "allowed_domains 必须是域名列表")
        domains: list[str] = []
        for raw in policy["allowed_domains"]:
            domain = _normalize_domain(raw)
            if not _DOMAIN.match(domain):
                raise HTTPException(status.HTTP_400_BAD_REQUEST, f"域名无效：{raw}")
            if domain not in domains:
                domains.append(domain)
        policy["allowed_domains"] = domains
    if "desktop_apps" in policy:
        if not isinstance(policy["desktop_apps"], list):
            raise HTTPException(status.HTTP_400_BAD_REQUEST, "desktop_apps 必须是程序名列表")
        apps: list[str] = []
        for raw in policy["desktop_apps"]:
            name = _normalize_app(raw)
            if not name:
                raise HTTPException(status.HTTP_400_BAD_REQUEST, f"程序名无效：{raw}（写进程名，如 erp.exe）")
            if name not in apps:
                apps.append(name)
        policy["desktop_apps"] = apps
    if "browser_confirm_hosts" in policy:
        if not isinstance(policy["browser_confirm_hosts"], list):
            raise HTTPException(status.HTTP_400_BAD_REQUEST, "browser_confirm_hosts 必须是地址列表")
        hosts: list[str] = []
        for raw in policy["browser_confirm_hosts"]:
            host = _normalize_confirm_host(raw)
            if not host:
                raise HTTPException(status.HTTP_400_BAD_REQUEST,
                                    f"地址无效：{raw}（写主机名 erp.corp、后缀 *.hr.corp、IP 或网段 10.8.0.0/16）")
            if host not in hosts:
                hosts.append(host)
        policy["browser_confirm_hosts"] = hosts
    if "allow_private_network" in policy:
        policy["allow_private_network"] = bool(policy["allow_private_network"])
    try:
        policy["version"] = int(policy.get("version") or 0) + 1
    except (TypeError, ValueError) as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "version 必须是整数") from exc
    await settings_store.set_value(session, settings_store.POLICY_KEY, policy)
    return policy


# ---------- SMB 服务账号 ----------
@router.get("/smb", response_model=SmbOut)
async def get_smb(session: AsyncSession = Depends(get_session)):
    v = await settings_store.get_value(session, settings_store.SMB_KEY, {})
    return SmbOut(
        domain=v.get("domain", ""),
        username=v.get("username", ""),
        password_set=bool(v.get("password_enc")),
        share_root=v.get("share_root", ""),
    )


@router.put("/smb", response_model=SmbOut)
async def put_smb(data: SmbIn, session: AsyncSession = Depends(get_session)):
    current = await settings_store.get_value(session, settings_store.SMB_KEY, {})
    value = {
        "domain": data.domain,
        "username": data.username,
        "share_root": data.share_root,
        "password_enc": encrypt(data.password) if data.password is not None else current.get("password_enc", ""),
    }
    await settings_store.set_value(session, settings_store.SMB_KEY, value)
    return SmbOut(
        domain=value["domain"],
        username=value["username"],
        password_set=bool(value["password_enc"]),
        share_root=value["share_root"],
    )


# ---------- 用量与配额 ----------
@router.get("/quota", response_model=QuotaOut)
async def get_quota(session: AsyncSession = Depends(get_session)):
    return await usage_store.get_quota(session)


@router.put("/quota", response_model=QuotaOut)
async def put_quota(data: QuotaIn, session: AsyncSession = Depends(get_session)):
    return await usage_store.set_quota(session, data.model_dump(exclude_none=True))


@router.get("/usage", response_model=list[DeviceUsageOut])
async def list_usage(days: int = Query(7, ge=1, le=90), session: AsyncSession = Depends(get_session)):
    return await usage_store.all_stats(session, days)


@router.put("/devices/{device_id}/quota", response_model=DeviceUsageOut)
async def put_device_quota(device_id: int, data: DeviceQuotaIn, session: AsyncSession = Depends(get_session)):
    """单独设置一台电脑的每日 token 上限（事情多的调高、基本不用的调低）。传 null 恢复跟全局走。"""
    d = await _get_or_404(session, Device, device_id)
    await usage_store.set_device_limit(session, d, data.daily_tokens)
    log.info("设备 %s（%s）每日上限改为 %s", d.id, d.machine_name, "跟全局" if d.daily_tokens is None else d.daily_tokens)
    row = next((u for u in await usage_store.all_stats(session, 7) if u["device_id"] == d.id), None)
    return row or {"device_id": d.id, "machine_name": d.machine_name, "user_name": d.user_name,
                   "daily_tokens": d.daily_tokens, "daily_limit": d.daily_tokens or 0, "disabled": d.disabled}


# ---------- 技能库 ----------
def _skill_dir() -> Path:
    return skill_library.storage_dir(Path(get_settings().data_dir))


def _save_packages(skills: list[skill_library.ParsedSkill], session: AsyncSession, origin: str, required: bool,
                   enabled: bool = True, category: str = "") -> list[str]:
    saved = []
    for s in skills:
        (_skill_dir() / f"{s.name}.zip").write_bytes(s.data)
        session.add(
            SkillPackage(
                name=s.name,
                description=s.description,
                version=s.version,
                author=s.author,
                origin=origin[:500],
                size=len(s.data),
                file_count=len(s.files),
                required=required and enabled,
                enabled=enabled,
                category=category,
            )
        )
        saved.append(s.name)
    return saved


async def _replace(session: AsyncSession, name: str) -> None:
    existing = await session.get(SkillPackage, name)
    if existing is not None:
        await session.delete(existing)
        await session.flush()


@router.get("/skills", response_model=list[AdminSkillOut])
async def list_skills(session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(SkillPackage).order_by(SkillPackage.name))).all()
    folder = _skill_dir()
    return [AdminSkillOut.model_validate(r).model_copy(update={"file_missing": not (folder / f"{r.name}.zip").exists()})
            for r in rows]


def _skill_source(source_id: str) -> dict:
    src = next((s for s in skill_sources.sources() if s["id"] == source_id), None)
    if src is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个推荐来源")
    return src


@router.get("/skills/sources")
async def list_skill_sources():
    """推荐技能来源（官方和知名的公开技能库），见 services/skill_sources.py。"""
    return skill_sources.sources()


@router.post("/skills/sources/browse")
async def browse_skill_source(data: SkillSourceBrowseIn, request: Request, session: AsyncSession = Depends(get_session)):
    """下载一个推荐来源，列出里面的技能（只看，不导入）：带不带脚本、库里是不是已经有同名的。"""
    src = _skill_source(data.source)
    try:
        content = await skill_library.download(request.app.state.http, src["url"])
        skills = skill_sources.parse(content, src.get("subdir", ""))
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    rows = (await session.scalars(select(SkillPackage).where(SkillPackage.name.in_([s.name for s in skills])))).all()
    return {"source": src, "skills": skill_sources.describe(skills, {r.name: r.origin for r in rows})}


@router.post("/skills/import", response_model=SkillImportResult)
async def import_skill(data: SkillImportIn, request: Request, session: AsyncSession = Depends(get_session)):
    """
    从 GitHub 页面链接或任意技能包 zip 的下载链接导入。一个仓库里有多个技能时全部导入。
    从推荐来源导入时（source）只看来源指定的目录，names 只导入勾选的几个，enabled=False 导入后先停用。
    """
    category = ""
    if data.source:
        src = _skill_source(data.source)
        url, origin = src["url"], src["url"] + (f"/tree/HEAD/{src['subdir']}" if src.get("subdir") else "")
        category = src.get("category", "") if src.get("category", "") in skill_market.CATEGORIES else ""
    else:
        url = origin = data.url.strip()
        if not url:
            raise HTTPException(status.HTTP_400_BAD_REQUEST, "请填写链接")
    try:
        content = await skill_library.download(request.app.state.http, url)
        if data.source:
            skills = skill_sources.parse(content, src.get("subdir", ""))
        else:
            skills = skill_library.filter_subdir(skill_library.parse_packages(content), skill_library.github_subdir(url))
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    if data.names is not None:
        wanted = set(data.names)
        skills = [s for s in skills if s.name in wanted]
        if not skills:
            raise HTTPException(status.HTTP_400_BAD_REQUEST, "没有选中要导入的技能")
    for s in skills:
        await _replace(session, s.name)
    saved = _save_packages(skills, session, origin, data.required, enabled=data.enabled, category=category)
    await session.commit()
    return SkillImportResult(imported=saved)


@router.post("/skills/upload", response_model=SkillImportResult)
async def upload_skill(
    file: UploadFile = File(...),
    required: bool = False,
    session: AsyncSession = Depends(get_session),
):
    """上传技能包 zip（离线环境用）。"""
    content = await file.read()
    if len(content) > skill_library.MAX_TOTAL_BYTES:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "文件过大")
    try:
        skills = skill_library.parse_packages(content)
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    for s in skills:
        await _replace(session, s.name)
    saved = _save_packages(skills, session, file.filename or "上传", required)
    await session.commit()
    return SkillImportResult(imported=saved)


def _read_zip(name: str) -> bytes:
    path = _skill_dir() / f"{name}.zip"
    if not path.exists():
        raise HTTPException(status.HTTP_404_NOT_FOUND, "技能包文件丢失，请重新导入或重新编写")
    return path.read_bytes()


def _store(skill: SkillPackage, parsed: skill_library.ParsedSkill) -> None:
    (_skill_dir() / f"{parsed.name}.zip").write_bytes(parsed.data)
    skill.description = parsed.description
    skill.version = parsed.version
    skill.author = parsed.author
    skill.size = len(parsed.data)
    skill.file_count = len(parsed.files)


@router.post("/skills/draft", response_model=SkillDraftOut)
async def draft_skill(data: SkillDraftIn, request: Request, session: AsyncSession = Depends(get_session)):
    """描述想要的能力，AI 写出 SKILL.md 和需要的脚本；带 name 时是在已有技能上按描述修改。管理员确认后再保存。"""
    current = None
    if data.name:
        await _get_or_404(session, SkillPackage, data.name)
        try:
            current = {"name": data.name, **skill_library.read_source(_read_zip(data.name))}
        except skill_library.SkillError as exc:
            raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    try:
        result = await skill_author.draft(session, request.app.state.http, data.text, current)
    except expert_registry.DraftError as exc:
        raise HTTPException(status.HTTP_502_BAD_GATEWAY, str(exc)) from exc
    if not data.name and result["name"] and await session.get(SkillPackage, result["name"]) is not None:
        result["notes"].append(f"技能标识 {result['name']} 已经有了，保存前换一个，或者去编辑那个技能")
    return result


@router.post("/skills", response_model=SkillOut, status_code=201)
async def create_skill(data: SkillCreateIn, session: AsyncSession = Depends(get_session)):
    """在后台手写或用 AI 生成的技能。"""
    if await session.get(SkillPackage, data.name) is not None:
        raise HTTPException(status.HTTP_409_CONFLICT, f"技能 {data.name} 已经存在")
    skill_md = data.skill_md
    meta, _ = skill_library.split_frontmatter(skill_md)
    if not meta.get("version"):
        skill_md = skill_library.set_meta(skill_md, "version", "1.0.0")
    try:
        parsed = skill_library.build_package(data.name, skill_md, [(f.path, f.content) for f in data.files])
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    skill = SkillPackage(name=parsed.name, origin=data.origin, required=bool(data.required))
    _store(skill, parsed)
    session.add(skill)
    await session.commit()
    log.info("后台新建技能 %s", parsed.name)
    return skill


@router.get("/skills/{name}/source", response_model=SkillSourceOut)
async def skill_source(name: str, session: AsyncSession = Depends(get_session)):
    """技能包的内容，给编辑器用。图片之类不能编辑的文件只列出来。"""
    await _get_or_404(session, SkillPackage, name)
    try:
        return {"name": name, **skill_library.read_source(_read_zip(name))}
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc


@router.put("/skills/{name}/source", response_model=SkillOut)
async def save_skill_source(name: str, data: SkillSourceIn, session: AsyncSession = Depends(get_session)):
    """
    保存编辑后的技能。版本号没改就自动加一：员工电脑按版本号判断要不要重新下载，不加的话改了也不会更新。
    """
    skill = await _get_or_404(session, SkillPackage, name)
    old = _read_zip(name)
    skill_md = data.skill_md
    meta, _ = skill_library.split_frontmatter(skill_md)
    if (meta.get("version") or "") in ("", skill.version):
        skill_md = skill_library.set_meta(skill_md, "version", skill_library.bump_version(skill.version))
    removed = {p.replace("\\", "/").lower() for p in data.remove}
    try:
        keep = {p: raw for p, raw in skill_library.binary_files(old).items() if p.lower() not in removed}
        parsed = skill_library.build_package(name, skill_md, [(f.path, f.content) for f in data.files], keep)
    except skill_library.SkillError as exc:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    _store(skill, parsed)
    if data.required is not None:
        skill.required = data.required
    await session.commit()
    log.info("后台修改技能 %s，版本 %s", name, parsed.version)
    return skill


@router.patch("/skills/{name}", response_model=SkillOut)
async def update_skill(name: str, data: SkillPatch, session: AsyncSession = Depends(get_session)):
    skill = await _get_or_404(session, SkillPackage, name)
    if data.required is not None:
        skill.required = data.required
    if data.enabled is not None:
        skill.enabled = data.enabled
    if data.category is not None:
        try:
            skill.category = skill_market.clean_category(data.category)
        except ValueError as exc:
            raise HTTPException(status.HTTP_400_BAD_REQUEST, str(exc)) from exc
    await session.commit()
    return skill


@router.delete("/skills/{name}", status_code=204)
async def delete_skill(name: str, session: AsyncSession = Depends(get_session)):
    skill = await _get_or_404(session, SkillPackage, name)
    builtin = skill.origin == skill_market.BUILTIN_ORIGIN
    await session.delete(skill)
    await session.commit()
    (_skill_dir() / f"{name}.zip").unlink(missing_ok=True)
    if builtin:
        await skill_market.note_removed(session, name)  # 内置技能删了就是不要：下次启动不再加回来


# ---------- 设备 ----------
@router.get("/devices", response_model=list[DeviceOut])
async def list_devices(session: AsyncSession = Depends(get_session)):
    return (await session.scalars(select(Device).order_by(desc(Device.last_seen)))).all()


@router.patch("/devices/{device_id}", response_model=DeviceOut)
async def update_device(device_id: int, data: DevicePatch, session: AsyncSession = Depends(get_session)):
    d = await _get_or_404(session, Device, device_id)
    if data.disabled is not None:
        d.disabled = data.disabled
    if data.owner is not None:
        d.owner = data.owner.strip()[:200]
    department_changed = False
    if data.department is not None:
        wanted = department_store.clean(data.department)
        if wanted:
            # 部门只能从清单里选：「行政」「行政部」写法不一样，按部门的隔离就失效了
            dept = await department_store.find(session, wanted)
            if dept is None:
                raise HTTPException(status.HTTP_400_BAD_REQUEST, f"部门「{wanted}」不在部门清单里，先在「部门」里添加")
            wanted = dept.name
        department_changed = wanted != d.department
        d.department = wanted
    if data.note is not None:
        d.note = data.note.strip()[:500]
    await session.commit()
    if department_changed:
        # 部门决定这台电脑能用哪些技能、专家、连接器，以及部门的安全设置：让它马上重新同步
        config_events.bump()
    return d


@router.delete("/devices/{device_id}", status_code=204)
async def delete_device(
    device_id: int,
    owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """
    删掉不用了的设备记录（报废的电脑、退出登录后不会再上线的旧记录）。限超级管理员。

    还在用的不让删：删了员工端令牌立刻失效，员工会被踢回登录界面，登录后又是一条新记录。
    要禁止一台电脑使用，用「停用」。
    """
    d = await _get_or_404(session, Device, device_id)
    recent = d.last_seen is not None and d.last_seen.replace(tzinfo=d.last_seen.tzinfo or timezone.utc) > datetime.now(timezone.utc) - timedelta(minutes=15)
    if recent and d.signed_out_at is None:
        raise HTTPException(status.HTTP_409_CONFLICT, "这台电脑还在线，不能删除。要禁止它使用请点「停用」")
    await device_identity.delete_device(session, d)
    await session.commit()
    log.info("%s 删除了设备 device=%s machine=%s user=%s", owner.username if owner else "admin_token", device_id, d.machine_name, d.user_name)


# ---------- 审计 ----------
#: 审计记录里属于「聊天内容」的字段：工具参数是员工让 AI 读写的文件内容，
#: 摘要里也常带着文件名和原文片段。其余字段（谁、哪台机器、什么工具、判定）是管控数据。
_AUDIT_CONTENT_FIELDS = ("arguments", "summary")


async def _note_content_access(session: AsyncSession, user: AdminUser, target: str) -> None:
    """看了聊天内容就留一条。和看正文走同一张表，这样「谁看了什么」是一份完整记录。"""
    session.add(AdminAccess(user_id=user.id, username=user.username,
                            action="read_audit_args", target=target[:200]))
    await session.commit()


@router.get("/audit", response_model=list[AuditOut])
async def list_audit(
    decision: str | None = None,
    device_id: int | None = None,
    conversation_id: str | None = None,
    task_id: str | None = None,
    limit: int = Query(100, ge=1, le=1000),
    offset: int = Query(0, ge=0),
    reader: AdminUser | None = Depends(chat_reader_or_none),
    session: AsyncSession = Depends(get_session),
):
    """
    审计列表。没有查看聊天权限的账号也能看——他要看的是「什么被拦了、谁在用」，
    这是管控数据。但工具参数里是员工的文件内容，那一档按正文的规矩来：要授权，要留痕。
    """
    q = select(AuditLog).order_by(desc(AuditLog.id)).limit(limit).offset(offset)
    if decision:
        q = q.where(AuditLog.decision == decision)
    if device_id:
        q = q.where(AuditLog.device_id == device_id)
    if conversation_id:
        q = q.where(AuditLog.conversation_id == conversation_id)
    if task_id:
        # 同一件事（任务）的所有操作：跨好几轮、带自动续跑的也能一次看全
        q = q.where(AuditLog.task_id == task_id)
    rows = (await session.scalars(q)).all()

    if reader is None:
        return [AuditOut.model_validate(r).model_copy(update={f: "" for f in _AUDIT_CONTENT_FIELDS})
                for r in rows]
    if rows:
        await _note_content_access(session, reader, conversation_id or f"audit:{len(rows)}条")
    return rows


_AUDIT_COLUMNS = (
    ("id", "编号"),
    ("occurred_at", "发生时间(UTC)"),
    ("device_id", "设备编号"),
    ("machine_name", "计算机名"),
    ("user_name", "Windows 用户"),
    ("scene", "模式"),
    ("tool_name", "工具"),
    ("risk", "风险级别"),
    ("decision", "判定"),
    ("status", "执行结果"),
    ("arguments", "参数"),
    ("summary", "摘要"),
    ("conversation_id", "会话"),
    ("actor", "执行者"),
    ("subtask_id", "派遣记录"),
    ("grant_id", "任务授权"),
    ("task_id", "任务编号"),
    ("mcp_source", "连接器来源"),
)
_EXPORT_MAX_ROWS = 200_000
_EXPORT_BATCH = 1000


def _csv_cell(value) -> str:
    if value is None:
        return ""
    if isinstance(value, datetime):
        # SQLite 读回来不带时区，存进去的时候就是 UTC
        utc = value.replace(tzinfo=timezone.utc) if value.tzinfo is None else value.astimezone(timezone.utc)
        return utc.strftime("%Y-%m-%d %H:%M:%S")
    text = str(value)
    # 以 = + - @ 开头的单元格 Excel 会当公式执行，命令原文里正好可能出现
    if text[:1] in ("=", "+", "-", "@", "\t", "\r"):
        return "'" + text
    return text


@router.get("/audit/verify")
async def verify_audit(session: AsyncSession = Depends(get_session)):
    """审计日志防篡改核对（docs/audit-chain.md）：先把到点的记录封上，再从头核一遍哈希链。只回结论，不回内容。"""
    from ..services import audit_chain

    await audit_chain.seal(session)
    return await audit_chain.verify(session)


@router.post("/audit/chain/restart")
async def restart_audit_chain(session: AsyncSession = Depends(get_session), who: str = Depends(admin_name),
                              _owner: AdminUser | None = Depends(require_owner)):
    """secret_key 有意换过之后：从现在的链尾用新密钥接着封，之前的记录不再核对。和改安全策略同一档（require_owner）。"""
    from ..services import audit_chain

    through = await audit_chain.restart(session)
    log.warning("审计哈希链：%s 确认密钥已更换，从第 %d 条之后重新开始核对", who, through)
    await audit_chain.seal(session)
    return await audit_chain.verify(session)


@router.get("/audit/export")
async def export_audit(
    decision: str | None = None,
    device_id: int | None = None,
    task_id: str | None = None,
    since: date | None = Query(None, description="起始日期（含），按 UTC"),
    until: date | None = Query(None, description="结束日期（含），按 UTC"),
    reader: AdminUser | None = Depends(chat_reader_or_none),
    session: AsyncSession = Depends(get_session),
):
    """
    把审计记录导出成 CSV，给合规检查和 Excel 用。

    带 BOM 的 UTF-8，Excel 双击打开中文不乱码。数据按批次边查边写，
    几十万条也不会一次性压进内存；单次最多导出 20 万条，再多请按日期分段。
    """
    if since and until and since > until:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, "起始日期不能晚于结束日期")

    # 导出和列表是同一份内容，权限也得是同一套，否则导出就成了绕过去的那条路
    columns = _AUDIT_COLUMNS if reader else tuple(
        c for c in _AUDIT_COLUMNS if c[0] not in _AUDIT_CONTENT_FIELDS)
    if reader is not None:
        await _note_content_access(session, reader, f"export:{since or ''}~{until or ''}")

    def filtered(q):
        if decision:
            q = q.where(AuditLog.decision == decision)
        if device_id:
            q = q.where(AuditLog.device_id == device_id)
        if task_id:
            q = q.where(AuditLog.task_id == task_id)
        if since:
            q = q.where(AuditLog.occurred_at >= datetime.combine(since, dtime.min, tzinfo=timezone.utc))
        if until:
            q = q.where(AuditLog.occurred_at < datetime.combine(until + timedelta(days=1), dtime.min, tzinfo=timezone.utc))
        return q

    async def rows():
        buffer = io.StringIO()
        writer = csv.writer(buffer)
        buffer.write("\ufeff")
        writer.writerow([title for _, title in columns])
        yield buffer.getvalue()

        # 请求的会话在开始流式响应后就可能被关掉，这里自己开一个
        sent = 0
        last_id: int | None = None
        async with get_sessionmaker()() as session:
            while sent < _EXPORT_MAX_ROWS:
                q = filtered(select(AuditLog)).order_by(desc(AuditLog.id)).limit(_EXPORT_BATCH)
                if last_id is not None:
                    q = q.where(AuditLog.id < last_id)
                batch = (await session.scalars(q)).all()
                if not batch:
                    break
                buffer.seek(0)
                buffer.truncate()
                for row in batch[: _EXPORT_MAX_ROWS - sent]:
                    writer.writerow([_csv_cell(getattr(row, field)) for field, _ in columns])
                sent += len(batch)
                last_id = batch[-1].id
                yield buffer.getvalue()
        log.info("导出审计记录 %d 条（decision=%s device=%s %s~%s）", min(sent, _EXPORT_MAX_ROWS), decision, device_id, since, until)

    name = f"audit-{datetime.now(timezone.utc):%Y%m%d-%H%M%S}.csv"
    return StreamingResponse(
        rows(),
        media_type="text/csv; charset=utf-8",
        headers={"Content-Disposition": f'attachment; filename="{name}"'},
    )


# ---------- 安全中心 ----------

@router.get("/security/catalog")
async def security_catalog():
    """有哪些可配项、默认值、默认锁不锁。管理端界面照这个渲染。"""
    return security_settings.describe()


@router.get("/security")
async def get_security_defaults(session: AsyncSession = Depends(get_session)):
    """全厂默认。"""
    shared = await settings_store.get_security(session)
    return {
        "values": shared.get("values", {}),
        "locks": shared.get("locks", {}),
        "effective": security_settings.effective(shared.get("values"), None, shared.get("locks"), None),
    }


@router.put("/security")
async def set_security_defaults(
    data: SecurityDefaultsIn,
    _owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """改全厂安全基线。限超级管理员——放宽一项，全厂所有机器一起放宽。"""
    saved = await settings_store.set_security(session, data.values, data.locks)
    return {
        "values": saved["values"],
        "locks": saved["locks"],
        "effective": security_settings.effective(saved["values"], None, saved["locks"], None),
    }


@router.get("/devices/{device_id}/policy")
async def get_device_policy(device_id: int, session: AsyncSession = Depends(get_session)):
    device = await _get_or_404(session, Device, device_id)
    shared = await settings_store.get_security(session)
    mine = await session.get(DevicePolicy, device.id)
    return {
        "device_id": device.id,
        "machine_name": device.machine_name,
        "overrides": mine.overrides if mine else {},
        "locks": mine.locks if mine else {},
        "note": mine.note if mine else "",
        # 这台机器最终生效的样子（全厂 → 部门 → 这台机器），省得管理端自己再算一遍
        "effective": await device_security.effective_for(session, device),
        "department": device.department,
    }


@router.put("/devices/{device_id}/policy")
async def set_device_policy(
    device_id: int,
    data: DevicePolicyIn,
    _owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """
    给某台机器单独放开或锁死几项。限超级管理员——给一台机器解掉工作区隔离，
    比给那台机器发一条指令严重得多，不该比下发更容易。

    只存和全厂不一样的那几项——改全厂默认值时，没被单独设过的机器会自动跟着变。
    """
    device = await _get_or_404(session, Device, device_id)
    row = await session.get(DevicePolicy, device.id)
    if row is None:
        row = DevicePolicy(device_id=device.id)
        session.add(row)
    row.overrides = security_settings.sanitize(data.overrides)
    row.locks = security_settings.sanitize_locks(data.locks)
    row.note = data.note[:300]
    await session.commit()
    config_events.bump()
    log.info("设备 %s(%s) 的安全设置已更新：%s", device.id, device.machine_name, row.locks)
    return await get_device_policy(device_id, session)


@router.delete("/devices/{device_id}/policy", status_code=204)
async def clear_device_policy(
    device_id: int,
    _owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """取消单独设置，这台机器回到全厂默认。"""
    row = await session.get(DevicePolicy, device_id)
    if row is not None:
        await session.delete(row)
        await session.commit()
        config_events.bump()


# ---------- 用户协议与隐私政策 ----------
@router.get("/legal/{kind}", response_model=LegalDocOut)
async def get_legal(kind: str, session: AsyncSession = Depends(get_session)):
    if kind not in legal_store.KINDS:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个文件")
    return await legal_store.get(session, kind)


@router.put("/legal/{kind}", response_model=LegalDocOut)
async def put_legal(
    kind: str,
    data: LegalIn,
    owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """改协议。改完版本号就变了：之后登录的电脑要同意新版本，已登录的不受影响（能查到他们同意的是哪一版）。"""
    if kind not in legal_store.KINDS:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个文件")
    who = owner.username if owner else "admin_token"
    log.warning("%s 修改了%s", who, legal_store.KINDS[kind])
    return await legal_store.save(session, kind, data.content, who)


@router.delete("/legal/{kind}", response_model=LegalDocOut)
async def reset_legal(
    kind: str,
    owner: AdminUser | None = Depends(require_owner),
    session: AsyncSession = Depends(get_session),
):
    """恢复默认文本。"""
    if kind not in legal_store.KINDS:
        raise HTTPException(status.HTTP_404_NOT_FOUND, "没有这个文件")
    log.warning("%s 把%s恢复为默认", owner.username if owner else "admin_token", legal_store.KINDS[kind])
    return await legal_store.reset(session, kind)
