using System.Text.Json;
using System.Text;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Context;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 防 token 浪费的几道闸：LoopGuard 认得的近似重复、全局预算（累计 token、连续无进展）、
/// 上下文大小的估算（算上工具定义、按真实用量校准）和每次调用的输入构成。
/// </summary>
public class RunBudgetTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-budget").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Gateway : IChatGateway
    {
        private readonly Func<int, ChatRequest, ChatTurn> _reply;
        public List<ChatRequest> Requests { get; } = new();
        public Gateway(Func<int, ChatRequest, ChatTurn> reply) => _reply = reply;

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_reply(Requests.Count, request));
        }
    }

    private sealed class Reject : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.Reject);
    }

    private sealed class Observer : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }

    private ToolContext Context() => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = _dir,
        Permission = PermissionMode.Workspace,
        Security = new SecuritySettings(new Dictionary<string, SecurityItem>
        {
            [SecuritySettings.Sandbox] = new() { Value = false, Locked = true },
        }),
    };

    private static ToolCall Call(string name, string args) => new("call_" + Guid.NewGuid().ToString("N")[..6], name, args);

    private string ListDir(string sub) =>
        $"{{\"path\":{System.Text.Json.JsonSerializer.Serialize(Path.Combine(_dir, sub))}}}";

    private static ChatTurn Turn(string name, string args, int tokens = 0) => new()
    {
        ToolCalls = new[] { Call(name, args) },
        Usage = tokens > 0 ? new TokenUsage(tokens, 0) : null,
    };

    // ---------- LoopGuard：近似重复 ----------

    [Fact]
    public void RewritingTheSameFileWithDifferentContentIsCaught()
    {
        var guard = new LoopGuard();
        var verdicts = Enumerable.Range(0, 8)
            .Select(i => guard.Observe(Call("write_file", $"{{\"path\":\"D:/out/report.md\",\"content\":\"第 {i} 版\"}}"), "已写入"))
            .ToList();
        Assert.Equal(LoopVerdict.Nudge, verdicts[3]);
        Assert.True(verdicts.Take(3).All(v => v == LoopVerdict.Ok));
        Assert.Equal(LoopVerdict.Stop, verdicts[7]);
        Assert.Contains("重写同一个文件", guard.NudgeFor("write_file"));

        // 写不同的文件是正常推进
        var progress = new LoopGuard();
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(LoopVerdict.Ok, progress.Observe(Call("write_file", $"{{\"path\":\"D:/out/{i}.md\",\"content\":\"x\"}}"), "已写入"));
        }
    }

    [Fact]
    public void AppendingToAProgressNotesFileIsNotARewriteLoop()
    {
        // 长任务边读边往笔记里追加结果：每次整份重写、内容一直变长，是在推进（评测里第 8 次更新笔记就被误停）
        var guard = new LoopGuard();
        var notes = new StringBuilder("# 班报提取草稿\n");
        for (var day = 1; day <= 30; day++)
        {
            notes.Append($"{day:00} 03 899 19\n{day:00} 05 761 29\n");
            var v = guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "D:/work/notes.md", content = notes.ToString() })), "已写入");
            Assert.Equal(LoopVerdict.Ok, v);
        }
    }

    [Fact]
    public void AppendingOrInsertingIntoNotesIsNotARewriteLoop()
    {
        // 评测里真实出现的另两种补笔记写法：write_file 追加一行、edit_file 在末尾插一段。以前写满 8 次就被当成空转停下
        var appending = new LoopGuard();
        Assert.Equal(LoopVerdict.Ok, appending.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "notes_day.txt", content = "# 草稿\n" })), "已写入"));
        for (var day = 1; day <= 30; day++)
        {
            var line = $"day{day:00}: 02 704/25(更正); 03 899/19; 05 761/29\n";
            Assert.Equal(LoopVerdict.Ok, appending.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "notes_day.txt", content = line, append = true })), "已追加"));
        }

        var inserting = new LoopGuard();
        var tail = "<!-- 下一天接在这里 -->";
        for (var day = 1; day <= 30; day++)
        {
            var added = $"day{day:00}: 01 627/5; 03 536/45; 05 861/19\n" + tail;
            var args = JsonSerializer.Serialize(new { path = "tally_notes.md", old_text = tail, new_text = added });
            Assert.Equal(LoopVerdict.Ok, inserting.Observe(Call("edit_file", args), "已修改"));
        }
    }

    [Fact]
    public void ShortPerFileNotesAreProgressButTheSameLineOverAndOverIsNot()
    {
        // 评测里逐个日志记一条「m35 无报警」，只有十几个字；以前按 20 字的门槛算，写满 8 次就被停
        var guard = new LoopGuard();
        for (var i = 1; i <= 60; i++)
        {
            var args = JsonSerializer.Serialize(new { path = "_scan_notes.md", content = $"m{i:00} 无报警\n", append = true });
            Assert.Equal(LoopVerdict.Ok, guard.Observe(Call("write_file", args), "已追加"));
        }

        // 同一行一遍遍追加：参数和结果都一样，由「同样调用、同样结果」那条规则停下
        var same = new LoopGuard();
        var verdicts = Enumerable.Range(0, 6)
            .Select(_ => same.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "n.md", content = "m01 无报警\n", append = true })), "已追加"))
            .ToList();
        Assert.Equal(LoopVerdict.Stop, verdicts[^1]);
    }

    [Fact]
    public void AppendingAfterRewritingTheNotesShorterIsProgress()
    {
        // 评测里真实出现：记了二十多条后，模型发现之前的记录不可靠，把笔记整份重写成更短的整理版，再接着逐份追加。
        // 以前追加要超过「到过的最长长度」才算，整理之后的 8 次追加就被判成空转
        var guard = new LoopGuard();
        var write = (object args) => guard.Observe(Call("write_file", JsonSerializer.Serialize(args)), "已写入");
        Assert.Equal(LoopVerdict.Ok, write(new { path = "notes.md", content = new string('a', 700) }));
        for (var i = 0; i < 14; i++)
        {
            Assert.Equal(LoopVerdict.Ok, write(new { path = "notes.md", content = $"day{i:00}: " + new string('b', 180), append = true }));
        }
        Assert.Equal(LoopVerdict.Ok, write(new { path = "notes.md", content = "# 重读结果\n" + new string('c', 600) }));
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(LoopVerdict.Ok, write(new { path = "notes.md", content = $"day{i:00}: " + new string('d', 80), append = true }));
        }
    }

    [Fact]
    public void ShrinkingAndAppendingBackAndForthIsStillCaught()
    {
        // 「整份重写成短的 → 追加 → 再整份重写成短的」来回打转：每次整份重写都计数，照样停下
        var guard = new LoopGuard();
        var verdicts = new List<LoopVerdict>();
        for (var i = 0; i < 9; i++)
        {
            verdicts.Add(guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "r.md", content = "# 汇总\n合计 10" })), "已写入"));
            verdicts.Add(guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "r.md", content = $"补一行 {i}\n", append = true })), "已追加"));
        }
        Assert.Contains(LoopVerdict.Nudge, verdicts);
        Assert.Contains(LoopVerdict.Stop, verdicts);
    }

    [Fact]
    public void SmallEditsAndEmptyAppendsAreStillCounted()
    {
        // 来回改一两个字、追加空内容：文件没有明显变长，照样计数、最后停下
        var guard = new LoopGuard();
        var verdicts = new List<LoopVerdict>();
        for (var i = 0; i < 4; i++)
        {
            verdicts.Add(guard.Observe(Call("edit_file", JsonSerializer.Serialize(new { path = "report.md", old_text = "合计 10", new_text = "合计 12" })), "已修改"));
            verdicts.Add(guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "report.md", content = " ", append = true })), "已追加"));
        }
        Assert.Contains(LoopVerdict.Nudge, verdicts);
        Assert.Equal(LoopVerdict.Stop, verdicts[^1]);
    }

    [Fact]
    public void RewritingWithoutGrowingIsStillCaughtAfterTheNotesStopGrowing()
    {
        var guard = new LoopGuard();
        var content = "# 汇总\n" + new string('x', 200);
        // 先正常追加几次
        for (var i = 0; i < 5; i++)
        {
            content += new string('y', 50);
            Assert.Equal(LoopVerdict.Ok, guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "D:/out/report.md", content })), "已写入"));
        }
        // 之后原样重写、来回小改：长度不再明显增加，照样计数
        var verdicts = Enumerable.Range(0, 8)
            .Select(i => guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "D:/out/report.md", content = content[..^5] + $"第{i}版" })), "已写入"))
            .ToList();
        Assert.Contains(LoopVerdict.Nudge, verdicts);
        Assert.Equal(LoopVerdict.Stop, verdicts[^1]);
    }

    [Fact]
    public void ShrinkingThenRegrowingToTheSameLengthIsNotProgress()
    {
        // 删掉一段再加回来：没有超过写过的最长版本，不算变长
        var guard = new LoopGuard();
        var full = new string('a', 500);
        var verdicts = Enumerable.Range(0, 8)
            .Select(i => guard.Observe(Call("write_file", JsonSerializer.Serialize(new { path = "D:/out/a.md", content = i % 2 == 0 ? full : full[..300] })), "已写入"))
            .ToList();
        Assert.Equal(LoopVerdict.Stop, verdicts[^1]);
    }

    [Fact]
    public void ChangingOnlyTheTimeoutOrSpacingIsStillARepeat()
    {
        var guard = new LoopGuard();
        guard.Observe(Call("run_shell", "{\"command\":\"Get-Process  excel\",\"timeout_seconds\":60}"), "没有找到");
        guard.Observe(Call("run_shell", "{\"command\":\"Get-Process excel\",\"timeout_seconds\":120}"), "没有找到");
        Assert.Equal(LoopVerdict.Nudge,
            guard.Observe(Call("run_shell", "{\"command\":\"Get-Process\\nexcel\",\"timeout_seconds\":300}"), "没有找到"));
        Assert.False(guard.LastWasNew);
    }

    // ---------- 全局预算 ----------

    [Fact]
    public async Task TokenBudgetRemindsThenStopsWithASummary()
    {
        for (var i = 0; i < 20; i++) Directory.CreateDirectory(Path.Combine(_dir, $"d{i}"));
        var gateway = new Gateway((n, req) => req.Tools is null
            ? new ChatTurn { Content = "已经看了 4 个目录，还差 16 个。" }
            : Turn("list_dir", ListDir($"d{n}"), tokens: 300));

        var result = await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject(), options: new AgentOptions { MaxRunTokens = 1000 })
            .RunAsync(new List<ChatMessage> { ChatMessage.User("看看每个目录") }, Scenes.Agent, Context(), new Observer(), true, CancellationToken.None);

        Assert.Equal(AgentStopReason.Budget, result.StopReason);
        // 300 × 3 = 900 ≥ 70% 提醒；300 × 4 = 1200 ≥ 1000 停下，再要一次不带工具的总结
        Assert.Equal(5, gateway.Requests.Count);
        Assert.Null(gateway.Requests[^1].Tools);
        var tools = result.NewMessages.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Contains("请抓紧收尾", tools[2].Content);
        Assert.Contains("到达单次任务的上限", tools[^1].Content);
        Assert.Contains("还差 16 个", result.NewMessages[^1].Content);
        var guards = result.Trace!.Steps.Where(s => s.Kind == "guard").ToList();
        Assert.Contains(guards, s => s.Status == "warning");
        Assert.Contains(guards, s => s.Status == "stopped");
        // 界面据此说「到了 token 上限」，长任务据此自动接着做
        Assert.True(result.BudgetByTokens);
        Assert.Equal(1000, result.BudgetLimit);
    }

    [Fact]
    public async Task GoingRoundInCirclesIsStoppedEvenWhenEveryStepLooksDifferent()
    {
        // 轮流看 7 个目录、看完再从头看：每一步都和上一步不一样，LoopGuard 的窗口认不出来，
        // 但第二圈开始就全是做过的操作——没有新进展
        for (var i = 0; i < 7; i++) Directory.CreateDirectory(Path.Combine(_dir, $"d{i}"));
        var gateway = new Gateway((n, req) => req.Tools is null
            ? new ChatTurn { Content = "反复检查了同样的目录，需要你确认要找什么。" }
            : Turn("list_dir", ListDir($"d{(n - 1) % 7}")));

        var result = await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject())
            .RunAsync(new List<ChatMessage> { ChatMessage.User("找文件") }, Scenes.Agent, Context(), new Observer(), true, CancellationToken.None);

        Assert.Equal(AgentStopReason.Budget, result.StopReason);
        // 7 轮有进展 + 8 轮没进展就停 + 1 次总结，而不是跑满 100 轮
        Assert.Equal(16, gateway.Requests.Count);
        Assert.Contains(result.NewMessages, m => m.Role == ChatRole.Tool && m.Content.Contains("已经连续 4 轮没有新的进展"));
        Assert.Equal(8, result.MaxNoProgressStreak);
        // 是原地打转停的，不是 token 用完：长任务不会自动续跑
        Assert.False(result.BudgetByTokens);
        // 给人看的原因也说清楚是「没有进展」，不说「预算用完了」（审计 R-06）
        Assert.Equal("连续几轮没有新的进展", AgentRunResult.BudgetText(result.BudgetByTokens));
        Assert.Equal("连续几轮没有新的进展", Flyknit.Core.Experts.Delegation.ExpertDispatcher.StopText(result.StopReason, result.BudgetByTokens));
        Assert.Equal("用完了预算", Flyknit.Core.Experts.Delegation.ExpertDispatcher.StopText(result.StopReason, budgetByTokens: true));
    }

    [Fact]
    public async Task RereadingFilesAfterCompactionIsNotCountedAsNoProgress()
    {
        // 压缩后回头复核之前读过的文件是正常工作，不算「没进展」。评测 C 题里压缩后复核，
        // 被「连续 8 轮没进展」误停、要员工回复「继续」。没压缩时同样的打转第 16 次请求就停（见上一个测试）
        for (var i = 0; i < 7; i++)
        {
            File.WriteAllText(Path.Combine(_dir, $"m{i}.md"), string.Join('\n', Enumerable.Range(0, 120).Select(k => $"m{i} 第 {k} 行 记录")));
        }
        var compacted = 0;
        var gateway = new Gateway((n, req) =>
        {
            if (req.Purpose == Flyknit.Core.Gateway.Purposes.Compact)
            {
                compacted++;
                return new ChatTurn { Content = "前面读过 m0–m6，正在复核。" };
            }
            return req.Tools is null
                ? new ChatTurn { Content = "复核到一半。" }
                : Turn("read_file", JsonSerializer.Serialize(new { path = Path.Combine(_dir, $"m{(n - 1 - compacted) % 7}.md") }));
        });
        var manager = new ContextManager(gateway, "系统提示", contextLength: 16_000, enableSessionMemory: false);

        var result = await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject(), options: new AgentOptions { MaxSteps = 40 })
            .RunAsync(new List<ChatMessage> { ChatMessage.User("复核每份日志") }, Scenes.Agent, Context(), new Observer(), true, CancellationToken.None,
                context: manager);

        Assert.True(compacted >= 1, "应该压缩过");
        Assert.True(gateway.Requests.Count - compacted > 16, $"压缩后复核不该在第 16 次请求就被判停（实际 {gateway.Requests.Count - compacted} 次，停止原因 {result.StopReason}）");
    }

    [Fact]
    public async Task RealProgressIsNeverStoppedByTheProgressCheck()
    {
        for (var i = 0; i < 30; i++) Directory.CreateDirectory(Path.Combine(_dir, $"d{i}"));
        var gateway = new Gateway((n, req) => n <= 30 ? Turn("list_dir", ListDir($"d{n - 1}")) : new ChatTurn { Content = "全部看完了" });

        var result = await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject())
            .RunAsync(new List<ChatMessage> { ChatMessage.User("看看每个目录") }, Scenes.Agent, Context(), new Observer(), true, CancellationToken.None);

        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Equal(0, result.GuardNudges);
        Assert.DoesNotContain(result.Trace!.Steps, s => s.Kind == "guard");
    }

    [Fact]
    public void LongTasksAreNotToldToWrapUpBeforeTheyAutoContinue()
    {
        // 11-13 实测：长任务看起来被单次 token 上限卡住——70% 时叫模型「收尾」，模型照做、这一轮按「完成」结束，
        // 自动续跑（只认步数上限 / token 用到上限）就不会接上
        var normal = new RunBudget { MaxTokens = 1000 };
        normal.AddModelCall(new TokenUsage(700, 10));
        Assert.Equal(BudgetVerdict.Nudge, normal.Check(out var plain));
        Assert.Contains("收尾", plain);

        var longTask = new RunBudget { MaxTokens = 1000, AutoContinues = true };
        longTask.AddModelCall(new TokenUsage(700, 10));
        Assert.Equal(BudgetVerdict.Nudge, longTask.Check(out var keepGoing));
        Assert.DoesNotContain("收尾", keepGoing);
        Assert.Contains("自动接着做", keepGoing);
        Assert.Contains("update_plan", keepGoing);
        Assert.Equal(BudgetVerdict.Ok, longTask.Check(out _));         // 只提醒一次

        longTask.AddModelCall(new TokenUsage(300, 10));
        Assert.Equal(BudgetVerdict.Stop, longTask.Check(out _));         // 到上限照样停（停下后宿主自动续跑）
        Assert.True(longTask.StoppedByTokens);
    }

    [Fact]
    public async Task TheLoopPassesTheLongTaskFlagToItsBudget()
    {
        // 每次调模型都报 400 tokens，上限 1000：第二次调用前到 80%，提醒附在工具结果后面
        var gateway = new UsageGateway(400,
            new ChatTurn { ToolCalls = new[] { new ToolCall("c1", "list_dir", System.Text.Json.JsonSerializer.Serialize(new { path = _dir })) } },
            new ChatTurn { ToolCalls = new[] { new ToolCall("c2", "list_dir", System.Text.Json.JsonSerializer.Serialize(new { path = _dir })) } },
            new ChatTurn { Content = "完成" });
        var ctx = new ToolContext
        {
            Policy = CommandPolicy.Default(),
            ConversationId = "c1",
            Workspace = _dir,
            Permission = PermissionMode.Workspace,
            Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.Sandbox] = new() { Value = false, Locked = true } }),
        };
        var loop = new AgentLoop(gateway, ToolRegistry.CreateDefault(), new NoConfirm(), options: new AgentOptions { MaxRunTokens = 1000, AutoContinues = true });
        await loop.RunAsync(new List<ChatMessage> { ChatMessage.User("看看") }, Scenes.Agent, ctx, new NullObserver(), true, CancellationToken.None);
        var reminded = gateway.Seen.SelectMany(m => m).Where(m => m.Role == ChatRole.Tool).Select(m => m.Content).FirstOrDefault(c => c.Contains("系统提醒"));
        Assert.NotNull(reminded);
        Assert.Contains("自动接着做", reminded);
        Assert.DoesNotContain("收尾", reminded);
    }

    private sealed class UsageGateway(int perCall, params ChatTurn[] turns) : IChatGateway
    {
        private readonly Queue<ChatTurn> _turns = new(turns);
        public List<List<ChatMessage>> Seen { get; } = new();
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Seen.Add(request.Messages.ToList());
            var t = _turns.Count > 0 ? _turns.Dequeue() : new ChatTurn { Content = "完成" };
            return Task.FromResult(new ChatTurn { Content = t.Content, ToolCalls = t.ToolCalls, Usage = new TokenUsage(perCall, 0) });
        }
    }

    private sealed class NoConfirm : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.Reject);
    }

    private sealed class NullObserver : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }

    [Fact]
    public void ReplanningOverAndOverGetsOneReminder()
    {
        var budget = new RunBudget { ReplanNudgeAt = 2 };
        budget.ObserveReplan();
        Assert.Equal(BudgetVerdict.Ok, budget.Check(out _));
        budget.ObserveReplan();
        Assert.Equal(BudgetVerdict.Nudge, budget.Check(out var note));
        Assert.Contains("计划已经改了 2 次", note);
        budget.ObserveReplan();
        Assert.Equal(BudgetVerdict.Ok, budget.Check(out _));
    }

    // ---------- 上下文：估算和构成 ----------

    [Fact]
    public void ToolDefinitionsAndRealUsageCountTowardsTheContextSize()
    {
        var manager = new ContextManager(new Gateway((_, _) => new ChatTurn()), "系统提示", contextLength: 131072);
        var history = new List<ChatMessage> { ChatMessage.System("系统提示"), ChatMessage.User("你好") };
        var bare = manager.Measure(history);

        manager.ToolTokens = 30_000;
        Assert.Equal(bare + 30_000, manager.Measure(history));

        // 模型说实际发了估算的两倍：之后的估算也按两倍算（压缩不会再一直「跳过」）
        manager.PrepareAsync(history, CancellationToken.None).GetAwaiter().GetResult();
        manager.Observe(new ChatTurn { Usage = new TokenUsage((bare + 30_000) * 2, 10) });
        Assert.InRange(manager.Measure(history), (bare + 30_000) * 2 - 1, (bare + 30_000) * 2 + 1);

        // 估多了往回调，但每次只走一半、最低 0.7（审计 C-06）：2.0 → (2.0 + 0.7) / 2 = 1.35
        manager.PrepareAsync(history, CancellationToken.None).GetAwaiter().GetResult();
        manager.Observe(new ChatTurn { Usage = new TokenUsage(10, 10) });
        Assert.InRange(manager.Measure(history), (int)((bare + 30_000) * 1.35) - 1, (int)((bare + 30_000) * 1.35) + 2);
    }

    [Fact]
    public void BreakdownShowsWhereTheInputGoes()
    {
        var history = new List<ChatMessage>
        {
            ChatMessage.System(new string('系', 400)),
            ChatMessage.User("整理一下报表"),
            ChatMessage.ToolResult(Call("read_file", "{}"), new string('x', 3000)),
        };
        var b = PromptBreakdown.Of(history, toolTokens: 1000);
        Assert.Equal(1000, b.Tools);
        Assert.True(b.ToolOutputs > b.Conversation);
        var text = b.Describe(4000);
        Assert.StartsWith("输入 4,000：", text);
        Assert.Contains("工具定义", text);
        Assert.Contains("工具输出", text);
    }

    [Fact]
    public async Task EveryModelCallInTheTraceSaysWhereItsInputWent()
    {
        var gateway = new Gateway((n, req) => n == 1
            ? Turn("list_dir", ListDir("."), tokens: 5000)
            : new ChatTurn { Content = "好了", Usage = new TokenUsage(5200, 20) });

        var result = await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject())
            .RunAsync(new List<ChatMessage> { ChatMessage.System("sys"), ChatMessage.User("看看") }, Scenes.Agent, Context(), new Observer(), true, CancellationToken.None);

        var models = result.Trace!.Steps.Where(s => s.Kind == "model").ToList();
        Assert.Equal(2, models.Count);
        Assert.StartsWith("输入 5,000：", models[0].Detail);
        Assert.Contains("工具定义", models[0].Detail);
    }
}
