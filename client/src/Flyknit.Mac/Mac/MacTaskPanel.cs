using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 鼠标停在悬浮球上、有任务在跑时弹出的任务面板（对应 Windows 的 BallTaskPanel）：每个任务一块，
/// 显示做到哪一步（有计划时带进度条）、用了多久，可以暂停 / 继续、停止、插话，点标题回到这个任务。
/// 原生 AppKit 控件（跟着系统深浅色，或者设置里选的主题）。弹出时不抢焦点，点「插话」时面板才拿键盘焦点，
/// 也不会把程序切到前台（不激活程序的面板）。全部在主线程上调。
/// </summary>
public sealed unsafe class MacTaskPanel
{
    private const double ContentWidth = 296;
    private const int MaxRows = 4;

    private enum Act
    {
        Open,
        PauseResume,
        Stop,
        ToggleInput,
        Send,
        Queue,
    }

    private static MacTaskPanel? _current;
    private static IntPtr _panelClass;
    private static IntPtr _targetClass;

    private readonly IntPtr _panel;
    private readonly IntPtr _list;
    private readonly IntPtr _content;
    private readonly IntPtr _target;
    private readonly Dictionary<string, Row> _rows = new();
    private readonly Dictionary<int, string> _slots = new();
    private int _nextSlot;

    public event Action<string>? OpenRequested;
    public event Action<string>? PauseRequested;
    public event Action<string>? ResumeRequested;
    public event Action<string>? StopRequested;

    /// <summary>插话：任务 ID、说的话、steer（插话）/ queue（排到这一轮之后）。</summary>
    public event Action<string, string, string>? InterjectRequested;

    /// <summary>鼠标移进 / 移出面板。</summary>
    public event Action<bool>? HoverChanged;

    private MacTaskPanel(IntPtr panel, IntPtr content, IntPtr list, IntPtr target)
    {
        _panel = panel;
        _content = content;
        _list = list;
        _target = target;
    }

