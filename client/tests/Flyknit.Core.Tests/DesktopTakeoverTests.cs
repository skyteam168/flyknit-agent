using Flyknit.Core.Desktop;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>员工一动鼠标就停（docs/computer-use.md 3.8）：AI 真动过手才算、AI 自己的输入不算、指给员工看时不算。</summary>
public class DesktopTakeoverTests
{
    private static readonly DesktopWindow Mes = new(501, "老 MES", "OldMES", 51);

    private sealed class Driver : IDesktopDriver
    {
        public List<string> Calls { get; } = new();
        public Func<Task>? DuringInput { get; set; }
        public DesktopSnapshot? Last { get; } = new(Mes, Array.Empty<DesktopElement>());
        public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DesktopWindow>>(new[] { Mes });
        public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Done("read");
        public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Input("click");
        public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Input("type");
        public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Input("key");
        public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Input("scroll");
        public Task<DesktopActionResult> PointAsync(int index, string text, CancellationToken ct) => Done("point");
        public Task<DesktopActionResult> ClickAtAsync(double x, double y, string label, CancellationToken ct) => Input("clickAt");
        public Task<DesktopActionResult> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> apps, CancellationToken ct) => Input("fill");

        private async Task<DesktopActionResult> Input(string what)
        {
            Calls.Add(what);
            if (DuringInput is { } during)
            {
                await during();
            }
            return DesktopActionResult.Done(Last);
        }

        private Task<DesktopActionResult> Done(string what)
        {
            Calls.Add(what);
            return Task.FromResult(DesktopActionResult.Done(Last));
        }
    }

    private long _now = 10_000;

    private DesktopTakeover Make(Driver d) => new(d, () => _now);

    [Fact]
    public async Task OnlyArmedAfterTheAiReallyActedAndPastTheGracePeriod()
    {
        var d = new Driver();
        var t = Make(d);
        await t.ReadAsync(0, CancellationToken.None);
        Assert.False(t.Armed);
        Assert.False(t.OnMouseMove(500, 0, injected: false, overSelf: false)); // 只读过窗口：员工随便动

        await t.ClickAsync(1, CancellationToken.None);
        Assert.Equal(new[] { "read", "click" }, d.Calls); // 原样转给里面的驱动
        Assert.True(t.HandsOn);
        Assert.False(t.Armed); // 刚点完：缓冲时间里不算（AI 自己移的光标）
        _now += DesktopTakeover.GraceMs;
        Assert.True(t.Armed);
        Assert.True(t.OnMouseMove(DesktopTakeover.MoveThreshold, 0, injected: false, overSelf: false));
    }

    [Fact]
    public async Task SmallJitterInjectedMovesAndMovesOverOurOwnWindowsDoNotCount()
    {
        var t = Make(new Driver());
        await t.TypeAsync(1, "x", false, CancellationToken.None);
        _now += 1000;
        Assert.False(t.OnMouseMove(30, 0, false, false));
        _now += DesktopTakeover.WindowMs + 1; // 隔了一会儿：前面的不累计
        Assert.False(t.OnMouseMove(30, 40, false, false)); // 50 像素
        Assert.False(t.OnMouseMove(500, 0, injected: true, overSelf: false)); // 程序发的
        Assert.False(t.OnMouseMove(500, 0, injected: false, overSelf: true)); // 在 FlyknitBuddy 自己的窗口上
        Assert.True(t.OnMouseMove(0, 40, false, false)); // 600ms 里累计 90 像素
    }

    [Fact]
    public async Task MovesWhileTheAiIsSendingInputDoNotCount()
    {
        var d = new Driver();
        var t = Make(d);
        bool? duringArmed = null;
        bool? duringMove = null;
        d.DuringInput = () =>
        {
            duringArmed = t.Armed;
            duringMove = t.OnMouseMove(500, 0, false, false);
            return Task.CompletedTask;
        };
        await t.ClickAtAsync(10, 10, "保存", CancellationToken.None);
        Assert.False(duringArmed);
        Assert.False(duringMove);
    }

    [Fact]
    public async Task MouseButtonPressTakesOverAtOnceUnlessOnOurWindowOrInjected()
    {
        var t = Make(new Driver());
        Assert.False(t.OnMouseDown(false, false)); // 还没动过手
        await t.KeyAsync(DesktopKeys.Parse("Tab", out _)!, CancellationToken.None);
        _now += 1000;
        Assert.False(t.OnMouseDown(injected: true, overSelf: false));
        Assert.False(t.OnMouseDown(injected: false, overSelf: true));
        Assert.True(t.OnMouseDown(false, false));
    }

    [Fact]
    public async Task PointingForTheEmployeeDisarmsUntilTheAiActsAgain()
    {
        var t = Make(new Driver());
        await t.ScrollAsync(0, "down", 1, CancellationToken.None);
        _now += 1000;
        Assert.True(t.Armed);
        await t.PointAsync(1, "点这里", CancellationToken.None);
        Assert.False(t.Armed);
        Assert.False(t.HandsOn); // 提示条改成「正在看，你可以照常操作」
        Assert.False(t.OnMouseMove(500, 0, false, false)); // 员工照着做

        await t.PointAtAsync(1, 1, "这里", CancellationToken.None);
        await t.FillSecretAsync(1, "secret", true, new[] { "oldmes" }, CancellationToken.None); // 代填密码也是 AI 在动手
        _now += 1000;
        Assert.True(t.Armed);
        t.Disarm(); // 员工接管、任务停了
        Assert.False(t.Armed);
    }
}
