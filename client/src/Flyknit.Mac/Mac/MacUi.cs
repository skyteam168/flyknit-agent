using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 悬浮球任务面板、划词翻译浮窗共用的 AppKit 小工具：不抢焦点的浮动面板（毛玻璃圆角底）、
/// 竖排 / 横排、按钮、文字、宽高约束、鼠标移进移出跟踪。全部在主线程上调。
/// </summary>
internal static unsafe class MacUi
{
    private static IntPtr _panelClass;
    private static readonly Dictionary<IntPtr, Action> CancelHandlers = new();

    /// <summary>
    /// 建一个浮在普通窗口上、不激活程序的面板（无边框，毛玻璃圆角底），里面放一个竖排（四周留 inset）。
    /// 面板能拿键盘焦点（要打字），Esc 调 onCancel。theme：system / light / dark（设置里的主题）。
    /// </summary>
    public static (IntPtr Panel, IntPtr Content, IntPtr Body) CreatePanel(string title, double width, double height, string theme,
        Action onCancel, double inset = 10, double spacing = 6)
    {
        // 无边框 + 不激活程序（1 << 7）；2 = NSBackingStoreBuffered
        var panel = ObjC.SendRect(ObjC.Send(PanelClass(), ObjC.Sel("alloc")),
            ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), new ObjC.NSRect(0, 0, width, height), 1 << 7, 2, false);
        ObjC.Send(panel, ObjC.Sel("setTitle:"), ObjC.Str(title));
        ObjC.SendNInt(panel, ObjC.Sel("setLevel:"), 3); // NSFloatingWindowLevel，和悬浮球同一层
        ObjC.SendBool(panel, ObjC.Sel("setFloatingPanel:"), true);
        ObjC.SendBool(panel, ObjC.Sel("setHidesOnDeactivate:"), false);
        ObjC.SendBool(panel, ObjC.Sel("setReleasedWhenClosed:"), false);
        ObjC.SendBool(panel, ObjC.Sel("setOpaque:"), false);
        ObjC.SendBool(panel, ObjC.Sel("setHasShadow:"), true);
        ObjC.Send(panel, ObjC.Sel("setBackgroundColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("clearColor")));
        // 每个桌面空间都在、切空间不跟着滑、不进 Cmd-` 轮换、全屏程序旁边也能显示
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
        CancelHandlers[panel] = onCancel;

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

        var body = Stack(vertical: true, spacing: spacing);
        ObjC.SendBool(body, ObjC.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), false);
        ObjC.Send(content, ObjC.Sel("addSubview:"), body);
        Pin(body, content, "leadingAnchor", inset);
        Pin(body, content, "topAnchor", inset);
        Pin(content, body, "trailingAnchor", inset);
        Pin(content, body, "bottomAnchor", inset);
        return (panel, content, body);
    }

    /// <summary>面板关掉、不再用了：忘掉它的 Esc 处理。</summary>
    public static void Forget(IntPtr panel) => CancelHandlers.Remove(panel);

    /// <summary>按内容算好高度（宽度固定），放在 (x, y)（左下角，全局坐标）。返回高度。</summary>
    public static double FitHeight(IntPtr content, IntPtr body, double inset)
    {
        ObjC.Send(content, ObjC.Sel("layoutSubtreeIfNeeded"));
        return ObjC.SendReturnSize(body, ObjC.Sel("fittingSize")).Height + inset * 2;
    }

    public static IntPtr Button(IntPtr target, string title, IntPtr action, nint tag)
    {
        var button = ObjC.Send(ObjC.Class("NSButton"), ObjC.Sel("buttonWithTitle:target:action:"), ObjC.Str(title), target, action);
        ObjC.SendNInt(button, ObjC.Sel("setTag:"), tag);
        ObjC.SendNInt(button, ObjC.Sel("setControlSize:"), 1); // small
        ObjC.Send(button, ObjC.Sel("setFont:"), Font(12));
        return button;
    }

