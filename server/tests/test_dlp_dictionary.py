"""敏感保护：企业字典 + 检测规则（docs/data-protection.md「企业字典与检测规则」）。

- 员工的例子（越南姓名、工号、越南身份证、几种写法的电话、银行卡、款式名、合约号）上游一个都看不到，回答里换回原值；
- 款式名的写法变体（大小写、空格、横线、下划线、文件名里）；容易误伤的短词要有上下文；
- 系统预置的 gitleaks 规则：密钥隐藏、可以按条关掉；企业规则（TOML / 正则，隐藏或换成代号）；
- 字典按部门生效；员工自己的保护词只对他自己生效；
- 导入 Excel / CSV（按表头分类别）；字典不会到员工端；发送前检查只给数量；
- 速度：字典和规则都开着，长请求也在几十毫秒级，重复内容走缓存。
"""

import io
import json
import time
import zipfile

import httpx
import pytest
import respx

from app.services import dlp, dlp_index
from conftest import ADMIN, setup_models

pytestmark = pytest.mark.asyncio

UPSTREAM = "http://primary.local/v1/chat/completions"
SECRET_VALUES = ["阮世明", "16006670", "001183000001", "0981604905", "840981604905", "981 604 905",
                 "6217002870012345678", "6217 0028 7001 2345 678", "VAPOR 17", "Vapor17", "HyperVenom", "HT-2026-00123"]


async def dlp_on(client, **extra):
    r = await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"dlp_enabled": True, **extra}, "locks": {}})
    assert r.status_code == 200, r.text


async def add(client, category, *values, **extra):
    r = await client.post("/api/v1/admin/dlp/terms", headers=ADMIN, json={"category": category, "values": list(values), **extra})
    assert r.status_code == 201, r.text
    return r.json()


async def seed(client):
    await add(client, "person", "阮世明", "Nguyễn Văn An")
    await add(client, "employee_id", "16006670")
    await add(client, "id_card", "001183000001")
    await add(client, "phone", "0981604905")
    await add(client, "bank_card", "6217002870012345678")
    await add(client, "model", "VAPOR 17", "REACT", "HyperVenom Elite Low")
    r = await client.post("/api/v1/admin/dlp/rules", headers=ADMIN, json={
        "name": "合约号", "regex": r"\bHT-\d{4}-\d{3,6}\b", "keywords": ["ht-"], "action": "replace", "label": "合约号"})
    assert r.status_code == 201, r.text


EXAMPLE = ("车间员工姓名 阮世明，工号16006670，身份证号001183000001，电话号码 0981604905 或者 840981604905，也写成 +84 981 604 905；"
           "工资卡 6217 0028 7001 2345 678。款式 VAPOR 17（也写 Vapor17、vapor-17），工艺单 HyperVenom_Elite_Low_工艺单.xlsx，"
           "型号 REACT 的鞋面；合约 HT-2026-00123。前端页面用 React 写。")


@respx.mock
async def test_the_employees_examples_never_reach_the_model_and_come_back_in_the_answer(client, device_headers):
    await setup_models(client)
    await dlp_on(client)
    await seed(client)
    reply = {"choices": [{"message": {"role": "assistant", "content": "已登记：[姓名_1]（[工号_1]）负责 [款式_1]，合约 [合约号_1]"}}]}
    route = respx.post(UPSTREAM).mock(return_value=httpx.Response(200, json=reply))
    r = await client.post("/api/v1/chat/completions", headers=device_headers, json={
        "model": "agent", "messages": [{"role": "system", "content": "你是助手。"}, {"role": "user", "content": EXAMPLE}]})
    assert r.status_code == 200, r.text
    sent = route.calls.last.request.content.decode()
    for value in SECRET_VALUES:
        assert value not in sent, value
    assert "vapor-17" not in sent.lower().replace("[", "")
    assert "React 写" in json.loads(sent)["messages"][1]["content"]           # 没有款式上下文的常见词不动
    assert "企业敏感信息" in json.loads(sent)["messages"][0]["content"]         # 告诉模型占位符是怎么回事
    assert r.json()["choices"][0]["message"]["content"] == "已登记：阮世明（16006670）负责 VAPOR 17，合约 HT-2026-00123"


