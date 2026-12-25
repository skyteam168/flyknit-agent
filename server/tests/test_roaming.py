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
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json() == {"enabled": False, "memory": False, "chats": False, "templates": False, "devices": [], "items": []}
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


def memory(text: str, kind: str = "preference", **extra) -> str:
    return json.dumps({"kind": kind, "text": text, "origin": "user_said", "evidence": "", "pinned": False,
                       "slot": None, "valid_days": None} | extra, ensure_ascii=False)


async def test_memory_needs_its_own_switch_on_both_computers(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    for d in (a, b):
        await policy(client, d, roaming=True)
    item = {"kind": "memory", "name": "slot:language", "data": memory("回答用中文", slot="language")}
    # 只开了跨电脑同步：记忆不收
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json=item)
    assert r.status_code == 400 and "长期记忆" in r.json()["detail"]
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["memory"] is False

    await policy(client, a, roaming=True, roaming_memory=True)
    assert (await client.put("/api/v1/client/roaming/items", headers=ha, json=item)).status_code == 200
    # 笔记本没开记忆同步：快捷指令照样拿，记忆拿不到
    lap = (await client.get("/api/v1/client/roaming", headers=hb)).json()
    assert lap["enabled"] is True and lap["memory"] is False
    assert all(i["kind"] != "memory" for i in lap["items"])

    await policy(client, b, roaming=True, roaming_memory=True)
    lap = (await client.get("/api/v1/client/roaming", headers=hb)).json()
    got = [i for i in lap["items"] if i["kind"] == "memory"]
    assert lap["memory"] is True and len(got) == 1 and json.loads(got[0]["data"])["text"] == "回答用中文"

    # 库里加密存，摘要按原文算（两台电脑比对用）
    from app.db import get_sessionmaker
    from app.models import PersonAsset
    from app.services import roaming_service
    from sqlalchemy import select
    async with get_sessionmaker()() as session:
        row = await session.scalar(select(PersonAsset).where(PersonAsset.kind == "memory"))
        assert "回答用中文" not in row.data
        assert row.digest == roaming_service.digest(item["data"])

    # 笔记本上删掉：台式机拿到墓碑
    assert (await client.delete("/api/v1/client/roaming/items/memory/slot:language", headers=hb)).status_code == 204
    desk = [i for i in (await client.get("/api/v1/client/roaming", headers=ha)).json()["items"] if i["kind"] == "memory"]
    assert desk[0]["deleted"] is True and desk[0]["data"] == ""


@pytest.mark.parametrize("name,data,why", [
    ("a1b2c3d4e5f6", memory("ERP 密码是 abc12345", kind="fact"), "密码"),
    ("a1b2c3d4e5f6", memory("用这个 key", kind="fact", evidence="token: sk-abcdefghijklmnopqrstu"), "API 密钥"),
    ("a1b2c3d4e5f6", memory("报表放在 D 盘", kind="fact", origin="from_content"), "文件或网页"),
    ("a1b2c3d4e5f6", memory("报表放在 D 盘", kind="secret"), "类别"),
    ("../etc", memory("报表放在 D 盘", kind="fact"), "名字"),
    ("a1b2c3d4e5f6", memory("长" * 3000, kind="fact"), "太长"),
])
async def test_memory_rejects_secrets_and_foreign_content(client, name, data, why):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True, roaming_memory=True)
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "memory", "name": name, "data": data})
    assert r.status_code == 400, r.text
    assert why in r.json()["detail"]


async def test_full_store_drops_oldest_tombstones_first(client, monkeypatch):
    from app.services import roaming_service
    monkeypatch.setattr(roaming_service, "MAX_ITEMS", 3)
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True, roaming_memory=True)

    async def put(name):
        return await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "library_skill", "name": name})
    for n in ("a", "b", "c"):
        assert (await put(n)).status_code == 200
    # 满了、没有墓碑：拒收
    assert (await put("d")).status_code == 400
    # 记忆另算，不受影响
    assert (await client.put("/api/v1/client/roaming/items", headers=ha, json={
        "kind": "memory", "name": "a1b2c3d4e5f6", "data": memory("报表放在 D 盘", kind="fact")})).status_code == 200
    # 删一项留墓碑，再加：清掉墓碑腾位置
    assert (await client.delete("/api/v1/client/roaming/items/library_skill/a", headers=ha)).status_code == 204
    assert (await put("d")).status_code == 200
    names = {i["name"] for i in (await client.get("/api/v1/client/roaming", headers=ha)).json()["items"] if i["kind"] == "library_skill"}
    assert names == {"b", "c", "d"}



