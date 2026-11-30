"""分享对话（docs/conversation-share.md）。员工端用设备令牌调；权限全在 services/share_service.py 判断。

- GET  /api/v1/shares/status            → 能不能分享、能不能分享到部门外、我是谁
- GET  /api/v1/shares/directory?q=      → 搜人（按域账号）和部门，邀请协作者用
- POST /api/v1/shares                   → 新建（选中的消息、范围、协作者、权限设置）
- GET  /api/v1/shares/mine | inbox      → 我分享的 / 分享给我的
- GET  /api/v1/shares/{id}              → 打开（只读内容 + 我的角色 + 名单）
- PATCH /api/v1/shares/{id}             → 改范围、权限设置（可管理）
- PUT  /api/v1/shares/{id}/content      → 换成新选的消息（分享人）
- POST /api/v1/shares/{id}/members      → 加人 / 改角色；DELETE …/members/{member_id} → 移除
- DELETE /api/v1/shares/{id}            → 停止分享（可管理）
- GET  /s/{id}                          → 浏览器打开链接时的落地页：只有「在 FlyknitBuddy 中打开」，不显示内容
"""

from __future__ import annotations

import html
import re
import secrets
from typing import Literal

from pathlib import Path

from fastapi import APIRouter, Depends, File, Header, HTTPException, UploadFile
from fastapi.responses import FileResponse, HTMLResponse
from pydantic import BaseModel, Field
from sqlalchemy import desc, select
from sqlalchemy.ext.asyncio import AsyncSession

from sqlalchemy import delete

from ..config import get_settings
from ..db import get_session
from ..deps import require_device
from ..models import ConversationShare, Department, Device, NoticeRead, ShareFile, ShareMember
from ..services import config_events
from ..services import share_service as svc
from ..services.department_store import key as dept_key

router = APIRouter(prefix="/api/v1/shares", tags=["shares"])
landing_router = APIRouter(tags=["shares"])

ID_RE = re.compile(r"^[A-Za-z0-9_-]{16,40}$")


class MemberIn(BaseModel):
    kind: Literal["person", "department"]
    key: str = Field(min_length=1, max_length=300)
    role: Literal["reader", "manager"] = "reader"


class SettingsIn(BaseModel):
    allow_outside: bool | None = None
    outside_managers_only: bool | None = None
    member_admin: Literal["manager", "reader"] | None = None


class ShareIn(BaseModel):
    conversation_id: str = Field(default="", max_length=64)
    title: str = Field(default="", max_length=200)
    messages: list[dict]
    scope: Literal["invited", "department", "company"] = "invited"
    members: list[MemberIn] = []
    settings: SettingsIn = SettingsIn()
    #: 有效期（天）：0 = 一直有效
    expiry_days: int = Field(default=0, ge=0, le=svc.MAX_EXPIRY_DAYS)


class PatchIn(BaseModel):
    scope: Literal["invited", "department", "company"] | None = None
    settings: SettingsIn | None = None
    #: 改有效期：0 = 一直有效，从现在起算；不传 = 不改
    expiry_days: int | None = Field(default=None, ge=0, le=svc.MAX_EXPIRY_DAYS)


class ContentIn(BaseModel):
    title: str = Field(default="", max_length=200)
    messages: list[dict]


def _fail(e: svc.ShareError) -> HTTPException:
    return HTTPException(e.status, e.message)


async def _require_allowed(session: AsyncSession, device: Device) -> bool:
    on, outside = await svc.allowed(session, device)
    if not on:
        raise HTTPException(403, "IT 没有开放「分享对话」")
    return outside


