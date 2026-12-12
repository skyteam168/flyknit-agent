using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Browser;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版 AI 浏览器（对应 Windows 的 BrowserWindow）：一个看得见的窗口，里面是系统自带的 WKWebView。
/// AI 在里面打开网页、读内容、点击、填表，员工随时能看、也能自己点（比如自己输入密码登录）。
/// 页面里跑的脚本、遮罩、接管 / 交还、密码代填的核对都和 Windows 共用 Core 的 BrowserScripts / BrowserControl，
/// 安全行为一样；工具的风险判定、确认在 Core 的 BrowserTools 里，这里不碰。
///
/// 和 Windows 的区别：
/// - 网页发消息用 WebKit 的 messageHandlers；页面加载时先放一个小垫片，让共用脚本里的 window.chrome.webview.postMessage 照样能用。
///   网页自己的脚本也能发这条消息（Windows 也一样），所以只认「接管」这一条，别的消息不处理。
/// - 登录状态存在系统的默认网站数据里（和 Safari 分开、和主界面同一个程序），关窗只是隐藏，下次还在。
/// - 网页要摄像头 / 麦克风一律拒绝；新窗口（target=_blank、window.open）在同一个窗口里打开，AI 才跟得上。
/// - 演示录制（「演示一遍，AI 学会」）的浏览器部分 Mac 上还没有。
///
/// 所有 AppKit / WebKit 调用都在主线程上（<see cref="MacMain"/>）；工具在后台线程上调这里的方法。
/// </summary>
public sealed class MacBrowserWindow : IBrowserDriver
{
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LoadGrace = TimeSpan.FromSeconds(3);
    private const string MessageName = "fk";
    private const string DomReadyMessage = "fk:dom";

    /// <summary>
    /// 垫片：共用脚本用 WebView2 的 window.chrome.webview.postMessage 发消息，这里转给 WebKit。
    /// 页面开始时注入（只在主框架），网页自己定义了 window.chrome.webview 就不动它。
    /// </summary>
    private static readonly string Shim = """
        (() => {
          try {
            const h = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.__NAME__;
            if (!h) return;
            window.chrome = window.chrome || {};
            if (!window.chrome.webview) window.chrome.webview = { postMessage: (m) => h.postMessage(String(m)) };
          } catch (_) {}
        })();
        """.Replace("__NAME__", MessageName);

    private static readonly string DomReady =
        $"try {{ window.webkit.messageHandlers.{MessageName}.postMessage('{DomReadyMessage}'); }} catch (_) {{}}";

    private static MacBrowserWindow? _instance;
    private static IntPtr _targetClass;

    private IntPtr _window;
    private IntPtr _web;
    private IntPtr _target;
    private IntPtr _address;
    private IntPtr _back;
    private IntPtr _forward;
    private IntPtr _reload;
    private IntPtr _control;
    private IntPtr _statusBar;
    private IntPtr _statusLabel;

    private TaskCompletionSource<bool>? _navigation;
    private TaskCompletionSource<bool>? _domReady;
    private IntPtr _navigationId;

    /// <summary>读到新页面（地址、标题、截图）或开始做一步时：界面右侧「浏览器」标签跟着变。</summary>
    public event Action<BrowserPage?, string, string?>? StateChanged;

    public BrowserPage? LastPage { get; private set; }

    /// <summary>谁在操作这个浏览器（AI / 员工接管 / 没人）。宿主在一轮任务结束时调 Release。</summary>
    public BrowserControl Control { get; } = new();

    /// <summary>窗口现在是不是显示着（自检用）。</summary>
    public bool IsVisible => _window != IntPtr.Zero && ObjC.SendReturnBool(_window, ObjC.Sel("isVisible"));

    public MacBrowserWindow()
    {
        Control.Changed += state =>
        {
            _ = Ui(() =>
            {
                ApplyControl();
                return true;
            });
        };
    }

    // ---------- IBrowserDriver ----------

