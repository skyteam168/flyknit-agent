using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Desktop;

namespace Flyknit.Client.Services;

/// <summary>
/// 视觉兜底（docs/computer-use.md 2.3）：读不到控件的界面，用系统自带的 screencapture -l 只截这一个窗口（不带阴影、不出声），
/// 交给识图模型认控件；按认出的位置点 / 指。坐标是辅助功能接口的全局坐标（点）；视网膜屏截图是 2 倍像素，按比例换算。
/// 密码框在 macOS 上本来就只显示圆点，截图里看不到内容。
/// </summary>
public sealed partial class MacDesktopDriver
{
    public Task<DesktopCaptureResult> CaptureAsync(CancellationToken ct) => Task.Run(async () =>
    {
        DesktopWindow window;
        (CGPoint Position, CGSize Size)? bounds;
        lock (_gate)
        {
            if (Last is null)
            {
                return DesktopCaptureResult.Fail("还没有读过窗口：先用 desktop_read 读取");
            }
            window = Last.Window;
            bounds = Pooled(() => _windowElement == IntPtr.Zero ? null : Bounds(_windowElement));
        }
        if (bounds is not { } b || b.Size.Width < 10 || b.Size.Height < 10)
        {
            return DesktopCaptureResult.Fail("找不到这个窗口的位置（可能最小化或关了），请员工先把它打开");
        }
        if (!Flyknit.Client.Mac.MacScreenCapture.HasAccess())
        {
            return DesktopCaptureResult.Fail("还没有给 FlyknitBuddy「屏幕录制」权限，看不到窗口画面：请员工在「系统设置 → 隐私与安全性 → 屏幕录制」里打开");
        }
        _onAction(window);
        var path = Path.Combine(Path.GetTempPath(), $"flyknit-window-{Guid.NewGuid():N}.png");
        try
        {
            // 参数逐个传，不经过 shell；-l 窗口号（辅助功能给的就是系统窗口号），-o 不带阴影，-x 不出声
            var psi = new ProcessStartInfo("/usr/sbin/screencapture") { UseShellExecute = false };
            foreach (var arg in new[] { "-x", "-o", "-l", window.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture), path })
            {
                psi.ArgumentList.Add(arg);
            }
            using (var process = Process.Start(psi))
            {
                if (process is null)
                {
                    return DesktopCaptureResult.Fail("截图程序没有启动");
                }
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            if (!File.Exists(path))
            {
                return DesktopCaptureResult.Fail("这个窗口截不下来，看图认控件用不了");
            }
            var png = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (!PngSize(png, out var width, out var height))
            {
                return DesktopCaptureResult.Fail("截下来的图读不了");
            }
            return new DesktopCaptureResult(new DesktopCapture(png, width, height, b.Position.X, b.Position.Y, width / b.Size.Width), "");
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }, ct);

    public Task<DesktopActionResult> ClickAtAsync(double x, double y, string label, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
            }
            if (Inside(x, y) is { } outside)
            {
                return DesktopActionResult.Fail(outside, last);
            }
            _onAction(last.Window);
            Activate(last.Window);
            if (DesktopInputGuard.BeforeKeys(last.Window, FocusNow(last.Window, IntPtr.Zero)) is { } notFront)
            {
                return DesktopActionResult.Fail(notFront, last);
            }
            var point = new CGPoint { X = x, Y = y };
            // 落点上的是不是目标程序（被别的窗口盖住时，点下去就点到别人身上了）
            if (OwnerAt(point) != last.Window.ProcessId)
            {
                return DesktopActionResult.Fail("这个位置被别的窗口挡住了，没有点。请员工把窗口挪到最前面，再 desktop_look", last);
            }
            _onPoint?.Invoke(x, y, "click", label);
            Thread.Sleep(380);
            ct.ThrowIfCancellationRequested();
            MouseClick(point);
            return After(last.Window);
        }
    }), ct);

    public Task<DesktopActionResult> PointAtAsync(double x, double y, string text, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
            }
            if (_onPoint is null)
            {
                return DesktopActionResult.Fail("这台电脑还不能「指给你看」");
            }
            if (Inside(x, y) is { } outside)
            {
                return DesktopActionResult.Fail(outside, last);
            }
            _onAction(last.Window);
            _onPoint(x, y, "guide", text);
            return DesktopActionResult.Done(last);
        }
    }), ct);

    /// <summary>看图认的位置必须在窗口里面（模型认错、窗口挪了都会跑到外面去）。调用方持有 _gate。</summary>
    private string? Inside(double x, double y)
    {
        if (_windowElement == IntPtr.Zero || Bounds(_windowElement) is not { } b)
        {
            return "找不到这个窗口（可能已经关了），请重新 desktop_windows";
        }
        return x >= b.Position.X && x < b.Position.X + b.Size.Width && y >= b.Position.Y && y < b.Position.Y + b.Size.Height
            ? null
            : "这个位置已经不在窗口里了（窗口可能挪动过），没有操作。请重新 desktop_look";
    }

    /// <summary>PNG 文件头里的宽高（IHDR，第 16～23 字节，大端）。</summary>
    internal static bool PngSize(byte[] png, out int width, out int height)
    {
        width = height = 0;
        if (png.Length < 24 || png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
        {
            return false;
        }
        width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return width > 0 && height > 0;
    }
}
