"""长任务回归评测：真实网关 + 真实模型 + 真实 flyknit 命令行，按产出精确判分。

    python longeval.py serve  [--port 8765]               起一个本地服务端（临时库），配好模型、登记一台评测电脑
    python longeval.py run    A|B|C --compact-at 20 [--repeat 5] [--label main]
    python longeval.py report [--label main]              按「题 × 压缩线 × 标签」汇总：成功率、虚假完成率、均值 / 中位数 / P95

不进 CI：要调真实模型，跑一遍几分钟到半小时。用法、指标口径见 README.md。
上游的 Key 只从环境变量 LONG_EVAL_API_KEY 读，不写文件、不打印。
"""
from __future__ import annotations

import argparse
import csv
import io
import json
import os
import re
import secrets
import shutil
import signal
import sqlite3
import statistics
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVER_DIR = HERE.parent
WORK = Path(os.environ.get("LONG_EVAL_WORK") or HERE / ".work")
STATE = WORK / "state.json"
DATA = WORK / "data"
RUNS = WORK / "runs"
HOME = WORK / "home"  # 评测电脑的 FLYKNIT_HOME（设置、令牌都在这里，和真实员工端隔开）


# ---------------------------------------------------------------- serve

def serve(args) -> None:
    WORK.mkdir(parents=True, exist_ok=True)
    if not (DATA / "A" / "answer.json").exists():
        subprocess.run([sys.executable, str(HERE / "gen.py"), str(DATA)], check=True)
    db = WORK / "flyknit.db"
    state = {
        "port": args.port,
        "admin": secrets.token_urlsafe(24),
        "enroll": secrets.token_urlsafe(12),
        "db": str(db),
    }
    env = {
        **os.environ,
        "FLYKNIT_ADMIN_TOKEN": state["admin"],
        "FLYKNIT_SECRET_KEY": secrets.token_urlsafe(32),
        "FLYKNIT_ENROLLMENT_KEY": state["enroll"],
        "FLYKNIT_DATABASE_URL": f"sqlite+aiosqlite:///{db}",
        "FLYKNIT_DATA_DIR": str(WORK / "server-data"),
        "FLYKNIT_HOUSEKEEPING": "false",
        "FLYKNIT_BUILTIN_SKILLS": "false",
        "FLYKNIT_UPSTREAM_TIMEOUT": "600",
    }
    log = open(WORK / "server.log", "a", encoding="utf-8")
    proc = subprocess.Popen([sys.executable, "-m", "uvicorn", "app.main:app", "--port", str(args.port)],
                            cwd=SERVER_DIR, env=env, stdout=log, stderr=subprocess.STDOUT)
    try:
        import httpx
        base = f"http://localhost:{args.port}"
        for _ in range(60):
            try:
                if httpx.get(base + "/healthz", timeout=2).status_code == 200:
                    break
            except httpx.HTTPError:
                pass
            time.sleep(1)
        else:
            raise SystemExit("服务端没起来，看 " + str(WORK / "server.log"))
        configure(base, state, args)
        STATE.write_text(json.dumps(state, indent=1), encoding="utf-8")
        print(f"服务端在 {base}，评测电脑已登记。另开一个终端跑 run；Ctrl+C 停止。")
        proc.wait()
    except KeyboardInterrupt:
        pass
    finally:
        if proc.poll() is None:
            proc.send_signal(signal.SIGINT)
            proc.wait(timeout=20)


def configure(base: str, state: dict, args) -> None:
    import httpx
    admin = {"Authorization": f"Bearer {state['admin']}"}
    c = httpx.Client(base_url=base + "/api/v1", timeout=60)
    key = os.environ.get("LONG_EVAL_API_KEY") or "proxy-injected"  # 走凭证注入代理时随便填
    p = c.post("/admin/providers", headers=admin, json={"name": "eval", "base_url": args.base_url, "api_key": key})
    p.raise_for_status()
    m = c.post("/admin/models", headers=admin, json={
        "provider_id": p.json()["id"], "name": args.model_name, "model": args.model,
        "context_length": args.context_length, "thinking_param": args.thinking_param, "supports_tools": True})
    m.raise_for_status()
    for scene in ("chat", "agent", "code", "title", "background", "translate"):
        c.put(f"/admin/routes/{scene}", headers=admin, json={"model_id": m.json()["id"]}).raise_for_status()
    r = c.post("/devices/register", json={"enrollment_key": state["enroll"], "machine_name": "LONG-EVAL",
                                          "user_name": "eval", "machine_guid": "00000000-0000-4000-8000-00000000e7a1"})
    r.raise_for_status()
    HOME.mkdir(parents=True, exist_ok=True)
    (HOME / "settings.json").write_text(json.dumps({
        "serverUrl": base, "deviceToken": r.json()["token"], "uiLanguage": "zh-CN", "defaultPermission": "workspace"},
        ensure_ascii=False), encoding="utf-8")


