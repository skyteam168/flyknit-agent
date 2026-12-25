using System;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 电脑操作时屏幕顶部的提示条（对应 Windows 的 DesktopBanner）：「FlyknitBuddy 正在操作「X」，请先别动鼠标键盘（按 Esc 停止）」+「停止」。
/// 员工点「停止」、按实体 Esc、或在 AI 动手时自己动鼠标（<see cref="MacDesktopEscape"/>）立刻停掉这个任务。不抢焦点（不激活程序的浮动面板）。
/// 全部在主线程上调。
/// </summary>
internal static unsafe class MacDesktopBanner
{
    private static IntPtr _panel;
    private static IntPtr _content;
    private static IntPtr _body;
    private static IntPtr _label;
    private static IntPtr _target;
    private static string? _conversationId;

    /// <summary>员工点了「停止」或按了 Esc：参数是正在操作的对话。</summary>
    public static Action<string>? StopRequested { get; set; }

    public static string? Current => _conversationId;

    public static bool IsVisible => _panel != IntPtr.Zero && ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>这个对话的接管判断（宿主给）；null = 不看鼠标。</summary>
    public static Func<string, Flyknit.Core.Desktop.DesktopTakeover?>? TakeoverFor { get; set; }

    /// <param name="handsOn">AI 正在真的动手：请员工先别动；false = 只是在看 / 指给员工看，员工照常操作。</param>
    public static void ShowFor(string conversationId, string title, bool handsOn = true)
    {
        _conversationId = conversationId;
        if (_panel == IntPtr.Zero)
        {
            Create();
        }
        ObjC.Send(_label, ObjC.Sel("setStringValue:"), ObjC.Str(NativeStrings.T(handsOn ? "desktop.banner" : "desktop.banner.look").Replace("{title}", title)));
        // 放在主屏幕顶部正中（菜单栏下面）
        var screen = ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("mainScreen"));
        var area = ObjC.SendReturnRect(screen, ObjC.Sel("visibleFrame"));
        const double width = 620;
        var height = MacUi.FitHeight(_content, _body, 10);
        MacUi.Place(_panel, area, area.X + (area.Width - width) / 2, area.Y + area.Height - height - 8, width, height);
        ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));
        MacDesktopEscape.Enable(OnEscape, JudgeMouse, OnMouseTakeover);
    }

    /// <summary>在事件监听回调里调：只读接管状态。dx = NaN 表示按下鼠标键。</summary>
    private static bool JudgeMouse(double dx, double dy, bool injected, bool overSelf)
    {
        if (_conversationId is not { } id || TakeoverFor?.Invoke(id) is not { } takeover)
        {
            return false;
        }
        return double.IsNaN(dx) ? takeover.OnMouseDown(injected, overSelf) : takeover.OnMouseMove(dx, dy, injected, overSelf);
    }

    private static void OnMouseTakeover()
    {
        if (_conversationId is { } id)
        {
            Log.Info("电脑操作：员工动了鼠标，停止任务");
            StopRequested?.Invoke(id);
        }
    }

    public static void HideFor(string conversationId)
    {
        if (_conversationId != conversationId)
        {
            return;
        }
        _conversationId = null;
        MacDesktopEscape.Disable();
        if (_panel != IntPtr.Zero)
        {
            ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);
        }
    }

    private static void OnEscape()
    {
        if (_conversationId is { } id)
        {
            Log.Info("电脑操作：员工按了 Esc，停止任务");
            StopRequested?.Invoke(id);
        }
    }

    private static void Create()
    {
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitDesktopBannerTarget", IntPtr.Zero);
        if (cls != IntPtr.Zero)
        {
            ObjC.class_addMethod(cls, ObjC.Sel("fkStop:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnStop, "v@:@");
            ObjC.objc_registerClassPair(cls);
        }
        else
        {
            cls = ObjC.Class("FlyknitDesktopBannerTarget");
        }
        _target = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
        (_panel, _content, _body) = MacUi.CreatePanel("FlyknitBuddy", 620, 44, "system", () => { }, inset: 10, spacing: 10);
        // 盖在所有窗口上面（包括全屏程序旁边）：员工随时看得到、点得到「停止」
        ObjC.SendNInt(_panel, ObjC.Sel("setLevel:"), 25); // NSStatusWindowLevel
        var row = MacUi.Stack(vertical: false, spacing: 10);
        _label = MacUi.Label("", 13, wrap: true);
        MacUi.Width(_label, 500);
        MacUi.Add(row, _label);
        MacUi.Add(row, MacUi.Button(_target, NativeStrings.T("desktop.stop"), ObjC.Sel("fkStop:"), 0));
        MacUi.Add(_body, row);
    }

    [UnmanagedCallersOnly]
    private static void OnStop(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            if (_conversationId is { } id)
            {
                Log.Info("电脑操作：员工点了「停止」");
                StopRequested?.Invoke(id);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("电脑操作：停止出错", ex);
        }
    }
}

/// <summary>
/// 员工按实体 Esc 立刻停掉电脑操作（对应 Windows 的低级键盘钩子 + Core DesktopEscape）：
/// 提示条显示期间装一个只听不改的键盘事件监听（CGEventTap listen-only），
/// - 只认员工真的按下的 Esc：AI 自己发的 Esc（desktop_key Esc 关对话框）带我们的标记，不算；
/// - 员工在 FlyknitBuddy 自己的窗口里按 Esc（关弹窗、取消确认）不算；
/// - Esc 照常传给当前窗口，不吞掉。
/// 监听要辅助功能权限（电脑操作本来就要）；装不上时只记日志，「停止」按钮照样能用。
/// </summary>
internal static unsafe class MacDesktopEscape
{
    private static IntPtr _tap;
    private static IntPtr _source;
    private static Action? _onEscape;
    private static Func<double, double, bool, bool, bool>? _judgeMouse;
    private static Action? _onMouse;
    private static bool _mouseFired;

    public static bool Active => _tap != IntPtr.Zero;

    /// <param name="judgeMouse">(dx, dy, 程序发的, 在自己窗口上) → 员工要不要接管；按下鼠标键时 dx = dy = NaN。null = 不看鼠标。</param>
    public static void Enable(Action onEscape, Func<double, double, bool, bool, bool>? judgeMouse = null, Action? onMouse = null)
    {
        _onEscape = onEscape;
        _judgeMouse = judgeMouse;
        _onMouse = onMouse;
        _mouseFired = false;
        if (_tap != IntPtr.Zero)
        {
            CGEventTapEnable(_tap, true);
            return;
        }
        // 会话级、只听（kCGEventTapOptionListenOnly = 1）：按键按下（10）；鼠标移动（5）、拖动（6、7）、左右其他键按下（1、3、25）
        const ulong mask = (1UL << 10) | (1UL << 5) | (1UL << 6) | (1UL << 7) | (1UL << 1) | (1UL << 3) | (1UL << 25);
        _tap = CGEventTapCreate(1, 0, 1, mask, &OnEvent, IntPtr.Zero);
        if (_tap == IntPtr.Zero)
        {
            Log.Warn("电脑操作：装不上 Esc 监听（没有辅助功能权限？），员工可以点提示条上的「停止」");
            return;
        }
        _source = CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
        CFRunLoopAddSource(CFRunLoopGetMain(), _source, CommonModes);
        CGEventTapEnable(_tap, true);
    }

    public static void Disable()
    {
        _onEscape = null;
        _judgeMouse = null;
        _onMouse = null;
        if (_tap != IntPtr.Zero)
        {
            CGEventTapEnable(_tap, false);
        }
    }

    /// <summary>判断一次按键要不要停（拆出来方便看规则）。</summary>
    internal static bool IsStop(long keyCode, long marker, bool foregroundIsSelf) =>
        keyCode == 53 && marker != MacDesktopDriver.InjectedMarker && !foregroundIsSelf;

    [UnmanagedCallersOnly]
    private static IntPtr OnEvent(IntPtr proxy, uint type, IntPtr e, IntPtr user)
    {
        try
        {
            // 系统嫌回调慢或员工输密码时会临时关掉监听：重新打开
            if (type is 0xFFFFFFFE or 0xFFFFFFFF)
            {
                if (_tap != IntPtr.Zero && _onEscape is not null)
                {
                    CGEventTapEnable(_tap, true);
                }
                return e;
            }
            if (type is 5 or 6 or 7 or 1 or 3 or 25)
            {
                OnMouse(type, e);
                return e;
            }
            if (type != 10 || _onEscape is not { } handler)
            {
                return e;
            }
            var keyCode = CGEventGetIntegerValueField(e, 9 /* kCGKeyboardEventKeycode */);
            var marker = CGEventGetIntegerValueField(e, 42 /* kCGEventSourceUserData */);
            var front = ObjC.Send(ObjC.Send(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("frontmostApplication"));
            var self = front != IntPtr.Zero && ObjC.SendReturnNInt(front, ObjC.Sel("processIdentifier")) == Environment.ProcessId;
            if (IsStop(keyCode, marker, self))
            {
                handler();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("电脑操作：Esc 监听出错", ex);
        }
        return e;
    }

    /// <summary>鼠标事件交给接管判断（AI 自己发的事件带我们的标记）；一次就够，剩下的交给主线程。</summary>
    private static void OnMouse(uint type, IntPtr e)
    {
        if (_mouseFired || _judgeMouse is not { } judge || _onMouse is not { } handler)
        {
            return;
        }
        var injected = CGEventGetIntegerValueField(e, 42 /* kCGEventSourceUserData */) == MacDesktopDriver.InjectedMarker;
        var front = ObjC.Send(ObjC.Send(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("frontmostApplication"));
        var self = front != IntPtr.Zero && ObjC.SendReturnNInt(front, ObjC.Sel("processIdentifier")) == Environment.ProcessId;
        var stop = type is 1 or 3 or 25
            ? judge(double.NaN, double.NaN, injected, self)
            : judge(CGEventGetIntegerValueField(e, 4 /* kCGMouseEventDeltaX */), CGEventGetIntegerValueField(e, 5 /* kCGMouseEventDeltaY */), injected, self);
        if (stop)
        {
            _mouseFired = true;
            handler(); // 已经在主线程（监听挂在主线程的 run loop 上）
        }
    }

    private static IntPtr CommonModes
    {
        get
        {
            var lib = NativeLibrary.Load(CoreFoundation);
            return Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, "kCFRunLoopCommonModes"));
        }
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong mask,
        delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr> callback, IntPtr userInfo);

    [DllImport(CoreGraphics)] private static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);
    [DllImport(CoreGraphics)] private static extern long CGEventGetIntegerValueField(IntPtr e, int field);
    [DllImport(CoreFoundation)] private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetMain();
    [DllImport(CoreFoundation)] private static extern void CFRunLoopAddSource(IntPtr loop, IntPtr source, IntPtr mode);
}
