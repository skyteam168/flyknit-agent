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


# ---------- 第二期：分享变通知、到期、附件 ----------

from datetime import datetime, timedelta, timezone  # noqa: E402

from app import db  # noqa: E402
from app.models import ConversationShare  # noqa: E402


async def notices(client, headers):
    return (await client.get("/api/v1/client/notices", headers=headers)).json()


async def test_invited_people_and_departments_get_a_notice_that_follows_the_share(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True)
    zhao = await pc(client, "PC-D", "zhao", "研发部")
    li = await me(client, colleague)
    await security(client, conversation_share=True, share_outside_department=True)
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "title": "AI 平台对比", "messages": MSGS, "settings": {"allow_outside": True},
        "members": [{"kind": "person", "key": li["key"]}, {"kind": "department", "key": "研发部"}]})).json()
    nid = f"share-{share['id']}"

    got = await notices(client, colleague)
    item = next(n for n in got["items"] if n["id"] == nid)
    assert item["kind"] == "share" and item["share"]["id"] == share["id"] and item["read"] is False
    assert "zhang" in item["title"] and "AI 平台对比" in item["title"]
    assert got["unread"] >= 1
    # 部门被邀请：部门里的人都收到；分享人自己不收
    assert any(n["id"] == nid for n in (await notices(client, zhao))["items"])
    assert any(n["id"] == nid for n in (await notices(client, other))["items"])
    assert not any(n["id"] == nid for n in (await notices(client, owner))["items"])

    # 点开 = 标已读；详情里有说明，不含对话内容
    detail = (await client.get(f"/api/v1/client/notices/{nid}", headers=colleague)).json()
    assert "对比结果" not in detail["body_html"]
    assert (await client.post(f"/api/v1/client/notices/{nid}/read", headers=colleague)).status_code == 204
    assert next(n for n in (await notices(client, colleague))["items"] if n["id"] == nid)["read"] is True

    # 分享人更新了内容：又变成未读，标题写「更新了」
    await client.put(f"/api/v1/shares/{share['id']}/content", headers=owner, json={"messages": MSGS[:1]})
    item = next(n for n in (await notices(client, colleague))["items"] if n["id"] == nid)
    assert item["read"] is False and item["share"]["updated"] is True and "更新了" in item["title"]

    # 停止分享：通知消失，也读不到详情
    await client.delete(f"/api/v1/shares/{share['id']}", headers=owner)
    assert not any(n["id"] == nid for n in (await notices(client, colleague))["items"])
    assert (await client.get(f"/api/v1/client/notices/{nid}", headers=colleague)).status_code == 404
    # 别人的通知编号标不了已读
    assert (await client.post(f"/api/v1/client/notices/share-xxxxxxxxxxxxxxxxxxxxxx/read", headers=colleague)).status_code == 404


async def test_expired_shares_close_for_readers_but_managers_can_extend(client):
    owner, colleague, _ = await setup(client)
    await security(client, conversation_share=True)
    li = await me(client, colleague)
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "messages": MSGS, "expiry_days": 7, "members": [{"kind": "person", "key": li["key"]}]})).json()
    assert share["expires_at"] and share["expired"] is False
    assert (await client.post("/api/v1/shares", headers=owner, json={"messages": MSGS, "expiry_days": 400})).status_code == 422

    async with db.get_sessionmaker()() as s:
        (await s.get(ConversationShare, share["id"])).expires_at = datetime.now(timezone.utc) - timedelta(minutes=1)
        await s.commit()
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).status_code == 404
    assert (await client.get("/api/v1/shares/inbox", headers=colleague)).json() == []
    assert not any(n["kind"] == "share" for n in (await notices(client, colleague))["items"])
    # 分享人还能打开、延期
    mine = (await client.get(f"/api/v1/shares/{share['id']}", headers=owner)).json()
    assert mine["expired"] is True
    r = await client.patch(f"/api/v1/shares/{share['id']}", headers=owner, json={"expiry_days": 0})
    assert r.status_code == 200 and r.json()["expires_at"] is None
    assert (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).status_code == 200


def _xlsx() -> bytes:
    import io
    import zipfile

    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("[Content_Types].xml", "<Types/>")
    return buf.getvalue()


