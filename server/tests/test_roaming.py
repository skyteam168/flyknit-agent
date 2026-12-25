"""跨电脑同步（docs/roaming.md）。

重点：同一个域账号自动认成一个人，本机账号要 IT 手动关联；两台都打开开关才互相同步；
员工自己加的连接器跟人走（审计记成加它的那台）；个人资产按人存、删除留墓碑、只收认得的类型；
用量、安全设置不受影响。
"""

import json

import pytest

from conftest import ADMIN

pytestmark = pytest.mark.asyncio

CONNECTOR = {
    "name": "Linear",
    "url": "https://mcp.linear.app/mcp",
    "headers": {"Authorization": "Bearer ${API_KEY}"},
    "auth": "fields",
    "fields": [{"key": "API_KEY", "label": "API Key", "secret": True, "required": True}],
}

SKILL = json.dumps({"content": "---\nname: 月报\nsource: learned\n---\n先导出再汇总"}, ensure_ascii=False)


async def register(client, machine: str, user: str, domain: str = "", guid: str = "") -> tuple[int, dict]:
    body = {"enrollment_key": "test-enroll", "machine_name": machine, "user_name": user,
            "machine_guid": guid or machine.lower()}
    if domain:
        body |= {"login_method": "domain", "domain": domain}
    r = await client.post("/api/v1/devices/register", json=body)
    assert r.status_code == 200, r.text
    return r.json()["device_id"], {"Authorization": f"Bearer {r.json()['token']}"}


async def policy(client, device_id: int, **overrides):
    r = await client.put(f"/api/v1/admin/devices/{device_id}/policy", headers=ADMIN,
                         json={"overrides": overrides, "locks": {}})
    assert r.status_code == 200, r.text


async def admin_device(client, device_id: int) -> dict:
    return next(d for d in (await client.get("/api/v1/admin/devices", headers=ADMIN)).json() if d["id"] == device_id)


async def test_off_by_default_locked_and_nothing_shared(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    sec = (await client.get("/api/v1/client/config", headers=ha)).json()["security"]["roaming"]
    assert sec["value"] is False and sec["locked"] is True
    # 同一个域账号已经认成同一个人，但开关关着：什么都不同步
    assert (await admin_device(client, a))["person_key"] == "domain:corp\\lan"
    assert (await admin_device(client, b))["person_key"] == "domain:corp\\lan"
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json() == {"enabled": False, "devices": [], "items": []}
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "skill", "name": "月报", "data": SKILL})
    assert r.status_code == 403


async def test_same_domain_account_shares_assets_when_both_allow(client):
    a, ha = await register(client, "DESK", "CORP\\Lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "lan", domain="corp")  # 大小写、带不带域都算同一个账号
    other, ho = await register(client, "PC-WANG", "CORP\\wang", domain="CORP")
    for d in (a, b, other):
        await policy(client, d, roaming=True)

    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "skill", "name": "月报", "data": SKILL})
    assert r.status_code == 200, r.text
    assert r.json()["digest"]
    cmd = json.dumps({"name": "日报", "prompt": "汇总今天"}, ensure_ascii=False)
    assert (await client.put("/api/v1/client/roaming/items", headers=ha,
                             json={"kind": "command", "name": "日报", "data": cmd})).status_code == 200
    assert (await client.put("/api/v1/client/roaming/items", headers=ha,
                             json={"kind": "library_skill", "name": "excel-report"})).status_code == 200

    lap = (await client.get("/api/v1/client/roaming", headers=hb)).json()
    assert lap["enabled"] is True
    assert [d["machine_name"] for d in lap["devices"]] == ["DESK"]
    assert {(i["kind"], i["name"]) for i in lap["items"]} == {("skill", "月报"), ("command", "日报"), ("library_skill", "excel-report")}
    # 别人看不到
    assert (await client.get("/api/v1/client/roaming", headers=ho)).json()["items"] == []

    # 笔记本上删掉：留墓碑，台式机拿到「已删除」
    assert (await client.delete("/api/v1/client/roaming/items/command/日报", headers=hb)).status_code == 204
    desk = {(i["kind"], i["name"]): i for i in (await client.get("/api/v1/client/roaming", headers=ha)).json()["items"]}
    assert desk[("command", "日报")]["deleted"] is True and desk[("command", "日报")]["data"] == ""

    # 一台关掉：两边互相都看不到对方（各自的东西还在服务器上）
    await policy(client, b, roaming=False)
    assert (await client.get("/api/v1/client/roaming", headers=hb)).json()["enabled"] is False
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["devices"] == []


async def test_rejects_unknown_kinds_and_foreign_content(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True)
    put = lambda **j: client.put("/api/v1/client/roaming/items", headers=ha, json=j)  # noqa: E731
    assert (await put(kind="rules", name="x", data="{}")).status_code == 400          # 「以后自动」规则不同步
    assert (await put(kind="skill", name="x", data=json.dumps({"content": "普通技能"}))).status_code == 400
    assert (await put(kind="library_skill", name="x", data="{}")).status_code == 400  # 只记名字
    assert (await put(kind="command", name="a/b", data="{}")).status_code == 400
    assert (await put(kind="command", name="x", data="not json")).status_code == 400
    big = json.dumps({"content": "source: learned\n" + "字" * 30000}, ensure_ascii=False)  # 约 90KB
    assert (await put(kind="skill", name="big", data=big)).status_code == 400


