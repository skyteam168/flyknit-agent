using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Flyknit.Core.Demonstrations;

namespace Flyknit.Client.Services;

/// <summary>
/// 演示录制的桌面程序来源（docs/demonstrations.md）：用系统的 UI Automation 事件「看」员工在程序里做了什么，不做任何操作。
/// - 切到另一个程序窗口 → 「切到 XX」；
/// - 点了按钮、菜单（Invoke 事件）→ 「点 XX」；选中列表、下拉里的一项 → 「在 XX 里选 YY」；
/// - 离开一个输入框时，内容和进来时不一样 → 「在 XX 里填 …」；**密码框（IsPassword）只报「填了」，不读内容**。
/// 不录 FlyknitBuddy 自己的窗口。UIA 事件在系统的工作线程上来，订阅、退订都在后台线程做。
/// </summary>
public sealed class UiaDemoCapture : IDemoCaptureSource
{
    private const int MaxValue = 200;
    private readonly int _self = Environment.ProcessId;
    private readonly object _gate = new();
    private Action<DemoEvent>? _sink;
    private AutomationFocusChangedEventHandler? _focus;
    private AutomationEventHandler? _invoked;
    private AutomationEventHandler? _selected;
    private int _window;
    private AutomationElement? _edit;
    private string _editBefore = "";
    private bool _paused;

