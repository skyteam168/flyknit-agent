using System;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 藏起 / 叫回 Photino 的窗口（Photino 在 Mac 上不给窗口句柄，这里自己从 NSApp 的窗口列表里找）。
/// 藏起：把窗口收掉（orderOut），再把 App 隐藏（[NSApp hide:]），这样点程序坞图标时 App 会重新激活，
/// 由激活通知把窗口叫回来；不隐藏的话 App 还在前台，点程序坞图标什么也不会发生。
/// 全部在主线程上调。
/// </summary>
public sealed unsafe class MacWindowKeeper
{
    private IntPtr _window;
    private static Func<bool>? _shouldClose;
    private static IntPtr _originalShouldClose;

    /// <summary>窗口刚建好时调：记下这个 NSWindow。找不到返回 false（之后藏起 / 叫回都不做）。</summary>
    public bool Attach(string title)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var windows = ObjC.Send(ObjC.App, ObjC.Sel("windows"));
            var count = (nuint)ObjC.SendReturnNInt(windows, ObjC.Sel("count"));
            // 从后往前找：最新建的窗口在最后。跳过状态栏、菜单这些系统窗口
            for (var i = count; i > 0; i--)
            {
                var window = ObjC.SendIndex(windows, ObjC.Sel("objectAtIndex:"), i - 1);
                var cls = ObjC.ClassName(window);
                if (cls.Contains("StatusBar", StringComparison.Ordinal) || cls.Contains("Menu", StringComparison.Ordinal))
                {
                    continue;
                }
                if (ObjC.ToManaged(ObjC.Send(window, ObjC.Sel("title"))) == title)
                {
                    _window = ObjC.Send(window, ObjC.Sel("retain"));
                    return true;
                }
            }
            Log.Warn($"没找到主窗口（共 {count} 个窗口），关窗留后台用不了");
            return false;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public bool Attached => _window != IntPtr.Zero;

    /// <summary>主窗口的 NSWindow（没找到时是 0）</summary>
    internal IntPtr Window => _window;

    /// <summary>
    /// 接管「点红色关闭按钮」：Photino 在 Mac 上不理会关窗回调里的「不要关」（CI 自检里窗口直接关了、程序退出），
    /// 所以直接换掉窗口 delegate 的 windowShouldClose:。shouldClose 返回 false = 不关（藏起来）；
    /// 返回 true 时照旧交给 Photino 原来的处理（真的退出）。
    /// </summary>
    public bool HookClose(Func<bool> shouldClose)
    {
        if (!Attached)
        {
            return false;
        }
        var del = ObjC.Send(_window, ObjC.Sel("delegate"));
        if (del == IntPtr.Zero)
        {
            Log.Warn("主窗口没有 delegate，关窗留后台用不了");
            return false;
        }
        _shouldClose = shouldClose;
        _originalShouldClose = ObjC.class_replaceMethod(ObjC.object_getClass(del), ObjC.Sel("windowShouldClose:"),
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&WindowShouldClose, "c@:@");
        Log.Info($"已接管关窗（{ObjC.ClassName(del)}，原来{(_originalShouldClose == IntPtr.Zero ? "没有" : "有")} windowShouldClose:）");
        return true;
    }

    [UnmanagedCallersOnly]
    private static byte WindowShouldClose(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            if (_shouldClose is { } ask && !ask())
            {
                Log.Info("关窗：不关（藏到后台或交给退出流程）");
                return 0;
            }
            Log.Info("关窗：真的关");
        }
        catch (Exception ex)
        {
            Log.Warn("关窗回调出错", ex);
        }
        return _originalShouldClose != IntPtr.Zero
            ? ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)_originalShouldClose)(self, cmd, sender)
            : (byte)1;
    }

    public bool IsVisible => Attached && ObjC.SendReturnBool(_window, ObjC.Sel("isVisible"));

    /// <summary>窗口开着并且 App 在前台（这时按快捷键是「收起」，否则是「拿出来」）。</summary>
    public bool IsFrontmost => IsVisible && ObjC.SendReturnBool(ObjC.App, ObjC.Sel("isActive"));

    public void Hide()
    {
        if (!Attached)
        {
            return;
        }
        ObjC.Send(_window, ObjC.Sel("orderOut:"), IntPtr.Zero);
        ObjC.Send(ObjC.App, ObjC.Sel("hide:"), IntPtr.Zero);
    }

    /// <summary>自检用：和点红色关闭按钮一样（会走 Photino 的关窗回调）。</summary>
    internal void PerformClose()
    {
        if (Attached)
        {
            ObjC.Send(_window, ObjC.Sel("performClose:"), IntPtr.Zero);
        }
    }

    public void Show()
    {
        if (!Attached)
        {
            return;
        }
        if (ObjC.SendReturnBool(_window, ObjC.Sel("isMiniaturized")))
        {
            ObjC.Send(_window, ObjC.Sel("deminiaturize:"), IntPtr.Zero);
        }
        ObjC.Send(ObjC.App, ObjC.Sel("unhide:"), IntPtr.Zero);
        ObjC.SendBool(ObjC.App, ObjC.Sel("activateIgnoringOtherApps:"), true);
        ObjC.Send(_window, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
    }

    /// <summary>
    /// App 回到前台了，但没有哪个窗口拿着键盘焦点（盖在上面的程序退出 / 隐藏后系统把前台交回来时常这样）：
    /// 把主窗口设成焦点窗口，红绿灯变回彩色、能直接打字，不用再点一下。别的窗口（翻译小窗、浏览器）拿着焦点就不抢。
    /// </summary>
    public void RestoreKey()
    {
        if (!IsVisible || ObjC.SendReturnBool(_window, ObjC.Sel("isMiniaturized")))
        {
            return;
        }
        if (ObjC.Send(ObjC.App, ObjC.Sel("keyWindow")) != IntPtr.Zero)
        {
            return;
        }
        ObjC.Send(_window, ObjC.Sel("makeKeyWindow"));
    }
}