def chat(chat_id: str, *texts: str) -> str:
    return json.dumps({"id": chat_id, "title": "月报", "messages": [{"id": f"m{i}", "role": "user", "content": t} for i, t in enumerate(texts)]},
                      ensure_ascii=False)


async def test_chats_need_their_switch_and_detect_conflicts(client):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    other, ho = await register(client, "PC-WANG", "CORP\\wang", domain="CORP")
    for d in (a, b, other):
        await policy(client, d, roaming=True)
    # 只开了跨电脑同步：对话不收
    assert (await client.get("/api/v1/client/roaming/chats", headers=ha)).json() == {"enabled": False, "items": []}
    assert (await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "你好")})).status_code == 403
    for d in (a, b, other):
        await policy(client, d, roaming=True, roaming_chats=True)
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["chats"] is True

    r = await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "你好")})
    assert r.status_code == 200, r.text
    first = r.json()["digest"]
    # 笔记本看得到、拿得下来；别人看不到
    idx = (await client.get("/api/v1/client/roaming/chats", headers=hb)).json()
    assert [(i["id"], i["digest"]) for i in idx["items"]] == [("c1", first)]
    got = (await client.get("/api/v1/client/roaming/chats/c1", headers=hb)).json()
    assert json.loads(got["data"])["messages"][0]["content"] == "你好"
    assert (await client.get("/api/v1/client/roaming/chats", headers=ho)).json()["items"] == []
    assert (await client.get("/api/v1/client/roaming/chats/c1", headers=ho)).status_code == 404

    # 笔记本按上次的摘要写：成功；台式机还拿旧摘要写：冲突，告诉它服务端现在是哪份
    r = await client.put("/api/v1/client/roaming/chats/c1", headers=hb, json={"data": chat("c1", "你好", "笔记本"), "base": first})
    assert r.status_code == 200
    second = r.json()["digest"]
    r = await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "你好", "台式机"), "base": first})
    assert r.status_code == 409 and r.json()["detail"]["digest"] == second
    # 新对话 base 为空才行
    assert (await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "x")})).status_code == 409

    # 库里加密 + 压缩，看不到原文
    from app.db import get_sessionmaker
    from app.models import PersonChat
    from sqlalchemy import select
    async with get_sessionmaker()() as session:
        row = await session.scalar(select(PersonChat).where(PersonChat.chat_id == "c1"))
        assert "笔记本" not in row.data and "你好" not in row.data

    # 删除留墓碑；墓碑上可以重建（base 为空）
    assert (await client.delete("/api/v1/client/roaming/chats/c1", headers=ha)).status_code == 204
    idx = (await client.get("/api/v1/client/roaming/chats", headers=hb)).json()["items"]
    assert idx[0]["deleted"] is True and idx[0]["digest"] == ""
    assert (await client.get("/api/v1/client/roaming/chats/c1", headers=hb)).json()["deleted"] is True
    assert (await client.put("/api/v1/client/roaming/chats/c1", headers=hb, json={"data": chat("c1", "还要")})).status_code == 200

    # 笔记本关掉对话同步：读写都不行，台式机照常
    await policy(client, b, roaming=True, roaming_chats=False)
    assert (await client.get("/api/v1/client/roaming/chats", headers=hb)).json()["enabled"] is False
    assert (await client.get("/api/v1/client/roaming/chats/c1", headers=hb)).status_code == 403


@pytest.mark.parametrize("chat_id,data,why", [
    ("c1", chat("c2", "你好"), "看不懂"),
    ("c1", json.dumps({"id": "c1"}), "看不懂"),
    ("c1", "not json", "看不懂"),
    ("../x", chat("../x", "你好"), "ID"),
])
async def test_chats_reject_bad_shapes(client, chat_id, data, why):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True, roaming_chats=True)
    r = await client.put(f"/api/v1/client/roaming/chats/{chat_id}", headers=ha, json={"data": data})
    assert r.status_code in (400, 404, 405), r.text  # 带 ../ 的路径到不了这个接口
    if r.status_code == 400:
        assert why in r.json()["detail"]