async def _load(session: AsyncSession, share_id: str, device: Device) -> tuple[ConversationShare, str]:
    """取一条分享和我的角色。不存在、已停止、没权限都说「打不开」，不透露是哪种。
    过期的只有分享人和可管理的人还能打开（好延期），别人当不存在。"""
    share = await session.get(ConversationShare, share_id) if ID_RE.match(share_id) else None
    if share is None or share.revoked:
        raise HTTPException(404, "这条分享不存在、已过期或已经停止分享")
    owner_device = await session.get(Device, share.owner_device_id) if share.owner_device_id else None
    on, _ = await svc.allowed(session, owner_device)
    if not on:
        raise HTTPException(403, "IT 已经关闭了「分享对话」，这条分享暂时打不开")
    role = await svc.role_of(session, share, device)
    if svc.expired(share) and svc.RANK.get(role, 0) < svc.RANK["manager"]:
        raise HTTPException(404, "这条分享不存在、已过期或已经停止分享")
    if not role:
        raise HTTPException(403, "你没有权限查看这条分享，请联系分享人邀请你")
    return share, role


async def _members(session: AsyncSession, share: ConversationShare) -> list[dict]:
    out = []
    for m in (await session.scalars(select(ShareMember).where(ShareMember.share_id == share.id).order_by(ShareMember.id))).all():
        out.append({"id": m.id, "kind": m.kind, "key": m.member_key, "display": m.display, "role": m.role})
    return out


def _settings(share: ConversationShare) -> dict:
    return {
        "allow_outside": share.allow_outside,
        "outside_managers_only": share.outside_managers_only,
        "member_admin": share.member_admin,
    }


def _summary(share: ConversationShare, role: str = "") -> dict:
    return {
        "id": share.id,
        "title": share.title,
        "owner": share.owner_name,
        "owner_department": share.owner_department,
        "scope": share.scope,
        "message_count": share.message_count,
        "views": share.views,
        "role": role,
        "created_at": share.created_at.isoformat() if share.created_at else "",
        "updated_at": share.updated_at.isoformat() if share.updated_at else "",
        "expires_at": svc._aware(share.expires_at).isoformat() if share.expires_at else None,
        "expired": svc.expired(share),
    }


async def _add_member(session: AsyncSession, share: ConversationShare, role: str, device: Device, m: MemberIn) -> ShareMember:
    """加人 / 改角色。权限按 share_service 的规则。"""
    if RANK_OF(role) < RANK_OF("manager"):
        if share.member_admin != "reader":
            raise HTTPException(403, "只有可管理的人能添加协作者")
        if m.role != "reader":
            raise HTTPException(403, "可阅读的人只能邀请别人阅读")
    if m.kind == "person":
        if m.key == share.owner_person:
            raise HTTPException(400, "分享人不用再添加")
        found = await svc.person_department(session, m.key)
        if found is None:
            raise HTTPException(400, "找不到这个人")
        display = found[0]
    else:
        dept = await session.scalar(select(Department).where(Department.name == m.key.strip()))
        if dept is None:
            raise HTTPException(400, "部门不在部门清单里")
        display = dept.name
    if await svc.outside_department(session, share, m.kind, m.key if m.kind == "person" else display):
        try:
            await svc.check_outside(session, share, role)
        except svc.ShareError as e:
            raise _fail(e) from e
    row = await session.scalar(select(ShareMember).where(
        ShareMember.share_id == share.id, ShareMember.kind == m.kind,
        ShareMember.member_key == (m.key if m.kind == "person" else display)))
    if row is None:
        row = ShareMember(share_id=share.id, kind=m.kind, member_key=m.key if m.kind == "person" else display,
                          display=display, role=m.role, added_by=svc.display_name(device))
        session.add(row)
    else:
        if RANK_OF(role) < RANK_OF("manager") and row.role != m.role:
            raise HTTPException(403, "只有可管理的人能改协作者的权限")
        row.role = m.role
    return row


def RANK_OF(role: str) -> int:  # noqa: N802 —— 读起来像个常量表
    return svc.RANK[role]


