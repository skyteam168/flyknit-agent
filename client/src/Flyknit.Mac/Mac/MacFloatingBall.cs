using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版桌面悬浮球，和 Windows 的 FloatingBall 一样：单击打开 / 收起主窗口，拖动后吸附到屏幕左右边缘并记住位置，
/// 右键（或按住 Control 点）出菜单，把文件拖上来就加进对话；任务在跑时外圈青色转动、有计划时画完成比例、
/// 等你确认时右上角琥珀色小点、全部暂停时停转并显示暂停标记。
/// 用原生 NSPanel：不抢焦点（点它不会把员工正在用的程序切走）、浮在别的窗口上、每个桌面空间和全屏程序旁边都在。
/// 全部在主线程上调。
/// </summary>
public sealed unsafe class MacFloatingBall
{
    private const double Size = 64;

    /// <summary>右键菜单里的一项；null 表示分隔线。</summary>
    public sealed record MenuEntry(string Text, Action OnClick);

    private static MacFloatingBall? _current;
    private static IntPtr _viewClass;
    private static IntPtr _targetClass;

    private readonly AppSettings _settings;
    private readonly IntPtr _panel;
    private readonly IntPtr _view;
    private readonly IntPtr _target;
    private readonly IntPtr _halo;
    private readonly IntPtr _arc;
    private readonly IntPtr _badge;
    private readonly IntPtr _pause;
    private readonly IntPtr _disc;
    private readonly List<Action> _menuActions = new();
    private ObjC.NSPoint _pressAt;
    private ObjC.NSPoint _originAt;
    private bool _dragging;
    private bool _spinning;

    /// <summary>单击。</summary>
    public event Action? Clicked;

    /// <summary>文件被拖到悬浮球上（已经是本机文件路径）。</summary>
    public event Action<string[]>? FilesDropped;

    /// <summary>鼠标移到悬浮球上 / 移开（有任务在跑时用来弹出任务面板）。</summary>
    public event Action<bool>? HoverChanged;

    /// <summary>每次右键时重新给菜单内容（界面语言随时会变）。</summary>
    public Func<IReadOnlyList<MenuEntry?>>? MenuItems { get; set; }

    private MacFloatingBall(AppSettings settings, IntPtr panel, IntPtr view, IntPtr target,
        IntPtr halo, IntPtr arc, IntPtr badge, IntPtr pause, IntPtr disc)
    {
        _settings = settings;
        _panel = panel;
        _view = view;
        _target = target;
        _halo = halo;
        _arc = arc;
        _badge = badge;
        _pause = pause;
        _disc = disc;
    }

