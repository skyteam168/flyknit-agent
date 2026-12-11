using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Demonstrations;

namespace Flyknit.Client.Mac;

/// <summary>
/// 演示录制时屏幕下方的浮动控制条（对应 Windows/DemoOverlay.cs 的 Hud）：录制中 / 已暂停、用时、步数、刚记下的那一步，
/// 暂停 / 继续、撤销上一步、完成、放弃（要点两次）。桌面程序开始前先倒数 3 秒（可取消），FlyknitBuddy 主窗口让开。
/// 只是「让员工知道在录」，不参与判断录什么；接口方法可能在任意线程被调用，这里切到主线程。
/// 还没有 Windows 的「框住正在录的窗口」和「记下一步时在控件上闪一下」。
/// </summary>
internal sealed class MacDemoHud : IDemoIndicator
{
    private const double Width = 560;
    private const nint TagPause = 1, TagUndo = 2, TagFinish = 3, TagDiscard = 4, TagCancel = 5;

    // 按钮的 target 对象 → 它属于哪个控制条（按钮回调是静态的）
    private static readonly System.Collections.Generic.Dictionary<IntPtr, MacDemoHud> Owners = new();
    private readonly Func<DemonstrationFeature?> _feature;
    private readonly Action<bool> _mainWindow;
    private IntPtr _panel, _content, _body, _target;
    private IntPtr _state, _clock, _count, _line, _countText;
    private IntPtr _pause, _undo, _finish, _discard, _cancel;
    private DemoIndicatorState? _shown;
    private Timer? _timer;
    private bool _confirmDiscard;
    private Action? _onCancel;

    public MacDemoHud(Func<DemonstrationFeature?> feature, Action<bool> mainWindow)
    {
        _feature = feature;
        _mainWindow = mainWindow;
    }

    public bool IsVisible => _panel != IntPtr.Zero && ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>自检用：现在第一行和最后一行写的什么。</summary>
    public (string State, string Line) Texts =>
        (ObjC.ToManaged(ObjC.Send(_state, ObjC.Sel("stringValue"))) ?? "", ObjC.ToManaged(ObjC.Send(_line, ObjC.Sel("stringValue"))) ?? "");

    // ---------- IDemoIndicator ----------

