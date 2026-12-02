"""
生图（docs/image-generation.md）：百炼同步（Qwen-Image）/ 异步（万相 text2image 任务轮询）/ OpenAI 兼容三种协议；
服务端把图下载下来再交给员工端；开关默认关、没配模型、每天张数上限、内容审核挡下、描述脱敏、审计。
"""

import base64
import json

import httpx
import pytest
import respx
import sqlalchemy as sa

from tests.conftest import ADMIN

DS = "https://dashscope.aliyuncs.com"
PNG = b"\x89PNG\r\n\x1a\n" + b"0" * 64
JPG = b"\xff\xd8\xff" + b"1" * 64


@pytest.fixture(autouse=True)
def fast_poll(monkeypatch):
    from app.services import image_gen

    async def no_wait(_):
        return None

    monkeypatch.setattr(image_gen, "_wait", no_wait)


async def _setup(client, model="qwen-image-plus", base=f"{DS}/compatible-mode/v1", extra=None, on=True, limit=None):
    p = (await client.post("/api/v1/admin/providers", headers=ADMIN, json={"name": "百炼", "base_url": base, "api_key": "sk-ds-123456"})).json()
    body = {"provider_id": p["id"], "name": "生图", "model": model}
    if extra:
        body["extra_body"] = extra
    m = (await client.post("/api/v1/admin/models", headers=ADMIN, json=body)).json()
    assert (await client.put("/api/v1/admin/routes/image", headers=ADMIN, json={"model_id": m["id"]})).status_code == 200
    values = {"image_generation": on}
    if limit:
        values["image_daily_limit"] = limit
    assert (await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": values, "locks": {}})).status_code == 200


async def _gen(client, headers, **kw):
    return await client.post("/api/v1/images/generate", headers=headers, json={"prompt": "一双白色飞织跑鞋，产品图，白底", **kw})


@respx.mock
async def test_qwen_image_sync_protocol(client, device_headers):
    await _setup(client)
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"choices": [{"finish_reason": "stop", "message": {"role": "assistant", "content": [{"image": "https://oss.example/a.png"}]}}]},
        "request_id": "r1"}))
    respx.get("https://oss.example/a.png").mock(return_value=httpx.Response(200, content=PNG, headers={"content-type": "image/png"}))

    r = await _gen(client, device_headers, shape="landscape", negative_prompt="模糊")
    assert r.status_code == 200, r.text
    body = r.json()
    assert base64.b64decode(body["images"][0]["data"]) == PNG and body["images"][0]["mime"] == "image/png"
    sent = json.loads(route.calls[0].request.content)
    assert sent["model"] == "qwen-image-plus"
    assert sent["input"]["messages"][0]["content"] == [{"text": "一双白色飞织跑鞋，产品图，白底"}]
    assert sent["parameters"]["size"] == "1664*928" and sent["parameters"]["n"] == 1
    assert sent["parameters"]["negative_prompt"] == "模糊"
    assert route.calls[0].request.headers["authorization"] == "Bearer sk-ds-123456"


@respx.mock
async def test_wanx_async_task_protocol(client, device_headers):
    await _setup(client, model="wan2.2-t2i-flash", extra={"image_parameters": {"prompt_extend": False, "watermark": False}})
    create = respx.post(f"{DS}/api/v1/services/aigc/text2image/image-synthesis").mock(return_value=httpx.Response(200, json={
        "output": {"task_status": "PENDING", "task_id": "t-1"}, "request_id": "r1"}))
    poll = respx.get(f"{DS}/api/v1/tasks/t-1").mock(side_effect=[
        httpx.Response(200, json={"output": {"task_id": "t-1", "task_status": "RUNNING"}}),
        httpx.Response(200, json={"output": {"task_id": "t-1", "task_status": "SUCCEEDED", "results": [
            {"url": "https://oss.example/1.jpg"}, {"code": "DataInspectionFailed", "message": "blocked"}]}}),
    ])
    respx.get("https://oss.example/1.jpg").mock(return_value=httpx.Response(200, content=JPG, headers={"content-type": "image/jpeg"}))

    r = await _gen(client, device_headers, n=2)
    assert r.status_code == 200, r.text
    body = r.json()
    assert len(body["images"]) == 1 and body["images"][0]["mime"] == "image/jpeg"
    assert "1 张没有通过" in body["note"]
    req = create.calls[0].request
    assert req.headers["x-dashscope-async"] == "enable"
    sent = json.loads(req.content)
    assert sent["input"]["prompt"].startswith("一双白色飞织跑鞋")
    assert sent["parameters"] == {"size": "1024*1024", "n": 2, "prompt_extend": False, "watermark": False}
    assert poll.call_count == 2
    # 只记生成出来的张数
    status = (await client.get("/api/v1/images/status", headers=device_headers)).json()
    assert status["used_today"] == 1 and status["enabled"]


