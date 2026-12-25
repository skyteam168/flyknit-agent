using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Flyknit.Core.Desktop;

namespace Flyknit.Client.Services;

/// <summary>
/// 视觉兜底（docs/computer-use.md 2.3）：读不到控件的自绘界面，截下这一个窗口（PrintWindow，只画这个窗口自己的内容，
/// 盖在上面的别的窗口不会进图），交给识图模型认控件；按认出的位置点 / 指。坐标都是物理像素（和 UIA 一致）。
/// </summary>
public sealed partial class UiaDesktopDriver
{
    public Task<DesktopCaptureResult> CaptureAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopCaptureResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        var window = Last.Window;
        var h = new IntPtr(window.Handle);
        if (window.Elevated)
        {
            return DesktopCaptureResult.Fail(DesktopInputGuard.ElevatedMessage(window));
        }
        if (IsIconic(h))
        {
            return DesktopCaptureResult.Fail("窗口最小化了，看不到界面：请员工先把它打开");
        }
        if (!GetWindowRect(h, out var rect) || rect.Right - rect.Left < 10 || rect.Bottom - rect.Top < 10)
        {
            return DesktopCaptureResult.Fail("找不到这个窗口的位置（可能已经关了），请重新 desktop_windows");
        }
        _onAction(window);
        ct.ThrowIfCancellationRequested();
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        try
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                var hdc = g.GetHdc();
                bool ok;
                try
                {
                    ok = PrintWindow(h, hdc, 2 /* PW_RENDERFULLCONTENT */);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
                if (!ok)
                {
                    return DesktopCaptureResult.Fail("这个窗口截不下来（程序不支持），看图认控件用不了");
                }
                MaskPasswords(g, rect);
            }
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            return new DesktopCaptureResult(new DesktopCapture(png.ToArray(), width, height, rect.Left, rect.Top, 1), "");
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
        {
            return DesktopCaptureResult.Fail($"截图没成功：{ex.Message}");
        }
    }, ct);

    /// <summary>上一次读到的密码框（UIA 认得出的）在本机涂黑：图里看不到里面的字，也不会上传。</summary>
    private void MaskPasswords(Graphics g, RECT window)
    {
        if (Last is null)
        {
            return;
        }
        foreach (var e in Last.Elements)
        {
            if (!e.IsPassword)
            {
                continue;
            }
            AutomationElement? el;
            lock (_gate)
            {
                _map.TryGetValue(e.Index, out el);
            }
            try
            {
                var r = el?.Current.BoundingRectangle;
                if (r is { IsEmpty: false } box && !double.IsInfinity(box.Width))
                {
                    g.FillRectangle(Brushes.Black, (float)(box.Left - window.Left), (float)(box.Top - window.Top), (float)box.Width, (float)box.Height);
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
            {
            }
        }
    }

    public Task<DesktopActionResult> ClickAtAsync(double x, double y, string label, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        var window = Last.Window;
        if (Inside(window, x, y) is { } outside)
        {
            return DesktopActionResult.Fail(outside, Last);
        }
        _onAction(window);
        if (!Foreground(window.Handle))
        {
            return DesktopActionResult.Fail("没能切到这个窗口（可能已经关了或被别的窗口挡住），请重新 desktop_look", Last);
        }
        ct.ThrowIfCancellationRequested();
        var px = (int)Math.Round(x);
        var py = (int)Math.Round(y);
        // 落点上的是不是目标程序（被别的窗口盖住时，点下去就点到别人身上了）
        var hit = WindowFromPoint(new POINT { X = px, Y = py });
        GetWindowThreadProcessId(hit, out var hitPid);
        if (hit == IntPtr.Zero || hitPid != window.ProcessId)
        {
            return DesktopActionResult.Fail("这个位置被别的窗口挡住了，没有点。请员工把窗口挪到最前面，再 desktop_look", Last);
        }
        _onPoint?.Invoke(px, py, "click", label);
        Thread.Sleep(380);
        ct.ThrowIfCancellationRequested();
        if (!Mouse.Click(px, py))
        {
            return DesktopActionResult.Fail("Windows 拦下了这次点击（可能只做了一半），请重新 desktop_look 看看", Last);
        }
        return After(window);
    }, ct);

    public Task<DesktopActionResult> PointAtAsync(double x, double y, string text, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        if (_onPoint is null)
        {
            return DesktopActionResult.Fail("这台电脑还不能「指给你看」");
        }
        if (Inside(Last.Window, x, y) is { } outside)
        {
            return DesktopActionResult.Fail(outside, Last);
        }
        _onAction(Last.Window);
        _onPoint((int)Math.Round(x), (int)Math.Round(y), "guide", text);
        return DesktopActionResult.Done(Last);
    }, ct);

    /// <summary>看图认的位置必须在窗口里面（模型认错、窗口挪了都会跑到外面去）。返回问题，null = 在里面。</summary>
    private static string? Inside(DesktopWindow window, double x, double y)
    {
        if (!GetWindowRect(new IntPtr(window.Handle), out var r))
        {
            return "找不到这个窗口（可能已经关了），请重新 desktop_windows";
        }
        return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom
            ? null
            : "这个位置已经不在窗口里了（窗口可能挪动过），没有操作。请重新 desktop_look";
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