    public Task<bool> CountdownAsync(DemoIndicatorState state, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                var cancelled = false;
                await OnMain(() =>
                {
                    _mainWindow(false);
                    Ensure();
                    _onCancel = () => cancelled = true;
                    SetMode(countdown: true);
                });
                for (var n = 3; n > 0 && !cancelled && !ct.IsCancellationRequested; n--)
                {
                    await OnMain(() =>
                    {
                        ObjC.Send(_countText, ObjC.Sel("setStringValue:"), ObjC.Str(NativeStrings.T("demo.hud.countdown").Replace("{n}", n.ToString())));
                        Place();
                    });
                    await Task.Delay(1000, CancellationToken.None);
                }
                if (cancelled || ct.IsCancellationRequested)
                {
                    await OnMain(() =>
                    {
                        CloseAll();
                        _mainWindow(true);
                    });
                    done.TrySetResult(false);
                    return;
                }
                done.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Log.Error("演示录制：倒数失败", ex);
                done.TrySetResult(true);
            }
        });
        return done.Task;
    }

    public void Update(DemoIndicatorState state) => Post(() =>
    {
        var first = _shown is null;
        _shown = state;
        Ensure();
        SetMode(countdown: false);
        ObjC.Send(_state, ObjC.Sel("setStringValue:"), ObjC.Str("● " + NativeStrings.T(state.Paused ? "demo.hud.paused" : "demo.hud.recording")));
        ObjC.Send(_pause, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T(state.Paused ? "demo.hud.resume" : "demo.hud.pause")));
        ObjC.SendBool(_undo, ObjC.Sel("setEnabled:"), state.Count > 0);
        ObjC.Send(_count, ObjC.Sel("setStringValue:"), ObjC.Str("· " + NativeStrings.T("demo.hud.steps").Replace("{n}", state.Count.ToString())));
        var line = state.Paused
            ? NativeStrings.T("demo.hud.pausedHint")
            : state.Last is { } last
                ? NativeStrings.T("demo.hud.last").Replace("{step}", DemoDraft.Describe(last, NativeStrings.Language))
                : NativeStrings.T(state.Source == "browser" ? "demo.hud.hintBrowser" : "demo.hud.hint");
        ObjC.Send(_line, ObjC.Sel("setStringValue:"), ObjC.Str(line));
        ResetDiscard();
        Tick();
        if (first)
        {
            Place();
        }
        ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));
        _timer ??= new Timer(_ => Post(Tick), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
    });

    public void StepRecorded(DemoStep step, DemoBounds? bounds) => Post(() =>
    {
        if (_line != IntPtr.Zero)
        {
            ObjC.Send(_line, ObjC.Sel("setStringValue:"),
                ObjC.Str(NativeStrings.T("demo.hud.last").Replace("{step}", DemoDraft.Describe(step, NativeStrings.Language))));
        }
    });

    public void Hide() => Post(() =>
    {
        var wasShown = _panel != IntPtr.Zero && IsVisible;
        CloseAll();
        if (wasShown)
        {
            // 录完回到 FlyknitBuddy：界面已经切到「审阅步骤」
            _mainWindow(true);
        }
    });

    // ---------- 内部（主线程） ----------

    private static Task OnMain(Action action) => MacMain.Run(() =>
    {
        action();
        return true;
    });

    private static void Post(Action action) => _ = MacMain.Run(() =>
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error("演示录制：提示显示失败", ex);
        }
        return true;
    });

    private void Tick()
    {
        if (_shown is not { } state || _clock == IntPtr.Zero)
        {
            return;
        }
        var now = DateTime.Now;
        var used = now - state.StartedAt;
        if (used < TimeSpan.Zero)
        {
            used = TimeSpan.Zero;
        }
        var text = $"{(int)used.TotalMinutes:00}:{used.Seconds:00}";
        var left = state.Deadline - now;
        if (left <= TimeSpan.FromMinutes(5))
        {
            text += "  " + NativeStrings.T("demo.hud.left").Replace("{m}", Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)).ToString());
        }
        ObjC.Send(_clock, ObjC.Sel("setStringValue:"), ObjC.Str(text));
    }

    private void CloseAll()
    {
        _timer?.Dispose();
        _timer = null;
        _shown = null;
        _onCancel = null;
        if (_panel != IntPtr.Zero)
        {
            ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);
        }
    }

    /// <summary>倒数时只显示倒数和「取消」；录制时显示状态行、按钮和刚记下的一步。</summary>
    private void SetMode(bool countdown)
    {
        foreach (var view in new[] { _state, _clock, _count, _line, _pause, _undo, _finish, _discard })
        {
            ObjC.SendBool(view, ObjC.Sel("setHidden:"), countdown);
        }
        ObjC.SendBool(_countText, ObjC.Sel("setHidden:"), !countdown);
        ObjC.SendBool(_cancel, ObjC.Sel("setHidden:"), !countdown);
        if (countdown)
        {
            ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));
        }
    }

    /// <summary>主屏下方正中（程序坞上面）。</summary>
    private void Place()
    {
        var screen = ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("mainScreen"));
        var area = ObjC.SendReturnRect(screen, ObjC.Sel("visibleFrame"));
        var height = MacUi.FitHeight(_content, _body, 12);
        MacUi.Place(_panel, area, area.X + (area.Width - Width) / 2, area.Y + 24, Width, height);
    }

    private void Ensure()
    {
        if (_panel != IntPtr.Zero)
        {
            return;
        }
        _target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
        Owners[_target] = this;
        (_panel, _content, _body) = MacUi.CreatePanel("FlyknitBuddy", Width, 80, "dark", () => { }, inset: 12, spacing: 6);
        // 盖在普通窗口上面，员工切到别的程序也看得到、点得到
        ObjC.SendNInt(_panel, ObjC.Sel("setLevel:"), 25); // NSStatusWindowLevel

        var top = MacUi.Stack(vertical: false, spacing: 8);
        _state = MacUi.Label("", 13, bold: true);
        ObjC.Send(_state, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("systemRedColor")));
        _clock = MacUi.Label("", 12, secondary: true);
        _count = MacUi.Label("", 12, secondary: true);
        MacUi.Add(top, _state);
        MacUi.Add(top, _clock);
        MacUi.Add(top, _count);
        _pause = MacUi.Button(_target, NativeStrings.T("demo.hud.pause"), ObjC.Sel("fkHud:"), TagPause);
        _undo = MacUi.Button(_target, NativeStrings.T("demo.hud.undo"), ObjC.Sel("fkHud:"), TagUndo);
        _finish = MacUi.Button(_target, NativeStrings.T("demo.hud.finish"), ObjC.Sel("fkHud:"), TagFinish);
        ObjC.Send(_finish, ObjC.Sel("setKeyEquivalent:"), ObjC.Str("\r")); // 蓝色默认按钮样式
        _discard = MacUi.Button(_target, NativeStrings.T("demo.hud.discard"), ObjC.Sel("fkHud:"), TagDiscard);
        MacUi.AddRight(top, _discard);
        MacUi.AddRight(top, _undo);
        MacUi.AddRight(top, _pause);
        MacUi.AddRight(top, _finish);
        MacUi.Add(_body, top);
        MacUi.Width(top, Width - 24);

        _line = MacUi.Label("", 12);
        MacUi.Width(_line, Width - 24);
        MacUi.Add(_body, _line);

        var countdown = MacUi.Stack(vertical: false, spacing: 8);
        _countText = MacUi.Label("", 13, bold: true);
        _cancel = MacUi.Button(_target, NativeStrings.T("demo.hud.cancel"), ObjC.Sel("fkHud:"), TagCancel);
        MacUi.Add(countdown, _countText);
        MacUi.AddRight(countdown, _cancel);
        MacUi.Add(_body, countdown);
    }

    private void ResetDiscard()
    {
        _confirmDiscard = false;
        ObjC.Send(_discard, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("demo.hud.discard")));
    }

    /// <summary>员工点了控制条上的按钮（主线程）。</summary>
    internal void Clicked(nint tag)
    {
        if (tag == TagCancel)
        {
            _onCancel?.Invoke();
            return;
        }
        if (tag == TagDiscard && !_confirmDiscard)
        {
            // 放弃要点两次，免得误点把录好的都扔了
            _confirmDiscard = true;
            ObjC.Send(_discard, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("demo.hud.discardConfirm")));
            return;
        }
        if (_feature() is not { } feature)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                switch (tag)
                {
                    case TagPause:
                        await feature.PauseAsync(!feature.Paused);
                        break;
                    case TagUndo:
                        await feature.UndoAsync();
                        break;
                    case TagFinish:
                        await feature.FinishAsync();
                        break;
                    case TagDiscard:
                        await feature.DiscardAsync();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"演示录制：控制条操作 {tag} 失败", ex);
            }
        });
    }

    private static unsafe IntPtr TargetClass()
    {
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitDemoHudTarget", IntPtr.Zero);
        if (cls == IntPtr.Zero)
        {
            return ObjC.Class("FlyknitDemoHudTarget");
        }
        ObjC.class_addMethod(cls, ObjC.Sel("fkHud:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnClick, "v@:@");
        ObjC.objc_registerClassPair(cls);
        return cls;
    }

    [UnmanagedCallersOnly]
    private static void OnClick(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            if (Owners.TryGetValue(self, out var hud))
            {
                hud.Clicked(ObjC.SendReturnNInt(sender, ObjC.Sel("tag")));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("演示录制：控制条按钮出错", ex);
        }
    }
}