    public Task StartAsync(Action<DemoEvent> sink, CancellationToken ct) => Task.Run(() =>
    {
        lock (_gate)
        {
            _sink = sink;
            _window = 0;
            _edit = null;
            _paused = false;
        }
        _focus = (sender, _) => Safe(() => OnFocus(sender as AutomationElement));
        _invoked = (sender, _) => Safe(() => OnInvoked(sender as AutomationElement));
        _selected = (sender, _) => Safe(() => OnSelected(sender as AutomationElement));
        Automation.AddAutomationFocusChangedEventHandler(_focus);
        Automation.AddAutomationEventHandler(InvokePattern.InvokedEvent, AutomationElement.RootElement, TreeScope.Descendants, _invoked);
        Automation.AddAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, AutomationElement.RootElement, TreeScope.Descendants, _selected);
    }, ct);

    /// <summary>
    /// 暂停：先把正在填的那一格报掉（暂停前填的算数），暂停期间的事件都不看；
    /// 继续时重新从「当前窗口」算起，第一次切窗口照常记「切到 XX」。
    /// </summary>
    public Task SetPausedAsync(bool paused) => Task.Run(() =>
    {
        lock (_gate)
        {
            if (paused)
            {
                FlushEdit();
            }
            _paused = paused;
            _window = 0;
            _edit = null;
        }
    });

    public Task StopAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            FlushEdit();
            _sink = null;
        }
        if (_focus is not null)
        {
            Automation.RemoveAutomationFocusChangedEventHandler(_focus);
        }
        if (_invoked is not null)
        {
            Automation.RemoveAutomationEventHandler(InvokePattern.InvokedEvent, AutomationElement.RootElement, _invoked);
        }
        if (_selected is not null)
        {
            Automation.RemoveAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, AutomationElement.RootElement, _selected);
        }
        _focus = null;
        _invoked = null;
        _selected = null;
    });

    private void OnFocus(AutomationElement? el)
    {
        if (el is null || el.Current.ProcessId == _self || IsShell(el))
        {
            return;
        }
        lock (_gate)
        {
            if (_sink is null || _paused)
            {
                return;
            }
            FlushEdit();
            var window = TopWindow(el);
            if (window is not null && window.Current.NativeWindowHandle != _window)
            {
                _window = window.Current.NativeWindowHandle;
                Emit(new DemoEvent { Kind = "open", App = ProcessName(el.Current.ProcessId), Title = window.Current.Name });
            }
            if (el.Current.ControlType == ControlType.Edit)
            {
                _edit = el;
                _editBefore = el.Current.IsPassword ? "" : ValueOf(el);
            }
        }
    }

    private void OnInvoked(AutomationElement? el)
    {
        if (el is null || el.Current.ProcessId == _self || IsShell(el))
        {
            return;
        }
        lock (_gate)
        {
            if (_paused)
            {
                return;
            }
            FlushEdit();
            Emit(new DemoEvent { Kind = "click", Label = el.Current.Name, Role = Role(el.Current.ControlType), App = ProcessName(el.Current.ProcessId), Bounds = BoundsOf(el) });
        }
    }

    private void OnSelected(AutomationElement? el)
    {
        if (el is null || el.Current.ProcessId == _self || IsShell(el))
        {
            return;
        }
        var container = TreeWalker.ControlViewWalker.GetParent(el);
        var label = container?.Current.Name ?? "";
        lock (_gate)
        {
            if (_paused)
            {
                return;
            }
            Emit(new DemoEvent
            {
                Kind = "select",
                Label = label.Length > 0 ? label : el.Current.Name,
                Value = el.Current.Name,
                Role = "listitem",
                App = ProcessName(el.Current.ProcessId),
                Bounds = BoundsOf(el),
            });
        }
    }

    /// <summary>离开输入框时：内容变了才报；密码框只报「填了」。调用方持有 _gate。</summary>
    private void FlushEdit()
    {
        var edit = _edit;
        _edit = null;
        if (edit is null || _sink is null)
        {
            return;
        }
        try
        {
            var password = edit.Current.IsPassword;
            var value = password ? "" : ValueOf(edit);
            if (!password && value == _editBefore)
            {
                return;
            }
            Emit(new DemoEvent
            {
                Kind = "input",
                Label = edit.Current.Name,
                Role = "textbox",
                Password = password,
                Value = password ? null : value,
                Hints = edit.Current.AutomationId,
                App = ProcessName(edit.Current.ProcessId),
                Bounds = BoundsOf(edit),
            });
        }
        catch (ElementNotAvailableException)
        {
            // 输入框已经关掉了（对话框点了确定）：这一格不报
        }
    }

    private void Emit(DemoEvent e) => _sink?.Invoke(e with { Source = "desktop" });

    /// <summary>
    /// 桌面（Progman / WorkerW）、任务栏上的动作不录：点桌面图标、点任务栏按钮只是「去打开 / 切到某个程序」，
    /// 随后切到那个程序时会记「切到 XX」。
    /// </summary>
    private static bool IsShell(AutomationElement el)
    {
        var cls = TopWindow(el)?.Current.ClassName ?? "";
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private static AutomationElement? TopWindow(AutomationElement el)
    {
        var walker = TreeWalker.ControlViewWalker;
        var root = AutomationElement.RootElement;
        var current = el;
        for (var depth = 0; depth < 50 && current is not null; depth++)
        {
            var parent = walker.GetParent(current);
            if (parent is null || parent == root)
            {
                return current;
            }
            current = parent;
        }
        return null;
    }

    /// <summary>控件在屏幕上的位置（物理像素；本程序按每屏 DPI 感知，UIA 给的就是物理像素），给提示闪一下用。</summary>
    private static DemoBounds? BoundsOf(AutomationElement el)
    {
        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Width) || r.Width < 1 || r.Height < 1)
            {
                return null;
            }
            return new DemoBounds((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ValueOf(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var p) && p is ValuePattern vp)
        {
            var v = vp.Current.Value ?? "";
            return v.Length > MaxValue ? v[..MaxValue] : v;
        }
        return "";
    }

    private static string Role(ControlType type) =>
        type == ControlType.Button ? "button"
        : type == ControlType.MenuItem ? "menuitem"
        : type == ControlType.Hyperlink ? "link"
        : type == ControlType.TabItem ? "tab"
        : type == ControlType.ListItem ? "listitem"
        : type == ControlType.TreeItem ? "treeitem"
        : type == ControlType.SplitButton ? "button"
        : type.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (ElementNotAvailableException)
        {
            // 控件在事件到达前就没了（窗口关了）
        }
        catch (Exception ex)
        {
            Log.Info($"演示录制：处理界面事件失败：{ex.Message}");
        }
    }
}