    /// <summary>建悬浮球（先不显示）。Mac 以外的系统、或者 AppKit 调用出错时返回 null（不影响主窗口）。</summary>
    public static MacFloatingBall? TryCreate(AppSettings settings, string iconPath)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            // 无边框（0）+ 不激活程序的面板（1 << 7）；2 = NSBackingStoreBuffered
            var panel = ObjC.SendRect(ObjC.Send(ObjC.Class("NSPanel"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), new ObjC.NSRect(0, 0, Size, Size), 1 << 7, 2, false);
            // 标题和主窗口不同：MacWindowKeeper 按标题「FlyknitBuddy」找主窗口
            ObjC.Send(panel, ObjC.Sel("setTitle:"), ObjC.Str("FlyknitBuddy Ball"));
            ObjC.SendNInt(panel, ObjC.Sel("setLevel:"), 3); // NSFloatingWindowLevel
            ObjC.SendBool(panel, ObjC.Sel("setFloatingPanel:"), true);
            ObjC.SendBool(panel, ObjC.Sel("setHidesOnDeactivate:"), false); // 员工切到别的程序时也要在
            ObjC.SendBool(panel, ObjC.Sel("setBecomesKeyOnlyIfNeeded:"), true);
            ObjC.SendBool(panel, ObjC.Sel("setReleasedWhenClosed:"), false);
            ObjC.SendBool(panel, ObjC.Sel("setOpaque:"), false);
            ObjC.SendBool(panel, ObjC.Sel("setHasShadow:"), false); // 阴影画在圆上，窗口本身是透明方块
            ObjC.Send(panel, ObjC.Sel("setBackgroundColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("clearColor")));
            // 每个桌面空间都在（1）、切空间时不跟着滑（16）、不进 Cmd-` 窗口轮换（64）、全屏程序旁边也能显示（256）
            ObjC.SendNInt(panel, ObjC.Sel("setCollectionBehavior:"), 1 | 16 | 64 | 256);

            var view = ObjC.SendRect(ObjC.Send(ViewClass(), ObjC.Sel("alloc")), ObjC.Sel("initWithFrame:"), new ObjC.NSRect(0, 0, Size, Size));
            ObjC.SendBool(view, ObjC.Sel("setWantsLayer:"), true);
            ObjC.Send(panel, ObjC.Sel("setContentView:"), view);
            ObjC.Send(view, ObjC.Sel("release"));
            var root = ObjC.Send(view, ObjC.Sel("layer"));

            // 状态光环：运行中青色虚线转圈，等待确认琥珀色（和 Windows 一样：直径 60、线宽 3、虚线 6 4）
            var halo = Shape(root, Circle(2, 2, 60), 0x0E, 0x9A, 0x8E);
            var dashes = ObjC.New("NSMutableArray");
            ObjC.Send(dashes, ObjC.Sel("addObject:"), ObjC.Number(18));
            ObjC.Send(dashes, ObjC.Sel("addObject:"), ObjC.Number(12));
            ObjC.Send(halo, ObjC.Sel("setLineDashPattern:"), dashes);
            ObjC.Send(dashes, ObjC.Sel("release"));
            ObjC.SendFloat(halo, ObjC.Sel("setOpacity:"), 0);

            // 进度弧：从 12 点顺时针，按完成比例画（strokeEnd）
            var arc = Shape(root, TopClockwiseCircle(32, 32, 29), 0x0E, 0x9A, 0x8E);
            ObjC.Send(arc, ObjC.Sel("setLineCap:"), ObjC.Str("round"));
            ObjC.SendBool(arc, ObjC.Sel("setHidden:"), true);

            // 圆形头像，带一点下方阴影
            var disc = Layer(root, new ObjC.NSRect(7, 7, 50, 50), 0x1E, 0x66, 0xFD);
            ObjC.SendDouble(disc, ObjC.Sel("setCornerRadius:"), 25);
            ObjC.Send(disc, ObjC.Sel("setShadowColor:"), ObjC.CgColor(0x1A, 0x24, 0x33));
            ObjC.SendFloat(disc, ObjC.Sel("setShadowOpacity:"), 0.28f);
            ObjC.SendDouble(disc, ObjC.Sel("setShadowRadius:"), 5);
            ObjC.SendSize(disc, ObjC.Sel("setShadowOffset:"), new ObjC.NSSize { Width = 0, Height = -3 });
            if (File.Exists(iconPath))
            {
                var image = ObjC.Send(ObjC.Send(ObjC.Class("NSImage"), ObjC.Sel("alloc")), ObjC.Sel("initWithContentsOfFile:"), ObjC.Str(iconPath));
                var face = Layer(disc, new ObjC.NSRect(0, 0, 50, 50));
                ObjC.Send(face, ObjC.Sel("setContents:"), image);
                ObjC.Send(face, ObjC.Sel("setContentsGravity:"), ObjC.Str("resizeAspectFill"));
                ObjC.SendDouble(face, ObjC.Sel("setCornerRadius:"), 25);
                ObjC.SendBool(face, ObjC.Sel("setMasksToBounds:"), true);
                ObjC.Send(image, ObjC.Sel("release"));
            }

            // 等你确认：右上角琥珀色小点
            var badge = Layer(root, new ObjC.NSRect(Size - 6 - 14, Size - 6 - 14, 14, 14), 0xF0, 0xA4, 0x3A);
            Round(badge, 7);
            ObjC.SendBool(badge, ObjC.Sel("setHidden:"), true);

            // 全部暂停：右下角灰色圆点里两道白竖线
            var pause = Layer(root, new ObjC.NSRect(Size - 4 - 18, 4, 18, 18), 0x6B, 0x74, 0x80);
            Round(pause, 9);
            Layer(pause, new ObjC.NSRect(5.5, 5.5, 2.5, 7), 0xFF, 0xFF, 0xFF);
            Layer(pause, new ObjC.NSRect(10, 5.5, 2.5, 7), 0xFF, 0xFF, 0xFF);
            ObjC.SendBool(pause, ObjC.Sel("setHidden:"), true);

            // 文件拖上来
            var types = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), ObjC.Str("public.file-url"));
            ObjC.Send(view, ObjC.Sel("registerForDraggedTypes:"), types);
            // 鼠标移进 / 移出（程序不在前台时也算）
            MacUi.Track(view, view);

            var target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
            var ball = new MacFloatingBall(settings, panel, view, target, halo, arc, badge, pause, disc);
            _current = ball;
            ball.RestorePosition();
            ball.SetState(0, 0, Array.Empty<RunSnapshot>());
            return ball;
        }
        catch (Exception ex)
        {
            Log.Warn("悬浮球创建失败", ex);
            return null;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public bool IsVisible => ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>显示，但不把程序切到前台。</summary>
    public void Show() => ObjC.Send(_panel, ObjC.Sel("orderFrontRegardless"));

    public void Hide() => ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);

