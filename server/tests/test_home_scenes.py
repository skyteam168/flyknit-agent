"""首页场景卡片（docs/home-scenes.md）。

服务端执行的几条：
- 总开关默认关：员工端拿到 enabled=false、没有卡片（员工端照旧显示原来的「试试这些」）；
- 范围（部门 ∪ 电脑）在服务端过滤，范围外、停用的卡片拿不到，报「用了」也 404；
- 「本部门 N 人在用」只数同部门、最近 30 天、按电脑去重；
- 导入内置模板可重复点、不会重复导入；
- 文字按长度裁、多余语言丢掉。
"""

import pytest

from conftest import ADMIN
from test_departments import assign, department, register

from app.services import home_scene_service as svc
from app.services.home_scene_templates import TEMPLATES

pytestmark = pytest.mark.asyncio

BASE = "/api/v1/admin/home-scenes"


def scene(title="周报", **extra) -> dict:
    return {"category": "office", "kind": "prompt", "title": title, "prompt": f"帮我写{title}", **extra}


async def create(client, **extra) -> dict:
    r = await client.post(BASE, headers=ADMIN, json=scene(**extra))
    assert r.status_code == 201, r.text
    return r.json()


async def switch(client, on: bool):
    r = await client.put(f"{BASE}/settings", headers=ADMIN, json={"enabled": on})
    assert r.status_code == 200, r.text


async def visible(client, headers) -> dict:
    r = await client.get("/api/v1/client/home/scenes", headers=headers)
    assert r.status_code == 200, r.text
    return r.json()


async def test_default_off_gives_no_scenes(client, device_headers):
    await create(client)
    off = {"enabled": False, "weekly_report": False, "workflow_hints": False, "personal_assets": False}
    assert (await client.get(f"{BASE}/settings", headers=ADMIN)).json() == off
    assert await visible(client, device_headers) == {"enabled": False, "scenes": [], "weekly_report": False, "workflow_hints": False, "personal_assets": False}
    first = (await client.get(BASE, headers=ADMIN)).json()[0]
    r = await client.post(f"/api/v1/client/home/scenes/{first['id']}/use", headers=device_headers)
    assert r.status_code == 404


async def test_insight_switches_are_separate_from_cards_and_default_off(client, device_headers):
    """个人周报、流程提示（docs/personal-insights.md）：和卡片总开关分开，只改传了的那个，员工端卡片关着也拿得到。"""
    r = await client.put(f"{BASE}/settings", headers=ADMIN, json={"weekly_report": True})
    assert r.status_code == 200, r.text
    assert r.json() == {"enabled": False, "weekly_report": True, "workflow_hints": False, "personal_assets": False}
    assert await visible(client, device_headers) == {"enabled": False, "scenes": [], "weekly_report": True, "workflow_hints": False, "personal_assets": False}

    # 老后台只传 enabled：不能把另外两个冲掉
    await switch(client, True)
    body = (await client.get(f"{BASE}/settings", headers=ADMIN)).json()
    assert body == {"enabled": True, "weekly_report": True, "workflow_hints": False, "personal_assets": False}
    v = await visible(client, device_headers)
    assert v["enabled"] is True and v["weekly_report"] is True and v["workflow_hints"] is False

    r = await client.put(f"{BASE}/settings", headers=ADMIN, json={"workflow_hints": True, "weekly_report": False})
    assert r.json() == {"enabled": True, "weekly_report": False, "workflow_hints": True, "personal_assets": False}

    # 个人资产（docs/personal-assets.md）：一样独立，只改它自己，员工端跟着拿到
    r = await client.put(f"{BASE}/settings", headers=ADMIN, json={"personal_assets": True})
    assert r.json() == {"enabled": True, "weekly_report": False, "workflow_hints": True, "personal_assets": True}
    assert (await visible(client, device_headers))["personal_assets"] is True
    await switch(client, False)
    v = await visible(client, device_headers)
    assert v["enabled"] is False and v["scenes"] == [] and v["personal_assets"] is True


async def test_insight_switches_need_admin(client, device_headers):
    r = await client.put(f"{BASE}/settings", headers=device_headers, json={"weekly_report": True})
    assert r.status_code in (401, 403)


async def test_needs_auth(client, device_headers):
    assert (await client.get(BASE)).status_code == 401
    assert (await client.get(BASE, headers=device_headers)).status_code in (401, 403)
    assert (await client.get("/api/v1/client/home/scenes")).status_code == 401


