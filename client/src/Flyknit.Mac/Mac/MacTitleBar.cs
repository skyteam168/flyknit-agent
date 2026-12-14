using System;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 主窗口的标题栏做成「透明 + 内容顶到最上面」，红绿灯直接落在界面上，和别的 Mac 程序一样。
/// 以前用系统默认标题栏，深色模式下是一条黑色横条，和下面浅色的界面分成两层。
///
/// 做法：
/// - styleMask 加 FullSizeContentView，标题栏透明、标题文字隐藏；
/// - 红绿灯往下挪，和界面顶栏（52px）的内容对齐。AppKit 改窗口大小、退出全屏、切换焦点时会把它们摆回原位，所以收到这些通知就再挪一次；
/// - 网页盖住了原来的标题栏，系统拖不动窗口了。页面在拖动区域按下鼠标时发 window.startDrag，由 <see cref="Drag"/> 交给系统拖动
///   （页面那边见 web/src/appRegion.ts 和 main.ts）。
///
/// 页面在 &lt;html data-host="mac"&gt; 下给红绿灯留出位置（Sidebar.vue、TopBar.vue）。
/// 全部在主线程上调。
/// </summary>
internal static unsafe class MacTitleBar
{
    private const nuint FullSizeContentView = 1 << 15;
    private const nuint FullScreen = 1 << 14;
    private const nint TitleHidden = 1;
    private const nuint LeftMouseDown = 1;
    private const nuint LeftMouseDragged = 6;

    /// <summary>红绿灯左边距，和侧栏的产品标志对齐（.brand 左边距 18px）。</summary>
    private const double ButtonsX = 18;

    /// <summary>红绿灯中心离窗口顶边的距离：界面顶栏 52px 高，内容在 26px 处居中。</summary>
    private const double ButtonsCenterY = 26;

    private static IntPtr _window;

    /// <summary>正在退全屏（WillExit 到 DidExit / DidFailToExit 之间）：这段时间红绿灯藏着，不摆也不显示。</summary>
    private static bool _exiting;

    /// <summary>进出系统全屏（true = 进）。全屏时红绿灯藏进系统顶栏，页面把给它们留的那一行收起来。</summary>
    public static Action<bool>? FullScreenChanged { get; set; }
    private static IntPtr _targetClass;
    private static IntPtr _target;

    private static readonly string[] Relayout =
    [
        "NSWindowDidResizeNotification",
        "NSWindowDidEndLiveResizeNotification",
        "NSWindowDidExitFullScreenNotification",
        "NSWindowDidBecomeKeyNotification",
        "NSWindowDidResignKeyNotification",
        "NSWindowDidChangeBackingPropertiesNotification",
    ];

    public static bool Install(IntPtr window)
    {
        if (window == IntPtr.Zero || _window != IntPtr.Zero)
        {
            return false;
        }
        try
        {
            var mask = (nuint)ObjC.SendReturnNInt(window, ObjC.Sel("styleMask"));
            ObjC.SendNInt(window, ObjC.Sel("setStyleMask:"), (nint)(mask | FullSizeContentView));
            ObjC.SendBool(window, ObjC.Sel("setTitlebarAppearsTransparent:"), true);
            ObjC.SendNInt(window, ObjC.Sel("setTitleVisibility:"), TitleHidden);
            _window = window;
            _target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
            var center = ObjC.Send(ObjC.Class("NSNotificationCenter"), ObjC.Sel("defaultCenter"));
            foreach (var name in Relayout)
            {
                ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"), _target, ObjC.Sel("flyknitRelayout:"), ObjC.Str(name), window);
            }
            // 红绿灯在进全屏的动画里一直在，动画完了才藏进系统顶栏；退全屏一开始就回来了。
            // 所以进全屏等动画结束再收起那一行，退全屏一开始就把位置留出来——两头都不会和产品名叠在一起
            ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"), _target, ObjC.Sel("flyknitEnterFull:"), ObjC.Str("NSWindowDidEnterFullScreenNotification"), window);
            ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"), _target, ObjC.Sel("flyknitExitFull:"), ObjC.Str("NSWindowWillExitFullScreenNotification"), window);
            // 退全屏的动画里，AppKit 把红绿灯放回窗口时页面还是全屏时的排版（给红绿灯留的那一行收着，消息和重新排版要晚一拍），
            // 两者就叠在产品名上。Electron 的做法一样：退全屏一开始把整个按钮容器藏起来，退完再显示（这里再淡入一下）
            ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"), _target, ObjC.Sel("flyknitShowButtons:"), ObjC.Str("NSWindowDidExitFullScreenNotification"), window);
            ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"), _target, ObjC.Sel("flyknitShowButtons:"), ObjC.Str("NSWindowDidFailToExitFullScreenNotification"), window);
            PlaceButtons();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Mac 标题栏改成透明失败，照旧用系统标题栏", ex);
            return false;
        }
    }

