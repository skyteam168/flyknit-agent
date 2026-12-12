"""产品页下载：默认关闭；超级管理员打开后，产品页能下到带专用凭证的员工端，凭证能吊销、能换。"""

import io
import json
import zipfile

import pytest
from conftest import ADMIN
from test_client_package import SERVER, nested_zip, register, released, split_setup, with_setup
from test_releases import owner_headers

pytestmark = pytest.mark.asyncio


async def test_closed_by_default(client):
    assert (await client.get("/api/v1/public/release")).json() == {
        "download_enabled": False, "version": "", "notes": "", "size": 0, "published_at": "", "formats": [], "mac": []}
    r = await client.get("/api/v1/public/download")
    assert r.status_code == 404 and "暂未开放" in r.json()["detail"]


async def test_open_download_and_install(client):
    headers = await owner_headers(client)
    await released(client, headers, version="0.3.0", body=with_setup("0.3.0"))

    # 地址不完整不让开
    r = await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": "10.0.0.5:8000"})
    assert r.status_code == 400
    r = await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER + "/"})
    assert r.status_code == 200, r.text
    conf = r.json()
    assert conf["enabled"] and conf["server_url"] == SERVER and conf["ticket_id"] and conf["version"] == "0.3.0"

    info = (await client.get("/api/v1/public/release")).json()
    assert info["download_enabled"] and info["version"] == "0.3.0" and info["formats"] == ["exe", "zip"]

    # 安装程序：外壳 + 带凭证的 zip；第二次直接用缓存，内容一样
    r = await client.get("/api/v1/public/download")
    assert r.status_code == 200 and "FlyknitBuddy-Setup-0.3.0.exe" in r.headers["content-disposition"]
    _, inner = split_setup(r.content)
    with zipfile.ZipFile(io.BytesIO(inner)) as z:
        provision = json.loads(z.read("FlyknitBuddy/flyknit.provision.json"))
    assert provision["server_url"] == SERVER and provision["label"] == "产品页下载"
    assert (await client.get("/api/v1/public/download")).content == r.content

    # 免安装版
    r = await client.get("/api/v1/public/download", params={"format": "zip"})
    with zipfile.ZipFile(io.BytesIO(r.content)) as z:
        assert json.loads(z.read("FlyknitBuddy/flyknit.provision.json"))["ticket"] == provision["ticket"]

    # 装上就能登录；后台看得到这张凭证用了几次
    assert (await register(client, provision["ticket"])).status_code == 200
    assert (await client.get("/api/v1/admin/landing", headers=headers)).json()["ticket_uses"] == 1

    # 外泄了：换一张，旧的注册不上，新下的包带新凭证
    r = await client.post("/api/v1/admin/landing/rotate", headers=headers)
    assert r.json()["ticket_id"] != conf["ticket_id"]
    assert (await register(client, provision["ticket"], machine_name="PC-QC-02")).status_code == 403
    _, inner = split_setup((await client.get("/api/v1/public/download")).content)
    with zipfile.ZipFile(io.BytesIO(inner)) as z:
        assert json.loads(z.read("FlyknitBuddy/flyknit.provision.json"))["ticket"] != provision["ticket"]

    # 关掉：产品页显示暂未开放
    await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": False})
    assert not (await client.get("/api/v1/public/release")).json()["download_enabled"]
    assert (await client.get("/api/v1/public/download")).status_code == 404


async def test_revoked_ticket_is_replaced_when_reopened(client):
    headers = await owner_headers(client)
    await released(client, headers, body=nested_zip("0.3.0"))
    first = (await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER})).json()
    # 旧的打包脚本出来的没有安装程序外壳：只能下 zip
    assert (await client.get("/api/v1/public/release")).json()["formats"] == ["zip"]
    assert (await client.get("/api/v1/public/download")).status_code == 400

    # 在「安装凭证」里吊销了：产品页暂停下载，重新打开时换一张新的
    await client.post(f"/api/v1/admin/tickets/{first['ticket_id']}/revoke", headers=headers)
    assert not (await client.get("/api/v1/public/release")).json()["download_enabled"]
    again = (await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": ""})).json()
    assert again["ticket_id"] not in (None, first["ticket_id"]) and again["server_url"] == SERVER


async def test_only_owners_can_open_it(client):
    assert (await client.put("/api/v1/admin/landing", json={"enabled": True, "server_url": SERVER})).status_code in (401, 403)
    assert (await client.get("/api/v1/admin/landing", headers=ADMIN)).status_code == 200


async def test_landing_page_is_served_at_root(client):
    r = await client.get("/")
    assert r.status_code == 200 and "FlyknitBuddy" in r.text
    # 接口和后台不受影响
    assert (await client.get("/healthz")).status_code == 200
    assert (await client.get("/api/v1/public/release")).status_code == 200


async def test_help_center_is_served_under_help(client):
    """帮助中心（site/ 构建产物）挂在 /help：页面、搜索用的资源都能拿到；/docs 仍是接口文档，接口不受影响。"""
    r = await client.get("/help/")
    assert r.status_code == 200 and "FlyknitBuddy" in r.text
    # 手敲的 /help（没有结尾斜杠）转到 /help/
    redirect = await client.get("/help")
    assert redirect.status_code in (301, 302, 307) and redirect.headers["location"].endswith("/help/")
    # 资源路径都带 /help/ 前缀（VitePress base），不会和产品页、后台的路径混在一起
    assert 'href="/help/' in r.text or 'src="/help/' in r.text
    page = await client.get("/help/guide/introduction.html")
    assert page.status_code == 200 and "介绍" in page.text
    # 产品页导航里有入口
    assert 'href="/help/"' in (await client.get("/")).text
    # FastAPI 的接口文档还在 /docs，接口照常
    assert (await client.get("/docs")).status_code == 200
    assert (await client.get("/api/v1/public/release")).status_code == 200
    assert (await client.get("/help/no-such-page.html")).status_code == 404


async def test_installer_only_hides_portable_zip(client):
    """免安装版没有运维代理、不能自动升级：后台可以让产品页只提供安装程序。默认关（两种都给）。"""
    headers = await owner_headers(client)
    await released(client, headers, version="0.3.0", body=with_setup("0.3.0"))
    conf = (await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER})).json()
    assert conf["installer_only"] is False
    assert (await client.get("/api/v1/public/release")).json()["formats"] == ["exe", "zip"]

    conf = (await client.put("/api/v1/admin/landing", headers=headers,
                             json={"enabled": True, "server_url": SERVER, "installer_only": True})).json()
    assert conf["installer_only"] is True
    assert (await client.get("/api/v1/public/release")).json()["formats"] == ["exe"]
    r = await client.get("/api/v1/public/download", params={"format": "zip"})
    assert r.status_code == 404 and "安装程序" in r.json()["detail"]
    assert (await client.get("/api/v1/public/download")).status_code == 200

    # 只改地址、不带这个字段（老版本后台）：设置保持不变
    conf = (await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER})).json()
    assert conf["installer_only"] is True

    # 后台「员工端版本」里 IT 自己照样能下 zip（不受产品页开关影响）
    assert (await client.get("/api/v1/admin/landing", headers=headers)).json()["installer_only"] is True


