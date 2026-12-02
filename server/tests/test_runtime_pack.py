"""
运行环境包（docs/runtime-pack.md）：IT 上传 Python / Node / Git，员工端拿清单、按设备令牌下载、核对 SHA-256。
总开关默认关；关着时清单为空、下载 404；只认三种、版本号和格式要合规；同一种只留一个版本；设备改不了。
"""

import hashlib
import io
import zipfile

from tests.conftest import ADMIN


def _zip(name: str = "python.exe") -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr(f"python/{name}", b"MZ fake")
    return buf.getvalue()


async def _upload(client, name="python", version="3.13.1", filename="cpython-3.13.1-install_only.zip", data: bytes | None = None):
    data = _zip() if data is None else data
    return await client.post("/api/v1/admin/runtimes/upload", headers=ADMIN,
                             data={"name": name, "version": version}, files={"file": (filename, data, "application/zip")})


async def _config(client, device_headers) -> dict:
    return (await client.get("/api/v1/client/config", headers=device_headers)).json()["runtimes"]


async def test_off_by_default_and_nothing_downloadable(client, device_headers):
    r = (await client.get("/api/v1/admin/runtimes", headers=ADMIN)).json()
    assert r["enabled"] is False and r["items"] == {}
    assert set(r["known"]) == {"python", "node", "git"}
    assert (await _upload(client)).status_code == 200
    # 上传了但没打开：员工端看不到、下不了
    assert await _config(client, device_headers) == {"enabled": False}
    assert (await client.get("/api/v1/runtimes/python/file", headers=device_headers)).status_code == 404


async def test_enabled_manifest_download_and_hash(client, device_headers):
    data = _zip()
    up = (await _upload(client, data=data)).json()
    assert up["sha256"] == hashlib.sha256(data).hexdigest() and up["size"] == len(data) and up["format"] == "zip"
    r = await client.put("/api/v1/admin/runtimes", headers=ADMIN,
                         json={"enabled": True, "pip_index": "https://mirrors.aliyun.com/pypi/simple", "npm_registry": "https://registry.npmmirror.com"})
    assert r.status_code == 200

    m = await _config(client, device_headers)
    assert m["enabled"] and m["pip_index"].startswith("https://mirrors.aliyun.com")
    item = m["items"][0]
    assert item["name"] == "python" and item["version"] == "3.13.1" and item["bin"] == ["", "Scripts"] and item["exe"] == "python.exe"
    assert item["sha256"] == up["sha256"] and item["url"] == "api/v1/runtimes/python/file"

    got = await client.get("/api/v1/runtimes/python/file", headers=device_headers)
    assert got.status_code == 200 and got.content == data
    # 没有设备令牌下不了
    assert (await client.get("/api/v1/runtimes/python/file")).status_code in (401, 403)
    # 设备调不了管理接口
    assert (await client.get("/api/v1/admin/runtimes", headers=device_headers)).status_code in (401, 403)


async def test_validation(client):
    assert (await _upload(client, name="java")).status_code == 400
    assert (await _upload(client, version="../../etc")).status_code == 400
    assert (await _upload(client, filename="python.exe")).status_code == 400
    assert (await _upload(client, data=b"")).status_code == 400
    bad = await client.put("/api/v1/admin/runtimes", headers=ADMIN, json={"enabled": True, "pip_index": "ftp://x"})
    assert bad.status_code == 400


async def test_new_version_replaces_old_and_delete(client, device_headers):
    from app.services import runtime_pack

    assert (await _upload(client, version="3.12.8")).status_code == 200
    assert (await _upload(client, version="3.13.1", filename="py.tar.gz")).status_code == 200
    files = sorted(p.name for p in runtime_pack.storage_dir().iterdir())
    assert files == ["python-3.13.1.tar.gz"]  # 旧版本的文件删掉了
    await client.put("/api/v1/admin/runtimes", headers=ADMIN, json={"enabled": True})
    assert (await _config(client, device_headers))["items"][0]["format"] == "tar.gz"

    assert (await client.delete("/api/v1/admin/runtimes/python", headers=ADMIN)).status_code == 200
    assert (await _config(client, device_headers))["items"] == []
    assert list(runtime_pack.storage_dir().iterdir()) == []
    assert (await client.delete("/api/v1/admin/runtimes/python", headers=ADMIN)).status_code == 404


async def test_settings_change_bumps_config_revision(client, device_headers):
    before = (await client.get("/api/v1/client/config", headers=device_headers)).json()["revision"]
    await client.put("/api/v1/admin/runtimes", headers=ADMIN, json={"enabled": True})
    after = (await client.get("/api/v1/client/config", headers=device_headers)).json()["revision"]
    assert after > before  # 员工端长轮询马上拉新配置