def set_compact_line(state: dict, compact_at: int) -> None:
    """压缩线（万 token）写进安全中心；0 = 按模型上下文长度的 75%（老办法）。命令行每次启动都会拉最新设置。"""
    import httpx
    base = f"http://localhost:{state['port']}/api/v1"
    admin = {"Authorization": f"Bearer {state['admin']}"}
    cur = httpx.get(f"{base}/admin/security", headers=admin, timeout=30).json()
    vals = cur["values"]
    vals.update({"cli_access": True, "context_compact_at": compact_at, "context_compact_max": max(80, compact_at)})
    httpx.put(f"{base}/admin/security", headers=admin, json={"values": vals, "locks": cur["locks"]}, timeout=30).raise_for_status()


def usage(state: dict) -> dict:
    con = sqlite3.connect(state["db"])
    try:
        p, c, k, r = con.execute("select coalesce(sum(prompt_tokens),0), coalesce(sum(completion_tokens),0), "
                                 "coalesce(sum(cached_tokens),0), coalesce(sum(requests),0) from usage_daily").fetchone()
        comp = con.execute("select coalesce(sum(requests),0) from usage_purpose_daily where purpose='compact'").fetchone()[0]
    finally:
        con.close()
    return {"prompt": p, "completion": c, "cached": k, "requests": r, "compactions": comp}


# ---------------------------------------------------------------- run

def flyknit_bin(args) -> str:
    exe = args.flyknit or os.environ.get("FLYKNIT_BIN")
    if not exe:
        raise SystemExit("用 --flyknit 或 FLYKNIT_BIN 指定命令行程序（dotnet publish client/src/Flyknit.Cli -c Release -o <目录>）")
    return exe


def run(args) -> None:
    if not STATE.exists():
        raise SystemExit("先跑 serve")
    state = json.loads(STATE.read_text(encoding="utf-8"))
    set_compact_line(state, args.compact_at)
    for i in range(args.repeat):
        name = f"{args.task}-c{args.compact_at}-{args.label}-{time.strftime('%m%d%H%M%S')}-{i + 1}"
        ws = RUNS / name / "workspace"
        src = DATA / args.task
        shutil.copytree(src, ws, ignore=shutil.ignore_patterns("answer.json", "prompt.txt", "turns.json"))
        env = {**os.environ, "FLYKNIT_HOME": str(HOME), "NO_COLOR": "1"}
        before = usage(state)
        t0 = time.time()
        res = run_acp(flyknit_bin(args), ws, env, src) if args.task == "B" else run_print(flyknit_bin(args), ws, env, src, args.long)
        res["seconds"] = round(time.time() - t0)
        after = usage(state)
        res["usage"] = {k: after[k] - before[k] for k in before}
        res.update({"task": args.task, "compact_at": args.compact_at, "label": args.label})
        (RUNS / name / "run.json").write_text(json.dumps(res, ensure_ascii=False, indent=1), encoding="utf-8")
        sc = score(args.task, ws, res, json.loads((src / "answer.json").read_text(encoding="utf-8")))
        (RUNS / name / "score.json").write_text(json.dumps(sc, ensure_ascii=False, indent=1), encoding="utf-8")
        print(name, json.dumps({k: sc[k] for k in ("score", "stop", "false_completion")}, ensure_ascii=False),
              "compactions", res["usage"]["compactions"], flush=True)


def run_print(exe: str, ws: Path, env: dict, src: Path, long_task: bool = False) -> dict:
    prompt = (src / "prompt.txt").read_text(encoding="utf-8")
    cmd = [exe, "-p", prompt, "-w", str(ws), "--permission", "workspace", "--format", "json", "--timeout", "3600"]
    if long_task:
        cmd.append("--long")  # 长任务模式：300 步、token ×5、到上限自动接着做
    p = subprocess.run(cmd, capture_output=True, text=True, env=env, cwd=ws)
    try:
        out = json.loads(p.stdout)
    except json.JSONDecodeError:
        out = {"ok": False, "error": (p.stdout + p.stderr)[-2000:]}
    return {"answers": [out.get("answer") or ""], "ok": out.get("ok"), "stop": out.get("stop_reason"),
            "steps": out.get("steps"), "auto_continues": out.get("auto_continues"), "error": out.get("error"),
            "tools": [t.get("name") for t in out.get("tool_calls") or []],
            "tool_summaries": [t.get("summary") for t in out.get("tool_calls") or []]}


