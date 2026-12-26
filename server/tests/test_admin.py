import pytest

from conftest import ADMIN, setup_models

pytestmark = pytest.mark.asyncio


async def test_admin_requires_token(client):
    assert (await client.get("/api/v1/admin/providers")).status_code == 401
    r = await client.get("/api/v1/admin/providers", headers={"Authorization": "Bearer wrong"})
    assert r.status_code == 403


async def test_provider_key_is_masked(client):
    r = await client.post("/api/v1/admin/providers", headers=ADMIN,
                          json={"name": "内部", "base_url": "http://10.0.0.1/v1/", "api_key": "sk-1234567890"})
    assert r.status_code == 201
    body = r.json()
    assert body["api_key_masked"] == "sk-****7890"
    assert body["base_url"] == "http://10.0.0.1/v1"
    assert "sk-1234567890" not in r.text


async def test_route_rejects_unknown_scene(client):
    r = await client.put("/api/v1/admin/routes/foo", headers=ADMIN, json={"model_id": None})
    assert r.status_code == 400


async def test_client_config_lists_scenes_and_policy(client, device_headers):
    await setup_models(client)
    r = await client.get("/api/v1/client/config", headers=device_headers)
    assert r.status_code == 200
    data = r.json()
    scenes = {s["scene"]: s for s in data["scenes"]}
    assert scenes["agent"]["available"] and scenes["agent"]["model_name"] == "Qwen3.5-397B"
    # translate 未单独配置时回退到 chat
    assert scenes["translate"]["available"]
    assert any("rm" in p for p in data["policy"]["blocked_patterns"])


async def test_policy_update_bumps_version_and_validates(client):
    policy = (await client.get("/api/v1/admin/policy", headers=ADMIN)).json()
    v = policy["version"]
    policy["blocked_patterns"].append(r"\bmy-danger\b")
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 200 and r.json()["version"] == v + 1

    policy["blocked_patterns"].append("([unclosed")
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 400


async def test_smb_password_never_returned(client):
    r = await client.put("/api/v1/admin/smb", headers=ADMIN,
                         json={"domain": "FACTORY", "username": "svc_install", "password": "P@ss",
                               "share_root": r"\\fileserver\software"})
    assert r.status_code == 200
    assert r.json()["password_set"] is True
    assert "P@ss" not in r.text
    # 不传密码时保持原密码
    r = await client.put("/api/v1/admin/smb", headers=ADMIN, json={"username": "svc_install2"})
    assert r.json()["password_set"] is True


async def test_audit_roundtrip(client, device_headers):
    r = await client.post("/api/v1/audit", headers=device_headers, json={"items": [
        {"tool_name": "run_shell", "arguments": "rm -rf C:\\", "risk": "blocked", "decision": "blocked"},
        {"tool_name": "write_file", "arguments": "D:\\a.txt", "risk": "confirm", "decision": "approved",
         "status": "ok"},
    ]})
    assert r.status_code == 204
    rows = (await client.get("/api/v1/admin/audit?decision=blocked", headers=ADMIN)).json()
    assert len(rows) == 1
    assert rows[0]["machine_name"] == "PC-001"


async def test_audit_accepts_session_approvals_and_null_subtask(client, device_headers):
    """员工端会传「本次对话都允许」（session），主助手自己的调用 subtask_id 是 null：都要收下，不能整批拒收。"""
    r = await client.post("/api/v1/audit", headers=device_headers, json={"items": [
        {"tool_name": "write_file", "arguments": "a.txt", "risk": "confirm", "decision": "session",
         "status": "ok", "subtask_id": None, "actor": None},
    ]})
    assert r.status_code == 204, r.text
    rows = (await client.get("/api/v1/admin/audit?decision=session", headers=ADMIN)).json()
    assert [(x["decision"], x["subtask_id"], x["actor"]) for x in rows] == [("session", "", "")]


async def test_nul_characters_are_dropped_before_saving(client, device_headers):
    """命令输出里偶尔带 \x00：PostgreSQL 的文本存不了，整批审计会写不进去。写库前去掉，两种库都一样。"""
    r = await client.post("/api/v1/audit", headers=device_headers, json={"items": [
        {"tool_name": "run_shell", "arguments": "{\"command\": \"type a.bin\"}", "risk": "auto",
         "decision": "auto", "status": "ok", "summary": "退出码：0\r\nMZ\u0000\u0000\u0003"},
    ]})
    assert r.status_code == 204, r.text
    from sqlalchemy import select

    from app import db
    from app.models import AuditLog

    async with db.get_sessionmaker()() as s:
        assert (await s.scalars(select(AuditLog.summary))).all() == ["退出码：0\r\nMZ\x03"]