async def test_installer_only_keeps_zip_when_package_has_no_installer(client):
    """老打包脚本出来的包没有安装程序外壳：只提供安装程序会变成什么都下不了，这时照旧给 zip。"""
    headers = await owner_headers(client)
    await released(client, headers, body=nested_zip("0.3.0"))
    await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER, "installer_only": True})
    assert (await client.get("/api/v1/public/release")).json()["formats"] == ["zip"]
    assert (await client.get("/api/v1/public/download", params={"format": "zip"})).status_code == 200


async def test_mac_downloads_come_with_the_landing_ticket(client):
    """产品页也能下 Mac 版：开通包里「双击开通」放在 .app 旁边，带的是产品页专用凭证；Windows 和 Mac 的缓存互不清掉。"""
    from test_client_package import mac_released
    headers = await owner_headers(client)
    await released(client, headers, version="0.3.0", body=with_setup("0.3.0"))
    await mac_released(client, headers, version="0.4.0", platform="macos-arm64")
    r = await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER})
    assert r.status_code == 200, r.text

    info = (await client.get("/api/v1/public/release")).json()
    assert info["version"] == "0.3.0" and [m["platform"] for m in info["mac"]] == ["macos-arm64"]
    assert info["mac"][0]["version"] == "0.4.0"

    r = await client.get("/api/v1/public/download", params={"platform": "macos-arm64"})
    assert r.status_code == 200 and "FlyknitBuddy-0.4.0-macos-arm64.zip" in r.headers["content-disposition"]
    with zipfile.ZipFile(io.BytesIO(r.content)) as z:
        provision = json.loads(z.read("双击开通.flyknit"))
        assert z.read("FlyknitBuddy.app/Contents/MacOS/FlyknitBuddy") == b"macos-arm64"
    assert provision["server_url"] == SERVER and provision["label"] == "产品页下载"

    # 先下 Windows 再下 Mac，Mac 的缓存还在、内容一样
    win = await client.get("/api/v1/public/download")
    assert win.status_code == 200
    assert (await client.get("/api/v1/public/download", params={"platform": "macos-arm64"})).content == r.content
    _, inner = split_setup(win.content)
    with zipfile.ZipFile(io.BytesIO(inner)) as z:
        assert json.loads(z.read("FlyknitBuddy/flyknit.provision.json"))["ticket"] == provision["ticket"]

    # 没发布的芯片下不了；Mac 装上用开通文件登录
    assert (await client.get("/api/v1/public/download", params={"platform": "macos-x64"})).status_code == 404
    r = await register(client, provision["ticket"], method="mac", machine_name="MAC-QC-01", user_name="zhangsan", domain="")
    assert r.status_code == 200, r.text


async def test_only_a_mac_version_still_opens_the_landing_download(client):
    """只发布了 Mac 版也能开放下载：Windows 部分空着，Mac 按钮照常。"""
    from test_client_package import mac_released
    headers = await owner_headers(client)
    await mac_released(client, headers, version="0.4.0", platform="macos-x64")
    await client.put("/api/v1/admin/landing", headers=headers, json={"enabled": True, "server_url": SERVER})
    info = (await client.get("/api/v1/public/release")).json()
    assert info["download_enabled"] and info["version"] == "" and info["formats"] == []
    assert [m["platform"] for m in info["mac"]] == ["macos-x64"]
    assert (await client.get("/api/v1/public/download")).status_code == 404
    assert (await client.get("/api/v1/public/download", params={"platform": "macos-x64"})).status_code == 200