    public static IntPtr Label(string text, double size, bool secondary = false, bool wrap = false, bool bold = false)
    {
        var label = ObjC.Send(ObjC.Class("NSTextField"), ObjC.Sel(wrap ? "wrappingLabelWithString:" : "labelWithString:"), ObjC.Str(text));
        ObjC.Send(label, ObjC.Sel("setFont:"), Font(size, bold));
        if (secondary)
        {
            ObjC.Send(label, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("secondaryLabelColor")));
        }
        if (!wrap)
        {
            ObjC.SendNInt(label, ObjC.Sel("setLineBreakMode:"), 4); // 太长时尾部省略
        }
        return label;
    }

    public static IntPtr Font(double size, bool bold = false) =>
        ObjC.SendDouble(ObjC.Class("NSFont"), ObjC.Sel(bold ? "boldSystemFontOfSize:" : "systemFontOfSize:"), size);

    public static IntPtr Stack(bool vertical, double spacing)
    {
        var stack = ObjC.New("NSStackView");
        ObjC.SendNInt(stack, ObjC.Sel("setOrientation:"), vertical ? 1 : 0);
        if (vertical)
        {
            ObjC.SendNInt(stack, ObjC.Sel("setAlignment:"), 5); // NSLayoutAttributeLeading
        }
        else
        {
            ObjC.SendNInt(stack, ObjC.Sel("setAlignment:"), 10); // NSLayoutAttributeCenterY
        }
        ObjC.SendDouble(stack, ObjC.Sel("setSpacing:"), spacing);
        ObjC.Send(stack, ObjC.Sel("autorelease"));
        return stack;
    }

    public static void Add(IntPtr stack, IntPtr view) => ObjC.Send(stack, ObjC.Sel("addArrangedSubview:"), view);

    /// <summary>加到横排的左边（NSStackViewGravityLeading = 1）。</summary>
    public static void AddLeft(IntPtr stack, IntPtr view) =>
        ObjC.Send(stack, ObjC.Sel("addView:inGravity:"), view, (IntPtr)1);

    /// <summary>加到横排的右边（NSStackViewGravityTrailing = 3）。</summary>
    public static void AddRight(IntPtr stack, IntPtr view) =>
        ObjC.Send(stack, ObjC.Sel("addView:inGravity:"), view, (IntPtr)3);

    public static void Width(IntPtr view, double width) => Size(view, "widthAnchor", width);

    public static void Height(IntPtr view, double height) => Size(view, "heightAnchor", height);

    private static void Size(IntPtr view, string anchorName, double value)
    {
        var anchor = ObjC.Send(view, ObjC.Sel(anchorName));
        ObjC.SendBool(ObjC.SendDouble(anchor, ObjC.Sel("constraintEqualToConstant:"), value), ObjC.Sel("setActive:"), true);
    }

    /// <summary>a 的边 = b 的同一边 + inset（用来把内容贴在面板里，四周留白）。</summary>
    public static void Pin(IntPtr a, IntPtr b, string edge, double inset)
    {
        var from = ObjC.Send(a, ObjC.Sel(edge));
        var to = ObjC.Send(b, ObjC.Sel(edge));
        ObjC.SendBool(ObjC.SendObjDouble(from, ObjC.Sel("constraintEqualToAnchor:constant:"), to, inset), ObjC.Sel("setActive:"), true);
    }

    /// <summary>鼠标移进 / 移出 view 时通知 owner（mouseEntered: / mouseExited:）。</summary>
    public static void Track(IntPtr view, IntPtr owner)
    {
        // 移进移出（1）+ 程序不在前台也算（0x80）+ 跟着 view 大小走（0x200）
        var area = ObjC.SendRect(ObjC.Send(ObjC.Class("NSTrackingArea"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithRect:options:owner:userInfo:"), new ObjC.NSRect(0, 0, 0, 0), 0x01 | 0x80 | 0x200, owner, IntPtr.Zero);
        ObjC.Send(view, ObjC.Sel("addTrackingArea:"), area);
        ObjC.Send(area, ObjC.Sel("release"));
    }

    /// <summary>面板放在 (x, y)，宽 width、高 height，整个挪进 area 里。</summary>
    public static void Place(IntPtr panel, ObjC.NSRect area, double x, double y, double width, double height)
    {
        x = Math.Clamp(x, area.X + 4, Math.Max(area.X + 4, area.X + area.Width - width - 4));
        y = Math.Clamp(y, area.Y + 4, Math.Max(area.Y + 4, area.Y + area.Height - height - 4));
        ObjC.SendRect(panel, ObjC.Sel("setFrame:display:animate:"), new ObjC.NSRect(x, y, width, height), true, false);
    }

    private static IntPtr PanelClass()
    {
        if (_panelClass != IntPtr.Zero)
        {
            return _panelClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSPanel"), "FlyknitPanel", IntPtr.Zero);
        // 无边框面板默认拿不到键盘焦点，输入框就打不了字
        ObjC.class_addMethod(cls, ObjC.Sel("canBecomeKeyWindow"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, byte>)&Yes, "c@:");
        ObjC.class_addMethod(cls, ObjC.Sel("cancelOperation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Cancel, "v@:@");
        ObjC.objc_registerClassPair(cls);
        _panelClass = cls;
        return cls;
    }

    [UnmanagedCallersOnly]
    private static byte Yes(IntPtr self, IntPtr cmd) => 1;

    /// <summary>Esc：交给这个面板自己的处理。</summary>
    [UnmanagedCallersOnly]
    private static void Cancel(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            if (CancelHandlers.TryGetValue(self, out var handler))
            {
                handler();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("面板 Esc 回调出错", ex);
        }
    }
}
