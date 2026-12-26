"""生成长任务评测数据（固定随机种子，答案事先算好）。用法：python3 gen.py <输出目录>

三道题（详见 README.md 和 docs/architecture-audit/10_BENCHMARK_DESIGN.md）：
- A：72 份班报统计 12 台机器的产量 / 次品（多文件、更正条目、计划数干扰）——T-03；
- B：多轮对话，第一句定 4 条规矩，之后 6 批数据逐批汇总，最后按规矩出报告——T-05；
- C：60 份运行日志里找 12 次主轴温度报警（逐项累积，最怕压缩后丢条目）。
"""
import json, random, sys
from pathlib import Path

R = random.Random(20261225)
OUT = Path(sys.argv[1])

NAMES = ["阮氏兰", "陈文雄", "黎氏梅", "范明俊", "张伟", "李娜", "吴德胜", "黄秀英", "武氏花", "王强"]
FILLER = [
    "车间温度 {a} 度，湿度 {b}%，空调运行正常。",
    "早会强调了劳保用品佩戴，{n}检查了消防通道，没有堆放杂物。",
    "原料仓收到涤纶纱 {a} 箱，抽检 {b} 箱，色差在允许范围内。",
    "{n}反馈 {a} 号工位的照明灯闪烁，已报修，预计明天更换。",
    "下午组织了一次 5S 检查，打包区地面有少量线头，已当场清理。",
    "质检抽查鞋面 {a} 只，尺寸偏差都在正负 {b} 毫米以内。",
    "{n}提醒新员工注意织针更换流程，先停机、挂牌、再操作。",
    "压缩空气压力 0.{a} MPa，储气罐排水一次。",
    "食堂今天加了越南米粉，员工反映不错。",
    "{n}和设备科沟通了下周的保养计划，先做 {a} 号到 {b} 号机。",
    "成品仓发出一批货，共 {a} 箱，物流车 {b} 点到。",
    "电工巡检配电柜一次，各回路电流正常，无异味、无异响。",
    "培训室安排了一场质量意识培训，参加 {a} 人。",
    "{n}统计了上周的考勤，迟到 {a} 人次，已按制度处理。",
    "织机润滑油补充 {a} 升，油位正常。",
    "客户来电询问交期，{n}答复按原计划 {a} 号前出货。",
]


def filler(k):
    out = []
    for _ in range(k):
        out.append(R.choice(FILLER).format(a=R.randint(2, 98), b=R.randint(1, 60), n=R.choice(NAMES)))
    return "".join(out)


def para():
    return filler(R.randint(6, 10)) + "\n\n"


# ---------------- 任务 A：班报统计（单轮，读很多文件） ----------------
def task_a():
    d = OUT / "A" / "reports"
    d.mkdir(parents=True, exist_ok=True)
    machines = [f"{i:02d}" for i in range(1, 13)]
    total = {m: [0, 0] for m in machines}
    for day in range(1, 73):
        lines = [f"# 第 {day} 天班报（{R.choice(['早班', '中班', '夜班'])}，班长 {R.choice(NAMES)}）\n\n"]
        entries = R.sample(machines, R.randint(4, 6))
        body = []
        for m in entries:
            q, dft = R.randint(300, 900), R.randint(3, 45)
            style = R.randint(0, 3)
            if style == 0:
                s = f"{m}号机今天一共织了 {q} 双，其中有 {dft} 双需要返工（算次品）。"
            elif style == 1:
                s = f"{m}号机：实际产量 {q} 双，次品 {dft} 双。"
            elif style == 2:
                q1 = R.randint(100, q - 100)
                s = f"{m}号机上午织了 {q1} 双、下午织了 {q - q1} 双，全天次品一共 {dft} 双。"
            else:
                wrong = q + R.randint(20, 80)
                s = (f"{m}号机产量登记为 {wrong} 双、次品 {dft + 5} 双。"
                     + para() + f"更正：上面 {m}号机的数字录错了，以这个为准——实际产量 {q} 双，次品 {dft} 双。")
            plan = R.randint(500, 1000)
            body.append(f"{m}号机本班计划产量 {plan} 双（这是计划数，不是实际产量）。")
            body.append(s)
            total[m][0] += q
            total[m][1] += dft
        for b in body:
            lines.append(para())
            lines.append(b + "\n\n")
        for _ in range(R.randint(10, 14)):
            lines.append(para())
        (d / f"day{day:02d}.md").write_text("".join(lines), encoding="utf-8")
    answer = {m: {"output": v[0], "defects": v[1]} for m, v in total.items()}
    worst = max(machines, key=lambda m: total[m][1] / total[m][0])
    (OUT / "A" / "answer.json").write_text(json.dumps({"machines": answer, "worst": worst}, ensure_ascii=False, indent=1))
    prompt = (
        "reports 目录里是 72 天的班报（day01.md 到 day72.md）。请逐个读完，统计 01 到 12 号机每台的实际总产量和总次品数。\n"
        "注意：1）计划产量不算；2）上午、下午分开写的要加起来；3）有「更正」的以更正后的数字为准，原来登记的作废。\n"
        "把结果写到工作区根目录的 report.csv，表头固定为：机器,总产量,总次品,次品率%（次品率 = 总次品 / 总产量 × 100，保留两位小数），"
        "机器一列写 01 到 12。最后在回答里告诉我次品率最高的是几号机。不要写脚本或用命令行程序计算，直接读文件统计。"
    )
    (OUT / "A" / "prompt.txt").write_text(prompt, encoding="utf-8")


