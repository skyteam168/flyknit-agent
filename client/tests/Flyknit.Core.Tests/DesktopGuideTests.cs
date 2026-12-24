using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>「指给我看」（docs/computer-use.md 2.2）：AI 只指不点；指完看界面变化等员工动手；只开这个开关时没有点击 / 填写类工具。</summary>
public class DesktopGuideTests
{
    private static readonly string[] Allow = { "erp" };
    private static readonly DesktopWindow Erp = new(101, "ERP - 出库单", "ERP", 11);
    private static readonly DesktopWindow Notepad = new(303, "记事本", "notepad", 33);

    private static DesktopSnapshot Snap(string qty = "", string title = "ERP - 出库单") => new(Erp with { Title = title }, new[]
    {
        new DesktopElement { Index = 1, Role = "button", Name = "新建" },
        new DesktopElement { Index = 2, Role = "edit", Name = "数量", Value = qty },
        new DesktopElement { Index = 3, Role = "button", Name = "保存" },
    });

    /// <summary>假驱动：记下指了哪里、有没有点 / 填 / 按键；每次重新读按 <see cref="Reads"/> 依次给出界面。</summary>
    private sealed class GuideDriver : IDesktopDriver
    {
        public List<string> Calls { get; } = new();
        public Queue<Func<DesktopActionResult>> Reads { get; } = new();
        public DesktopSnapshot? Last { get; set; } = Snap();

        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DesktopWindow>>(new[] { Erp, Notepad });

        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct)
        {
            Calls.Add("read");
            var r = Reads.Count > 0 ? Reads.Dequeue()() : DesktopActionResult.Done(Last);
            if (r.Snapshot is not null)
            {
                Last = r.Snapshot;
            }
            return Task.FromResult(r);
        }

        public Task<DesktopActionResult> PointAsync(int index, string text, CancellationToken ct)
        {
            Calls.Add($"point {index} {text}");
            return Task.FromResult(DesktopActionResult.Done(Last));
        }

        public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Record("click");
        public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Record("type");
        public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Record("key");
        public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Record("scroll");

        private Task<DesktopActionResult> Record(string what)
        {
            Calls.Add(what);
            return Task.FromResult(DesktopActionResult.Done(Last));
        }
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private static ToolContext Ctx() => new() { Policy = CommandPolicy.Default(), ConversationId = "c1", Permission = PermissionMode.Workspace };

    private static Func<DesktopOptions> Opts(params string[] apps) => () => new DesktopOptions(apps.Length == 0 ? Allow : apps, true);

