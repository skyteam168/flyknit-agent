"""员工自己添加连接器（docs/user-connectors.md）。

重点：开关在服务端按这台电脑最终生效的值判断（默认关）；只属于这台电脑；只收在线服务；明文密钥拒收；
并进 /client/mcp/vendors 走同一条路；审计来源由服务端填；搜索只查 MCP 官方目录。
"""

import httpx
import pytest
import respx

from app.services import user_connector_service
from conftest import ADMIN

pytestmark = pytest.mark.asyncio

REGISTRY = "https://registry.modelcontextprotocol.io/v0/servers"

GOOD = {
    "name": "Linear",
    "description": "项目管理",
    "url": "https://mcp.linear.app/mcp",
    "headers": {"Authorization": "Bearer ${API_KEY}"},
    "auth": "fields",
    "fields": [{"key": "API_KEY", "label": "API Key", "secret": True, "required": True}],
}


async def register(client, machine: str) -> tuple[int, dict]:
    r = await client.post("/api/v1/devices/register",
                          json={"enrollment_key": "test-enroll", "machine_name": machine, "user_name": machine.lower()})
    assert r.status_code == 200, r.text
    headers = {"Authorization": f"Bearer {r.json()['token']}"}
    devices = (await client.get("/api/v1/admin/devices", headers=ADMIN)).json()
    return next(d["id"] for d in devices if d["machine_name"] == machine), headers


async def allow(client, device_id: int, on: bool = True):
    r = await client.put(f"/api/v1/admin/devices/{device_id}/policy", headers=ADMIN,
                         json={"overrides": {"user_connectors": on}, "locks": {}})
    assert r.status_code == 200, r.text


async def add(client, dev, **overrides):
    return await client.post("/api/v1/client/mcp/mine", headers=dev, json={**GOOD, **overrides})


@pytest.fixture(autouse=True)
def _clear_cache():
    user_connector_service._CACHE.clear()


# ---------- 开关 ----------
async def test_off_by_default_and_locked(client):
    _, h = await register(client, "PC-STAFF")
    sec = (await client.get("/api/v1/client/config", headers=h)).json()["security"]["user_connectors"]
    assert sec["value"] is False and sec["locked"] is True

    listing = (await client.get("/api/v1/client/mcp/mine", headers=h)).json()
    assert listing == {"enabled": False, "max": 20, "items": []}
    assert (await add(client, h)).status_code == 403
    assert (await client.get("/api/v1/client/mcp/mine/search", headers=h)).status_code == 403
    assert (await client.post("/api/v1/client/mcp/mine/registry", headers=h, json={"name": "app.linear/linear"})).status_code == 403


async def test_only_the_allowed_computer_can_add_and_only_it_sees_them(client):
    cto_id, cto = await register(client, "PC-CTO")
    _, staff = await register(client, "PC-STAFF")
    await allow(client, cto_id)

    r = await add(client, cto)
    assert r.status_code == 201, r.text
    mine = r.json()
    assert mine["id"].startswith("my-linear-")

    vendors = (await client.get("/api/v1/client/mcp/vendors", headers=cto)).json()
    [v] = [v for v in vendors if v["id"] == mine["id"]]
    assert v["source_type"] == "user"
    assert v["needs_input"] == ["API_KEY"] and v["preset"] == {}
    assert v["readonly_tools"] == [] and v["task_approval"] is False

    # 别的电脑看不到、改不了、删不了
    assert all(x["id"] != mine["id"] for x in (await client.get("/api/v1/client/mcp/vendors", headers=staff)).json())
    other_id, other = await register(client, "PC-OTHER")
    await allow(client, other_id)
    assert (await client.put(f"/api/v1/client/mcp/mine/{mine['id']}", headers=other, json=GOOD)).status_code == 404
    assert (await client.delete(f"/api/v1/client/mcp/mine/{mine['id']}", headers=other)).status_code == 404


