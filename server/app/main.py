import asyncio
import io
import logging
import os
import sys
from contextlib import asynccontextmanager, suppress
from pathlib import Path
from typing import NamedTuple

import httpx
from dotenv.parser import parse_stream
from fastapi import FastAPI, Request
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse
from fastapi.responses import RedirectResponse
from fastapi.staticfiles import StaticFiles
from sqlalchemy.engine import make_url

from . import __version__, db
from .config import Settings, get_settings
from .routers import admin, agents, channels, chats, client, commands, departments, evals, events, grants, hooks, observability, plugins, tool_rules, console, experts, feedback, gateway, instructions, landing, mcp, mcp_runtime, mobile, mobile_meetings, mobile_releases, releases, speech, subtasks, teams, notices, dlp, unattended, shares, runtimes, images, skill_suites, home_scenes, brand_kits, data_sources, run_outcomes, user_connectors, runner, roaming, subagents
from .services import audit_chain, eval_service, skill_market, channel_hub, housekeeping, mobile_meeting, telemetry, unattended_service, usage_store

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")


class BadEnvLine(NamedTuple):
    number: int
    hint: str


def unparsable_env_lines(env_file: Path) -> list[BadEnvLine]:
    """
    .env 里读不懂的行。

    python-dotenv 碰到这种行只会 warning 一句行号就跳过，那一项于是悄悄退回默认值——
    改过的密钥其实没生效，而日志里看不出来。这种「以为改了其实没改」的状态比没改更危险，
    所以这里按 ERROR 单独列出来，并带上那一行长什么样（不带值，值可能是密钥）。
    """
    if not env_file.exists():
        return []
    try:
        text = env_file.read_text(encoding="utf-8-sig")
    except OSError:
        return []

    bad = []
    lines = text.splitlines()
    for binding in parse_stream(io.StringIO(text)):
        number = binding.original.line
        raw = (lines[number - 1] if 0 < number <= len(lines) else "").strip()
        if binding.error:
            why = "这一行读不懂"
        elif binding.value is None and raw and not raw.startswith("#"):
            # 没有等号的行 dotenv 不报错，当成一个空设置吃掉——多半是忘了写 # 的注释
            why = "这一行没有等号，被当成空设置"
        else:
            continue
        # 只回显等号前面那段。等号后面可能就是密钥，不往日志里写
        head = raw.split("=", 1)[0].strip()
        bad.append(BadEnvLine(number, f"{why}：{head[:40] or raw[:40]}"))
    return bad


def worker_count(argv: list[str], env: dict) -> int:
    """从启动参数 / 环境变量看这个服务开了几个 worker（审计 P1-04）。看不出来就当 1。

    uvicorn 的 worker 是 spawn 出来的子进程，子进程里的 sys.argv 和父进程一样，所以每个 worker 自己都看得到 --workers。
    gunicorn 用 -w / --workers；两者都认 WEB_CONCURRENCY。
    """
    count = 1
    for i, arg in enumerate(argv):
        value = None
        if arg in ("--workers", "-w") and i + 1 < len(argv):
            value = argv[i + 1]
        elif arg.startswith("--workers="):
            value = arg.split("=", 1)[1]
        if value is not None and value.isdigit():
            count = max(count, int(value))
    concurrency = str(env.get("WEB_CONCURRENCY") or "")
    if concurrency.isdigit():
        count = max(count, int(concurrency))
    return count


#: 只在单个进程里的状态（docs/architecture.md「部署：只能单 worker」）
SINGLE_PROCESS_STATE = "配置推送、登录失败计数、钉钉 / 企业微信通道、手机中枢、执行池调度"


