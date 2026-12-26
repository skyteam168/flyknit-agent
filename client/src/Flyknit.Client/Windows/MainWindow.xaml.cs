using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Flyknit.Client.Bridge;
using Flyknit.Client.Services;
using Microsoft.Web.WebView2.Core;

namespace Flyknit.Client.Windows;

public partial class MainWindow : Window, IWindowActions
{
    internal const string VirtualHost = "app.flyknit.local";

    private readonly AgentHost _host;
    private readonly AppSettings _settings;
    private bool _allowClose;

    public WebBridge? Bridge { get; private set; }

    /// <summary>界面语言变化（托盘菜单等原生界面需要同步）。</summary>
    public event Action<string>? UiLanguageChanged;

    public MainWindow(AgentHost host, AppSettings settings)
    {
        InitializeComponent();
        LoadingTitle.Text = NativeStrings.T("loading.title");
        LoadingSubtitle.Text = NativeStrings.T("loading.subtitle");
        RestartButton.Content = NativeStrings.T("error.restart");
        _host = host;
        _settings = settings;
        ApplyBackground(settings.WindowBackground);
        Width = Math.Max(MinWidth, settings.WindowWidth);
        Height = Math.Max(MinHeight, settings.WindowHeight);
        PlaceNearTray();
        Loaded += async (_, _) =>
        {
            try
            {
                await InitWebAsync();
            }
            catch (Exception ex)
            {
                // 任何初始化异常都显示在窗口里，避免只看到空白
                Log.Error($"WebView2 初始化失败（运行时 {WebViewCompat.SafeVersion()}）", ex);
                ShowError(WebViewCompat.FailureMessage(ex, "界面加载失败："));
            }
        };
        SourceInitialized += (_, _) =>
        {
            // 无边框窗口最大化时按显示器工作区计算大小：不盖住任务栏，也不溢出屏幕边缘
            var handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(WndProc);
            // WindowStyle=None 会去掉标题栏样式，Windows 就不给这种窗口播放最小化/还原动画（缩进任务栏、从图标里放出来）。
            // 把标题栏和最小化/最大化按钮的样式补回去：WindowChrome 已经把整个窗口当作客户区，补回来也不会画出系统标题栏。
            var style = GetWindowLong(handle, GwlStyle);
            SetWindowLong(handle, GwlStyle, style | WsCaption | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
            UseSystemCorners(handle);
        };
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized && !_prewarming)
            {
                _settings.WindowMaximized = WindowState == WindowState.Maximized;
            }
            Bridge?.Post(new { type = "window.state", maximized = WindowState == WindowState.Maximized });
            FitMaximized();
        };
        SizeChanged += (_, _) =>
        {
            FitMaximized(); // 最大化着换了显示器 / 分辨率：重新量一次
            // 对话浮窗的小尺寸不记：下次正常打开还是原来的大小
            if (WindowState == WindowState.Normal && !_compact)
            {
                _settings.WindowWidth = ActualWidth;
                _settings.WindowHeight = ActualHeight;
            }
        };
    }

    private async Task InitWebAsync()
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // 和登录窗口共用同一个环境（同一个数据目录只能有一套启动参数，见 SharedWebView）
            var env = await SharedWebView.EnvironmentAsync();
            Log.Info($"WebView2 环境就绪，耗时 {watch.ElapsedMilliseconds} ms（运行时 {env.BrowserVersionString}）");
            await Web.EnsureCoreWebView2Async(env);
            Log.Info($"WebView2 控件就绪，累计 {watch.ElapsedMilliseconds} ms");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowError(NativeStrings.T("error.webview"));
            Web.Visibility = Visibility.Collapsed;
            return;
        }

        var core = Web.CoreWebView2;
        var settings = core.Settings;
        // 支持网页中的 app-region: drag；运行时太旧时降级成宿主拖动（见 WebViewCompat）
        await WebViewCompat.EnableDragRegionsAsync(core);
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        WebViewCompat.TrySet(() => settings.IsPasswordAutosaveEnabled = false, nameof(settings.IsPasswordAutosaveEnabled));
        WebViewCompat.TrySet(() => settings.IsGeneralAutofillEnabled = false, nameof(settings.IsGeneralAutofillEnabled));
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
        WebViewCompat.TrySet(() => settings.AreBrowserAcceleratorKeysEnabled = false, nameof(settings.AreBrowserAcceleratorKeysEnabled));
