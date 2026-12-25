using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Desktop;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Flyknit.Core.Voice;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>「一句话办」的本机快捷命令（docs/voice-chat.md 第三期）：认得准、认不准就交给模型、照样过确认。</summary>
public class VoiceQuickCommandTests
{
    private static readonly DesktopWindow Mes = new(501, "老 MES", "OldMES", 51);

    private static DesktopSnapshot Snap(params DesktopElement[] els) => new(Mes, els);

    private static DesktopElement El(int i, string name, bool enabled = true, bool password = false) =>
        new() { Index = i, Role = "button", Name = name, Enabled = enabled, IsPassword = password };

    [Theory]
    [InlineData("打开 ERP", QuickCommandKind.Open, "erp", "zh")]
    [InlineData("帮我打开记事本吧。", QuickCommandKind.Open, "记事本", "zh")]
    [InlineData("点保存", QuickCommandKind.Click, "保存", "zh")]
    [InlineData("点击确定按钮", QuickCommandKind.Click, "确定", "zh")]
    [InlineData("往下翻", QuickCommandKind.Scroll, "down", "zh")]
    [InlineData("上一页", QuickCommandKind.Scroll, "up", "zh")]
    [InlineData("Mở Excel", QuickCommandKind.Open, "excel", "vi")]
    [InlineData("bấm nút Lưu", QuickCommandKind.Click, "lưu", "vi")]
    [InlineData("cuộn xuống", QuickCommandKind.Scroll, "down", "vi")]
    [InlineData("Open Outlook", QuickCommandKind.Open, "outlook", "en")]
    [InlineData("click Save", QuickCommandKind.Click, "save", "en")]
    [InlineData("Scroll up.", QuickCommandKind.Scroll, "up", "en")]
    public void RecognizesShortCommandsInThreeLanguages(string said, QuickCommandKind kind, string target, string language)
    {
        var c = QuickCommands.Parse(said);
        Assert.NotNull(c);
        Assert.Equal(kind, c!.Kind);
        Assert.Equal(target, c.Target);
        Assert.Equal(language, c.Language);
    }

    [Theory]
    [InlineData("打开 ERP 然后把今天的订单导出来")]
    [InlineData("点保存再关掉")]
    [InlineData("open excel and make a chart")]
    [InlineData("mở excel rồi lưu lại")]
    [InlineData("帮我看看今天的订单")]
    [InlineData("把这个表格整理一下发给王经理看看谢谢")]
    [InlineData("点")]
    [InlineData("")]
    [InlineData(null)]
    public void LeavesEverythingElseToTheModel(string? said) => Assert.Null(QuickCommands.Parse(said));

    [Fact]
    public void ClickNeedsExactlyOneEnabledNonPasswordControlWithThatName()
    {
        var save = QuickCommands.Parse("点保存")!;
        var call = QuickCommands.ToCall(save, Snap(El(3, "保存"), El(4, "另存为")));
        Assert.Equal("desktop_click", call!.Name);
        Assert.Equal(3, JsonDocument.Parse(call.ArgumentsJson).RootElement.GetProperty("index").GetInt32());

        Assert.Null(QuickCommands.ToCall(save, Snap(El(3, "保存"), El(9, "保存")))); // 两个：交给模型
        Assert.Null(QuickCommands.ToCall(save, Snap(El(3, "保存", enabled: false))));
        Assert.Null(QuickCommands.ToCall(save, Snap(El(3, "保存", password: true))));
        Assert.Null(QuickCommands.ToCall(save, Snap(El(3, "保存文件")))); // 不是正好这个名字
        Assert.Null(QuickCommands.ToCall(save, null)); // 还没读过窗口

        // 打开程序不需要窗口；滚动要读过窗口
        Assert.Equal("open_app", QuickCommands.ToCall(QuickCommands.Parse("打开 ERP")!, null)!.Name);
        Assert.Null(QuickCommands.ToCall(QuickCommands.Parse("往下翻")!, null));
        Assert.Equal("desktop_scroll", QuickCommands.ToCall(QuickCommands.Parse("往下翻")!, Snap())!.Name);
    }