@asynccontextmanager
async def lifespan(app: FastAPI):
    settings = get_settings()
    log = logging.getLogger("flyknit")
    env_file = Path(__file__).resolve().parents[1] / ".env"
    log.info(".env 路径：%s（%s）", env_file, "已找到" if env_file.exists() else "不存在，使用默认配置")
    log.info("管理员令牌：%s****（共 %d 个字符）", settings.admin_token[:3], len(settings.admin_token))
    if (workers := worker_count(sys.argv, dict(os.environ))) > 1:
        # 这些状态都在进程内存里：配置推送只通知到同一个 worker、登录失败上限变成 N 倍、手机 / 通道连接要落在同一个进程
        log.error("检测到 %d 个 worker：服务端只能单 worker 运行（%s 都在进程内存里），请去掉 --workers / WEB_CONCURRENCY",
                  workers, SINGLE_PROCESS_STATE)
    for line in unparsable_env_lines(env_file):
        log.error(".env 第 %d 行没有生效，这一项用的是默认值 —— %s", line.number, line.hint)
    # 只点名真正还是默认值的那几项。原来不管哪个没改都念一遍「ADMIN_TOKEN / SECRET_KEY」，
    # 改了一个的人会以为自己没改成功，反过来也会以为改全了
    if settings.admin_token == Settings.model_fields["admin_token"].default:
        # 默认值人人知道，拿它当万能钥匙等于没锁门：直接停用，具名账号照常登录
        log.error("仍在使用默认的 FLYKNIT_ADMIN_TOKEN，共享管理员令牌已停用；请在 .env 中修改后重启")
    for name in ("secret_key", "enrollment_key"):
        if getattr(settings, name) == Settings.model_fields[name].default:
            log.warning("仍在使用默认的 FLYKNIT_%s，请在 .env 中修改%s", name.upper(),
                        "（拿到它就能冒充任意机器注册）" if name == "enrollment_key" else "")
    # 换到 PostgreSQL 后一眼看出连的是哪个库（密码不写进日志）
    schema = settings.postgres_schema if settings.database_url.startswith("postgresql") else ""
    log.info("数据库：%s%s", make_url(settings.database_url).render_as_string(hide_password=True),
             f"（schema {schema}）" if schema else "")
    db.init_engine(settings.database_url, schema)
    await db.create_all()
    try:
        # 按模型的用量统计是后加的：第一次启动时用聊天记录补出历史，只做一次
        async with db.get_sessionmaker()() as s:
            if n := await usage_store.backfill_model_usage(s):
                log.info("已用 %d 条聊天记录补出按模型的用量统计", n)
    except Exception:  # noqa: BLE001  补历史数据失败不能挡住启动
        log.warning("补按模型的用量统计失败", exc_info=True)
    try:
        # 内置技能（app/builtin_skills/）：导入公司技能库，IT 改过、删过的不动
        if settings.builtin_skills:
            async with db.get_sessionmaker()() as s:
                await skill_market.seed_builtin(s)
    except Exception:  # noqa: BLE001  导入失败不能挡住启动
        log.warning("导入内置技能失败", exc_info=True)
    app.state.http = httpx.AsyncClient(timeout=httpx.Timeout(settings.upstream_timeout, connect=10))

    # 清理过期记录和备份数据库。做成后台任务而不是写进文档让人记得跑——
    # 留存期靠人记得清理等于没有留存期，备份靠人记得做等于没有备份。
    chore = None
    if settings.housekeeping:
        chore = asyncio.create_task(
            housekeeping.run_forever(
                db.get_sessionmaker(),
                settings.database_url,
                Path(settings.data_dir) / "backups",
            )
        )

    # 钉钉通道：按后台配置连上钉钉 Stream，没开就只做定时清理
    channels = asyncio.create_task(channel_hub.hub.supervise(db.get_sessionmaker(), app.state.http))
    # 无人值守任务：按时间表派到常开的执行机（总开关默认关，关着时只顺延不派发）
    unattended = asyncio.create_task(unattended_service.run_forever(db.get_sessionmaker()))
    # 回归评测：设了时间表的题集到点自动跑（没设时间表的题集不动，docs/evals.md）
    evals_timer = asyncio.create_task(eval_service.run_forever(db.get_sessionmaker()))
    # OpenTelemetry 导出（总开关默认关）：每 5 秒把队列里的追踪批量发给采集器
    otel = asyncio.create_task(telemetry.run_forever(db.get_sessionmaker()))
    # 审计日志防篡改：把写入几秒后的审计记录按顺序接到哈希链上（docs/audit-chain.md）
    chain = asyncio.create_task(audit_chain.run_forever(db.get_sessionmaker())) if settings.audit_chain_sealer else None
    # 手机录音纪要：转写队列（一次一场），没开录音纪要时队列是空的
    meetings = asyncio.create_task(mobile_meeting.run_forever(db.get_sessionmaker(), app.state.http, mobile_meetings.notify))

    yield

    for task in (channels, unattended, evals_timer, otel, meetings, *([chain] if chain else [])):
        task.cancel()
        with suppress(asyncio.CancelledError):
            await task
    if chore is not None:
        chore.cancel()
        with suppress(asyncio.CancelledError):
            await chore
    await app.state.http.aclose()
    await db.dispose()