    public Task<BrowserPage> OpenAsync(string url, CancellationToken ct) => AsAi(ct, async () =>
    {
        await EnsureAsync();
        SetAction(NativeStrings.T("browser.opening") + " " + url);
        var (nav, dom) = BeginNavigation();
        var started = await Ui(() =>
        {
            var nsUrl = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("URLWithString:"), ObjC.Str(Encode(url)));
            if (nsUrl == IntPtr.Zero)
            {
                return false;
            }
            var request = ObjC.Send(ObjC.Class("NSURLRequest"), ObjC.Sel("requestWithURL:"), nsUrl);
            _navigationId = ObjC.Send(_web, ObjC.Sel("loadRequest:"), request);
            return true;
        });
        if (started)
        {
            await WaitForPageAsync(nav, dom, ct);
            await Task.Delay(SettleDelay, ct);
        }
        return await SnapshotAsync(NativeStrings.T("browser.opened"));
    });

    public Task<BrowserPage> ReadAsync(CancellationToken ct) => AsAi(ct, async () =>
    {
        await EnsureAsync();
        return await SnapshotAsync(NativeStrings.T("browser.reading"));
    });

    public Task PointAsync(int index, string verb, string label, CancellationToken ct) => AsAi(ct, async () =>
    {
        await EnsureAsync();
        var text = NativeStrings.T("ai.pointer." + (verb is "type" or "select" ? verb : "click")).Replace("{label}", label.Length > 0 ? label : "…");
        if (await EvaluateAsync(BrowserScripts.Point(index, verb, text)) == "OK")
        {
            await Task.Delay(380, ct);
        }
        return true;
    });

    public Task<(string Result, BrowserPage Page)> RunAsync(string script, string action, CancellationToken ct) => AsAi(ct, async () =>
    {
        await EnsureAsync();
        SetAction(action);
        StateChanged?.Invoke(LastPage, action, null);
        _navigation = null;
        _domReady = null;
        _navigationId = IntPtr.Zero;
        var result = await EvaluateAsync(script);
        // 点了链接、提交了表单会跳页：等新页面加载完；没跳就稍等一下让页面上的脚本跑完
        await Task.Delay(250, ct);
        if (_navigation is { } nav)
        {
            await WaitForPageAsync(nav, _domReady, ct);
        }
        await Task.Delay(SettleDelay, ct);
        return (result, await SnapshotAsync(action));
    });

    /// <summary>密码保管箱代填：脚本在页面里核对网站和框的类型再填。脚本里有密码，不经过 RunAsync、不记日志、不显示在动作提示里。</summary>
    public Task<(string Result, BrowserPage? Page)> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> hosts, CancellationToken ct) => AsAi(ct, async () =>
    {
        await EnsureAsync();
        var action = NativeStrings.T(password ? "vault.filling.password" : "vault.filling.username");
        SetAction(action);
        StateChanged?.Invoke(LastPage, action, null);
        var result = await EvaluateAsync(BrowserScripts.FillSecret(index, secret, password, hosts), quiet: true);
        if (result.Length == 0)
        {
            result = "UNSUPPORTED";
        }
        await Task.Delay(SettleDelay, ct);
        return (result, (BrowserPage?)await SnapshotAsync(action));
    });

    /// <summary>员工点了「显示浏览器窗口」：拿到前台。</summary>
    public void ShowFront() => _ = Ui(() =>
    {
        if (_window != IntPtr.Zero)
        {
            ObjC.Send(_window, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
            ObjC.SendBool(ObjC.App, ObjC.Sel("activateIgnoringOtherApps:"), true);
        }
        return true;
    });

    /// <summary>
    /// 员工在侧面板的浏览器标签里输入网址：和在窗口地址栏里输入回车一样（只开 http / https）。
    /// AI 正在操作时不抢，返回 false，让界面提示员工先在窗口里点「接管」。
    /// </summary>
    public async Task<bool> OpenByUserAsync(string text)
    {
        await EnsureAsync();
        return await Ui(() =>
        {
            ObjC.Send(_window, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
            ObjC.SendBool(ObjC.App, ObjC.Sel("activateIgnoringOtherApps:"), true);
            if (Control.State == BrowserController.Ai)
            {
                return false;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                ObjC.Send(_address, ObjC.Sel("setStringValue:"), ObjC.Str(text.Trim()));
                NavigateByUser(text.Trim());
            }
            return true;
        });
    }

    /// <summary>关掉（自检用；平时关窗只是隐藏）。</summary>
    public Task HideAsync() => Ui(() =>
    {
        if (_window != IntPtr.Zero)
        {
            ObjC.Send(_window, ObjC.Sel("orderOut:"), IntPtr.Zero);
        }
        return true;
    });

    // ---------- 内部 ----------

    private static string Encode(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : url;

    private static Task<T> Ui<T>(Func<T> action) => MacMain.Run(action);

    /// <summary>AI 的每一步：员工接管着就先等交还（右侧标签显示「等你交还」）。</summary>
    private async Task<T> AsAi<T>(CancellationToken ct, Func<Task<T>> work)
    {
        await Control.AcquireAsync(ct, () => StateChanged?.Invoke(LastPage, NativeStrings.T("browser.waitingUser"), null));
        return await work();
    }

    private (TaskCompletionSource<bool> Nav, TaskCompletionSource<bool> Dom) BeginNavigation()
    {
        var nav = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dom = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigation = nav;
        _domReady = dom;
        _navigationId = IntPtr.Zero;
        return (nav, dom);
    }

    private static async Task WaitForPageAsync(TaskCompletionSource<bool> nav, TaskCompletionSource<bool>? dom, CancellationToken ct)
    {
        var timeout = Task.Delay(NavigationTimeout, ct);
        var first = await Task.WhenAny(nav.Task, dom?.Task ?? nav.Task, timeout);
        if (dom is not null && first == dom.Task && !nav.Task.IsCompleted)
        {
            await Task.WhenAny(nav.Task, Task.Delay(LoadGrace, ct), timeout);
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task<BrowserPage> SnapshotAsync(string action)
    {
        var json = await EvaluateAsync(BrowserScripts.Snapshot);
        var page = json.StartsWith('{') ? BrowserScripts.ParsePage(json) : new BrowserPage { Url = await Ui(CurrentUrl) };
        LastPage = page;
        await Ui(() =>
        {
            ShowAddress(page.Url);
            ApplyControl();
            return true;
        });
        StateChanged?.Invoke(page, action, await ShotAsync());
        return page;
    }

    /// <summary>当前画面的截图（JPEG data URL），给界面右侧「浏览器」标签看。截不到返回 null。</summary>
    private async Task<string?> ShotAsync()
    {
        var guarded = Control.State == BrowserController.Ai;
        try
        {
            // 截图里不要遮罩（界面右侧看的是网页本身）
            if (guarded)
            {
                await EvaluateAsync(BrowserScripts.SetGuard(false, "", ""));
            }
            var (width, height) = await Ui(() =>
            {
                var bounds = ObjC.SendReturnRect(_web, ObjC.Sel("bounds"));
                return ((int)Math.Max(1, bounds.Width), (int)Math.Max(1, bounds.Height));
            });
            var image = await Flyknit.Client.Services.HtmlImageRenderer.SnapshotAsync(_web, width, height);
            if (image == IntPtr.Zero)
            {
                return null;
            }
            var jpeg = await Ui(() =>
            {
                try
                {
                    return ToJpeg(image);
                }
                finally
                {
                    ObjC.Send(image, ObjC.Sel("release"));
                }
            });
            return jpeg is null ? null : "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);
        }
        catch (Exception ex)
        {
            Log.Warn($"浏览器截图失败：{ex.Message}");
            return null;
        }
        finally
        {
            if (guarded)
            {
                await ApplyGuardAsync();
            }
        }
    }

    private static byte[]? ToJpeg(IntPtr image)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var tiff = ObjC.Send(image, ObjC.Sel("TIFFRepresentation"));
            var rep = tiff == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), tiff);
            if (rep == IntPtr.Zero)
            {
                return null;
            }
            var props = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"), ObjC.Number(0.7), ObjC.Str("NSImageCompressionFactor"));
            var data = SendUIntObjRet(rep, ObjC.Sel("representationUsingType:properties:"), 3 /* JPEG */, props);
            if (data == IntPtr.Zero)
            {
                return null;
            }
            var length = (int)ObjC.SendReturnNInt(data, ObjC.Sel("length"));
            var bytes = new byte[length];
            Marshal.Copy(ObjC.Send(data, ObjC.Sel("bytes")), bytes, 0, length);
            return bytes;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>跑一段页面脚本，结果当字符串。出错返回空串（quiet：不把错误内容记日志，代填密码时用）。</summary>
    private Task<string> EvaluateAsync(string script, bool quiet = false) =>
        MacMain.RunAsync<string>(done =>
        {
            var block = ObjCBlock.Create((result, error) =>
            {
                if (error != IntPtr.Zero)
                {
                    if (!quiet)
                    {
                        Log.Info("浏览器脚本出错：" + ObjC.ToManaged(ObjC.Send(error, ObjC.Sel("localizedDescription"))));
                    }
                    done.TrySetResult("");
                    return;
                }
                done.TrySetResult(result == IntPtr.Zero ? "" : ObjC.ToManaged(ObjC.Send(result, ObjC.Sel("description"))) ?? "");
            });
            ObjC.Send(_web, ObjC.Sel("evaluateJavaScript:completionHandler:"), ObjC.Str(script), block);
        }).WaitAsync(TimeSpan.FromSeconds(20));

    private string CurrentUrl()
    {
        var url = ObjC.Send(_web, ObjC.Sel("URL"));
        return url == IntPtr.Zero ? "" : ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("absoluteString"))) ?? "";
    }

    private void SetAction(string text) => _ = Ui(() =>
    {
        if (_statusLabel != IntPtr.Zero)
        {
            ObjC.Send(_statusLabel, ObjC.Sel("setStringValue:"), ObjC.Str(text));
        }
        return true;
    });

    // ---------- 演示录制（docs/demonstrations.md） ----------

    private Action<Flyknit.Core.Demonstrations.DemoEvent>? _demoSink;
    private bool _demoPaused;

    public bool DemoRecording => _demoSink is not null;

    /// <summary>
    /// 员工要演示一遍：打开窗口、员工接管（录制时 AI 不能操作这个浏览器），页面里的录制脚本开始报员工的操作。
    /// 只录员工真实的点击和输入；密码框不取值（BrowserScripts.Recorder），Core 的 DemoRecorder 再过滤一遍。
    /// </summary>
    public async Task StartDemoAsync(Action<Flyknit.Core.Demonstrations.DemoEvent> sink)
    {
        await EnsureAsync();
        await Ui(() =>
        {
            Control.TakeOver();
            _demoSink = sink;
            _demoPaused = false;
            ObjC.Send(_window, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
            ObjC.SendBool(ObjC.App, ObjC.Sel("activateIgnoringOtherApps:"), true);
            ObjC.Send(_statusLabel, ObjC.Sel("setStringValue:"), ObjC.Str(NativeStrings.T("browser.recording")));
            return true;
        });
        await ApplyRecordingAsync();
    }

    /// <summary>暂停：页面里的录制脚本停掉（不再闪框、不再报），继续时重新打开。</summary>
    public async Task SetDemoPausedAsync(bool paused)
    {
        await Ui(() =>
        {
            _demoPaused = paused;
            ObjC.Send(_statusLabel, ObjC.Sel("setStringValue:"), ObjC.Str(NativeStrings.T(paused ? "demo.hud.paused" : "browser.recording")));
            return true;
        });
        await ApplyRecordingAsync();
    }

    public async Task StopDemoAsync()
    {
        await Ui(() =>
        {
            _demoSink = null;
            _demoPaused = false;
            ApplyControl();
            return true;
        });
        await ApplyRecordingAsync();
    }

    /// <summary>录制脚本报上来的一步。网页自己的脚本也能发消息，所以内容只当草稿素材，员工保存前会审阅。</summary>
    private static void OnDemoMessage(string json, Action<Flyknit.Core.Demonstrations.DemoEvent> sink)
    {
        try
        {
            if (System.Text.Json.JsonSerializer.Deserialize<Flyknit.Core.Demonstrations.DemoEvent>(json) is { } e)
            {
                sink(e with { Source = "browser" });
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
    }

    /// <summary>自检用：直接在页面里跑一段脚本（不经过 AI 的接管等待）。</summary>
    internal Task<string> EvaluateForSelfTestAsync(string script) => EvaluateAsync(script);

    private async Task ApplyRecordingAsync()
    {
        if (_web == IntPtr.Zero)
        {
            return;
        }
        try
        {
            await EvaluateAsync(BrowserScripts.SetRecording(_demoSink is not null && !_demoPaused, NativeStrings.T("demo.lock")), quiet: true);
        }
        catch (Exception ex)
        {
            // 页面正在跳转等：下一次页面就绪 / 跳转完成会再设
            Log.Info($"录制开关没设上：{ex.Message}");
        }
    }

    private async Task ApplyGuardAsync()
    {
        await EvaluateAsync(BrowserScripts.SetGuard(
            Control.State == BrowserController.Ai, NativeStrings.T("browser.guard"), NativeStrings.T("browser.takeControl")));
    }

    // ---------- 窗口 ----------

    /// <summary>第一次用到时建窗口；之后每次确认窗口显示着（不抢员工手上的焦点）。</summary>
    private Task EnsureAsync() => Ui(() =>
    {
        if (_window == IntPtr.Zero)
        {
            Create();
        }
        if (!ObjC.SendReturnBool(_window, ObjC.Sel("isVisible")))
        {
            ObjC.Send(_window, ObjC.Sel("orderFront:"), IntPtr.Zero);
        }
        return true;
    });

    private void Create()
    {
        _instance = this;
        _target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));

        // 标题栏 + 关闭 + 最小化 + 可调大小
        _window = ObjC.SendRect(ObjC.Send(ObjC.Class("NSWindow"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), new ObjC.NSRect(0, 0, 1100, 760), 1 | 2 | 4 | 8, 2, false);
        ObjC.Send(_window, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("browser.title")));
        ObjC.SendBool(_window, ObjC.Sel("setReleasedWhenClosed:"), false);
        ObjC.Send(_window, ObjC.Sel("setDelegate:"), _target);
        ObjC.Send(_window, ObjC.Sel("center"));
        var content = ObjC.Send(_window, ObjC.Sel("contentView"));

        // 工具栏：← → ⟳ [地址栏] [接管 / 交还给 AI]
        var toolbar = View();
        _back = IconButton("chevron.left", "browser.back", "fkBack:");
        _forward = IconButton("chevron.right", "browser.forward", "fkForward:");
        _reload = IconButton("arrow.clockwise", "browser.reload", "fkReload:");
        _address = ObjC.New("NSTextField");
        ObjC.SendBool(_address, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.Send(_address, ObjC.Sel("setPlaceholderString:"), ObjC.Str(NativeStrings.T("browser.address")));
        ObjC.Send(_address, ObjC.Sel("setFont:"), MacUi.Font(13));
        ObjC.Send(_address, ObjC.Sel("setTarget:"), _target);
        ObjC.Send(_address, ObjC.Sel("setAction:"), ObjC.Sel("fkAddress:"));
        ObjC.SendBool(ObjC.Send(_address, ObjC.Sel("cell")), ObjC.Sel("setScrollable:"), true);
        _control = ObjC.Send(ObjC.Class("NSButton"), ObjC.Sel("buttonWithTitle:target:action:"), ObjC.Str(NativeStrings.T("browser.takeControl")), _target, ObjC.Sel("fkControl:"));
        ObjC.SendBool(_control, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        foreach (var v in new[] { _back, _forward, _reload, _address, _control })
        {
            ObjC.Send(toolbar, ObjC.Sel("addSubview:"), v);
            Eq(v, "centerYAnchor", toolbar, "centerYAnchor", 0);
        }
        Eq(_back, "leadingAnchor", toolbar, "leadingAnchor", 8);
        Eq(_forward, "leadingAnchor", _back, "trailingAnchor", 2);
        Eq(_reload, "leadingAnchor", _forward, "trailingAnchor", 2);
        Eq(_address, "leadingAnchor", _reload, "trailingAnchor", 6);
        Eq(_control, "leadingAnchor", _address, "trailingAnchor", 6);
        Eq(toolbar, "trailingAnchor", _control, "trailingAnchor", 8);
        ObjC.Send(_address, ObjC.Sel("release"));

        // 提示条：AI 在操作（蓝底）/ 员工接管（橙底）
        _statusBar = View();
        ObjC.SendBool(_statusBar, ObjC.Sel("setWantsLayer:"), true);
        _statusLabel = MacUi.Label("", 12.5);
        ObjC.SendBool(_statusLabel, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.Send(_statusBar, ObjC.Sel("addSubview:"), _statusLabel);
        Eq(_statusLabel, "leadingAnchor", _statusBar, "leadingAnchor", 12);
        Eq(_statusBar, "trailingAnchor", _statusLabel, "trailingAnchor", 12);
        Eq(_statusLabel, "centerYAnchor", _statusBar, "centerYAnchor", 0);

        _web = CreateWebView();

        foreach (var v in new[] { toolbar, _statusBar, _web })
        {
            ObjC.Send(content, ObjC.Sel("addSubview:"), v);
            Eq(v, "leadingAnchor", content, "leadingAnchor", 0);
            Eq(content, "trailingAnchor", v, "trailingAnchor", 0);
        }
        Eq(toolbar, "topAnchor", content, "topAnchor", 0);
        MacUi.Height(toolbar, 40);
        Eq(_statusBar, "topAnchor", toolbar, "bottomAnchor", 0);
        MacUi.Height(_statusBar, 28);
        Eq(_web, "topAnchor", _statusBar, "bottomAnchor", 0);
        Eq(content, "bottomAnchor", _web, "bottomAnchor", 0);
        ApplyControl();
    }

    private IntPtr CreateWebView()
    {
        var config = ObjC.New("WKWebViewConfiguration");
        // 默认网站数据（持久）：登录过的内部系统下次还是登录状态
        var controller = ObjC.Send(config, ObjC.Sel("userContentController"));
        ObjC.Send(controller, ObjC.Sel("addScriptMessageHandler:name:"), _target, ObjC.Str(MessageName));
        AddScript(controller, Shim, atStart: true);
        // 每个新页面都带上遮罩脚本；开不开由 ApplyGuard 决定
        AddScript(controller, BrowserScripts.Guard, atStart: true);
        // 演示录制脚本：平时不动，SetRecording 打开后才报员工的点击和输入（密码框不取值）
        AddScript(controller, BrowserScripts.Recorder, atStart: true);
        // 页面结构出来了（相当于 DOMContentLoaded）
        AddScript(controller, DomReady, atStart: false);
        var web = SendRectObj(ObjC.Send(ObjC.Class("WKWebView"), ObjC.Sel("alloc")), ObjC.Sel("initWithFrame:configuration:"),
            new ObjC.NSRect(0, 0, 1100, 690), config);
        ObjC.Send(config, ObjC.Sel("release"));
        ObjC.SendBool(web, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.Send(web, ObjC.Sel("setNavigationDelegate:"), _target);
        ObjC.Send(web, ObjC.Sel("setUIDelegate:"), _target);
        ObjC.SendBool(web, ObjC.Sel("setAllowsBackForwardNavigationGestures:"), true);
        return web;
    }

    private static void AddScript(IntPtr controller, string source, bool atStart)
    {
        var script = SendScriptInit(ObjC.Send(ObjC.Class("WKUserScript"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithSource:injectionTime:forMainFrameOnly:"), ObjC.Str(source), atStart ? 0 : 1, true);
        ObjC.Send(controller, ObjC.Sel("addUserScript:"), script);
        ObjC.Send(script, ObjC.Sel("release"));
    }

    private static IntPtr View()
    {
        var view = ObjC.New("NSView");
        ObjC.SendBool(view, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.Send(view, ObjC.Sel("autorelease"));
        return view;
    }

    private IntPtr IconButton(string symbol, string tip, string action)
    {
        var image = ObjC.Send(ObjC.Class("NSImage"), ObjC.Sel("imageWithSystemSymbolName:accessibilityDescription:"), ObjC.Str(symbol), ObjC.Str(NativeStrings.T(tip)));
        var button = ObjC.Send(ObjC.Class("NSButton"), ObjC.Sel("buttonWithImage:target:action:"), image, _target, ObjC.Sel(action));
        ObjC.SendBool(button, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.SendNInt(button, ObjC.Sel("setBezelStyle:"), 10); // 只有图标、没有边框底
        ObjC.SendBool(button, ObjC.Sel("setBordered:"), false);
        ObjC.Send(button, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T(tip)));
        MacUi.Width(button, 28);
        return button;
    }

    /// <summary>a 的 edgeA = b 的 edgeB + constant。</summary>
    private static void Eq(IntPtr a, string edgeA, IntPtr b, string edgeB, double constant)
    {
        var from = ObjC.Send(a, ObjC.Sel(edgeA));
        var to = ObjC.Send(b, ObjC.Sel(edgeB));
        ObjC.SendBool(ObjC.SendObjDouble(from, ObjC.Sel("constraintEqualToAnchor:constant:"), to, constant), ObjC.Sel("setActive:"), true);
    }

    private void ShowAddress(string? url)
    {
        if (_address == IntPtr.Zero || url is null)
        {
            return;
        }
        // 员工正在地址栏里打字时不覆盖
        var editor = ObjC.Send(_address, ObjC.Sel("currentEditor"));
        if (editor == IntPtr.Zero)
        {
            ObjC.Send(_address, ObjC.Sel("setStringValue:"), ObjC.Str(url));
        }
    }

    private void UpdateNavButtons()
    {
        if (_web == IntPtr.Zero)
        {
            return;
        }
        var mine = Control.State != BrowserController.Ai;
        ObjC.SendBool(_back, ObjC.Sel("setEnabled:"), mine && ObjC.SendReturnBool(_web, ObjC.Sel("canGoBack")));
        ObjC.SendBool(_forward, ObjC.Sel("setEnabled:"), mine && ObjC.SendReturnBool(_web, ObjC.Sel("canGoForward")));
        ObjC.SendBool(_reload, ObjC.Sel("setEnabled:"), mine);
        ObjC.SendBool(_address, ObjC.Sel("setEnabled:"), mine);
    }

    /// <summary>按控制权更新工具栏、提示条和网页上的遮罩（主线程）。</summary>
    private void ApplyControl()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }
        string text;
        IntPtr background;
        IntPtr foreground;
        var white = ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("whiteColor"));
        switch (Control.State)
        {
            case BrowserController.Ai:
                ObjC.Send(_control, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("browser.takeControl")));
                ObjC.SendBool(_control, ObjC.Sel("setHidden:"), false);
                background = ObjC.CgColor(0x34, 0x46, 0xC9);
                foreground = white;
                text = NativeStrings.T("browser.aiActive");
                break;
            case BrowserController.User:
                ObjC.Send(_control, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("browser.handBack")));
                ObjC.SendBool(_control, ObjC.Sel("setHidden:"), false);
                background = ObjC.CgColor(0xFF, 0xF4, 0xE0);
                foreground = ObjC.SendColor(ObjC.Class("NSColor"), ObjC.Sel("colorWithSRGBRed:green:blue:alpha:"), 0x8A / 255.0, 0x52 / 255.0, 0, 1);
                text = NativeStrings.T("browser.userControl");
                StateChanged?.Invoke(LastPage, text, null);
                break;
            default:
                ObjC.SendBool(_control, ObjC.Sel("setHidden:"), true);
                background = ObjC.CgColor(0x34, 0x46, 0xC9);
                foreground = white;
                text = NativeStrings.T("browser.idle");
                break;
        }
        if (_demoSink is not null)
        {
            // 录制中：状态栏一直说「正在录制」，免得员工以为是普通接管
            text = NativeStrings.T(_demoPaused ? "demo.hud.paused" : "browser.recording");
        }
        ObjC.Send(ObjC.Send(_statusBar, ObjC.Sel("layer")), ObjC.Sel("setBackgroundColor:"), background);
        ObjC.Send(_statusLabel, ObjC.Sel("setTextColor:"), foreground);
        ObjC.Send(_statusLabel, ObjC.Sel("setStringValue:"), ObjC.Str(text));
        UpdateNavButtons();
        _ = ApplyGuardAsync();
    }

    /// <summary>员工在地址栏输入后回车。只开 http / https；AI 操作时地址栏是灰的（先点「接管」）。</summary>
    private void NavigateByUser(string text)
    {
        if (Control.State == BrowserController.Ai)
        {
            return;
        }
        if (BrowserAddress.Normalize(text) is not { } url)
        {
            SetAction(NativeStrings.T("browser.badUrl"));
            return;
        }
        var nsUrl = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("URLWithString:"), ObjC.Str(Encode(url)));
        if (nsUrl == IntPtr.Zero)
        {
            SetAction(NativeStrings.T("browser.badUrl"));
            return;
        }
        ObjC.Send(_web, ObjC.Sel("loadRequest:"), ObjC.Send(ObjC.Class("NSURLRequest"), ObjC.Sel("requestWithURL:"), nsUrl));
        ObjC.Send(_window, ObjC.Sel("makeFirstResponder:"), _web);
    }

    // ---------- 系统回调（主线程） ----------

    private void OnNavigationStarted(IntPtr navigation)
    {
        // OpenAsync 已经为这次跳转建好了等待就沿用；还没完成时又开始一次跳转（脚本跳到登录页之类）：改等新的这次
        if (_navigation is not { Task.IsCompleted: false })
        {
            BeginNavigation();
        }
        _navigationId = navigation;
    }

    private void OnNavigationDone(IntPtr navigation, bool success)
    {
        // 被打断的上一次跳转也会报完成（失败）：只认正在等的这一次
        if (navigation == _navigationId || _navigationId == IntPtr.Zero)
        {
            _navigation?.TrySetResult(success);
        }
        ShowAddress(CurrentUrl());
        UpdateNavButtons();
        _ = ApplyGuardAsync();
        _ = ApplyRecordingAsync();
    }

    private void OnMessage(string message)
    {
        if (message == DomReadyMessage)
        {
            _domReady?.TrySetResult(true);
            _ = ApplyGuardAsync();
            _ = ApplyRecordingAsync();
        }
        else if (message == BrowserScripts.TakeControlMessage)
        {
            Control.TakeOver();
        }
        else if (message.StartsWith(BrowserScripts.DemoMessagePrefix, StringComparison.Ordinal) && _demoSink is { } sink)
        {
            OnDemoMessage(message[BrowserScripts.DemoMessagePrefix.Length..], sink);
        }
    }

    private static unsafe IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitBrowserTarget", IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("fkBack:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnBack, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("fkForward:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnForward, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("fkReload:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnReload, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("fkControl:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnControl, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("fkAddress:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnAddress, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("windowShouldClose:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&OnShouldClose, "c@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:didStartProvisionalNavigation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnStarted, "v@:@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:didFinishNavigation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnFinished, "v@:@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:didFailNavigation:withError:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnFailed, "v@:@@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:didFailProvisionalNavigation:withError:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnFailed, "v@:@@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:didCommitNavigation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnCommitted, "v@:@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:"),
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&OnNewWindow, "@@:@@@@");
        ObjC.class_addMethod(cls, ObjC.Sel("webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:"),
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, nint, IntPtr, void>)&OnMediaPermission, "v@:@@@q@");
        ObjC.class_addMethod(cls, ObjC.Sel("userContentController:didReceiveScriptMessage:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnScriptMessage, "v@:@@");
        var protocol = objc_getProtocol("WKScriptMessageHandler");
        if (protocol != IntPtr.Zero)
        {
            class_addProtocol(cls, protocol);
        }
        ObjC.objc_registerClassPair(cls);
        _targetClass = cls;
        return cls;
    }

    private static void Safe(Action<MacBrowserWindow> action)
    {
        try
        {
            if (_instance is { } self)
            {
                action(self);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("AI 浏览器回调出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnBack(IntPtr self, IntPtr cmd, IntPtr sender) => Safe(w => ObjC.Send(w._web, ObjC.Sel("goBack")));

    [UnmanagedCallersOnly]
    private static void OnForward(IntPtr self, IntPtr cmd, IntPtr sender) => Safe(w => ObjC.Send(w._web, ObjC.Sel("goForward")));

    [UnmanagedCallersOnly]
    private static void OnReload(IntPtr self, IntPtr cmd, IntPtr sender) => Safe(w => ObjC.Send(w._web, ObjC.Sel("reload")));

    [UnmanagedCallersOnly]
    private static void OnControl(IntPtr self, IntPtr cmd, IntPtr sender) => Safe(w =>
    {
        if (w.Control.State == BrowserController.User)
        {
            w.Control.HandBack();
        }
        else
        {
            w.Control.TakeOver();
        }
    });

    [UnmanagedCallersOnly]
    private static void OnAddress(IntPtr self, IntPtr cmd, IntPtr sender) =>
        Safe(w => w.NavigateByUser(ObjC.ToManaged(ObjC.Send(w._address, ObjC.Sel("stringValue"))) ?? ""));

    /// <summary>点关闭只是隐藏：登录状态和网页都留着，任务下次还能用。</summary>
    [UnmanagedCallersOnly]
    private static byte OnShouldClose(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        Safe(w => ObjC.Send(w._window, ObjC.Sel("orderOut:"), IntPtr.Zero));
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnStarted(IntPtr self, IntPtr cmd, IntPtr web, IntPtr navigation) => Safe(w => w.OnNavigationStarted(navigation));

    [UnmanagedCallersOnly]
    private static void OnFinished(IntPtr self, IntPtr cmd, IntPtr web, IntPtr navigation) => Safe(w => w.OnNavigationDone(navigation, true));

    [UnmanagedCallersOnly]
    private static void OnFailed(IntPtr self, IntPtr cmd, IntPtr web, IntPtr navigation, IntPtr error) => Safe(w => w.OnNavigationDone(navigation, false));

    [UnmanagedCallersOnly]
    private static void OnCommitted(IntPtr self, IntPtr cmd, IntPtr web, IntPtr navigation) => Safe(w =>
    {
        w.ShowAddress(w.CurrentUrl());
        w.UpdateNavButtons();
    });

    /// <summary>新窗口（target=_blank、window.open）：在同一个窗口里打开，不另开窗口。</summary>
    [UnmanagedCallersOnly]
    private static IntPtr OnNewWindow(IntPtr self, IntPtr cmd, IntPtr web, IntPtr config, IntPtr action, IntPtr features)
    {
        Safe(w =>
        {
            var request = ObjC.Send(action, ObjC.Sel("request"));
            if (request != IntPtr.Zero && ObjC.Send(request, ObjC.Sel("URL")) != IntPtr.Zero)
            {
                ObjC.Send(w._web, ObjC.Sel("loadRequest:"), request);
            }
        });
        return IntPtr.Zero;
    }

    /// <summary>网页要摄像头 / 麦克风：一律拒绝（WKPermissionDecisionDeny = 2）。</summary>
    [UnmanagedCallersOnly]
    private static void OnMediaPermission(IntPtr self, IntPtr cmd, IntPtr web, IntPtr origin, IntPtr frame, nint type, IntPtr decision)
    {
        try
        {
            ObjCBlock.Invoke(decision, 2);
        }
        catch (Exception ex)
        {
            Log.Warn("拒绝网页的摄像头 / 麦克风请求时出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnScriptMessage(IntPtr self, IntPtr cmd, IntPtr controller, IntPtr message) => Safe(w =>
    {
        // 只收主框架发来的字符串消息
        var frame = ObjC.Send(message, ObjC.Sel("frameInfo"));
        if (frame != IntPtr.Zero && !ObjC.SendReturnBool(frame, ObjC.Sel("isMainFrame")))
        {
            return;
        }
        var body = ObjC.Send(message, ObjC.Sel("body"));
        if (body == IntPtr.Zero || !ObjC.SendReturnBool(body, ObjC.Sel("isKindOfClass:"), ObjC.Class("NSString")))
        {
            return;
        }
        var text = ObjC.ToManaged(body) ?? "";
        // 演示录制报的一步是一小段 JSON（上限和 Windows 一样 8000）；别的消息都很短
        if (text.Length <= 200 || (text.StartsWith(BrowserScripts.DemoMessagePrefix, StringComparison.Ordinal) && text.Length <= 8000 + BrowserScripts.DemoMessagePrefix.Length))
        {
            w.OnMessage(text);
        }
    });

    private const string Objc = "/usr/lib/libobjc.A.dylib";

    [DllImport(Objc)] private static extern IntPtr objc_getProtocol(string name);
    [DllImport(Objc)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addProtocol(IntPtr cls, IntPtr protocol);

    [DllImport(Objc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendRectObj(IntPtr receiver, IntPtr selector, ObjC.NSRect rect, IntPtr obj);

    [DllImport(Objc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendScriptInit(IntPtr receiver, IntPtr selector, IntPtr source, nint time, [MarshalAs(UnmanagedType.I1)] bool mainFrameOnly);

    [DllImport(Objc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUIntObjRet(IntPtr receiver, IntPtr selector, nuint type, IntPtr props);
}
