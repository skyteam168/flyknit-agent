using Flyknit.Client.Mac.Native;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Flyknit.Client.Bridge;
using Flyknit.Client.Mac.Compat;
using Flyknit.Client.Services;
using Photino.NET;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版主窗口：Photino（系统自带的 WKWebView）装同一套 wwwroot 界面，同一个 WebBridge、同一个 AgentHost。
/// 和 Windows 版的差别都在这一层：窗口用透明的系统标题栏（红绿灯落在界面上，见 MacTitleBar），悬浮球和它的任务面板是原生面板（MacFloatingBall、MacTaskPanel）；
/// 托盘换成菜单栏图标，关窗只是藏起来（任务、定时任务、手机派来的活照常跑），从菜单栏「退出」才真的退出。
/// </summary>
public sealed class MacMainWindow : IWindowActions
{
    private readonly PhotinoWindow _window;
    private readonly AgentHost _host;
    private readonly AppSettings _settings;
    private readonly CoreWebView2 _web;
    private bool _topmost;
    private bool _silent;
    private bool _closeHooked;
    private bool _finalQuitStarted;
    private readonly MacWindowKeeper _keeper = new();
    private MacStatusItem? _status;
    private MacFloatingBall? _ball;
    private int _activeRuns;
    private int _pendingConfirms;
    /// <summary>从菜单栏「退出」、服务端要求退出、重新登录时为 true：这时关窗才真的关。</summary>
    private bool _quitting;
    private bool _toldBackground;
    /// <summary>开机自启（--silent）刚启动的几秒里 App 会被激活一次，那次不把窗口叫出来。</summary>
    private DateTime _ignoreActivationUntil;

    /// <summary>这次启动的通道口令（见 Core 的 HostChannel）：只有带着它的消息才交给 WebBridge。</summary>
    private readonly string _token = Flyknit.Core.Platform.HostChannel.NewToken();

    /// <summary>资料库文件、视频、通知图片的本机服务（见 MacLocalFiles）；起不来时为 null，这几样看不了，其他照常。</summary>
    private readonly Flyknit.Core.Platform.LocalFileServer? _files;

    public WebBridge Bridge { get; }

    public Dispatcher Dispatcher { get; }

    /// <summary>退出前问一句（还有任务在跑）。返回 true 表示真的退出。</summary>
    public Func<bool>? ConfirmClose { get; set; }

    /// <summary>第一次关窗藏到后台时提醒员工一句（系统通知）。</summary>
    public Action<string>? BackgroundNotice { get; set; }

    /// <summary>菜单栏图标和窗口都好了（自检用）。</summary>
    public event Action? Ready;

    /// <summary>注销、关机时系统要退出：收好后台服务（Program 接上）。</summary>
    public Action? SystemQuit { get; set; }

    /// <summary>全局快捷键注册成功没有（自检用）。</summary>
    internal bool HotKeyRegistered { get; private set; }

    internal MacWindowKeeper Keeper => _keeper;

    internal MacStatusItem? StatusItem => _status;

    internal MacFloatingBall? Ball => _ball;

    internal AgentHost Host => _host;

    internal Flyknit.Core.Platform.LocalFileServer? Files => _files;

    internal AppSettings Settings => _settings;

