using System;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;

namespace Flyknit.Client.Mac;

/// <summary>
/// AI 鼠标（对应 Windows/AiPointer.cs，docs/computer-use.md「看得见 AI 在点哪里」）：AI 操作桌面程序时，
/// 屏幕上一个紫色光标从上一个位置滑到要点 / 要填的控件上，落下时一圈波纹，旁边写「AI 正在点『保存』」。
/// 和员工自己的鼠标分开（AI 用辅助功能接口点的时候员工的鼠标不动）；窗口点穿、不抢焦点，几秒没动作自己淡掉。
/// 坐标用辅助功能接口给的全局坐标（点，左上角为原点），这里换成 Cocoa 的左下角坐标。全部在主线程上调。
/// </summary>
internal static class MacAiPointer
{
    private const double Width = 340;
    private const double Height = 64;
    // 光标尖在窗口里的位置（离左上角留出波纹的地方）
    private const double TipX = 16;
    private const double TipY = 16;
    private static readonly (byte R, byte G, byte B) Indigo = (0x1E, 0x66, 0xFD);
    // 「指给我看」用绿色：员工一眼分得清「AI 在点」和「请你点这里」
    private static readonly (byte R, byte G, byte B) Guide = (0x16, 0xA3, 0x4A);

    private static IntPtr _panel;
    private static IntPtr _ring;
    private static IntPtr _bubble;
    private static IntPtr _arrow;
    private static IntPtr _label;
    private static bool _placed;
    private static int _generation;

    public static bool IsVisible => _panel != IntPtr.Zero && ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>光标尖现在指着的全局坐标（左上角原点，和辅助功能接口一致），自检用。</summary>
    public static (double X, double Y) Tip
    {
        get
        {
            var frame = ObjC.SendReturnRect(_panel, ObjC.Sel("frame"));
            return (frame.X + TipX, PrimaryHeight() - (frame.Y + Height - TipY));
        }
    }

