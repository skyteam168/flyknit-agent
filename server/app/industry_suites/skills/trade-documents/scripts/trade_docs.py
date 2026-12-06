"""
外贸单证（FlyknitBuddy 行业套件 trade-documents）：报价单 / PI / CI / PL。
金额、合计、毛净重、体积、英文大写金额都由这里算，不让模型心算。
Excel 要 openpyxl；没有就用 --format csv。用法见 SKILL.md。
"""

from __future__ import annotations

import argparse
import csv
import json
import sys
from decimal import ROUND_HALF_UP, Decimal, InvalidOperation
from pathlib import Path

TITLES = {
    "quote": "QUOTATION",
    "pi": "PROFORMA INVOICE",
    "ci": "COMMERCIAL INVOICE",
    "pl": "PACKING LIST",
}
CURRENCY_WORDS = {"USD": "US DOLLARS", "EUR": "EUROS", "GBP": "POUNDS STERLING", "CNY": "CHINESE YUAN", "RMB": "CHINESE YUAN",
                  "JPY": "JAPANESE YEN", "AUD": "AUSTRALIAN DOLLARS", "CAD": "CANADIAN DOLLARS", "HKD": "HONG KONG DOLLARS"}
ONES = ["", "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN", "ELEVEN", "TWELVE", "THIRTEEN",
        "FOURTEEN", "FIFTEEN", "SIXTEEN", "SEVENTEEN", "EIGHTEEN", "NINETEEN"]
TENS = ["", "", "TWENTY", "THIRTY", "FORTY", "FIFTY", "SIXTY", "SEVENTY", "EIGHTY", "NINETY"]
CENT = Decimal("0.01")


def dec(value, field: str, row: int) -> Decimal:
    if value in (None, ""):
        return Decimal(0)
    try:
        return Decimal(str(value))
    except InvalidOperation:
        sys.exit(f"第 {row} 项的 {field} 不是数字：{value}")