    /// <summary>屏幕坐标（左下角为原点）。自检用。</summary>
    internal ObjC.NSRect Frame => ObjC.SendReturnRect(_panel, ObjC.Sel("frame"));

    /// <summary>自检用：模拟鼠标移进 / 移出。</summary>
    internal void Hover(bool over) => OnHover(over);

    private void OnHover(bool over)
    {
        ScaleTo(over ? 1.08 : 1.0);
        HoverChanged?.Invoke(over);
    }

    /// <summary>头像放大 / 还原（鼠标停上去 1.08、拖文件上来 1.15，和 Windows 一样 0.12 秒）。只放大头像，光环在转圈，不碰它。</summary>
    private void ScaleTo(double scale)
    {
        ObjC.Send(ObjC.Class("CATransaction"), ObjC.Sel("begin"));
        ObjC.SendDouble(ObjC.Class("CATransaction"), ObjC.Sel("setAnimationDuration:"), 0.12);
        ObjC.Send(_disc, ObjC.Sel("setValue:forKeyPath:"), ObjC.Number(scale), ObjC.Str("transform.scale"));
        ObjC.Send(ObjC.Class("CATransaction"), ObjC.Sel("commit"));
        Scale = scale;
    }

    /// <summary>头像现在的放大倍数。自检用。</summary>
    internal double Scale { get; private set; } = 1.0;

    /// <summary>自检用：模拟单击。</summary>
    internal void Click() => Clicked?.Invoke();

    /// <summary>自检用：右键菜单现在有几项（不含分隔线）。</summary>
    internal int MenuCount => MenuItems?.Invoke().Count(e => e is not null) ?? 0;

    /// <summary>自检用：模拟把文件拖上来。</summary>
    internal void Drop(string[] files) => FilesDropped?.Invoke(files);

    /// <summary>
    /// 任务状态：active 个任务在跑、pending 个操作等确认。只有一个任务且有计划时画完成比例的弧；
    /// 全部暂停时停转、显示暂停标记。鼠标停上去的提示文字是「标题 · 2/5 · 正在做的事」。
    /// </summary>
    /// <param name="listening">语音对话正在听员工说：蓝色光圈（等确认优先）。</param>
    public void SetState(int active, int pending, IReadOnlyList<RunSnapshot> runs, bool listening = false)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var waiting = pending > 0;
            var busy = active > 0;
            var hearing = listening && !waiting;
            var allPaused = runs.Count > 0 && runs.All(r => r.Paused);
            ObjC.SendBool(_badge, ObjC.Sel("setHidden:"), !waiting);
            ObjC.SendBool(_pause, ObjC.Sel("setHidden:"), !allPaused || hearing);

