using System;
using Flyknit.Core.Agent;
using Flyknit.Core.Browser;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版：AI 浏览器用 WKWebView 窗口（Mac/MacBrowserWindow.cs），和 Windows 一样要 IT 在安全中心打开「浏览器操作」（默认关）。
/// 电脑操作用辅助功能接口（Mac/Services/MacDesktopDriver.cs），和 Windows 一样要 IT 在安全中心打开「电脑操作」（默认关），
/// 只能操作命令策略 desktop_apps 里的程序；AI 操作时屏幕顶部有提示条，员工点「停止」或按实体 Esc 立刻停掉。
/// </summary>
public sealed partial class AgentHost
{
    // 每个对话的驱动外面包一层接管判断（员工动鼠标就停，Core DesktopTakeover）
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DesktopTakeover> _desktopDrivers = new();
    private bool _desktopHooked;

    private bool DesktopEnabled => Security.On(SecuritySettings.ComputerUse, fallback: false);

    /// <summary>「指给我看」（只读 + 指，AI 不点）。和「电脑操作」各自独立，两个都开时两种都有。</summary>
    private bool DesktopGuideEnabled => Security.On(SecuritySettings.ComputerGuide, fallback: false);

    /// <summary>「看图识别界面」（视觉兜底）：读不到控件时截下这一个窗口交给 vision 场景认控件。还要上面两个开关之一开着。</summary>
    private bool DesktopVisionEnabled => Security.On(SecuritySettings.ComputerVision, fallback: false);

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
        return EnsureBrowserWindow();
    }

    /// <summary>AI 浏览器窗口（AI 用、员工演示录制共用一个）。窗口本身第一次显示时才建（建在主线程上）。</summary>
    private Flyknit.Client.Mac.MacBrowserWindow EnsureBrowserWindow()
    {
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

    /// <summary>这个对话能不能用电脑操作：办事对话、IT 打开了开关、界面已就绪（提示条要能显示）。</summary>
    private IDesktopDriver? DesktopFor(Conversation conv)
    {
        if (conv.Mode != ConversationMode.Agent || Events is null || !(DesktopEnabled || DesktopGuideEnabled))
        {
            return null;
        }
        return _desktopDrivers.GetOrAdd(conv.Id, id => new DesktopTakeover(new MacDesktopDriver(window => ShowDesktopBanner(id, window), ShowAiPointer)));
    }

    /// <summary>
    /// 同步等提示条摆好再操作：员工要在 AI 动手之前就看到。主线程忙时最多等 2 秒；
    /// 提示条出错只记日志，不影响这一步（底座的确认照常生效）。
    /// </summary>
    private void ShowDesktopBanner(string conversationId, DesktopWindow window)
    {
        try
        {
            Flyknit.Client.Mac.MacMain.Run(() =>
            {
                HookDesktopOnce();
                // AI 真在动手时请员工别动；只是在看、在指给员工看时，员工照常操作
                var handsOn = _desktopDrivers.TryGetValue(conversationId, out var takeover) && takeover.HandsOn;
                Flyknit.Client.Mac.MacDesktopBanner.ShowFor(conversationId, window.Title, handsOn);
                return true;
            }).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Log.Error("电脑操作：提示条显示失败", ex);
        }
    }

    /// <summary>
    /// AI 鼠标（Mac/MacAiPointer.cs）：在工作线程上被调用，切到主线程摆好光标（最多等 1 秒）。
    /// 显示出错只记日志，不影响这一步。
    /// </summary>
    private void ShowAiPointer(double x, double y, string verb, string label)
    {
        try
        {
            var guide = verb == "guide";
            var text = NativeStrings.T("ai.pointer." + (guide ? "guide" : verb == "type" ? "type" : "click")).Replace("{label}", label.Length > 0 ? label : "…");
            Flyknit.Client.Mac.MacMain.Run(() =>
            {
                Flyknit.Client.Mac.MacAiPointer.MoveTo(x, y, text, guide);
                return true;
            }).Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Log.Error("电脑操作：AI 鼠标显示失败", ex);
        }
    }

    private void HookDesktopOnce()
    {
        if (_desktopHooked)
        {
            return;
        }
        _desktopHooked = true;
        Flyknit.Client.Mac.MacDesktopBanner.StopRequested = id =>
        {
            if (_desktopDrivers.TryGetValue(id, out var takeover))
            {
                takeover.Disarm();
            }
            Stop(id);
        };
        Flyknit.Client.Mac.MacDesktopBanner.TakeoverFor = id => _desktopDrivers.TryGetValue(id, out var takeover) ? takeover : null;
        // 任务结束（做完、停止、出错）：提示条收起、Esc 监听停掉，这个对话的编号作废（下次重新读）
        RunFinished += info =>
        {
            _desktopDrivers.TryRemove(info.ConversationId, out _);
            _ = Flyknit.Client.Mac.MacMain.Run(() =>
            {
                Flyknit.Client.Mac.MacDesktopBanner.HideFor(info.ConversationId);
                // 别的对话还在操作电脑时光标留着（它几秒没动作自己会淡掉）
                if (_desktopDrivers.IsEmpty)
                {
                    Flyknit.Client.Mac.MacAiPointer.HideNow();
                }
                return true;
            });
        };
    }

    /// <summary>员工点了「显示浏览器窗口」。还没用过浏览器时什么都不做。</summary>
    public void ShowBrowser() => _browserWindow?.ShowFront();

    /// <summary>员工在侧面板浏览器标签里输入网址（browser.open）：交给 AI 浏览器窗口，按员工自己输入处理。</summary>
    public async System.Threading.Tasks.Task<object> OpenBrowserAsync(string url)
    {
        if (Events is null)
        {
            return new { ok = false, error = "unavailable" };
        }
        var opened = await EnsureBrowserWindow().OpenByUserAsync(url ?? "");
        return new { ok = opened, error = opened ? null : "busy" };
    }
}