async def test_preview_shows_what_changes_and_how_long_it_takes(client):
    await seed(client)
    out = (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": EXAMPLE})).json()
    for value in SECRET_VALUES:
        assert value not in out["masked"], value
    assert out["counts"]["姓名"] == 1 and out["counts"]["款式"] >= 4 and out["counts"]["合约号"] == 1
    assert out["ms"] < 500


async def test_short_words_and_two_character_names_need_context():
    idx = dlp_index.build("t", set(), [], [{"category": "person", "value": "张明"}, {"category": "model", "value": "AIR"}])
    def run(text):
        vault = dlp.Vault()
        return dlp.mask_text(text, vault, dlp.Policy(enabled=True, index=idx))
    assert run("张明天去车间") == "张明天去车间"
    assert run("组长张明说") == "组长[姓名_1]说"
    assert run("open the air valve") == "open the air valve"
    assert run("型号 AIR 的样品") == "型号 [款式_1] 的样品"


async def test_system_rules_hide_keys_and_can_be_switched_off_one_by_one(client):
    key = "glpat-" + "aB3dE5fG7hJ9kL1mN2pQ"   # GitLab 令牌：只有 gitleaks 规则认得（内置的几条密码 / 密钥写法不管）
    out = (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": f"见 {key} 了"})).json()
    assert key not in out["masked"]
    rules = (await client.get("/api/v1/admin/dlp/rules?source=system", headers=ADMIN)).json()
    assert rules["system_total"] >= 200 and all(r["source"] == "system" for r in rules["items"])
    gitlab = next(r for r in rules["items"] if r["id"] == "gitleaks:gitlab-pat")
    assert gitlab["enabled"] and "keywords" in gitlab["detect"]
    assert (await client.patch("/api/v1/admin/dlp/rules/gitleaks:gitlab-pat", headers=ADMIN, json={"enabled": False})).status_code == 200
    out = (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": f"见 {key} 了"})).json()
    assert key in out["masked"]
    assert not next(r for r in (await client.get("/api/v1/admin/dlp/rules?enabled=off", headers=ADMIN)).json()["items"] if r["id"] == "gitleaks:gitlab-pat")["enabled"]
    # 系统规则不能删、不能改正则
    assert (await client.delete("/api/v1/admin/dlp/rules/gitleaks:gitlab-pat", headers=ADMIN)).status_code == 404
    assert (await client.patch("/api/v1/admin/dlp/rules/gitleaks:gitlab-pat", headers=ADMIN, json={"regex": "x"})).status_code == 400


async def test_enterprise_rules_from_toml_hide_or_replace_and_bad_regex_is_refused(client):
    toml = '''
[[rules]]
id = "flyknit-po"
description = "采购单号"
regex = \'\'\'\\bPO\\d{8}\\b\'\'\'
keywords = ["po"]
'''
    r = await client.post("/api/v1/admin/dlp/rules", headers=ADMIN, json={"toml": toml, "action": "replace", "label": "采购单"})
    assert r.status_code == 201, r.text
    assert r.json()[0]["name"] == "采购单号"
    out = (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": "采购单 PO12345678 到货"})).json()
    assert out["masked"] == "采购单 [采购单_1] 到货"
    assert (await client.post("/api/v1/admin/dlp/rules", headers=ADMIN, json={"regex": "(", "label": "x"})).status_code == 400
    assert (await client.post("/api/v1/admin/dlp/rules", headers=ADMIN, json={"regex": "a*", "label": "x"})).status_code == 400
    assert (await client.post("/api/v1/admin/dlp/rules", headers=ADMIN, json={"regex": "abc", "action": "replace"})).status_code == 400
    # 关掉企业规则就不换
    rid = r.json()[0]["id"]
    await client.patch(f"/api/v1/admin/dlp/rules/{rid}", headers=ADMIN, json={"enabled": False})
    assert "PO12345678" in (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": "PO12345678"})).json()["masked"]


def _xlsx(rows: list[list[str]]) -> bytes:
    """最小的 xlsx：内联字符串，测导入用。"""
    def cell(ref, v):
        return f'<c r="{ref}" t="inlineStr"><is><t>{v}</t></is></c>'
    body = "".join(
        f'<row r="{i + 1}">' + "".join(cell(f"{chr(65 + j)}{i + 1}", v) for j, v in enumerate(row)) + "</row>"
        for i, row in enumerate(rows))
    sheet = f'<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>{body}</sheetData></worksheet>'
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("xl/worksheets/sheet1.xml", sheet)
    return buf.getvalue()


async def test_importing_an_employee_list_splits_columns_by_header(client):
    data = _xlsx([["Họ tên", "工号", "SĐT", "CCCD", "部门"], ["阮世明", "16006670", "0981604905", "001183000001", "针车"],
                  ["Trần Thị Lan", "16006671", "0912345678", "001183000002", "针车"]])
    r = await client.post("/api/v1/admin/dlp/terms/import", headers=ADMIN, files={"file": ("员工名单.xlsx", data)})
    assert r.status_code == 201, r.text
    assert r.json()["by_category"] == {"person": 2, "employee_id": 2, "phone": 2, "id_card": 2}  # 不认识的列（部门）不导
    listed = (await client.get("/api/v1/admin/dlp/terms", headers=ADMIN)).json()
    assert listed["counts"]["person"] == 2 and listed["total"] == 8
    # 一列款式名（没有表头）
    csv_data = "VAPOR 17\nPhantom GX Elite\nHyperVenom Elite Low\n".encode()
    r = await client.post("/api/v1/admin/dlp/terms/import", headers=ADMIN, files={"file": ("款式.csv", csv_data)}, data={"category": "model"})
    assert r.json()["added"] == 3
    # 再导一次全部跳过
    r = await client.post("/api/v1/admin/dlp/terms/import", headers=ADMIN, files={"file": ("款式.csv", csv_data)}, data={"category": "model"})
    assert r.json() == {**r.json(), "added": 0, "skipped": 3}
    out = (await client.post("/api/v1/admin/dlp/preview", headers=ADMIN, json={"text": "Trần Thị Lan 负责 phantom-gx-elite"})).json()
    assert out["masked"] == "[姓名_1] 负责 [款式_1]"
    # 清空一类
    assert (await client.post("/api/v1/admin/dlp/terms/delete", headers=ADMIN, json={"category": "model"})).json()["deleted"] == 3


async def test_department_scoped_terms_and_personal_words(client, device_headers):
    await dlp_on(client)
    await client.post("/api/v1/admin/departments", headers=ADMIN, json={"name": "开发部"})
    await add(client, "model", "Phantom GX Elite", scope_departments=["开发部"])
    # 这台电脑不在开发部：不换
    check = (await client.post("/api/v1/dlp/check", headers=device_headers, json={"text": "Phantom GX Elite 样品"})).json()
    assert check == {"enabled": True, "counts": {}, "names": {}}
    # 员工自己的保护词：只对自己生效
    r = await client.post("/api/v1/dlp/my-terms", headers=device_headers, json={"value": "秘密配方A17", "label": "配方"})
    assert r.status_code == 201 and r.json()[0]["value"] == "秘密配方A17"
    check = (await client.post("/api/v1/dlp/check", headers=device_headers, json={"text": "按秘密配方A17 配料"})).json()
    assert check["counts"] == {"配方": 1}
    other = await client.post("/api/v1/devices/register", json={"enrollment_key": "test-enroll", "machine_name": "PC-9", "user_name": "li"})
    other_headers = {"Authorization": f"Bearer {other.json()['token']}"}
    assert (await client.post("/api/v1/dlp/check", headers=other_headers, json={"text": "按秘密配方A17 配料"})).json()["counts"] == {}
    # 别人删不了、后台字典列表里看不到员工的保护词
    term_id = r.json()[0]["id"]
    assert (await client.delete(f"/api/v1/dlp/my-terms/{term_id}", headers=other_headers)).status_code == 404
    assert all(t["value"] != "秘密配方A17" for t in (await client.get("/api/v1/admin/dlp/terms", headers=ADMIN)).json()["items"])
    assert (await client.delete(f"/api/v1/dlp/my-terms/{term_id}", headers=device_headers)).json() == []


async def test_check_is_off_when_dlp_is_off_and_devices_cannot_read_the_dictionary(client, device_headers):
    await seed(client)
    assert (await client.post("/api/v1/dlp/check", headers=device_headers, json={"text": "阮世明"})).json()["enabled"] is False
    assert (await client.get("/api/v1/admin/dlp/terms", headers=device_headers)).status_code in (401, 403)
    assert (await client.post("/api/v1/admin/dlp/terms", headers=device_headers, json={"category": "person", "values": ["x"]})).status_code in (401, 403)


async def test_regex_from_gitleaks_converts_go_syntax():
    assert dlp_index.go_regex_to_python(r"\b(p8e-(?i)[a-z0-9]{32})(?:x|$)") == r"\b(p8e-(?i:[a-z0-9]{32}))(?:x|$)"
    assert dlp_index.go_regex_to_python(r"(?:[^\w-]|\z)") == r"(?:[^\w-]|\Z)"
    assert dlp_index.go_regex_to_python(r"(?i)\b(pscale_pw_(?i)[\w]{32})") == r"(?i)\b(pscale_pw_[\w]{32})"
    rules, _ = dlp_index.system_rules()
    assert len(rules) >= 215  # gitleaks 222 条，只有没正则的（按文件名认的）跳过


async def test_long_requests_stay_fast_and_repeats_are_cached():
    terms = [{"category": "employee_id", "value": str(16000000 + i)} for i in range(20000)]
    terms += [{"category": "person", "value": f"阮{chr(0x4e00 + i % 500)}{chr(0x4e00 + i // 500)}"} for i in range(15000)]
    terms += [{"category": "model", "value": f"STYLE {i} ELITE"} for i in range(5000)]
    idx = dlp_index.build("perf", set(), [], terms)
    text = ("今天车间产量汇总，鞋面张力按工艺标准执行。Please check the delivery date for line 3. " * 1500)[:100_000]
    vault = dlp.Vault()
    t0 = time.perf_counter()
    dlp.mask_text(text, vault, dlp.Policy(enabled=True, index=idx))
    first = time.perf_counter() - t0
    t0 = time.perf_counter()
    dlp.mask_text(text, dlp.Vault(), dlp.Policy(enabled=True, index=idx))
    again = time.perf_counter() - t0
    assert first < 2.0       # CI 机器慢，留足余量；本机约 0.15 秒
    assert again < first / 2  # 第二次走缓存
