using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Flyknit.Client.Bridge;
using Flyknit.Client.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Flyknit.Client.Windows;

/// <summary>
/// 面板拆成独立窗口（task.md B5）：把右侧面板（预览、改动、终端、文件…）放到单独的窗口里，
/// 可以拖到第二块屏幕上一边看文件一边和 AI 说话。
///
/// 还是同一套界面（URL 带 panel=对话 ID，界面只显示面板），和主窗口共用同一个宿主和桥接：
/// 请求照常走 WebBridge 的检查和处理，事件两个窗口都收到（<see cref="WebBridge.AttachView"/>）。
/// 只开一个：再拆另一个对话的面板时换成那个对话。关掉窗口 = 放回主窗口。
/// </summary>
public sealed class PanelWindow : Window
{
    private readonly WebView2 _web = new();
    private readonly MainWindow _main;
    private CoreWebView2? _core;

    /// <summary>窗口里显示的是哪个对话的面板。</summary>
    public string ConversationId { get; private set; }

    public PanelWindow(MainWindow main, string conversationId, string query)
    {
        _main = main;
        ConversationId = conversationId;
        Title = "FlyknitBuddy";
        Width = 720;
        Height = Math.Max(520, main.ActualHeight);
        MinWidth = 380;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 默认放在主窗口右边（第二块屏幕常在右边）；放不下系统会自己挪回来
        Left = main.Left + main.ActualWidth - 40;
        Top = main.Top + 20;
        Content = _web;
        Loaded += async (_, _) => await InitAsync(query);
        Closed += (_, _) =>
        {
            if (_core is not null)
            {
                main.Bridge?.DetachView(_core);
            }
            main.Bridge?.Post(new { type = "panelWindow.closed", conversationId = ConversationId });
        };
    }

    private async Task InitAsync(string query)
    {
        try
        {
            var env = await SharedWebView.EnvironmentAsync();
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Log.Warn("面板窗口打开失败", ex);
            Close();
            return;
        }
        var core = _web.CoreWebView2;
        _core = core;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
        WebViewCompat.TrySet(() => core.Settings.AreBrowserAcceleratorKeysEnabled = false, nameof(core.Settings.AreBrowserAcceleratorKeysEnabled));
#endif
        // 和主窗口一样：外部链接交给系统浏览器，页面只能在界面自己的地址里跳
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            MainWindow.OpenExternal(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith($"https://{MainWindow.VirtualHost}/", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                MainWindow.OpenExternal(e.Uri);
            }
        };
        // 页面里的「放回主窗口」用 window.close()
        core.WindowCloseRequested += (_, _) => Close();
        core.DocumentTitleChanged += (_, _) => Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "FlyknitBuddy" : core.DocumentTitle;

        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        core.SetVirtualHostNameToFolderMapping(MainWindow.VirtualHost, root, CoreWebView2HostResourceAccessKind.Deny);
        _main.ServeResources(core);
        _main.Bridge?.AttachView(core);
        Navigate(query);
    }

    /// <summary>换成另一个对话的面板。</summary>
    public void Show(string conversationId, string query)
    {
        ConversationId = conversationId;
        if (_core is not null)
        {
            Navigate(query);
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void Navigate(string query)
    {
        var index = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
        var version = File.Exists(index) ? File.GetLastWriteTimeUtc(index).Ticks : 0;
        _web.Source = new Uri($"https://{MainWindow.VirtualHost}/index.html?v={version}&{query}");
    }
}