    public MacMainWindow(AgentHost host, AppSettings settings)
    {
        _host = host;
        _settings = settings;
        _window = new PhotinoWindow()
            .SetTitle("FlyknitBuddy")
            .SetUseOsDefaultSize(false)
            .SetSize(1180, 800)
            .SetMinSize(760, 520)
            .Center()
            .SetResizable(true)
            .SetContextMenuEnabled(false)
#if DEBUG
            .SetDevToolsEnabled(true)
#else
            .SetDevToolsEnabled(false)
#endif
            .SetJavascriptClipboardAccessEnabled(true)
            .RegisterCustomSchemeHandler(AppScheme.Scheme, (object sender, string scheme, string url, out string contentType) =>
                AppScheme.Open(url, out contentType)!);
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "flyknitbuddy.png");
        if (File.Exists(icon))
        {
            _window.SetIconFile(icon);
        }
        // Photino 的 Invoke 把动作排到主线程（AppKit 只能在主线程上动界面）
        Dispatcher = new Dispatcher(action => _window.Invoke(action));
        MacMain.Dispatcher = Dispatcher;
        _files = MacLocalFiles.Start(host);
        // 宿主发给页面的消息：https://files|media|notices.flyknit.local/ 换成本机服务地址（共用的桥接代码照 Windows 的地址写）
        _web = new CoreWebView2(json => _window.SendWebMessage(_files?.ToPage(json) ?? json));
        _window.RegisterWebMessageReceivedHandler((_, message) =>
        {
            if (Flyknit.Core.Platform.HostChannel.Open(message, _token) is { } inner)
            {
                // 页面发回来的地址换回虚拟主机地址；拖进来的文件按名字和大小对回真实路径
                _web.Receive(_files?.FromPage(inner) ?? inner, MacDrops.Resolve(inner));
            }
            else
            {
                Log.Warn("丢弃一条没带通道口令的页面消息（可能来自预览内容）");
            }
        });
        // 接管了 windowShouldClose: 以后由那边问过了，这里不再问第二遍
        _window.RegisterWindowClosingHandler((_, _) => !_closeHooked && OnClosing());
        _window.RegisterWindowCreatedHandler((_, _) => OnCreated());
        Bridge = new WebBridge(_web, Dispatcher, host, settings, this);
        Bridge.PendingConfirmsChanged += count => Dispatcher.BeginInvoke(() =>
        {
            _status?.SetBadge(count);
            _pendingConfirms = count;
            UpdateBall();
        });
        host.ActiveRunsChanged += count => Dispatcher.BeginInvoke(() =>
        {
            _activeRuns = count;
            UpdateBall();
        });
        // 任务换了一步、计划有进展、暂停 / 继续：悬浮球的进度跟着变
        host.RunStatusChanged += () => Dispatcher.BeginInvoke(UpdateBall);
        // 语音对话在听：悬浮球亮蓝色
        host.Voice.ListeningChanged += _ => Dispatcher.BeginInvoke(UpdateBall);
    }

    /// <summary>加载界面并进入消息循环；真的退出后返回。必须在主线程上调。silent：开机自启，只放菜单栏图标。</summary>
    public void Run(bool silent = false)
    {
        _silent = silent;
        var index = Path.Combine(AppScheme.Root, "index.html");
        if (!File.Exists(index))
        {
            Log.Error($"找不到界面文件：{index}");
        }
        var version = File.Exists(index) ? File.GetLastWriteTimeUtc(index).Ticks : 0;
        _window.Load(new Uri($"{AppScheme.Origin}/index.html?v={version}&lang={_settings.ResolveUiLanguage()}&fk={_token}"));
        _window.WaitForClose();
    }

    public void ShowAndFocus() => Dispatcher.BeginInvoke(ShowNow);

    private void ShowNow()
    {
        if (_keeper.Attached)
        {
            LeaveCompact();
            _keeper.Show();
            return;
        }
        _window.SetMinimized(false);
        Activate();
    }

    // 对话浮窗（悬浮球菜单「打开对话浮窗」，和 Windows 一样）：主窗口缩成 420×640 贴在悬浮球旁边、置顶；
    // 从别处正常打开主窗口时还原原来的大小和位置。
    private const double CompactWidth = 420;
    private const double CompactHeight = 640;
    private bool _compact;
    private ObjC.NSRect? _beforeCompact;
    private bool _zoomedBeforeCompact;

    internal bool Compact => _compact;

    internal void ShowCompact()
    {
        if (!_keeper.Attached || _ball is null)
        {
            ShowNow();
            return;
        }
        var window = _keeper.Window;
        if (!_compact)
        {
            _zoomedBeforeCompact = ObjC.SendReturnBool(window, ObjC.Sel("isZoomed"));
            if (_zoomedBeforeCompact)
            {
                ObjC.Send(window, ObjC.Sel("zoom:"), IntPtr.Zero);
            }
            _beforeCompact = _keeper.IsVisible ? ObjC.SendReturnRect(window, ObjC.Sel("frame")) : null;
            _compact = true;
        }
        var ball = _ball.Frame;
        var area = MacFloatingBall.VisibleAreaAt(ball.X + ball.Width / 2, ball.Y + ball.Height / 2);
        var width = Math.Min(CompactWidth, area.Width - 16);
        var height = Math.Min(CompactHeight, area.Height - 16);
        // 悬浮球在屏幕右半边就放在它左边，否则放右边；底边和悬浮球对齐（Mac 坐标原点在左下角）
        var x = ball.X + ball.Width / 2 > area.X + area.Width / 2 ? ball.X - width - 8 : ball.X + ball.Width + 8;
        x = Math.Clamp(x, area.X + 8, Math.Max(area.X + 8, area.X + area.Width - width - 8));
        var y = Math.Clamp(ball.Y, area.Y + 8, Math.Max(area.Y + 8, area.Y + area.Height - height - 8));
        ObjC.SendRectBool(window, ObjC.Sel("setFrame:display:"), new ObjC.NSRect(x, y, width, height), true);
        _window.SetTopMost(true);
        _keeper.Show();
    }

    private void LeaveCompact()
    {
        if (!_compact)
        {
            return;
        }
        _compact = false;
        _window.SetTopMost(_topmost);
        if (_beforeCompact is { } frame)
        {
            ObjC.SendRectBool(_keeper.Window, ObjC.Sel("setFrame:display:"), frame, true);
        }
        else
        {
            ObjC.SendRectBool(_keeper.Window, ObjC.Sel("setFrame:display:"), new ObjC.NSRect(0, 0, 1180, 800), true);
            ObjC.Send(_keeper.Window, ObjC.Sel("center"));
        }
        if (_zoomedBeforeCompact)
        {
            ObjC.Send(_keeper.Window, ObjC.Sel("zoom:"), IntPtr.Zero);
        }
    }

    /// <summary>真的退出（菜单栏「退出」、服务端要求、重新登录）：还有任务在跑会先问。</summary>
    public void Quit() => Dispatcher.BeginInvoke(() =>
    {
        if (_finalQuitStarted)
        {
            return;
        }
        Log.Info($"退出流程：开始（已确认过：{_quitting}）");
        if (!_quitting && ConfirmClose is { } ask)
        {
            if (_keeper.Attached && !_keeper.IsVisible)
            {
                // 要问「确定退出吗」时窗口得在前面
                _keeper.Show();
            }
            if (!ask())
            {
                return;
            }
        }
        _quitting = true;
        _finalQuitStarted = true;
        Log.Info("退出流程：收尾后结束进程");
        // 收尾最多要几秒（停后台服务）：先把窗口、悬浮球、面板都收起来，员工看到的是马上退了
        _translatePopup?.Close();
        _taskPanel?.Hide();
        _ball?.Hide();
        if (_keeper.Attached)
        {
            _keeper.Hide();
        }
        // 先收尾（存设置、停后台服务、要重开的话重开），再让 AppKit 结束进程。
        // 不靠关窗：Photino 是「最后一个窗口关了 → terminate」，进程直接结束，Run() 之后的代码走不到
        try
        {
            FinalQuit?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn("退出收尾出错", ex);
        }
        if (OperatingSystem.IsMacOS())
        {
            // 收尾已经做完（设置存好、后台服务停了）。CI 里看到 [NSApp terminate:] 之后进程卡在 .NET 的退出处理里，
            // 要等看门狗 3 秒后强杀；这里直接结束进程。WebKit 的子进程会跟着父进程退出
            Log.Info("退出流程：结束进程");
            _exit(0);
        }
        _window.Close();
    });

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern void _exit(int status);

    /// <summary>真的退出前的收尾（Program 接上：存设置、停后台服务、需要时重开）。</summary>
    public Action? FinalQuit { get; set; }

    private void OnCreated()
    {
        _keeper.Attach("FlyknitBuddy");
        MacDrops.Install(_keeper.Window);
        // 标题栏透明、红绿灯落在界面上（以前深色模式下是一条黑色横条）；
        // 进出全屏告诉页面：全屏时红绿灯藏进系统顶栏，页面给它们留的那一行要收起来，不然顶上空一块
        MacTitleBar.FullScreenChanged = full => Bridge.Post(new { type = "window.state", maximized = _window.Maximized, fullscreen = full });
        MacTitleBar.Install(_keeper.Window);
        // 分享链接：被链接拉起时事件在 run 之后才到，这里（run 之前）就要登记
        MacUrlHandler.Install(id => DeliverShare(id, 40));
        // 已经登录了还双击开通文件（IT 又发了一次）：不用再开通，拿出窗口说一声
        MacUrlHandler.OnProvisionFile = _ =>
        {
            ShowNow();
            BackgroundNotice?.Invoke(NativeStrings.T("login.alreadySignedIn"));
        };
        MacServices.Install(OnShellRequest);
        // 红色关闭按钮：OnClosing 返回 true = 不关
        _closeHooked = _keeper.HookClose(() => !OnClosing());
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "flyknitbuddy.png");
        _status = MacStatusItem.TryCreate(icon);
        _status?.SetMenu(Menu());
        // 安全中心的开关（截图提问、命令行接入）启动后才从服务端拉到，之后 IT 也可能改：隔一会儿看一眼，变了才重建菜单
        _menuTimer = new System.Threading.Timer(_ => Dispatcher.BeginInvoke(RefreshMenuIfChanged), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        _status?.OnAppActivated(() =>
        {
            // 点程序坞图标、Cmd-Tab 切回来：窗口藏着就叫出来
            if (!_quitting && DateTime.UtcNow >= _ignoreActivationUntil && _keeper.Attached && !_keeper.IsVisible)
            {
                _keeper.Show();
            }
            else if (_keeper.Attached)
            {
                // 系统先发「回到前台」，再把焦点窗口还回去：等这一轮做完再看，还没有焦点窗口才补上
                Dispatcher.BeginInvoke(_keeper.RestoreKey);
            }
        });
        CreateBall(icon);
        // 菜单栏补「编辑」（⌘C / ⌘V 在输入框里才好用）和「退出」
        MacMenus.Ensure();
        // Cmd+Q、程序坞「退出」走我们的退出（还有任务在跑先问）；注销关机不拦
        MacAppHooks.HookTerminate(Quit, () => SystemQuit?.Invoke());
        RegisterHotKey();
        if (_silent && CanHide)
        {
            _ignoreActivationUntil = DateTime.UtcNow.AddSeconds(3);
            _keeper.Hide();
        }
        Log.Info($"Mac 主窗口就绪：窗口{(_keeper.Attached ? "已找到" : "没找到")}，关窗{(_closeHooked ? "已接管" : "没接管")}，菜单栏图标{(_status is null ? "没建成" : "已建")}，悬浮球{(_ball is null ? "没建成" : _ball.IsVisible ? "已显示" : "已建未显示")}");
        Ready?.Invoke();
    }

    /// <summary>能藏到后台：找到了窗口、接管了关窗、有菜单栏图标可以叫回来。缺一样就不藏，免得窗口找不回。</summary>
    private bool CanHide => _keeper.Attached && _closeHooked && _status is not null;

    private void RegisterHotKey()
    {
        var resolved = Flyknit.Core.Settings.Shortcuts.Resolve(_settings.Shortcuts);
        // 界面里的快捷键（⌘[ 切对话、⌘F 查找……）和菜单栏撞上时，菜单先吃掉按键：让给界面
        MacMenus.ReleaseKeys(resolved.Where(p => Flyknit.Core.Settings.Shortcuts.Find(p.Key) is { Global: false }).Select(p => p.Value));
        HotKeyRegistered = MacAppHooks.SetHotKey(resolved.GetValueOrDefault("window.toggle"), ToggleNow);
        TranslateHotKeyRegistered = MacAppHooks.SetHotKey(MacAppHooks.TranslateId, "selection.translate",
            resolved.GetValueOrDefault("selection.translate"), () => _ = TranslateSelectionAsync());
        ScreenshotHotKeyRegistered = MacAppHooks.SetHotKey(MacAppHooks.ScreenshotId, "screenshot.ask",
            resolved.GetValueOrDefault("screenshot.ask"), () => _ = AskWithScreenshotAsync());
        // 录音纪要、语音对话：和 Windows 一样只是叫出主窗口、交给界面（没在录就打开录音纪要页；开关没开界面会提示）
        MeetingHotKeyRegistered = MacAppHooks.SetHotKey(MacAppHooks.MeetingId, "meeting.toggle",
            resolved.GetValueOrDefault("meeting.toggle"), () =>
            {
                ShowNow();
                Bridge.Post(new { type = "meeting.hotkey" });
            });
        VoiceHotKeyRegistered = MacAppHooks.SetHotKey(MacAppHooks.VoiceId, "voice.toggle",
            resolved.GetValueOrDefault("voice.toggle"), () =>
            {
                ShowNow();
                Bridge.Post(new { type = "voice.hotkey" });
            });
    }

    /// <summary>截图提问 / 录音纪要 / 语音对话的全局快捷键注册成功没有（自检用）。</summary>
    internal bool ScreenshotHotKeyRegistered { get; private set; }
    internal bool MeetingHotKeyRegistered { get; private set; }
    internal bool VoiceHotKeyRegistered { get; private set; }

    // —— 截图提问 ——

    private bool _capturingScreen;
    private bool _screenAccessRequested;

    /// <summary>截图提问这会儿能不能用（IT 在安全中心关了就不显示入口）。</summary>
    private bool ScreenshotAllowed => _host.Security.On(Flyknit.Core.Security.SecuritySettings.ScreenshotAsk);

    /// <summary>
    /// 框选屏幕的一块，作为附件开一个新对话，员工接着打字问就行（和 Windows 同一条路：界面收到 screenshot.taken）。
    /// 截之前先把悬浮球和主窗口藏起来，截的是员工正在看的东西。
    /// </summary>
    internal async Task AskWithScreenshotAsync()
    {
        if (_capturingScreen)
        {
            return;
        }
        if (!ScreenshotAllowed)
        {
            BackgroundNotice?.Invoke(NativeStrings.T("screenshot.blocked"));
            return;
        }
        if (!MacScreenCapture.HasAccess())
        {
            // 没权限时系统只给桌面背景，截了也没用。第一次按：系统自己弹授权框；以后再按系统不弹了，
            // 直接把「屏幕录制」设置页打开 —— 只发通知的话通知也可能不弹，员工看到的就是「按了没反应」
            Log.Info("截图提问：没有屏幕录制权限，请员工去系统设置打开");
            if (!_screenAccessRequested)
            {
                _screenAccessRequested = true;
                MacScreenCapture.RequestAccess();
            }
            else
            {
                MacScreenCapture.OpenPermissionSettings();
            }
            BackgroundNotice?.Invoke(NativeStrings.T("screenshot.permission.mac"));
            return;
        }
        _capturingScreen = true;
        var ballVisible = _ball?.IsVisible == true;
        var mainVisible = _keeper.IsVisible;
        try
        {
            if (ballVisible)
            {
                _ball!.Hide();
            }
            if (mainVisible)
            {
                _keeper.Hide();
            }
            await Task.Delay(250); // 等窗口真正消失、桌面重绘完
            var path = await MacScreenCapture.CaptureAsync(Flyknit.Client.Services.AppPaths.Temp);
            await OnMain(() =>
            {
                if (path is null)
                {
                    if (mainVisible)
                    {
                        ShowNow();
                    }
                    return null;
                }
                Log.Info("截图提问：已截取一块屏幕");
                ShowNow();
                Bridge.Post(new { type = "screenshot.taken", attachment = AttachmentDto.FromPath(path) });
                return null;
            });
        }
        catch (Exception ex)
        {
            Log.Warn("截图提问失败", ex);
            // 截之前把主窗口藏起来了，出错也要拿回来，不然员工以为程序没了
            if (mainVisible)
            {
                try { await OnMain(() => { ShowNow(); return null; }); }
                catch (Exception showEx) { Log.Warn("恢复主窗口失败", showEx); }
            }
        }
        finally
        {
            if (ballVisible)
            {
                await OnMain(() => { _ball?.Show(); return null; });
            }
            _capturingScreen = false;
        }
    }

    /// <summary>划词翻译的全局快捷键注册成功没有（自检用）。</summary>
    internal bool TranslateHotKeyRegistered { get; private set; }

    // —— 划词翻译 ——

    private MacTranslatePopup? _translatePopup;
    private bool _capturingSelection;

    internal MacTranslatePopup? TranslatePopup => _translatePopup;

    /// <summary>把一段代码排到主线程上做，等它做完拿结果（剪贴板、发按键要在主线程上）。</summary>
    private Task<object?> OnMain(Func<object?> work)
    {
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                done.TrySetResult(work());
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>
    /// 读出前台程序里选中的文字，在鼠标旁边弹出译文。什么都没选中（或者没有辅助功能权限）也照样弹出来，
    /// 员工可以直接在里面输入或粘贴。
    /// </summary>
    internal async Task TranslateSelectionAsync()
    {
        if (_capturingSelection)
        {
            return; // 上一次还在取词，连按热键不重复弹
        }
        _capturingSelection = true;
        try
        {
            var anchor = (Native.ObjC.NSPoint)(await OnMain(() =>
                Native.ObjC.SendReturnPoint(Native.ObjC.Class("NSEvent"), Native.ObjC.Sel("mouseLocation"))))!;
            (MacSelection.Outcome Outcome, string Text) captured;
            try
            {
                captured = await MacSelection.CaptureAsync(OnMain);
            }
            catch (Exception ex)
            {
                Log.Warn("划词翻译：读取选中文字失败", ex);
                captured = (MacSelection.Outcome.Ok, "");
            }
            if (captured.Outcome != MacSelection.Outcome.Ok)
            {
                Log.Info($"划词翻译：没有读选区（{captured.Outcome}）");
            }
            var (text, truncated) = Flyknit.Core.Translation.SelectionTranslation.Clean(captured.Text);
            await OnMain(() =>
            {
                // 取完词再关旧的：热键可能就是在旧浮窗里选了字按的
                _translatePopup = MacTranslatePopup.Open(_host.Server, _settings, NativeStrings.Language, Dispatcher.BeginInvoke,
                    text, anchor, truncated, captured.Outcome == MacSelection.Outcome.NoPermission, captured.Outcome == MacSelection.Outcome.SecureInput);
                if (_translatePopup is { } popup)
                {
                    popup.ContinueRequested += ContinueTranslation;
                    popup.Closed += () =>
                    {
                        if (_translatePopup == popup)
                        {
                            _translatePopup = null;
                        }
                    };
                }
                return null;
            });
        }
        catch (Exception ex)
        {
            Log.Error("划词翻译出错", ex);
        }
        finally
        {
            _capturingSelection = false;
        }
    }

    /// <summary>把这段文字带到主窗口的翻译模式里，开一个正式的会话接着聊。</summary>
    private void ContinueTranslation(string text, string to)
    {
        ShowNow();
        Bridge.Post(new { type = "app.translate", text, from = "auto", to });
    }

    private string HotkeyText(string commandId) =>
        Flyknit.Core.Platform.MacKeys.Display(Flyknit.Core.Settings.Shortcuts.Resolve(_settings.Shortcuts).GetValueOrDefault(commandId));

    /// <summary>全局快捷键：窗口在最前面就收起，否则拿出来（和 Windows 一样）。</summary>
    private void ToggleNow()
    {
        if (CanHide && _keeper.IsFrontmost)
        {
            _keeper.Hide();
        }
        else
        {
            ShowNow();
        }
    }

    /// <summary>点红色关闭按钮：藏到后台（返回 true = 不关）。真的退出时问一句。</summary>
    private bool OnClosing()
    {
        if (_quitting)
        {
            return false;
        }
        Log.Info($"点了关闭：{(CanHide ? "藏到后台" : "不能藏，走退出流程")}");
        if (CanHide)
        {
            _keeper.Hide();
            if (!_toldBackground)
            {
                _toldBackground = true;
                BackgroundNotice?.Invoke(NativeStrings.T("tray.stillRunning"));
            }
            return true;
        }
        // 菜单栏图标没建成时没地方叫回窗口：关窗就是退出（走同一个退出流程，有任务先问）
        Quit();
        return true;
    }

    // —— 悬浮球 ——

    private void CreateBall(string icon)
    {
        _ball = MacFloatingBall.TryCreate(_settings, icon);
        if (_ball is null)
        {
            return;
        }
        _ball.Clicked += ToggleNow;
        _ball.FilesDropped += OnFilesDropped;
        _ball.MenuItems = BallMenu;
        _ball.HoverChanged += OnBallHover;
        if (_settings.ShowBall)
        {
            _ball.Show();
        }
    }

    private void UpdateBall()
    {
        var runs = _host.RunSnapshots();
        _ball?.SetState(_activeRuns, _pendingConfirms, runs, _host.Voice.Listening);
        if (_taskPanel is { IsVisible: true } panel)
        {
            panel.Update(runs);
        }
    }

    // —— 悬浮球任务面板 ——

    private MacTaskPanel? _taskPanel;
    private bool _overBall;
    private bool _overPanel;
    private System.Threading.Timer? _panelTick;

    internal MacTaskPanel? TaskPanel => _taskPanel;

    /// <summary>主线程上过一会儿再做（Photino 的 Invoke 排到主线程）。</summary>
    private void After(int milliseconds, Action action) =>
        _ = Task.Delay(milliseconds).ContinueWith(_ => Dispatcher.BeginInvoke(action), TaskScheduler.Default);

    /// <summary>鼠标停在悬浮球上、有任务在跑：稍等一下弹出任务面板（划过去不弹）。</summary>
    private void OnBallHover(bool over)
    {
        _overBall = over;
        if (over && _activeRuns > 0)
        {
            After(350, () =>
            {
                if (_overBall && _activeRuns > 0)
                {
                    ShowTaskPanel();
                }
            });
        }
        ScheduleHidePanel();
    }

    internal void ShowTaskPanel()
    {
        if (_ball is null)
        {
            return;
        }
        if (_taskPanel is null)
        {
            _taskPanel = MacTaskPanel.TryCreate(_settings.Theme);
            if (_taskPanel is null)
            {
                return;
            }
            _taskPanel.HoverChanged += over =>
            {
                _overPanel = over;
                if (!over)
                {
                    ScheduleHidePanel();
                }
            };
            _taskPanel.OpenRequested += OpenConversation;
            _taskPanel.PauseRequested += id => _host.Pause(id);
            _taskPanel.ResumeRequested += id => _host.Resume(id);
            _taskPanel.StopRequested += id =>
            {
                _host.Resume(id);
                _host.Stop(id);
            };
            _taskPanel.InterjectRequested += (id, text, mode) =>
            {
                // 这一轮刚好结束了：照常作为新的一句发出去，免得白打
                if (!_host.Interject(id, text, mode, null) && !_host.SendAfterRun(id, text))
                {
                    BackgroundNotice?.Invoke(NativeStrings.T("ball.panel.ended"));
                }
            };
        }
        _taskPanel.Update(_host.RunSnapshots());
        _taskPanel.ShowNear(_ball.Frame);
        // 面板开着时每秒刷新一次用时
        _panelTick ??= new System.Threading.Timer(_ => Dispatcher.BeginInvoke(() =>
        {
            if (_taskPanel is { IsVisible: true } panel)
            {
                panel.Update(_host.RunSnapshots());
            }
        }), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>鼠标离开悬浮球和面板一会儿后收起；正在面板里打插话时不收。</summary>
    private void ScheduleHidePanel() => After(600, () =>
    {
        if (_taskPanel is { IsVisible: true } panel && !_overBall && !_overPanel && !panel.Editing)
        {
            panel.Hide();
        }
    });

    private void OpenConversation(string conversationId)
    {
        ShowNow();
        Bridge.Post(new { type = "app.openConversation", conversationId });
    }

    /// <summary>
    /// 访达右键「服务」：和 Windows 资源管理器右键菜单同样的处理（App.xaml.cs 的 OnShellTimer）。
    /// 程序刚被服务拉起来时界面还没加载好：每半秒看一次，最多等 20 秒。
    /// </summary>
    private void OnShellRequest(Flyknit.Core.Setup.ShellAction action, IReadOnlyList<string> paths) => DeliverShellRequest(action, paths, 40);

    private void DeliverShellRequest(Flyknit.Core.Setup.ShellAction action, IReadOnlyList<string> paths, int triesLeft)
    {
        if (!_settings.ExplorerMenu)
        {
            Log.Info("访达服务：设置里关了右键菜单，不处理");
            return;
        }
        if (!Bridge.UiReady)
        {
            if (triesLeft > 0)
            {
                After(500, () => DeliverShellRequest(action, paths, triesLeft - 1));
            }
            return;
        }
        ShowNow();
        if (action == Flyknit.Core.Setup.ShellAction.Workspace)
        {
            // 和 Windows 一样：多选文件夹时只取最后一个
            var folder = paths[^1];
            if (!Directory.Exists(folder))
            {
                return;
            }
            var full = AppSettings.NormalizeDir(folder);
            _settings.AddWorkspace(full);
            _settings.Save();
            Bridge.Post(new { type = "shell.request", action = "workspace", path = full });
            return;
        }
        var attachments = paths.Where(File.Exists).Select(AttachmentDto.FromPath).ToList();
        if (attachments.Count > 0)
        {
            Bridge.Post(new { type = "shell.request", action = action.ToString().ToLowerInvariant(), attachments });
        }
    }

    /// <summary>点了 flyknit://share/编号：等界面好了（刚被链接拉起时最多等 20 秒），打开窗口交给界面去看这份分享。</summary>
    private void DeliverShare(string id, int triesLeft)
    {
        if (!Bridge.UiReady)
        {
            if (triesLeft > 0)
            {
                After(500, () => DeliverShare(id, triesLeft - 1));
            }
            return;
        }
        ShowNow();
        Bridge.Post(new { type = "share.open", id });
    }

    /// <summary>文件拖到悬浮球上：打开主窗口，加进输入框的附件（和 Windows 一样只收文件，不收文件夹）。</summary>
    private void OnFilesDropped(string[] files)
    {
        ShowNow();
        var attachments = files.Where(File.Exists).Select(AttachmentDto.FromPath).ToList();
        if (attachments.Count > 0)
        {
            Bridge.Post(new { type = "files.added", attachments });
        }
    }

    private IReadOnlyList<MacFloatingBall.MenuEntry?> BallMenu() => new MacFloatingBall.MenuEntry?[]
    {
        new(NativeStrings.T("ball.menu.open"), ShowNow),
        new(NativeStrings.T("ball.menu.compact"), ShowCompact),
        new(NativeStrings.T("tray.newChat"), NewChat),
        // 点悬浮球不会把员工正在用的程序切走（不激活程序的面板），所以选中的字还在那里
        new(MenuText(NativeStrings.T("ball.menu.translate"), HotkeyText("selection.translate")), () => _ = TranslateSelectionAsync()),
        ScreenshotAllowed ? new(MenuText(NativeStrings.T("ball.menu.screenshot"), HotkeyText("screenshot.ask")), () => _ = AskWithScreenshotAsync()) : null,
        null,
        // 只是这次隐藏：设置不变，下次启动照常显示
        new(NativeStrings.T("ball.menu.hide"), () =>
        {
            _ball?.Hide();
            _status?.SetMenu(Menu());
        }),
        new(NativeStrings.T("ball.menu.disable"), () => SetBallEnabled(false)),
        null,
        new(NativeStrings.T("tray.exitApp"), Quit),
    };

    /// <summary>菜单栏「显示悬浮球」、悬浮球「停用」：记进设置，下次启动也照这个来。</summary>
    private void SetBallEnabled(bool on)
    {
        _settings.ShowBall = on;
        _settings.Save();
        if (on)
        {
            _ball?.Show();
        }
        else
        {
            _ball?.Hide();
            BackgroundNotice?.Invoke(NativeStrings.T("ball.disabled.mac"));
        }
        _status?.SetMenu(Menu());
    }

    /// <summary>菜单项文字后面带上快捷键（Mac 的菜单项右边的快捷键只能是本程序的，全局的写在文字里）。</summary>
    private static string MenuText(string text, string hotkey) => hotkey.Length == 0 ? text : $"{text}    {hotkey}";

    private void NewChat()
    {
        ShowNow();
        Bridge.Post(new { type = "app.focusInput" });
    }

    private IReadOnlyList<MacStatusItem.Item?> Menu() => new MacStatusItem.Item?[]
    {
        new(NativeStrings.T("tray.open"), ShowNow),
        new(NativeStrings.T("tray.newChat"), NewChat),
        ScreenshotAllowed ? new(MenuText(NativeStrings.T("ball.menu.screenshot"), HotkeyText("screenshot.ask")), () => _ = AskWithScreenshotAsync()) : null,
        new(MenuText(NativeStrings.T("tray.meeting"), HotkeyText("meeting.toggle")), () =>
        {
            ShowNow();
            Bridge.Post(new { type = "meeting.open" });
        }),
        new(NativeStrings.T("tray.settings"), () =>
        {
            ShowNow();
            Bridge.Post(new { type = "app.openSettings" });
        }),
        null,
        new(NativeStrings.T("tray.ball"), () => SetBallEnabled(!(_settings.ShowBall && _ball?.IsVisible == true)),
            _settings.ShowBall && _ball?.IsVisible == true),
        // 命令行 flyknit：IT 开了「命令行 / IDE 接入」、程序里带着、还没装到 PATH 时才显示
        CliInstallOffered ? new(NativeStrings.T("tray.installCli"), () => _ = InstallCliAsync()) : null,
        null,
        new(NativeStrings.T("tray.exitApp"), Quit),
    };

    private System.Threading.Timer? _menuTimer;
    private string _menuState = "";

    private void RefreshMenuIfChanged()
    {
        var state = $"{ScreenshotAllowed}|{CliInstallOffered}";
        if (state == _menuState)
        {
            return;
        }
        _menuState = state;
        _status?.SetMenu(Menu());
    }

    private bool CliInstallOffered =>
        _host.Security.On(Flyknit.Core.Security.SecuritySettings.CliAccess, fallback: false) && MacCliInstaller.Bundled && !MacCliInstaller.Installed;

    private async Task InstallCliAsync()
    {
        var ok = await MacCliInstaller.InstallAsync();
        await OnMain(() =>
        {
            _status?.SetMenu(Menu());
            return null;
        });
        if (ok)
        {
            BackgroundNotice?.Invoke(NativeStrings.T("cli.installed.mac"));
        }
    }

    /// <summary>是 / 否对话框（在窗口上弹）。</summary>
    public bool Ask(string message) =>
        _window.ShowMessage("FlyknitBuddy", message, PhotinoDialogButtons.YesNo, PhotinoDialogIcon.Question) == PhotinoDialogResult.Yes;

    // —— IWindowActions ——

    public void HideMain()
    {
        if (CanHide)
        {
            _keeper.Hide();
        }
        else
        {
            _window.SetMinimized(true);
        }
    }

    public void MinimizeMain() => _window.SetMinimized(true);

    public void SetBackground(string color)
    {
        // 标题栏透明、内容顶到最上面，底色全由页面自己画；只把窗口外观（深 / 浅）跟上，红绿灯失去焦点时的灰色才看得清
        if (TryLuminance(color, out var luminance))
        {
            Dispatcher.BeginInvoke(() => MacTitleBar.SetDark(luminance < 0.5));
        }
    }

    /// <summary>#rgb / #rrggbb 的亮度（0 黑 … 1 白）。</summary>
    internal static bool TryLuminance(string? color, out double luminance)
    {
        luminance = 0;
        var hex = color?.Trim().TrimStart('#') ?? "";
        if (hex.Length == 3)
        {
            hex = string.Concat(hex.Select(c => $"{c}{c}"));
        }
        if (hex.Length != 6 || !int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
        {
            return false;
        }
        luminance = (0.299 * ((rgb >> 16) & 0xFF) + 0.587 * ((rgb >> 8) & 0xFF) + 0.114 * (rgb & 0xFF)) / 255;
        return true;
    }

    public bool ToggleTopmost()
    {
        _topmost = !_topmost;
        _window.SetTopMost(_topmost);
        return _topmost;
    }

    public void RequestAttention() => Activate();

    public void LanguageChanged(string language)
    {
        NativeStrings.Language = language;
        Dispatcher.BeginInvoke(() =>
        {
            _status?.SetMenu(Menu());
            UpdateBall();
        });
    }

    public IReadOnlyList<string> PickFiles(string? filter = null) =>
        _window.ShowOpenFile("FlyknitBuddy", null, true, Filters(filter)) ?? Array.Empty<string>();

    public string? PickFolder() =>
        _window.ShowOpenFolder("FlyknitBuddy", null, false)?.FirstOrDefault();

    public string? PickSaveFile(string defaultName, string filter)
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var path = _window.ShowSaveFile("FlyknitBuddy", Path.Combine(dir, defaultName), Filters(filter));
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>
    /// 分享长图：界面已经把长图挪到左上角（features/share/SharePoster）。Windows 用 DevTools 把页面撑到长图大小再截，
    /// WKWebView 没有这个，所以临时把网页视图的大小改成（宽，高）、顶边对齐（窗口外的部分看不见，但截得到），
    /// 截下左上角这一块，按倍率画成 PNG，马上改回原来的大小。
    /// </summary>
    public async Task<byte[]?> CapturePageAsync(int width, int height, double scale)
    {
        var web = MacDrops.WebView;
        if (web == IntPtr.Zero)
        {
            Log.Warn("分享长图：没找到网页视图");
            return null;
        }
        ObjC.NSRect original = default;
        var image = IntPtr.Zero;
        try
        {
            await MacMain.Run(() =>
            {
                original = ObjC.SendReturnRect(web, ObjC.Sel("frame"));
                var parent = ObjC.Send(web, ObjC.Sel("superview"));
                var flipped = parent != IntPtr.Zero && ObjC.SendReturnBool(parent, ObjC.Sel("isFlipped"));
                // 不翻转的父视图原点在左下角：要让顶边不动，新的 y = 原来的顶边 - 新高度
                var y = flipped ? original.Y : original.Y + original.Height - height;
                ObjC.SendRect(web, ObjC.Sel("setFrame:"), new ObjC.NSRect(original.X, y, width, height));
                return true;
            });
            await Task.Delay(400); // 等重新排版、画好
            image = await HtmlImageRenderer.SnapshotAsync(web, width, height);
            if (image == IntPtr.Zero)
            {
                Log.Warn("分享长图：截图失败");
                return null;
            }
            var img = image;
            return await MacMain.Run(() => HtmlImageRenderer.ToPng(img, (int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("生成分享图片失败", ex);
            return null;
        }
        finally
        {
            var img = image;
            var frame = original;
            await MacMain.Run(() =>
            {
                if (frame.Width > 0)
                {
                    ObjC.SendRect(web, ObjC.Sel("setFrame:"), frame);
                }
                if (img != IntPtr.Zero)
                {
                    ObjC.Send(img, ObjC.Sel("release"));
                }
                return true;
            });
        }
    }

    public bool CopyPng(byte[] png)
    {
        try
        {
            // 写进临时文件，交给 osascript 放进剪贴板（PNG 类型）。文件名、内容都不进脚本源码
            var file = Path.Combine(Path.GetTempPath(), $"flyknit-share-{Guid.NewGuid():N}.png");
            File.WriteAllBytes(file, png);
            var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv\nset the clipboard to (read (POSIX file (item 1 of argv)) as «class PNGf»)\nend run");
            psi.ArgumentList.Add(file);
            using var p = Process.Start(psi);
            var ok = p is not null && p.WaitForExit(5000) && p.ExitCode == 0;
            try { File.Delete(file); } catch (Exception) { /* 临时文件，删不掉也无妨 */ }
            return ok;
        }
        catch (Exception ex)
        {
            Log.Warn("复制图片到剪贴板失败", ex);
            return false;
        }
    }

    public bool IsMaximized => _window.Maximized;

    public bool ToggleMaximize()
    {
        var target = !_window.Maximized;
        _window.SetMaximized(target);
        return target;
    }

    public void StartResize(string direction)
    {
        // 系统窗口边框自己能拖动改大小
    }

    public void StartDrag()
    {
        // 标题栏透明后网页盖住了它：页面在拖动区域按下鼠标时请这里拖（见 MacTitleBar）
        Dispatcher.BeginInvoke(MacTitleBar.Drag);
    }

    public void RefreshHotkey() => Dispatcher.BeginInvoke(RegisterHotKey);

    // ---------- 面板拆成独立窗口（task.md B5） ----------
    // 和 Windows 版一样：还是同一套界面（URL 带 panel=对话 ID，只显示面板），同一个宿主和桥接；
    // 消息通道用同一个口令，页面发来的地址照样换回虚拟主机地址。只开一个，再拆另一个对话时换成那个对话。
    private PhotinoWindow? _panelWindow;
    private string _panelConversation = "";

    public bool OpenPanelWindow(string conversationId, string query)
    {
        Dispatcher.BeginInvoke(() => ShowPanelWindow(conversationId, query));
        return true;
    }

    private void ShowPanelWindow(string conversationId, string query)
    {
        _panelConversation = conversationId;
        var index = Path.Combine(AppScheme.Root, "index.html");
        var version = File.Exists(index) ? File.GetLastWriteTimeUtc(index).Ticks : 0;
        var url = new Uri($"{AppScheme.Origin}/index.html?v={version}&{query}&fk={_token}");
        if (_panelWindow is { } open)
        {
            open.Load(url);
            return;
        }
        var window = new PhotinoWindow(_window)
            .SetTitle("FlyknitBuddy")
            .SetUseOsDefaultSize(false)
            .SetSize(720, 760)
            .SetMinSize(380, 320)
            .SetResizable(true)
            .SetContextMenuEnabled(false)
#if DEBUG
            .SetDevToolsEnabled(true)
#else
            .SetDevToolsEnabled(false)
#endif
            .SetJavascriptClipboardAccessEnabled(true)
            .RegisterCustomSchemeHandler(AppScheme.Scheme, (object sender, string scheme, string u, out string contentType) =>
                AppScheme.Open(u, out contentType)!);
        var web = new CoreWebView2(json => window.SendWebMessage(_files?.ToPage(json) ?? json));
        window.RegisterWebMessageReceivedHandler((_, message) =>
        {
            if (Flyknit.Core.Platform.HostChannel.Open(message, _token) is { } inner)
            {
                web.Receive(_files?.FromPage(inner) ?? inner, MacDrops.Resolve(inner));
            }
        });
        window.RegisterWindowClosingHandler((_, _) =>
        {
            Bridge.DetachView(web);
            _panelWindow = null;
            Bridge.Post(new { type = "panelWindow.closed", conversationId = _panelConversation });
            return false; // 不拦：直接关
        });
        Bridge.AttachView(web);
        _panelWindow = window;
        window.Load(url);
        // 子窗口的 WaitForClose 只是把窗口建出来，不会再开一个消息循环
        window.WaitForClose();
    }

    public void ClosePanelWindow() => Dispatcher.BeginInvoke(() => _panelWindow?.Close());

    private void Activate()
    {
        // Photino 没有「激活窗口」：置顶一下再取消，把窗口带到最前
        _window.SetTopMost(true);
        if (!_topmost)
        {
            _window.SetTopMost(false);
        }
    }

    /// <summary>「Word 文档|*.docx;*.doc|所有文件|*.*」→ Photino 的（名称，扩展名）列表。</summary>
    internal static (string Name, string[] Extensions)[] Filters(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return Array.Empty<(string, string[])>();
        }
        var parts = filter.Split('|');
        var list = new List<(string, string[])>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var exts = parts[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (exts.Any(e => e is "*.*" or "*"))
            {
                continue;
            }
            list.Add((parts[i].Trim(), exts));
        }
        return list.ToArray();
    }
}