@respx.mock
async def test_openai_compatible_protocol(client, device_headers):
    await _setup(client, model="gpt-image-1", base="https://img.internal/v1")
    route = respx.post("https://img.internal/v1/images/generations").mock(return_value=httpx.Response(200, json={
        "data": [{"b64_json": base64.b64encode(PNG).decode()}]}))
    r = await _gen(client, device_headers, shape="portrait")
    assert r.status_code == 200
    assert json.loads(route.calls[0].request.content)["size"] == "1024x1536"


@respx.mock
async def test_moderation_failure_is_explained_and_not_counted(client, device_headers):
    await _setup(client)
    respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(400, json={
        "code": "DataInspectionFailed", "message": "Input data may contain inappropriate content.", "request_id": "r"}))
    r = await _gen(client, device_headers)
    assert r.status_code == 502
    assert r.json()["error"]["type"] == "content_blocked"
    assert "内容安全检查" in r.json()["error"]["message"]
    assert (await client.get("/api/v1/images/status", headers=device_headers)).json()["used_today"] == 0


@respx.mock
async def test_async_task_failed(client, device_headers):
    await _setup(client, model="wanx2.1-t2i-turbo")
    respx.post(f"{DS}/api/v1/services/aigc/text2image/image-synthesis").mock(return_value=httpx.Response(200, json={
        "output": {"task_status": "PENDING", "task_id": "t-2"}}))
    respx.get(f"{DS}/api/v1/tasks/t-2").mock(return_value=httpx.Response(200, json={
        "output": {"task_id": "t-2", "task_status": "FAILED", "code": "InternalError", "message": "boom"}}))
    r = await _gen(client, device_headers)
    assert r.status_code == 502 and "InternalError" in r.json()["error"]["message"]


async def test_off_by_default_and_not_configured(client, device_headers):
    r = await _gen(client, device_headers)
    assert r.status_code == 403 and r.json()["error"]["type"] == "image_disabled"
    assert (await client.get("/api/v1/images/status", headers=device_headers)).json()["enabled"] is False
    await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"image_generation": True}, "locks": {}})
    r = await _gen(client, device_headers)
    assert r.status_code == 503 and r.json()["error"]["type"] == "image_not_configured"
    assert (await client.post("/api/v1/images/generate", json={"prompt": "x"})).status_code in (401, 403)


@respx.mock
async def test_daily_limit(client, device_headers):
    await _setup(client, limit=2)
    respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"choices": [{"message": {"content": [{"image": "https://oss.example/a.png"}, {"image": "https://oss.example/a.png"}]}}]}}))
    respx.get("https://oss.example/a.png").mock(return_value=httpx.Response(200, content=PNG))
    assert (await _gen(client, device_headers, n=2)).status_code == 200
    r = await _gen(client, device_headers)
    assert r.status_code == 429 and "还剩 0 张" in r.json()["error"]["message"]


@respx.mock
async def test_prompt_is_masked_and_audited(client, device_headers):
    await _setup(client)
    await client.put("/api/v1/admin/security", headers=ADMIN, json={"values": {"image_generation": True, "dlp_enabled": True}, "locks": {}})
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"choices": [{"message": {"content": [{"image": "https://oss.example/a.png"}]}}]}}))
    respx.get("https://oss.example/a.png").mock(return_value=httpx.Response(200, content=PNG))
    r = await client.post("/api/v1/images/generate", headers=device_headers,
                          json={"prompt": "做一张工牌，电话 13812345678", "conversation_id": "c9"})
    assert r.status_code == 200
    sent = json.loads(route.calls[0].request.content)["input"]["messages"][0]["content"][0]["text"]
    assert "13812345678" not in sent and "[手机号_1]" in sent

    from app.db import get_sessionmaker
    from app.models import AuditLog

    async with get_sessionmaker()() as s:
        row = await s.scalar(sa.select(AuditLog).where(AuditLog.tool_name == "image.generate"))
    assert row.conversation_id == "c9" and row.status == "ok" and "生成 1 张" in row.summary
    assert "13812345678" in row.arguments  # 审计留原话（看审计参数要聊天查看权限）


def test_protocol_detection():
    from app.services.image_gen import ImageTarget

    t = lambda m, b=f"{DS}/compatible-mode/v1", api="auto": ImageTarget(model=m, base_url=b, api_key="k", api=api)  # noqa: E731
    assert t("qwen-image-max").protocol() == "dashscope_sync"
    assert t("wan2.6-t2i").protocol() == "dashscope_sync"
    assert t("wan2.5-t2i-preview").protocol() == "dashscope_async"
    assert t("wanx-v1").protocol() == "dashscope_async"
    assert t("flux-1", b="https://img.internal/v1").protocol() == "openai"
    assert t("qwen-image", api="dashscope_async").protocol() == "dashscope_async"
    assert t("qwen-image").root == DS


# ---------- 改图（参考图） ----------

