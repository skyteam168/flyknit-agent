"""分享对话（docs/conversation-share.md）：认人、算权限、写审计。

认人按域账号：同一个人换电脑、多台电脑都是同一个人。本机账号登录的（不在域里）按「这台电脑 + 账号」认，
换电脑就是另一个人——本机账号本来就只在这台电脑上有效。

权限（全部在这里判断，界面只是跟着显示）：
- 分享人 owner：什么都能做；
- 协作者 manager（可管理）：改范围和权限设置、加人 / 移除人 / 改角色、停止分享；
- 协作者 reader（可阅读）：只读；权限设置里「谁可以查看、添加、移除协作者」选了「可阅读的用户」时，
  能看名单、邀请别人（只能邀请成可阅读）、移除可阅读的人；
- 范围 department：分享人部门里的人可阅读；company：全公司可阅读。
- 部门外（范围设成全公司、邀请别的部门的人或部门）：IT 打开 share_outside_department（按分享人的电脑算）
  并且这条分享的「允许分享到部门外」开着；「只有可管理的人能分享到部门外」开着时可阅读的人不行。
"""

from __future__ import annotations

import logging
from typing import Any

from sqlalchemy import desc, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import AuditLog, ConversationShare, Device, ShareMember
from . import device_security
from .department_store import key as dept_key
from .device_identity import account_key

log = logging.getLogger("flyknit.audit")

SCOPES = ("invited", "department", "company")
ROLES = ("reader", "manager")
RANK = {"": 0, "reader": 1, "manager": 2, "owner": 3}

MAX_MESSAGES = 300
MAX_MESSAGE_CHARS = 200_000
MAX_TOTAL_CHARS = 3_000_000


class ShareError(Exception):
    def __init__(self, status: int, message: str):
        super().__init__(message)
        self.status = status
        self.message = message


def person_key(device: Device) -> str:
    account = account_key(device.user_name)
    if not account:
        return f"device:{device.id}"
    if device.login_method == "domain" and (device.domain or "").strip():
        return f"{device.domain.strip().lower()}\\{account}"
    return f"local:{(device.machine_guid or str(device.id)).lower()}\\{account}"


def display_name(device: Device) -> str:
    return (device.owner or "").strip() or (device.user_name or "").strip() or device.machine_name


async def _effective(session: AsyncSession, device: Device | None) -> dict[str, dict[str, Any]]:
    if device is None:
        from . import security_settings, settings_store

        shared = await settings_store.get_security(session)
        return security_settings.effective(global_values=shared.get("values"), global_locks=shared.get("locks"))
    return await device_security.effective_for(session, device)


async def allowed(session: AsyncSession, device: Device | None) -> tuple[bool, bool]:
    """（能不能分享对话，能不能分享到部门外）"""
    eff = await _effective(session, device)
    on = bool(eff["conversation_share"]["value"])
    return on, on and bool(eff["share_outside_department"]["value"])


async def role_of(session: AsyncSession, share: ConversationShare, device: Device) -> str:
    """这台电脑的人对这条分享是什么角色；看不了返回空串。"""
    me = person_key(device)
    if me == share.owner_person:
        return "owner"
    best = ""
    members = (await session.scalars(select(ShareMember).where(ShareMember.share_id == share.id))).all()
    my_dept = dept_key(device.department)
    for m in members:
        hit = (m.kind == "person" and m.member_key == me) or (m.kind == "department" and my_dept and dept_key(m.member_key) == my_dept)
        if hit and RANK[m.role] > RANK[best]:
            best = m.role
    if not best:
        if share.scope == "company":
            best = "reader"
        elif share.scope == "department" and my_dept and my_dept == dept_key(share.owner_department):
            best = "reader"
    return best


async def person_department(session: AsyncSession, key: str) -> tuple[str, str] | None:
    """（显示名，部门）：这个人最近在线那台电脑上的；找不到这个人返回 None。"""
    for d in (await session.scalars(select(Device).order_by(desc(Device.last_seen), desc(Device.id)))).all():
        if person_key(d) == key:
            return display_name(d), d.department or ""
    return None


