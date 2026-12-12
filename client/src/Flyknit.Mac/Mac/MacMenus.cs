using System;
using System.Collections.Generic;
using System.Linq;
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

    // 菜单项的修饰键（NSEventModifierFlags）
    private const nint MaskShift = 1 << 17, MaskControl = 1 << 18, MaskOption = 1 << 19, MaskCommand = 1 << 20;

    /// <summary>这些菜单项的快捷键员工天天用，界面里不会占：撤销、重做、剪切、复制、粘贴、全选、隐藏、退出。</summary>
    private static readonly string[] Protected = { "undo:", "redo:", "cut:", "copy:", "paste:", "selectAll:", "hide:", "terminate:" };

    /// <summary>
    /// 菜单栏里的快捷键比网页先拿到按键：Photino 自带的菜单里有浏览器那一套（⌘[ 后退、⌘] 前进、⌘R 重新载入、⌘F 查找、⌘⌫ 删除……），
    /// 员工按 ⌘[ 切对话时被菜单吃掉，界面收不到，看起来就是「按了没反应」。
    /// 和界面快捷键（bindings，Shortcuts.Normalize 的写法）撞上的菜单项去掉快捷键（菜单项还在，用鼠标点照样能用）；
    /// 编辑类和退出不动。员工改了快捷键后再调一次。
    /// </summary>
    public static void ReleaseKeys(IEnumerable<string> bindings)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        var wanted = new HashSet<string>(bindings.Select(Flyknit.Core.Settings.Shortcuts.Normalize).Where(b => b.Length > 0), StringComparer.OrdinalIgnoreCase);
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var main = ObjC.Send(ObjC.App, ObjC.Sel("mainMenu"));
            if (main != IntPtr.Zero)
            {
                var keep = Protected.Select(ObjC.Sel).ToHashSet();
                Release(main, wanted, keep, _logged ? null : new List<string>());
            }
        }
        catch (Exception ex)
        {
            Log.Warn("让出菜单栏快捷键失败", ex);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    private static bool _logged;

    private static void Release(IntPtr menu, HashSet<string> wanted, HashSet<IntPtr> keep, List<string>? dump)
    {
        var top = dump is not null && !_logged;
        var count = ObjC.SendReturnNInt(menu, ObjC.Sel("numberOfItems"));
        for (nint i = 0; i < count; i++)
        {
            var item = ObjC.SendIndex(menu, ObjC.Sel("itemAtIndex:"), (nuint)i);
            var sub = ObjC.Send(item, ObjC.Sel("submenu"));
            if (sub != IntPtr.Zero)
            {
                Release(sub, wanted, keep, dump);
                continue;
            }
            var key = ObjC.ToManaged(ObjC.Send(item, ObjC.Sel("keyEquivalent"))) ?? "";
            if (key.Length == 0)
            {
                continue;
            }
            var binding = ToBinding(key, ObjC.SendReturnNInt(item, ObjC.Sel("keyEquivalentModifierMask")));
            var title = ObjC.ToManaged(ObjC.Send(item, ObjC.Sel("title"))) ?? "";
            dump?.Add($"{title}={binding}");
            if (binding.Length > 0 && wanted.Contains(binding) && !keep.Contains(ObjC.Send(item, ObjC.Sel("action"))))
            {
                ObjC.Send(item, ObjC.Sel("setKeyEquivalent:"), ObjC.Str(""));
                Log.Info($"菜单栏：「{title}」的 {binding} 让给界面快捷键");
            }
        }
        if (top)
        {
            _logged = true;
            Log.Info("菜单栏快捷键：" + string.Join("，", dump!));
        }
    }

    /// <summary>自检用：菜单栏里还有哪一项占着这个快捷键（没有返回 null）。</summary>
    public static string? WhoHasKey(string binding)
    {
        var main = ObjC.Send(ObjC.App, ObjC.Sel("mainMenu"));
        return main == IntPtr.Zero ? null : WhoHas(main, Flyknit.Core.Settings.Shortcuts.Normalize(binding));
    }

    private static string? WhoHas(IntPtr menu, string binding)
    {
        var count = ObjC.SendReturnNInt(menu, ObjC.Sel("numberOfItems"));
        for (nint i = 0; i < count; i++)
        {
            var item = ObjC.SendIndex(menu, ObjC.Sel("itemAtIndex:"), (nuint)i);
            var sub = ObjC.Send(item, ObjC.Sel("submenu"));
            if (sub != IntPtr.Zero)
            {
                if (WhoHas(sub, binding) is { } hit)
                {
                    return hit;
                }
                continue;
            }
            var key = ObjC.ToManaged(ObjC.Send(item, ObjC.Sel("keyEquivalent"))) ?? "";
            if (key.Length > 0 && string.Equals(ToBinding(key, ObjC.SendReturnNInt(item, ObjC.Sel("keyEquivalentModifierMask"))), binding, StringComparison.OrdinalIgnoreCase))
            {
                return ObjC.ToManaged(ObjC.Send(item, ObjC.Sel("title"))) ?? "?";
            }
        }
        return null;
    }

    /// <summary>菜单项的快捷键 → 界面快捷键的写法（"Meta+["）。大写字母 = 加 Shift。</summary>
    internal static string ToBinding(string key, nint mask)
    {
        var parts = new List<string>();
        var shift = (mask & MaskShift) != 0 || (key.Length == 1 && char.IsLetter(key[0]) && char.IsUpper(key[0]));
        if ((mask & MaskControl) != 0) parts.Add("Ctrl");
        if ((mask & MaskOption) != 0) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if ((mask & MaskCommand) != 0) parts.Add("Meta");
        var name = key switch
        {
            "\b" or "\u007f" => "Backspace",
            "\uF728" => "Delete",
            "\r" or "\u0003" => "Enter",
            "\u001b" => "Escape",
            "\t" => "Tab",
            " " => "Space",
            "\uF700" => "Up",
            "\uF701" => "Down",
            "\uF702" => "Left",
            "\uF703" => "Right",
            _ when key.Length == 1 => key.ToUpperInvariant(),
            _ => "",
        };
        if (name.Length == 0)
        {
            return "";
        }
        parts.Add(name);
        return Flyknit.Core.Settings.Shortcuts.Normalize(string.Join("+", parts));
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