async def _route(client, scene, model, base=f"{DS}/compatible-mode/v1"):
    p = (await client.post("/api/v1/admin/providers", headers=ADMIN, json={"name": f"百炼-{scene}", "base_url": base, "api_key": "sk-ds-123456"})).json()
    m = (await client.post("/api/v1/admin/models", headers=ADMIN, json={"provider_id": p["id"], "name": model, "model": model})).json()
    assert (await client.put(f"/api/v1/admin/routes/{scene}", headers=ADMIN, json={"model_id": m["id"]})).status_code == 200


@respx.mock
async def test_edit_with_reference_images(client, device_headers):
    await _setup(client)  # 生图：qwen-image-plus（不能改图）
    status = (await client.get("/api/v1/images/status", headers=device_headers)).json()
    assert status["enabled"] and status["edit_enabled"] is False
    # 没配改图模型：说清楚
    r = await client.post("/api/v1/images/generate", headers=device_headers,
                          json={"prompt": "把鞋换成红色", "images": [base64.b64encode(PNG).decode()]})
    assert r.status_code == 503 and "改图" in r.json()["error"]["message"]

    await _route(client, "image_edit", "qwen-image-edit-plus")
    assert (await client.get("/api/v1/images/status", headers=device_headers)).json()["edit_model"] == "qwen-image-edit-plus"
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"choices": [{"message": {"content": [{"image": "https://oss.example/e.png"}]}}]}}))
    respx.get("https://oss.example/e.png").mock(return_value=httpx.Response(200, content=PNG))
    r = await client.post("/api/v1/images/generate", headers=device_headers, json={
        "prompt": "把鞋面换成红色，其他不变", "images": [base64.b64encode(PNG).decode(), "data:image/jpeg;base64," + base64.b64encode(JPG).decode()]})
    assert r.status_code == 200, r.text
    sent = json.loads(route.calls[0].request.content)
    assert sent["model"] == "qwen-image-edit-plus"
    content = sent["input"]["messages"][0]["content"]
    assert content[0]["image"].startswith("data:image/png;base64,") and content[1]["image"].startswith("data:image/jpeg;base64,")
    assert content[2] == {"text": "把鞋面换成红色，其他不变"}
    assert "size" not in sent["parameters"]  # 改图默认按原图尺寸

    from app.db import get_sessionmaker
    from app.models import AuditLog

    async with get_sessionmaker()() as s:
        row = (await s.scalars(sa.select(AuditLog).where(AuditLog.tool_name == "image.generate", AuditLog.status == "ok"))).all()[-1]
    assert "改图 1 张" in row.summary and "参考图 2 张" in row.summary


@respx.mock
async def test_image_model_that_can_edit_is_used_when_edit_scene_missing(client, device_headers):
    await _setup(client, model="wan2.6-image")
    assert (await client.get("/api/v1/images/status", headers=device_headers)).json()["edit_enabled"]
    route = respx.post(f"{DS}/api/v1/services/aigc/multimodal-generation/generation").mock(return_value=httpx.Response(200, json={
        "output": {"choices": [{"message": {"content": [{"image": "https://oss.example/e.png"}]}}]}}))
    respx.get("https://oss.example/e.png").mock(return_value=httpx.Response(200, content=PNG))
    r = await client.post("/api/v1/images/generate", headers=device_headers,
                          json={"prompt": "换成横图海报", "shape": "landscape", "images": [base64.b64encode(PNG).decode()]})
    assert r.status_code == 200
    assert json.loads(route.calls[0].request.content)["parameters"]["size"] == "1440*810"  # 员工要横图才传尺寸


async def test_bad_reference_images_are_refused(client, device_headers):
    await _setup(client)
    await _route(client, "image_edit", "qwen-image-edit-plus")
    for bad, msg in [(base64.b64encode(b"MZ\x90\x00 not an image").decode(), "只支持"),
                     ("!!!not-base64", "空"),
                     (base64.b64encode(b"\x89PNG\r\n\x1a\n" + b"0" * (10 * 1024 * 1024)).decode(), "太大")]:
        r = await client.post("/api/v1/images/generate", headers=device_headers, json={"prompt": "改一下", "images": [bad]})
        assert r.status_code == 400 and msg in r.json()["error"]["message"], r.text
    r = await client.post("/api/v1/images/generate", headers=device_headers, json={"prompt": "改", "images": ["a", "b", "c", "d"]})
    assert r.status_code == 422  # 最多 3 张


async def test_openai_protocol_cannot_edit(client, device_headers):
    await _setup(client)
    await _route(client, "image_edit", "gpt-image-1", base="https://img.internal/v1")
    r = await client.post("/api/v1/images/generate", headers=device_headers,
                          json={"prompt": "改一下", "images": [base64.b64encode(PNG).decode()]})
    assert r.status_code == 503 and "不支持参考图" in r.json()["error"]["message"]