async def test_department_switch_works_and_turning_it_off_stops_delivery(client):
    dev_id, h = await register(client, "PC-RD")
    r = await client.post("/api/v1/admin/departments", headers=ADMIN, json={"name": "研发部"})
    assert r.status_code == 201
    assert (await client.patch(f"/api/v1/admin/devices/{dev_id}", headers=ADMIN, json={"department": "研发部"})).status_code == 200
    dept = r.json()["id"]
    await client.put(f"/api/v1/admin/departments/{dept}/policy", headers=ADMIN, json={"overrides": {"user_connectors": True}, "locks": {}})

    created = (await add(client, h)).json()
    assert any(v["id"] == created["id"] for v in (await client.get("/api/v1/client/mcp/vendors", headers=h)).json())

    # IT 关掉：不再下发（员工端会自己断开），也不能再加；但能删
    await client.put(f"/api/v1/admin/departments/{dept}/policy", headers=ADMIN, json={"overrides": {"user_connectors": False}, "locks": {}})
    assert all(v["id"] != created["id"] for v in (await client.get("/api/v1/client/mcp/vendors", headers=h)).json())
    assert (await add(client, h, name="Other")).status_code == 403
    assert (await client.delete(f"/api/v1/client/mcp/mine/{created['id']}", headers=h)).status_code == 204


# ---------- 检查 ----------
@pytest.mark.parametrize("overrides,message", [
    ({"transport": "stdio", "url": "npx"}, "只能添加在线服务"),
    ({"url": "http://mcp.example.com/mcp"}, "https"),
    ({"url": "${URL}/mcp"}, "开头要写死"),
    ({"url": "https://user:pw@mcp.example.com/mcp"}, "用户名密码"),
    ({"url": "https://mcp.example.com/mcp?api_key=sk-live-1234567890abcdef"}, "看起来是密钥"),
    ({"headers": {"Authorization": "Bearer sk-live-1234567890abcdefghijkl"}, "auth": "none", "fields": []}, "直接写了密钥"),
    ({"headers": {"X-Api-Key": "abc"}, "auth": "none", "fields": []}, "直接写了密钥"),
    ({"headers": {"X-Trace": "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ012345"}, "auth": "none", "fields": []}, "直接写了密钥"),
    ({"headers": {"Authorization": "Bearer ${TOKEN}"}, "fields": []}, "没有定义"),
])
async def test_mistakes_and_pasted_secrets_are_refused(client, overrides, message):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    r = await add(client, h, **overrides)
    assert r.status_code in (400, 422), r.text
    if r.status_code == 400:
        assert message in r.json()["detail"]


