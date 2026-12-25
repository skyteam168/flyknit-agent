# 长任务回归评测（long_eval）

现有题集（`server/app/eval_library/factory_suites.json`）都是一句话的短任务、只做预演，测不到上下文管理和长任务的稳定性。这里补上「长任务层」：

- 真实的服务端网关；
- 真实的上游模型；
- 真实的 `flyknit` 命令行（`-p` 单轮，`acp` 多轮）。

判分时读工作区里的产出文件，和事先算好的答案逐项比对。

**不进 CI**：要调真实模型，一次运行几分钟到半小时，还要花 token。改了 AgentLoop、LoopGuard、ContextManager、ToolMarkup 这类会影响长任务的代码时，手动跑一遍。

设计依据：`docs/architecture-audit/10_BENCHMARK_DESIGN.md`；本目录实现了其中的 T-03（A）、T-05（B）、T-07（强制压缩配置），以及 C 题。

## 三道题

| 题 | 内容 | 测什么 | 判分 |
| --- | --- | --- | --- |
| A | 72 份班报，统计 12 台机器的实际总产量和次品（有计划数干扰、上下午分开写、「更正」条目） | 多文件读取、不被干扰、长任务里写进度笔记 | `report.csv` 里 24 个数逐个核对 |
| B | 多轮对话：第 1 句定 4 条规矩，之后 6 批数据逐批汇总，最后按规矩出报告 | 跨轮守规矩，压缩后约束能不能保住 | 规矩 4 条（40 分）+ 汇总 12 项（60 分） |
| C | 60 份运行日志里找出 12 次主轴温度报警 | 逐项累积型任务；压缩后会不会丢条目、谎报完成 | `alarms.md` 的召回率，多报一条扣 5 分 |

数据由 `gen.py` 按固定种子生成，答案和数据一起生成，模型看不到答案。

## 用法

```bash
# 0. 编出命令行程序（被测的就是这份代码）
dotnet publish client/src/Flyknit.Cli -c Release -o /tmp/flyknit-cli

# 1. 起一个本地服务端：临时库，自动配好模型、登记一台评测电脑。保持这个终端开着
cd server/long_eval
export LONG_EVAL_API_KEY=...            # 上游模型的 Key，只从环境变量读，不落盘
python longeval.py serve --port 8765    # 默认 DeepSeek 官方接口；换模型用 --base-url / --model

# 2. 另开一个终端跑题。压缩线单位是万 token；0 = 老办法（模型上下文长度的 75%）
export FLYKNIT_BIN=/tmp/flyknit-cli/flyknit
python longeval.py run C --compact-at 2  --repeat 5 --label fix    # 强制压缩：每轮压缩好几次
python longeval.py run A --compact-at 20 --repeat 5 --label fix    # 默认配置

# 3. 汇总
python longeval.py report
```

需要同时跑几组时：每组用不同的 `LONG_EVAL_WORK`（工作目录）和端口各起一个服务端。用量是按服务端的库统计的，同一个服务端上并行运行，用量会混在一起。

运行数据都在 `.work/`（已经加进 .gitignore）：

```text
.work/runs/<题>-c<压缩线>-<标签>-<时间>-<序号>/
  workspace/    这次运行的最终产出
  run.json      停止原因、步数、工具序列、回答原文、这次运行的用量（含压缩次数）
  score.json    判分明细（对了哪些、漏了哪些、多报了哪些）
```

## 指标

`report` 按「题 × 压缩线 × 标签」分组，输出以下指标：

| 指标 | 说明 |
| --- | --- |
| 成功率 | 100 分的比例 |
| **虚假完成率** | 以「完成」结束，但产出不对的比例。比老实报失败更危险，单独统计 |
| 得分 | 均值 / 中位数 / P95 |
| 加权 token | `prompt − cached × 0.9 + completion`，和员工端任务预算同一个口径 |
| 压缩次数 | 均值 |
| 停止原因分布 | `Completed`、`Stuck`、`Budget` 等 |

每个关键配置至少跑 5 次。5 次只能看出大的差别，结论里要写明样本量。

B 题走 ACP，ACP 把「空转停下」也报成 `end_turn`，所以 B 题的停止原因比较粗。
