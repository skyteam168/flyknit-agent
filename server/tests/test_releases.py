"""员工端版本发布与自动更新。

发布一个版本，全厂电脑会自己装上。这是这套系统里影响面最大的动作，所以：
上传和发布分两步、限超级管理员、客户端只认 sha256。
"""

import hashlib
import io
import json
import zipfile

import pytest
from conftest import ADMIN

pytestmark = pytest.mark.asyncio

INIT = "init-pass-123"


def a_zip(marker: str = "hello") -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as z:
        # 固定文件时间：zip 里会记修改时间（2 秒精度），不固定的话两次生成跨过整 2 秒就不是同一个包，sha256 对不上
        z.writestr(zipfile.ZipInfo("FlyknitBuddy.exe", date_time=(2026, 1, 1, 0, 0, 0)), marker)
    return buffer.getvalue()


async def owner_headers(client, username="it.yang"):
    await client.post("/api/v1/admin/users", headers=ADMIN,
                      json={"username": username, "password": INIT, "is_owner": True})
    r = await client.post("/api/v1/admin/login", json={"username": username, "password": INIT})
    headers = {"Authorization": f"Bearer {r.json()['token']}"}
    await client.post("/api/v1/admin/password", headers=headers,
                      json={"old_password": INIT, "new_password": INIT + "-ok"})
    r = await client.post("/api/v1/admin/login", json={"username": username, "password": INIT + "-ok"})
    return {"Authorization": f"Bearer {r.json()['token']}"}


async def upload(client, headers, version="0.2.0", notes="修了几个问题", body=None):
    return await client.post(
        "/api/v1/admin/releases",
        headers=headers,
        files={"file": (f"FlyknitBuddy-{version}.zip", body or a_zip(version), "application/zip")},
        data={"version": version, "notes": notes},
    )


async def publish(client, headers, release_id):
    return await client.patch(f"/api/v1/admin/releases/{release_id}", headers=headers, json={"published": True})


# ---------- 上传与发布 ----------

async def test_uploading_does_not_publish(client, device_headers):
    """传完就下发的话，传错一个包等于几百台电脑一起装错。"""
    headers = await owner_headers(client)
    r = await upload(client, headers)
    assert r.status_code == 201, r.text
    assert r.json()["published"] is False

    # 没发布之前客户端看不到
    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})
    assert r.json()["available"] is False


async def test_publishing_makes_it_visible_to_clients(client, device_headers):
    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    assert (await publish(client, headers, release["id"])).status_code == 200

    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})
    body = r.json()
    assert body["available"] is True
    assert body["version"] == "0.2.0"
    assert body["notes"] == "修了几个问题"
    assert body["sha256"] == hashlib.sha256(a_zip("0.2.0")).hexdigest()


async def test_a_client_already_on_the_latest_gets_nothing(client, device_headers):
    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    await publish(client, headers, release["id"])

    for current in ("0.2.0", "0.3.0"):
        r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": current})
        assert r.json()["available"] is False, current


async def test_the_newest_version_wins_not_the_newest_upload(client, device_headers):
    """补传一个旧版本不该把它变成「最新」——按版本号比，不按上传时间。"""
    headers = await owner_headers(client)
    new = (await upload(client, headers, version="0.10.0")).json()
    old = (await upload(client, headers, version="0.9.0")).json()
    await publish(client, headers, new["id"])
    await publish(client, headers, old["id"])

    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})
    assert r.json()["version"] == "0.10.0"


async def test_two_published_versions_old_clients_get_the_newer_one(client, device_headers):
    """0.3.12 和 0.3.13 同时「下发中」：装着 0.3.12 及更早的拿到 0.3.13，设备列表记下它报的版本。"""
    headers = await owner_headers(client)
    for v in ("0.3.12", "0.3.13"):
        await publish(client, headers, (await upload(client, headers, version=v)).json()["id"])

    for current in ("0.3.9", "0.3.12"):
        r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": current})
        assert r.json()["available"] is True and r.json()["version"] == "0.3.13", current
    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.3.13"})
    assert r.json()["available"] is False

    devices = (await client.get("/api/v1/admin/devices", headers=ADMIN)).json()
    assert [d["client_version"] for d in devices] == ["0.3.13"]