    /// <summary>
    /// 滑到 (x, y)（全局坐标，左上角原点），说明文字换成 <paramref name="text"/>。
    /// <paramref name="guide"/>：「指给我看」，绿色、一直停在那里一圈圈地闪（等员工自己点），不自己淡掉。
    /// </summary>
    public static void MoveTo(double x, double y, string text, bool guide = false)
    {
        if (_panel == IntPtr.Zero)
        {
            Create();
        }
        SetText(text);
        var color = guide ? Guide : Indigo;
        ObjC.Send(_arrow, ObjC.Sel("setFillColor:"), ObjC.CgColor(color.R, color.G, color.B));
        ObjC.Send(ObjC.Send(_bubble, ObjC.Sel("layer")), ObjC.Sel("setBackgroundColor:"), ObjC.CgColor(color.R, color.G, color.B));
        var generation = ++_generation;
        ObjC.SendDouble(_panel, ObjC.Sel("setAlphaValue:"), 1);
        if (!_placed || !IsVisible)
        {
            // 第一次：从目标下方一点滑上来，员工能看到它「过来」
            ObjC.SendRectBool(_panel, ObjC.Sel("setFrame:display:"), FrameFor(x - 60, y + 80), true);
            ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));
            _placed = true;
        }
        Animate(0.32, () => ObjC.SendRectBool(Animator(_panel), ObjC.Sel("setFrame:display:"), FrameFor(x, y), true));
        Ripple(0.32, repeat: guide);
        if (!guide)
        {
            // 3.5 秒内没有下一步就淡掉
            _ = FadeLaterAsync(generation);
        }
    }

    public static void HideNow()
    {
        _generation++;
        _placed = false;
        if (_panel != IntPtr.Zero)
        {
            ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);
        }
    }

    private static async System.Threading.Tasks.Task FadeLaterAsync(int generation)
    {
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(3.5));
        await MacMain.Run(() =>
        {
            if (generation == _generation && _panel != IntPtr.Zero)
            {
                Animate(0.4, () => ObjC.SendDouble(Animator(_panel), ObjC.Sel("setAlphaValue:"), 0));
            }
            return true;
        });
    }

    private static ObjC.NSRect FrameFor(double x, double y) =>
        new(x - TipX, PrimaryHeight() - y - (Height - TipY), Width, Height);

    /// <summary>主屏（菜单栏那块）的高度：全局坐标的上下翻转以它为准。</summary>
    private static double PrimaryHeight()
    {
        var screens = ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("screens"));
        if (screens == IntPtr.Zero || ObjC.SendReturnNInt(screens, ObjC.Sel("count")) == 0)
        {
            return 0;
        }
        return ObjC.SendReturnRect(ObjC.SendIndex(screens, ObjC.Sel("objectAtIndex:"), 0), ObjC.Sel("frame")).Height;
    }

    private static IntPtr Animator(IntPtr obj) => ObjC.Send(obj, ObjC.Sel("animator"));

    private static void Animate(double seconds, Action change)
    {
        var context = ObjC.Class("NSAnimationContext");
        ObjC.Send(context, ObjC.Sel("beginGrouping"));
        var current = ObjC.Send(context, ObjC.Sel("currentContext"));
        ObjC.SendDouble(current, ObjC.Sel("setDuration:"), seconds);
        // 先快后慢
        ObjC.Send(current, ObjC.Sel("setTimingFunction:"),
            ObjC.Send(ObjC.Class("CAMediaTimingFunction"), ObjC.Sel("functionWithName:"), ObjC.Str("easeOut")));
        change();
        ObjC.Send(context, ObjC.Sel("endGrouping"));
    }

    /// <summary>落下时一圈波纹：滑到位以后（延迟 <paramref name="delay"/> 秒）放大并淡出。</summary>
    private static void Ripple(double delay, bool repeat = false)
    {
        ObjC.Send(_ring, ObjC.Sel("removeAllAnimations"));
        var begin = CACurrentMediaTime() + delay;
        Add("transform.scale", 0.4, 1.8);
        Add("opacity", 0.9, 0);

        void Add(string keyPath, double from, double to)
        {
            var animation = ObjC.Send(ObjC.Class("CABasicAnimation"), ObjC.Sel("animationWithKeyPath:"), ObjC.Str(keyPath));
            ObjC.Send(animation, ObjC.Sel("setFromValue:"), ObjC.Number(from));
            ObjC.Send(animation, ObjC.Sel("setToValue:"), ObjC.Number(to));
            ObjC.SendDouble(animation, ObjC.Sel("setDuration:"), 0.6);
            ObjC.SendDouble(animation, ObjC.Sel("setBeginTime:"), begin);
            if (repeat)
            {
                // 每 1.6 秒闪一圈，直到下一步或任务结束
                ObjC.SendDouble(animation, ObjC.Sel("setDuration:"), 1.6);
                ObjC.SendFloat(animation, ObjC.Sel("setRepeatCount:"), float.MaxValue);
            }
            ObjC.Send(_ring, ObjC.Sel("addAnimation:forKey:"), animation, ObjC.Str(keyPath));
        }
    }

    private static void SetText(string text)
    {
        ObjC.Send(_label, ObjC.Sel("setStringValue:"), ObjC.Str(text));
        var fit = ObjC.SendReturnSize(_label, ObjC.Sel("fittingSize"));
        var width = Math.Min(280, Math.Ceiling(fit.Width));
        var height = Math.Ceiling(fit.Height);
        // 气泡在光标右下方：离窗口顶 TipY + 18（图层坐标 y 朝上，所以从下往上算）
        ObjC.SendRect(_bubble, ObjC.Sel("setFrame:"), new ObjC.NSRect(TipX + 20, Height - (TipY + 18) - (height + 7), width + 18, height + 7));
        ObjC.SendRect(_label, ObjC.Sel("setFrame:"), new ObjC.NSRect(9, 3, width, height));
    }

    private static void Create()
    {
        // 无边框（0）+ 不激活程序（1 << 7）；2 = NSBackingStoreBuffered
        _panel = ObjC.SendRect(ObjC.Send(ObjC.Class("NSPanel"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), new ObjC.NSRect(0, 0, Width, Height), 1 << 7, 2, false);
        ObjC.SendBool(_panel, ObjC.Sel("setReleasedWhenClosed:"), false);
        ObjC.SendBool(_panel, ObjC.Sel("setOpaque:"), false);
        ObjC.SendBool(_panel, ObjC.Sel("setHasShadow:"), false);
        ObjC.Send(_panel, ObjC.Sel("setBackgroundColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("clearColor")));
        // 鼠标点穿：员工照常能点光标下面的东西
        ObjC.SendBool(_panel, ObjC.Sel("setIgnoresMouseEvents:"), true);
        ObjC.SendBool(_panel, ObjC.Sel("setHidesOnDeactivate:"), false);
        // 比电脑操作提示条（25）再高一层；每个桌面空间都在、不进 Cmd-` 轮换、全屏程序旁边也能显示
        ObjC.SendNInt(_panel, ObjC.Sel("setLevel:"), 26);
        ObjC.SendNInt(_panel, ObjC.Sel("setCollectionBehavior:"), 1 | 16 | 64 | 256);

        var view = ObjC.Send(_panel, ObjC.Sel("contentView"));
        ObjC.SendBool(view, ObjC.Sel("setWantsLayer:"), true);
        var root = ObjC.Send(view, ObjC.Sel("layer"));

        // 波纹：以光标尖为圆心、28 点的圆，平时透明
        _ring = ObjC.New("CAShapeLayer");
        ObjC.SendRect(_ring, ObjC.Sel("setFrame:"), new ObjC.NSRect(TipX - 14, Height - TipY - 14, 28, 28));
        var circle = CGPathCreateWithEllipseInRect(new ObjC.NSRect(0, 0, 28, 28), IntPtr.Zero);
        ObjC.Send(_ring, ObjC.Sel("setPath:"), circle);
        CGPathRelease(circle);
        ObjC.Send(_ring, ObjC.Sel("setFillColor:"), IntPtr.Zero);
        ObjC.Send(_ring, ObjC.Sel("setStrokeColor:"), ObjC.CgColor(0x3B, 0x82, 0xFF));
        ObjC.SendDouble(_ring, ObjC.Sel("setLineWidth:"), 2);
        ObjC.SendFloat(_ring, ObjC.Sel("setOpacity:"), 0);
        ObjC.Send(root, ObjC.Sel("addSublayer:"), _ring);

        // 箭头：和 Windows 同一个形状（以光标尖为原点、y 朝下的坐标），白边、靛蓝底、淡阴影
        var arrow = ObjC.New("CAShapeLayer");
        ObjC.SendRect(arrow, ObjC.Sel("setFrame:"), new ObjC.NSRect(0, 0, Width, Height));
        var path = CGPathCreateMutable();
        (double X, double Y)[] points = [(0, 0), (0, 19), (5.5, 14), (9, 22), (12.5, 20.5), (9, 13), (17, 13)];
        for (var i = 0; i < points.Length; i++)
        {
            var px = TipX + points[i].X;
            var py = Height - (TipY + points[i].Y);
            if (i == 0)
            {
                CGPathMoveToPoint(path, IntPtr.Zero, px, py);
            }
            else
            {
                CGPathAddLineToPoint(path, IntPtr.Zero, px, py);
            }
        }
        CGPathCloseSubpath(path);
        ObjC.Send(arrow, ObjC.Sel("setPath:"), path);
        CGPathRelease(path);
        ObjC.Send(arrow, ObjC.Sel("setFillColor:"), ObjC.CgColor(Indigo.R, Indigo.G, Indigo.B));
        ObjC.Send(arrow, ObjC.Sel("setStrokeColor:"), ObjC.CgColor(0xFF, 0xFF, 0xFF));
        ObjC.SendDouble(arrow, ObjC.Sel("setLineWidth:"), 2);
        ObjC.Send(arrow, ObjC.Sel("setLineJoin:"), ObjC.Str("round"));
        ObjC.Send(arrow, ObjC.Sel("setShadowColor:"), ObjC.CgColor(0, 0, 0));
        ObjC.SendFloat(arrow, ObjC.Sel("setShadowOpacity:"), 0.4f);
        ObjC.SendDouble(arrow, ObjC.Sel("setShadowRadius:"), 2);
        ObjC.SendSize(arrow, ObjC.Sel("setShadowOffset:"), new ObjC.NSSize { Width = 1, Height = -1.5 });
        ObjC.Send(root, ObjC.Sel("addSublayer:"), arrow);
        _arrow = arrow; // 图层树持有它，这里只记着好换颜色
        ObjC.Send(arrow, ObjC.Sel("release"));

        // 说明气泡：靛蓝圆角底、白字、太长尾部省略
        _bubble = ObjC.New("NSView");
        ObjC.SendBool(_bubble, ObjC.Sel("setWantsLayer:"), true);
        var bubbleLayer = ObjC.Send(_bubble, ObjC.Sel("layer"));
        ObjC.Send(bubbleLayer, ObjC.Sel("setBackgroundColor:"), ObjC.CgColor(Indigo.R, Indigo.G, Indigo.B));
        ObjC.SendDouble(bubbleLayer, ObjC.Sel("setCornerRadius:"), 10);
        _label = MacUi.Label("", 12, bold: true);
        ObjC.Send(_label, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("whiteColor")));
        ObjC.SendNInt(_label, ObjC.Sel("setMaximumNumberOfLines:"), 1);
        ObjC.Send(_bubble, ObjC.Sel("addSubview:"), _label);
        ObjC.Send(view, ObjC.Sel("addSubview:"), _bubble);
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string QuartzCore = "/System/Library/Frameworks/QuartzCore.framework/QuartzCore";
    [DllImport(CoreGraphics)] private static extern IntPtr CGPathCreateWithEllipseInRect(ObjC.NSRect rect, IntPtr transform);
    [DllImport(CoreGraphics)] private static extern IntPtr CGPathCreateMutable();
    [DllImport(CoreGraphics)] private static extern void CGPathMoveToPoint(IntPtr path, IntPtr transform, double x, double y);
    [DllImport(CoreGraphics)] private static extern void CGPathAddLineToPoint(IntPtr path, IntPtr transform, double x, double y);
    [DllImport(CoreGraphics)] private static extern void CGPathCloseSubpath(IntPtr path);
    [DllImport(CoreGraphics)] private static extern void CGPathRelease(IntPtr path);
    [DllImport(QuartzCore)] private static extern double CACurrentMediaTime();
}
