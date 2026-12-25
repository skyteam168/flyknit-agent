"""
跨电脑同步（docs/roaming.md）：同一个员工的几台电脑共用「跟人走」的数据。

- 认人：Device.person_key 相同算同一个人。域账号登录的自动认（domain:<域>\\<账号>，域账号开机时 Windows 已经验证过）；
  本机账号 / Mac / 注册密钥登录的服务端验证不了是谁，不自动认，要 IT 在后台手动关联（person_manual）。
- 开关：安全中心 roaming（默认关、锁定，全厂 / 部门 / 单台）。**两台电脑都打开了**才互相看得到：
  IT 给某个部门关掉，这个部门电脑上的东西也不会被同一个人的其它电脑拿到。
- 只同步跟人走、不涉及这台电脑安全设置的东西：员工自己加的连接器、公司技能库装了哪些、我的快捷指令、AI 学会的技能。
  用量、额度、安全设置、密码保管箱、「以后自动」规则、AI 专用文件夹不同步。
- 所有「属于谁」的判断都在这里按服务端的表算，员工端只拿自己的设备令牌，自称不了是谁。
"""

from __future__ import annotations

import hashlib
import json
import logging
import re
import secrets
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..models import Device, PersonAsset
from . import device_identity, device_security

log = logging.getLogger("flyknit.roaming")

SETTING = "roaming"
KINDS = ("command", "skill", "library_skill")
#: 一个人最多存多少条（含墓碑）
MAX_ITEMS = 600
#: 一条的内容上限（AI 学会的技能只有 SKILL.md，迁移包也是 64KB）
MAX_DATA = 64 * 1024
_NAME = re.compile(r"^[^\x00-\x1f/\\]{1,100}$")


class RoamingError(ValueError):
    """员工能看懂的拒收原因。"""


def auto_key(device: Device) -> str:
    """域账号登录的自动认人；其余的认不了（返回空）。"""
    if device.login_method != "domain":
        return ""
    domain = (device.domain or "").strip().lower()
    account = device_identity.account_key(device.user_name)
    if not domain or not account:
        return ""
    return f"domain:{domain}\\{account}"[:200]


def refresh(device: Device) -> None:
    """注册、心跳时调用：IT 没手动改过就按域账号重算。调用方负责 commit。"""
    if not device.person_manual:
        device.person_key = auto_key(device)


async def enabled(session: AsyncSession, device: Device) -> bool:
    effective = await device_security.effective_for(session, device)
    return bool(effective.get(SETTING, {}).get("value"))


async def group(session: AsyncSession, device: Device) -> list[Device]:
    """同一个人的电脑（含它自己，自己排第一），不管开关。没认出是谁就只有它自己。"""
    if not device.person_key:
        return [device]
    rows = await session.scalars(select(Device).where(Device.person_key == device.person_key).order_by(Device.id))
    others = [d for d in rows.all() if d.id != device.id]
    return [device, *others]


async def same_person(session: AsyncSession, device: Device) -> list[Device]:
    """
    同步时算「同一个人」的电脑：这台打开了开关、对方也打开了、对方没被停用。
    这台没打开就只有它自己（自己的数据照旧能用）。
    """
    if not device.person_key or not await enabled(session, device):
        return [device]
    out = [device]
    for d in (await group(session, device))[1:]:
        if not d.disabled and await enabled(session, d):
            out.append(d)
    return out


async def person_of(session: AsyncSession, device: Device) -> str:
    """能同步时返回 person_key，否则空（开关关着、没认出是谁）。"""
    if not device.person_key or not await enabled(session, device):
        return ""
    return device.person_key