#endif

        // 外部链接用系统浏览器打开
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternal(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith($"https://{VirtualHost}/", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                OpenExternal(e.Uri);
            }
        };

        Bridge = new WebBridge(core, Dispatcher, _host, _settings, this);

        core.NavigationCompleted += (_, e) =>
        {
            _pageReady.TrySetResult(e.IsSuccess);
            RevealWeb();
            Log.Info($"页面加载完成：成功={e.IsSuccess} 状态={e.WebErrorStatus} HTTP={e.HttpStatusCode}");
            // 卡死后自动重新加载时，被顶掉的那次导航会以「已取消」结束，不是真的加载失败
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                ShowError($"页面加载失败：{e.WebErrorStatus}（HTTP {e.HttpStatusCode}）。请确认已在 client\\web 执行 npm run build。");
            }
        };
        core.ProcessFailed += (_, e) => OnProcessFailed(e);
        core.WebResourceResponseReceived += (_, e) =>
        {
            if (e.Response.StatusCode >= 400)
            {
                Log.Warn($"资源加载失败：{e.Request.Uri} → HTTP {e.Response.StatusCode}");
            }
        };

        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Log.Info($"界面目录：{root}（index.html {(File.Exists(Path.Combine(root, "index.html")) ? "存在" : "不存在")}）");
        if (!File.Exists(Path.Combine(root, "index.html")))
        {
            ShowError($"找不到界面文件：{root}\\index.html。请先在 client\\web 执行 npm run build，再重新运行。");
            return;
        }
        core.SetVirtualHostNameToFolderMapping(VirtualHost, root, CoreWebView2HostResourceAccessKind.Deny);
        // 资料库文件：https://files.flyknit.local/{id}[?thumb=1]。按 ID 从索引里找到文件再给，网页拿不到任意路径
        core.AddWebResourceRequestedFilter($"https://{LibraryService.Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnLibraryRequest;
        // 视频 / 音频预览：https://media.flyknit.local/{令牌}，按 Range 分段从磁盘读（见 MediaService）
        core.AddWebResourceRequestedFilter($"https://{MediaService.Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnMediaRequest;
        // 通知正文里的图片、视频：https://notices.flyknit.local/{id}，宿主带设备令牌去服务端取（见 NoticeFeature）
        core.AddWebResourceRequestedFilter($"https://{Flyknit.Core.Notices.NoticeFeature.MediaHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnNoticeMediaRequest;
        // WebView2 会缓存 index.html；界面重新构建后资源文件名变了，旧缓存会导致白屏。
        // 用 index.html 的修改时间作为版本参数，每次构建后都会加载最新页面。
        var index = Path.Combine(root, "index.html");
        var version = File.Exists(index) ? File.GetLastWriteTimeUtc(index).Ticks : 0;
        Web.Source = new Uri($"https://{VirtualHost}/index.html?v={version}&lang={_settings.ResolveUiLanguage()}");

        // 兜底：15 秒内没有收到加载完成事件也显示页面，避免一直停在加载卡片
        _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => Dispatcher.BeginInvoke(() => RevealWeb()));
    }

    /// <summary>面板窗口（PanelWindow）也要能显示资料库文件、视频、通知图片：用主窗口同一套处理。</summary>
    internal void ServeResources(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter($"https://{LibraryService.Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnLibraryRequest;
        core.AddWebResourceRequestedFilter($"https://{MediaService.Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnMediaRequest;
        core.AddWebResourceRequestedFilter($"https://{Flyknit.Core.Notices.NoticeFeature.MediaHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnNoticeMediaRequest;
    }

    // ---------- 面板拆成独立窗口（task.md B5） ----------
    private PanelWindow? _panelWindow;

    public bool OpenPanelWindow(string conversationId, string query)
    {
        if (_panelWindow is { IsLoaded: true } open)
        {
            open.Show(conversationId, query);
            return true;
        }
        _panelWindow = new PanelWindow(this, conversationId, query);
        _panelWindow.Closed += (_, _) => _panelWindow = null;
        _panelWindow.Show();
        return true;
    }

    public void ClosePanelWindow() => _panelWindow?.Close();

    private async void OnLibraryRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (!uri.Host.Equals(LibraryService.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            var id = uri.AbsolutePath.Trim('/');
            var thumb = uri.Query.Contains("thumb=1", StringComparison.Ordinal);
            var file = await Task.Run(() => _host.Library.Open(id, thumb));
            var env = Web.CoreWebView2.Environment;
            e.Response = file is { } f
                ? env.CreateWebResourceResponse(f.Stream, 200, "OK",
                    $"Content-Type: {f.Mime}\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: https://{VirtualHost}")
                : env.CreateWebResourceResponse(null, 404, "Not Found", "");
        }
        catch (Exception ex)
        {
            Log.Warn($"读取资料库文件失败：{e.Request.Uri}", ex);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnMediaRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (!uri.Host.Equals(MediaService.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var env = Web.CoreWebView2.Environment;
        var cors = $"Access-Control-Allow-Origin: https://{VirtualHost}";
        try
        {
            var token = uri.AbsolutePath.Trim('/');
            if (!MediaService.Tokens.TryResolve(token, out var path) || !File.Exists(path))
            {
                e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", cors);
                return;
            }
            var mime = Flyknit.Core.Preview.MediaPreviewProvider.MimeOf(path) ?? "application/octet-stream";
            // 员工可能正开着这个文件（播放器、剪辑软件），按共享方式只读打开
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            var length = stream.Length;
            var header = e.Request.Headers.Contains("Range") ? e.Request.Headers.GetHeader("Range") : null;
            var range = Flyknit.Core.Preview.HttpRange.Parse(header, length);
            var common = $"Content-Type: {mime}\r\nAccept-Ranges: bytes\r\nCache-Control: no-cache\r\n{cors}";
            if (range is null)
            {
                e.Response = env.CreateWebResourceResponse(stream, 200, "OK", $"{common}\r\nContent-Length: {length}");
            }
            else if (!range.IsValid)
            {
                stream.Dispose();
                e.Response = env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{length}\r\n{cors}");
            }
            else
            {
                var slice = new Flyknit.Core.Preview.BoundedStream(stream, range.Start, range.Length);
                e.Response = env.CreateWebResourceResponse(slice, 206, "Partial Content",
                    $"{common}\r\nContent-Length: {range.Length}\r\nContent-Range: bytes {range.Start}-{range.End}/{length}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取媒体文件失败：{e.Request.Uri}", ex);
            e.Response = env.CreateWebResourceResponse(null, 500, "Error", cors);
        }
    }

    private async void OnNoticeMediaRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (!uri.Host.Equals(Flyknit.Core.Notices.NoticeFeature.MediaHost, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var deferral = e.GetDeferral();
        var env = Web.CoreWebView2.Environment;
        var cors = $"Access-Control-Allow-Origin: https://{VirtualHost}";
        try
        {
            var range = e.Request.Headers.Contains("Range") ? e.Request.Headers.GetHeader("Range") : null;
            var media = await _host.Notices.OpenMediaAsync(uri.AbsolutePath.Trim('/'), range, System.Threading.CancellationToken.None);
            if (media.Body is null)
            {
                e.Response = env.CreateWebResourceResponse(null, media.Status, "Error", cors);
                return;
            }
            var headers = $"Content-Type: {media.ContentType}\r\nAccept-Ranges: bytes\r\nCache-Control: private, max-age=3600\r\n{cors}";
            if (media.Length is { } length)
            {
                headers += $"\r\nContent-Length: {length}";
            }
            if (!string.IsNullOrEmpty(media.ContentRange))
            {
                headers += $"\r\nContent-Range: {media.ContentRange}";
            }
            e.Response = env.CreateWebResourceResponse(media.Body, media.Status, media.Status == 206 ? "Partial Content" : "OK", headers);
        }
        catch (Exception ex)
        {
            Log.Warn($"读取通知媒体失败：{e.Request.Uri}", ex);
            e.Response = env.CreateWebResourceResponse(null, 502, "Bad Gateway", cors);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private readonly System.Threading.Tasks.TaskCompletionSource<bool> _pageReady = new();
    private bool _prewarming;
    private double _savedLeft, _savedTop;

    /// <summary>
    /// 启动时在屏幕外预先加载界面（WebView2 在隐藏窗口里不会渲染），
    /// 加载完成后再隐藏，之后点悬浮球就能立刻显示，不会白屏。
    /// </summary>
    public async void Prewarm()
    {
        _prewarming = true;
        _savedLeft = Left;
        _savedTop = Top;
        ShowActivated = false;
        ShowInTaskbar = false;
        Left = -32000;
        Top = -32000;
        Show();
        var done = await System.Threading.Tasks.Task.WhenAny(_pageReady.Task, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(30)));
        if (done == _pageReady.Task)
        {
            await System.Threading.Tasks.Task.Delay(800); // 等页面完成首次渲染
        }
        if (_prewarming)
        {
            EndPrewarm(visible: false);
        }
    }

    private void EndPrewarm(bool visible)
    {
        _prewarming = false;
        if (!visible)
        {
            Hide();
        }
        Left = _savedLeft;
        Top = _savedTop;
        ShowActivated = true;
        ShowInTaskbar = true;
    }

    /// <summary>页面加载完成后显示 WebView（页面里有同样样式的加载卡片，切换时看不出闪烁）。</summary>
    private void RevealWeb()
    {
        if (ErrorPanel.Visibility == Visibility.Visible)
        {
            return;
        }
        Web.Visibility = Visibility.Visible;
        LoadingCard.Visibility = Visibility.Collapsed;
    }

    private int _autoReloads;
    private DateTime _autoReloadSince;

    /// <summary>
    /// WebView2 的某个进程出了问题。以前不管哪种都把整个界面藏起来、只留一行红字，员工只能退出重开；
    /// 其实大多数情况 WebView2 自己能恢复，或者重新加载一下页面就好（对话和任务都在宿主里，不会丢）。
    /// </summary>
    private void OnProcessFailed(CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Error($"WebView2 进程异常：{e.ProcessFailedKind} {e.Reason}");
        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                // 整个浏览器组件没了，这个窗口里的 WebView 用不了了，只能重开程序
                ShowError(NativeStrings.T("error.browserExited"));
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                ReloadAfterCrash(e.ProcessFailedKind);
                break;
            default:
                // 网页预览里的 iframe、GPU、工具进程等：WebView2 会自己恢复，主界面不受影响
                break;
        }
    }

    /// <summary>
    /// 界面卡死或崩溃：带上 recovered=1 重新加载，页面会先不自动画图表（多半就是某张图拖垮的）。
    /// 10 分钟里连续 3 次还不行就不再自动重试，给出「重新打开」按钮。
    /// </summary>
    private void ReloadAfterCrash(CoreWebView2ProcessFailedKind kind)
    {
        var now = DateTime.UtcNow;
        if (now - _autoReloadSince > TimeSpan.FromMinutes(10))
        {
            _autoReloadSince = now;
            _autoReloads = 0;
        }
        if (++_autoReloads > 3)
        {
            ShowError(NativeStrings.T("error.renderLoop"));
            return;
        }
        Log.Warn($"界面{(kind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive ? "卡死" : "崩溃")}，自动重新加载（第 {_autoReloads} 次）");
        try
        {
            var core = Web.CoreWebView2;
            var source = core.Source;
            core.Navigate(source.Contains("recovered=1", StringComparison.Ordinal)
                ? source
                : source + (source.Contains('?') ? "&" : "?") + "recovered=1");
        }
        catch (Exception ex)
        {
            Log.Error("重新加载界面失败", ex);
            ShowError(NativeStrings.T("error.renderLoop"));
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) => ((App)Application.Current).Restart();

    private void ShowError(string message)
    {
        LoadingCard.Visibility = Visibility.Collapsed;
        ErrorText.Text = message + "\n\n日志：" + AppPaths.Logs;
        ErrorPanel.Visibility = Visibility.Visible;
        Web.Visibility = Visibility.Collapsed; // WebView2 总是盖在 WPF 内容之上，必须隐藏才能看到提示
    }

    internal static void OpenExternal(string uri)
    {
        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
        }
    }

    /// <summary>默认出现在屏幕右下角（悬浮球上方）。</summary>
    private void PlaceNearTray()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = Math.Max(area.Top + 16, area.Bottom - Height - 96);
    }

    private bool _shownOnce;

    // ---------- 对话浮窗：主窗口缩成小窗贴在悬浮球旁边，置顶；正常打开时恢复原来的大小和位置 ----------
    private const double CompactWidth = 420;
    private const double CompactHeight = 640;
    private bool _compact;
    private Rect? _beforeCompact;
    private bool _maximizedBeforeCompact;

    /// <param name="anchor">悬浮球的位置（DIP）。</param>
    /// <param name="dpi">悬浮球所在显示器的缩放，用来换算工作区。</param>
    public void ShowCompact(Rect anchor, DpiScale dpi)
    {
        if (!_compact)
        {
            _maximizedBeforeCompact = WindowState == WindowState.Maximized || (!_shownOnce && _settings.WindowMaximized);
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
            }
            _beforeCompact = IsVisible && !_prewarming && WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : null;
            _compact = true;
        }
        if (_prewarming)
        {
            // 预加载时窗口在屏幕外：先结束预加载，再摆到悬浮球旁边（否则 ShowCore 里会被挪回原来的位置）
            EndPrewarm(visible: true);
        }
        _shownOnce = true; // 浮窗模式下不要恢复上次的最大化
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(
            (int)((anchor.Left + anchor.Width / 2) * dpi.DpiScaleX), (int)((anchor.Top + anchor.Height / 2) * dpi.DpiScaleY)));
        var area = new Rect(
            screen.WorkingArea.Left / dpi.DpiScaleX,
            screen.WorkingArea.Top / dpi.DpiScaleY,
            screen.WorkingArea.Width / dpi.DpiScaleX,
            screen.WorkingArea.Height / dpi.DpiScaleY);
        var width = Math.Min(CompactWidth, area.Width - 16);
        var height = Math.Min(CompactHeight, area.Height - 16);
        Width = width;
        Height = height;
        // 悬浮球在屏幕右半边就放在它左边，否则放右边；底边和悬浮球对齐
        var left = anchor.Left + anchor.Width / 2 > area.Left + area.Width / 2 ? anchor.Left - width - 8 : anchor.Right + 8;
        Left = Math.Clamp(left, area.Left + 8, Math.Max(area.Left + 8, area.Right - width - 8));
        Top = Math.Clamp(anchor.Bottom - height, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - height - 8));
        Topmost = true;
        _refitWeb = true;
        ShowCore();
    }

    private void LeaveCompact()
    {
        if (!_compact)
        {
            return;
        }
        _compact = false;
        _refitWeb = true;
        Topmost = false;
        Width = Math.Max(MinWidth, _settings.WindowWidth);
        Height = Math.Max(MinHeight, _settings.WindowHeight);
        if (_beforeCompact is { } r)
        {
            Left = r.Left;
            Top = r.Top;
        }
        else
        {
            PlaceNearTray();
        }
        if (_maximizedBeforeCompact)
        {
            WindowState = WindowState.Maximized;
        }
    }

    public void ShowAndFocus()
    {
        LeaveCompact();
        ShowCore();
    }

    private void ShowCore()
    {
        if (_prewarming)
        {
            // 预加载还没结束时用户就点了悬浮球：直接把窗口移回屏幕内显示
            EndPrewarm(visible: true);
        }
        var cloaked = false;
        if (!IsVisible)
        {
            // 先隐身再显示，等 WebView2 把画面贴上来再现身，避免先露出一帧底色
            cloaked = Cloak(true);
            Show();
        }
        if (!_shownOnce)
        {
            _shownOnce = true;
            if (_settings.WindowMaximized)
            {
                WindowState = WindowState.Maximized; // 恢复上次的最大化状态
            }
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Web.Focus();
        Bridge?.Post(new { type = "app.focusInput" });
        if (cloaked)
        {
            _ = UncloakSoonAsync();
        }
        if (_refitWeb)
        {
            _refitWeb = false;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, RefitWeb);
        }
    }

    /// <summary>对话浮窗和正常窗口之间切换过，下次显示时要把 WebView2 撑满新窗口（见 <see cref="RefitWeb"/>）。</summary>
    private bool _refitWeb;

    /// <summary>
    /// 窗口隐藏时改了大小（关掉对话浮窗后再从悬浮球打开、或反过来）：WebView2 是嵌进来的子窗口，
    /// 隐藏期间的大小变化有时传不到它，显示出来后网页还停在旧尺寸（大窗口里只有左边 420 宽有内容）。
    /// 显示后把它的边距抖一下，逼 WPF 重新排版、把子窗口摆到正确大小。
    /// </summary>
    private void RefitWeb()
    {
        var margin = Web.Margin;
        Web.Margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + 1);
        Web.UpdateLayout();
        Web.Margin = margin;
        Web.UpdateLayout();
    }

    private async Task UncloakSoonAsync()
    {
        try
        {
            await Task.Delay(60);
        }
        finally
        {
            Cloak(false);
        }
    }

    /// <summary>
    /// 悬浮球 / 快捷键：窗口可见就收起，否则打开。
    /// 注意不能判断 IsActive——点击悬浮球时焦点在悬浮球上，主窗口永远不是活动窗口。
    /// </summary>
    public void Toggle()
    {
        if (!_prewarming && IsVisible && WindowState != WindowState.Minimized)
        {
            HideMain();
        }
        else
        {
            ShowAndFocus();
        }
    }

    public void ExitForReal()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 关闭按钮只是收起到悬浮球
        if (!_allowClose)
        {
            e.Cancel = true;
            HideMain();
        }
        _settings.Save();
        base.OnClosing(e);
    }

    // ---------- IWindowActions ----------

    /// <summary>
    /// 收起到悬浮球。直接 Hide 时，WebView2 会先停止绘制、窗口后消失，中间有一帧露出底色（闪白）；
    /// 先用 DWM 把窗口从屏幕上撤下（cloak，不重绘、不动画），再隐藏，就看不到中间状态了。
    /// </summary>
    public void HideMain()
    {
        if (!IsVisible)
        {
            return;
        }
        var cloaked = Cloak(true);
        Hide();
        if (cloaked)
        {
            Cloak(false); // 窗口已经隐藏，取消隐身不会显示任何东西；下次 Show 时按正常流程来
        }
    }

    /// <summary>
    /// 最小化：走系统的最小化命令，和普通软件一样播放缩进任务栏的动画。
    /// 底色跟主题一致、WebView2 隐藏时保留画面（见 InitWebAsync），动画过程中不会闪白。
    /// </summary>
    public void MinimizeMain()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            WindowState = WindowState.Minimized;
            return;
        }
        SendMessage(handle, WmSysCommand, (IntPtr)ScMinimize, IntPtr.Zero);
    }

    private const int WmSysCommand = 0x0112;
    private const int ScMinimize = 0xF020;
    private const int GwlStyle = -16;
    private const int WsCaption = 0x00C00000;
    private const int WsSysMenu = 0x00080000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    public void SetBackground(string color)
    {
        if (TryParseColor(color, out _))
        {
            _settings.WindowBackground = color;
            ApplyBackground(color);
        }
    }

    private void ApplyBackground(string color)
    {
        if (!TryParseColor(color, out var c))
        {
            return;
        }
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(c.R, c.G, c.B));
        Web.DefaultBackgroundColor = c;
    }

    private static bool TryParseColor(string? color, out System.Drawing.Color result)
    {
        result = default;
        var s = color?.Trim() ?? "";
        if (s.Length == 4 && s[0] == '#')
        {
            s = $"#{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}";
        }
        if (s.Length != 7 || s[0] != '#' || !int.TryParse(s[1..], System.Globalization.NumberStyles.HexNumber, null, out var rgb))
        {
            return false;
        }
        result = System.Drawing.Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        return true;
    }

    private const int DwmwaCloak = 13;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    /// <summary>
    /// Win11：让系统画圆角（抗锯齿、跟着圆角走的柔和外阴影，最大化时自动变直角）。
    /// Win10 没有这个属性，调用失败就保持直角 + 系统阴影。
    /// </summary>
    private static void UseSystemCorners(IntPtr handle)
    {
        var value = DwmwcpRound;
        try
        {
            _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref value, sizeof(int));
        }
        catch (Exception)
        {
            // 老系统没有 dwmapi 的这个属性：不影响使用
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>DWM 隐身：窗口还在，但不参与屏幕合成。失败（老系统、句柄还没创建）就返回 false，按原来的方式处理。</summary>
    private bool Cloak(bool on)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        var value = on ? 1 : 0;
        try
        {
            return DwmSetWindowAttribute(handle, DwmwaCloak, ref value, sizeof(int)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool IsMaximized => WindowState == WindowState.Maximized;

    public bool ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        return WindowState == WindowState.Maximized;
    }

    /// <summary>当前是否在前台（窗口可见、未最小化且处于激活状态）。用于决定是否需要系统通知。</summary>
    public bool IsInForeground => IsVisible && WindowState != WindowState.Minimized && IsActive && !_prewarming;

    /// <summary>
    /// 从网页边缘开始拖拽调整窗口大小。
    /// 无边框窗口里 WebView2 盖住了整个客户区，鼠标消息都被子窗口吃掉，WPF 的 ResizeBorderThickness 不起作用；
    /// 所以由网页在四边放透明热区，按下时调这里，走系统自己的调整大小流程（和拖标准窗口边框一样）。
    /// </summary>
    /// <summary>快捷键改了之后让 App 重新注册全局热键。</summary>
    public event Action? HotkeyChanged;

    public void RefreshHotkey() => HotkeyChanged?.Invoke();

    /// <summary>WebView2 运行时太旧、页面拖动区域不可用时，页面按下标题栏改由这里拖动窗口。</summary>
    public void StartDrag() => WebViewCompat.DragWindow(new WindowInteropHelper(this).Handle);

    public void StartResize(string direction)
    {
        if (WindowState != WindowState.Normal)
        {
            return;
        }
        var code = direction switch
        {
            "left" => HtLeft,
            "right" => HtRight,
            "top" => HtTop,
            "topLeft" => HtTopLeft,
            "topRight" => HtTopRight,
            "bottom" => HtBottom,
            "bottomLeft" => HtBottomLeft,
            "bottomRight" => HtBottomRight,
            _ => 0,
        };
        if (code == 0)
        {
            return;
        }
        var handle = new WindowInteropHelper(this).Handle;
        ReleaseCapture();
        SendMessage(handle, WmNcLButtonDown, (IntPtr)code, IntPtr.Zero);
    }

    private const int WmNcLButtonDown = 0x00A1;
    private const int HtLeft = 10, HtRight = 11, HtTop = 12, HtTopLeft = 13, HtTopRight = 14, HtBottom = 15, HtBottomLeft = 16, HtBottomRight = 17;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    // ---------- 最大化尺寸 ----------

    /// <summary>
    /// 最大化时内容收进屏幕工作区：无边框窗口带着系统边框样式（为了最小化动画）最大化时，Windows 常把窗口四边各推出去几个像素
    /// （边框厚度），底部那几像素就压在任务栏下面——编码模式最下面的状态栏被挡住一截。
    /// 不猜边框多厚：直接量窗口实际超出工作区多少，内容就往里收多少（换显示器、改缩放比例都对）。
    /// </summary>
    private void FitMaximized()
    {
        if (Content is not FrameworkElement root)
        {
            return;
        }
        if (WindowState != WindowState.Maximized)
        {
            root.Margin = new Thickness(0);
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (hwnd == IntPtr.Zero || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(hwnd, out var rect))
        {
            return;
        }
        // 物理像素 → WPF 的设备无关单位
        var scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        root.Margin = new Thickness(
            Math.Max(0, info.Work.Left - rect.Left) * scale.M11,
            Math.Max(0, info.Work.Top - rect.Top) * scale.M22,
            Math.Max(0, rect.Right - info.Work.Right) * scale.M11,
            Math.Max(0, rect.Bottom - info.Work.Bottom) * scale.M22);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
                mmi.MaxSize.X = info.Work.Right - info.Work.Left;
                mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
                Marshal.StructureToPtr(mmi, lParam, true);
            }
            // 不设置 handled，让 WPF 继续处理最小尺寸等限制
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    public bool ToggleTopmost()
    {
        Topmost = !Topmost;
        return Topmost;
    }

    public void RequestAttention()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            ShowAndFocus();
        }
        else if (!IsActive)
        {
            FlashWindow(new WindowInteropHelper(this).Handle, true);
        }
    }

    public void LanguageChanged(string language) => UiLanguageChanged?.Invoke(language);

    public IReadOnlyList<string> PickFiles(string? filter = null)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
        if (!string.IsNullOrEmpty(filter))
        {
            dialog.Filter = filter;
        }
        return dialog.ShowDialog(this) == true ? dialog.FileNames : Array.Empty<string>();
    }

    public string? PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Multiselect = false };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    public string? PickSaveFile(string defaultName, string filter)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = defaultName, Filter = filter, AddExtension = true };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    /// <summary>
    /// 分享图片：用 DevTools 协议把界面临时撑到（宽，高）、按倍率截下左上角这一块，截完马上恢复。
    /// 界面在截图前把要截的长图放到左上角、盖住别的东西（features/share/SharePoster）。
    /// </summary>
    public async Task<byte[]?> CapturePageAsync(int width, int height, double scale)
    {
        if (Web.CoreWebView2 is not { } core)
        {
            return null;
        }
        var metrics = System.Text.Json.JsonSerializer.Serialize(new { width, height, deviceScaleFactor = scale, mobile = false });
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", metrics);
            var shot = System.Text.Json.JsonSerializer.Serialize(new
            {
                format = "png",
                clip = new { x = 0, y = 0, width, height, scale = 1 },
            });
            var json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", shot);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString() ?? "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("生成分享图片失败", ex);
            return null;
        }
        finally
        {
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn("恢复界面尺寸失败", ex);
            }
        }
    }

    /// <summary>把 PNG 放进剪贴板（粘到微信、钉钉、Word 里就是图片）。</summary>
    public bool CopyPng(byte[] png)
    {
        try
        {
            using var stream = new MemoryStream(png);
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            Clipboard.SetImage(image);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("复制分享图片失败", ex);
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindow(IntPtr hwnd, bool invert);
}
