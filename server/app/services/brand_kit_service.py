"""
品牌素材库（docs/brand-kits.md）：校验、文件存取、员工端下发。

- 总开关在 settings 表的 brand_kits（默认关）：关着时员工端拿到 enabled=false、没有素材，文件也下载不了；
- 范围在服务端执行（item_scope）：员工端拿不到范围外素材的任何内容，按 ID 直接下载文件也会 404；
- 文件只收 PNG / JPG / WEBP / SVG，按文件头认类型（不信扩展名和浏览器给的 Content-Type）；
  SVG 里有脚本、事件属性、外部引用的拒收（员工端会把 Logo 嵌进 AI 写的 HTML 里画图）。
- 服务端没有图片库，尺寸从文件头读，读不出来就记 0。
"""

from __future__ import annotations

import hashlib
import re
import secrets
import struct
from pathlib import Path
from typing import Any

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..models import BrandKit, Device
from . import item_scope, settings_store

SETTINGS_KEY = "brand_kits"
DEFAULT_SETTINGS = {"enabled": False}

MAX_ASSET_BYTES = 5 * 1024 * 1024
MAX_ASSETS = 12
MAX_COLORS = 12
MAX_FONTS = 6
MAX_GUIDELINES = 4000
#: 一台电脑最多下发几套（全公司一套 + 部门的）
MAX_CLIENT_KITS = 3
KINDS = ("logo", "image")
MIME_EXT = {"image/png": "png", "image/jpeg": "jpg", "image/webp": "webp", "image/svg+xml": "svg"}

_ID = re.compile(r"^[a-z0-9][a-z0-9_-]{1,39}$")
_ASSET_ID = re.compile(r"^[a-z0-9]{6,20}$")
_HEX = re.compile(r"^#[0-9A-Fa-f]{6}$")
#: SVG 里不许有的东西：脚本、事件属性、外部引用、内嵌 HTML
_SVG_BAD = re.compile(r"<\s*script|<\s*foreignObject|\son[a-z]+\s*=|javascript:|(?:href|src)\s*=\s*[\"']\s*(?:https?:|//|file:)|@import|<!ENTITY",
                      re.IGNORECASE)


class BrandError(ValueError):
    pass


async def get_settings_value(session: AsyncSession) -> dict:
    value = await settings_store.get_value(session, SETTINGS_KEY, DEFAULT_SETTINGS)
    return {"enabled": bool(value.get("enabled", False))}


async def set_settings_value(session: AsyncSession, enabled: bool) -> dict:
    await settings_store.set_value(session, SETTINGS_KEY, {"enabled": bool(enabled)})
    return {"enabled": bool(enabled)}


def valid_id(value: str) -> bool:
    return bool(_ID.match(value))


def new_id() -> str:
    return "bk_" + secrets.token_hex(5)


def storage(kit_id: str) -> Path:
    if not valid_id(kit_id):
        raise BrandError("编号不对")
    return Path(get_settings().data_dir) / "brand" / kit_id


def asset_path(kit: BrandKit, asset_id: str) -> Path | None:
    if not _ASSET_ID.match(asset_id or ""):
        return None
    for a in kit.assets or []:
        if a.get("id") == asset_id:
            path = storage(kit.id) / a["file"]
            return path if path.is_file() else None
    return None


# ---------- 字段清理 ----------

def clean_colors(raw: list[dict] | None) -> list[dict]:
    out = []
    for c in (raw or [])[:MAX_COLORS]:
        hex_ = str(c.get("hex", "")).strip()
        if not hex_:
            continue
        if not hex_.startswith("#"):
            hex_ = "#" + hex_
        if not _HEX.match(hex_):
            raise BrandError(f"颜色要写成 #RRGGBB：{c.get('hex')}")
        out.append({"name": str(c.get("name", "")).strip()[:30], "hex": hex_.upper(), "usage": str(c.get("usage", "")).strip()[:60]})
    return out


def clean_fonts(raw: list[dict] | None) -> list[dict]:
    out = []
    for f in (raw or [])[:MAX_FONTS]:
        name = str(f.get("name", "")).strip()[:60]
        if name:
            out.append({"name": name, "usage": str(f.get("usage", "")).strip()[:60],
                        "fallback": str(f.get("fallback", "")).strip()[:60]})
    return out


def clean_guidelines(text: str | None) -> str:
    text = (text or "").strip()
    if len(text) > MAX_GUIDELINES:
        raise BrandError(f"规范要点最多 {MAX_GUIDELINES} 个字")
    return text


# ---------- 文件 ----------

def sniff(data: bytes) -> tuple[str, int, int]:
    """按文件头认类型、读尺寸。认不出来抛 BrandError。"""
    if data.startswith(b"\x89PNG\r\n\x1a\n") and len(data) >= 24:
        w, h = struct.unpack(">II", data[16:24])
        return "image/png", w, h
    if data.startswith(b"\xff\xd8"):
        return "image/jpeg", *_jpeg_size(data)
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp", *_webp_size(data)
    head = data[:2048].decode("utf-8", errors="ignore").lstrip("﻿ \t\r\n").lower()
    if head.startswith("<svg") or (head.startswith("<?xml") and "<svg" in head):
        text = data.decode("utf-8", errors="strict")
        if _SVG_BAD.search(text):
            raise BrandError("SVG 里有脚本、事件或外部引用，请导出成不带脚本的 SVG 或 PNG")
        return "image/svg+xml", *_svg_size(text)
    raise BrandError("只支持 PNG、JPG、WEBP、SVG 图片")


