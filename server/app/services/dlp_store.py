"""
敏感保护的数据：企业字典（dlp_terms）、企业检测规则（dlp_rules）、关掉了哪几条系统预置规则（设置）。

索引（dlp_index.Index）按「版本号」缓存在进程里：IT 改了字典 / 规则时版本号 +1（存在设置表里，几个进程都看得到），
网关每个请求只读一次版本号，没变就直接用缓存的索引。
"""

from __future__ import annotations

import io
import re
import zipfile
from typing import Any
from xml.etree import ElementTree

from sqlalchemy import select
from sqlalchemy.ext.asyncio import AsyncSession

from ..config import get_settings
from ..models import Device, DlpRule, DlpTerm
from . import device_security, dlp, settings_store
from .dlp_index import CATEGORIES, Index, build

VERSION_KEY = "dlp_index"
SYSTEM_OFF_KEY = "dlp_system_rules"

_index: Index | None = None


async def version(session: AsyncSession) -> int:
    return int((await settings_store.get_value(session, VERSION_KEY, {"version": 0})).get("version") or 0)


async def bump(session: AsyncSession) -> None:
    """字典或规则变了：下一个请求重建索引（set_value 自己会提交）。"""
    v = await version(session)
    await settings_store.set_value(session, VERSION_KEY, {"version": v + 1})


async def system_off(session: AsyncSession) -> set[str]:
    return set((await settings_store.get_value(session, SYSTEM_OFF_KEY, {"off": []})).get("off") or [])


async def set_system_off(session: AsyncSession, off: set[str]) -> None:
    await settings_store.set_value(session, SYSTEM_OFF_KEY, {"off": sorted(off)})


def rule_row(r: DlpRule) -> dict[str, Any]:
    return {"id": r.id, "name": r.name, "regex": r.regex, "keywords": list(r.keywords or []), "entropy": r.entropy,
            "group": r.secret_group, "action": r.action, "label": r.label, "scopes": list(r.scope_departments or [])}


async def get_index(session: AsyncSession) -> Index:
    global _index
    # 版本号带上数据库地址：换了库（测试、迁移）不会用到别的库建的索引
    v = f"{get_settings().database_url}#{await version(session)}"
    if _index is not None and _index.version == v:
        return _index
    rules = [rule_row(r) for r in (await session.scalars(select(DlpRule).where(DlpRule.enabled.is_(True)))).all()]
    terms = [{"category": t.category, "value": t.value, "label": t.label, "context": t.context,
              "scopes": list(t.scope_departments or []), "owner": t.owner}
             for t in (await session.scalars(select(DlpTerm))).all()]
    _index = build(v, await system_off(session), rules, terms)
    return _index


def reset_cache() -> None:
    """测试用：换了数据库要丢掉进程里的索引。"""
    global _index
    _index = None


async def policy_for(session: AsyncSession, device: Device) -> dlp.Policy:
    """这台电脑的脱敏设置（安全中心，按全厂 → 部门 → 单台）+ 企业字典和规则（按部门、员工本人的保护词）。"""
    from .share_service import person_key  # 认人按域账号，和分享对话一样

    base = dlp.Policy.from_security(await device_security.effective_for(session, device))
    if not base.enabled:
        return base
    return dlp.Policy(enabled=True, contacts=base.contacts, index=await get_index(session),
                      department=device.department or "", person=person_key(device))


# ---------- 导入 ----------

#: 员工名单表头 → 类别（中文、越南文、英文都认）
HEADER_CATEGORY = {
    "姓名": "person", "名字": "person", "员工姓名": "person", "họ tên": "person", "họ và tên": "person", "tên": "person", "name": "person",
    "工号": "employee_id", "员工编号": "employee_id", "mã nv": "employee_id", "mã nhân viên": "employee_id", "employee id": "employee_id", "id": "employee_id",
    "手机": "phone", "手机号": "phone", "电话": "phone", "联系电话": "phone", "số điện thoại": "phone", "sđt": "phone", "phone": "phone", "mobile": "phone",
    "身份证": "id_card", "身份证号": "id_card", "cccd": "id_card", "cmnd": "id_card", "căn cước": "id_card", "id card": "id_card",
    "银行卡": "bank_card", "银行卡号": "bank_card", "工资卡": "bank_card", "账号": "bank_card", "số tài khoản": "bank_card", "stk": "bank_card", "bank account": "bank_card",
    "款式": "model", "型号": "model", "款号": "model", "model": "model", "style": "model", "mẫu": "model",
    "合约号": "contract", "合同号": "contract", "合约": "contract", "po": "contract", "contract": "contract", "hợp đồng": "contract",
    "客户": "partner", "供应商": "partner", "customer": "partner", "brand": "partner", "khách hàng": "partner",
}

