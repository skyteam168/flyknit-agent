using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 G-03：回答读到一半断了，办事循环自动重新要一次，长任务不因一次网络抖动停下。</summary>
public class StreamRetryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-stream").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static GatewayException Broken() => new("与服务器的连接中断了，请重试") { IsNetworkError = true, MidStream = true };

    /// <summary>按第几次调用决定返回或抛错；记下每次有没有给流式输出。</summary>
    private sealed class Gateway(Func<int, ChatTurn> reply) : IChatGateway
    {
        public List<bool> Streamed { get; } = new();

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Streamed.Add(sink is not null);
            return Task.FromResult(reply(Streamed.Count));
        }
    }

    private sealed class Observer : IAgentObserver
    {
        public List<string> Notices { get; } = new();
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
        public void OnNotice(string text) => Notices.Add(text);
    }

    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private ChatTurn ListDir(int i)
    {
        var path = Path.Combine(_dir, $"d{i}");
        Directory.CreateDirectory(path);
        return new ChatTurn { ToolCalls = new[] { new ToolCall($"c{i}", "list_dir", System.Text.Json.JsonSerializer.Serialize(new { path })) } };
    }

    private async Task<(AgentRunResult Result, Observer Observer)> Run(Gateway gateway)
    {
        var observer = new Observer();
        var ctx = new ToolContext
        {
            Policy = CommandPolicy.Default(),
            ConversationId = "c1",
            Workspace = _dir,
            Permission = PermissionMode.Workspace,
            Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.Sandbox] = new() { Value = false } }),
        };
        var history = new List<ChatMessage> { ChatMessage.System("sys"), ChatMessage.User("看看目录") };
        var loop = new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Allow());
        var result = await loop.RunAsync(history, Scenes.Agent, ctx, observer, useTools: true, CancellationToken.None);
        return (result, observer);
    }

    [Fact]
    public async Task AnAnswerCutOffHalfwayIsRequestedAgainAndTheTaskCarriesOn()
    {
        var gateway = new Gateway(n => n switch
        {
            1 => ListDir(1),
            2 => throw Broken(),          // 第二步的回答读到一半断了
            3 => ListDir(2),              // 重新要到了
            _ => new ChatTurn { Content = "看完了" },
        });

        var (result, observer) = await Run(gateway);

        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Equal(new[] { true, true, false, true }, gateway.Streamed); // 重来的那次不流式输出（界面上已经有半段），出来后整条替换
        Assert.Contains(AgentLoop.StreamRetryNotice, observer.Notices);
        Assert.Equal(2, result.NewMessages.Count(m => m.Role == ChatRole.Tool)); // 两个工具都执行了、没有重复
    }

    [Fact]
    public async Task ASecondBreakInTheSameStepStillFails()
    {
        var gateway = new Gateway(n => n == 1 ? ListDir(1) : throw Broken());
        var (result, _) = await Run(gateway);
        Assert.Equal(AgentStopReason.Failed, result.StopReason);
        Assert.Equal(3, gateway.Streamed.Count); // 第一步 + 第二步断了一次 + 重来又断：不再试
    }

    [Fact]
    public async Task ErrorsBeforeTheAnswerStartedAreNotRetriedHere()
    {
        // 连不上、额度用完这类：网关自己按规则重试过了，这里不再重来
        var gateway = new Gateway(_ => throw new GatewayException("今日额度已用完", 429));
        var (result, observer) = await Run(gateway);
        Assert.Equal(AgentStopReason.Failed, result.StopReason);
        Assert.Single(gateway.Streamed);
        Assert.DoesNotContain(AgentLoop.StreamRetryNotice, observer.Notices);
    }

    [Fact]
    public async Task AtMostThreeRetriesPerRun()
    {
        // 每一步都先断一次：前三次都重来成功，第四次断就按失败结束
        var gateway = new Gateway(n => n % 2 == 1 ? throw Broken() : ListDir(n));
        var (result, observer) = await Run(gateway);
        Assert.Equal(AgentStopReason.Failed, result.StopReason);
        Assert.Equal(3, observer.Notices.Count(x => x == AgentLoop.StreamRetryNotice));
        Assert.Equal(3, result.NewMessages.Count(m => m.Role == ChatRole.Tool));
    }
}
