"""
品牌素材库（docs/brand-kits.md）：总开关默认关、按部门 / 电脑下发（服务端执行）、文件按文件头认类型、
有脚本的 SVG 拒收、范围外下载 404、删除连文件一起删。
"""

import struct
import zlib

from test_departments import assign, department, register

from tests.conftest import ADMIN

BASE = "/api/v1/admin/brand-kits"


def png(w: int = 4, h: int = 3) -> bytes:
    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    raw = b"".join(b"\x00" + b"\xff\x00\x00" * w for _ in range(h))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


async def create(client, **kw) -> dict:
    body = {"name": "公司品牌", "colors": [{"name": "主色", "hex": "1d4ed8", "usage": "标题"}],
            "fonts": [{"name": "思源黑体", "usage": "标题", "fallback": "Microsoft YaHei"}],
            "guidelines": "Logo 四周留白不少于 Logo 高度的一半；不要拉伸变形。"} | kw
    r = await client.post(BASE, headers=ADMIN, json=body)
    assert r.status_code == 201, r.text
    return r.json()


async def upload(client, kit_id: str, data: bytes, name="横版 Logo", filename="logo.png", kind="logo"):
    return await client.post(f"{BASE}/{kit_id}/assets", headers=ADMIN, data={"name": name, "kind": kind},
                             files={"file": (filename, data, "application/octet-stream")})


async def switch(client, on: bool):
    r = await client.put(f"{BASE}/settings", headers=ADMIN, json={"enabled": on})
    assert r.status_code == 200 and r.json() == {"enabled": on}


async def test_off_by_default_and_admin_only(client, device_headers):
    assert (await client.get(f"{BASE}/settings", headers=ADMIN)).json() == {"enabled": False}
    kit = await create(client)
    assert kit["colors"] == [{"name": "主色", "hex": "#1D4ED8", "usage": "标题"}]  # 补 #、转大写
    r = await upload(client, kit["id"], png())
    assert r.status_code == 201, r.text
    asset = r.json()
    assert asset["mime"] == "image/png" and (asset["width"], asset["height"]) == (4, 3)

    # 总开关关着：员工端什么都拿不到，文件也下载不了
    assert (await client.get("/api/v1/client/brand", headers=device_headers)).json() == {"enabled": False, "kits": []}
    r = await client.get(f"/api/v1/client/brand/{kit['id']}/assets/{asset['id']}", headers=device_headers)
    assert r.status_code == 404

    # 员工端、没登录都不能动管理接口
    assert (await client.get(BASE, headers=device_headers)).status_code in (401, 403)
    assert (await client.get(BASE)).status_code == 401
    assert (await client.get("/api/v1/client/brand")).status_code == 401

    await switch(client, True)
    body = (await client.get("/api/v1/client/brand", headers=device_headers)).json()
    assert body["enabled"] is True and body["kits"][0]["guidelines"].startswith("Logo")
    assert body["kits"][0]["assets"][0]["sha256"] == asset["sha256"] and "file" not in body["kits"][0]["assets"][0]
    r = await client.get(f"/api/v1/client/brand/{kit['id']}/assets/{asset['id']}", headers=device_headers)
    assert r.status_code == 200 and r.content == png() and r.headers["content-type"] == "image/png"
    assert r.headers["x-content-type-options"] == "nosniff"


async def test_scope_enforced_on_server(client):
    await department(client, "设计部")
    await department(client, "外贸部")
    design_id, design = await register(client, "PC-DESIGN")
    trade_id, trade = await register(client, "PC-TRADE")
    await assign(client, design_id, "设计部")
    await assign(client, trade_id, "外贸部")
    company = await create(client, name="全公司")
    only_design = await create(client, name="设计部子品牌", scope_departments=["设计部"])
    await create(client, name="停用的", enabled=False)
    asset = (await upload(client, only_design["id"], png())).json()
    await switch(client, True)

    names = lambda h: [k["name"] for k in h["kits"]]  # noqa: E731
    # 部门的排在全公司前面（更具体的优先）
    assert names((await client.get("/api/v1/client/brand", headers=design)).json()) == ["设计部子品牌", "全公司"]
    assert names((await client.get("/api/v1/client/brand", headers=trade)).json()) == ["全公司"]

    url = f"/api/v1/client/brand/{only_design['id']}/assets/{asset['id']}"
    assert (await client.get(url, headers=trade)).status_code == 404  # 范围外：按 ID 直接下也拿不到
    assert (await client.get(url, headers=design)).status_code == 200
    assert (await client.get(f"/api/v1/client/brand/{company['id']}/assets/{asset['id']}", headers=design)).status_code == 404

    # 收回范围后马上拿不到
    body = dict(only_design, scope_departments=["外贸部"])
    assert (await client.put(f"{BASE}/{only_design['id']}", headers=ADMIN, json=body)).status_code == 200
    assert (await client.get(url, headers=design)).status_code == 404


async def test_file_checks(client):
    kit = await create(client)
    kid = kit["id"]
    # 扩展名骗不了：按文件头认
    r = await upload(client, kid, b"MZ\x90\x00 not an image", filename="logo.png")
    assert r.status_code == 422 and "PNG" in r.json()["detail"]
    for bad in ('<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>',
                '<svg xmlns="http://www.w3.org/2000/svg" onload="x()"></svg>',
                '<svg xmlns="http://www.w3.org/2000/svg"><image href="https://evil.example/a.png"/></svg>',
                '<svg xmlns="http://www.w3.org/2000/svg"><foreignObject><div/></foreignObject></svg>'):
        r = await upload(client, kid, bad.encode(), filename="logo.svg")
        assert r.status_code == 422 and "SVG" in r.json()["detail"], bad
    ok = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 120 40"><rect width="120" height="40" fill="#1D4ED8"/></svg>'
    r = await upload(client, kid, ok.encode(), filename="logo.svg")
    assert r.status_code == 201 and r.json()["mime"] == "image/svg+xml" and r.json()["width"] == 120
    jpg = b"\xff\xd8\xff\xe0\x00\x10JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00\xff\xc0\x00\x11\x08\x00\x20\x00\x40\x03" + b"\x00" * 20
    r = await upload(client, kid, jpg, filename="x.jpg", kind="image")
    assert r.status_code == 201 and (r.json()["width"], r.json()["height"]) == (64, 32) and r.json()["kind"] == "image"
    assert (await upload(client, kid, b"\x00" * (5 * 1024 * 1024 + 1))).status_code == 422

    # 颜色写错 422；编号重复 409
    assert (await client.post(BASE, headers=ADMIN, json={"name": "x", "colors": [{"hex": "blue"}]})).status_code == 422
    assert (await client.post(BASE, headers=ADMIN, json={"id": kid, "name": "x"})).status_code == 409


async def test_delete_removes_files(client):
    from pathlib import Path

    from app.config import get_settings

    kit = await create(client, id="acme")
    asset = (await upload(client, "acme", png())).json()
    folder = Path(get_settings().data_dir) / "brand" / "acme"
    assert len(list(folder.iterdir())) == 1
    assert (await client.delete(f"{BASE}/acme/assets/{asset['id']}", headers=ADMIN)).status_code == 204
    assert list(folder.iterdir()) == []
    assert (await client.get(BASE, headers=ADMIN)).json()[0]["assets"] == []
    await upload(client, "acme", png())
    assert (await client.delete(f"{BASE}/acme", headers=ADMIN)).status_code == 204
    assert not folder.exists()
    assert (await client.get(f"{BASE}/{kit['id']}/assets/nope", headers=ADMIN)).status_code == 404