MAX_IMPORT_BYTES = 20 * 1024 * 1024
MAX_IMPORT_ROWS = 200_000


def read_table(name: str, data: bytes) -> list[list[str]]:
    """读 .xlsx（第一张表）或 .csv / .txt。不引入表格库：xlsx 就是 zip 里的几份 XML。"""
    if len(data) > MAX_IMPORT_BYTES:
        raise ValueError("文件太大（最大 20 MB）")
    if name.lower().endswith(".xlsx") or data[:4] == b"PK\x03\x04":
        return _read_xlsx(data)
    for enc in ("utf-8-sig", "gb18030"):
        try:
            text = data.decode(enc)
            break
        except UnicodeDecodeError:
            continue
    else:
        raise ValueError("读不了这个文件的文字编码，请另存为 UTF-8 的 CSV 或 Excel")
    import csv

    return [[c.strip() for c in row] for row in csv.reader(io.StringIO(text))][:MAX_IMPORT_ROWS]


_NS = {"m": "http://schemas.openxmlformats.org/spreadsheetml/2006/main"}


def _col(ref: str) -> int:
    n = 0
    for ch in re.match(r"[A-Z]+", ref).group(0):  # type: ignore[union-attr]
        n = n * 26 + ord(ch) - 64
    return n - 1


def _read_xlsx(data: bytes) -> list[list[str]]:
    try:
        z = zipfile.ZipFile(io.BytesIO(data))
    except zipfile.BadZipFile as e:
        raise ValueError("不是有效的 Excel 文件") from e
    # 防解压炸弹：只看解压后的大小
    if sum(i.file_size for i in z.infolist()) > 200 * 1024 * 1024:
        raise ValueError("Excel 文件解压后太大")
    shared: list[str] = []
    if "xl/sharedStrings.xml" in z.namelist():
        root = ElementTree.fromstring(z.read("xl/sharedStrings.xml"))
        for si in root.findall("m:si", _NS):
            shared.append("".join(t.text or "" for t in si.iter(f"{{{_NS['m']}}}t")))
    sheets = sorted(n for n in z.namelist() if re.fullmatch(r"xl/worksheets/sheet\d+\.xml", n))
    if not sheets:
        raise ValueError("Excel 里没有工作表")
    root = ElementTree.fromstring(z.read(sheets[0]))
    rows: list[list[str]] = []
    for row in root.iter(f"{{{_NS['m']}}}row"):
        cells: dict[int, str] = {}
        for c in row.findall("m:c", _NS):
            ref, kind = c.get("r") or "A1", c.get("t")
            v = c.find("m:v", _NS)
            if kind == "s" and v is not None and v.text is not None:
                text = shared[int(v.text)] if int(v.text) < len(shared) else ""
            elif kind == "inlineStr":
                text = "".join(t.text or "" for t in c.iter(f"{{{_NS['m']}}}t"))
            else:
                text = v.text if v is not None and v.text is not None else ""
                # Excel 把长数字存成 1.6006670E7 这种：还原成整数
                if re.fullmatch(r"\d+(\.0+)?|\d\.\d+E\+?\d+", text):
                    try:
                        text = str(int(float(text)))
                    except ValueError:
                        pass
            cells[_col(ref)] = text.strip()
        if cells:
            rows.append([cells.get(i, "") for i in range(max(cells) + 1)])
        if len(rows) >= MAX_IMPORT_ROWS:
            break
    return rows


def rows_to_terms(rows: list[list[str]], default_category: str) -> list[tuple[str, str]]:
    """
    表格 → （类别，值）。第一行像表头（认得出「姓名 / 工号 / 手机……」）就按列分类别；
    否则每个格子都当成 default_category（比如一列款式名）。
    """
    if not rows:
        return []
    header = [h.strip().casefold() for h in rows[0]]
    mapping = {i: HEADER_CATEGORY[h] for i, h in enumerate(header) if h in HEADER_CATEGORY}
    out: list[tuple[str, str]] = []
    if mapping:
        for row in rows[1:]:
            for i, cat in mapping.items():
                if i < len(row) and row[i].strip():
                    out.append((cat, row[i].strip()[:200]))
    else:
        cat = default_category if default_category in CATEGORIES else "custom"
        for row in rows:
            for cell in row:
                if cell.strip():
                    out.append((cat, cell.strip()[:200]))
    return out
