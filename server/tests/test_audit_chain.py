"""
审计日志防篡改哈希链（docs/audit-chain.md）：
封存按 id 顺序、刚写入的等几秒再封；改内容、删一条、插一条都能核出来；
例行清理后剩下的接得上锚点；换了密钥说清是「密钥变了」；几个进程同时封结果一致；后台能核对、设备不能。
"""

from datetime import datetime, timedelta, timezone

import pytest
import sqlalchemy as sa

from app.config import get_settings
from app.db import get_sessionmaker
from app.models import AuditLog
from app.services import audit_chain, housekeeping

def _later() -> datetime:
    """「过了一会儿」：每次现算（写成模块常量的话，整套测试跑几分钟后它已经是过去了）。"""
    return datetime.now(timezone.utc) + timedelta(minutes=1)


async def _add(n: int, start: int = 0, created: datetime | None = None) -> None:
    async with get_sessionmaker()() as s:
        for i in range(start, start + n):
            row = AuditLog(machine_name="PC-QC-017", user_name="nguyen.van.a", conversation_id="c1", tool_name="run_shell",
                           arguments=f'{{"command": "dir {i}"}}', scene="agent", risk="confirm", decision="approved", status="ok",
                           summary=f"第 {i} 步")
            if created:
                row.created_at = created
            s.add(row)
        await s.commit()


async def _verify() -> dict:
    async with get_sessionmaker()() as s:
        return await audit_chain.verify(s)


async def _seal(now: datetime | None = None) -> int:
    async with get_sessionmaker()() as s:
        return await audit_chain.seal(s, now or _later())


async def test_seal_in_order_and_verify_clean(client):
    await _add(5)
    # 刚写入的不封（等别的进程同一时刻的写入都提交了）
    assert await _seal(datetime.now(timezone.utc)) == 0
    assert (await _verify())["pending"] == 5
    assert await _seal() == 5
    assert await _seal() == 0  # 封过的不再封
    r = await _verify()
    assert r["ok"] and r["checked"] == 5 and r["pending"] == 0 and r["problem"] is None
    async with get_sessionmaker()() as s:
        rows = (await s.scalars(sa.select(AuditLog).order_by(AuditLog.id))).all()
    assert rows[0].prev_hash == ""
    assert all(b.prev_hash == a.row_hash for a, b in zip(rows, rows[1:]))
    # 后面再写的接着封，接在最后一条后面
    await _add(2, 5)
    assert await _seal() == 2
    assert (await _verify())["checked"] == 7


@pytest.mark.parametrize("field,value", [("decision", "auto"), ("arguments", '{"command": "del /s /q D:\\\\"}'), ("user_name", "someone"),
                                         ("created_at", datetime(2026, 1, 1, tzinfo=timezone.utc))])
async def test_changing_any_field_is_detected(client, field, value):
    await _add(4)
    await _seal()
    async with get_sessionmaker()() as s:
        row = await s.get(AuditLog, 2)
        setattr(row, field, value)
        await s.commit()
    r = await _verify()
    assert not r["ok"]
    assert r["problem"]["id"] == 2 and r["problem"]["kind"] == "changed"
    assert "被改过" in r["problem"]["message"]


async def test_deleting_or_inserting_a_row_is_detected(client):
    await _add(4)
    await _seal()
    async with get_sessionmaker()() as s:
        await s.execute(sa.delete(AuditLog).where(AuditLog.id == 2))
        await s.commit()
    r = await _verify()
    assert not r["ok"] and r["problem"] == {"id": 3, "kind": "missing", "message": r["problem"]["message"]}
    assert "删掉或插入" in r["problem"]["message"]


async def test_rewriting_hashes_without_the_server_key_does_not_help(client):
    """只拿到数据库的人：改了内容、自己用普通 SHA-256 把哈希重算一遍，照样核不过（密钥不在库里）。"""
    import hashlib

    await _add(3)
    await _seal()
    async with get_sessionmaker()() as s:
        row = await s.get(AuditLog, 2)
        row.decision = "auto"
        row.row_hash = hashlib.sha256((row.prev_hash + row.decision).encode()).hexdigest()
        await s.commit()
    r = await _verify()
    assert not r["ok"] and r["problem"]["id"] == 2