app = FastAPI(title="Flyknit Server", version=__version__, lifespan=lifespan)
app.add_middleware(
    CORSMiddleware,
    allow_origins=get_settings().cors_origins,
    allow_methods=["*"],
    allow_headers=["*"],
)
app.include_router(gateway.router)
app.include_router(client.router)
app.include_router(admin.router)
app.include_router(speech.router)
app.include_router(chats.router)
app.include_router(console.router)
app.include_router(agents.router)
app.include_router(instructions.router)
app.include_router(releases.router)
app.include_router(landing.router)
app.include_router(mcp_runtime.router)
app.include_router(mcp.admin_router)
app.include_router(mcp.client_router)
app.include_router(user_connectors.client_router)
app.include_router(user_connectors.admin_router)
app.include_router(roaming.client_router)
app.include_router(roaming.admin_router)
app.include_router(data_sources.admin_router)
app.include_router(data_sources.mcp_router)
app.include_router(run_outcomes.client_router)
app.include_router(run_outcomes.admin_router)
app.include_router(subagents.client_router)
app.include_router(subagents.admin_router)
app.include_router(plugins.admin_router)
app.include_router(grants.client_router)
app.include_router(events.public_router)
app.include_router(events.admin_router)
app.include_router(unattended.router)
app.include_router(grants.admin_router)
app.include_router(plugins.client_router)
app.include_router(experts.admin_router)
app.include_router(experts.client_router)
app.include_router(teams.admin_router)
app.include_router(teams.client_router)
app.include_router(notices.admin_router)
app.include_router(notices.client_router)
app.include_router(notices.media_router)
app.include_router(home_scenes.admin_router)
app.include_router(home_scenes.client_router)
app.include_router(brand_kits.admin_router)
app.include_router(brand_kits.client_router)
app.include_router(dlp.router)
app.include_router(dlp.client_router)
app.include_router(runtimes.router)
app.include_router(runtimes.client_router)
app.include_router(images.router)
app.include_router(skill_suites.router)
app.include_router(skill_suites.client_router)
app.include_router(subtasks.client_router)
app.include_router(subtasks.admin_router)
app.include_router(feedback.client_router)
app.include_router(feedback.admin_router)
app.include_router(channels.client_router)
app.include_router(channels.admin_router)
app.include_router(mobile.router)
app.include_router(mobile.client_router)
app.include_router(mobile.admin_router)
app.include_router(mobile_meetings.router)
app.include_router(mobile_meetings.client_router)
app.include_router(mobile_releases.router)
app.include_router(commands.admin_router)
app.include_router(tool_rules.admin_router)
app.include_router(hooks.admin_router)
app.include_router(hooks.client_router)
app.include_router(evals.router)
app.include_router(observability.router)
app.include_router(departments.router)
app.include_router(commands.client_router)
app.include_router(shares.router)
app.include_router(runner.router)
app.include_router(runner.admin_router)
app.include_router(shares.landing_router)
app.include_router(shares.mobile_router)


@app.exception_handler(Exception)
async def _unhandled(request: Request, exc: Exception) -> JSONResponse:
    """没预料到的异常：堆栈进日志，给调用方一句看得懂的中文，而不是光秃秃的 Internal Server Error。
    HTTPException 和参数校验错误有各自的处理器，不会走到这里。"""
    from .db import is_connection_lost

    if is_connection_lost(exc):
        # 数据库连接中途断了：多半是网络掐断了空闲连接，下一次请求就会换新连接。回 503，员工端会自动重试，
        # 不让员工看到「服务器内部错误」、任务也不会因此中断
        logging.getLogger("flyknit").warning("数据库连接中断 %s %s：%s", request.method, request.url.path, exc)
        message = "数据库连接暂时中断，请稍后重试"
        return JSONResponse(
            {"detail": message, "error": {"message": message, "type": "service_unavailable"}},
            status_code=503,
            headers={"Retry-After": "1"},
        )
    logging.getLogger("flyknit").error("未处理的异常 %s %s", request.method, request.url.path, exc_info=exc)
    return JSONResponse({"detail": "服务器内部错误，请联系 IT 管理员查看日志"}, status_code=500)


@app.get("/healthz", tags=["system"])
async def healthz():
    return {"status": "ok", "version": __version__}


# 管理后台网页（admin/ 目录 npm run build 的产物）。没构建过就不挂，接口照常可用
_admin_dist = Path(__file__).resolve().parent / "static" / "admin"
if _admin_dist.is_dir():
    app.mount("/admin", StaticFiles(directory=_admin_dist, html=True), name="admin")

# 帮助中心（site/ 目录 npm run build 的产物，VitePress）。/docs 是 FastAPI 的接口文档，所以放在 /help
_help_dist = Path(__file__).resolve().parent / "static" / "help"
if _help_dist.is_dir():
    @app.get("/help", include_in_schema=False)
    async def help_without_slash():
        # 手敲的 /help 没有结尾斜杠，挂载点不认，转到 /help/
        return RedirectResponse("/help/")

    app.mount("/help", StaticFiles(directory=_help_dist, html=True), name="help")

# 产品页（落地页）：直接打开 http://服务器:8000/ 就是。静态文件，改完刷新就生效。
# 挂在最后：前面的接口、/admin、/healthz 都优先匹配
_landing = Path(__file__).resolve().parent / "static" / "landing"
if _landing.is_dir():
    app.mount("/", StaticFiles(directory=_landing, html=True), name="landing")