    public static MacTaskPanel? TryCreate(string theme)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
            // 无边框 + 不激活程序（1 << 7）；子类让它能拿键盘焦点（插话要打字）
            var panel = ObjC.SendRect(ObjC.Send(PanelClass(), ObjC.Sel("alloc")),
                ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), new ObjC.NSRect(0, 0, ContentWidth + 20, 120), 1 << 7, 2, false);
            ObjC.Send(panel, ObjC.Sel("setTitle:"), ObjC.Str("FlyknitBuddy Tasks"));
            ObjC.SendNInt(panel, ObjC.Sel("setLevel:"), 3); // 和悬浮球同一层
            ObjC.SendBool(panel, ObjC.Sel("setFloatingPanel:"), true);
            ObjC.SendBool(panel, ObjC.Sel("setHidesOnDeactivate:"), false);
            ObjC.SendBool(panel, ObjC.Sel("setBecomesKeyOnlyIfNeeded:"), true);
            ObjC.SendBool(panel, ObjC.Sel("setReleasedWhenClosed:"), false);
            ObjC.SendBool(panel, ObjC.Sel("setOpaque:"), false);
            ObjC.SendBool(panel, ObjC.Sel("setHasShadow:"), true);
            ObjC.Send(panel, ObjC.Sel("setBackgroundColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("clearColor")));
            ObjC.SendNInt(panel, ObjC.Sel("setCollectionBehavior:"), 1 | 16 | 64 | 256);
            var appearance = theme switch
            {
                "dark" => "NSAppearanceNameDarkAqua",
                "light" => "NSAppearanceNameAqua",
                _ => null,
            };
            if (appearance is not null)
            {
                ObjC.Send(panel, ObjC.Sel("setAppearance:"), ObjC.Send(ObjC.Class("NSAppearance"), ObjC.Sel("appearanceNamed:"), ObjC.Str(appearance)));
            }

            // 毛玻璃圆角底（和系统弹出框一样的材质）
            var content = ObjC.New("NSVisualEffectView");
            ObjC.SendNInt(content, ObjC.Sel("setMaterial:"), 6); // popover
            ObjC.SendNInt(content, ObjC.Sel("setBlendingMode:"), 0); // behindWindow
            ObjC.SendNInt(content, ObjC.Sel("setState:"), 1); // active
            ObjC.SendBool(content, ObjC.Sel("setWantsLayer:"), true);
            var layer = ObjC.Send(content, ObjC.Sel("layer"));
            ObjC.SendDouble(layer, ObjC.Sel("setCornerRadius:"), 12);
            ObjC.SendBool(layer, ObjC.Sel("setMasksToBounds:"), true);
            ObjC.Send(panel, ObjC.Sel("setContentView:"), content);
            ObjC.Send(content, ObjC.Sel("release"));

            var list = Stack(vertical: true, spacing: 6);
            ObjC.SendBool(list, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
            ObjC.Send(content, ObjC.Sel("addSubview:"), list);
            Pin(list, content, "leadingAnchor", 10);
            Pin(list, content, "topAnchor", 10);
            Pin(content, list, "trailingAnchor", 10);
            Pin(content, list, "bottomAnchor", 10);

            // 鼠标移进 / 移出面板（收面板用）
            Track(content, target);

            _current = new MacTaskPanel(panel, content, list, target);
            return _current;
        }
        catch (Exception ex)
        {
            Log.Warn("任务面板创建失败", ex);
            return null;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public bool IsVisible => ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>员工正在面板里打插话：这时鼠标移开也不收起面板。</summary>
    public bool Editing => _rows.Values.Any(r => r.InputOpen && (r.Text.Length > 0 || ObjC.SendReturnBool(_panel, ObjC.Sel("isKeyWindow"))));

    /// <summary>自检用：现在有几个任务块。</summary>
    internal int RowCount => _rows.Count;

    public void Hide() => ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);

    /// <summary>按最新的任务列表刷新（保留正在打的插话）。没有任务时收起。</summary>
    public void Update(IReadOnlyList<RunSnapshot> runs)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var shown = runs.Take(MaxRows).ToList();
            foreach (var id in _rows.Keys.Where(id => shown.All(r => r.ConversationId != id)).ToList())
            {
                var row = _rows[id];
                ObjC.Send(_list, ObjC.Sel("removeArrangedSubview:"), row.Root);
                ObjC.Send(row.Root, ObjC.Sel("removeFromSuperview"));
                _slots.Remove(row.Slot);
                _rows.Remove(id);
            }
            foreach (var run in shown)
            {
                if (!_rows.TryGetValue(run.ConversationId, out var row))
                {
                    var slot = _nextSlot++;
                    row = new Row(this, slot);
                    _rows[run.ConversationId] = row;
                    _slots[slot] = run.ConversationId;
                    ObjC.Send(_list, ObjC.Sel("addArrangedSubview:"), row.Root);
                }
                row.Set(run, DateTimeOffset.Now);
            }
            if (runs.Count == 0 && IsVisible)
            {
                Hide();
            }
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>贴着悬浮球显示：球在屏幕右半边就放左边，否则放右边；上下不超出屏幕可用区域。不抢焦点。</summary>
    internal void ShowNear(ObjC.NSRect ball)
    {
        Fit(ball);
        ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));
    }

    private ObjC.NSRect _anchor;

    private void Fit(ObjC.NSRect ball)
    {
        _anchor = ball;
        ObjC.Send(_content, ObjC.Sel("layoutSubtreeIfNeeded"));
        var size = ObjC.SendReturnSize(_list, ObjC.Sel("fittingSize"));
        var width = ContentWidth + 20;
        var height = Math.Max(60, size.Height + 20);
        var area = MacFloatingBall.VisibleAreaAt(ball.X + ball.Width / 2, ball.Y + ball.Height / 2);
        var x = ball.X + ball.Width / 2 > area.X + area.Width / 2 ? ball.X - width + 8 : ball.X + ball.Width - 8;
        var y = Math.Clamp(ball.Y + ball.Height / 2 - height / 2, area.Y + 4, Math.Max(area.Y + 4, area.Y + area.Height - height - 4));
        ObjC.SendRect(_panel, ObjC.Sel("setFrame:display:animate:"), new ObjC.NSRect(x, y, width, height), true, false);
    }

    /// <summary>一行状态文字：「已暂停 · 2/5 · 3:12 · 正在做的事」。</summary>
    internal static string StatusLine(RunSnapshot run, DateTimeOffset now)
    {
        var elapsed = now - run.StartedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }
        var time = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"m\:ss");
        var parts = new List<string>();
        if (run.Paused)
        {
            parts.Add(NativeStrings.T("ball.panel.paused"));
        }
        if (run.Total > 0)
        {
            parts.Add($"{run.Done}/{run.Total}");
        }
        parts.Add(time);
        if (run.Step.Length > 0)
        {
            parts.Add(run.Step);
        }
        return string.Join(" · ", parts);
    }

    private void OnAction(nint tag)
    {
        var slot = (int)(tag / 8);
        if (!_slots.TryGetValue(slot, out var id) || !_rows.TryGetValue(id, out var row))
        {
            return;
        }
        switch ((Act)(tag % 8))
        {
            case Act.Open:
                Hide();
                OpenRequested?.Invoke(id);
                break;
            case Act.PauseResume:
                if (row.Paused)
                {
                    ResumeRequested?.Invoke(id);
                }
                else
                {
                    PauseRequested?.Invoke(id);
                }
                break;
            case Act.Stop:
                StopRequested?.Invoke(id);
                break;
            case Act.ToggleInput:
                row.ToggleInput();
                Fit(_anchor);
                if (row.InputOpen)
                {
                    // 要打字就得让面板拿到键盘焦点（不激活程序，员工原来的程序还在前台）
                    ObjC.Send(_panel, ObjC.Sel("makeKeyWindow"));
                    ObjC.Send(_panel, ObjC.Sel("makeFirstResponder:"), row.Input);
                }
                break;
            case Act.Send:
            case Act.Queue:
                var text = row.Text.Trim();
                if (text.Length == 0)
                {
                    return;
                }
                InterjectRequested?.Invoke(id, text, (Act)(tag % 8) == Act.Send ? "steer" : "queue");
                row.ClearInput();
                Fit(_anchor);
                break;
        }
    }

    // —— 一个任务 ——

    private sealed class Row
    {
        private readonly IntPtr _title;
        private readonly IntPtr _status;
        private readonly IntPtr _bar;
        private readonly IntPtr _pause;
        private readonly IntPtr _inputBox;

        public int Slot { get; }
        public IntPtr Root { get; }
        public IntPtr Input { get; }
        public bool Paused { get; private set; }
        public bool InputOpen => !ObjC.SendReturnBool(_inputBox, ObjC.Sel("isHidden"));
        public string Text => ObjC.ToManaged(ObjC.Send(Input, ObjC.Sel("stringValue"))) ?? "";

        public Row(MacTaskPanel panel, int slot)
        {
            Slot = slot;
            var t = panel._target;
            nint Tag(Act a) => slot * 8 + (int)a;

            // 标题：点了回到这个任务
            _title = Button(t, "", Tag(Act.Open));
            ObjC.SendBool(_title, ObjC.Sel("setBordered:"), false);
            ObjC.SendNInt(_title, ObjC.Sel("setAlignment:"), 0); // 左对齐
            ObjC.Send(_title, ObjC.Sel("setFont:"), ObjC.SendDouble(ObjC.Class("NSFont"), ObjC.Sel("boldSystemFontOfSize:"), 13.5));
            ObjC.SendNInt(ObjC.Send(_title, ObjC.Sel("cell")), ObjC.Sel("setLineBreakMode:"), 4); // 太长时尾部省略
            ObjC.Send(_title, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T("ball.panel.open")));
            Width(_title, ContentWidth);

            _status = ObjC.Send(ObjC.Class("NSTextField"), ObjC.Sel("labelWithString:"), ObjC.Str(""));
            ObjC.Send(_status, ObjC.Sel("setFont:"), ObjC.SendDouble(ObjC.Class("NSFont"), ObjC.Sel("systemFontOfSize:"), 12));
            ObjC.Send(_status, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("secondaryLabelColor")));
            ObjC.SendNInt(_status, ObjC.Sel("setLineBreakMode:"), 4);
            Width(_status, ContentWidth);

            _bar = ObjC.New("NSProgressIndicator");
            ObjC.SendNInt(_bar, ObjC.Sel("setStyle:"), 0); // 条形
            ObjC.SendBool(_bar, ObjC.Sel("setIndeterminate:"), false);
            ObjC.SendDouble(_bar, ObjC.Sel("setMinValue:"), 0);
            ObjC.SendNInt(_bar, ObjC.Sel("setControlSize:"), 1); // 细一点
            Width(_bar, ContentWidth);

            _pause = Button(t, NativeStrings.T("ball.panel.pause"), Tag(Act.PauseResume));
            var stop = Button(t, NativeStrings.T("ball.panel.stop"), Tag(Act.Stop));
            var talk = Button(t, NativeStrings.T("ball.panel.interject"), Tag(Act.ToggleInput));
            var buttons = Stack(vertical: false, spacing: 6);
            Width(buttons, ContentWidth);
            AddRight(buttons, _pause);
            AddRight(buttons, stop);
            AddRight(buttons, talk);

            // 插话：说明、输入框（回车 = 插话）、「排到之后」「插话」
            var hint = ObjC.Send(ObjC.Class("NSTextField"), ObjC.Sel("wrappingLabelWithString:"), ObjC.Str(NativeStrings.T("ball.panel.placeholder")));
            ObjC.Send(hint, ObjC.Sel("setFont:"), ObjC.SendDouble(ObjC.Class("NSFont"), ObjC.Sel("systemFontOfSize:"), 11.5));
            ObjC.Send(hint, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("secondaryLabelColor")));
            Width(hint, ContentWidth);
            Input = ObjC.New("NSTextField");
            ObjC.Send(Input, ObjC.Sel("setPlaceholderString:"), ObjC.Str(NativeStrings.T("ball.panel.interject")));
            ObjC.Send(Input, ObjC.Sel("setTarget:"), t);
            ObjC.Send(Input, ObjC.Sel("setAction:"), ObjC.Sel("flyknitTask:"));
            ObjC.SendNInt(Input, ObjC.Sel("setTag:"), Tag(Act.Send));
            // 只在按回车时发，点别处（失去焦点）不发
            ObjC.SendBool(ObjC.Send(Input, ObjC.Sel("cell")), ObjC.Sel("setSendsActionOnEndEditing:"), false);
            Width(Input, ContentWidth);
            var queue = Button(t, NativeStrings.T("ball.panel.queue"), Tag(Act.Queue));
            var send = Button(t, NativeStrings.T("ball.panel.send"), Tag(Act.Send));
            var sendRow = Stack(vertical: false, spacing: 6);
            Width(sendRow, ContentWidth);
            AddRight(sendRow, queue);
            AddRight(sendRow, send);
            _inputBox = Stack(vertical: true, spacing: 6);
            ObjC.Send(_inputBox, ObjC.Sel("addArrangedSubview:"), hint);
            ObjC.Send(_inputBox, ObjC.Sel("addArrangedSubview:"), Input);
            ObjC.Send(Input, ObjC.Sel("release")); // 加进去以后由父视图持有
            ObjC.Send(_inputBox, ObjC.Sel("addArrangedSubview:"), sendRow);
            ObjC.SendBool(_inputBox, ObjC.Sel("setHidden:"), true);

            Root = Stack(vertical: true, spacing: 4);
            ObjC.SendRect(Root, ObjC.Sel("setEdgeInsets:"), new ObjC.NSRect(6, 4, 6, 4)); // 上、左、下、右
            foreach (var view in new[] { _title, _status, _bar, buttons, _inputBox })
            {
                ObjC.Send(Root, ObjC.Sel("addArrangedSubview:"), view);
            }
            ObjC.Send(_bar, ObjC.Sel("release")); // 同上
        }

        public void Set(RunSnapshot run, DateTimeOffset now)
        {
            Paused = run.Paused;
            ObjC.Send(_title, ObjC.Sel("setTitle:"), ObjC.Str((run.Remote ? "📱 " : "") + run.Title));
            ObjC.Send(_status, ObjC.Sel("setStringValue:"), ObjC.Str(StatusLine(run, now)));
            ObjC.Send(_status, ObjC.Sel("setToolTip:"), run.Step.Length > 0 ? ObjC.Str(run.Step) : IntPtr.Zero);
            ObjC.SendBool(_bar, ObjC.Sel("setHidden:"), run.Total <= 0);
            if (run.Total > 0)
            {
                ObjC.SendDouble(_bar, ObjC.Sel("setMaxValue:"), run.Total);
                ObjC.SendDouble(_bar, ObjC.Sel("setDoubleValue:"), Math.Clamp(run.Done, 0, run.Total));
            }
            ObjC.Send(_pause, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T(run.Paused ? "ball.panel.resume" : "ball.panel.pause")));
        }

        public void ToggleInput() => ObjC.SendBool(_inputBox, ObjC.Sel("setHidden:"), InputOpen);

        public void ClearInput()
        {
            ObjC.Send(Input, ObjC.Sel("setStringValue:"), ObjC.Str(""));
            ObjC.SendBool(_inputBox, ObjC.Sel("setHidden:"), true);
        }
    }

    // —— 控件小工具 ——

    private static IntPtr Button(IntPtr target, string title, nint tag)
    {
        var button = ObjC.Send(ObjC.Class("NSButton"), ObjC.Sel("buttonWithTitle:target:action:"), ObjC.Str(title), target, ObjC.Sel("flyknitTask:"));
        ObjC.SendNInt(button, ObjC.Sel("setTag:"), tag);
        ObjC.SendNInt(button, ObjC.Sel("setControlSize:"), 1); // small
        ObjC.Send(button, ObjC.Sel("setFont:"), ObjC.SendDouble(ObjC.Class("NSFont"), ObjC.Sel("systemFontOfSize:"), 12));
        return button;
    }

    private static IntPtr Stack(bool vertical, double spacing)
    {
        var stack = ObjC.New("NSStackView");
        ObjC.SendNInt(stack, ObjC.Sel("setOrientation:"), vertical ? 1 : 0);
        if (vertical)
        {
            ObjC.SendNInt(stack, ObjC.Sel("setAlignment:"), 5); // NSLayoutAttributeLeading
        }
        ObjC.SendDouble(stack, ObjC.Sel("setSpacing:"), spacing);
        ObjC.Send(stack, ObjC.Sel("autorelease"));
        return stack;
    }

    /// <summary>加到横排的右边（NSStackViewGravityTrailing = 3）。</summary>
    private static void AddRight(IntPtr stack, IntPtr view) =>
        ObjC.Send(stack, ObjC.Sel("addView:inGravity:"), view, (IntPtr)3);

    private static void Width(IntPtr view, double width)
    {
        var anchor = ObjC.Send(view, ObjC.Sel("widthAnchor"));
        ObjC.SendBool(ObjC.SendDouble(anchor, ObjC.Sel("constraintEqualToConstant:"), width), ObjC.Sel("setActive:"), true);
    }

    /// <summary>a 的边 = b 的同一边 + inset（用来把内容贴在面板里，四周留白）。</summary>
    private static void Pin(IntPtr a, IntPtr b, string edge, double inset)
    {
        var from = ObjC.Send(a, ObjC.Sel(edge));
        var to = ObjC.Send(b, ObjC.Sel(edge));
        ObjC.SendBool(ObjC.SendObjDouble(from, ObjC.Sel("constraintEqualToAnchor:constant:"), to, inset), ObjC.Sel("setActive:"), true);
    }

    /// <summary>鼠标移进 / 移出 view 时通知 owner（mouseEntered: / mouseExited:）。</summary>
    internal static void Track(IntPtr view, IntPtr owner)
    {
        // 移进移出（1）+ 程序不在前台也算（0x80）+ 跟着 view 大小走（0x200）
        var area = ObjC.SendRect(ObjC.Send(ObjC.Class("NSTrackingArea"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithRect:options:owner:userInfo:"), new ObjC.NSRect(0, 0, 0, 0), 0x01 | 0x80 | 0x200, owner, IntPtr.Zero);
        ObjC.Send(view, ObjC.Sel("addTrackingArea:"), area);
        ObjC.Send(area, ObjC.Sel("release"));
    }

    // —— 运行时注册的类 ——

    private static IntPtr PanelClass()
    {
        if (_panelClass != IntPtr.Zero)
        {
            return _panelClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSPanel"), "FlyknitTaskPanel", IntPtr.Zero);
        // 无边框面板默认拿不到键盘焦点，插话输入框就打不了字
        ObjC.class_addMethod(cls, ObjC.Sel("canBecomeKeyWindow"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, byte>)&Yes, "c@:");
        // Esc 收起
        ObjC.class_addMethod(cls, ObjC.Sel("cancelOperation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Cancel, "v@:@");
        ObjC.objc_registerClassPair(cls);
        _panelClass = cls;
        return cls;
    }

    private static IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitTaskTarget", IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitTask:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnControl, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseEntered:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Entered, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseExited:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Exited, "v@:@");
        ObjC.objc_registerClassPair(cls);
        _targetClass = cls;
        return cls;
    }

    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Warn("任务面板回调出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static byte Yes(IntPtr self, IntPtr cmd) => 1;

    [UnmanagedCallersOnly]
    private static void Cancel(IntPtr self, IntPtr cmd, IntPtr sender) => Guard(() => _current?.Hide());

    [UnmanagedCallersOnly]
    private static void OnControl(IntPtr self, IntPtr cmd, IntPtr sender) =>
        Guard(() => _current?.OnAction(ObjC.SendReturnNInt(sender, ObjC.Sel("tag"))));

    [UnmanagedCallersOnly]
    private static void Entered(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.HoverChanged?.Invoke(true));

    [UnmanagedCallersOnly]
    private static void Exited(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.HoverChanged?.Invoke(false));

    /// <summary>自检用：模拟点第 index 个任务块的某个按钮。</summary>
    internal void Press(int index, string what)
    {
        var slot = _rows.Values.Select(r => r.Slot).OrderBy(s => s).ElementAtOrDefault(index);
        var act = what switch
        {
            "pause" => Act.PauseResume,
            "stop" => Act.Stop,
            "open" => Act.Open,
            _ => Act.ToggleInput,
        };
        OnAction(slot * 8 + (int)act);
    }
}