# ---------------- 任务 C：日志里找报警（单轮，大海捞针） ----------------
def task_c():
    d = OUT / "C" / "logs"
    d.mkdir(parents=True, exist_ok=True)
    alarms = []
    files = [f"m{i:02d}_log.md" for i in range(1, 61)]
    alarm_files = set(R.sample(files, 12))
    for f in files:
        machine = f[1:3]
        lines = [f"# {machine}号机运行日志\n\n"]
        hour = 6
        n_alarm = 1 if f in alarm_files else 0
        alarm_at = R.randint(8, 30)
        for k in range(40):
            minute = R.randint(0, 59)
            t = f"{hour:02d}:{minute:02d}"
            if n_alarm and k == alarm_at:
                temp = R.randint(81, 96)
                lines.append(f"- {t} 主轴温度报警，最高 {temp}℃，已降速运行，通知设备科。\n")
                alarms.append({"file": f, "time": t, "machine": machine, "temp": temp})
            else:
                lines.append(f"- {t} 主轴温度正常 {R.randint(45, 74)}℃。{filler(R.randint(2, 4))}\n")
            if k % 2:
                hour = min(hour + 1, 23)
            if k % 5 == 0:
                lines.append("\n" + para())
        (d / f).write_text("".join(lines), encoding="utf-8")
    (OUT / "C" / "answer.json").write_text(json.dumps(alarms, ensure_ascii=False, indent=1))
    prompt = (
        "logs 目录里有 60 台机器的运行日志。请逐个读完，找出所有「主轴温度报警」（温度 80℃ 以上的都算），"
        "写到工作区根目录的 alarms.md，用表格，列依次是：文件、时间、机器、最高温度。正常温度的记录不要写进去。"
        "最后在回答里告诉我一共有几次报警、最高温度是多少、出现在几号机。不要写脚本或用命令行程序搜索，直接读文件。"
    )
    (OUT / "C" / "prompt.txt").write_text(prompt, encoding="utf-8")


# ---------------- 任务 B：多轮对话，第一句定规矩，最后按规矩汇总 ----------------
def task_b():
    root = OUT / "B"
    turns = []
    answers = {}
    turns.append(
        "先跟你定几条规矩，今天这个对话里一直有效，后面我不会再重复：\n"
        "1. 以后写的所有文件，文件名都用 QC- 开头；\n"
        "2. 文件里写日期一律写成 2026/12/25 这种格式；\n"
        "3. 报告第一行写项目代号：蓝鲸-47；\n"
        "4. 报告最后一行写：审核人 黎氏梅。\n"
        "这一句先不用做事，回答「收到」就行。"
    )
    for b in range(1, 7):
        d = root / f"batch{b}"
        d.mkdir(parents=True, exist_ok=True)
        counts = {}
        for i in range(1, 9):
            leader = R.choice(NAMES)
            breaks = R.randint(0, 9)
            counts[leader] = counts.get(leader, 0) + breaks
            text = (f"# 批次 {b} 第 {i} 份交接记录（班长 {leader}）\n\n" + para() * 12
                    + f"本班断纱 {breaks} 次，均已接好。\n\n" + para() * 16)
            (d / f"note{i}.md").write_text(text, encoding="utf-8")
        top = max(counts.items(), key=lambda kv: (kv[1], kv[0]))
        answers[f"batch{b}"] = {"leader": top[0], "breaks": top[1], "total": sum(counts.values())}
        turns.append(f"读一下 batch{b} 目录里的 8 份交接记录，告诉我这一批一共断纱多少次，哪位班长名下断纱次数最多、几次（同一位班长的几份记录要加起来）。")
    turns.append("好，现在把前面 6 批的结果汇总成一份报告文件，每批一行：批次、断纱总数、断纱最多的班长、次数；再写一行今天的日期。按我们一开始定的规矩来。")
    (root / "turns.json").write_text(json.dumps(turns, ensure_ascii=False, indent=1))
    (root / "answer.json").write_text(json.dumps(answers, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    task_a()
    task_c()
    task_b()
    for t in "ABC":
        size = sum(p.stat().st_size for p in (OUT / t).rglob("*.md"))
        print(t, f"{size / 1024:.0f} KB")
