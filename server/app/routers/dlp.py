"""
数据脱敏（docs/data-protection.md）的管理端接口：看统计、试一段文字。
开关在安全中心（dlp_enabled / dlp_contacts），按全厂 → 部门 → 单台电脑生效。
统计只有数量，没有原值。
"""

from collections import Counter
from datetime import datetime, timedelta, timezone

import logging
import secrets
import time
from typing import Literal

from fastapi import APIRouter, Depends, File, Form, HTTPException, Query, UploadFile
from pydantic import BaseModel, Field
from sqlalchemy import delete, func, or_, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..db import get_session
from ..deps import admin_name, require_admin, require_device
from ..models import Device, DlpEvent, DlpRule, DlpTerm
from ..services import dlp, dlp_index, dlp_store
from ..services.share_service import person_key

log = logging.getLogger("flyknit.audit")

router = APIRouter(prefix="/api/v1/admin/dlp", tags=["dlp"], dependencies=[Depends(require_admin)])


class PreviewIn(BaseModel):
    text: str = Field(max_length=50_000)
    contacts: bool = True
    #: 按哪个部门试（部门专用的字典条目、规则）；空 = 全公司的
    department: str = ""


@router.post("/preview")
async def preview(body: PreviewIn, session: AsyncSession = Depends(get_session)):
    """IT 贴一段文字，看看会被换成什么（含企业字典和检测规则；不发给任何模型，不记录）。"""
    vault = dlp.Vault()
    policy = dlp.Policy(enabled=True, contacts=body.contacts, index=await dlp_store.get_index(session), department=body.department)
    started = time.perf_counter()
    masked = dlp.mask_text(body.text, vault, policy)
    return {"masked": masked, "counts": dict(vault.counts), "labels": {**dlp.LABELS, dlp.SECRET_LABEL: "密码 / 密钥"},
            "ms": round((time.perf_counter() - started) * 1000, 1)}


@router.get("/summary")
async def summary(days: int = Query(30, ge=1, le=365), session: AsyncSession = Depends(get_session)):
    since = datetime.now(timezone.utc) - timedelta(days=days)
    rows = (await session.scalars(select(DlpEvent).where(DlpEvent.created_at >= since).order_by(DlpEvent.created_at.desc()))).all()
    totals: dict[str, Counter] = {"masked": Counter(), "blocked": Counter()}
    per_device: dict[int, Counter] = {}
    requests = Counter()
    for r in rows:
        totals.setdefault(r.action, Counter()).update(r.counts or {})
        requests[r.action] += 1
        per_device.setdefault(r.device_id, Counter()).update(r.counts or {})
    devices = {d.id: d for d in (await session.scalars(select(Device).where(Device.id.in_(list(per_device))))).all()} if per_device else {}
    top = sorted(per_device.items(), key=lambda kv: -sum(kv[1].values()))[:20]
    return {
        "days": days,
        "labels": {**dlp.LABELS, dlp.SECRET_LABEL: "密码 / 密钥"},
        "requests": dict(requests),
        "totals": {k: dict(v) for k, v in totals.items()},
        "devices": [
            {"device_id": did, "machine_name": devices[did].machine_name if did in devices else str(did),
             "user_name": devices[did].user_name if did in devices else "", "department": devices[did].department if did in devices else "",
             "counts": dict(c), "total": sum(c.values())}
            for did, c in top
        ],
        "recent": [
            {"device_id": r.device_id, "machine_name": devices[r.device_id].machine_name if r.device_id in devices else str(r.device_id),
             "scene": r.scene, "action": r.action, "counts": r.counts, "created_at": r.created_at}
            for r in rows[:50]
        ],
    }



# ---------- 检测规则（系统预置 = gitleaks；企业规则 = IT 加的） ----------


class RuleIn(BaseModel):
    name: str = Field(default="", max_length=120)
    #: 二选一：gitleaks 格式的 TOML（可以一次贴好几条 [[rules]]），或者直接填正则
    toml: str = Field(default="", max_length=100_000)
    regex: str = Field(default="", max_length=5000)
    keywords: list[str] = []
    entropy: float | None = Field(default=None, ge=0, le=8)
    action: Literal["hide", "replace"] = "replace"
    label: str = Field(default="", max_length=12)
    scope_departments: list[str] = []