def _jpeg_size(data: bytes) -> tuple[int, int]:
    i = 2
    while i + 9 < len(data):
        if data[i] != 0xFF:
            i += 1
            continue
        marker = data[i + 1]
        if marker in (0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF):
            h, w = struct.unpack(">HH", data[i + 5:i + 9])
            return w, h
        if marker in (0xD8, 0x01) or 0xD0 <= marker <= 0xD7:
            i += 2
            continue
        i += 2 + struct.unpack(">H", data[i + 2:i + 4])[0]
    return 0, 0


def _webp_size(data: bytes) -> tuple[int, int]:
    chunk = data[12:16]
    try:
        if chunk == b"VP8X":
            return 1 + int.from_bytes(data[24:27], "little"), 1 + int.from_bytes(data[27:30], "little")
        if chunk == b"VP8L":
            b = int.from_bytes(data[21:25], "little")
            return (b & 0x3FFF) + 1, ((b >> 14) & 0x3FFF) + 1
        if chunk == b"VP8 ":
            w, h = struct.unpack("<HH", data[26:30])
            return w & 0x3FFF, h & 0x3FFF
    except (struct.error, IndexError):
        pass
    return 0, 0


def _svg_size(text: str) -> tuple[int, int]:
    def num(name: str) -> int:
        m = re.search(rf"<svg[^>]*\s{name}\s*=\s*[\"']\s*([\d.]+)", text, re.IGNORECASE)
        return int(float(m.group(1))) if m else 0

    w, h = num("width"), num("height")
    if not (w and h):
        m = re.search(r"viewBox\s*=\s*[\"']\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)", text, re.IGNORECASE)
        if m:
            w, h = int(float(m.group(1))), int(float(m.group(2)))
    return w, h


def add_asset(kit: BrandKit, name: str, kind: str, data: bytes) -> dict:
    if not data:
        raise BrandError("文件是空的")
    if len(data) > MAX_ASSET_BYTES:
        raise BrandError(f"文件太大，最多 {MAX_ASSET_BYTES // 1024 // 1024} MB")
    if len(kit.assets or []) >= MAX_ASSETS:
        raise BrandError(f"一套素材最多 {MAX_ASSETS} 个文件")
    mime, w, h = sniff(data)
    asset_id = secrets.token_hex(5)
    file = f"{asset_id}.{MIME_EXT[mime]}"
    folder = storage(kit.id)
    folder.mkdir(parents=True, exist_ok=True)
    (folder / file).write_bytes(data)
    name = (name or "").strip()[:40] or ("Logo" if kind == "logo" else "图片")
    asset = {"id": asset_id, "name": name, "kind": kind if kind in KINDS else "image", "file": file, "mime": mime,
             "size": len(data), "width": w, "height": h, "sha256": hashlib.sha256(data).hexdigest()}
    kit.assets = [*(kit.assets or []), asset]
    return asset


def remove_asset(kit: BrandKit, asset_id: str) -> bool:
    keep, gone = [], None
    for a in kit.assets or []:
        if a.get("id") == asset_id:
            gone = a
        else:
            keep.append(a)
    if gone is None:
        return False
    (storage(kit.id) / gone["file"]).unlink(missing_ok=True)
    kit.assets = keep
    return True


def remove_files(kit_id: str) -> None:
    folder = storage(kit_id)
    if folder.is_dir():
        for f in folder.iterdir():
            f.unlink(missing_ok=True)
        folder.rmdir()


# ---------- 输出 ----------

def asset_out(a: dict) -> dict[str, Any]:
    return {k: a.get(k) for k in ("id", "name", "kind", "mime", "size", "width", "height", "sha256")}


def admin_out(kit: BrandKit) -> dict[str, Any]:
    return {"id": kit.id, "name": kit.name, "description": kit.description, "colors": list(kit.colors or []),
            "fonts": list(kit.fonts or []), "guidelines": kit.guidelines or "",
            "assets": [asset_out(a) for a in kit.assets or []], "enabled": bool(kit.enabled), "sort_order": kit.sort_order or 0,
            "scope_departments": list(kit.scope_departments or []),
            "scope_devices": [int(x) for x in (kit.scope_devices or [])], "author": kit.author or "",
            "updated_at": kit.updated_at.isoformat() if kit.updated_at else ""}


def _specific(kit: BrandKit) -> int:
    """越具体越靠前：指定电脑 > 指定部门 > 全公司。"""
    return 0 if kit.scope_devices else 1 if kit.scope_departments else 2


async def visible_kits(session: AsyncSession, device: Device) -> list[BrandKit]:
    rows = (await session.scalars(select(BrandKit).where(BrandKit.enabled.is_(True))
                                  .order_by(BrandKit.sort_order, BrandKit.name))).all()
    mine = [k for k in rows if item_scope.in_scope(k, device)]
    mine.sort(key=_specific)  # 稳定排序：同一档里保持 IT 排的顺序
    return mine[:MAX_CLIENT_KITS]


async def client_view(session: AsyncSession, device: Device) -> dict[str, Any]:
    if not (await get_settings_value(session))["enabled"]:
        return {"enabled": False, "kits": []}
    kits = await visible_kits(session, device)
    return {"enabled": True, "kits": [
        {"id": k.id, "name": k.name, "description": k.description, "colors": list(k.colors or []),
         "fonts": list(k.fonts or []), "guidelines": k.guidelines or "",
         "assets": [asset_out(a) for a in k.assets or []],
         "updated_at": k.updated_at.isoformat() if k.updated_at else ""} for k in kits]}