async def test_row_slipped_into_the_middle_unsealed_is_detected(client):
    await _add(3)
    await _seal()
    async with get_sessionmaker()() as s:
        # 事后硬插一条比链尾 id 小的记录
        await s.execute(sa.delete(AuditLog).where(AuditLog.id == 2))
        await s.commit()
        s.add(AuditLog(id=2, tool_name="run_shell", risk="confirm", decision="approved"))
        await s.commit()
    r = await _verify()
    assert not r["ok"] and r["problem"]["id"] == 2


async def test_purge_keeps_the_chain_verifiable(client):
    old = datetime.now(timezone.utc) - timedelta(days=400)
    await _add(3, created=old)
    await _add(3, 3)
    await _seal()
    async with get_sessionmaker()() as s:
        removed = await housekeeping.purge(s, {"audit_days": 180})
    assert removed["audit"] == 3
    r = await _verify()
    assert r["ok"] and r["checked"] == 3 and r["pruned_through"] == 3
    # 清理之后再写、再封，接得上
    await _add(1, 6)
    await _seal()
    assert (await _verify())["checked"] == 4


async def test_concurrent_sealers_agree(client):
    """几个服务端进程同时封：结果只由数据决定，算出来的一样，不会把链分叉。"""
    import asyncio

    await _add(20)
    await asyncio.gather(_seal(), _seal(), _seal())
    r = await _verify()
    assert r["ok"] and r["checked"] == 20


async def test_changed_secret_key_is_reported_as_such(client, monkeypatch):
    await _add(2)
    await _seal()
    monkeypatch.setattr(get_settings(), "secret_key", "a-new-secret-key-0123456789")
    r = await _verify()
    assert not r["ok"] and r["key_changed"] and r["problem"]["kind"] == "key_changed"
    assert "secret_key" in r["problem"]["message"]
    # 换了密钥不再往旧链上封
    await _add(1, 2)
    assert await _seal() == 0


async def test_admin_can_verify_devices_cannot(client, admin_headers, device_headers):
    await _add(2, created=datetime.now(timezone.utc) - timedelta(minutes=1))
    r = await client.get("/api/v1/admin/audit/verify", headers=admin_headers)
    assert r.status_code == 200
    body = r.json()
    assert body["ok"] and body["checked"] == 2  # 核对前先把到点的封上
    assert "default_key" in body
    assert (await client.get("/api/v1/admin/audit/verify", headers=device_headers)).status_code in (401, 403)


async def test_device_uploaded_audit_gets_sealed(client, device_headers):
    r = await client.post("/api/v1/audit", headers=device_headers, json={"items": [
        {"conversation_id": "c1", "tool_name": "write_file", "arguments": "{}", "risk": "confirm", "decision": "approved", "status": "ok"}]})
    assert r.status_code in (200, 201, 204), r.text
    assert await _seal() == 1
    assert (await _verify())["checked"] == 1


async def test_restart_after_intentional_key_change(client, admin_headers, monkeypatch):
    await _add(2, created=datetime.now(timezone.utc) - timedelta(minutes=1))
    await _seal()
    monkeypatch.setattr(get_settings(), "secret_key", "a-new-secret-key-0123456789")
    assert (await client.get("/api/v1/admin/audit/verify", headers=admin_headers)).json()["key_changed"]
    r = await client.post("/api/v1/admin/audit/chain/restart", headers=admin_headers)
    assert r.status_code == 200 and r.json()["ok"] and r.json()["pruned_through"] == 2
    # 之后的新记录用新密钥封、能核对
    await _add(2, 2)
    await _seal()
    r = await _verify()
    assert r["ok"] and r["checked"] == 2
