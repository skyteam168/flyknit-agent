using Flyknit.Core.Agent;
using Flyknit.Core.Browser;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版第一步没有 AI 浏览器窗口和电脑操作（Windows 版分别靠 WebView2 窗口和 UI Automation）。
/// 这里返回 null：办事对话里就不注册 browser_* / desktop_* 工具，和 IT 没开这两个开关时一样。
/// </summary>
public sealed partial class AgentHost
{
    private bool DesktopEnabled => false;

    private DesktopOptions DesktopOptionsNow() =>
        new(_policy.Config.DesktopApps, Security.On(SecuritySettings.ComputerUseConfirmAll, fallback: true));

    private IBrowserDriver? BrowserFor(Conversation conv) => null;

    private IDesktopDriver? DesktopFor(Conversation conv) => null;

    public void ShowBrowser() { }
}
