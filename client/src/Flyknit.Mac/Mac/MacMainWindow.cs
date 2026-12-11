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
/// 和 Windows 版的差别都在这一层：窗口用系统标题栏（红绿灯），没有悬浮球；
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
    private readonly MacWindowKeeper _keeper = new();
    private MacStatusItem? _status;
    /// <summary>从菜单栏「退出」、服务端要求退出、重新登录时为 true：这时关窗才真的关。</summary>
    private bool _quitting;
    private bool _toldBackground;
    /// <summary>开机自启（--silent）刚启动的几秒里 App 会被激活一次，那次不把窗口叫出来。</summary>
    private DateTime _ignoreActivationUntil;

    /// <summary>这次启动的通道口令（见 Core 的 HostChannel）：只有带着它的消息才交给 WebBridge。</summary>
    private readonly string _token = Flyknit.Core.Platform.HostChannel.NewToken();

    public WebBridge Bridge { get; }

    public Dispatcher Dispatcher { get; }

    /// <summary>退出前问一句（还有任务在跑）。返回 true 表示真的退出。</summary>
    public Func<bool>? ConfirmClose { get; set; }

    /// <summary>第一次关窗藏到后台时提醒员工一句（系统通知）。</summary>
    public Action<string>? BackgroundNotice { get; set; }

    /// <summary>菜单栏图标和窗口都好了（自检用）。</summary>
    public event Action? Ready;

    internal MacWindowKeeper Keeper => _keeper;

    internal MacStatusItem? StatusItem => _status;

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
        _web = new CoreWebView2(json => _window.SendWebMessage(json));
        _window.RegisterWebMessageReceivedHandler((_, message) =>
        {
            if (Flyknit.Core.Platform.HostChannel.Open(message, _token) is { } inner)
            {
                _web.Receive(inner);
            }
            else
            {
                Log.Warn("丢弃一条没带通道口令的页面消息（可能来自预览内容）");
            }
        });
        _window.RegisterWindowClosingHandler((_, _) => OnClosing());
        _window.RegisterWindowCreatedHandler((_, _) => OnCreated());
        Bridge = new WebBridge(_web, Dispatcher, host, settings, this);
        Bridge.PendingConfirmsChanged += count => Dispatcher.BeginInvoke(() => _status?.SetBadge(count));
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
            _keeper.Show();
            return;
        }
        _window.SetMinimized(false);
        Activate();
    }

    /// <summary>真的退出（菜单栏「退出」、服务端要求、重新登录）：还有任务在跑会先问。</summary>
    public void Quit() => Dispatcher.BeginInvoke(() =>
    {
        if (_quitting)
        {
            return;
        }
        if (ConfirmClose is { } ask)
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
        // 先问过了再关：Photino 的 Close 不一定再走一遍关窗回调
        _quitting = true;
        _window.Close();
    });

    private void OnCreated()
    {
        _keeper.Attach("FlyknitBuddy");
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "flyknitbuddy.png");
        _status = MacStatusItem.TryCreate(icon);
        _status?.SetMenu(Menu());
        _status?.OnAppActivated(() =>
        {
            // 点程序坞图标、Cmd-Tab 切回来：窗口藏着就叫出来
            if (!_quitting && DateTime.UtcNow >= _ignoreActivationUntil && _keeper.Attached && !_keeper.IsVisible)
            {
                _keeper.Show();
            }
        });
        if (_silent && _keeper.Attached && _status is not null)
        {
            _ignoreActivationUntil = DateTime.UtcNow.AddSeconds(3);
            _keeper.Hide();
        }
        Log.Info($"Mac 主窗口就绪：窗口{(_keeper.Attached ? "已找到" : "没找到")}，菜单栏图标{(_status is null ? "没建成" : "已建")}");
        Ready?.Invoke();
    }

    /// <summary>点红色关闭按钮：藏到后台（返回 true = 不关）。真的退出时问一句。</summary>
    private bool OnClosing()
    {
        if (_quitting)
        {
            return false;
        }
        if (_keeper.Attached && _status is not null)
        {
            _keeper.Hide();
            if (!_toldBackground)
            {
                _toldBackground = true;
                BackgroundNotice?.Invoke(NativeStrings.T("tray.stillRunning"));
            }
            return true;
        }
        // 菜单栏图标没建成时没地方叫回窗口：关窗就是退出（和第一版一样）
        if (ConfirmClose is { } ask && !ask())
        {
            return true;
        }
        _quitting = true;
        return false;
    }

    private IReadOnlyList<MacStatusItem.Item?> Menu() => new MacStatusItem.Item?[]
    {
        new(NativeStrings.T("tray.open"), ShowNow),
        new(NativeStrings.T("tray.newChat"), () =>
        {
            ShowNow();
            Bridge.Post(new { type = "app.focusInput" });
        }),
        new(NativeStrings.T("tray.settings"), () =>
        {
            ShowNow();
            Bridge.Post(new { type = "app.openSettings" });
        }),
        null,
        new(NativeStrings.T("tray.exitApp"), Quit),
    };

    /// <summary>是 / 否对话框（在窗口上弹）。</summary>
    public bool Ask(string message) =>
        _window.ShowMessage("FlyknitBuddy", message, PhotinoDialogButtons.YesNo, PhotinoDialogIcon.Question) == PhotinoDialogResult.Yes;

    // —— IWindowActions ——

    public void HideMain()
    {
        if (_keeper.Attached && _status is not null)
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
        // 系统标题栏，界面底色由页面自己画；不需要宿主跟着变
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
        Dispatcher.BeginInvoke(() => _status?.SetMenu(Menu()));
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

    /// <summary>分享长图要把页面截下来；WKWebView 截图（takeSnapshot）下一步接，现在界面会提示用不了。</summary>
    public Task<byte[]?> CapturePageAsync(int width, int height, double scale) => Task.FromResult<byte[]?>(null);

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
        // 系统标题栏自己能拖
    }

    public void RefreshHotkey()
    {
        // Mac 版还没有全局热键
    }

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