            var (r, g, b) = waiting ? (0xF0, 0xA4, 0x3A) : hearing ? (0x3B, 0x82, 0xF6) : allPaused ? (0x9A, 0xA1, 0xAC) : (0x0E, 0x9A, 0x8E);
            ObjC.Send(_halo, ObjC.Sel("setStrokeColor:"), ObjC.CgColor((byte)r, (byte)g, (byte)b));
            ObjC.SendFloat(_halo, ObjC.Sel("setOpacity:"), busy || waiting || hearing ? 1 : 0);
            Spin(busy && !allPaused && !hearing);

            var single = runs.Count == 1 ? runs[0] : null;
            var showArc = single is { Total: > 0, Done: > 0 };
            ObjC.SendBool(_arc, ObjC.Sel("setHidden:"), !showArc);
            if (showArc)
            {
                ObjC.SendDouble(_arc, ObjC.Sel("setStrokeEnd:"), Math.Clamp((double)single!.Done / single.Total, 0, 1));
            }
            ObjC.Send(_view, ObjC.Sel("setToolTip:"), ObjC.Str(hearing ? NativeStrings.T("ball.listening") : Tip(runs, waiting)));
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>提示文字，和 Windows 悬浮球同一套说法。</summary>
    internal static string Tip(IReadOnlyList<RunSnapshot> runs, bool waiting)
    {
        if (waiting)
        {
            return NativeStrings.T("ball.waiting");
        }
        return runs.Count switch
        {
            0 => NativeStrings.T("ball.tip"),
            1 => string.Join(" · ", new[]
                {
                    runs[0].Paused ? NativeStrings.T("ball.panel.paused") : "",
                    runs[0].Title,
                    runs[0].Total > 0 ? $"{runs[0].Done}/{runs[0].Total}" : "",
                    runs[0].Step,
                }.Where(x => x.Length > 0)),
            _ => NativeStrings.T("ball.progress.many").Replace("{n}", runs.Count.ToString()),
        };
    }

    private void Spin(bool on)
    {
        if (on == _spinning)
        {
            return;
        }
        _spinning = on;
        if (!on)
        {
            ObjC.Send(_halo, ObjC.Sel("removeAnimationForKey:"), ObjC.Str("spin"));
            return;
        }
        // 2.4 秒顺时针转一圈；Core Animation 在系统合成里转，不占我们的 CPU
        var spin = ObjC.Send(ObjC.Class("CABasicAnimation"), ObjC.Sel("animationWithKeyPath:"), ObjC.Str("transform.rotation.z"));
        ObjC.Send(spin, ObjC.Sel("setFromValue:"), ObjC.Number(0));
        ObjC.Send(spin, ObjC.Sel("setToValue:"), ObjC.Number(-2 * Math.PI));
        ObjC.SendDouble(spin, ObjC.Sel("setDuration:"), 2.4);
        ObjC.SendFloat(spin, ObjC.Sel("setRepeatCount:"), float.PositiveInfinity);
        ObjC.Send(_halo, ObjC.Sel("addAnimation:forKey:"), spin, ObjC.Str("spin"));
    }

    // —— 位置 ——