@router.get("/status")
async def status(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    on, outside = await svc.allowed(session, device)
    files_on, limit = await svc.attachment_limits(session, device)
    return {
        "allowed": on,
        "outside_allowed": outside,
        "attachments_allowed": files_on,
        "attachment_mb": limit // 1024 // 1024,
        "me": {"key": svc.person_key(device), "name": svc.display_name(device), "department": device.department or ""},
    }


@router.get("/directory")
async def directory(q: str = "", device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    await _require_allowed(session, device)
    q = q.strip().lower()[:50]
    me = svc.person_key(device)
    people: dict[str, dict] = {}
    rows = (await session.scalars(select(Device).where(Device.disabled.is_(False)).order_by(desc(Device.last_seen)))).all()
    for d in rows:
        k = svc.person_key(d)
        if k == me or k in people:
            continue
        name = svc.display_name(d)
        hay = f"{name} {d.user_name} {d.department}".lower()
        if q and q not in hay:
            continue
        if not q and dept_key(d.department) != dept_key(device.department):
            continue  # 不搜的时候先列本部门的人
        people[k] = {"kind": "person", "key": k, "display": name, "department": d.department or "",
                     "account": d.user_name}
        if len(people) >= 20:
            break
    depts = []
    for dep in (await session.scalars(select(Department).order_by(Department.sort_order, Department.name))).all():
        if not q or q in dep.name.lower():
            depts.append({"kind": "department", "key": dep.name, "display": dep.name, "department": dep.name})
    return {"people": list(people.values()), "departments": depts[:20]}


@router.post("", status_code=201)
async def create(body: ShareIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    await _require_allowed(session, device)
    try:
        messages = svc.clean_messages(body.messages)
    except svc.ShareError as e:
        raise _fail(e) from e
    share = ConversationShare(
        id=secrets.token_urlsafe(16), owner_device_id=device.id, owner_person=svc.person_key(device),
        owner_name=svc.display_name(device), owner_department=device.department or "",
        conversation_id=body.conversation_id, title=(body.title.strip() or "未命名对话")[:200],
        messages=messages, message_count=len(messages), scope="invited",
        allow_outside=bool(body.settings.allow_outside), outside_managers_only=body.settings.outside_managers_only is not False,
        member_admin=body.settings.member_admin or "manager",
        expires_at=svc.expiry_from_days(body.expiry_days),
    )
    session.add(share)
    await session.flush()
    if body.scope == "company":
        try:
            await svc.check_outside(session, share, "owner")
        except svc.ShareError as e:
            raise _fail(e) from e
    if body.scope == "department" and not dept_key(device.department):
        raise HTTPException(400, "你的电脑还没有设置部门，不能按部门分享")
    share.scope = body.scope
    for m in body.members[:100]:
        await _add_member(session, share, "owner", device, m)
    await svc.audit(session, device, share, "create",
                    f"分享了 {share.message_count} 条消息，范围 {share.scope}，协作者 {len(body.members)} 个"
                    + (f"，{body.expiry_days} 天后过期" if body.expiry_days else ""))
    await session.commit()
    if body.members:
        config_events.bump()  # 被邀请的人的员工端重新拉通知，消息中心马上出现「X 分享了对话给你」
    return {**_summary(share, "owner"), "members": await _members(session, share), "settings": _settings(share)}


@router.get("/mine")
async def mine(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    rows = (await session.scalars(select(ConversationShare).where(
        ConversationShare.owner_person == svc.person_key(device), ConversationShare.revoked.is_(False),
    ).order_by(desc(ConversationShare.updated_at)).limit(200))).all()
    return [_summary(s, "owner") for s in rows]


@router.get("/inbox")
async def inbox(device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    """分享给我的：我被点名邀请的，或我所在部门被邀请的。全公司 / 本部门范围的不算（那是「拿到链接就能看」）。"""
    me = svc.person_key(device)
    my_dept = dept_key(device.department)
    members = (await session.scalars(select(ShareMember))).all()
    ids = {m.share_id for m in members
           if (m.kind == "person" and m.member_key == me) or (m.kind == "department" and my_dept and dept_key(m.member_key) == my_dept)}
    out = []
    for share_id in ids:
        share = await session.get(ConversationShare, share_id)
        if share is None or share.revoked or svc.expired(share) or share.owner_person == me:
            continue
        role = await svc.role_of(session, share, device)
        if role:
            out.append(_summary(share, role))
    out.sort(key=lambda s: s["updated_at"], reverse=True)
    return out


@router.get("/{share_id}")
async def open_share(share_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    if role != "owner":
        share.views += 1
        await svc.audit(session, device, share, "view", f"{svc.display_name(device)} 打开查看（{role}）")
        await session.commit()
    return {
        **_summary(share, role),
        "messages": share.messages,
        "settings": _settings(share),
        "members": await _members(session, share) if svc.can_see_members(share, role) else None,
        "files": await _files(session, share),
        # 只告诉分享人自己：来自他电脑上哪个对话（「更新内容」用）
        **({"conversation_id": share.conversation_id} if role == "owner" else {}),
    }


@router.patch("/{share_id}")
async def patch(share_id: str, body: PatchIn, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    await _require_allowed(session, device)
    if svc.RANK[role] < svc.RANK["manager"]:
        raise HTTPException(403, "只有可管理的人能改分享范围和权限设置")
    changes = []
    if body.settings is not None:
        if body.settings.allow_outside is not None:
            share.allow_outside = body.settings.allow_outside
        if body.settings.outside_managers_only is not None:
            share.outside_managers_only = body.settings.outside_managers_only
        if body.settings.member_admin is not None:
            share.member_admin = body.settings.member_admin
        changes.append(f"权限设置 {_settings(share)}")
    if body.scope is not None and body.scope != share.scope:
        if body.scope == "company":
            try:
                await svc.check_outside(session, share, role)
            except svc.ShareError as e:
                raise _fail(e) from e
        if body.scope == "department" and not dept_key(share.owner_department):
            raise HTTPException(400, "分享人没有设置部门，不能按部门分享")
        share.scope = body.scope
        changes.append(f"范围 {share.scope}")
    if body.expiry_days is not None:
        try:
            share.expires_at = svc.expiry_from_days(body.expiry_days)
        except svc.ShareError as e:
            raise _fail(e) from e
        changes.append(f"有效期 {body.expiry_days} 天" if body.expiry_days else "有效期改成一直有效")
    if changes:
        await svc.audit(session, device, share, "settings", "；".join(changes))
        await session.commit()
        if body.expiry_days is not None:
            config_events.bump()  # 过期 / 延期：协作者的通知跟着出现或消失
    return {**_summary(share, role), "settings": _settings(share)}


@router.put("/{share_id}/content")
async def replace_content(share_id: str, body: ContentIn, device: Device = Depends(require_device),
                          session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    await _require_allowed(session, device)
    if role != "owner":
        raise HTTPException(403, "只有分享人能更新分享的内容")
    try:
        share.messages = svc.clean_messages(body.messages)
    except svc.ShareError as e:
        raise _fail(e) from e
    share.message_count = len(share.messages)
    if body.title.strip():
        share.title = body.title.strip()[:200]
    share.content_updated_at = svc.datetime.now(svc.timezone.utc)
    # 协作者的「分享给你」通知重新变成未读，标题写「更新了」
    await session.execute(delete(NoticeRead).where(NoticeRead.notice_id == svc.notice_id(share.id)))
    await svc.audit(session, device, share, "update", f"内容换成 {share.message_count} 条消息")
    await session.commit()
    config_events.bump()
    return _summary(share, role)


@router.post("/{share_id}/members")
async def add_member(share_id: str, body: MemberIn, device: Device = Depends(require_device),
                     session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    await _require_allowed(session, device)
    row = await _add_member(session, share, role, device, body)
    await svc.audit(session, device, share, "members", f"添加 / 修改协作者 {row.display}（{row.role}）")
    await session.commit()
    config_events.bump()
    return await _members(session, share)


@router.delete("/{share_id}/members/{member_id}")
async def remove_member(share_id: str, member_id: int, device: Device = Depends(require_device),
                        session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    row = await session.get(ShareMember, member_id)
    if row is None or row.share_id != share.id:
        raise HTTPException(404, "没有这个协作者")
    if svc.RANK[role] < svc.RANK["manager"]:
        if share.member_admin != "reader" or row.role != "reader":
            raise HTTPException(403, "只有可管理的人能移除这位协作者")
    await session.delete(row)
    await svc.audit(session, device, share, "members", f"移除协作者 {row.display}")
    await session.commit()
    return await _members(session, share)


@router.delete("/{share_id}", status_code=204)
async def revoke(share_id: str, device: Device = Depends(require_device), session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    if svc.RANK[role] < svc.RANK["manager"]:
        raise HTTPException(403, "只有可管理的人能停止分享")
    share.revoked = True
    # 附件跟着删掉：停止分享后谁都下载不了，没必要再占服务器
    for f in (await session.scalars(select(ShareFile).where(ShareFile.share_id == share.id))).all():
        (_files_dir() / f.id).unlink(missing_ok=True)
        await session.delete(f)
    await svc.audit(session, device, share, "revoke", "停止分享")
    await session.commit()
    config_events.bump()


# ---------- 附件（第二期） ----------


def _files_dir() -> Path:
    path = Path(get_settings().data_dir) / "share_files"
    path.mkdir(parents=True, exist_ok=True)
    return path


async def _files(session: AsyncSession, share: ConversationShare) -> list[dict]:
    rows = (await session.scalars(select(ShareFile).where(ShareFile.share_id == share.id).order_by(ShareFile.created_at))).all()
    return [{"id": f.id, "name": f.name, "mime": f.mime, "size": f.size} for f in rows]


@router.post("/{share_id}/files", status_code=201)
async def upload_file(share_id: str, file: UploadFile = File(...), device: Device = Depends(require_device),
                      session: AsyncSession = Depends(get_session)):
    """分享人给这条分享加一个附件。IT 打开 share_attachments 才行；类型按文件头 + 扩展名白名单，大小按 share_attachment_mb。"""
    share, role = await _load(session, share_id, device)
    if role != "owner":
        raise HTTPException(403, "只有分享人能添加附件")
    on, limit = await svc.attachment_limits(session, device)
    if not on:
        raise HTTPException(403, "IT 没有开放分享附件")
    existing = (await session.scalars(select(ShareFile).where(ShareFile.share_id == share.id))).all()
    if len(existing) >= svc.MAX_FILES:
        raise HTTPException(413, f"一条分享最多带 {svc.MAX_FILES} 个附件")
    name = Path((file.filename or "").replace("\\", "/")).name.strip()[:200] or "附件"
    head = await file.read(512)
    mime = svc.sniff_attachment(name, head)
    if mime is None:
        raise HTTPException(415, f"「{name}」不能随分享发出：只收 Word、Excel、PPT、PDF、图片和文本文件")
    total_left = limit * svc.TOTAL_FILES_FACTOR - sum(f.size for f in existing)
    file_id = secrets.token_hex(16)
    path = _files_dir() / file_id
    size = len(head)
    try:
        with path.open("wb") as out:
            out.write(head)
            while chunk := await file.read(1024 * 1024):
                size += len(chunk)
                if size > limit:
                    raise HTTPException(413, f"「{name}」太大：单个附件最大 {limit // 1024 // 1024} MB")
                if size > total_left:
                    raise HTTPException(413, "这条分享的附件加起来太大了")
                out.write(chunk)
    except BaseException:
        path.unlink(missing_ok=True)
        raise
    session.add(ShareFile(id=file_id, share_id=share.id, name=name, mime=mime, size=size))
    await svc.audit(session, device, share, "file", f"添加附件 {name}（{size} 字节）")
    await session.commit()
    return {"id": file_id, "name": name, "mime": mime, "size": size}


@router.delete("/{share_id}/files/{file_id}", status_code=204)
async def delete_file(share_id: str, file_id: str, device: Device = Depends(require_device),
                      session: AsyncSession = Depends(get_session)):
    share, role = await _load(session, share_id, device)
    if role != "owner":
        raise HTTPException(403, "只有分享人能删除附件")
    row = await session.get(ShareFile, file_id)
    if row is None or row.share_id != share.id:
        raise HTTPException(404, "没有这个附件")
    (_files_dir() / row.id).unlink(missing_ok=True)
    await session.delete(row)
    await svc.audit(session, device, share, "file", f"删除附件 {row.name}")
    await session.commit()


@router.get("/{share_id}/files/{file_id}")
async def download_file(share_id: str, file_id: str, device: Device = Depends(require_device),
                        session: AsyncSession = Depends(get_session)):
    """能看这条分享的人才能下载；按附件下载（不在浏览器里直接打开），不让对方猜类型。"""
    share, role = await _load(session, share_id, device)
    row = await session.get(ShareFile, file_id)
    path = _files_dir() / file_id
    if row is None or row.share_id != share.id or not path.is_file():
        raise HTTPException(404, "没有这个附件")
    if role != "owner":
        await svc.audit(session, device, share, "download", f"{svc.display_name(device)} 下载附件 {row.name}")
        await session.commit()
    return FileResponse(path, media_type=row.mime, filename=row.name,
                        headers={"X-Content-Type-Options": "nosniff", "Cache-Control": "no-store"})


# ---------- 手机端查看（第二期）：手机继承绑定那台电脑的员工身份，规则和电脑上一样 ----------

mobile_router = APIRouter(prefix="/api/v1/mobile/shares", tags=["shares"])


async def _mobile_device(authorization: str | None = Header(default=None), session: AsyncSession = Depends(get_session)) -> Device:
    from .mobile import require_mobile  # 避免循环导入

    _, device = await require_mobile(authorization, session)
    return device


@mobile_router.get("")
async def mobile_inbox(device: Device = Depends(_mobile_device), session: AsyncSession = Depends(get_session)):
    """分享给我的（被点名邀请的、所在部门被邀请的）。手机上只能看，不能分享、不能管理。"""
    return await inbox(device, session)


@mobile_router.get("/{share_id}")
async def mobile_open(share_id: str, device: Device = Depends(_mobile_device), session: AsyncSession = Depends(get_session)):
    detail = await open_share(share_id, device, session)
    # 手机只读：名单、权限设置、来源对话都不给
    detail.pop("members", None)
    detail.pop("conversation_id", None)
    detail.pop("settings", None)
    return detail


@mobile_router.get("/{share_id}/files/{file_id}")
async def mobile_download(share_id: str, file_id: str, device: Device = Depends(_mobile_device),
                          session: AsyncSession = Depends(get_session)):
    return await download_file(share_id, file_id, device, session)


@landing_router.get("/s/{share_id}", response_class=HTMLResponse)
async def landing(share_id: str):
    """浏览器打开分享链接：不查库、不显示内容（浏览器里没有设备身份），只给一个「在 FlyknitBuddy 中打开」。"""
    safe = share_id if ID_RE.match(share_id) else ""
    link = html.escape(f"flyknit://share/{safe}") if safe else ""
    button = f'<a class="btn" href="{link}">在 FlyknitBuddy 中打开 · Mở trong FlyknitBuddy · Open in FlyknitBuddy</a>' if safe else ""
    return HTMLResponse(f"""<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex">
<title>FlyknitBuddy</title><style>
body{{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#f4f6f9;
font-family:"Microsoft YaHei UI","Segoe UI",sans-serif;color:#1f2330}}
.card{{max-width:440px;margin:16px;padding:32px;border-radius:16px;background:#fff;box-shadow:0 8px 24px rgba(0,0,0,.08);text-align:center}}
h1{{font-size:18px;margin:0 0 10px}}p{{color:#6b7480;font-size:14px;line-height:1.6;margin:0 0 20px}}
.btn{{display:inline-block;padding:10px 18px;border-radius:10px;background:#3446c9;color:#fff;text-decoration:none;font-size:14px}}
</style></head><body><div class="card"><h1>这是一条 FlyknitBuddy 对话分享</h1>
<p>请在公司电脑的 FlyknitBuddy 员工端里打开查看。<br>Hãy mở bằng FlyknitBuddy trên máy tính công ty.<br>
Open it in the FlyknitBuddy desktop app on your work PC.</p>{button}</div></body></html>""",
                        headers={"Cache-Control": "no-store", "X-Robots-Tag": "noindex"})
