using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Commands;
using Flyknit.Core.Demonstrations;

namespace Flyknit.Client.Services;

/// <summary>
/// 演示一遍，AI 学会（docs/demonstrations.md）：宿主只负责两件事——
/// 给功能模块提供录制来源（AI 浏览器窗口、桌面程序的 UI 自动化），以及把员工审阅过的草稿存进「AI 学会的技能」「我的快捷指令」。
/// 开关、整理步骤、过滤敏感输入都在 Core 的 <see cref="DemonstrationFeature"/>。
/// </summary>
public sealed partial class AgentHost
{
#if MACOS
    private MacDesktopDriver.DemoCapture? _desktopDemo;
#else
    private UiaDemoCapture? _desktopDemo;
#endif

    /// <summary>
    /// 录制时 FlyknitBuddy 主窗口让开（false，桌面程序开始录前）/ 回来（true，录完到审阅步骤）。App 接到主窗口上。
    /// </summary>
    public event Action<bool>? DemoMainWindowRequested;

    private DemonstrationFeature CreateDemonstrations() => new(
        () => Security.On(Flyknit.Core.Security.SecuritySettings.Demonstrations, fallback: false),
        DemoSource,
        evt => Events?.Post(evt),
        Server,
        DemoSaves())
#if MACOS
    {
        // 屏幕下方的浮动控制条（Mac/MacDemoHud.cs）：录制中 / 暂停、用时、步数、暂停 / 撤销 / 完成 / 放弃
        Indicator = new Flyknit.Client.Mac.MacDemoHud(() => Demonstrations, show => DemoMainWindowRequested?.Invoke(show)),
    };
#else
    {
        // 屏幕上的录制提示：框住正在录的窗口、浮动控制条、记下一步时闪一下（Windows/DemoOverlay.cs）
        Indicator = new Flyknit.Client.Windows.DemoOverlay(
            () => Demonstrations,
            () => _browserWindow is { } w ? new System.Windows.Interop.WindowInteropHelper(w).Handle : IntPtr.Zero,
            show => DemoMainWindowRequested?.Invoke(show)),
    };
#endif

    private DemoSaveTargets DemoSaves() => new()
        {
            SaveSkill = SaveDemoSkill,
            SaveShortcut = command =>
            {
                var mine = CommandStore.Load().ToList();
                if (mine.Any(c => c.Name.Equals(command.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return "exists";
                }
                mine.Add(command);
                return SaveMyCommands(mine) is null ? null : "invalid";
            },
        };

#if MACOS
    // Mac：网页在 AI 浏览器窗口里录（Mac/MacBrowserWindow.cs，和 Windows 共用录制脚本）；
    // 桌面程序用辅助功能接口看员工点了什么、填了什么（Mac/Services/MacDesktopDriver.Demo.cs）
    private IDemoCaptureSource? DemoSource(string name) => name switch
    {
        "browser" when Events is not null => new MacBrowserDemoSource(this),
        "desktop" => _desktopDemo ??= new MacDesktopDriver.DemoCapture(),
        _ => null,
    };

    private sealed class MacBrowserDemoSource : IDemoCaptureSource
    {
        private readonly AgentHost _host;

        public MacBrowserDemoSource(AgentHost host) => _host = host;

        public Task StartAsync(Action<DemoEvent> sink, CancellationToken ct) => _host.EnsureBrowserWindow().StartDemoAsync(sink);

        public Task StopAsync() => _host._browserWindow?.StopDemoAsync() ?? Task.CompletedTask;

        public Task SetPausedAsync(bool paused) => _host._browserWindow?.SetDemoPausedAsync(paused) ?? Task.CompletedTask;
    }
#else
    private IDemoCaptureSource? DemoSource(string name) => name switch
    {
        // 浏览器：界面起来以后才有（窗口要能显示）；和 AI 浏览器共用窗口，录制时由员工接管
        "browser" when System.Windows.Application.Current is { } && Events is not null => new BrowserDemoSource(this),
        "desktop" => _desktopDemo ??= new UiaDemoCapture(),
        _ => null,
    };
#endif

    /// <summary>存成 AI 学会的技能（待验证状态，用得好才转正，和复盘学到的一样）。返回错误码给界面翻译。</summary>
    private (string? Name, string? Error) SaveDemoSkill(string name, string description, string body)
    {
        if (Flyknit.Core.Skills.LearnedSkills.NormalizeName(name) is null || description.Trim().Length == 0 || body.Trim().Length < 20)
        {
            return (null, "invalid");
        }
        var saved = LearnedSkillLedger.Propose(name, description, body);
        if (saved is null)
        {
            return (null, LearnedSkillLedger.LastSkipped is { } same ? "same:" + same : "exists");
        }
        ApplySkillChanges(new[] { (saved, Flyknit.Core.Skills.LearnedSkillStatus.Candidate) });
        return (saved, null);
    }

#if !MACOS
    private sealed class BrowserDemoSource : IDemoCaptureSource
    {
        private readonly AgentHost _host;

        public BrowserDemoSource(AgentHost host) => _host = host;

        public Task StartAsync(Action<DemoEvent> sink, CancellationToken ct) =>
            System.Windows.Application.Current is { } app ? _host.EnsureBrowserWindow(app).StartDemoAsync(sink) : Task.CompletedTask;

        public Task StopAsync() => _host._browserWindow?.StopDemoAsync() ?? Task.CompletedTask;

        public Task SetPausedAsync(bool paused) => _host._browserWindow?.SetDemoPausedAsync(paused) ?? Task.CompletedTask;
    }
#endif
}