async def test_audit_export_csv(client, device_headers, chat_reader_headers):
    import csv
    import io

    await client.post("/api/v1/audit", headers=device_headers, json={"items": [
        {"tool_name": "run_shell", "arguments": "rm -rf C:\\", "risk": "blocked", "decision": "blocked",
         "summary": "命中安全规则"},
        {"tool_name": "run_shell", "arguments": "=HYPERLINK(\"http://x\")", "risk": "confirm",
         "decision": "approved", "status": "ok"},
    ]})

    assert (await client.get("/api/v1/admin/audit/export")).status_code == 401

    # 共享令牌拿得到管控字段，但拿不到参数列——它答不出「是谁导的」
    r = await client.get("/api/v1/admin/audit/export", headers=ADMIN)
    assert r.status_code == 200
    assert "参数" not in r.content.decode("utf-8-sig").splitlines()[0]
    assert "rm -rf" not in r.text

    # 具名的、有查看聊天权限的账号才拿得到完整内容
    r = await client.get("/api/v1/admin/audit/export", headers=chat_reader_headers)
    assert r.status_code == 200
    assert r.headers["content-type"].startswith("text/csv")
    assert "attachment" in r.headers["content-disposition"]
    assert r.content.startswith("\ufeff".encode())  # Excel 打开中文不乱码靠这个
    table = list(csv.reader(io.StringIO(r.content.decode("utf-8-sig"))))
    assert table[0][0] == "编号" and "计算机名" in table[0]
    assert len(table) == 3
    args = table[0].index("参数")
    # 以 = 开头的内容加了单引号，Excel 不会当公式执行
    assert any(row[args] == "'=HYPERLINK(\"http://x\")" for row in table[1:])
    assert any(row[args] == "rm -rf C:\\" for row in table[1:])

    r = await client.get("/api/v1/admin/audit/export?decision=blocked", headers=ADMIN)
    assert len(list(csv.reader(io.StringIO(r.content.decode("utf-8-sig"))))) == 2

    r = await client.get("/api/v1/admin/audit/export?since=2000-01-01&until=2000-01-02", headers=ADMIN)
    assert len(list(csv.reader(io.StringIO(r.content.decode("utf-8-sig"))))) == 1

    r = await client.get("/api/v1/admin/audit/export?since=2026-02-01&until=2026-01-01", headers=ADMIN)
    assert r.status_code == 400


async def test_policy_allowed_domains_are_normalized(client):
    policy = (await client.get("/api/v1/admin/policy", headers=ADMIN)).json()
    assert "localhost" in policy["allowed_domains"] and policy["allow_private_network"] is True

    policy["allowed_domains"] = ["https://ERP.Example.com/login", "*.github.com", "erp.example.com"]
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 200
    assert r.json()["allowed_domains"] == ["erp.example.com", "*.github.com"]

    policy["allowed_domains"] = ["bad domain!"]
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 400


async def test_policy_desktop_apps_are_normalized_and_reach_clients(client, device_headers):
    """电脑操作允许的程序：默认空；保存时只留进程名、统一小写补 .exe、去重；不像进程名的拒收；员工端拉配置能拿到。"""
    policy = (await client.get("/api/v1/admin/policy", headers=ADMIN)).json()
    assert policy["desktop_apps"] == []

    policy["desktop_apps"] = ["C:\\Program Files\\ERP\\ERP.EXE", "wms", "erp.exe", " Kingdee K3 "]
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 200
    assert r.json()["desktop_apps"] == ["erp.exe", "wms.exe", "kingdee k3.exe"]
    data = (await client.get("/api/v1/client/config", headers=device_headers)).json()
    assert data["policy"]["desktop_apps"] == ["erp.exe", "wms.exe", "kingdee k3.exe"]

    for bad in (["erp<script>"], [""], [123], "erp.exe"):
        policy["desktop_apps"] = bad
        r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
        assert r.status_code == 400, bad


async def test_policy_browser_confirm_hosts_are_normalized_and_reach_clients(client, device_headers):
    """浏览器「打开前每次都要确认」的地址（S-05）：默认空；网址剥成主机名、网段规整、去重；乱写的拒收；员工端能拿到。"""
    policy = (await client.get("/api/v1/admin/policy", headers=ADMIN)).json()
    assert policy["browser_confirm_hosts"] == []

    policy["browser_confirm_hosts"] = ["http://HR.corp:8080/admin", "*.finance.corp", ".mes", "10.8.3.4", "10.8.0.1/16", "hr.corp"]
    r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
    assert r.status_code == 200, r.text
    expected = ["hr.corp", "*.finance.corp", ".mes", "10.8.3.4", "10.8.0.0/16"]
    assert r.json()["browser_confirm_hosts"] == expected
    data = (await client.get("/api/v1/client/config", headers=device_headers)).json()
    assert data["policy"]["browser_confirm_hosts"] == expected

    for bad in (["*"], ["bad host!"], ["10.0.0.0/40"], [""], "hr.corp"):
        policy["browser_confirm_hosts"] = bad
        r = await client.put("/api/v1/admin/policy", headers=ADMIN, json=policy)
        assert r.status_code == 400, bad


async def test_computer_use_settings_default_off_and_locked(client):
    """电脑操作默认关、锁定；「每一步都先确认」默认开、锁定。"""
    catalog = {i["key"]: i for i in (await client.get("/api/v1/admin/security/catalog", headers=ADMIN)).json()}
    assert catalog["computer_use"]["default"] is False and catalog["computer_use"]["locked_by_default"] is True
    assert catalog["computer_use_confirm_all"]["default"] is True and catalog["computer_use_confirm_all"]["locked_by_default"] is True
    # 「指给我看」：AI 只指不点，也默认关、锁定
    assert catalog["computer_guide"]["default"] is False and catalog["computer_guide"]["locked_by_default"] is True
    # 看图识别界面（视觉兜底）：截图要上传，也默认关、锁定
    assert catalog["computer_vision"]["default"] is False and catalog["computer_vision"]["locked_by_default"] is True


async def test_old_stored_policy_gets_new_fields(client, device_headers):
    # 模拟老版本存下的策略：没有 allowed_domains
    from app.db import get_sessionmaker
    from app.services import settings_store

    async with get_sessionmaker()() as session:
        await settings_store.set_value(session, settings_store.POLICY_KEY, {"version": 3, "blocked_patterns": []})
    data = (await client.get("/api/v1/client/config", headers=device_headers)).json()
    assert data["policy"]["version"] == 3
    assert "localhost" in data["policy"]["allowed_domains"]
