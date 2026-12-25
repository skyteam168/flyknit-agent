"""
跨电脑同步第四期：模板（docs/roaming.md「模板」）。

模板 = 一个文件 + 名字 + 什么时候用。名字、用法、文件名、文件的 SHA-256 作为一项个人资产（PersonAsset，kind=template）
走第一期同一套三方合并；文件本身按 SHA-256 单独传一份（PUT /files/{sha256}），加密后放在 data_dir/roaming/files/<id>。

- 只有 roaming 和 roaming_templates 都开着的电脑能传、能拿（两台都开才互相看到）；
- 先传文件、再写模板那一项：写模板时文件必须已经在服务器上（同一个人的），对不上拒收；
- 只收办公文档、PDF、文本、表格、常见图片（和员工端「存成模板」同一张表），一个不超过 MAX_FILE_BYTES，
  每人文件加起来不超过 MAX_PERSON_BYTES；收到的内容按 SHA-256 核对，对不上拒收；
- 没有模板再用到的文件清掉（刚传上来、模板那一项还没写的留一天）。
"""

from __future__ import annotations

import hashlib
import json
import logging
import re
from datetime import timedelta
from pathlib import Path
from typing import Any

from sqlalchemy import func, select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..crypto import _fernet
from ..models import Device, PersonAsset, PersonFile, utcnow
from . import device_security
from .roaming_service import SETTING, RoamingError

log = logging.getLogger("flyknit.roaming")

TEMPLATES_SETTING = "roaming_templates"
TEMPLATE = "template"
#: 一个模板文件的上限（员工端更大的模板不同步，只留在本机）
MAX_FILE_BYTES = 25 * 1024 * 1024
#: 一个人所有模板文件加起来的上限
MAX_PERSON_BYTES = 1024 * 1024 * 1024
#: 和员工端 TemplateStore.MaxName / MaxUsage 一致
MAX_NAME = 40
MAX_USAGE = 300
#: 和员工端 TemplateStore.Extensions 一致：网页、脚本、可执行文件一律不收
EXTENSIONS = frozenset({
    ".docx", ".doc", ".xlsx", ".xls", ".xlsm", ".csv", ".pptx", ".ppt", ".pdf", ".md", ".txt", ".png", ".jpg", ".jpeg", ".webp",
})
#: 传上来还没被模板用到的文件留多久（员工端先传文件、再写模板那一项，中间断了下次会接着写）
PENDING = timedelta(days=1)
_SHA = re.compile(r"^[0-9a-f]{64}$")
_TEMPLATE_ID = re.compile(r"^tpl_[0-9a-f]{12}$")
_FILE_NAME = re.compile(r"^[^\x00-\x1f/\\:*?\"<>|]{1,200}$")


async def enabled(session: AsyncSession, device: Device) -> bool:
    effective = await device_security.effective_for(session, device)
    return bool(effective.get(SETTING, {}).get("value")) and bool(effective.get(TEMPLATES_SETTING, {}).get("value"))


def check_sha(sha: str) -> None:
    if not _SHA.match(sha or ""):
        raise RoamingError("文件摘要不对")


def _root() -> Path:
    return Path(get_settings().data_dir) / "roaming" / "files"


def _path(row: PersonFile) -> Path:
    return _root() / str(row.id)


def has_blob(row: PersonFile) -> bool:
    return _path(row).is_file()


async def find(session: AsyncSession, person: str, sha: str) -> PersonFile | None:
    check_sha(sha)
    return await session.scalar(select(PersonFile).where(PersonFile.person_key == person, PersonFile.sha256 == sha))


async def put_file(session: AsyncSession, device: Device, person: str, sha: str, content: bytes) -> PersonFile:
    """收一个模板文件。同一个人已经有同样内容的直接返回。"""
    check_sha(sha)
    if not content:
        raise RoamingError("文件是空的")
    if len(content) > MAX_FILE_BYTES:
        raise RoamingError(f"文件超过 {MAX_FILE_BYTES // 1024 // 1024}MB，不同步")
    if hashlib.sha256(content).hexdigest() != sha:
        raise RoamingError("文件内容和摘要对不上")
    row = await find(session, person, sha)
    if row is not None and _path(row).is_file():
        return row
    await cleanup(session, person)
    total = await session.scalar(select(func.coalesce(func.sum(PersonFile.size), 0)).where(PersonFile.person_key == person)) or 0
    if total + len(content) > MAX_PERSON_BYTES:
        raise RoamingError("服务器上你的模板已经太多了，删掉几个不用的再同步")
    if row is None:
        row = PersonFile(person_key=person, sha256=sha, size=len(content), device_id=device.id)
        session.add(row)
        await session.flush()
    path = _path(row)
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_suffix(".tmp")
    temp.write_bytes(_fernet().encrypt(content))
    temp.replace(path)
    await session.commit()
    return row