async def test_scope_filtered_on_server(client):
    await department(client, "生产部")
    await department(client, "外贸部")
    prod_id, prod = await register(client, "PC-PROD")
    trade_id, trade = await register(client, "PC-TRADE")
    await assign(client, prod_id, "生产部")
    await assign(client, trade_id, "外贸部")
    await create(client, title="全公司")
    only_prod = await create(client, title="生产部才有", scope_departments=["生产部"])
    await create(client, title="指定电脑", scope_devices=[trade_id])
    await create(client, title="停用的", enabled=False)
    await switch(client, True)

    titles = lambda body: [s["title"] for s in body["scenes"]]  # noqa: E731
    p = await visible(client, prod)
    assert p["enabled"] is True and titles(p) == ["全公司", "生产部才有"]
    assert titles(await visible(client, trade)) == ["全公司", "指定电脑"]

    # 范围外的报「用了」也 404，不泄露存在
    r = await client.post(f"/api/v1/client/home/scenes/{only_prod['id']}/use", headers=trade)
    assert r.status_code == 404
    r = await client.post(f"/api/v1/client/home/scenes/{only_prod['id']}/use", headers=prod)
    assert r.status_code == 204


async def test_department_users_counts_distinct_same_department(client):
    await department(client, "生产部")
    await department(client, "外贸部")
    a_id, a = await register(client, "PC-A")
    b_id, b = await register(client, "PC-B")
    c_id, c = await register(client, "PC-C")
    _, nodept = await register(client, "PC-N")
    await assign(client, a_id, "生产部")
    await assign(client, b_id, "生产部")
    await assign(client, c_id, "外贸部")
    s = await create(client)
    await switch(client, True)
    use = f"/api/v1/client/home/scenes/{s['id']}/use"
    for h in (a, a, a, b, c, nodept):
        assert (await client.post(use, headers=h)).status_code == 204

    def users(body):
        return body["scenes"][0]["department_users"]

    assert users(await visible(client, a)) == 2  # A、B，A 点三次只算一台
    assert users(await visible(client, c)) == 1
    assert users(await visible(client, nodept)) == 0  # 没填部门的不统计
    listed = (await client.get(BASE, headers=ADMIN)).json()
    assert listed[0]["uses_30d"] == 4


async def test_old_uses_not_counted(client, monkeypatch):
    await department(client, "生产部")
    a_id, a = await register(client, "PC-A")
    await assign(client, a_id, "生产部")
    s = await create(client)
    await switch(client, True)
    from datetime import datetime, timedelta, timezone

    old = datetime.now(timezone.utc) - timedelta(days=svc.USAGE_DAYS + 3)
    monkeypatch.setattr(svc, "_now", lambda: old)
    assert (await client.post(f"/api/v1/client/home/scenes/{s['id']}/use", headers=a)).status_code == 204
    monkeypatch.undo()
    body = await visible(client, a)
    assert body["scenes"][0]["department_users"] == 0
    assert body["scenes"][0]["is_new"] is True


async def test_import_templates_is_idempotent(client, device_headers):
    r = await client.post(f"{BASE}/import", headers=ADMIN, json={"ids": ["weekly-report", "attendance"]})
    assert r.status_code == 200, r.text
    assert sorted(x["template"] for x in r.json()) == ["attendance", "weekly-report"]
    again = await client.post(f"{BASE}/import", headers=ADMIN, json={})
    assert len(again.json()) == len(TEMPLATES) - 2
    third = await client.post(f"{BASE}/import", headers=ADMIN, json={})
    assert third.json() == []
    listed = (await client.get(BASE, headers=ADMIN)).json()
    assert len(listed) == len(TEMPLATES)
    weekly = next(x for x in listed if x["template"] == "weekly-report")
    assert set(weekly["i18n"]) == {"vi", "en"} and weekly["i18n"]["en"]["title"]
    await switch(client, True)
    assert len((await visible(client, device_headers))["scenes"]) == len(TEMPLATES)


async def test_templates_are_complete():
    ids = [t["id"] for t in TEMPLATES]
    assert len(ids) == len(set(ids))
    for t in TEMPLATES:
        assert t["category"] in svc.CATEGORIES and t["kind"] in svc.KINDS
        assert t["icon"] in svc.ICONS and t["tone"] in svc.TONES
        for lang in ("zh", "vi", "en"):
            for field, limit in svc.TEXT_FIELDS.items():
                text = t[lang][field]
                assert len(text) <= limit, (t["id"], lang, field)
            assert t[lang]["title"] and t[lang]["prompt"], (t["id"], lang)


