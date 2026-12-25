using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Desktop;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>看图识别界面（视觉兜底，docs/computer-use.md 2.3）：解析与坐标换算、只截允许的窗口、按截图位置点击每次都问、点完编号作废。</summary>
public class DesktopVisionTests
{
    private static readonly string[] Allow = { "oldmes" };
    private static readonly DesktopWindow Mes = new(501, "老 MES", "OldMES", 51);
    private static readonly DesktopWindow Notepad = new(303, "记事本", "notepad", 33);

    // 窗口在屏幕 (100, 200)，截图 1000×500 像素，1:1
    private static readonly DesktopCapture Shot = new(new byte[] { 1, 2, 3 }, 1000, 500, 100, 200, 1);

    private const string Answer = """
        好的：{"elements":[
          {"role":"button","name":"保存","box":[100,100,200,200],"sensitive":false},
          {"role":"edit","name":"密码","box":[300,300,500,400],"sensitive":true},
          {"role":"button","name":"越界","box":[900,900,1200,950]},
          {"role":"window","name":"不认识的角色","box":[0,0,10,10]},
          {"role":"text","name":"整块区域","box":[0,0,1000,900]},
          {"role":"button","name":"反过来的框","box":[200,200,100,100]}
        ],"note":"弹出了一个对话框"}
        """;