class RulePatch(BaseModel):
    enabled: bool | None = None
    name: str | None = Field(default=None, max_length=120)
    regex: str | None = Field(default=None, max_length=5000)
    keywords: list[str] | None = None
    entropy: float | None = None
    action: Literal["hide", "replace"] | None = None
    label: str | None = Field(default=None, max_length=12)
    scope_departments: list[str] | None = None


def _rule_out(r: DlpRule) -> dict:
    return {"id": r.id, "source": "enterprise", "name": r.name, "description": r.description, "regex": r.regex,
            "keywords": list(r.keywords or []), "entropy": r.entropy, "action": r.action, "label": r.label,
            "enabled": r.enabled, "scope_departments": list(r.scope_departments or []),
            "detect": ["regex"] + (["keywords"] if r.keywords else []) + (["entropy"] if r.entropy else []),
            "created_by": r.created_by, "updated_at": r.updated_at}


@router.get("/rules")
async def list_rules(source: str = "", q: str = "", enabled: str = "", session: AsyncSession = Depends(get_session)):
    """系统预置（gitleaks）+ 企业规则。source=system / enterprise，enabled=on / off，q 模糊搜名称和正则。"""
    off = await dlp_store.system_off(session)
    rules, _ = dlp_index.system_rules()
    desc = dlp_index.system_descriptions()
    out: list[dict] = []
    if source in ("", "system"):
        for r in rules:
            out.append({"id": r.id, "source": "system", "name": r.name, "description": desc.get(r.id, ""), "regex": r.pattern.pattern,
                        "keywords": list(r.keywords), "entropy": r.entropy, "action": "hide", "label": "密钥",
                        "enabled": r.id not in off, "scope_departments": [],
                        "detect": ["regex"] + (["keywords"] if r.keywords else []) + (["entropy"] if r.entropy else [])})
    if source in ("", "enterprise"):
        out += [_rule_out(r) for r in (await session.scalars(select(DlpRule).order_by(DlpRule.created_at))).all()]
    if q.strip():
        needle = q.strip().casefold()
        out = [r for r in out if needle in r["name"].casefold() or needle in r["regex"].casefold() or needle in r["description"].casefold()]
    if enabled in ("on", "off"):
        out = [r for r in out if r["enabled"] == (enabled == "on")]
    # 企业规则在前
    out.sort(key=lambda r: r["source"] != "enterprise")
    return {"items": out, "system_total": len(rules)}


def _check_rule(name: str, regex: str, keywords: list[str], entropy: float | None, action: str, label: str) -> None:
    try:
        dlp_index.compile_rule("check", name, "enterprise", regex, keywords, entropy, None, action, label)
    except ValueError as e:
        raise HTTPException(400, str(e)) from e
    if action == "replace" and not label.strip():
        raise HTTPException(400, "「换成代号」要起一个代号名，比如「合约号」")