async def test_attachments_need_it_and_only_office_files_and_images_within_size(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True)
    li = await me(client, colleague)
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "messages": MSGS, "members": [{"kind": "person", "key": li["key"]}]})).json()
    url = f"/api/v1/shares/{share['id']}/files"
    content = _xlsx()  # zip 里带时间，只生成一次，下载回来才能逐字节比
    xlsx = ("考勤.xlsx", content, "application/octet-stream")

    # IT 没开附件
    assert (await client.post(url, headers=owner, files={"file": xlsx})).status_code == 403
    await security(client, conversation_share=True, share_attachments=True, share_attachment_mb=1)

    # 只有分享人能加
    assert (await client.post(url, headers=colleague, files={"file": xlsx})).status_code == 403
    r = await client.post(url, headers=owner, files={"file": xlsx})
    assert r.status_code == 201, r.text
    file = r.json()
    assert file["mime"].endswith("spreadsheetml.sheet")

    # 程序、脚本、网页、改了扩展名的、宏文件都不收
    for name, data in [("setup.exe", b"MZ\x90\x00" + b"0" * 100), ("run.bat", b"@echo off\r\ndel *"),
                       ("page.html", b"<script>alert(1)</script>"), ("logo.svg", b"<svg onload=alert(1)>"),
                       ("photo.png", b"MZ\x90\x00 really an exe"), ("macro.xlsm", _xlsx()),
                       ("data.txt", b"bin\x00ary")]:
        assert (await client.post(url, headers=owner, files={"file": (name, data, "image/png")})).status_code == 415, name
    # 文本、图片照收
    assert (await client.post(url, headers=owner, files={"file": ("说明.md", "# 标题\n内容".encode(), "text/plain")})).status_code == 201
    assert (await client.post(url, headers=owner, files={"file": ("a.png", b"\x89PNG\r\n\x1a\n" + b"0" * 64, "image/png")})).status_code == 201
    # 太大
    big = ("big.pdf", b"%PDF-1.7\n" + b"0" * (1024 * 1024 + 10), "application/pdf")
    assert (await client.post(url, headers=owner, files={"file": big})).status_code == 413

    # 能看的人才能下载；按附件下载，不让浏览器猜类型
    detail = (await client.get(f"/api/v1/shares/{share['id']}", headers=colleague)).json()
    assert [f["name"] for f in detail["files"]] == ["考勤.xlsx", "说明.md", "a.png"]
    d = await client.get(f"{url}/{file['id']}", headers=colleague)
    assert d.status_code == 200 and d.content == content
    assert d.headers["x-content-type-options"] == "nosniff" and "attachment" in d.headers["content-disposition"]
    assert (await client.get(f"{url}/{file['id']}", headers=other)).status_code == 403

    # 停止分享：附件一起删掉
    await client.delete(f"/api/v1/shares/{share['id']}", headers=owner)
    from app.config import get_settings
    from pathlib import Path

    assert not (Path(get_settings().data_dir) / "share_files" / file["id"]).exists()


async def test_phones_bound_to_an_invited_pc_can_read_but_not_manage(client):
    owner, colleague, other = await setup(client)
    await security(client, conversation_share=True, share_attachments=True)
    li = await me(client, colleague)
    share = (await client.post("/api/v1/shares", headers=owner, json={
        "title": "AI 平台对比", "messages": MSGS, "members": [{"kind": "person", "key": li["key"], "role": "manager"}]})).json()
    content = _xlsx()
    file = (await client.post(f"/api/v1/shares/{share['id']}/files", headers=owner,
                              files={"file": ("考勤.xlsx", content, "application/octet-stream")})).json()

    async def phone(pc_headers):
        code = (await client.post("/api/v1/client/mobile/pair-code", headers=pc_headers)).json()["code"]
        r = await client.post("/api/v1/mobile/pair", json={"code": code, "name": "PDA", "app_version": "0.1.0"})
        assert r.status_code == 200, r.text
        return {"Authorization": f"Bearer {r.json()['token']}"}

    r = await client.put("/api/v1/admin/mobile", headers=ADMIN, json={"enabled": True})
    assert r.status_code == 200, r.text
    li_phone = await phone(colleague)
    wang_phone = await phone(other)

    assert [s["id"] for s in (await client.get("/api/v1/mobile/shares", headers=li_phone)).json()] == [share["id"]]
    got = (await client.get(f"/api/v1/mobile/shares/{share['id']}", headers=li_phone)).json()
    assert got["messages"][1]["content"] == "这是对比结果……" and got["files"][0]["name"] == "考勤.xlsx"
    assert "members" not in got and "settings" not in got  # 手机只读，名单和设置不给
    d = await client.get(f"/api/v1/mobile/shares/{share['id']}/files/{file['id']}", headers=li_phone)
    assert d.status_code == 200 and d.content == content
    # 没被邀请的人的手机看不了；电脑的令牌不能当手机令牌用
    assert (await client.get(f"/api/v1/mobile/shares/{share['id']}", headers=wang_phone)).status_code == 403
    assert (await client.get("/api/v1/mobile/shares", headers=colleague)).status_code == 401
    # 手机端总开关关掉就都不行
    await client.put("/api/v1/admin/mobile", headers=ADMIN, json={"enabled": False})
    assert (await client.get("/api/v1/mobile/shares", headers=li_phone)).status_code == 403
