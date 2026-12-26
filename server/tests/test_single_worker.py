"""审计 P1-04：服务端只能单 worker（配置推送、通道、手机中枢都在进程内存里；登录失败计数已进数据库），多开要在启动时报出来。"""

import logging

from app.main import app, worker_count


def test_worker_count_reads_uvicorn_gunicorn_and_env():
    assert worker_count(["uvicorn", "app.main:app", "--port", "8000"], {}) == 1
    assert worker_count(["uvicorn", "app.main:app", "--workers", "4"], {}) == 4
    assert worker_count(["uvicorn", "app.main:app", "--workers=3"], {}) == 3
    assert worker_count(["gunicorn", "-w", "2", "app.main:app"], {}) == 2
    assert worker_count(["uvicorn", "app.main:app"], {"WEB_CONCURRENCY": "5"}) == 5
    assert worker_count(["uvicorn", "--workers", "abc"], {"WEB_CONCURRENCY": ""}) == 1   # 看不懂就当 1


async def test_starting_with_several_workers_logs_an_error(monkeypatch, caplog, tmp_path):
    from app.config import get_settings

    get_settings().database_url = f"sqlite+aiosqlite:///{tmp_path / 'w.db'}"
    get_settings().data_dir = str(tmp_path / "data")
    monkeypatch.setenv("WEB_CONCURRENCY", "2")
    with caplog.at_level(logging.ERROR, logger="flyknit"):
        async with app.router.lifespan_context(app):
            pass
    assert any("检测到 2 个 worker" in r.getMessage() for r in caplog.records)


async def test_a_single_worker_does_not_complain(monkeypatch, caplog, tmp_path):
    from app.config import get_settings

    get_settings().database_url = f"sqlite+aiosqlite:///{tmp_path / 'w1.db'}"
    get_settings().data_dir = str(tmp_path / "data")
    monkeypatch.delenv("WEB_CONCURRENCY", raising=False)
    with caplog.at_level(logging.ERROR, logger="flyknit"):
        async with app.router.lifespan_context(app):
            pass
    assert not any("worker" in r.getMessage() for r in caplog.records)