async def outside_department(session: AsyncSession, share: ConversationShare, kind: str, member_key: str) -> bool:
    owner = dept_key(share.owner_department)
    if kind == "department":
        return dept_key(member_key) != owner or not owner
    found = await person_department(session, member_key)
    return found is None or not owner or dept_key(found[1]) != owner


async def check_outside(session: AsyncSession, share: ConversationShare, role: str) -> None:
    """要分享到部门外：IT 允许（按分享人的电脑）、这条分享允许、可阅读的人有没有这个权限。"""
    owner_device = await session.get(Device, share.owner_device_id) if share.owner_device_id else None
    _, it_outside = await allowed(session, owner_device)
    if not it_outside:
        raise ShareError(403, "IT 只允许把对话分享给本部门")
    if not share.allow_outside:
        raise ShareError(403, "这条分享没有打开「允许分享到部门外」")
    if share.outside_managers_only and RANK[role] < RANK["manager"]:
        raise ShareError(403, "只有可管理的人能把对话分享到部门外")


def can_see_members(share: ConversationShare, role: str) -> bool:
    return RANK[role] >= RANK["manager"] or (share.member_admin == "reader" and RANK[role] >= RANK["reader"])


def clean_messages(raw: Any) -> list[dict[str, str]]:
    if not isinstance(raw, list) or not raw:
        raise ShareError(400, "没有选中要分享的消息")
    if len(raw) > MAX_MESSAGES:
        raise ShareError(413, f"一次最多分享 {MAX_MESSAGES} 条消息")
    out: list[dict[str, str]] = []
    total = 0
    for item in raw:
        if not isinstance(item, dict):
            continue
        role = item.get("role")
        content = item.get("content")
        if role not in ("user", "assistant") or not isinstance(content, str) or not content.strip():
            continue
        if len(content) > MAX_MESSAGE_CHARS:
            raise ShareError(413, "有一条消息太长，分享不了")
        total += len(content)
        at = item.get("at") if isinstance(item.get("at"), str) else ""
        out.append({"role": role, "content": content, "at": at[:40]})
    if not out:
        raise ShareError(400, "没有选中要分享的消息")
    if total > MAX_TOTAL_CHARS:
        raise ShareError(413, "选中的内容太多，少选几条再分享")
    return out


async def audit(session: AsyncSession, device: Device, share: ConversationShare, action: str, summary: str) -> None:
    """写一条审计（不写对话内容）。调用方负责 commit。"""
    session.add(AuditLog(
        device_id=device.id, machine_name=device.machine_name, user_name=device.user_name,
        conversation_id=share.conversation_id if person_key(device) == share.owner_person else "",
        tool_name=f"share.{action}", arguments="", scene="share", risk="auto", decision="auto", status="ok",
        summary=f"[{share.id}]「{share.title}」{summary}"[:2000], actor="share",
    ))
    log.info("分享 %s share=%s device=%s %s", action, share.id, device.id, summary)


# ---------- 第二期：到期、通知、附件 ----------

from datetime import datetime, timedelta, timezone  # noqa: E402

MAX_EXPIRY_DAYS = 365
#: 一条分享里附件总大小上限：单个上限的 5 倍
TOTAL_FILES_FACTOR = 5
MAX_FILES = 20


def _aware(dt: datetime | None) -> datetime | None:
    if dt is None:
        return None
    return dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)


def expired(share: ConversationShare, now: datetime | None = None) -> bool:
    end = _aware(share.expires_at)
    return bool(end and end <= (now or datetime.now(timezone.utc)))


def expiry_from_days(days: int) -> datetime | None:
    """0 = 一直有效；1～365 天。"""
    if days <= 0:
        return None
    if days > MAX_EXPIRY_DAYS:
        raise ShareError(400, f"有效期最长 {MAX_EXPIRY_DAYS} 天")
    return datetime.now(timezone.utc) + timedelta(days=days)


NOTICE_PREFIX = "share-"


