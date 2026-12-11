using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Translation;

namespace Flyknit.Client.Mac;

/// <summary>
/// 读出员工在别的程序里选中的文字（划词翻译用），对应 Windows 的 SelectionCapture。
///
/// 先问「辅助功能」接口（AX：当前焦点元素的 AXSelectedText）：大多数原生程序、Safari / Chrome 的网页都能直接给出选区，不碰剪贴板。
/// 问不到再模拟一次 ⌘C，读完把剪贴板原样放回去——员工剪贴板里本来的东西不能丢。
/// Mac 上 ⌘C 在终端里也是「复制」（中断是 ⌃C），所以不用像 Windows 那样避开控制台窗口。
///
/// 两种办法都要员工在「系统设置 → 隐私与安全性 → 辅助功能」里允许 FlyknitBuddy；没允许时返回 NoPermission，
/// 浮窗照样弹出来（可以手动输入或粘贴），并告诉员工去哪里允许。
/// 正在输密码（系统「安全输入」开着）时什么都不读。
/// </summary>
public static class MacSelection
{
    public enum Outcome
    {
        Ok,
        NoPermission,
        SecureInput,
    }

    private const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrustedWithOptions(IntPtr options);
    [DllImport(AppServices)] private static extern IntPtr AXUIElementCreateSystemWide();
    [DllImport(AppServices)] private static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
    [DllImport(AppServices)] private static extern int AXUIElementSetMessagingTimeout(IntPtr element, float timeoutInSeconds);
    [DllImport(AppServices)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, [MarshalAs(UnmanagedType.I1)] bool keyDown);
    [DllImport(AppServices)] private static extern void CGEventSetFlags(IntPtr evt, ulong flags);
    [DllImport(AppServices)] private static extern void CGEventPost(uint tap, IntPtr evt);
    [DllImport(AppServices)] private static extern ulong CGEventSourceFlagsState(int stateId);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr obj);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr obj);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(Carbon)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool IsSecureEventInputEnabled();

    private const ushort KeyC = 8;                    // kVK_ANSI_C
    private const ulong FlagCommand = 0x100000;       // kCGEventFlagMaskCommand
    private const ulong FlagModifiers = 0x100000 | 0x20000 | 0x40000 | 0x80000; // ⌘ ⇧ ⌃ ⌥
    private const int HidSystemState = 1;             // kCGEventSourceStateHIDSystemState
    private const uint HidEventTap = 0;               // kCGHIDEventTap

    private static bool _prompted;

    /// <summary>有没有「辅助功能」权限。prompt：没有时弹系统提示带员工去设置（一次启动只弹一次）。</summary>
    public static bool HasPermission(bool prompt)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        if (AXIsProcessTrusted())
        {
            return true;
        }
        if (prompt && !_prompted)
        {
            _prompted = true;
            var options = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"),
                ObjC.SendBool(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), true), ObjC.Str("AXTrustedCheckOptionPrompt"));
            return AXIsProcessTrustedWithOptions(options);
        }
        return false;
    }

    /// <summary>打开「系统设置 → 隐私与安全性 → 辅助功能」。</summary>
    public static void OpenPermissionSettings()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            psi.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");
            System.Diagnostics.Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("打开辅助功能设置失败", ex);
        }
    }

    /// <summary>
    /// 读选中的文字。onMain：把一段代码排到主线程上做（剪贴板、发按键要在主线程上）。
    /// 读不到时 Text 为空串（没有选中、对方程序不给、没权限）。
    /// </summary>
    public static async Task<(Outcome Outcome, string Text)> CaptureAsync(Func<Func<object?>, Task<object?>> onMain)
    {
        if (IsSecureEventInputEnabled())
        {
            // 有程序开着「安全输入」（正在输密码）：读选区、发按键都不做
            return (Outcome.SecureInput, "");
        }
        if (!HasPermission(prompt: true))
        {
            return (Outcome.NoPermission, "");
        }
        var text = await ReadByAccessibilityAsync();
        if (!string.IsNullOrWhiteSpace(text))
        {
            return (Outcome.Ok, text);
        }
        // 热键的修饰键（⌃⌥）还按着的时候发 ⌘C，对方收到的可能是 ⌃⌥⌘C
        if (!await WaitForModifiersReleasedAsync())
        {
            Log.Info("划词翻译：修饰键一直按着，跳过模拟复制");
            return (Outcome.Ok, "");
        }
        return (Outcome.Ok, await ReadByCopyAsync(onMain));
    }

    // —— 辅助功能接口 ——

    private static async Task<string?> ReadByAccessibilityAsync()
    {
        // AX 是跨进程调用，个别程序会卡：放到线程池上，最多等 0.8 秒
        var work = Task.Run(() =>
        {
            var system = AXUIElementCreateSystemWide();
            if (system == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                AXUIElementSetMessagingTimeout(system, 0.7f);
                if (AXUIElementCopyAttributeValue(system, ObjC.Str("AXFocusedUIElement"), out var focused) != 0 || focused == IntPtr.Zero)
                {
                    return null;
                }
                try
                {
                    if (AXUIElementCopyAttributeValue(focused, ObjC.Str("AXSelectedText"), out var value) != 0 || value == IntPtr.Zero)
                    {
                        return null;
                    }
                    try
                    {
                        return CFGetTypeID(value) == CFStringGetTypeID() ? ObjC.ToManaged(value) : null;
                    }
                    finally
                    {
                        CFRelease(value);
                    }
                }
                finally
                {
                    CFRelease(focused);
                }
            }
            catch (Exception ex)
            {
                Log.Info($"划词翻译：辅助功能接口读不到选区（{ex.GetType().Name}）");
                return null;
            }
            finally
            {
                CFRelease(system);
            }
        });
        var finished = await Task.WhenAny(work, Task.Delay(800));
        return finished == work ? work.Result : null;
    }

    private static async Task<bool> WaitForModifiersReleasedAsync()
    {
        for (var i = 0; i < 50; i++)
        {
            if ((CGEventSourceFlagsState(HidSystemState) & FlagModifiers) == 0)
            {
                return true;
            }
            await Task.Delay(20);
        }
        return false;
    }

    // —— 模拟 ⌘C ——

    private static async Task<string> ReadByCopyAsync(Func<Func<object?>, Task<object?>> onMain)
    {
        var saved = (Snapshot?)await onMain(() => Snapshot.Take());
        if (saved is null)
        {
            return "";
        }
        await onMain(() =>
        {
            PostCommandC();
            return null;
        });
        // 剪贴板计数变了才说明对方真的复制了；没有选区时大多数程序什么都不做
        var deadline = Environment.TickCount64 + 600;
        long count;
        while ((count = (long)(await onMain(() => ChangeCount()))!) == saved.ChangeCount && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }
        if (count == saved.ChangeCount)
        {
            saved.Dispose();
            return "";
        }
        await Task.Delay(40); // 有的程序一个格式一个格式往里放，稍等它放完
        var text = (string?)await onMain(() =>
        {
            var copied = ReadString();
            // 读完立刻放回去；这期间员工自己又复制了别的（计数又变了），就不覆盖
            if (ChangeCount() == ChangeCountAfter(count))
            {
                saved.Restore();
            }
            saved.Dispose();
            return copied;
        }) ?? "";
        return text.Length > SelectionTranslation.MaxChars * 2 ? text[..(SelectionTranslation.MaxChars * 2)] : text;
    }

    private static long ChangeCountAfter(long count) => count;

    private static void PostCommandC()
    {
        foreach (var down in new[] { true, false })
        {
            var evt = CGEventCreateKeyboardEvent(IntPtr.Zero, KeyC, down);
            if (evt == IntPtr.Zero)
            {
                continue;
            }
            CGEventSetFlags(evt, FlagCommand);
            CGEventPost(HidEventTap, evt);
            CFRelease(evt);
        }
    }

    private static IntPtr Board => ObjC.Send(ObjC.Class("NSPasteboard"), ObjC.Sel("generalPasteboard"));

    private static long ChangeCount() => ObjC.SendReturnNInt(Board, ObjC.Sel("changeCount"));

    private static string ReadString() =>
        ObjC.ToManaged(ObjC.Send(Board, ObjC.Sel("stringForType:"), ObjC.Str("public.utf8-plain-text"))) ?? "";

    /// <summary>
    /// 剪贴板现在的内容：每一项、每一种格式的数据各拷一份（NSData retain 住）。
    /// 直接留着 pasteboardItems 没用——剪贴板一换，那些项就失效了。
    /// </summary>
    internal sealed class Snapshot : IDisposable
    {
        private readonly List<List<(IntPtr Type, IntPtr Data)>> _items = new();

        public long ChangeCount { get; private init; }

        public static Snapshot Take()
        {
            var pool = ObjC.objc_autoreleasePoolPush();
            try
            {
                var snapshot = new Snapshot { ChangeCount = MacSelection.ChangeCount() };
                var items = ObjC.Send(Board, ObjC.Sel("pasteboardItems"));
                var count = items == IntPtr.Zero ? 0 : ObjC.SendReturnNInt(items, ObjC.Sel("count"));
                for (nint i = 0; i < count; i++)
                {
                    var item = ObjC.SendIndex(items, ObjC.Sel("objectAtIndex:"), (nuint)i);
                    var types = ObjC.Send(item, ObjC.Sel("types"));
                    var typeCount = ObjC.SendReturnNInt(types, ObjC.Sel("count"));
                    var copy = new List<(IntPtr, IntPtr)>();
                    for (nint t = 0; t < typeCount; t++)
                    {
                        var type = ObjC.SendIndex(types, ObjC.Sel("objectAtIndex:"), (nuint)t);
                        var data = ObjC.Send(item, ObjC.Sel("dataForType:"), type);
                        if (data != IntPtr.Zero)
                        {
                            copy.Add((ObjC.Send(type, ObjC.Sel("copy")), ObjC.Send(data, ObjC.Sel("copy"))));
                        }
                    }
                    snapshot._items.Add(copy);
                }
                return snapshot;
            }
            finally
            {
                ObjC.objc_autoreleasePoolPop(pool);
            }
        }

        /// <summary>把拷下来的内容放回剪贴板（原来是空的就清空）。</summary>
        public void Restore()
        {
            var pool = ObjC.objc_autoreleasePoolPush();
            try
            {
                ObjC.Send(Board, ObjC.Sel("clearContents"));
                if (_items.Count == 0)
                {
                    return;
                }
                var array = ObjC.Send(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
                foreach (var formats in _items)
                {
                    var item = ObjC.New("NSPasteboardItem");
                    foreach (var (type, data) in formats)
                    {
                        ObjC.Send(item, ObjC.Sel("setData:forType:"), data, type);
                    }
                    ObjC.Send(array, ObjC.Sel("addObject:"), item);
                    ObjC.Send(item, ObjC.Sel("release"));
                }
                ObjC.Send(Board, ObjC.Sel("writeObjects:"), array);
            }
            finally
            {
                ObjC.objc_autoreleasePoolPop(pool);
            }
        }

        public void Dispose()
        {
            foreach (var formats in _items)
            {
                foreach (var (type, data) in formats)
                {
                    ObjC.Send(type, ObjC.Sel("release"));
                    ObjC.Send(data, ObjC.Sel("release"));
                }
            }
            _items.Clear();
        }
    }
}