    /// <summary>主屏幕顶边（全局坐标）。设置里存的 BallTop 是「离主屏幕顶边多远」，和 Windows 一样从上往下量。</summary>
    private static double PrimaryTop()
    {
        var screens = ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("screens"));
        var first = ObjC.SendIndex(screens, ObjC.Sel("objectAtIndex:"), 0);
        var frame = ObjC.SendReturnRect(first, ObjC.Sel("frame"));
        return frame.Y + frame.Height;
    }

    private static IEnumerable<IntPtr> Screens()
    {
        var screens = ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("screens"));
        var count = ObjC.SendReturnNInt(screens, ObjC.Sel("count"));
        for (nint i = 0; i < count; i++)
        {
            yield return ObjC.SendIndex(screens, ObjC.Sel("objectAtIndex:"), (nuint)i);
        }
    }

    /// <summary>点 (x, y) 所在屏幕的可用区域（去掉菜单栏和程序坞）；不在任何屏幕上时用主屏幕。</summary>
    internal static ObjC.NSRect VisibleAreaAt(double x, double y)
    {
        foreach (var screen in Screens())
        {
            if (ObjC.SendReturnRect(screen, ObjC.Sel("frame")).Contains(x, y))
            {
                return ObjC.SendReturnRect(screen, ObjC.Sel("visibleFrame"));
            }
        }
        return ObjC.SendReturnRect(ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("mainScreen")), ObjC.Sel("visibleFrame"));
    }

    private void RestorePosition()
    {
        var home = ObjC.SendReturnRect(ObjC.Send(ObjC.Class("NSScreen"), ObjC.Sel("mainScreen")), ObjC.Sel("visibleFrame"));
        // 默认在右下角（和 Windows 一样）
        var x = home.X + home.Width - Size - 16;
        var y = home.Y + 24;
        if (_settings.BallLeft is { } left && _settings.BallTop is { } top)
        {
            var savedY = PrimaryTop() - top - Size;
            // 显示器拔掉、换了排列后存的位置可能在屏幕外：那就回到默认位置
            if (Screens().Any(s => ObjC.SendReturnRect(s, ObjC.Sel("visibleFrame")).Contains(left + Size / 2, savedY + Size / 2)))
            {
                x = left;
                y = savedY;
            }
        }
        ObjC.SendPoint(_panel, ObjC.Sel("setFrameOrigin:"), new ObjC.NSPoint { X = x, Y = y });
    }

    /// <summary>松手后吸到最近的左右边缘，并记住位置。</summary>
    private void SnapToEdge()
    {
        var frame = Frame;
        var cx = frame.X + Size / 2;
        var area = VisibleAreaAt(cx, frame.Y + Size / 2);
        var x = cx < area.X + area.Width / 2 ? area.X + 8 : area.X + area.Width - Size - 8;
        var y = Math.Clamp(frame.Y, area.Y + 8, Math.Max(area.Y + 8, area.Y + area.Height - Size - 8));
        ObjC.SendRect(_panel, ObjC.Sel("setFrame:display:animate:"), new ObjC.NSRect(x, y, Size, Size), true, true);
        _settings.BallLeft = x;
        _settings.BallTop = PrimaryTop() - (y + Size);
        _settings.Save();
    }

    // —— 鼠标 ——

    private void OnMouseDown(IntPtr evt)
    {
        // 按住 Control 点 = 右键（Mac 的习惯）
        if ((ObjC.SendReturnNInt(evt, ObjC.Sel("modifierFlags")) & (1 << 18)) != 0)
        {
            ShowMenu(evt);
            return;
        }
        _pressAt = ObjC.SendReturnPoint(ObjC.Class("NSEvent"), ObjC.Sel("mouseLocation"));
        var frame = Frame;
        _originAt = new ObjC.NSPoint { X = frame.X, Y = frame.Y };
        _dragging = false;
    }

    private void OnMouseDragged()
    {
        var now = ObjC.SendReturnPoint(ObjC.Class("NSEvent"), ObjC.Sel("mouseLocation"));
        double dx = now.X - _pressAt.X, dy = now.Y - _pressAt.Y;
        if (!_dragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
        {
            _dragging = true;
        }
        if (_dragging)
        {
            ObjC.SendPoint(_panel, ObjC.Sel("setFrameOrigin:"), new ObjC.NSPoint { X = _originAt.X + dx, Y = _originAt.Y + dy });
        }
    }

    private void OnMouseUp(IntPtr evt)
    {
        if ((ObjC.SendReturnNInt(evt, ObjC.Sel("modifierFlags")) & (1 << 18)) != 0)
        {
            return; // Control 点出的菜单，已经处理过
        }
        if (_dragging)
        {
            _dragging = false;
            SnapToEdge();
        }
        else
        {
            Clicked?.Invoke();
        }
    }

    private void ShowMenu(IntPtr evt)
    {
        if (MenuItems?.Invoke() is not { Count: > 0 } entries)
        {
            return;
        }
        var menu = ObjC.New("NSMenu");
        ObjC.SendBool(menu, ObjC.Sel("setAutoenablesItems:"), false);
        _menuActions.Clear();
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                ObjC.Send(menu, ObjC.Sel("addItem:"), ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("separatorItem")));
                continue;
            }
            var item = ObjC.Send(ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("alloc")),
                ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.Str(entry.Text), ObjC.Sel("flyknitBallMenu:"), ObjC.Str(""));
            ObjC.Send(item, ObjC.Sel("setTarget:"), _target);
            ObjC.SendNInt(item, ObjC.Sel("setTag:"), _menuActions.Count);
            _menuActions.Add(entry.OnClick);
            ObjC.Send(menu, ObjC.Sel("addItem:"), item);
            ObjC.Send(item, ObjC.Sel("release"));
        }
        // 弹在鼠标处，选完才返回
        ObjC.Send(ObjC.Class("NSMenu"), ObjC.Sel("popUpContextMenu:withEvent:forView:"), menu, evt, _view);
        ObjC.Send(menu, ObjC.Sel("release"));
    }

    private void RunMenu(nint tag)
    {
        if (tag < 0 || tag >= _menuActions.Count)
        {
            return;
        }
        // AppKit 在菜单收起后才发菜单项动作，这里直接做
        _menuActions[(int)tag]();
    }

    // —— 拖文件 ——

    // —— 图层小工具 ——

    private static IntPtr Layer(IntPtr parent, ObjC.NSRect frame, byte r = 0, byte g = 0, byte b = 0, bool fill = true)
    {
        var layer = ObjC.New("CALayer");
        ObjC.SendRect(layer, ObjC.Sel("setFrame:"), frame);
        if (fill && (r | g | b) != 0)
        {
            ObjC.Send(layer, ObjC.Sel("setBackgroundColor:"), ObjC.CgColor(r, g, b));
        }
        ObjC.Send(parent, ObjC.Sel("addSublayer:"), layer);
        ObjC.Send(layer, ObjC.Sel("release"));
        return layer;
    }

    private static void Round(IntPtr layer, double radius)
    {
        ObjC.SendDouble(layer, ObjC.Sel("setCornerRadius:"), radius);
        ObjC.SendDouble(layer, ObjC.Sel("setBorderWidth:"), 2);
        ObjC.Send(layer, ObjC.Sel("setBorderColor:"), ObjC.CgColor(0xFF, 0xFF, 0xFF));
    }

    private static IntPtr Shape(IntPtr parent, IntPtr path, byte r, byte g, byte b)
    {
        var shape = ObjC.New("CAShapeLayer");
        ObjC.SendRect(shape, ObjC.Sel("setFrame:"), new ObjC.NSRect(0, 0, Size, Size));
        ObjC.Send(shape, ObjC.Sel("setPath:"), path);
        CGPathRelease(path);
        ObjC.Send(shape, ObjC.Sel("setFillColor:"), IntPtr.Zero);
        ObjC.Send(shape, ObjC.Sel("setStrokeColor:"), ObjC.CgColor(r, g, b));
        ObjC.SendDouble(shape, ObjC.Sel("setLineWidth:"), 3);
        ObjC.Send(parent, ObjC.Sel("addSublayer:"), shape);
        ObjC.Send(shape, ObjC.Sel("release"));
        return shape;
    }

    private static IntPtr Circle(double x, double y, double diameter) =>
        CGPathCreateWithEllipseInRect(new ObjC.NSRect(x, y, diameter, diameter), IntPtr.Zero);

    /// <summary>从 12 点方向顺时针一整圈（图层坐标 y 朝上，所以「顺时针」传 true）。</summary>
    private static IntPtr TopClockwiseCircle(double cx, double cy, double r)
    {
        var path = CGPathCreateMutable();
        CGPathAddArc(path, IntPtr.Zero, cx, cy, r, Math.PI / 2, Math.PI / 2 - 2 * Math.PI, true);
        return path;
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    [DllImport(CoreGraphics)] private static extern IntPtr CGPathCreateWithEllipseInRect(ObjC.NSRect rect, IntPtr transform);
    [DllImport(CoreGraphics)] private static extern IntPtr CGPathCreateMutable();
    [DllImport(CoreGraphics)] private static extern void CGPathAddArc(IntPtr path, IntPtr transform, double x, double y, double radius,
        double startAngle, double endAngle, [MarshalAs(UnmanagedType.I1)] bool clockwise);
    [DllImport(CoreGraphics)] private static extern void CGPathRelease(IntPtr path);

    // —— 运行时注册的 ObjC 类：视图收鼠标和拖放，菜单项点回来 ——

    private const string ClassName = "FlyknitBallTarget";

    private static IntPtr ViewClass()
    {
        if (_viewClass != IntPtr.Zero)
        {
            return _viewClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSView"), "FlyknitBallView", IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("mouseDown:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MouseDown, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseDragged:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MouseDragged, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseUp:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MouseUp, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseEntered:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MouseEntered, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("mouseExited:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MouseExited, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("rightMouseDown:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&RightMouseDown, "v@:@");
        // 程序不在前台时第一下点击也要算数（不然要点两下）
        ObjC.class_addMethod(cls, ObjC.Sel("acceptsFirstMouse:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&AcceptsFirstMouse, "c@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("draggingEntered:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, nuint>)&DraggingEntered, "Q@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("draggingExited:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&DraggingExited, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("performDragOperation:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&PerformDrag, "c@:@");
        ObjC.objc_registerClassPair(cls);
        _viewClass = cls;
        return cls;
    }

    private static IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), ClassName, IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitBallMenu:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnMenu, "v@:@");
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
            Log.Warn("悬浮球回调出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void MouseDown(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.OnMouseDown(evt));

    [UnmanagedCallersOnly]
    private static void MouseDragged(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.OnMouseDragged());

    [UnmanagedCallersOnly]
    private static void MouseUp(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.OnMouseUp(evt));

    [UnmanagedCallersOnly]
    private static void MouseEntered(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.OnHover(true));

    [UnmanagedCallersOnly]
    private static void MouseExited(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.OnHover(false));

    [UnmanagedCallersOnly]
    private static void RightMouseDown(IntPtr self, IntPtr cmd, IntPtr evt) => Guard(() => _current?.ShowMenu(evt));

    [UnmanagedCallersOnly]
    private static byte AcceptsFirstMouse(IntPtr self, IntPtr cmd, IntPtr evt) => 1;

    [UnmanagedCallersOnly]
    private static nuint DraggingEntered(IntPtr self, IntPtr cmd, IntPtr info)
    {
        Guard(() => _current?.ScaleTo(1.15));
        return 1; // NSDragOperationCopy
    }

    [UnmanagedCallersOnly]
    private static void DraggingExited(IntPtr self, IntPtr cmd, IntPtr info) => Guard(() => _current?.ScaleTo(1.0));

    [UnmanagedCallersOnly]
    private static byte PerformDrag(IntPtr self, IntPtr cmd, IntPtr info)
    {
        var ok = false;
        Guard(() =>
        {
            _current?.ScaleTo(1.0);
            var files = MacDrops.Paths(info);
            if (files.Length > 0)
            {
                _current?.FilesDropped?.Invoke(files);
                ok = true;
            }
        });
        return ok ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly]
    private static void OnMenu(IntPtr self, IntPtr cmd, IntPtr sender) =>
        Guard(() => _current?.RunMenu(ObjC.SendReturnNInt(sender, ObjC.Sel("tag"))));
}
