using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 长任务模式：计划还没做完，模型只回一段话（「前几步做完了，要继续吗？」）就想收尾时，补一句「继续」接着做；
/// 它坚持只回文字、计划都做完了、普通任务、纯问答时照常结束。
/// </summary>
public class LongTaskKeepGoingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-keepgoing").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Script(params ChatTurn[] turns) : IChatGateway
    {
        private readonly Queue<ChatTurn> _turns = new(turns);
        public List<List<ChatMessage>> Seen { get; } = new();
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Seen.Add(request.Messages.ToList());
            return Task.FromResult(_turns.Count > 0 ? _turns.Dequeue() : new ChatTurn { Content = "都做完了" });
        }
    }

    private sealed class NoConfirm : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.Reject);
    }

    private sealed class Observer : IAgentObserver
    {
        public List<ChatMessage> Shown { get; } = new();
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
        public void OnInterjection(ChatMessage message) => Shown.Add(message);
    }

    private ToolContext Context() => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = _dir,
        Permission = PermissionMode.Workspace,
        Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.Sandbox] = new() { Value = false, Locked = true } }),
    };

    private static ChatTurn Plan(string id, params (string step, string status)[] steps) => new()
    {
        ToolCalls = new[] { new ToolCall(id, "update_plan", System.Text.Json.JsonSerializer.Serialize(new { steps = steps.Select(s => new { s.step, s.status }) })) },
    };

    private ChatTurn ListDir(string id) => new()
    {
        ToolCalls = new[] { new ToolCall(id, "list_dir", System.Text.Json.JsonSerializer.Serialize(new { path = _dir })) },
    };

    private async Task<(AgentRunResult result, Script gateway, Observer observer)> Run(int keepGoing, params ChatTurn[] turns)
    {
        var gateway = new Script(turns);
        var observer = new Observer();
        var loop = new AgentLoop(gateway, ToolRegistry.CreateDefault(), new NoConfirm(), options: new AgentOptions { KeepGoingNudges = keepGoing });
        var result = await loop.RunAsync(new List<ChatMessage> { ChatMessage.User("整理这三个文件") }, Scenes.Agent, Context(), observer, true, CancellationToken.None);
        return (result, gateway, observer);
    }

    [Fact]
    public async Task StoppingHalfwayToAskWhetherToContinueGetsAContinue()
    {
        var (result, gateway, observer) = await Run(LongTaskMode.KeepGoingNudges,
            Plan("p1", ("读文件", "in_progress"), ("整理", "pending"), ("写结果", "pending")),
            ListDir("l1"),
            new ChatTurn { Content = "第一步做完了，要继续吗？" },
            Plan("p2", ("读文件", "completed"), ("整理", "completed"), ("写结果", "completed")),
            new ChatTurn { Content = "三步都做完了" });

        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Equal(5, gateway.Seen.Count);
        var nudge = Assert.Single(observer.Shown);
        Assert.Equal(ChatRole.User, nudge.Role);
        Assert.Contains("还有 3 步没完成", nudge.Content);
        // 员工看得到那句「继续」；给模型的说明在 TurnContext 里（界面不显示）
        Assert.Contains("ask_user", nudge.TurnContext);
        Assert.Contains(gateway.Seen[3], m => m.Role == ChatRole.User && m.Content.StartsWith("继续"));
    }

    [Fact]
    public async Task IfItInsistsOnStoppingTheRunEnds()
    {
        var (result, gateway, observer) = await Run(LongTaskMode.KeepGoingNudges,
            Plan("p1", ("读文件", "completed"), ("问员工用哪个模板", "pending")),
            new ChatTurn { Content = "用 A 模板还是 B 模板？" },
            new ChatTurn { Content = "需要你选一个模板我才能接着做。" });

        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Equal(3, gateway.Seen.Count);
        Assert.Single(observer.Shown);
    }

    [Fact]
    public async Task AtMostThreeContinuesPerRun()
    {
        var turns = new List<ChatTurn> { Plan("p1", ("一", "pending"), ("二", "pending")) };
        for (var i = 0; i < 6; i++)
        {
            turns.Add(ListDir("l" + i));
            turns.Add(new ChatTurn { Content = $"做了一点（{i}），要继续吗？" });
        }
        var (result, _, observer) = await Run(LongTaskMode.KeepGoingNudges, turns.ToArray());

        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Equal(LongTaskMode.KeepGoingNudges, observer.Shown.Count);
    }

    [Fact]
    public async Task NormalTasksAndFinishedPlansStopAsBefore()
    {
        var (normal, _, normalObserver) = await Run(0,
            Plan("p1", ("一", "in_progress"), ("二", "pending")),
            new ChatTurn { Content = "做了第一步，要继续吗？" });
        Assert.Equal(AgentStopReason.Completed, normal.StopReason);
        Assert.Empty(normalObserver.Shown);

        var (done, _, doneObserver) = await Run(LongTaskMode.KeepGoingNudges,
            Plan("p1", ("一", "completed"), ("二", "completed")),
            new ChatTurn { Content = "都做完了" });
        Assert.Equal(AgentStopReason.Completed, done.StopReason);
        Assert.Empty(doneObserver.Shown);

        // 一个工具都没调过（纯问答）：不管
        var (chat, _, chatObserver) = await Run(LongTaskMode.KeepGoingNudges, new ChatTurn { Content = "你想让我先做哪一个？" });
        Assert.Empty(chatObserver.Shown);
    }

    [Fact]
    public void LongTaskRunsTurnItOnAndNormalRunsDont()
    {
        var security = new SecuritySettings(new Dictionary<string, SecurityItem>());
        Assert.Equal(LongTaskMode.KeepGoingNudges, RunAssembly.ForMainRun(new RunAssembly.MainRun { Security = security, LongTask = true }).KeepGoingNudges);
        Assert.Equal(0, RunAssembly.ForMainRun(new RunAssembly.MainRun { Security = security }).KeepGoingNudges);
    }
}