# ---------- IT 手动关联 ----------
async def link(session: AsyncSession, a: Device, b: Device) -> str:
    """把 b（和 b 原来那一组）并到 a 这个人名下。返回 person_key。调用方负责 commit。"""
    if a.id == b.id:
        raise RoamingError("不能和自己关联")
    key = a.person_key or b.person_key or f"manual:{secrets.token_hex(8)}"
    old = b.person_key
    if old and old != key:
        rows = await session.scalars(select(Device).where(Device.person_key == old))
        for d in rows.all():
            d.person_key = key
            d.person_manual = True
        # 原来那个人的个人资产并过来（同名的以 a 这边为准）
        await _merge_assets(session, old, key)
    for d in (a, b):
        d.person_key = key
        d.person_manual = True
    log.info("关联电脑 a=%s b=%s person=%s", a.id, b.id, key)
    return key


async def unlink(session: AsyncSession, device: Device) -> None:
    """让这台电脑单独算一个人（域账号的也不再自动认）。个人资产留在原来那个人名下。调用方负责 commit。"""
    device.person_key = ""
    device.person_manual = True
    log.info("解除关联 device=%s", device.id)


def reset(device: Device) -> None:
    """恢复自动认人（域账号的重新按账号认）。"""
    device.person_manual = False
    refresh(device)


async def _merge_assets(session: AsyncSession, old: str, new: str) -> None:
    have = {(r.kind, r.name) for r in (await session.scalars(select(PersonAsset).where(PersonAsset.person_key == new))).all()}
    for row in (await session.scalars(select(PersonAsset).where(PersonAsset.person_key == old))).all():
        if (row.kind, row.name) in have:
            await session.delete(row)
        else:
            row.person_key = new


# ---------- 个人资产 ----------
def digest(data: str) -> str:
    return hashlib.sha256(data.encode("utf-8")).hexdigest()


def asset_out(row: PersonAsset) -> dict[str, Any]:
    return {"kind": row.kind, "name": row.name, "data": "" if row.deleted else row.data,
            "digest": row.digest, "deleted": row.deleted, "updated_at": row.updated_at}


def _check(kind: str, name: str, data: str) -> None:
    if kind not in KINDS:
        raise RoamingError("不认识的类型")
    if not _NAME.match(name or ""):
        raise RoamingError("名字不对")
    if len(data.encode("utf-8")) > MAX_DATA:
        raise RoamingError("内容太大，不同步")
    if kind == "library_skill":
        if data:
            raise RoamingError("公司技能库的技能只记名字")
        return
    try:
        parsed = json.loads(data)
    except ValueError as exc:
        raise RoamingError("内容看不懂") from exc
    if not isinstance(parsed, dict):
        raise RoamingError("内容看不懂")
    if kind == "skill":
        # 只收 AI 复盘出来的那种（员工端导入时还会再查一遍，和迁移包同一套规则）
        content = parsed.get("content")
        if not isinstance(content, str) or "source: learned" not in content:
            raise RoamingError("只同步 AI 学会的技能")


async def list_assets(session: AsyncSession, person: str) -> list[PersonAsset]:
    rows = await session.scalars(select(PersonAsset).where(PersonAsset.person_key == person).order_by(PersonAsset.id))
    return list(rows.all())


async def put_asset(session: AsyncSession, device: Device, person: str, kind: str, name: str, data: str) -> PersonAsset:
    _check(kind, name, data)
    row = await session.scalar(select(PersonAsset).where(
        PersonAsset.person_key == person, PersonAsset.kind == kind, PersonAsset.name == name))
    if row is None:
        count = len(await list_assets(session, person))
        if count >= MAX_ITEMS:
            raise RoamingError(f"每人最多同步 {MAX_ITEMS} 项")
        row = PersonAsset(person_key=person, kind=kind, name=name)
        session.add(row)
    row.data = data
    row.digest = digest(data)
    row.deleted = False
    row.device_id = device.id
    await session.commit()
    return row


async def delete_asset(session: AsyncSession, device: Device, person: str, kind: str, name: str) -> None:
    if kind not in KINDS:
        raise RoamingError("不认识的类型")
    row = await session.scalar(select(PersonAsset).where(
        PersonAsset.person_key == person, PersonAsset.kind == kind, PersonAsset.name == name))
    if row is None or row.deleted:
        return
    row.data = ""
    row.digest = ""
    row.deleted = True
    row.device_id = device.id
    await session.commit()