async def test_chats_limits_and_linking(client, monkeypatch):
    from app.services import roaming_chat_service
    monkeypatch.setattr(roaming_chat_service, "MAX_CHATS", 2)
    monkeypatch.setattr(roaming_chat_service, "MAX_PERSON_BYTES", 400)
    a, ha = await register(client, "DESK", "lan")  # 本机账号
    b, hb = await register(client, "LAPTOP", "lan2")
    for d in (a, b):
        await policy(client, d, roaming=True, roaming_chats=True)
    # 没认出是谁：不能同步
    assert (await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "1")})).status_code == 403
    assert (await client.post(f"/api/v1/admin/roaming/devices/{a}/link", headers=ADMIN, json={"other_id": b})).status_code == 200

    assert (await client.put("/api/v1/client/roaming/chats/c1", headers=ha, json={"data": chat("c1", "1")})).status_code == 200
    assert (await client.put("/api/v1/client/roaming/chats/c2", headers=hb, json={"data": chat("c2", "2")})).status_code == 200
    # 满了、没有墓碑：拒收；删一个留墓碑后可以再加（清掉墓碑）
    r = await client.put("/api/v1/client/roaming/chats/c3", headers=ha, json={"data": chat("c3", "3")})
    assert r.status_code == 400 and "最多" in r.json()["detail"]
    assert (await client.delete("/api/v1/client/roaming/chats/c1", headers=ha)).status_code == 204
    r = await client.put("/api/v1/client/roaming/chats/c3", headers=ha, json={"data": chat("c3", "3")})
    assert r.status_code == 200
    # 总量超了：拒收
    r = await client.put("/api/v1/client/roaming/chats/c3", headers=ha, json={"data": chat("c3", "3" * 500), "base": r.json()["digest"]})
    assert r.status_code == 400 and "太多" in r.json()["detail"]
    ids = {i["id"] for i in (await client.get("/api/v1/client/roaming/chats", headers=hb)).json()["items"]}
    assert ids == {"c2", "c3"}


# ---------- 第四期：模板 ----------
def template(content: bytes, name: str = "周报模板", file_name: str = "周报.docx", **extra) -> str:
    import hashlib
    body = {"name": name, "usage": "写周报时用", "file_name": file_name,
            "sha256": hashlib.sha256(content).hexdigest(), "size": len(content), "created_at": "2026-12-01T08:00:00+07:00"}
    body.update(extra)
    return json.dumps(body, ensure_ascii=False)


def sha(content: bytes) -> str:
    import hashlib
    return hashlib.sha256(content).hexdigest()


async def test_templates_need_their_switch_and_carry_the_file(client, tmp_path):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    b, hb = await register(client, "LAPTOP", "CORP\\lan", domain="CORP")
    other, ho = await register(client, "PC-WANG", "CORP\\wang", domain="CORP")
    doc = b"PK\x03\x04 weekly report template"
    for d in (a, b, other):
        await policy(client, d, roaming=True)
    # 只开了跨电脑同步：模板文件、模板那一项都不收
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ha, content=doc)).status_code == 403
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "template", "name": "tpl_0123456789ab", "data": template(doc)})
    assert r.status_code == 400 and "模板" in r.json()["detail"]
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["templates"] is False
    for d in (a, b, other):
        await policy(client, d, roaming=True, roaming_templates=True)
    assert (await client.get("/api/v1/client/roaming", headers=ha)).json()["templates"] is True

    # 先写模板那一项、文件还没传：拒收
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "template", "name": "tpl_0123456789ab", "data": template(doc)})
    assert r.status_code == 400 and "还没传" in r.json()["detail"]
    # 内容和摘要对不上：拒收
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(b'x')}", headers=ha, content=doc)).status_code == 400
    assert (await client.head(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ha)).status_code == 404
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ha, content=doc)).status_code == 204
    assert (await client.head(f"/api/v1/client/roaming/files/{sha(doc)}", headers=hb)).status_code == 200
    assert (await client.head(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ho)).status_code == 404
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "template", "name": "tpl_0123456789ab", "data": template(doc)})
    assert r.status_code == 200, r.text

    # 笔记本看得到这一项、拿得到文件；别人拿不到
    items = (await client.get("/api/v1/client/roaming", headers=hb)).json()["items"]
    assert [(i["kind"], i["name"]) for i in items] == [("template", "tpl_0123456789ab")]
    got = await client.get(f"/api/v1/client/roaming/files/{sha(doc)}", headers=hb)
    assert got.status_code == 200 and got.content == doc
    assert (await client.get(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ho)).status_code == 404
    assert (await client.get("/api/v1/client/roaming", headers=ho)).json()["items"] == []

    # 服务器上的文件是加密的
    from app.config import get_settings
    stored = list((tmp_path / "data" / "roaming" / "files").iterdir()) if (tmp_path / "data").exists() else \
        list((__import__("pathlib").Path(get_settings().data_dir) / "roaming" / "files").iterdir())
    assert len(stored) == 1 and b"weekly report" not in stored[0].read_bytes()

    # 换了文件：旧文件没人用了，清掉（刚传的留一天 → 把它们的时间往前拨）
    from datetime import timedelta
    from app.db import get_sessionmaker
    from app.models import PersonFile, utcnow
    from sqlalchemy import select, update
    new = b"PK\x03\x04 weekly report template v2"
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(new)}", headers=hb, content=new)).status_code == 204
    async with get_sessionmaker()() as session:
        await session.execute(update(PersonFile).values(created_at=utcnow() - timedelta(days=2)))
        await session.commit()
    r = await client.put("/api/v1/client/roaming/items", headers=hb, json={"kind": "template", "name": "tpl_0123456789ab", "data": template(new, name="周报模板 v2")})
    assert r.status_code == 200
    async with get_sessionmaker()() as session:
        assert [f.sha256 for f in (await session.scalars(select(PersonFile))).all()] == [sha(new)]
    assert (await client.get(f"/api/v1/client/roaming/files/{sha(doc)}", headers=ha)).status_code == 404

    # 删了模板：墓碑，文件也清掉
    assert (await client.delete("/api/v1/client/roaming/items/template/tpl_0123456789ab", headers=ha)).status_code == 204
    async with get_sessionmaker()() as session:
        assert (await session.scalars(select(PersonFile))).all() == []

    # 关掉开关：读写都不行，列表里也没有模板
    await policy(client, b, roaming=True, roaming_templates=False)
    assert (await client.get(f"/api/v1/client/roaming/files/{sha(new)}", headers=hb)).status_code == 403
    assert all(i["kind"] != "template" for i in (await client.get("/api/v1/client/roaming", headers=hb)).json()["items"])
    assert (await client.delete("/api/v1/client/roaming/items/template/tpl_0123456789ab", headers=hb)).status_code == 400


