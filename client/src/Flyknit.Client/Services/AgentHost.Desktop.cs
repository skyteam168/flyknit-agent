using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Windows.Threading;
using Flyknit.Client.Windows;
using Flyknit.Core.Agent;
using Flyknit.Core.Desktop;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;

namespace Flyknit.Client.Services;

/// <summary>
/// 电脑操作（computer use，docs/computer-use.md）：IT 在安全中心打开「电脑操作」（默认关）后，办事对话里才有 desktop_* 工具。
/// 每个对话一个 UI Automation 驱动（编号各管各的）；AI 操作时屏幕顶部显示提示条，员工点「停止」、按实体 Esc、或者在 AI 动手时自己动鼠标，立刻停掉这个任务。
/// 能操作哪些程序：命令策略里的 desktop_apps（IT 后台设置）；确认粒度：安全中心「每一步都先确认」。
/// </summary>
public sealed partial class AgentHost
{
    // 每个对话的驱动外面包一层接管判断（员工动鼠标就停，Core DesktopTakeover）
    private readonly ConcurrentDictionary<string, DesktopTakeover> _desktopDrivers = new();
    private DesktopBanner? _desktopBanner;
    private AiPointer? _aiPointer;

    private bool DesktopEnabled => Security.On(SecuritySettings.ComputerUse, fallback: false);

    /// <summary>「指给我看」（只读 + 指，AI 不点）。和「电脑操作」各自独立，两个都开时两种都有。</summary>
    private bool DesktopGuideEnabled => Security.On(SecuritySettings.ComputerGuide, fallback: false);

    /// <summary>「看图识别界面」（视觉兜底）：读不到控件时截下这一个窗口交给 vision 场景认控件。还要上面两个开关之一开着。</summary>
    private bool DesktopVisionEnabled => Security.On(SecuritySettings.ComputerVision, fallback: false);

    private DesktopOptions DesktopOptionsNow() =>
        new(_policy.Config.DesktopApps, Security.On(SecuritySettings.ComputerUseConfirmAll, fallback: true));

    /// <summary>这个对话能不能用电脑操作：办事对话、IT 打开了开关、界面已就绪（提示条要能显示）。</summary>
    private IDesktopDriver? DesktopFor(Conversation conv)
    {
        if (conv.Mode != ConversationMode.Agent || Events is null || !(DesktopEnabled || DesktopGuideEnabled) || System.Windows.Application.Current is null)
        {
            return null;
        }
        return _desktopDrivers.GetOrAdd(conv.Id, id => new DesktopTakeover(new UiaDesktopDriver(window => ShowDesktopBanner(id, window), ShowAiPointer)));
    }

    private void ShowDesktopBanner(string conversationId, DesktopWindow window)
    {
        if (System.Windows.Application.Current is not { } app)
        {
            return;
        }
        // 同步等提示条摆好再操作：员工要在 AI 动手之前就看到（异步的话快的操作做完了提示条才出来）。
        // 界面线程忙时最多等 2 秒；提示条出错只记日志，不影响这一步（底座的确认照常生效）。
        try
        {
            app.Dispatcher.Invoke(() => ShowBannerOnUi(app, conversationId, window), DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error("电脑操作：提示条显示失败", ex);
        }
    }

    /// <summary>
    /// AI 鼠标（Windows/AiPointer.cs）：在工作线程上被调用，切到界面线程摆好光标（最多等 1 秒）。
    /// 显示出错只记日志，不影响这一步。
    /// </summary>
    private void ShowAiPointer(int x, int y, string verb, string label)
    {
        if (System.Windows.Application.Current is not { } app)
        {
            return;
        }
        try
        {
            var guide = verb == "guide";
            var text = NativeStrings.T("ai.pointer." + (guide ? "guide" : verb == "type" ? "type" : "click")).Replace("{label}", label.Length > 0 ? label : "…");
            app.Dispatcher.Invoke(() => (_aiPointer ??= new AiPointer()).MoveTo(x, y, text, guide), DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error("电脑操作：AI 鼠标显示失败", ex);
        }
    }

    private void ShowBannerOnUi(System.Windows.Application app, string conversationId, DesktopWindow window)
    {
        if (_desktopBanner is null)
        {
            _desktopBanner = new DesktopBanner();
            _desktopBanner.StopRequested += id =>
            {
                if (_desktopDrivers.TryGetValue(id, out var takeover))
                {
                    takeover.Disarm();
                }
                Stop(id);
            };
            _desktopBanner.TakeoverFor = id => _desktopDrivers.TryGetValue(id, out var takeover) ? takeover : null;
            // 任务结束（做完、停止、出错）：提示条收起，这个对话的编号作废（下次重新读）
            RunFinished += info =>
            {
                _desktopDrivers.TryRemove(info.ConversationId, out _);
                app.Dispatcher.BeginInvoke(() =>
                {
                    _desktopBanner?.HideFor(info.ConversationId);
                    _aiPointer?.HideNow();
                });
            };
        }
        // AI 真在动手时请员工别动；只是在看、在指给员工看时，员工照常操作（不然「指给我看」时提示条叫员工别动）
        var handsOn = _desktopDrivers.TryGetValue(conversationId, out var takeover) && takeover.HandsOn;
        _desktopBanner.ShowFor(conversationId, window.Title, window.Handle, handsOn);
    }
}