async def test_unpublishing_pulls_it_back(client, device_headers):
    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    await publish(client, headers, release["id"])
    await client.patch(f"/api/v1/admin/releases/{release['id']}", headers=headers, json={"published": False})

    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})
    assert r.json()["available"] is False


# ---------- 校验 ----------

async def test_a_bad_version_number_is_refused(client):
    headers = await owner_headers(client)
    for bad in ("最新版", "v", "2026-10-07 的包", ""):
        r = await upload(client, headers, version=bad)
        assert r.status_code in (400, 422), bad


async def test_only_zip_is_accepted(client):
    headers = await owner_headers(client)
    r = await client.post("/api/v1/admin/releases", headers=headers,
                          files={"file": ("setup.exe", b"MZ...", "application/octet-stream")},
                          data={"version": "0.2.0"})
    assert r.status_code == 400


async def test_the_same_version_cannot_be_uploaded_twice(client):
    """同一个版本号传两次，员工电脑就说不清自己装的是哪一份。"""
    headers = await owner_headers(client)
    assert (await upload(client, headers, version="0.2.0")).status_code == 201
    r = await upload(client, headers, version="0.2.0", body=a_zip("不一样的内容"))
    assert r.status_code == 409


# ---------- 权限 ----------

async def test_only_an_owner_can_upload_or_publish(client):
    owner = await owner_headers(client)
    await client.post("/api/v1/admin/users", headers=ADMIN,
                      json={"username": "it.li", "password": INIT, "can_dispatch": True})
    r = await client.post("/api/v1/admin/login", json={"username": "it.li", "password": INIT})
    h = {"Authorization": f"Bearer {r.json()['token']}"}
    await client.post("/api/v1/admin/password", headers=h,
                      json={"old_password": INIT, "new_password": INIT + "-ok"})
    r = await client.post("/api/v1/admin/login", json={"username": "it.li", "password": INIT + "-ok"})
    dispatcher = {"Authorization": f"Bearer {r.json()['token']}"}

    # 能下发运维任务 ≠ 能换掉全厂电脑上的程序本身
    assert (await upload(client, dispatcher, version="9.9.9")).status_code == 403
    release = (await upload(client, owner)).json()
    assert (await publish(client, dispatcher, release["id"])).status_code == 403


async def test_a_device_token_cannot_reach_the_admin_side(client, device_headers):
    assert (await client.get("/api/v1/admin/releases", headers=device_headers)).status_code == 403


async def test_downloading_needs_a_device_token(client, device_headers):
    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    await publish(client, headers, release["id"])

    assert (await client.get("/api/v1/client/update/download")).status_code == 401
    r = await client.get("/api/v1/client/update/download", headers=device_headers)
    assert r.status_code == 200
    assert hashlib.sha256(r.content).hexdigest() == release["sha256"]


# ---------- 文件丢了 ----------

async def test_a_release_whose_file_vanished_is_not_offered(client, device_headers, tmp_path):
    """
    让客户端去下一个下不到的包，只会反复失败。当作没有更新，并在日志里喊一声。
    """
    from pathlib import Path

    from app.config import get_settings

    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    await publish(client, headers, release["id"])
    Path(get_settings().data_dir, "releases", f"{release['sha256']}.zip").unlink()

    r = await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})
    assert r.json()["available"] is False
    # 后台列表上标出来，别让它看着还是「下发中」
    listed = (await client.get("/api/v1/admin/releases", headers=headers)).json()
    assert [x["file_missing"] for x in listed] == [True]


