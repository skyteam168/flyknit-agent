using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Flyknit.Client.Windows;
using Flyknit.Core.Images;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Flyknit.Client.Services;

/// <summary>
/// render_image 的宿主实现（docs/image-generation.md）：在一个看不见的 WebView2 里打开 AI 写的 HTML，截成 PNG。
/// - 拦下所有网络请求（外部图片、字体、脚本、fetch 一律 403）：AI 写的页面不能借渲染把东西发出去，也不会去拉外网资源；
/// - 不弹窗、不下载、不开新窗口、权限一律拒绝；
/// - 按内容算高度，短图截 2 倍清晰度，太长截 1 倍，超过 16000 像素就算画不了；
/// - 一次只画一张（排队），画完回到空白页。
/// 截图用的是和「分享图片」同一套 DevTools 协议调用。
/// </summary>
public sealed class HtmlImageRenderer : IHtmlImageRenderer
{
    private const int MaxPixels = 16000;
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Window? _window;
    private WebView2? _web;

    public async Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct)
    {
        if (Application.Current is not { } app)
        {
            return null;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await app.Dispatcher.InvokeAsync(() => RenderOnUiAsync(html, width, ct)).Task.Unwrap().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]?> RenderOnUiAsync(string html, int width, CancellationToken ct)
    {
        try
        {
            var core = await EnsureAsync();
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult(e.IsSuccess);
            core.NavigationCompleted += Done;
            try
            {
                await SetMetricsAsync(core, width, 800, 1);
                core.NavigateToString(html);
                var finished = await Task.WhenAny(loaded.Task, Task.Delay(LoadTimeout, ct));
                if (finished != loaded.Task)
                {
                    Log.Warn("排版成图：页面加载超时");
                    return null;
                }
            }
            finally
            {
                core.NavigationCompleted -= Done;
            }
            await Task.Delay(300, ct); // 等字体、布局稳定
            var heightJson = await core.ExecuteScriptAsync(
                "Math.ceil(Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0))");
            var height = int.TryParse(heightJson, out var h) ? Math.Max(1, h) : 0;
            if (height == 0 || height > MaxPixels)
            {
                Log.Warn($"排版成图：页面高度 {height}，画不了");
                return null;
            }
            var scale = height * 2 <= MaxPixels && width * 2 <= 4800 ? 2 : 1;
            await SetMetricsAsync(core, width, height, scale);
            var shot = JsonSerializer.Serialize(new
            {
                format = "png",
                captureBeyondViewport = true,
                clip = new { x = 0, y = 0, width, height, scale = 1 },
            });
            var json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", shot);
            using var doc = JsonDocument.Parse(json);
            return Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString() ?? "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Log.Warn("排版成图失败", ex);
            return null;
        }
        finally
        {
            try
            {
                _web?.CoreWebView2?.Navigate("about:blank");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn("排版成图：回到空白页失败", ex);
            }
        }
    }

    private static Task SetMetricsAsync(CoreWebView2 core, int width, int height, double scale) =>
        core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride",
            JsonSerializer.Serialize(new { width, height, deviceScaleFactor = scale, mobile = false }));

    private async Task<CoreWebView2> EnsureAsync()
    {
        if (_web?.CoreWebView2 is { } ready)
        {
            return ready;
        }
        _web = new WebView2();
        // 放在屏幕外、不进任务栏、不抢焦点；窗口大小不影响截图（截图尺寸由 DevTools 设定）
        _window = new Window
        {
            Title = "FlyknitBuddy 排版",
            Width = 400,
            Height = 300,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Content = _web,
        };
        _window.Show();
        var env = await SharedWebView.EnvironmentAsync();
        await _web.EnsureCoreWebView2Async(env);
        var core = _web.CoreWebView2!;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        // 所有网络请求一律拦下：页面只能用写在 HTML 里的东西
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            var uri = e.Request.Uri ?? "";
            if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
            }
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        return core;
    }
}