def _words_below_1000(n: int) -> str:
    parts = []
    if n >= 100:
        parts.append(f"{ONES[n // 100]} HUNDRED")
        n %= 100
    if n >= 20:
        parts.append(TENS[n // 10] + (f"-{ONES[n % 10]}" if n % 10 else ""))
    elif n:
        parts.append(ONES[n])
    return " ".join(parts)


def int_words(n: int) -> str:
    if n == 0:
        return "ZERO"
    out = []
    for value, name in ((10 ** 9, "BILLION"), (10 ** 6, "MILLION"), (1000, "THOUSAND"), (1, "")):
        if n >= value:
            out.append((_words_below_1000(n // value) + (f" {name}" if name else "")).strip())
            n %= value
    return " ".join(out)


def amount_words(amount: Decimal, currency: str) -> str:
    amount = amount.quantize(CENT, ROUND_HALF_UP)
    whole = int(amount)
    cents = int((amount - whole) * 100)
    text = f"SAY {CURRENCY_WORDS.get(currency.upper(), currency.upper())} {int_words(whole)}"
    if cents:
        text += f" AND CENTS {int_words(cents)}"
    return text + " ONLY"


def compute(doc: dict) -> tuple[list[dict], dict]:
    items = doc.get("items") or []
    if not items:
        sys.exit("items 是空的：至少要有一项货物")
    rows, total = [], {"qty": Decimal(0), "amount": Decimal(0), "cartons": Decimal(0), "net_kg": Decimal(0),
                       "gross_kg": Decimal(0), "cbm": Decimal(0)}
    for i, it in enumerate(items, 1):
        qty = dec(it.get("qty"), "qty", i)
        price = dec(it.get("unit_price"), "unit_price", i)
        row = dict(it)
        row["no"] = it.get("no") or i
        row["qty"] = qty
        row["unit_price"] = price
        row["amount"] = (qty * price).quantize(CENT, ROUND_HALF_UP)
        for k in ("cartons", "net_kg", "gross_kg", "cbm"):
            row[k] = dec(it.get(k), k, i)
        if row["gross_kg"] and row["net_kg"] > row["gross_kg"]:
            print(f"提醒：第 {i} 项净重 {row['net_kg']} 大于毛重 {row['gross_kg']}，请核对", file=sys.stderr)
        for k in total:
            total[k] += row[k]
        rows.append(row)
    total["amount"] = total["amount"].quantize(CENT, ROUND_HALF_UP)
    return rows, total


def num(d: Decimal) -> str:
    return format(d.normalize(), "f") if d == d.to_integral() else format(d, "f")


def columns(kind: str) -> list[tuple[str, str]]:
    base = [("no", "No."), ("description", "Description"), ("spec", "Specification")]
    if kind == "ci":
        base.append(("hs_code", "HS Code"))
    if kind == "pl":
        return base + [("qty", "Qty"), ("unit", "Unit"), ("cartons", "Cartons"), ("net_kg", "N.W. (kg)"),
                       ("gross_kg", "G.W. (kg)"), ("cbm", "Meas. (CBM)")]
    return base + [("qty", "Qty"), ("unit", "Unit"), ("unit_price", "Unit Price"), ("amount", "Amount")]


def header_lines(doc: dict, kind: str) -> list[tuple[str, str]]:
    def party(p) -> str:
        if not isinstance(p, dict):
            return str(p or "")
        return " / ".join(str(p[k]) for k in ("name", "address", "contact", "phone", "email") if p.get(k))

    lines = [("No.", doc.get("number", "")), ("Date", doc.get("date", "")),
             ("Seller" if kind != "quote" else "From", party(doc.get("seller"))),
             ("Buyer" if kind != "quote" else "To", party(doc.get("buyer")))]
    for key, label in (("incoterm", "Trade Terms"), ("payment", "Payment"), ("delivery", "Delivery"),
                       ("port_loading", "Port of Loading"), ("port_destination", "Port of Destination")):
        if doc.get(key) and not (kind == "pl" and key == "payment"):
            lines.append((label, str(doc[key])))
    if kind == "quote" and doc.get("validity"):
        lines.append(("Validity", str(doc["validity"])))
    return lines


def footer_lines(doc: dict, kind: str, total: dict, currency: str) -> list[tuple[str, str]]:
    out = []
    if kind != "pl":
        out.append(("Total Amount", f"{currency} {total['amount']:,.2f}"))
        out.append(("", amount_words(total["amount"], currency)))
    else:
        out.append(("Total", f"{num(total['cartons'])} CTNS / N.W. {num(total['net_kg'])} KG / "
                             f"G.W. {num(total['gross_kg'])} KG / {num(total['cbm'])} CBM"))
    if kind == "pi" and doc.get("bank"):
        out.append(("Bank Information", str(doc["bank"])))
    if doc.get("remarks"):
        out.append(("Remarks", str(doc["remarks"])))
    return out


def free_path(path: Path) -> Path:
    if not path.exists():
        return path
    for i in range(2, 1000):
        candidate = path.with_name(f"{path.stem}-{i}{path.suffix}")
        if not candidate.exists():
            return candidate
    sys.exit(f"{path} 已有太多同名文件")


def cell(row: dict, key: str):
    v = row.get(key, "")
    if isinstance(v, Decimal):
        return float(v) if key in ("unit_price", "amount", "net_kg", "gross_kg", "cbm") else int(v) if v == v.to_integral() else float(v)
    return v


def write_xlsx(path: Path, doc: dict, kind: str, rows: list[dict], total: dict, currency: str) -> None:
    try:
        from openpyxl import Workbook
        from openpyxl.styles import Alignment, Border, Font, Side
    except ImportError:
        sys.exit("缺少 openpyxl：先运行 python -m pip install openpyxl，或加 --format csv")
    cols = columns(kind)
    wb = Workbook()
    ws = wb.active
    ws.title = TITLES[kind].title()[:31]
    seller = doc.get("seller") or {}
    ws.append([seller.get("name", "") if isinstance(seller, dict) else str(seller)])
    ws["A1"].font = Font(bold=True, size=14)
    ws.append([TITLES[kind]])
    ws["A2"].font = Font(bold=True, size=16)
    for r in (1, 2):
        ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=len(cols))
        ws.cell(r, 1).alignment = Alignment(horizontal="center")
    ws.append([])
    for label, value in header_lines(doc, kind):
        ws.append([label, value])
        ws.cell(ws.max_row, 1).font = Font(bold=True)
    ws.append([])
    thin = Side(style="thin")
    border = Border(top=thin, bottom=thin, left=thin, right=thin)
    ws.append([label + (f" ({currency})" if key in ("unit_price", "amount") else "") for key, label in cols])
    head = ws.max_row
    for c in range(1, len(cols) + 1):
        ws.cell(head, c).font = Font(bold=True)
        ws.cell(head, c).border = border
        ws.cell(head, c).alignment = Alignment(horizontal="center", vertical="center", wrap_text=True)
    for row in rows:
        ws.append([cell(row, key) for key, _ in cols])
        for c, (key, _) in enumerate(cols, 1):
            ws.cell(ws.max_row, c).border = border
            if key == "amount" or key == "unit_price":
                ws.cell(ws.max_row, c).number_format = "#,##0.00##" if key == "unit_price" else "#,##0.00"
    totals = {"qty": total["qty"], "amount": total["amount"], "cartons": total["cartons"], "net_kg": total["net_kg"],
              "gross_kg": total["gross_kg"], "cbm": total["cbm"]}
    ws.append(["TOTAL"] + [cell(totals, key) if key in totals and key != "unit_price" else "" for key, _ in cols[1:]])
    for c in range(1, len(cols) + 1):
        ws.cell(ws.max_row, c).font = Font(bold=True)
        ws.cell(ws.max_row, c).border = border
    ws.append([])
    for label, value in footer_lines(doc, kind, total, currency):
        ws.append([label, value])
        ws.cell(ws.max_row, 1).font = Font(bold=True)
    ws.append([])
    ws.append(["", "", "", "Signature / Stamp:"])
    widths = {"no": 6, "description": 30, "spec": 26, "hs_code": 12, "qty": 10, "unit": 8, "unit_price": 14, "amount": 16,
              "cartons": 10, "net_kg": 12, "gross_kg": 12, "cbm": 12}
    for i, (key, _) in enumerate(cols, 1):
        ws.column_dimensions[chr(64 + i)].width = widths.get(key, 12)
    ws.column_dimensions["A"].width = max(ws.column_dimensions["A"].width, 18)
    wb.save(path)


def write_csv(path: Path, doc: dict, kind: str, rows: list[dict], total: dict, currency: str) -> None:
    cols = columns(kind)
    with path.open("w", newline="", encoding="utf-8-sig") as f:
        w = csv.writer(f)
        w.writerow([TITLES[kind]])
        for line in header_lines(doc, kind):
            w.writerow(line)
        w.writerow([])
        w.writerow([label for _, label in cols])
        for row in rows:
            w.writerow([f"{row['amount']:.2f}" if key == "amount" else num(v) if isinstance(v, Decimal) else v
                        for key, v in ((key, row.get(key, "")) for key, _ in cols)])
        w.writerow([])
        for line in footer_lines(doc, kind, total, currency):
            w.writerow(line)


def main(argv: list[str] | None = None) -> Path | None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description="外贸单证：报价单 / PI / CI / PL")
    ap.add_argument("json", help="单证资料（UTF-8 JSON）")
    ap.add_argument("--type", choices=list(TITLES), help="覆盖 JSON 里的 type")
    ap.add_argument("--out", help="输出文件夹（默认：JSON 所在文件夹）")
    ap.add_argument("--format", choices=["xlsx", "csv"], default="xlsx")
    ap.add_argument("--check", action="store_true", help="只打印合计，不生成文件")
    args = ap.parse_args(argv)
    src = Path(args.json)
    try:
        doc = json.loads(src.read_text("utf-8-sig"))
    except (OSError, ValueError) as exc:
        sys.exit(f"读不了 {src}：{exc}")
    kind = (args.type or doc.get("type") or "").lower()
    if kind not in TITLES:
        sys.exit(f"type 要是 {'、'.join(TITLES)} 之一")
    currency = str(doc.get("currency") or "USD").upper()
    rows, total = compute(doc)
    print(f"{TITLES[kind]} {doc.get('number', '')}：{len(rows)} 项，数量 {num(total['qty'])}"
          + ("" if kind == "pl" else f"，金额 {currency} {total['amount']:,.2f}")
          + f"，{num(total['cartons'])} 箱，净重 {num(total['net_kg'])} kg，毛重 {num(total['gross_kg'])} kg，{num(total['cbm'])} CBM")
    if kind != "pl":
        print(amount_words(total["amount"], currency))
    if args.check:
        return None
    out = Path(args.out) if args.out else src.parent
    out.mkdir(parents=True, exist_ok=True)
    name = str(doc.get("number") or kind.upper())
    if args.type and args.type != (doc.get("type") or "").lower():
        name += f"-{kind.upper()}"  # 同一份资料另出一种单证：文件名带上类型，免得和原单证混
    stem = "".join(ch if ch.isalnum() or ch in "-_." else "_" for ch in name) or kind.upper()
    dest = free_path(out / f"{stem}.{args.format}")
    (write_xlsx if args.format == "xlsx" else write_csv)(dest, doc, kind, rows, total, currency)
    print(f"已生成：{dest}")
    return dest


if __name__ == "__main__":
    main()