async def read_file(session: AsyncSession, person: str, sha: str) -> bytes | None:
    row = await find(session, person, sha)
    if row is None:
        return None
    try:
        content = _fernet().decrypt(_path(row).read_bytes())
    except Exception:  # noqa: BLE001 — 文件丢了 / 密钥换过：当作没有，员工端本机那份会再传上来
        log.warning("同步的模板文件读不出来 id=%s", row.id)
        return None
    return content if hashlib.sha256(content).hexdigest() == sha else None


def check_template(name: str, data: str) -> dict[str, Any]:
    """模板那一项的外形（文件在不在由 put_asset 查）。"""
    if not _TEMPLATE_ID.match(name or ""):
        raise RoamingError("模板编号不对")
    try:
        parsed = json.loads(data)
    except ValueError as exc:
        raise RoamingError("内容看不懂") from exc
    if not isinstance(parsed, dict):
        raise RoamingError("内容看不懂")
    title = parsed.get("name")
    usage = parsed.get("usage", "")
    file_name = parsed.get("file_name")
    size = parsed.get("size")
    if not isinstance(title, str) or not title.strip() or len(title) > MAX_NAME:
        raise RoamingError("模板名字不对")
    if not isinstance(usage, str) or len(usage) > MAX_USAGE:
        raise RoamingError("模板用法太长")
    if not isinstance(file_name, str) or not _FILE_NAME.match(file_name) or file_name.strip(" .") != file_name.strip():
        raise RoamingError("文件名不对")
    if Path(file_name).suffix.lower() not in EXTENSIONS:
        raise RoamingError("这类文件不能存成模板")
    if not isinstance(size, int) or isinstance(size, bool) or not 0 < size <= MAX_FILE_BYTES:
        raise RoamingError("文件大小不对")
    check_sha(parsed.get("sha256") or "")
    return parsed


async def require_file(session: AsyncSession, person: str, parsed: dict[str, Any]) -> None:
    row = await find(session, person, parsed["sha256"])
    if row is None or row.size != parsed["size"] or not _path(row).is_file():
        raise RoamingError("模板文件还没传上来")


async def cleanup(session: AsyncSession, person: str) -> None:
    """清掉没有模板再用到的文件（刚传上来的留一天）。"""
    used: set[str] = set()
    rows = await session.scalars(select(PersonAsset).where(
        PersonAsset.person_key == person, PersonAsset.kind == TEMPLATE, PersonAsset.deleted.is_(False)))
    for row in rows.all():
        try:
            used.add(json.loads(row.data).get("sha256") or "")
        except (ValueError, AttributeError):
            continue
    cutoff = utcnow() - PENDING
    for f in (await session.scalars(select(PersonFile).where(PersonFile.person_key == person))).all():
        created = f.created_at
        if created is not None and created.tzinfo is None:
            created = created.replace(tzinfo=cutoff.tzinfo)
        if f.sha256 in used or (created is not None and created > cutoff):
            continue
        try:
            _path(f).unlink(missing_ok=True)
        except OSError:
            log.warning("删不掉同步的模板文件 id=%s", f.id)
            continue
        await session.delete(f)
    await session.flush()


async def merge(session: AsyncSession, old: str, new: str) -> None:
    """IT 关联两组电脑时文件跟着并过去；同样内容新那边已经有的，删掉旧的。"""
    have = {r.sha256 for r in (await session.scalars(select(PersonFile).where(PersonFile.person_key == new))).all()}
    for row in (await session.scalars(select(PersonFile).where(PersonFile.person_key == old))).all():
        if row.sha256 in have:
            try:
                _path(row).unlink(missing_ok=True)
            except OSError:
                pass
            await session.delete(row)
        else:
            row.person_key = new
