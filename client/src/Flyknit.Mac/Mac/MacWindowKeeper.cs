using System;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 藏起 / 叫回 Photino 的窗口（Photino 在 Mac 上不给窗口句柄，这里自己从 NSApp 的窗口列表里找）。
/// 藏起：把窗口收掉（orderOut），再把 App 隐藏（[NSApp hide:]），这样点程序坞图标时 App 会重新激活，
/// 由激活通知把窗口叫回来；不隐藏的话 App 还在前台，点程序坞图标什么也不会发生。
/// 全部在主线程上调。
/// </summary>
public sealed class MacWindowKeeper
{
    private IntPtr _window;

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

    public bool IsVisible => Attached && ObjC.SendReturnBool(_window, ObjC.Sel("isVisible"));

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
}
