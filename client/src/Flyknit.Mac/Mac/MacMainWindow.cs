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
/// 和 Windows 版的差别都在这一层：窗口用系统标题栏（红绿灯），没有悬浮球和托盘，关窗即退出。
/// </summary>
public sealed class MacMainWindow : IWindowActions
{
    private readonly PhotinoWindow _window;
    private readonly AgentHost _host;
    private readonly AppSettings _settings;
    private readonly CoreWebView2 _web;
    private bool _topmost;

    /// <summary>这次启动的通道口令（见 Core 的 HostChannel）：只有带着它的消息才交给 WebBridge。</summary>
    private readonly string _token = Flyknit.Core.Platform.HostChannel.NewToken();

    public WebBridge Bridge { get; }

    public Dispatcher Dispatcher { get; }

    /// <summary>关窗前问一句（还有任务在跑）。返回 true 表示真的关。</summary>
    public Func<bool>? ConfirmClose { get; set; }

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
        _window.RegisterWindowClosingHandler((_, _) => ConfirmClose is { } ask && !ask());
        Bridge = new WebBridge(_web, Dispatcher, host, settings, this);
    }

    /// <summary>加载界面并进入消息循环；窗口关掉后返回。必须在主线程上调。</summary>
    public void Run()
    {
        var index = Path.Combine(AppScheme.Root, "index.html");
        if (!File.Exists(index))
        {
            Log.Error($"找不到界面文件：{index}");
        }
        var version = File.Exists(index) ? File.GetLastWriteTimeUtc(index).Ticks : 0;
        _window.Load(new Uri($"{AppScheme.Origin}/index.html?v={version}&lang={_settings.ResolveUiLanguage()}&fk={_token}"));
        _window.WaitForClose();
    }

    public void ShowAndFocus() => Dispatcher.BeginInvoke(() =>
    {
        _window.SetMinimized(false);
        Activate();
    });

    /// <summary>是 / 否对话框（在窗口上弹）。</summary>
    public bool Ask(string message) =>
        _window.ShowMessage("FlyknitBuddy", message, PhotinoDialogButtons.YesNo, PhotinoDialogIcon.Question) == PhotinoDialogResult.Yes;

    public void Close() => Dispatcher.BeginInvoke(() => _window.Close());

    // —— IWindowActions ——

    public void HideMain() => _window.SetMinimized(true);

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

    public void LanguageChanged(string language) => NativeStrings.Language = language;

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
