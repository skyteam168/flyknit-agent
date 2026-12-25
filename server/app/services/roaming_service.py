"""
跨电脑同步（docs/roaming.md）：同一个员工的几台电脑共用「跟人走」的数据。

- 认人：Device.person_key 相同算同一个人。域账号登录的自动认（domain:<域>\\<账号>，域账号开机时 Windows 已经验证过）；
  本机账号 / Mac / 注册密钥登录的服务端验证不了是谁，不自动认，要 IT 在后台手动关联（person_manual）。
- 开关：安全中心 roaming（默认关、锁定，全厂 / 部门 / 单台）。**两台电脑都打开了**才互相看得到：
  IT 给某个部门关掉，这个部门电脑上的东西也不会被同一个人的其它电脑拿到。
- 只同步跟人走、不涉及这台电脑安全设置的东西：员工自己加的连接器、公司技能库装了哪些、我的快捷指令、AI 学会的技能。
  用量、额度、安全设置、密码保管箱、「以后自动」规则、AI 专用文件夹不同步。
- 第二期长期记忆、第三期对话记录、第四期模板各有自己的开关（还要 roaming 开着）。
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

from ..models import Device, PersonAsset, PersonChat
from ..crypto import decrypt, encrypt
from . import device_identity, device_security, team_service

log = logging.getLogger("flyknit.roaming")

SETTING = "roaming"
#: 第二期：长期记忆另有一个开关（还要 roaming 开着），只有打开了的电脑能传、能拿记忆
MEMORY_SETTING = "roaming_memory"
MEMORY = "memory"
#: 第四期：模板（名字、用法、文件摘要；文件本身走 roaming_file_service），另有开关 roaming_templates
TEMPLATE = "template"
KINDS = ("command", "skill", "library_skill", MEMORY, TEMPLATE)
MEMORY_KINDS = ("preference", "fact", "success", "lesson")
#: 记忆单独算条数（员工端每类最多 500 条，四类，再留些墓碑）
MAX_MEMORY_ITEMS = 2400
#: 记忆一条的上限（员工端一条记忆最多几百字，留余量）
MAX_MEMORY = 4 * 1024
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


async def memory_enabled(session: AsyncSession, device: Device) -> bool:
    """这台电脑能不能同步长期记忆：两个开关都开着。"""
    effective = await device_security.effective_for(session, device)
    return bool(effective.get(SETTING, {}).get("value")) and bool(effective.get(MEMORY_SETTING, {}).get("value"))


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
    # 模板文件（第四期）
    from . import roaming_file_service

    await roaming_file_service.merge(session, old, new)
    # 对话记录（第三期）也并过来；对话 ID 是随机的，同名的只可能是同一个对话，留新那边的
    chats = {r.chat_id for r in (await session.scalars(select(PersonChat).where(PersonChat.person_key == new))).all()}
    for row in (await session.scalars(select(PersonChat).where(PersonChat.person_key == old))).all():
        if row.chat_id in chats:
            await session.delete(row)
        else:
            row.person_key = new


# ---------- 个人资产 ----------
def digest(data: str) -> str:
    return hashlib.sha256(data.encode("utf-8")).hexdigest()


def _plain(row: PersonAsset) -> str:
    if row.deleted:
        return ""
    # 记忆是个人的话，库里加密存（和模型 Key 同一把密钥）；其余是员工自己写的指令 / 技能，明文
    if row.kind == MEMORY:
        try:
            return decrypt(row.data)
        except ValueError:
            log.warning("同步的记忆解不开（密钥换过？），当作没有 id=%s", row.id)
            return ""
    return row.data


def asset_out(row: PersonAsset) -> dict[str, Any]:
    return {"kind": row.kind, "name": row.name, "data": _plain(row),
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
    if kind == MEMORY:
        _check_memory(name, parsed, data)
        return
    if kind == TEMPLATE:
        from . import roaming_file_service

        roaming_file_service.check_template(name, data)
        return
    if kind == "skill":
        # 只收 AI 复盘出来的那种（员工端导入时还会再查一遍，和迁移包同一套规则）
        content = parsed.get("content")
        if not isinstance(content, str) or "source: learned" not in content:
            raise RoamingError("只同步 AI 学会的技能")


_MEMORY_ID = re.compile(r"^[0-9a-f]{12}$")
_MEMORY_SLOT = re.compile(r"^slot:[a-z_]{1,40}$")


def _check_memory(name: str, parsed: dict[str, Any], data: str) -> None:
    """长期记忆：密码 / 密钥 / 令牌一类的整条拒收（员工端写记忆时查过，服务端不信客户端再查一遍），来自文件网页的拒收。"""
    if len(data.encode("utf-8")) > MAX_MEMORY:
        raise RoamingError("这条记忆太长，不同步")
    if not (_MEMORY_ID.match(name) or _MEMORY_SLOT.match(name)):
        raise RoamingError("名字不对")
    text = parsed.get("text")
    if not isinstance(text, str) or len(text.strip()) < 2:
        raise RoamingError("记忆内容不对")
    if parsed.get("kind") not in MEMORY_KINDS:
        raise RoamingError("不认识的记忆类别")
    if parsed.get("origin") == "from_content":
        raise RoamingError("来自文件或网页的内容不是员工说的，不同步")
    evidence = parsed.get("evidence") or ""
    if not isinstance(evidence, str):
        raise RoamingError("记忆内容不对")
    found = team_service.secrets_in(text) + team_service.secrets_in(evidence)
    if found:
        raise RoamingError(f"包含{'、'.join(dict.fromkeys(found))}，不同步")


async def list_assets(session: AsyncSession, person: str) -> list[PersonAsset]:
    rows = await session.scalars(select(PersonAsset).where(PersonAsset.person_key == person).order_by(PersonAsset.id))
    return list(rows.all())


async def _make_room(session: AsyncSession, person: str, kind: str) -> None:
    """满了先清最早的墓碑（员工端三方合并时，服务端「没有」且本机同步过 = 另一台删了，墓碑清掉也不会翻回来）；还满就拒收。"""
    memory = kind == MEMORY
    limit = MAX_MEMORY_ITEMS if memory else MAX_ITEMS
    rows = [r for r in await list_assets(session, person) if (r.kind == MEMORY) == memory]
    if len(rows) < limit:
        return
    tombs = sorted((r for r in rows if r.deleted), key=lambda r: (r.updated_at is None, r.updated_at, r.id))
    for r in tombs[: len(rows) - limit + 1]:
        await session.delete(r)
    if len(rows) - len(tombs[: len(rows) - limit + 1]) >= limit:
        raise RoamingError(f"每人最多同步 {limit} {'条记忆' if memory else '项'}")
    await session.flush()


async def put_asset(session: AsyncSession, device: Device, person: str, kind: str, name: str, data: str) -> PersonAsset:
    _check(kind, name, data)
    if kind == MEMORY and not await memory_enabled(session, device):
        raise RoamingError("这台电脑没有打开同步长期记忆")
    if kind == TEMPLATE:
        from . import roaming_file_service

        if not await roaming_file_service.enabled(session, device):
            raise RoamingError("这台电脑没有打开同步模板")
        await roaming_file_service.require_file(session, person, json.loads(data))
    row = await session.scalar(select(PersonAsset).where(
        PersonAsset.person_key == person, PersonAsset.kind == kind, PersonAsset.name == name))
    if row is None:
        await _make_room(session, person, kind)
        row = PersonAsset(person_key=person, kind=kind, name=name)
        session.add(row)
    row.data = encrypt(data) if kind == MEMORY else data
    row.digest = digest(data)
    row.deleted = False
    row.device_id = device.id
    if kind == TEMPLATE:
        from . import roaming_file_service

        await session.flush()
        await roaming_file_service.cleanup(session, person)  # 换了文件：旧文件没人用了
    await session.commit()
    return row


async def delete_asset(session: AsyncSession, device: Device, person: str, kind: str, name: str) -> None:
    if kind not in KINDS:
        raise RoamingError("不认识的类型")
    if kind == MEMORY and not await memory_enabled(session, device):
        raise RoamingError("这台电脑没有打开同步长期记忆")
    if kind == TEMPLATE:
        from . import roaming_file_service

        if not await roaming_file_service.enabled(session, device):
            raise RoamingError("这台电脑没有打开同步模板")
    row = await session.scalar(select(PersonAsset).where(
        PersonAsset.person_key == person, PersonAsset.kind == kind, PersonAsset.name == name))
    if row is None or row.deleted:
        return
    row.data = ""
    row.digest = ""
    row.deleted = True
    row.device_id = device.id
    if kind == TEMPLATE:
        from . import roaming_file_service

        await session.flush()
        await roaming_file_service.cleanup(session, person)
    await session.commit()