async def test_a_release_whose_file_vanished_cannot_be_published(client):
    from pathlib import Path

    from app.config import get_settings

    headers = await owner_headers(client)
    release = (await upload(client, headers)).json()
    Path(get_settings().data_dir, "releases", f"{release['sha256']}.zip").unlink()
    r = await publish(client, headers, release["id"])
    assert r.status_code == 400


def a_published_folder(built_version: str, folder: str = "FlyknitBuddy/") -> bytes:
    """dotnet publish 出来的样子：deps.json 里把项目自己记成 FlyknitBuddy/版本号。"""
    deps = {
        "runtimeTarget": {"name": ".NETCoreApp,Version=v8.0/win-x64"},
        "libraries": {
            f"FlyknitBuddy/{built_version}": {"type": "project", "serviceable": False, "sha512": ""},
            "Markdig/0.37.0": {"type": "package"},
        },
    }
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as z:
        z.writestr(folder + "FlyknitBuddy.exe", "exe")
        z.writestr(folder + "FlyknitUpdater.exe", "updater")
        z.writestr(folder + "FlyknitBuddy.deps.json", "﻿" + json.dumps(deps))
    return buffer.getvalue()


async def test_the_version_built_into_the_program_must_match(client):
    """填 0.2.0 但程序里编的还是 0.1.0：装上后它还报 0.1.0，会一直以为有新版本、反复重装。"""
    headers = await owner_headers(client)
    r = await upload(client, headers, "0.2.0", body=a_published_folder("0.1.0"))
    assert r.status_code == 400
    assert "0.1.0" in r.json()["detail"] and "-p:Version=0.2.0" in r.json()["detail"]

    assert (await upload(client, headers, "0.2.0", body=a_published_folder("0.2.0"))).status_code == 201
    # 1.3 和 1.3.0 是同一个版本；deps.json 在根目录也认
    assert (await upload(client, headers, "1.3", body=a_published_folder("1.3.0", folder=""))).status_code == 201


# ---------- Mac 版（按系统分开发） ----------

def a_mac_zip(version: str, marker: str = "mac", top: str = "FlyknitBuddy.app") -> bytes:
    import plistlib
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as z:
        plist = plistlib.dumps({"CFBundleIdentifier": "com.flyknit.buddy", "CFBundleShortVersionString": version})
        z.writestr(zipfile.ZipInfo(f"{top}/Contents/Info.plist", date_time=(2026, 1, 1, 0, 0, 0)), plist)
        z.writestr(zipfile.ZipInfo(f"{top}/Contents/MacOS/FlyknitBuddy", date_time=(2026, 1, 1, 0, 0, 0)), marker)
    return buffer.getvalue()


async def upload_mac(client, headers, version="0.3.0", platform="macos-arm64", body=None):
    return await client.post(
        "/api/v1/admin/releases",
        headers=headers,
        files={"file": (f"FlyknitBuddy-{version}-{platform}.zip", body or a_mac_zip(version, platform), "application/zip")},
        data={"version": version, "notes": "Mac 新版", "platform": platform},
    )