@pytest.mark.parametrize("name,extra,why", [
    ("tpl_bad", {}, "编号"),
    ("tpl_0123456789ab", {"file_name": "run.exe"}, "不能存成模板"),
    ("tpl_0123456789ab", {"file_name": "page.html"}, "不能存成模板"),
    ("tpl_0123456789ab", {"file_name": "..\\..\\x.docx"}, "文件名"),
    ("tpl_0123456789ab", {"name": ""}, "名字"),
    ("tpl_0123456789ab", {"usage": "长" * 301}, "用法"),
    ("tpl_0123456789ab", {"size": 26 * 1024 * 1024}, "大小"),
    ("tpl_0123456789ab", {"sha256": "abc"}, "摘要"),
])
async def test_templates_reject_bad_shapes(client, name, extra, why):
    a, ha = await register(client, "DESK", "CORP\\lan", domain="CORP")
    await policy(client, a, roaming=True, roaming_templates=True)
    r = await client.put("/api/v1/client/roaming/items", headers=ha, json={"kind": "template", "name": name, "data": template(b"x", **extra)})
    assert r.status_code == 400 and why in r.json()["detail"], r.text


async def test_template_files_limits_and_linking(client, monkeypatch):
    from app.services import roaming_file_service
    monkeypatch.setattr(roaming_file_service, "MAX_FILE_BYTES", 100)
    monkeypatch.setattr(roaming_file_service, "MAX_PERSON_BYTES", 150)
    a, ha = await register(client, "DESK", "lan")  # 本机账号
    b, hb = await register(client, "LAPTOP", "lan2")
    for d in (a, b):
        await policy(client, d, roaming=True, roaming_templates=True)
    one, two, big = b"1" * 80, b"2" * 80, b"3" * 101
    # 没认出是谁：不能传
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(one)}", headers=ha, content=one)).status_code == 403
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(one)}", headers=hb, content=one)).status_code == 403
    # 关联前各自都还没认出；关联后共用
    assert (await client.post(f"/api/v1/admin/roaming/devices/{a}/link", headers=ADMIN, json={"other_id": b})).status_code == 200
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(big)}", headers=ha, content=big)).status_code == 413
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(one)}", headers=ha, content=one)).status_code == 204
    # 同样内容再传一次：不重复占地方
    assert (await client.put(f"/api/v1/client/roaming/files/{sha(one)}", headers=hb, content=one)).status_code == 204
    # 加起来超了：拒收
    r = await client.put(f"/api/v1/client/roaming/files/{sha(two)}", headers=hb, content=two)
    assert r.status_code == 400 and "太多" in r.json()["detail"]
    assert (await client.get(f"/api/v1/client/roaming/files/{sha(one)}", headers=hb)).content == one