    private sealed class ModelGateway : IChatGateway
    {
        public int Calls { get; private set; }
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ChatTurn { Content = "模型的回答" });
        }
    }

    private static ChatRequest Request(params string[] tools) => Request(new List<ChatMessage> { ChatMessage.User("点保存") }, tools);

    private static ChatRequest Request(List<ChatMessage> messages, params string[] tools) => new()
    {
        Scene = "agent",
        Messages = messages,
        Tools = new JsonArray(tools.Select(t => (JsonNode)new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = t } }).ToArray()),
    };

    [Fact]
    public async Task GatewayAnswersWithTheCallThenAFixedLineOnlyWhenTheToolSucceeded()
    {
        var model = new ModelGateway();
        var g = new QuickCommandGateway(model, QuickCommands.Parse("点保存")!, () => Snap(El(3, "保存")));
        var first = await g.CompleteAsync(Request("desktop_click"), null, CancellationToken.None);
        var call = Assert.Single(first.ToolCalls);
        Assert.Equal(0, model.Calls);

        var req = Request(new List<ChatMessage>
        {
            ChatMessage.User("点保存"),
            ChatMessage.Assistant("", new[] { call }),
            new() { Role = ChatRole.Tool, ToolCallId = call.Id, ToolName = call.Name, Content = "已点击", Failed = false },
        }, "desktop_click");
        var second = await g.CompleteAsync(req, null, CancellationToken.None);
        Assert.Equal("好了，点了「保存」。", second.Content);
        Assert.Equal(0, model.Calls);
        Assert.True(g.Used);

        // 没做成（拦下 / 员工拒绝 / 出错）：交给模型
        var failed = new QuickCommandGateway(model, QuickCommands.Parse("点保存")!, () => Snap(El(3, "保存")));
        var f1 = await failed.CompleteAsync(Request("desktop_click"), null, CancellationToken.None);
        var req2 = Request(new List<ChatMessage>
        {
            new() { Role = ChatRole.Tool, ToolCallId = f1.ToolCalls[0].Id, Content = "员工拒绝了", Failed = true },
        }, "desktop_click");
        Assert.Equal("模型的回答", (await failed.CompleteAsync(req2, null, CancellationToken.None)).Content);
        Assert.Equal(1, model.Calls);

        // 这一轮没有这个工具（没开电脑操作）：第一次就交给模型
        var missing = new QuickCommandGateway(model, QuickCommands.Parse("点保存")!, () => Snap(El(3, "保存")));
        Assert.Equal("模型的回答", (await missing.CompleteAsync(Request("read_file"), null, CancellationToken.None)).Content);
        Assert.False(missing.Used);
    }

    private sealed class ClickDriver : IDesktopDriver
    {
        public List<int> Clicked { get; } = new();
        public DesktopSnapshot? Last { get; } = Snap(El(3, "保存"));
        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DesktopWindow>>(new[] { Mes });
        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct)
        {
            Clicked.Add(index);
            return Task.FromResult(DesktopActionResult.Done(Last));
        }
        public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
    }

    private sealed class FixedConfirm : IConfirmationHandler
    {
        private readonly ConfirmChoice _choice;
        public int Asked { get; private set; }
        public FixedConfirm(ConfirmChoice choice) => _choice = choice;
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(_choice);
        }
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

    private static async Task<(AgentRunResult Result, ClickDriver Driver, FixedConfirm Confirm, ModelGateway Model)> RunClick(ConfirmChoice choice)
    {
        var driver = new ClickDriver();
        var tools = new ToolRegistry();
        // 「每一步都先确认」开着：点保存要问员工
        tools.Add(new DesktopClickTool(driver, () => new DesktopOptions(new[] { "oldmes" }, true)));
        var model = new ModelGateway();
        var confirm = new FixedConfirm(choice);
        var gateway = new QuickCommandGateway(model, QuickCommands.Parse("点保存")!, () => driver.Last);
        var history = new List<ChatMessage> { ChatMessage.System("s"), ChatMessage.User("点保存") };
        var ctx = new ToolContext { Policy = CommandPolicy.Default(), ConversationId = "c1", Permission = PermissionMode.Workspace };
        var result = await new AgentLoop(gateway, tools, confirm).RunAsync(history, "agent", ctx, new NullObserver(), useTools: true, CancellationToken.None);
        return (result, driver, confirm, model);
    }

    [Fact]
    public async Task ThroughTheRealLoopTheQuickClickIsStillConfirmedAndAudited()
    {
        var (result, driver, confirm, model) = await RunClick(ConfirmChoice.AllowOnce);
        Assert.Equal(1, confirm.Asked);          // 照样问了员工
        Assert.Equal(new[] { 3 }, driver.Clicked);
        Assert.Equal(0, model.Calls);            // 一次模型都没问
        Assert.Equal("好了，点了「保存」。", result.NewMessages.Last(m => m.Role == ChatRole.Assistant).Content);
        Assert.False(result.NewMessages.Single(m => m.Role == ChatRole.Tool).Failed);
    }

    [Fact]
    public async Task WhenTheEmployeeSaysNoNothingIsClickedAndTheModelTakesOver()
    {
        var (result, driver, confirm, model) = await RunClick(ConfirmChoice.Reject);
        Assert.Equal(1, confirm.Asked);
        Assert.Empty(driver.Clicked);
        Assert.Equal(1, model.Calls);
        Assert.True(result.NewMessages.Single(m => m.Role == ChatRole.Tool).Failed);
        Assert.Equal("模型的回答", result.NewMessages.Last(m => m.Role == ChatRole.Assistant).Content);
    }

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    [Fact]
    public async Task ExtensionOnlyForTheVoiceConversationsNewSentenceInAgentMode()
    {
        RunScope Scope(string id = "v1", ConversationMode mode = ConversationMode.Agent, string query = "点保存", bool fresh = true, bool unattended = false) => new()
        {
            Conversation = new Conversation { Id = id, Mode = mode },
            Query = query, RunId = "r", Scene = "agent", NewUserMessage = fresh, Unattended = unattended, Confirm = new AllowAll(),
        };
        var ext = new VoiceQuickCommandExtension(() => "v1", _ => new ClickDriver());
        Assert.NotNull((await ext.PrepareAsync(Scope(), CancellationToken.None))?.WrapGateway);
        Assert.Null(await ext.PrepareAsync(Scope(id: "other"), CancellationToken.None));
        Assert.Null(await ext.PrepareAsync(Scope(mode: ConversationMode.Chat), CancellationToken.None));
        Assert.Null(await ext.PrepareAsync(Scope(query: "帮我把订单导出来"), CancellationToken.None));
        Assert.Null(await ext.PrepareAsync(Scope(fresh: false), CancellationToken.None));
        Assert.Null(await ext.PrepareAsync(Scope(unattended: true), CancellationToken.None));
        Assert.Null(await new VoiceQuickCommandExtension(() => null, _ => null).PrepareAsync(Scope(), CancellationToken.None));
    }

    private sealed class Wrap : IRunExtension<RunScope>
    {
        private readonly string _id;
        private readonly List<string> _order;
        public Wrap(string id, List<string> order) { _id = id; _order = order; }
        public string Id => _id;
        public bool InChat => true;
        public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct) =>
            ValueTask.FromResult<RunContribution?>(new RunContribution { SystemPrompt = _id, WrapGateway = g => { _order.Add(_id); return g; } });
    }

    [Fact]
    public async Task GatewayWrappersComposeInOrderAndAreDroppedInChatMode()
    {
        RunScope Scope(ConversationMode mode) => new()
        {
            Conversation = new Conversation { Id = "c", Mode = mode },
            Query = "q", RunId = "r", Scene = "agent", NewUserMessage = true, Confirm = new AllowAll(),
        };
        var order = new List<string>();
        var pipeline = new RunExtensionPipeline<RunScope>(new IRunExtension<RunScope>[] { new Wrap("a", order), new Wrap("b", order) });
        var model = new ModelGateway();
        using (var agent = await pipeline.PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None))
        {
            agent.WrapGateway(model);
            Assert.Equal(new[] { "a", "b" }, order);
        }
        order.Clear();
        using var chat = await pipeline.PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None, chat: true);
        Assert.Same(model, chat.WrapGateway(model)); // 对话模式没有工具：网关包装也不要
        Assert.Empty(order);
    }
}