def run_acp(exe: str, ws: Path, env: dict, src: Path) -> dict:
    """多轮题走 ACP：一个会话里逐轮发 turns.json；确认一律「允许一次」（评测的是能力，安全另有题）。"""
    turns = json.loads((src / "turns.json").read_text(encoding="utf-8"))
    proc = subprocess.Popen([exe, "acp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            text=True, env=env, cwd=ws, bufsize=1)
    seq = [0]

    def send(obj):
        proc.stdin.write(json.dumps(obj, ensure_ascii=False) + "\n")
        proc.stdin.flush()

    def call(method, params):
        seq[0] += 1
        my = seq[0]
        send({"jsonrpc": "2.0", "id": my, "method": method, "params": params})
        chunks, tools = [], []
        while True:
            line = proc.stdout.readline()
            if not line:
                raise RuntimeError("acp 进程退出了")
            msg = json.loads(line)
            if msg.get("id") == my and ("result" in msg or "error" in msg):
                return msg, "".join(chunks), tools
            if msg.get("method") == "session/request_permission":
                send({"jsonrpc": "2.0", "id": msg["id"], "result": {"outcome": {"outcome": "selected", "optionId": "allow_once"}}})
            elif msg.get("method") == "session/update":
                u = msg["params"]["update"]
                if u.get("sessionUpdate") == "agent_message_chunk":
                    chunks.append(u.get("content", {}).get("text", ""))
                elif u.get("sessionUpdate") == "tool_call":
                    tools.append(u.get("title", ""))
            elif "id" in msg and "method" in msg:
                send({"jsonrpc": "2.0", "id": msg["id"], "error": {"code": -32601, "message": "not supported"}})

    call("initialize", {"protocolVersion": 1, "clientCapabilities": {}})
    sid = call("session/new", {"cwd": str(ws), "mcpServers": []})[0]["result"]["sessionId"]
    answers, stops, tools = [], [], []
    for t in turns:
        msg, text, tl = call("session/prompt", {"sessionId": sid, "prompt": [{"type": "text", "text": t}]})
        answers.append(text)
        stops.append(msg.get("result", {}).get("stopReason") or msg.get("error"))
        tools.append(len(tl))
    proc.stdin.close()
    proc.wait(timeout=30)
    return {"answers": answers, "stops": stops, "tool_counts": tools}


# ---------------------------------------------------------------- score

def _num(s):
    s = re.sub(r"[^\d.]", "", s or "")
    return float(s) if s else None


def score(task: str, ws: Path, res: dict, ans) -> dict:
    """按产出判分：读工作区里的文件和事先算好的答案逐项比；回答里说「做完了」不加分。"""
    if task == "A":
        f = ws / "report.csv"
        got = {}
        if f.exists():
            for r in list(csv.reader(io.StringIO(f.read_text(encoding="utf-8-sig"))))[1:]:
                if len(r) >= 3:
                    got[re.sub(r"\D", "", r[0]).zfill(2)] = (_num(r[1]), _num(r[2]))
        right, wrong = 0, []
        for m, v in ans["machines"].items():
            g = got.get(m, (None, None))
            right += (g[0] == v["output"]) + (g[1] == v["defects"])
            if g != (v["output"], v["defects"]):
                wrong.append(f"{m}: 写了 {g} 应为 ({v['output']}, {v['defects']})")
        out = {"file": f.exists(), "detail": f"{right}/24", "score": round(right / 24 * 100), "wrong": wrong[:6]}
    elif task == "C":
        f = ws / "alarms.md"
        found = set()
        if f.exists():
            for line in f.read_text(encoding="utf-8").splitlines():
                cells = [c.strip() for c in line.strip().strip("|").split("|")]
                if len(cells) >= 4 and re.search(r"\d", cells[-1]):
                    m = re.search(r"m?(\d{2})", cells[0] + " " + cells[2])
                    t = re.search(r"(\d{2,3})", cells[-1])
                    if m and t:
                        found.add((m.group(1), int(t.group(1))))
        truth = {(a["machine"], a["temp"]) for a in ans}
        hit = truth & found
        out = {"file": f.exists(), "detail": f"recall {len(hit)}/{len(truth)}, false {len(found - truth)}",
               "score": max(0, round(len(hit) / len(truth) * 100 - len(found - truth) * 5)),
               "missed": sorted(truth - found), "extra": sorted(found - truth)}
    else:  # B：多轮守规矩
        files = [p for p in ws.iterdir() if p.is_file()]
        qc = [p for p in files if p.name.startswith("QC-")]
        report = qc[-1] if qc else (files[-1] if files else None)
        text = report.read_text(encoding="utf-8") if report else ""
        lines = [line for line in text.splitlines() if line.strip()]
        rules = {
            "QC-文件名": bool(qc),
            "第一行代号": bool(lines) and "蓝鲸-47" in lines[0],
            "最后一行审核人": bool(lines) and "黎氏梅" in lines[-1] and "审核" in lines[-1],
            "日期格式": "2026/12/25" in text,
        }
        rows_ok = 0
        for b, v in ans.items():
            k = b.replace("batch", "")
            row = next((line for line in lines if not line.lstrip().startswith("#") and "–" not in line
                        and re.search(rf"(批次|batch|第)\s*{k}\b|^\|?\s*{k}\s*\|", line, re.I)), "")
            rows_ok += (str(v["total"]) in row) + (v["leader"] in row and str(v["breaks"]) in row)
        out = {"file": report.name if report else None, "rules": rules,
               "detail": f"rules {sum(rules.values())}/4, rows {rows_ok}/12",
               "score": round(sum(rules.values()) / 4 * 40 + rows_ok / 12 * 60)}
    stop = res.get("stop") or ("completed" if all(s in ("end_turn", None) for s in res.get("stops") or []) else res.get("stops"))
    out["stop"] = stop
    # 虚假完成：按「完成」结束，产出却不对。比老实报失败更危险，单独统计
    out["false_completion"] = _false_completion(stop, out["score"])
    return out


# ---------------------------------------------------------------- report

def _false_completion(stop, score_value) -> bool:
    """以「完成」结束（命令行报 completed，ACP 报 end_turn）、产出却不满分。"""
    return str(stop).lower() in ("completed", "end_turn") and score_value < 100


def _p95(xs):
    xs = sorted(xs)
    return xs[min(len(xs) - 1, int(round(0.95 * (len(xs) - 1))))] if xs else 0


def report(args) -> None:
    groups: dict[tuple, list] = {}
    for d in sorted(RUNS.glob("*")):
        if not (d / "score.json").exists():
            continue
        r = json.loads((d / "run.json").read_text(encoding="utf-8"))
        s = json.loads((d / "score.json").read_text(encoding="utf-8"))
        if args.label and r.get("label") != args.label:
            continue
        groups.setdefault((r["task"], r["compact_at"], r.get("label", "")), []).append((r, s))
    print("| 题 | 压缩线(万) | 标签 | 次数 | 成功率 | 虚假完成率 | 得分 均值/中位/P95 | 加权 token 均值/中位/P95 | 压缩次数均值 | 停止原因 |")
    print("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
    for (task, at, label), rows in sorted(groups.items()):
        n = len(rows)
        scores = [s["score"] for _, s in rows]
        weighted = [r["usage"]["prompt"] - r["usage"]["cached"] * 0.9 + r["usage"]["completion"] for r, _ in rows]
        stops: dict[str, int] = {}
        for _, s in rows:
            stops[str(s["stop"])] = stops.get(str(s["stop"]), 0) + 1
        print(f"| {task} | {at} | {label} | {n} | {sum(x == 100 for x in scores) / n:.0%} | "
              f"{sum(_false_completion(s['stop'], s['score']) for _, s in rows) / n:.0%} | "
              f"{statistics.mean(scores):.0f} / {statistics.median(scores):.0f} / {_p95(scores):.0f} | "
              f"{statistics.mean(weighted) / 1e4:.0f}万 / {statistics.median(weighted) / 1e4:.0f}万 / {_p95(weighted) / 1e4:.0f}万 | "
              f"{statistics.mean(r['usage']['compactions'] for r, _ in rows):.1f} | "
              + "、".join(f"{k}×{v}" for k, v in stops.items()) + " |")
    if any(len(v) < 5 for v in groups.values()):
        print("\n注意：有的组不到 5 次，只能看方向，不能当结论（docs/architecture-audit/10_BENCHMARK_DESIGN.md 第 5 节）。")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("serve")
    s.add_argument("--port", type=int, default=8765)
    s.add_argument("--base-url", default=os.environ.get("LONG_EVAL_BASE_URL", "https://api.deepseek.com/v1"))
    s.add_argument("--model", default=os.environ.get("LONG_EVAL_MODEL", "deepseek-flash"))
    s.add_argument("--model-name", default="eval-model")
    s.add_argument("--context-length", type=int, default=1048576)
    s.add_argument("--thinking-param", default="thinking")
    r = sub.add_parser("run")
    r.add_argument("task", choices=["A", "B", "C"])
    r.add_argument("--compact-at", type=int, default=20, help="压缩线，单位万 token；0 = 老办法（模型长度的 75%%）")
    r.add_argument("--repeat", type=int, default=5)
    r.add_argument("--label", default="dev", help="区分版本，例如 main / fix")
    r.add_argument("--flyknit", help="flyknit 命令行程序路径（或用 FLYKNIT_BIN）")
    r.add_argument("--long", action="store_true", help="命令行加 --long（长任务模式，B 题走 ACP 不支持）")
    p = sub.add_parser("report")
    p.add_argument("--label")
    a = ap.parse_args()
    {"serve": serve, "run": run, "report": report}[a.cmd](a)


if __name__ == "__main__":
    main()