async def test_mac_and_windows_releases_do_not_mix(client, device_headers):
    """服务端以前不分系统，Mac 版会把 Windows 包下下来。现在各发各的：老员工端（不带 platform）只看 Windows。"""
    headers = await owner_headers(client)
    win = (await upload(client, headers, version="0.5.0")).json()
    await publish(client, headers, win["id"])
    r = await upload_mac(client, headers, version="0.3.0")
    assert r.status_code == 201, r.text
    mac = r.json()
    assert mac["platform"] == "macos-arm64"
    r = await client.patch(f"/api/v1/admin/releases/{mac['id']}", headers=headers,
                           params={"platform": "macos-arm64"}, json={"published": True})
    assert r.status_code == 200, r.text

    # Windows（不带 platform）还是只看到 Windows 的
    body = (await client.get("/api/v1/client/update", headers=device_headers, params={"version": "0.1.0"})).json()
    assert body["available"] is True and body["version"] == "0.5.0" and body["platform"] == "windows"
    # Apple 芯片的 Mac 看到自己的
    body = (await client.get("/api/v1/client/update", headers=device_headers,
                             params={"version": "0.1.0", "platform": "macos-arm64"})).json()
    assert body["available"] is True and body["version"] == "0.3.0" and body["platform"] == "macos-arm64"
    assert body["sha256"] == hashlib.sha256(a_mac_zip("0.3.0", "macos-arm64")).hexdigest()
    # Intel 的 Mac 没有包：不更新，也不会拿到 Windows 的
    body = (await client.get("/api/v1/client/update", headers=device_headers,
                             params={"version": "0.1.0", "platform": "macos-x64"})).json()
    assert body["available"] is False

    r = await client.get("/api/v1/client/update/download", headers=device_headers,
                         params={"version": "0.3.0", "platform": "macos-arm64"})
    assert r.status_code == 200 and r.content == a_mac_zip("0.3.0", "macos-arm64")
    # Mac 的版本号拿去 Windows 那边下：没有
    r = await client.get("/api/v1/client/update/download", headers=device_headers, params={"version": "0.3.0"})
    assert r.status_code == 404

    rows = (await client.get("/api/v1/admin/releases", headers=headers)).json()
    assert sorted((x["platform"], x["version"]) for x in rows) == [("macos-arm64", "0.3.0"), ("windows", "0.5.0")]


async def test_the_same_version_number_can_exist_per_platform(client):
    """两边用同一个版本号很常见；同一系统里还是不许重复。"""
    headers = await owner_headers(client)
    assert (await upload(client, headers, version="0.4.0")).status_code == 201
    assert (await upload_mac(client, headers, version="0.4.0", platform="macos-arm64")).status_code == 201
    assert (await upload_mac(client, headers, version="0.4.0", platform="macos-x64")).status_code == 201
    r = await upload_mac(client, headers, version="0.4.0", platform="macos-arm64", body=a_mac_zip("0.4.0", "other"))
    assert r.status_code == 409


async def test_mac_zip_must_hold_the_app_with_the_same_version(client):
    headers = await owner_headers(client)
    r = await upload_mac(client, headers, version="0.3.0", body=a_zip("0.3.0"))
    assert r.status_code == 400 and "FlyknitBuddy.app" in r.json()["detail"]
    r = await upload_mac(client, headers, version="0.3.0", body=a_mac_zip("0.2.9"))
    assert r.status_code == 400 and "0.2.9" in r.json()["detail"]
    # 套一层文件夹也认
    r = await upload_mac(client, headers, version="0.3.0", body=a_mac_zip("0.3.0", top="out/FlyknitBuddy.app"))
    assert r.status_code == 201, r.text
    r = await upload_mac(client, headers, version="0.3.1", platform="linux", body=a_mac_zip("0.3.1"))
    assert r.status_code == 400


async def test_deleting_a_mac_release_uses_its_own_table(client, device_headers):
    """两张表的编号会重复：删 / 改 Mac 版本要带 platform，不能误删同编号的 Windows 版本。"""
    headers = await owner_headers(client)
    win = (await upload(client, headers, version="0.5.0")).json()
    mac = (await upload_mac(client, headers, version="0.3.0")).json()
    assert win["id"] == mac["id"]  # 两张表各从 1 开始
    r = await client.delete(f"/api/v1/admin/releases/{mac['id']}", headers=headers, params={"platform": "macos-arm64"})
    assert r.status_code == 204
    rows = (await client.get("/api/v1/admin/releases", headers=headers)).json()
    assert [(x["platform"], x["version"]) for x in rows] == [("windows", "0.5.0")]
    # Windows 的包文件还在，照样能发布
    assert (await publish(client, headers, win["id"])).status_code == 200