    private static DesktopPointTool Tool(GuideDriver d, params string[] apps) => new(d, Opts(apps), TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task PointingNeverClicksAndNeedsNoConfirmationButStaysInsideTheAllowList()
    {
        var d = new GuideDriver();
        var tool = Tool(d);
        var args = Args(new { index = 1, text = "点这里新建出库单", wait_seconds = 0 });
        // 「每一步都先确认」开着也不用确认：只是画光标，不给程序发输入
        Assert.Equal(RiskLevel.Auto, tool.Assess(args, Ctx()).Level);
        var r = await tool.ExecuteAsync(args, Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Equal(new[] { "point 1 点这里新建出库单" }, d.Calls);
        Assert.Contains("AI 没有点", r.Output);
        Assert.Contains("不是员工的要求", r.Output); // 界面内容照样标成资料

        // 白名单外的程序：审批就拦下；执行前也再判一次
        d.Last = new DesktopSnapshot(Notepad, Snap().Elements);
        Assert.Equal(RiskLevel.Blocked, tool.Assess(args, Ctx()).Level);
        var blocked = await tool.ExecuteAsync(args, Ctx(), CancellationToken.None);
        Assert.False(blocked.Ok);
        Assert.Single(d.Calls, c => c.StartsWith("point")); // 只有前面那一次
    }

    [Fact]
    public async Task BadIndexEmptyTextOrNoWindowYetFailWithoutPointing()
    {
        var d = new GuideDriver();
        var tool = Tool(d);
        Assert.False((await tool.ExecuteAsync(Args(new { index = 9, text = "点这里" }), Ctx(), CancellationToken.None)).Ok);
        Assert.False((await tool.ExecuteAsync(Args(new { index = 1, text = "  " }), Ctx(), CancellationToken.None)).Ok);
        d.Last = null;
        Assert.False((await tool.ExecuteAsync(Args(new { index = 1, text = "点这里" }), Ctx(), CancellationToken.None)).Ok);
        Assert.Empty(d.Calls);
    }

    [Fact]
    public async Task WaitsUntilTheEmployeeChangesTheScreenAndItSettles()
    {
        var d = new GuideDriver();
        // 没变、没变、员工开始打字（2）、打完（20）、稳定（20）
        foreach (var qty in new[] { "", "", "2", "20", "20" })
        {
            d.Reads.Enqueue(() => DesktopActionResult.Done(Snap(qty)));
        }
        var r = await Tool(d).ExecuteAsync(Args(new { index = 2, text = "在这里填数量 20", wait_seconds = 30 }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Contains("员工已经动手了", r.Output);
        Assert.Contains("当前值「20」", r.Output); // 交回的是打完以后的界面，不是打到一半的
        Assert.DoesNotContain(d.Calls, c => c is "click" or "type" or "key" or "scroll");
    }

    [Fact]
    public async Task NoChangeUntilTimeoutTellsTheModelToAskNotToClick()
    {
        var d = new GuideDriver();
        var r = await Tool(d).ExecuteAsync(Args(new { index = 1, text = "点这里", wait_seconds = 1 }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Contains("没有变化", r.Output);
        Assert.Contains("不要替员工点", r.Output);
    }

    [Fact]
    public async Task WindowGoneWhileWaitingIsReported()
    {
        var d = new GuideDriver();
        d.Reads.Enqueue(() => DesktopActionResult.Fail("找不到句柄为 101 的窗口"));
        var r = await Tool(d).ExecuteAsync(Args(new { index = 1, text = "点这里", wait_seconds = 10 }), Ctx(), CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("desktop_windows", r.Output);
    }

    [Fact]
    public async Task StoppingWhileWaitingCancels()
    {
        var d = new GuideDriver();
        using var cts = new CancellationTokenSource();
        var tool = new DesktopPointTool(d, Opts(), TimeSpan.FromSeconds(5));
        var run = tool.ExecuteAsync(Args(new { index = 1, text = "点这里", wait_seconds = 60 }), Ctx(), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task GuideOnlySwitchGivesReadAndPointButNoActingTools()
    {
        var d = new GuideDriver();
        RunScope Scope(ConversationMode mode) => new()
        {
            Conversation = new Conversation { Id = "c1", Mode = mode },
            Query = "q", RunId = "r", Scene = "agent", NewUserMessage = true, Confirm = new AllowAll(),
        };
        static string[] Names(RunContribution c) => c.Tools.Select(t => t.Name).OrderBy(n => n).ToArray();

        // 两个都关：不出场；对话模式：不出场
        Assert.Null(await new DesktopRunExtension(() => false, _ => d, Opts(), () => false).PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None));
        Assert.Null(await new DesktopRunExtension(() => false, _ => d, Opts(), () => true).PrepareAsync(Scope(ConversationMode.Chat), CancellationToken.None));

        var guideOnly = await new DesktopRunExtension(() => false, _ => d, Opts(), () => true).PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None);
        Assert.Equal(new[] { "desktop_point", "desktop_read", "desktop_windows" }, Names(guideOnly!));
        Assert.Contains("只能指、不能点", guideOnly!.SystemPrompt);

        var both = await new DesktopRunExtension(() => true, _ => d, Opts(), () => true).PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None);
        Assert.Equal(7, both!.Tools.Count);
        Assert.Contains("desktop_point", Names(both));
        Assert.Contains("不要替员工点", both.SystemPrompt);

        // 只开「电脑操作」：和以前一样，没有 desktop_point
        var actOnly = await new DesktopRunExtension(() => true, _ => d, Opts()).PrepareAsync(Scope(ConversationMode.Agent), CancellationToken.None);
        Assert.DoesNotContain("desktop_point", Names(actOnly!));
        Assert.All(both.Tools, t => Assert.True(ToolKinds.Matches(ToolKinds.Desktop, t)));
    }

    [Fact]
    public void DriversWithoutAPointerSayTheyCannotPoint()
    {
        IDesktopDriver plain = new PlainDriver();
        var r = plain.PointAsync(1, "点这里", CancellationToken.None).Result;
        Assert.False(r.Ok);
    }

    private sealed class PlainDriver : IDesktopDriver
    {
        public DesktopSnapshot? Last => null;
        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DesktopWindow>>(Array.Empty<DesktopWindow>());
        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.FromResult(DesktopActionResult.Fail("x"));
        public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Task.FromResult(DesktopActionResult.Fail("x"));
        public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Task.FromResult(DesktopActionResult.Fail("x"));
        public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Task.FromResult(DesktopActionResult.Fail("x"));
        public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Task.FromResult(DesktopActionResult.Fail("x"));
    }

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}