async def test_crud_validation_and_cleaning(client):
    s = await create(
        client, category="nope", kind="evil", icon="x", tone="red",
        i18n={"vi": {"title": "Báo cáo", "prompt": "Viết"}, "fr": {"title": "Rapport"}, "en": {}},
        scope_departments=[" 生产部 ", ""], scope_devices=[3, 3, 1],
    )
    assert (s["category"], s["kind"], s["icon"], s["tone"]) == ("other", "prompt", "doc", "indigo")
    assert set(s["i18n"]) == {"vi"}
    assert s["scope_departments"] == ["生产部"] and s["scope_devices"] == [1, 3]

    r = await client.post(BASE, headers=ADMIN, json=scene(title="   "))
    assert r.status_code == 422
    r = await client.post(BASE, headers=ADMIN, json=scene(title="x" * 41))
    assert r.status_code == 422

    r = await client.put(f"{BASE}/{s['id']}", headers=ADMIN, json=scene(title="改过", quick=True))
    assert r.status_code == 200 and r.json()["title"] == "改过" and r.json()["quick"] is True
    assert (await client.put(f"{BASE}/hs_missing", headers=ADMIN, json=scene())).status_code == 404
    assert (await client.delete(f"{BASE}/{s['id']}", headers=ADMIN)).status_code == 204
    assert (await client.get(BASE, headers=ADMIN)).json() == []


async def test_meta(client):
    r = await client.get(f"{BASE}/meta", headers=ADMIN)
    assert r.status_code == 200
    body = r.json()
    assert [c["value"] for c in body["categories"]] == list(svc.CATEGORIES)
    assert len(body["templates"]) == len(TEMPLATES)


async def test_expert_link_only_when_employee_can_see_the_expert(client):
    """卡片关联专家：只有这台电脑看得到的已发布专家才把 expert_id 给员工端，否则退回普通卡片（不泄露专家编号）。"""
    await department(client, "外贸部")
    trade_id, trade = await register(client, "PC-TRADE-HS")
    await assign(client, trade_id, "外贸部")
    _, other = await register(client, "PC-OTHER-HS")
    expert = {"id": "trade-x", "name": "外贸专家", "instructions": "按客户语言回复"}
    assert (await client.post("/api/v1/admin/experts", headers=ADMIN, json=expert)).status_code == 201
    r = await client.put("/api/v1/admin/scopes/expert/trade-x", headers=ADMIN, json={"departments": ["外贸部"], "devices": []})
    assert r.status_code == 200, r.text

    # 后台：不存在的专家 422
    r = await client.post(BASE, headers=ADMIN, json=scene("开发信", kind="expert", expert_id="nobody"))
    assert r.status_code == 422
    card = await create(client, title="开发信", kind="expert", expert_id="trade-x")
    assert card["expert_id"] == "trade-x"
    await switch(client, True)

    # 草稿专家：谁都拿不到关联，形态退回提示词
    for h in (trade, other):
        s = (await visible(client, h))["scenes"][0]
        assert s["expert_id"] == "" and s["kind"] == "prompt"

    assert (await client.post("/api/v1/admin/experts/trade-x/publish", headers=ADMIN, json={"note": ""})).status_code == 200
    s = (await visible(client, trade))["scenes"][0]
    assert s["expert_id"] == "trade-x" and s["kind"] == "expert"
    s = (await visible(client, other))["scenes"][0]  # 专家只给外贸部
    assert s["expert_id"] == "" and s["kind"] == "prompt"

    # 下线后马上收回
    assert (await client.post("/api/v1/admin/experts/trade-x/offline", headers=ADMIN)).status_code == 200
    assert (await visible(client, trade))["scenes"][0]["expert_id"] == ""

    # 专家删掉以后：卡片照样能改别的字段；换成不存在的专家仍然 422
    assert (await client.delete("/api/v1/admin/experts/trade-x", headers=ADMIN)).status_code == 204
    body = {**scene("开发信 2", kind="expert", expert_id="trade-x")}
    assert (await client.put(f"{BASE}/{card['id']}", headers=ADMIN, json=body)).status_code == 200
    body["expert_id"] = "nobody"
    assert (await client.put(f"{BASE}/{card['id']}", headers=ADMIN, json=body)).status_code == 422