    /// <summary>页面在拖动区域按下了鼠标：交给系统拖窗口。鼠标已经松开（消息到得晚）就不拖。</summary>
    public static void Drag()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }
        // 左键还按着才拖：页面消息是异步到的，松开以后再拖窗口会粘在鼠标上
        if ((ObjC.SendReturnNInt(ObjC.Class("NSEvent"), ObjC.Sel("pressedMouseButtons")) & 1) == 0)
        {
            return;
        }
        // 页面消息经 WKWebView 的进程间通信才到，这时 NSApp 的当前事件多半已经不是那次按下了：
        // 不是鼠标按下 / 拖动就照现在的鼠标位置造一个「左键按下」交给系统拖
        var ev = ObjC.Send(ObjC.App, ObjC.Sel("currentEvent"));
        var type = ev == IntPtr.Zero ? 0 : (nuint)ObjC.SendReturnNInt(ev, ObjC.Sel("type"));
        if (type != LeftMouseDown && type != LeftMouseDragged)
        {
            var location = ObjC.SendReturnPoint(_window, ObjC.Sel("mouseLocationOutsideOfEventStream"));
            var uptime = ObjC.SendReturnDouble(ObjC.Send(ObjC.Class("NSProcessInfo"), ObjC.Sel("processInfo")), ObjC.Sel("systemUptime"));
            var number = ObjC.SendReturnNInt(_window, ObjC.Sel("windowNumber"));
            ev = ObjC.SendMouseEvent(ObjC.Class("NSEvent"),
                ObjC.Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                LeftMouseDown, location, 0, uptime, number, IntPtr.Zero, 0, 1, 1f);
            if (ev == IntPtr.Zero)
            {
                Log.Warn("拖动窗口：造不出鼠标事件");
                return;
            }
        }
        ObjC.Send(_window, ObjC.Sel("performWindowDragWithEvent:"), ev);
    }

    /// <summary>
    /// 窗口外观跟着界面主题走（页面换主题时调，见 MacMainWindow.SetBackground）。
    /// 不设的话窗口跟系统：系统是深色、界面是浅色时，失去焦点的灰色红绿灯按深色底画成半透明的白，落在浅色界面上几乎看不见。
    /// </summary>
    public static void SetDark(bool dark)
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }
        var appearance = ObjC.Send(ObjC.Class("NSAppearance"), ObjC.Sel("appearanceNamed:"),
            ObjC.Str(dark ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua"));
        ObjC.Send(_window, ObjC.Sel("setAppearance:"), appearance);
    }

    private static void PlaceButtons()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }
        var mask = (nuint)ObjC.SendReturnNInt(_window, ObjC.Sel("styleMask"));
        if ((mask & FullScreen) != 0 || _exiting)
        {
            // 全屏时红绿灯在系统顶栏里，不动；退全屏的动画里藏着（动画中途的改大小通知会走到这里，不能把它们提前放出来）
            return;
        }
        var close = ObjC.SendNInt(_window, ObjC.Sel("standardWindowButton:"), 0);
        var mini = ObjC.SendNInt(_window, ObjC.Sel("standardWindowButton:"), 1);
        var zoom = ObjC.SendNInt(_window, ObjC.Sel("standardWindowButton:"), 2);
        if (close == IntPtr.Zero || mini == IntPtr.Zero || zoom == IntPtr.Zero)
        {
            return;
        }
        // 按钮在 NSTitlebarView 里，NSTitlebarView 在 NSTitlebarContainerView 里：把容器加高，按钮落到想要的高度
        var container = ObjC.Send(ObjC.Send(close, ObjC.Sel("superview")), ObjC.Sel("superview"));
        if (container == IntPtr.Zero)
        {
            return;
        }
        var closeFrame = ObjC.SendReturnRect(close, ObjC.Sel("frame"));
        var gap = ButtonsCenterY - closeFrame.Height / 2;
        var height = closeFrame.Height + gap;
        var windowFrame = ObjC.SendReturnRect(_window, ObjC.Sel("frame"));
        var bar = ObjC.SendReturnRect(container, ObjC.Sel("frame"));
        bar.Height = height;
        bar.Y = windowFrame.Height - height;
        ObjC.SendRect(container, ObjC.Sel("setFrame:"), bar);
        ObjC.SendBool(container, ObjC.Sel("setHidden:"), false);
        var spacing = ObjC.SendReturnRect(mini, ObjC.Sel("frame")).X - closeFrame.X;
        if (spacing <= 0)
        {
            spacing = 20;
        }
        var i = 0;
        foreach (var button in new[] { close, mini, zoom })
        {
            // 高度也自己定（贴在加高后的容器底边）：窗口失去焦点时 AppKit 按 28px 的标题栏重算按钮的 y，
            // 沿用它的 y 会把按钮挤出容器、被裁掉——切到别的程序后红绿灯整个不见了
            ObjC.SendPoint(button, ObjC.Sel("setFrameOrigin:"), new ObjC.NSPoint { X = ButtonsX + i * spacing, Y = 0 });
            ObjC.SendBool(button, ObjC.Sel("setHidden:"), false);
            i++;
        }
    }

    private static IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitTitleBarTarget", IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitRelayout:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnRelayout, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitRelayoutLater:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnRelayoutLater, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitEnterFull:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnEnterFull, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitExitFull:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnExitFull, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitShowButtons:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnShowButtons, "v@:@");
        ObjC.objc_registerClassPair(cls);
        _targetClass = cls;
        return cls;
    }

    [UnmanagedCallersOnly]
    private static void OnRelayout(IntPtr self, IntPtr sel, IntPtr notification)
    {
        try
        {
            PlaceButtons();
            // 通知先到、AppKit 自己的重新排布在这之后才做（切焦点时尤其如此）：下一轮再摆一次，摆在它后面
            // 只取消上一次的「再摆一次」，不能把退全屏那个 2 秒的兜底也取消了
            ObjC.Send(ObjC.Class("NSObject"), ObjC.Sel("cancelPreviousPerformRequestsWithTarget:selector:object:"), _target, ObjC.Sel("flyknitRelayoutLater:"), IntPtr.Zero);
            ObjC.SendSelObjDouble(_target, ObjC.Sel("performSelector:withObject:afterDelay:"), ObjC.Sel("flyknitRelayoutLater:"), IntPtr.Zero, 0.0);
        }
        catch (Exception ex)
        {
            Log.Warn("摆放红绿灯出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnRelayoutLater(IntPtr self, IntPtr sel, IntPtr arg)
    {
        try
        {
            PlaceButtons();
        }
        catch (Exception ex)
        {
            Log.Warn("摆放红绿灯出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnEnterFull(IntPtr self, IntPtr sel, IntPtr notification) => Notify(true);

    [UnmanagedCallersOnly]
    private static void OnExitFull(IntPtr self, IntPtr sel, IntPtr notification)
    {
        try
        {
            _exiting = true;
            SetButtonsVisible(false, 0);
            // 万一系统没发「退完了」（极少见），2 秒后照样放出来，不能让红绿灯一直不见
            ObjC.SendSelObjDouble(_target, ObjC.Sel("performSelector:withObject:afterDelay:"), ObjC.Sel("flyknitShowButtons:"), IntPtr.Zero, 2.0);
        }
        catch (Exception ex)
        {
            Log.Warn("退全屏时藏红绿灯出错", ex);
        }
        Notify(false);
    }

    [UnmanagedCallersOnly]
    private static void OnShowButtons(IntPtr self, IntPtr sel, IntPtr notification)
    {
        try
        {
            if (!_exiting)
            {
                return;
            }
            _exiting = false;
            PlaceButtons();
            SetButtonsVisible(true, 0.18);
            // 有的系统版本退完全屏后还会再排一次标题栏：下一轮再摆一次
            ObjC.SendSelObjDouble(_target, ObjC.Sel("performSelector:withObject:afterDelay:"), ObjC.Sel("flyknitRelayoutLater:"), IntPtr.Zero, 0.0);
        }
        catch (Exception ex)
        {
            _exiting = false;
            Log.Warn("恢复红绿灯出错", ex);
        }
    }

    /// <summary>
    /// 藏 / 显示红绿灯：按钮透明度 + 外面的容器一起（只改透明度的话，AppKit 退全屏时会把容器整个换回来，按钮的透明度可能被它重设）。
    /// seconds &gt; 0 时淡入。
    /// </summary>
    private static void SetButtonsVisible(bool visible, double seconds)
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }
        var context = ObjC.Class("NSAnimationContext");
        ObjC.Send(context, ObjC.Sel("beginGrouping"));
        ObjC.SendDouble(ObjC.Send(context, ObjC.Sel("currentContext")), ObjC.Sel("setDuration:"), seconds);
        for (nint i = 0; i < 3; i++)
        {
            var button = ObjC.SendNInt(_window, ObjC.Sel("standardWindowButton:"), i);
            if (button == IntPtr.Zero)
            {
                continue;
            }
            if (i == 0 && !visible)
            {
                var container = ObjC.Send(ObjC.Send(button, ObjC.Sel("superview")), ObjC.Sel("superview"));
                if (container != IntPtr.Zero)
                {
                    ObjC.SendBool(container, ObjC.Sel("setHidden:"), true);
                }
            }
            ObjC.SendDouble(visible && seconds > 0 ? ObjC.Send(button, ObjC.Sel("animator")) : button, ObjC.Sel("setAlphaValue:"), visible ? 1 : 0);
        }
        ObjC.Send(context, ObjC.Sel("endGrouping"));
    }

    private static void Notify(bool fullScreen)
    {
        try
        {
            FullScreenChanged?.Invoke(fullScreen);
        }
        catch (Exception ex)
        {
            Log.Warn("通知页面进出全屏出错", ex);
        }
    }
}