@router.post("/rules", status_code=201)
async def create_rules(body: RuleIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    if body.toml.strip():
        try:
            parsed = dlp_index.parse_toml_rules(body.toml)
        except ValueError as e:
            raise HTTPException(400, str(e)) from e
        items = [(p["description"][:120] if len(parsed) > 1 or not body.name.strip() else body.name.strip(), p["regex"],
                  p["keywords"], p["entropy"], p["group"]) for p in parsed]
    else:
        if not body.regex.strip():
            raise HTTPException(400, "请填写正则，或者贴一段 gitleaks 格式的规则")
        items = [(body.name.strip() or body.label or "企业规则", body.regex, body.keywords, body.entropy, None)]
    rows = []
    for name, regex, keywords, entropy, group in items:
        _check_rule(name, regex, keywords, entropy, body.action, body.label)
        row = DlpRule(id="ent_" + secrets.token_hex(8), name=name or "企业规则", regex=regex, keywords=[k for k in keywords if k],
                      entropy=entropy, secret_group=group, action=body.action, label=body.label.strip() or "敏感词",
                      scope_departments=body.scope_departments, created_by=who)
        session.add(row)
        rows.append(row)
    await session.commit()
    await dlp_store.bump(session)
    log.info("敏感保护：%s 添加了 %d 条企业检测规则", who, len(rows))
    return [_rule_out(r) for r in rows]


@router.patch("/rules/{rule_id}")
async def patch_rule(rule_id: str, body: RulePatch, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    if rule_id.startswith("gitleaks:"):
        # 系统预置：只能开关
        if body.enabled is None:
            raise HTTPException(400, "系统预置规则只能打开或关闭")
        off = await dlp_store.system_off(session)
        (off.discard if body.enabled else off.add)(rule_id)
        await dlp_store.set_system_off(session, off)
        await dlp_store.bump(session)
        log.info("敏感保护：%s 把系统规则 %s %s", who, rule_id, "打开" if body.enabled else "关闭")
        return {"id": rule_id, "enabled": body.enabled}
    row = await session.get(DlpRule, rule_id)
    if row is None:
        raise HTTPException(404, "没有这条规则")
    for key in ("enabled", "name", "regex", "keywords", "entropy", "action", "label", "scope_departments"):
        value = getattr(body, key)
        if value is not None:
            setattr(row, key, value)
    _check_rule(row.name, row.regex, list(row.keywords or []), row.entropy, row.action, row.label)
    await session.commit()
    await dlp_store.bump(session)
    log.info("敏感保护：%s 修改了企业规则 %s", who, rule_id)
    return _rule_out(row)


@router.delete("/rules/{rule_id}", status_code=204)
async def delete_rule(rule_id: str, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    row = await session.get(DlpRule, rule_id)
    if row is None:
        raise HTTPException(404, "系统预置规则不能删除，只能关闭" if rule_id.startswith("gitleaks:") else "没有这条规则")
    await session.delete(row)
    await session.commit()
    await dlp_store.bump(session)
    log.info("敏感保护：%s 删除了企业规则 %s", who, rule_id)


# ---------- 企业字典 ----------


class TermsIn(BaseModel):
    category: str
    values: list[str] = Field(max_length=5000)
    label: str = Field(default="", max_length=12)
    context: bool | None = None
    scope_departments: list[str] = []
    note: str = Field(default="", max_length=200)


class TermPatch(BaseModel):
    context: bool | None = None
    clear_context: bool = False
    label: str | None = Field(default=None, max_length=12)
    scope_departments: list[str] | None = None
    note: str | None = Field(default=None, max_length=200)


def _term_out(t: DlpTerm) -> dict:
    return {"id": t.id, "category": t.category, "value": t.value, "label": t.label or dlp_index.CATEGORIES.get(t.category, ""),
            "context": t.context, "auto_context": dlp_index.needs_context(t.category, t.value),
            "scope_departments": list(t.scope_departments or []), "note": t.note, "created_by": t.created_by, "created_at": t.created_at}


async def _add_terms(session: AsyncSession, pairs: list[tuple[str, str]], label: str, context: bool | None, scopes: list[str],
                     note: str, who: str, owner: str = "") -> tuple[int, int]:
    """加字典条目，同类同值（同一个主人）的跳过。返回（新加，跳过）。"""
    existing = {(c, v) for c, v in (await session.execute(
        select(DlpTerm.category, DlpTerm.value).where(DlpTerm.owner == owner))).all()}
    added = skipped = 0
    for cat, value in pairs:
        value = value.strip()[:200]
        if cat not in dlp_index.CATEGORIES or not value or len(value) < 2:
            skipped += 1
            continue
        if (cat, value) in existing:
            skipped += 1
            continue
        existing.add((cat, value))
        session.add(DlpTerm(category=cat, value=value, label=label.strip() if cat == "custom" else "", context=context,
                            scope_departments=scopes, owner=owner, note=note, created_by=who))
        added += 1
    await session.commit()
    if added:
        await dlp_store.bump(session)
    return added, skipped


@router.get("/terms")
async def list_terms(category: str = "", q: str = "", page: int = Query(1, ge=1), size: int = Query(50, ge=1, le=500),
                     session: AsyncSession = Depends(get_session)):
    """企业字典（不含员工自己加的保护词）。按类别、关键字查，分页；顺带各类别的条数。"""
    base = select(DlpTerm).where(DlpTerm.owner == "")
    if category:
        base = base.where(DlpTerm.category == category)
    if q.strip():
        base = base.where(or_(DlpTerm.value.contains(q.strip()), DlpTerm.note.contains(q.strip())))
    total = await session.scalar(select(func.count()).select_from(base.subquery()))
    rows = (await session.scalars(base.order_by(DlpTerm.id.desc()).offset((page - 1) * size).limit(size))).all()
    counts = dict((await session.execute(select(DlpTerm.category, func.count()).where(DlpTerm.owner == "").group_by(DlpTerm.category))).all())
    personal = await session.scalar(select(func.count()).select_from(DlpTerm).where(DlpTerm.owner != ""))
    return {"items": [_term_out(t) for t in rows], "total": total, "counts": counts, "personal": personal,
            "categories": dlp_index.CATEGORIES}


@router.post("/terms", status_code=201)
async def add_terms(body: TermsIn, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    if body.category not in dlp_index.CATEGORIES:
        raise HTTPException(400, "没有这个类别")
    if body.category == "custom" and not body.label.strip():
        raise HTTPException(400, "自定义类别要起一个代号名，比如「配方」")
    added, skipped = await _add_terms(session, [(body.category, v) for v in body.values], body.label, body.context,
                                      body.scope_departments, body.note, who)
    log.info("敏感保护：%s 往企业字典加了 %d 条（%s）", who, added, body.category)
    return {"added": added, "skipped": skipped}


@router.post("/terms/import", status_code=201)
async def import_terms(file: UploadFile = File(...), category: str = Form("custom"), label: str = Form(""),
                       scope_departments: str = Form(""), session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    """
    Excel（.xlsx）或 CSV。第一行是「姓名 / 工号 / 手机 / 身份证 / 银行卡 / 款式 / 合约号 / 客户」这类表头时按列分类别
    （中文、越南文、英文表头都认）；否则每个格子都算 category 这一类（比如一列款式名）。
    """
    data = await file.read(dlp_store.MAX_IMPORT_BYTES + 1)
    try:
        rows = dlp_store.read_table(file.filename or "", data)
    except ValueError as e:
        raise HTTPException(400, str(e)) from e
    pairs = dlp_store.rows_to_terms(rows, category)
    if not pairs:
        raise HTTPException(400, "文件里没有读到内容")
    if category == "custom" and not label.strip() and any(c == "custom" for c, _ in pairs):
        raise HTTPException(400, "自定义类别要起一个代号名")
    scopes = [s.strip() for s in scope_departments.split(",") if s.strip()]
    added, skipped = await _add_terms(session, pairs, label, None, scopes, f"导入自 {file.filename or '文件'}"[:200], who)
    by_cat: dict[str, int] = {}
    for c, _ in pairs:
        by_cat[c] = by_cat.get(c, 0) + 1
    log.info("敏感保护：%s 从 %s 导入企业字典 %d 条（跳过 %d）", who, file.filename, added, skipped)
    return {"added": added, "skipped": skipped, "by_category": by_cat}


@router.patch("/terms/{term_id}")
async def patch_term(term_id: int, body: TermPatch, session: AsyncSession = Depends(get_session)):
    row = await session.get(DlpTerm, term_id)
    if row is None or row.owner:
        raise HTTPException(404, "没有这一条")
    if body.clear_context:
        row.context = None
    elif body.context is not None:
        row.context = body.context
    if body.label is not None and row.category == "custom":
        row.label = body.label.strip()
    if body.scope_departments is not None:
        row.scope_departments = body.scope_departments
    if body.note is not None:
        row.note = body.note
    await session.commit()
    await dlp_store.bump(session)
    return _term_out(row)


class TermDelete(BaseModel):
    ids: list[int] = []
    #: 清空一整类（导错了重来）
    category: str = ""


@router.post("/terms/delete")
async def delete_terms(body: TermDelete, session: AsyncSession = Depends(get_session), who: str = Depends(admin_name)):
    if body.category:
        result = await session.execute(delete(DlpTerm).where(DlpTerm.owner == "", DlpTerm.category == body.category))
    elif body.ids:
        result = await session.execute(delete(DlpTerm).where(DlpTerm.owner == "", DlpTerm.id.in_(body.ids)))
    else:
        raise HTTPException(400, "没有选要删的")
    await session.commit()
    await dlp_store.bump(session)
    log.info("敏感保护：%s 删除了企业字典 %d 条%s", who, result.rowcount or 0, f"（整类 {body.category}）" if body.category else "")
    return {"deleted": result.rowcount or 0}


# ---------- 员工端：发送前检查、我的保护词 ----------

client_router = APIRouter(prefix="/api/v1/dlp", tags=["dlp"])

#: 发送前检查一台电脑一分钟最多查这么多次（防止有人拿它一条条试字典里有没有某个人）
_CHECK_LIMIT = 60
_checks: dict[int, list[float]] = {}


class CheckIn(BaseModel):
    text: str = Field(max_length=50_000)


@client_router.post("/check")
async def check(body: CheckIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """
    员工发出去之前：这段话里有几处会被换成代号（按类别的数量，不返回原值、也不返回字典内容）。
    没开数据脱敏时 enabled=false。只是提示：真正的替换在网关里做，员工绕不过去。
    """
    now = time.monotonic()
    recent = [t for t in _checks.get(device.id, []) if now - t < 60]
    if len(recent) >= _CHECK_LIMIT:
        raise HTTPException(429, "检查得太频繁了，请稍后再试")
    recent.append(now)
    _checks[device.id] = recent
    policy = await dlp_store.policy_for(session, device)
    if not policy.enabled:
        return {"enabled": False, "counts": {}}
    vault = dlp.Vault()
    dlp.mask_text(body.text, vault, policy)
    names = {**dlp.LABELS, dlp.SECRET_LABEL: "密码或密钥"}
    return {"enabled": True, "counts": {k: n for k, n in vault.counts.items() if n}, "names": {k: names.get(k, k) for k in vault.counts}}


class MyTermIn(BaseModel):
    value: str = Field(min_length=2, max_length=200)
    label: str = Field(default="", max_length=12)


@client_router.get("/my-terms")
async def my_terms(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """我的保护词：只对我自己的请求生效，只会让更多内容被换掉（加严），关不掉企业的规则。"""
    rows = (await session.scalars(select(DlpTerm).where(DlpTerm.owner == person_key(device)).order_by(DlpTerm.id.desc()))).all()
    return [{"id": t.id, "value": t.value, "label": t.label or "敏感词", "created_at": t.created_at} for t in rows]


@client_router.post("/my-terms", status_code=201)
async def add_my_term(body: MyTermIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    owner = person_key(device)
    count = await session.scalar(select(func.count()).select_from(DlpTerm).where(DlpTerm.owner == owner))
    if (count or 0) >= 500:
        raise HTTPException(400, "保护词最多 500 个")
    added, _ = await _add_terms(session, [("custom", body.value)], body.label or "敏感词", None, [], "", device.user_name, owner=owner)
    if not added:
        raise HTTPException(400, "已经加过了")
    return await my_terms(device, session)


@client_router.delete("/my-terms/{term_id}")
async def delete_my_term(term_id: int, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    row = await session.get(DlpTerm, term_id)
    if row is None or row.owner != person_key(device):
        raise HTTPException(404, "没有这个保护词")
    await session.delete(row)
    await session.commit()
    await dlp_store.bump(session)
    return await my_terms(device, session)
