"""分享对话：认人（域账号）、范围、协作者权限、部门外、IT 开关、审计、落地页不露内容。"""

from conftest import ADMIN

MSGS = [{"role": "user", "content": "帮我比较几家 AI 办公平台"}, {"role": "assistant", "content": "这是对比结果……"}]


async def pc(client, machine, user, dept="", domain="FLYKNIT", guid=""):
    r = await client.post("/api/v1/devices/register", json={
        "enrollment_key": "test-enroll", "machine_name": machine, "user_name": f"{domain}\\{user}" if domain else user,
        "login_method": "domain" if domain else "local", "domain": domain, "machine_guid": guid or machine,
    })
    assert r.status_code == 200, r.text
    body = r.json()
    if dept:
        r2 = await client.patch(f"/api/v1/admin/devices/{body['device_id']}", headers=ADMIN, json={"department": dept})
        assert r2.status_code == 200, r2.text
    return {"Authorization": f"Bearer {body['token']}"}


async def security(client, **values):
    r = await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": values, "locks": {}})
    assert r.status_code == 200, r.text


async def setup(client):
    for d in ("行政部", "研发部"):
        await client.post("/api/v1/admin/departments", headers=ADMIN, json={"name": d})
    owner = await pc(client, "PC-A", "zhang", "行政部")
    colleague = await pc(client, "PC-B", "li", "行政部")
    other = await pc(client, "PC-C", "wang", "研发部")
    return owner, colleague, other


async def me(client, headers):
    return (await client.get("/api/v1/shares/status", headers=headers)).json()["me"]


async def test_off_by_default_and_nothing_can_be_shared(client):
    owner, _, _ = await setup(client)
    status = (await client.get("/api/v1/shares/status", headers=owner)).json()
    assert status["allowed"] is False
    r = await client.post("/api/v1/shares", headers=owner, json={"messages": MSGS})
    assert r.status_code == 403


async def test_invited_only_people_can_open_and_the_same_person_on_another_pc_too(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True)
    li = await me(client, colleague)
    assert li["key"] == "flyknit\\li"  # 按域账号认人
    r = await client.post("/api/v1/shares", headers=owner, json={
        "title": "AI 平台对比", "messages": MSGS, "members": [{"kind": "person", "key": li["key"]}]})
    assert r.status_code == 201, r.text
    share = r.json()
    assert len(share["id"]) >= 16

    got = (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).json()
    assert got["role"] == "reader" and got["messages"][1]["content"] == "这是对比结果……"
    assert got["members"] is None  # 默认只有可管理的人能看名单
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=other)).status_code == 403

    # 同一个人换了一台电脑
    li2 = await pc(client, "PC-B2", "li", "行政部")
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=li2)).status_code == 200
    inbox = (await client.get("/api/v1/shares/inbox", headers=li2)).json()
    assert [s["id"] for s in inbox] == [share["id"]]
    assert [s["id"] for s in (await client.get("/api/v1/shares/mine", headers=owner)).json()] == [share["id"]]

    # 本机账号登录的同名账号不是同一个人
    local = await pc(client, "PC-X", "li", "行政部", domain="")
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=local)).status_code == 403


async def test_department_scope_and_outside_department_needs_it_and_the_share_setting(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True)
    share = (await client.post("/api/v1/shares", headers=owner, json={"messages": MSGS, "scope": "department"})).json()
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).status_code == 200
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=other)).status_code == 403

    # 全公司 / 邀请别的部门：IT 没开就不行
    r = await client.patch(f"/api/v1/shares/{share['id']}", headers=owner, json={"scope": "company"})
    assert r.status_code == 403 and "本部门" in r.json()["detail"]
    wang = await me(client, other)
    r = await client.post(f"/api/v1/shares/{share['id']}/members", headers=owner, json={"kind": "person", "key": wang["key"]})
    assert r.status_code == 403
    r = await client.post(f"/api/v1/shares/{share['id']}/members", headers=owner, json={"kind": "department", "key": "研发部"})
    assert r.status_code == 403

    # IT 开了，但这条分享没开「允许分享到部门外」
    await security(client, conversation_share=True, share_outside_department=True)
    r = await client.patch(f"/api/v1/shares/{share['id']}", headers=owner, json={"scope": "company"})
    assert r.status_code == 403 and "允许分享到部门外" in r.json()["detail"]
    await client.patch(f"/api/v1/shares/{share['id']}", headers=owner, json={"settings": {"allow_outside": True}})
    assert (await client.patch(f"/api/v1/shares/{share['id']}", headers=owner, json={"scope": "company"})).status_code == 200
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=other)).status_code == 200