async def test_local_accounts_need_it_to_link_and_can_be_unlinked(client):
    a, ha = await register(client, "DESK", "lan")          # 本机账号：服务端认不出是谁
    b, hb = await register(client, "MAC", "lan")
    for d in (a, b):
        await policy(client, d, roaming=True)
    assert (await admin_device(client, a))["person_key"] == ""
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["enabled"] is False

    r = await client.post(f"/api/v1/admin/roaming/devices/{a}/link", headers=ADMIN, json={"other_id": b})
    assert r.status_code == 200, r.text
    assert r.json()["manual"] is True and [d["id"] for d in r.json()["devices"]] == [b]
    assert (await client.put("/api/v1/client/roaming/items", headers=ha,
                             json={"kind": "library_skill", "name": "excel-report"})).status_code == 200
    assert [i["name"] for i in (await client.get("/api/v1/client/roaming", headers=hb)).json()["items"]] == ["excel-report"]
    # 重新登录（注册）不会把 IT 的关联冲掉
    again, hb = await register(client, "MAC", "lan", guid="mac")  # 换了新令牌
    assert again == b
    assert (await admin_device(client, b))["person_key"] == (await admin_device(client, a))["person_key"]

    assert (await client.post(f"/api/v1/admin/roaming/devices/{a}/link", headers=ADMIN, json={"other_id": a})).status_code == 400
    r = await client.post(f"/api/v1/admin/roaming/devices/{b}/unlink", headers=ADMIN)
    assert r.json()["devices"] == [] and r.json()["person_key"] == ""
    assert (await client.get("/api/v1/client/roaming", headers=hb)).json()["enabled"] is False


async def test_unlinked_domain_computer_stays_apart_until_reset(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "SHARED", "CORP\\lan", domain="CORP")
    await client.post(f"/api/v1/admin/roaming/devices/{b}/unlink", headers=ADMIN)
    await register(client, "SHARED", "CORP\\lan", domain="CORP", guid="shared")
    assert (await admin_device(client, b))["person_key"] == ""  # 心跳 / 重新注册不再自动认
    r = await client.post(f"/api/v1/admin/roaming/devices/{b}/auto", headers=ADMIN)
    assert r.json()["person_key"] == "domain:corp\\lan" and [d["id"] for d in r.json()["devices"]] == [a]


async def test_linking_two_people_merges_their_assets(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "HOME-PC", "lanh")
    c, hc = await register(client, "MAC", "lanh")
    for d in (a, b, c):
        await policy(client, d, roaming=True)
    await client.post(f"/api/v1/admin/roaming/devices/{b}/link", headers=ADMIN, json={"other_id": c})
    await client.put("/api/v1/client/roaming/items", headers=hb, json={"kind": "library_skill", "name": "only-home"})
    await client.put("/api/v1/client/roaming/items", headers=hb, json={"kind": "library_skill", "name": "both"})
    await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "library_skill", "name": "both"})

    r = await client.post(f"/api/v1/admin/roaming/devices/{a}/link", headers=ADMIN, json={"other_id": b})
    assert {d["id"] for d in r.json()["devices"]} == {b, c}  # b 原来那一组（含 c）都并过来
    names = sorted(i["name"] for i in (await client.get("/api/v1/client/roaming", headers=hc)).json()["items"])
    assert names == ["both", "only-home"]


async def test_own_connectors_follow_the_person_but_audit_names_the_adding_computer(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    for d in (a, b):
        await policy(client, d, user_connectors=True)
    r = await client.post("/api/v1/client/mcp/mine", headers=ha, json=CONNECTOR)
    assert r.status_code == 201, r.text
    cid = r.json()["id"]
    # 同步没开：笔记本看不到
    assert (await client.get("/api/v1/client/mcp/mine", headers=hb)).json()["items"] == []

    for d in (a, b):
        await policy(client, d, user_connectors=True, roaming=True)
    assert [i["id"] for i in (await client.get("/api/v1/client/mcp/mine", headers=hb)).json()["items"]] == [cid]
    vendors = (await client.get("/api/v1/client/mcp/vendors", headers=hb)).json()
    [v] = [v for v in vendors if v["id"] == cid]
    assert v["needs_input"] == ["API_KEY"]  # 密钥不同步，笔记本上重新填
    # 笔记本上用了，审计照样记成台式机加的
    r = await client.post("/api/v1/audit", headers=hb, json={"items": [
        {"tool_name": f"mcp__{cid}__list_issues", "risk": "confirm", "decision": "approved", "conversation_id": "c1"}]})
    assert r.status_code == 204, r.text
    logs = (await client.get("/api/v1/admin/audit", headers=ADMIN, params={"device_id": b})).json()
    assert any(x.get("mcp_source") == f"user:{a}" for x in logs), logs
    # 笔记本也能删
    assert (await client.delete(f"/api/v1/client/mcp/mine/{cid}", headers=hb)).status_code == 204
    assert (await client.get("/api/v1/client/mcp/mine", headers=ha)).json()["items"] == []

    # 笔记本没开「自己添加连接器」：同步开着也不下发
    r = await client.post("/api/v1/client/mcp/mine", headers=ha, json=CONNECTOR)
    await policy(client, b, roaming=True)
    assert all(v["id"] != r.json()["id"] for v in (await client.get("/api/v1/client/mcp/vendors", headers=hb)).json())


async def test_usage_and_security_stay_per_computer(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True, developer_tools=True)
    await policy(client, b, roaming=True)
    sec = (await client.get("/api/v1/client/config", headers=hb)).json()["security"]
    assert sec["developer_tools"]["value"] is False  # 台式机单独打开的不跟过来
    devices = {d["id"]: d for d in (await client.get("/api/v1/admin/devices", headers=ADMIN)).json()}
    assert a in devices and b in devices  # 还是两行，用量各算各的
