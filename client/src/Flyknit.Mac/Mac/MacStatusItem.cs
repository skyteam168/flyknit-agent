using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 菜单栏图标（NSStatusItem）+ 点开的菜单，相当于 Windows 的托盘图标。
/// 菜单项的点击、App 被重新激活（点程序坞图标、Cmd-Tab 切回来）都经一个运行时注册的小 ObjC 类回到这里。
/// 全部在主线程上调。
/// </summary>
public sealed unsafe class MacStatusItem
{
    /// <summary>Checked 不为 null 时菜单项前面带勾（开关类）。</summary>
    public sealed record Item(string Title, Action OnClick, bool? Checked = null);

    private static MacStatusItem? _current;
    private static IntPtr _targetClass;

    private readonly IntPtr _statusItem;
    private readonly IntPtr _target;
    private readonly List<Action> _actions = new();
    private Action? _activated;

    private MacStatusItem(IntPtr statusItem, IntPtr target)
    {
        _statusItem = statusItem;
        _target = target;
    }

    /// <summary>建图标。Mac 以外的系统、或者 AppKit 调用出错时返回 null（不影响主窗口）。</summary>
    public static MacStatusItem? TryCreate(string iconPath)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var bar = ObjC.Send(ObjC.Class("NSStatusBar"), ObjC.Sel("systemStatusBar"));
            // -1 = NSVariableStatusItemLength；状态栏只弱引用它，要 retain 住
            var item = ObjC.SendDouble(bar, ObjC.Sel("statusItemWithLength:"), -1);
            ObjC.Send(item, ObjC.Sel("retain"));
            var button = ObjC.Send(item, ObjC.Sel("button"));
            var image = File.Exists(iconPath)
                ? ObjC.Send(ObjC.Send(ObjC.Class("NSImage"), ObjC.Sel("alloc")), ObjC.Sel("initWithContentsOfFile:"), ObjC.Str(iconPath))
                : IntPtr.Zero;
            if (image != IntPtr.Zero)
            {
                ObjC.SendSize(image, ObjC.Sel("setSize:"), new ObjC.NSSize { Width = 18, Height = 18 });
                ObjC.Send(button, ObjC.Sel("setImage:"), image);
                // 图片在左、计数（等你确认的个数）在右
                ObjC.SendNInt(button, ObjC.Sel("setImagePosition:"), 2); // NSImageLeft
            }
            else
            {
                ObjC.Send(button, ObjC.Sel("setTitle:"), ObjC.Str("FK"));
            }
            ObjC.Send(button, ObjC.Sel("setToolTip:"), ObjC.Str("FlyknitBuddy"));
            var target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
            _current = new MacStatusItem(item, target);
            return _current;
        }
        catch (Exception ex)
        {
            Log.Warn("菜单栏图标创建失败", ex);
            return null;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>换菜单（改了界面语言时重建）。null 表示分隔线。</summary>
    public void SetMenu(IReadOnlyList<Item?> items)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            _actions.Clear();
            var menu = ObjC.Send(ObjC.Send(ObjC.Class("NSMenu"), ObjC.Sel("alloc")), ObjC.Sel("init"));
            ObjC.SendBool(menu, ObjC.Sel("setAutoenablesItems:"), false);
            foreach (var item in items)
            {
                if (item is null)
                {
                    ObjC.Send(menu, ObjC.Sel("addItem:"), ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("separatorItem")));
                    continue;
                }
                var menuItem = ObjC.Send(ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("alloc")),
                    ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.Str(item.Title), ObjC.Sel("flyknitMenu:"), ObjC.Str(""));
                ObjC.Send(menuItem, ObjC.Sel("setTarget:"), _target);
                ObjC.SendNInt(menuItem, ObjC.Sel("setTag:"), _actions.Count);
                if (item.Checked is { } on)
                {
                    ObjC.SendNInt(menuItem, ObjC.Sel("setState:"), on ? 1 : 0);
                }
                _actions.Add(item.OnClick);
                ObjC.Send(menu, ObjC.Sel("addItem:"), menuItem);
                ObjC.Send(menuItem, ObjC.Sel("release"));
            }
            ObjC.Send(_statusItem, ObjC.Sel("setMenu:"), menu);
            ObjC.Send(menu, ObjC.Sel("release"));
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>图标旁边的小字：有几个操作等你确认（0 就不显示）。</summary>
    public void SetBadge(int count)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var button = ObjC.Send(_statusItem, ObjC.Sel("button"));
            ObjC.Send(button, ObjC.Sel("setTitle:"), ObjC.Str(count > 0 ? $" {count}" : ""));
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>App 变成前台（点程序坞图标、Cmd-Tab 切回来）时调。</summary>
    public void OnAppActivated(Action handler)
    {
        _activated = handler;
        var center = ObjC.Send(ObjC.Class("NSNotificationCenter"), ObjC.Sel("defaultCenter"));
        ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"),
            _target, ObjC.Sel("flyknitActivated:"), ObjC.Str("NSApplicationDidBecomeActiveNotification"), IntPtr.Zero);
    }

    /// <summary>测试用：模拟点菜单里第 index 项。</summary>
    internal void Click(int index) => Invoke(index);

    private void Invoke(nint tag)
    {
        if (tag >= 0 && tag < _actions.Count)
        {
            try
            {
                _actions[(int)tag]();
            }
            catch (Exception ex)
            {
                Log.Warn("菜单栏菜单项执行出错", ex);
            }
        }
    }

    private static IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitStatusTarget", IntPtr.Zero);
        // 方法签名 v@:@ = 无返回值，(self, _cmd, 一个对象参数)
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitMenu:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnMenu, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitActivated:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnActivated, "v@:@");
        ObjC.objc_registerClassPair(cls);
        _targetClass = cls;
        return cls;
    }

    [UnmanagedCallersOnly]
    private static void OnMenu(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            _current?.Invoke(ObjC.SendReturnNInt(sender, ObjC.Sel("tag")));
        }
        catch (Exception ex)
        {
            Log.Warn("菜单栏回调出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnActivated(IntPtr self, IntPtr cmd, IntPtr notification)
    {
        try
        {
            _current?._activated?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn("激活回调出错", ex);
        }
    }
}