async def test_readers_cannot_manage_unless_allowed_and_never_widen_or_promote(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True, share_outside_department=True)
    li = await me(client, colleague)
    wang = await me(client, other)
    zhao = await pc(client, "PC-D", "zhao", "行政部")
    zhao_key = (await me(client, zhao))["key"]
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "messages": MSGS, "members": [{"kind": "person", "key": li["key"]}],
        "settings": {"allow_outside": True}})).json()
    sid = share["id"]

    # 默认「可管理的用户」才能加人、改设置、停止分享
    assert (await client.post(f"/api/v1/shares/{sid}/members", headers=colleague, json={"kind": "person", "key": zhao_key})).status_code == 403
    assert (await client.patch(f"/api/v1/shares/{sid}", headers=colleague, json={"scope": "department"})).status_code == 403
    assert (await client.delete(f"/api/v1/shares/{sid}", headers=colleague)).status_code == 403

    # 改成「可阅读的用户」也能看名单、加人：只能加成可阅读，不能加到部门外（只有可管理的人能分享到部门外）
    await client.patch(f"/api/v1/shares/{sid}", headers=owner, json={"settings": {"member_admin": "reader"}})
    assert (await client.get(f"/api/v1/shares/{sid}", headers=colleague)).json()["members"] is not None
    assert (await client.post(f"/api/v1/shares/{sid}/members", headers=colleague,
                              json={"kind": "person", "key": zhao_key, "role": "manager"})).status_code == 403
    assert (await client.post(f"/api/v1/shares/{sid}/members", headers=colleague,
                              json={"kind": "person", "key": zhao_key})).status_code == 200
    assert (await client.post(f"/api/v1/shares/{sid}/members", headers=colleague,
                              json={"kind": "person", "key": wang["key"]})).status_code == 403
    # 可阅读的人不能给自己升级
    assert (await client.post(f"/api/v1/shares/{sid}/members", headers=colleague,
                              json={"kind": "person", "key": li["key"], "role": "manager"})).status_code == 403

    # 可管理的人：能停止分享
    members = (await client.post(f"/api/v1/shares/{sid}/members", headers=owner,
                                 json={"kind": "person", "key": li["key"], "role": "manager"})).json()
    zhao_row = next(m for m in members if m["key"] == zhao_key)
    # 可阅读的人不能移除可管理的人
    li_row = next(m for m in members if m["key"] == li["key"])
    assert (await client.delete(f"/api/v1/shares/{sid}/members/{li_row['id']}", headers=zhao)).status_code == 403
    assert (await client.delete(f"/api/v1/shares/{sid}/members/{zhao_row['id']}", headers=colleague)).status_code == 200
    assert (await client.get(f"/api/v1/shares/{sid}", headers=zhao)).status_code == 403
    assert (await client.delete(f"/api/v1/shares/{sid}", headers=colleague)).status_code == 204
    assert (await client.get(f"/api/v1/shares/{sid}", headers=owner)).status_code == 404


async def test_it_switch_off_closes_existing_shares_and_everything_is_audited(client, chat_reader_headers):
    owner, colleague, _ = await setup(client)
    await security(client, conversation_share=True)
    share = (await client.post("/api/v1/shares", headers=owner, json={"messages": MSGS, "scope": "department"})).json()
    await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)
    await security(client, conversation_share=False)
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).status_code == 403

    logs = (await client.get("/api/v1/admin/audit?limit=50", headers=chat_reader_headers)).json()
    items = logs["items"] if isinstance(logs, dict) else logs
    tools = {row["tool_name"] for row in items}
    assert {"share.create", "share.view"} <= tools
    # 审计里不放对话内容
    assert all("这是对比结果" not in (row.get("summary") or "") + (row.get("arguments") or "") for row in items)


async def test_only_the_owner_can_replace_content_and_limits_hold(client):
    owner, colleague, _ = await setup(client)
    await security(client, conversation_share=True)
    li = await me(client, colleague)
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "messages": MSGS, "members": [{"kind": "person", "key": li["key"], "role": "manager"}]})).json()
    new = [{"role": "assistant", "content": "更新后的结论"}]
    assert (await client.put(f"/api/v1/shares/{share['id']}/content", headers=colleague, json={"messages": new})).status_code == 403
    assert (await client.put(f"/api/v1/shares/{share['id']}/content", headers=owner, json={"messages": new})).status_code == 200
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).json()["message_count"] == 1
    # 只收 user / assistant 的文字；工具、系统消息丢掉
    r = await client.post("/api/v1/shares", headers=owner, json={"messages": [{"role": "system", "content": "x"}]})
    assert r.status_code == 400
    r = await client.post("/api/v1/shares", headers=owner, json={"messages": [{"role": "user", "content": "x"}] * 301})
    assert r.status_code == 413


async def test_unknown_or_guessed_ids_say_nothing_and_landing_page_has_no_content(client):
    owner, _, _ = await setup(client)
    await security(client, conversation_share=True)
    share = (await client.post("/api/v1/shares", headers=owner, json={"title": "机密对比", "messages": MSGS})).json()
    assert (await client.get("/api/v1/shares/not-a-real-share-id-x", headers=owner)).status_code == 404
    assert (await client.get("/api/v1/shares/../../admin", headers=owner)).status_code == 404
    page = await client.get(f"/s/{share['id']}")
    assert page.status_code == 200
    assert f"flyknit://share/{share['id']}" in page.text
    assert "机密对比" not in page.text and "对比结果" not in page.text
    bad = await client.get('/s/"><script>alert(1)</script>')
    assert "<script>alert" not in bad.text and "flyknit://" not in bad.text


async def test_directory_finds_people_by_name_and_departments(client):
    owner, _, _ = await setup(client)
    await security(client, conversation_share=True)
    found = (await client.get("/api/v1/shares/directory", headers=owner)).json()
    assert [p["key"] for p in found["people"]] == ["flyknit\\li"]  # 不搜时先列本部门，不含自己
    found = (await client.get("/api/v1/shares/directory?q=wang", headers=owner)).json()
    assert [p["key"] for p in found["people"]] == ["flyknit\\wang"]
    assert {d["key"] for d in (await client.get("/api/v1/shares/directory?q=研发", headers=owner)).json()["departments"]} == {"研发部"}