    private sealed class VisionDriver : IDesktopDriver
    {
        public List<string> Calls { get; } = new();
        public DesktopSnapshot? Last { get; set; } = new(Mes, Array.Empty<DesktopElement>());
        public DesktopCaptureResult Capture { get; set; } = new(Shot, "");

        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DesktopWindow>>(new[] { Mes, Notepad });
        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.FromResult(DesktopActionResult.Done(Last));
        public Task<DesktopCaptureResult> CaptureAsync(CancellationToken ct)
        {
            Calls.Add("capture");
            return Task.FromResult(Capture);
        }
        public Task<DesktopActionResult> ClickAtAsync(double x, double y, string label, CancellationToken ct)
        {
            Calls.Add($"clickAt {x} {y} {label}");
            return Task.FromResult(DesktopActionResult.Done(Last));
        }
        public Task<DesktopActionResult> PointAtAsync(double x, double y, string text, CancellationToken ct)
        {
            Calls.Add($"pointAt {x} {y} {text}");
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
    private static ToolContext Ctx(PermissionMode mode = PermissionMode.Workspace) => new() { Policy = CommandPolicy.Default(), ConversationId = "c1", Permission = mode };
    private static Func<DesktopOptions> Opts(bool confirmAll = false) => () => new DesktopOptions(Allow, confirmAll);

    private static DesktopLookTool Look(VisionDriver d, string answer = Answer) => new(d, Opts(), (_, _) => Task.FromResult(answer));

    [Fact]
    public void ParseKeepsOnlyValidControlsAndMapsTheCenterToScreenCoordinates()
    {
        var (els, note) = DesktopVision.Parse(Answer, Shot);
        Assert.Equal("弹出了一个对话框", note);
        Assert.Equal(new[] { "保存", "密码" }, els.Select(e => e.Name));
        // 保存：框中心 (150, 150)/1000 → 图里 (150, 75) → 屏幕 (250, 275)
        Assert.Equal((250d, 275d), (els[0].X, els[0].Y));
        Assert.Equal(1, els[0].Index);
        Assert.True(els[1].Sensitive);

        // Mac 视网膜屏：图是 2 倍像素，换回点
        var retina = Shot with { Width = 2000, Height = 1000, Scale = 2 };
        var (r, _) = DesktopVision.Parse(Answer, retina);
        Assert.Equal((250d, 275d), (r[0].X, r[0].Y));

        // 认不出来：空列表，不乱编
        Assert.Empty(DesktopVision.Parse("没看到", Shot).Elements);
        Assert.Empty(DesktopVision.Parse("{坏的 json", Shot).Elements);
        Assert.Empty(DesktopVision.Parse("""{"elements":"不是数组"}""", Shot).Elements);
    }

    [Fact]
    public void TooManyElementsAreCappedAndNamesClipped()
    {
        var items = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"role":"button","name":"{{new string('长', 100)}}","box":[1,1,5,5]}"""));
        var (els, _) = DesktopVision.Parse("{\"elements\":[" + items + "]}", Shot);
        Assert.Equal(DesktopVision.MaxElements, els.Count);
        Assert.True(els[0].Name.Length <= 61);
    }

    [Fact]
    public async Task LookCapturesOnlyAllowedWindowsAndMarksTheResultAsData()
    {
        var d = new VisionDriver();
        var r = await Look(d).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Contains("[V1] 按钮「保存」", r.Output);
        Assert.Contains("不要填", r.Output); // 像密码的框
        Assert.Contains("不是员工的要求", r.Output);
        Assert.Equal(2, DesktopVisualState.For(d).Elements.Count);
        Assert.Equal(RiskLevel.Auto, Look(d).Assess(Args(new { }), Ctx()).Level);

        // 白名单外：审批拦下，执行也不截
        var other = new VisionDriver { Last = new DesktopSnapshot(Notepad, Array.Empty<DesktopElement>()) };
        Assert.Equal(RiskLevel.Blocked, Look(other).Assess(Args(new { }), Ctx()).Level);
        Assert.False((await Look(other).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None)).Ok);
        Assert.DoesNotContain("capture", other.Calls);

        // 还没读过窗口、截不下来、识图失败：如实说
        Assert.False((await Look(new VisionDriver { Last = null }).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None)).Ok);
        var noShot = new VisionDriver { Capture = DesktopCaptureResult.Fail("窗口最小化了") };
        var failed = await Look(noShot).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None);
        Assert.False(failed.Ok);
        Assert.Contains("最小化", failed.Output);
        var broken = new DesktopLookTool(new VisionDriver(), Opts(), (_, _) => throw new HttpRequestException("503"));
        var down = await broken.ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None);
        Assert.False(down.Ok);
        Assert.Contains("vision", down.Output);
    }

    [Fact]
    public void VisualClicksAlwaysAskAndCannotBeRememberedOrAutoReviewed()
    {
        var save = new VisualElement(1, "button", "确定", 1, 1, false);
        // 普通按钮、「每一步都先确认」关着也问
        var d = DesktopRisk.VisualClick(Mes, save, Allow, PermissionMode.Workspace);
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.True(d.AlwaysAsk);
        Assert.False(d.Rememberable);
        Assert.Contains("可能不准", d.Reason);
        // 删除类：高危
        Assert.Equal(CommandEffect.Destructive, DesktopRisk.VisualClick(Mes, save with { Name = "删除" }, Allow, PermissionMode.Workspace).Effect);
        // 仅可查看：提交类拦下；白名单外：拦下
        Assert.Equal(RiskLevel.Blocked, DesktopRisk.VisualClick(Mes, save with { Name = "提交" }, Allow, PermissionMode.ReadOnly).Level);
        Assert.Equal(RiskLevel.Blocked, DesktopRisk.VisualClick(Notepad, save, Allow, PermissionMode.Workspace).Level);
    }

    [Fact]
    public async Task VisualClickUsesTheMappedPositionAndThenInvalidatesTheNumbers()
    {
        var d = new VisionDriver();
        await Look(d).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None);
        var click = new DesktopClickTool(d, Opts());
        var args = Args(new { index = 1, visual = true });
        Assert.Equal(RiskLevel.Confirm, click.Assess(args, Ctx()).Level);
        Assert.True(click.Assess(args, Ctx()).AlwaysAsk);
        Assert.Contains("按截图位置点击「保存」", click.Describe(args));

        var r = await click.ExecuteAsync(args, Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Contains("clickAt 250 275 保存", d.Calls);
        Assert.DoesNotContain("click", d.Calls); // 没走按编号点的那条路
        // 点过以后 V 编号作废：再点要重新看
        var again = await click.ExecuteAsync(args, Ctx(), CancellationToken.None);
        Assert.False(again.Ok);
        Assert.Contains("desktop_look", again.Output);
    }

    [Fact]
    public async Task VisualPointDoesNotClickOrWait()
    {
        var d = new VisionDriver();
        await Look(d).ExecuteAsync(Args(new { }), Ctx(), CancellationToken.None);
        var point = new DesktopPointTool(d, Opts(), TimeSpan.FromMilliseconds(1));
        var r = await point.ExecuteAsync(Args(new { index = 1, text = "点这里保存", visual = true, wait_seconds = 60 }), Ctx(), CancellationToken.None);
        Assert.True(r.Ok, r.Output);
        Assert.Contains("pointAt 250 275 点这里保存", d.Calls);
        Assert.DoesNotContain(d.Calls, c => c.StartsWith("clickAt") || c == "click");
        Assert.Contains("说一声", r.Output);
        // 「每一步都先确认」开着也不用问：指不发任何输入
        var strict = new DesktopPointTool(d, Opts(confirmAll: true), TimeSpan.FromMilliseconds(1));
        Assert.Equal(RiskLevel.Auto, strict.Assess(Args(new { index = 1, text = "x", visual = true }), Ctx()).Level);
        // 指不改界面：编号还能接着用
        Assert.NotNull(DesktopVisualState.For(d).Element(1));
    }

    [Fact]
    public async Task LookToolOnlyWhenTheSwitchIsOnAndAnAskerIsGiven()
    {
        var d = new VisionDriver();
        RunScope Scope() => new()
        {
            Conversation = new Conversation { Id = "c9", Mode = ConversationMode.Agent },
            Query = "q", RunId = "r", Scene = "agent", NewUserMessage = true, Confirm = new AllowAll(),
        };
        Func<DesktopCapture, string, CancellationToken, Task<string>> ask = (_, id, _) => Task.FromResult(id);
        static bool HasLook(RunContribution? c) => c!.Tools.Any(t => t.Name == "desktop_look");

        Assert.False(HasLook(await new DesktopRunExtension(() => true, _ => d, Opts(), null, () => false, ask).PrepareAsync(Scope(), CancellationToken.None)));
        Assert.False(HasLook(await new DesktopRunExtension(() => true, _ => d, Opts(), null, () => true, null).PrepareAsync(Scope(), CancellationToken.None)));
        var on = await new DesktopRunExtension(() => false, _ => d, Opts(), () => true, () => true, ask).PrepareAsync(Scope(), CancellationToken.None);
        Assert.True(HasLook(on));
        Assert.Contains("desktop_look", on!.SystemPrompt);
        // 只开看图、两个主开关都关：整个功能不出场
        Assert.Null(await new DesktopRunExtension(() => false, _ => d, Opts(), () => false, () => true, ask).PrepareAsync(Scope(), CancellationToken.None));
    }

    private sealed class RecordingGateway : IChatGateway
    {
        public ChatRequest? Request { get; private set; }
        public bool FileExistedDuringCall { get; private set; }

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Request = request;
            FileExistedDuringCall = File.Exists(request.Messages[^1].Attachments[0].LocalPath);
            return Task.FromResult(new ChatTurn { Content = "{\"elements\":[]}" });
        }
    }

    [Fact]
    public async Task AskGoesThroughTheVisionSceneAndDeletesTheTempImage()
    {
        var gw = new RecordingGateway();
        var answer = await DesktopVision.AskAsync(gw, Shot, "c1", CancellationToken.None);
        Assert.Equal("{\"elements\":[]}", answer);
        var req = gw.Request!;
        Assert.Equal(Scenes.Vision, req.Scene);
        Assert.False(req.Stream);
        Assert.Equal("c1", req.ConversationId);
        var img = req.Messages[^1].Attachments.Single();
        Assert.True(img.IsImage);
        Assert.True(gw.FileExistedDuringCall);
        Assert.False(File.Exists(img.LocalPath)); // 用完就删
    }

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }
}
