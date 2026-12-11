using Flyknit.Core.Agent;
using Flyknit.Core.Browser;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版：AI 浏览器用 WKWebView 窗口（Mac/MacBrowserWindow.cs），和 Windows 一样要 IT 在安全中心打开「浏览器操作」（默认关）。
/// 电脑操作还没有（Windows 版靠 UI Automation）：返回 null，办事对话里就不注册 desktop_* 工具，和 IT 没开开关时一样。
/// </summary>
public sealed partial class AgentHost
{
    private bool DesktopEnabled => false;

    private DesktopOptions DesktopOptionsNow() =>
        new(_policy.Config.DesktopApps, Security.On(SecuritySettings.ComputerUseConfirmAll, fallback: true));

    private readonly object _browserGate = new();
    private Flyknit.Client.Mac.MacBrowserWindow? _browserWindow;

    /// <summary>这一轮能不能用浏览器：办事对话、界面已就绪、IT 打开了开关。窗口第一次用到时才建（建在主线程上）。</summary>
    private IBrowserDriver? BrowserFor(Conversation conv)
    {
        if (conv.Mode != ConversationMode.Agent || Events is null
            || !Security.On(SecuritySettings.BrowserTools, fallback: false))
        {
            return null;
        }
        lock (_browserGate)
        {
            if (_browserWindow is null)
            {
                var window = new Flyknit.Client.Mac.MacBrowserWindow();
                window.StateChanged += (page, action, shot) => Events?.Post(new
                {
                    type = "browser.state",
                    active = true,
                    url = page?.Url ?? "",
                    title = page?.Title ?? "",
                    action,
                    shot,
                });
                // 这一轮任务结束（做完、停止、出错）：AI 不再操作，网页上的遮罩去掉；员工接管着的保持不变
                RunFinished += _ => window.Control.Release();
                _browserWindow = window;
            }
            return _browserWindow;
        }
    }

    private IDesktopDriver? DesktopFor(Conversation conv) => null;

    /// <summary>员工点了「显示浏览器窗口」。还没用过浏览器时什么都不做。</summary>
    public void ShowBrowser() => _browserWindow?.ShowFront();
}