def notice_id(share_id: str) -> str:
    return NOTICE_PREFIX + share_id


async def notices_for(session: AsyncSession, device: Device) -> list[dict[str, Any]]:
    """
    消息中心里的「X 分享了对话给你」：我被点名邀请的、我所在部门被邀请的（全公司 / 本部门范围的不发，那是「拿到链接就能看」）。
    不另存通知表：按分享和协作者现算，停止分享、过期、IT 关掉、把我移除了就自然消失。
    """
    me = person_key(device)
    my_dept = dept_key(device.department)
    rows = (await session.scalars(select(ShareMember))).all()
    picked: dict[str, ShareMember] = {}
    for m in rows:
        hit = (m.kind == "person" and m.member_key == me) or (m.kind == "department" and my_dept and dept_key(m.member_key) == my_dept)
        if hit and (m.share_id not in picked or m.created_at < picked[m.share_id].created_at):
            picked[m.share_id] = m
    out = []
    for share_id, member in picked.items():
        share = await session.get(ConversationShare, share_id)
        if share is None or share.revoked or expired(share) or share.owner_person == me:
            continue
        owner_device = await session.get(Device, share.owner_device_id) if share.owner_device_id else None
        if not (await allowed(session, owner_device))[0]:
            continue
        added = _aware(member.created_at)
        updated = _aware(share.content_updated_at)
        is_update = bool(updated and added and updated > added)
        out.append({"share": share, "member": member, "updated": is_update,
                    "at": updated if is_update else added})
    return out


# 附件：只收常见办公文件和图片。按文件头认类型，扩展名也要对得上；程序、脚本、网页（html / svg）一律不收
_SIGNATURES: list[tuple[bytes, str, tuple[str, ...]]] = [
    (b"\x89PNG\r\n\x1a\n", "image/png", ("png",)),
    (b"\xff\xd8\xff", "image/jpeg", ("jpg", "jpeg")),
    (b"GIF87a", "image/gif", ("gif",)),
    (b"GIF89a", "image/gif", ("gif",)),
    (b"%PDF-", "application/pdf", ("pdf",)),
    # docx / xlsx / pptx 都是 zip；宏文件（docm / xlsm）不收
    (b"PK\x03\x04", "application/zip", ("docx", "xlsx", "pptx")),
    # 老版本 doc / xls / ppt
    (b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1", "application/x-ole-storage", ("doc", "xls", "ppt")),
]
_TEXT_EXT = ("txt", "csv", "md", "log", "json")
_OOXML = {
    "docx": "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    "xlsx": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
    "pptx": "application/vnd.openxmlformats-officedocument.presentationml.presentation",
}
_OLE = {"doc": "application/msword", "xls": "application/vnd.ms-excel", "ppt": "application/vnd.ms-powerpoint"}


def sniff_attachment(name: str, head: bytes) -> str | None:
    """能收就返回 MIME，不能收返回 None。"""
    ext = name.rsplit(".", 1)[-1].lower() if "." in name else ""
    if head.startswith(b"RIFF") and head[8:12] == b"WEBP" and ext == "webp":
        return "image/webp"
    for magic, mime, exts in _SIGNATURES:
        if head.startswith(magic):
            if ext not in exts:
                return None
            return _OOXML.get(ext) or _OLE.get(ext) or mime
    if ext in _TEXT_EXT:
        if b"\x00" in head:
            return None
        try:
            head.decode("utf-8")
        except UnicodeDecodeError as e:
            # 头部刚好切在多字节字符中间不算错
            if e.start < len(head) - 4:
                return None
        return "text/csv" if ext == "csv" else "text/markdown" if ext == "md" else "application/json" if ext == "json" else "text/plain"
    return None


async def attachment_limits(session: AsyncSession, device: Device | None) -> tuple[bool, int]:
    """（能不能带附件，单个文件上限字节数）"""
    eff = await _effective(session, device)
    on = bool(eff["conversation_share"]["value"]) and bool(eff["share_attachments"]["value"])
    return on, int(eff["share_attachment_mb"]["value"]) * 1024 * 1024
