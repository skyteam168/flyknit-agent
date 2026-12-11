using System;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// 程序菜单栏（屏幕顶部左边那排）。WKWebView 里的 ⌘C / ⌘V / ⌘X / ⌘A / ⌘Z 只有菜单栏里有对应的「编辑」菜单项才会生效，
/// 没有的话员工在输入框里按 ⌘V 粘贴不进去。Photino 不一定带，这里缺什么补什么：
/// - 没有菜单栏或程序菜单：补一个，带「隐藏」（⌘H）和「退出」（⌘Q，走 MacAppHooks 的退出，有任务先问）；
/// - 撤销、重做、剪切、复制、粘贴、全选里缺哪个，补进一个「编辑」菜单，发给当前焦点（输入框）处理。
/// 菜单文字跟启动时的界面语言（NativeStrings）。主线程上调。
/// </summary>
public static class MacMenus
{
    public static void Ensure()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var app = ObjC.App;
            var main = ObjC.Send(app, ObjC.Sel("mainMenu"));
            if (main == IntPtr.Zero)
            {
                main = New("NSMenu");
                ObjC.Send(app, ObjC.Sel("setMainMenu:"), main);
            }
            if (ObjC.SendReturnNInt(main, ObjC.Sel("numberOfItems")) == 0)
            {
                var appMenu = New("NSMenu");
                Add(appMenu, NativeStrings.T("menu.hide"), "hide:", "h");
                ObjC.Send(appMenu, ObjC.Sel("addItem:"), ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("separatorItem")));
                Add(appMenu, NativeStrings.T("menu.quit"), "terminate:", "q");
                AddSubmenu(main, "FlyknitBuddy", appMenu);
                Log.Info("菜单栏：补了程序菜单（隐藏、退出）");
            }
            else if (!Has(main, ObjC.Sel("terminate:")))
            {
                var first = ObjC.Send(ObjC.SendIndex(main, ObjC.Sel("itemAtIndex:"), 0), ObjC.Sel("submenu"));
                if (first != IntPtr.Zero)
                {
                    Add(first, NativeStrings.T("menu.quit"), "terminate:", "q");
                    Log.Info("菜单栏：补了「退出」");
                }
            }
            // Photino 自带的菜单里有剪切、复制、粘贴、全选，没有撤销、重做：只补缺的
            var wanted = new (string Key, string Action, string Shortcut)[]
            {
                ("menu.undo", "undo:", "z"),
                ("menu.redo", "redo:", "Z"), // 大写 = 加 Shift
                ("menu.cut", "cut:", "x"),
                ("menu.copy", "copy:", "c"),
                ("menu.paste", "paste:", "v"),
                ("menu.selectAll", "selectAll:", "a"),
            };
            IntPtr edit = IntPtr.Zero;
            foreach (var (key, action, shortcut) in wanted)
            {
                if (Has(main, ObjC.Sel(action)))
                {
                    continue;
                }
                if (edit == IntPtr.Zero)
                {
                    edit = New("NSMenu");
                    ObjC.Send(edit, ObjC.Sel("setTitle:"), ObjC.Str(NativeStrings.T("menu.edit")));
                }
                Add(edit, NativeStrings.T(key), action, shortcut);
            }
            if (edit != IntPtr.Zero)
            {
                AddSubmenu(main, NativeStrings.T("menu.edit"), edit);
                Log.Info("菜单栏：补了「编辑」里缺的项");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("补菜单栏失败", ex);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>菜单栏里有没有这个动作（自检用）。</summary>
    public static bool HasAction(string selector)
    {
        var main = ObjC.Send(ObjC.App, ObjC.Sel("mainMenu"));
        return main != IntPtr.Zero && Has(main, ObjC.Sel(selector));
    }

    /// <summary>自检用：像员工点菜单一样触发某个动作（例如 terminate: = 按 ⌘Q）。找不到返回 false。</summary>
    public static bool Perform(string selector)
    {
        var main = ObjC.Send(ObjC.App, ObjC.Sel("mainMenu"));
        return main != IntPtr.Zero && Perform(main, ObjC.Sel(selector));
    }

    private static bool Perform(IntPtr menu, IntPtr action)
    {
        var count = ObjC.SendReturnNInt(menu, ObjC.Sel("numberOfItems"));
        for (nint i = 0; i < count; i++)
        {
            var item = ObjC.SendIndex(menu, ObjC.Sel("itemAtIndex:"), (nuint)i);
            if (ObjC.Send(item, ObjC.Sel("action")) == action)
            {
                ObjC.SendNInt(menu, ObjC.Sel("performActionForItemAtIndex:"), i);
                return true;
            }
            var sub = ObjC.Send(item, ObjC.Sel("submenu"));
            if (sub != IntPtr.Zero && Perform(sub, action))
            {
                return true;
            }
        }
        return false;
    }

    private static IntPtr New(string cls) => ObjC.Send(ObjC.Send(ObjC.Class(cls), ObjC.Sel("alloc")), ObjC.Sel("init"));

    private static void Add(IntPtr menu, string title, string action, string key)
    {
        // target 不设 = 发给当前焦点（第一响应者），输入框、网页自己处理
        var item = ObjC.Send(ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.Str(title), ObjC.Sel(action), ObjC.Str(key));
        ObjC.Send(menu, ObjC.Sel("addItem:"), item);
    }

    private static void AddSubmenu(IntPtr main, string title, IntPtr submenu)
    {
        var holder = ObjC.Send(ObjC.Send(ObjC.Class("NSMenuItem"), ObjC.Sel("alloc")),
            ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.Str(title), IntPtr.Zero, ObjC.Str(""));
        ObjC.Send(holder, ObjC.Sel("setSubmenu:"), submenu);
        ObjC.Send(main, ObjC.Sel("addItem:"), holder);
    }

    private static bool Has(IntPtr menu, IntPtr action)
    {
        var count = ObjC.SendReturnNInt(menu, ObjC.Sel("numberOfItems"));
        for (nint i = 0; i < count; i++)
        {
            var item = ObjC.SendIndex(menu, ObjC.Sel("itemAtIndex:"), (nuint)i);
            if (ObjC.Send(item, ObjC.Sel("action")) == action)
            {
                return true;
            }
            var sub = ObjC.Send(item, ObjC.Sel("submenu"));
            if (sub != IntPtr.Zero && Has(sub, action))
            {
                return true;
            }
        }
        return false;
    }
}
