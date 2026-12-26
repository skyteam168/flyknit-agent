"""网关拆出来的几道关（services/gateway_pipeline.py，审计 P1-01）：直接调函数，不经过 HTTP。

经过 HTTP 的完整行为在 test_gateway / test_usage / test_subtasks / test_auto_review 等里，拆分前后都要通过。
"""

import pytest
from sqlalchemy import select

from app import db
from app.models import Device
from app.services import gateway_pipeline
from tests.conftest import setup_models


async def _device():
    async with db.get_sessionmaker()() as s:
        return (await s.scalars(select(Device))).first()


async def _admit(body, runner_task=None):
    device = await _device()
    async with db.get_sessionmaker()() as s:
        return await gateway_pipeline.admit(s, device, body, runner_task)


async def test_a_normal_request_gets_its_scene_and_route(client, device_headers):
    await setup_models(client)
    body = {"model": "agent", "messages": [{"role": "user", "content": "你好"}], "flyknit_source": "schedule",
            "flyknit_purpose": "compact"}
    a = await _admit(body)
    assert a.scene == "agent"
    assert a.usage_scene == "schedule"           # 统计按发起方记，选模型照旧按场景
    assert a.purpose == "compact"
    assert [t.display_name for t in a.targets] == ["Qwen3.5-397B", "Qwen-Plus"]
    assert a.subtask_id == "" and a.subtask_prompt_chars == 0
    assert a.request_chars > 0


async def test_runner_tasks_only_get_work_scenes(client, device_headers):
    await setup_models(client)
    with pytest.raises(gateway_pipeline.Rejected) as e:
        await _admit({"model": "chat", "messages": []}, runner_task=object())
    assert (e.value.status, e.value.kind) == (403, "runner_scene_denied")

    a = await _admit({"model": "agent", "messages": [], "flyknit_subtask_id": "x"}, runner_task=object())
    assert a.usage_scene == "runner" and a.subtask_id == ""   # 执行池里不能当专家子任务


async def test_the_ai_reviewer_needs_the_switch(client, device_headers):
    await setup_models(client)
    with pytest.raises(gateway_pipeline.Rejected) as e:
        await _admit({"model": "guard", "messages": []})
    assert (e.value.status, e.value.kind) == (403, "auto_review_disabled")


async def test_an_unrouted_scene_is_503(client, device_headers):
    with pytest.raises(gateway_pipeline.Rejected) as e:
        await _admit({"model": "agent", "messages": []})
    assert e.value.status == 503
