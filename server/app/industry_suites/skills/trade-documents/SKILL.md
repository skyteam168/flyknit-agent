---
name: trade-documents
description: 做外贸单证和报价单：报价单（Quotation）、形式发票（PI）、商业发票（CI）、装箱单（PL），自动算金额、合计、箱数、毛净重、体积和英文大写金额，输出 Excel。员工要「做个 PI」「出报价单」「做装箱单」时使用。
version: 1.0.0
author: FlyknitBuddy
category: office
---

# 外贸单证（报价单 / PI / CI / PL）

用自带脚本 `scripts/trade_docs.py` 生成 Excel：**金额和合计由脚本算**，不要自己心算。

## 先准备

1. 有 Python：`python --version`；生成 Excel 要 openpyxl：`python -c "import openpyxl"`，没有就 `python -m pip install openpyxl`（会请员工确认）。装不了时加 `--format csv` 先出 CSV。
2. 向员工收齐资料（缺什么问什么）：卖方 / 买方抬头、单号、日期、币种、贸易术语（FOB / CIF / EXW…）、付款方式、交期、有效期、银行信息（PI 需要）、品名规格、数量、单位、单价；PL 还要每项箱数、净重、毛重、体积。**价格、银行账号只用员工给的**，不要编。

## 用法

把资料写成 JSON（UTF-8），比如 `order.json`：

```json
{
  "type": "pi",
  "number": "PI-2026-018",
  "date": "2026-12-06",
  "seller": {"name": "ABC Co., Ltd.", "address": "...", "contact": "Lily", "email": "...", "phone": "..."},
  "buyer": {"name": "XYZ GmbH", "address": "...", "contact": "Tom"},
  "currency": "USD",
  "incoterm": "FOB Ningbo",
  "payment": "30% T/T deposit, 70% before shipment",
  "delivery": "35 days after deposit",
  "validity": "30 days",
  "bank": "Beneficiary: ... / Bank: ... / SWIFT: ... / A/C: ...",
  "items": [
    {"description": "Knitted upper", "spec": "Size 36-45, black", "hs_code": "6406.10", "qty": 1200, "unit": "pairs",
     "unit_price": 3.85, "cartons": 24, "net_kg": 180, "gross_kg": 204, "cbm": 1.62}
  ],
  "remarks": "Shipping marks: XYZ / PO 5521 / C/NO. 1-24"
}
```

然后：`python "<技能目录>\scripts\trade_docs.py" order.json --out 单证`

- `type`：`quote` 报价单、`pi` 形式发票、`ci` 商业发票、`pl` 装箱单。同一份 JSON 改 `type` 就能出另一种（PL 不显示价格）。
- `--check`：只打印合计，用来先和员工核对。
- 输出文件名是单号（如 `PI-2026-018.xlsx`），已有同名文件会另存为 `-2`、`-3`，不覆盖。

## 要点

- 先 `--check` 把数量、金额合计、箱数、毛净重、体积给员工核对，再生成正式文件。
- 单价小数按员工给的位数，金额保留 2 位；脚本会写英文大写金额（SAY US DOLLARS … ONLY）。
- 生成后告诉员工文件位置，提醒核对抬头、银行信息和唛头；发给客户由员工自己发。