async def test_intranet_http_and_placeholders_are_fine(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    assert (await add(client, h, url="http://10.1.2.3:8080/mcp", headers={}, auth="none", fields=[])).status_code == 201
    assert (await add(client, h, url="https://mcp.example.com/mcp?key=${API_KEY}", headers={})).status_code == 201
    assert (await add(client, h, name="无需登录", url="https://mcp.example.com/sse", transport="sse", headers={}, auth="none", fields=[])).status_code == 201


async def test_limit_per_computer(client, monkeypatch):
    monkeypatch.setattr(user_connector_service, "MAX_PER_DEVICE", 2)
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    assert (await add(client, h)).status_code == 201
    assert (await add(client, h)).status_code == 201
    r = await add(client, h)
    assert r.status_code == 400 and "最多" in r.json()["detail"]


async def test_update_keeps_id(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    created = (await add(client, h)).json()
    r = await client.put(f"/api/v1/client/mcp/mine/{created['id']}", headers=h, json={**GOOD, "name": "Linear 工作区"})
    assert r.status_code == 200
    assert r.json()["id"] == created["id"] and r.json()["name"] == "Linear 工作区"


# ---------- 审计 ----------
async def test_audit_source_is_filled_by_the_server(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    created = (await add(client, h)).json()
    tool = f"mcp__{created['id']}__create_issue"
    r = await client.post("/api/v1/audit", headers=h, json={"items": [
        {"conversation_id": "c1", "tool_name": tool, "arguments": "{}", "risk": "confirm", "decision": "approved", "status": "ok", "summary": ""},
    ]})
    assert r.status_code == 204, r.text
    logs = (await client.get("/api/v1/admin/audit", headers=ADMIN, params={"device_id": dev_id})).json()
    items = logs["items"] if isinstance(logs, dict) else logs
    assert any(i.get("mcp_source") == f"user:{dev_id}" for i in items)


# ---------- 搜索 MCP 官方目录 ----------
SERVERS = {"servers": [
    {"server": {"name": "app.linear/linear", "title": "Linear", "description": "Issues", "version": "1.0.0",
                "remotes": [{"type": "streamable-http", "url": "https://mcp.linear.app/mcp"}]}},
    {"server": {"name": "io.github.someone/local-only", "description": "只有 npm 包",
                "packages": [{"registryType": "npm", "identifier": "local-only", "transport": {"type": "stdio"}}]}},
    {"server": {"name": "com.example/keyed", "title": "Keyed", "icons": [{"src": "http://insecure/icon.png"}],
                "remotes": [{"type": "sse", "url": "https://keyed.example.com/sse",
                             "headers": [{"name": "Authorization", "value": "Bearer {token}", "isSecret": True}]}]}},
]}


@respx.mock
async def test_search_returns_only_online_services(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    route = respx.get(REGISTRY).mock(return_value=httpx.Response(200, json=SERVERS))
    r = await client.get("/api/v1/client/mcp/mine/search", headers=h, params={"q": "linear"})
    assert r.status_code == 200, r.text
    items = r.json()
    assert [i["name"] for i in items] == ["app.linear/linear", "com.example/keyed"]
    assert items[0]["transport"] == "http" and items[0]["needs_key"] is False
    assert items[1]["transport"] == "sse" and items[1]["needs_key"] is True
    assert items[1]["icon"] == ""  # 非 https 图标不要
    assert route.calls[0].request.url.params["search"] == "linear"

    # 缓存：同一个词不再去问
    await client.get("/api/v1/client/mcp/mine/search", headers=h, params={"q": "linear"})
    assert route.call_count == 1


@respx.mock
async def test_registry_draft_fills_the_form_with_placeholders(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    respx.get(REGISTRY).mock(return_value=httpx.Response(200, json={"servers": [SERVERS["servers"][2]]}))
    r = await client.post("/api/v1/client/mcp/mine/registry", headers=h, json={"name": "com.example/keyed"})
    assert r.status_code == 200, r.text
    draft = r.json()
    assert draft["transport"] == "sse" and draft["url"] == "https://keyed.example.com/sse"
    assert draft["headers"]["Authorization"].startswith("Bearer ${")
    assert draft["auth"] == "fields" and draft["source"] == "registry"
    # 草稿直接能存
    assert (await add(client, h, **draft)).status_code == 201


@respx.mock
async def test_local_only_servers_cannot_be_added(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    respx.get(REGISTRY).mock(return_value=httpx.Response(200, json={"servers": [SERVERS["servers"][1]]}))
    r = await client.post("/api/v1/client/mcp/mine/registry", headers=h, json={"name": "io.github.someone/local-only"})
    assert r.status_code == 400 and "本机程序" in r.json()["detail"]


async def test_registry_name_must_look_like_one(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    r = await client.post("/api/v1/client/mcp/mine/registry", headers=h, json={"name": "http://169.254.169.254/latest"})
    assert r.status_code == 400


@respx.mock
async def test_registry_down_is_a_clear_error(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    respx.get(REGISTRY).mock(side_effect=httpx.ConnectError("boom"))
    r = await client.get("/api/v1/client/mcp/mine/search", headers=h, params={"q": "x"})
    assert r.status_code == 502 and "MCP 官方目录" in r.json()["detail"]


# ---------- 后台 ----------
async def test_admin_sees_them_and_can_adopt_into_company_catalog(client):
    dev_id, h = await register(client, "PC-CTO")
    await allow(client, dev_id)
    created = (await add(client, h)).json()

    listing = (await client.get("/api/v1/admin/mcp/user-connectors", headers=ADMIN)).json()
    [row] = listing
    assert row["id"] == created["id"] and row["machine_name"] == "PC-CTO"

    r = await client.post(f"/api/v1/admin/mcp/user-connectors/{created['id']}/adopt", headers=ADMIN, json={})
    assert r.status_code == 201, r.text
    vendor = r.json()
    assert vendor["id"] == "linear" and vendor["enabled"] is False  # 先停用，IT 设好范围再上架
    assert vendor["headers"] == {"Authorization": "Bearer ${API_KEY}"}
    # 再收一次：标识冲突
    assert (await client.post(f"/api/v1/admin/mcp/user-connectors/{created['id']}/adopt", headers=ADMIN, json={})).status_code == 409
    assert (await client.post(f"/api/v1/admin/mcp/user-connectors/{created['id']}/adopt", headers=ADMIN, json={"id": "my-x"})).status_code == 400

    assert (await client.delete(f"/api/v1/admin/mcp/user-connectors/{created['id']}", headers=ADMIN)).status_code == 204
    assert all(v["id"] != created["id"] for v in (await client.get("/api/v1/client/mcp/vendors", headers=h)).json())


async def test_devices_cannot_use_admin_endpoints(client):
    _, h = await register(client, "PC-STAFF")
    assert (await client.get("/api/v1/admin/mcp/user-connectors", headers=h)).status_code in (401, 403)
