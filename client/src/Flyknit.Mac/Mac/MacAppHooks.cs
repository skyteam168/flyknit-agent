using System;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Platform;

namespace Flyknit.Client.Mac;

/// <summary>
/// 两个 Photino 管不到的系统钩子：
/// 1. 全局快捷键（Carbon RegisterEventHotKey）：不要「辅助功能」权限，程序不在前台也能用；
/// 2. Cmd+Q / 程序坞「退出」：AppKit 会问 NSApp 的 delegate「能不能退出」（applicationShouldTerminate:）。
///    员工按的：先拒掉，交给我们自己的「退出」走一遍（还有任务在跑会先问）；
///    注销、关机、脚本发来的退出（带 Apple Event）：不拦，否则会把员工的注销卡住，先收好后台服务再放行。
/// 全部在主线程上调。
/// </summary>
public static unsafe class MacAppHooks
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint KeyboardClass = 0x6B657962;  // 'keyb'
    private const uint HotKeyPressed = 5;           // kEventHotKeyPressed
    private const uint DirectObject = 0x2D2D2D2D;   // '----'
    private const uint HotKeyIdType = 0x686B6964;   // 'hkid'
    private const uint Signature = 0x464C594B;      // 'FLYK'

    private const nuint TerminateCancel = 0;
    private const nuint TerminateNow = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTypeSpec
    {
        public uint EventClass;
        public uint EventKind;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHotKeyId
    {
        public uint Signature;
        public uint Id;
    }

    [DllImport(Carbon)] private static extern IntPtr GetEventDispatcherTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(IntPtr target, IntPtr handler, uint count, EventTypeSpec[] types, IntPtr userData, out IntPtr handlerRef);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyId id, IntPtr target, uint options, out IntPtr hotKeyRef);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(IntPtr hotKeyRef);
    [DllImport(Carbon)] private static extern int GetEventParameter(IntPtr evt, uint name, uint type, IntPtr actualType, nuint size, IntPtr actualSize, out EventHotKeyId data);

    private static bool _handlerInstalled;
    /// <summary>已注册的全局快捷键：编号 → （系统句柄，按下时做什么）。</summary>
    private static readonly System.Collections.Generic.Dictionary<uint, (IntPtr Ref, Action OnPressed, string Name)> HotKeys = new();

    /// <summary>快捷键编号：1 = 切换主窗口，2 = 划词翻译，3 = 截图提问，4 = 录音纪要，5 = 语音对话。</summary>
    public const uint WindowToggleId = 1;
    public const uint TranslateId = 2;
    public const uint ScreenshotId = 3;
    public const uint MeetingId = 4;
    public const uint VoiceId = 5;
    /// <summary>自检用的临时快捷键（模拟按一下，确认系统真的会把按键交给我们）。</summary>
    public const uint SelfTestId = 9;
    private static Action? _onQuitRequested;
    private static Action? _onSystemQuit;

    /// <summary>我们自己的退出流程收尾完了、要真的结束进程：这时 terminate: 直接放行。</summary>
    public static bool AllowTerminate { get; set; }

    /// <summary>注册（或换掉）切换主窗口的全局快捷键。返回是否注册成功；binding 为空表示员工停用了。</summary>
    public static bool SetHotKey(string? binding, Action onPressed) => SetHotKey(WindowToggleId, "window.toggle", binding, onPressed);

    /// <summary>注册（或换掉）编号为 id 的全局快捷键（name 只用来记日志）。</summary>
    public static bool SetHotKey(uint id, string name, string? binding, Action onPressed)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        if (HotKeys.Remove(id, out var old) && old.Ref != IntPtr.Zero)
        {
            UnregisterEventHotKey(old.Ref);
        }
        if (MacKeys.Parse(binding) is not { } key)
        {
            Log.Info($"全局快捷键 {name} 已停用或认不出（{binding}）");
            return false;
        }
        if (!_handlerInstalled)
        {
            var types = new[] { new EventTypeSpec { EventClass = KeyboardClass, EventKind = HotKeyPressed } };
            var status = InstallEventHandler(GetEventDispatcherTarget(),
                (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&OnHotKeyEvent, 1, types, IntPtr.Zero, out _);
            if (status != 0)
            {
                Log.Warn($"装全局快捷键回调失败（{status}）");
                return false;
            }
            _handlerInstalled = true;
        }
        var result = RegisterEventHotKey(key.KeyCode, key.Modifiers, new EventHotKeyId { Signature = Signature, Id = id },
            GetEventDispatcherTarget(), 0, out var hotKey);
        if (result != 0)
        {
            Log.Warn($"注册全局快捷键 {name} = {binding} 失败（{result}，可能被别的程序占用）");
            return false;
        }
        HotKeys[id] = (hotKey, onPressed, name);
        Log.Info($"全局快捷键已注册：{name} = {binding}");
        return true;
    }

    /// <summary>接管「退出」：onQuitRequested 是员工按 Cmd+Q / 程序坞退出，onSystemQuit 是注销、关机。</summary>
    public static bool HookTerminate(Action onQuitRequested, Action onSystemQuit)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        _onQuitRequested = onQuitRequested;
        _onSystemQuit = onSystemQuit;
        var app = ObjC.App;
        var imp = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, nuint>)&ShouldTerminate;
        var del = ObjC.Send(app, ObjC.Sel("delegate"));
        if (del != IntPtr.Zero)
        {
            // Photino 自己的 delegate：只换掉这一个方法（没有就加上），其余照旧
            ObjC.class_replaceMethod(ObjC.object_getClass(del), ObjC.Sel("applicationShouldTerminate:"), imp, "Q@:@");
            // Photino 的 delegate 说「最后一个窗口关掉就退出」：我们关窗只是藏起来、还有菜单栏图标和悬浮球，不能这样退
            ObjC.class_replaceMethod(ObjC.object_getClass(del), ObjC.Sel("applicationShouldTerminateAfterLastWindowClosed:"),
                (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&NoTerminateAfterLastWindow, "c@:@");
            // NSApplication 在设 delegate 时就记下了它会哪些方法，后加的不会被调用：重新设一次让它重新看
            ObjC.Send(app, ObjC.Sel("setDelegate:"), IntPtr.Zero);
            ObjC.Send(app, ObjC.Sel("setDelegate:"), del);
            Log.Info($"已接管退出（{ObjC.ClassName(del)}）");
        }
        else
        {
            var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitAppDelegate", IntPtr.Zero);
            ObjC.class_addMethod(cls, ObjC.Sel("applicationShouldTerminate:"), imp, "Q@:@");
            ObjC.objc_registerClassPair(cls);
            var mine = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
            ObjC.Send(app, ObjC.Sel("setDelegate:"), mine);
            Log.Info("已接管退出（新 delegate）");
        }
        return true;
    }

    [UnmanagedCallersOnly]
    private static byte NoTerminateAfterLastWindow(IntPtr self, IntPtr cmd, IntPtr app) => 0;

    [UnmanagedCallersOnly]
    private static int OnHotKeyEvent(IntPtr callRef, IntPtr evt, IntPtr userData)
    {
        try
        {
            if (GetEventParameter(evt, DirectObject, HotKeyIdType, IntPtr.Zero, (nuint)sizeof(EventHotKeyId), IntPtr.Zero, out var id) == 0
                && id.Signature == Signature)
            {
                if (HotKeys.TryGetValue(id.Id, out var hotKey))
                {
                    // 员工说「按了没反应」时，日志里能分清是系统没把按键交过来，还是交过来了但后面卡住（比如没权限）
                    Log.Info($"全局快捷键按下：{hotKey.Name}");
                    hotKey.OnPressed();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("全局快捷键回调出错", ex);
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static nuint ShouldTerminate(IntPtr self, IntPtr cmd, IntPtr sender)
    {
        try
        {
            if (AllowTerminate)
            {
                return TerminateNow;
            }
            var appleEvent = ObjC.Send(ObjC.Send(ObjC.Class("NSAppleEventManager"), ObjC.Sel("sharedAppleEventManager")), ObjC.Sel("currentAppleEvent"));
            Log.Info($"收到退出请求（{(appleEvent != IntPtr.Zero ? "带 Apple Event" : "程序内 / 员工按的")}）");
            if (Environment.GetEnvironmentVariable("FLYKNIT_MAC_SELFTEST") == "1")
            {
                // 自检时记下是谁发起的（AppKit 调用栈），方便查
                var stack = ObjC.ToManaged(ObjC.Send(ObjC.Send(ObjC.Class("NSThread"), ObjC.Sel("callStackSymbols")), ObjC.Sel("description")));
                Log.Info("退出请求调用栈：" + stack);
            }
            if (appleEvent != IntPtr.Zero)
            {
                Log.Info("系统要求退出（注销 / 关机 / 脚本），收好后台服务后退出");
                _onSystemQuit?.Invoke();
                return TerminateNow;
            }
            // 员工按 ⌘Q、程序坞「退出」，或者 Photino 在最后一个窗口关掉后要退出：都走我们的退出流程
            _onQuitRequested?.Invoke();
            return TerminateCancel;
        }
        catch (Exception ex)
        {
            Log.Warn("退出回调出错", ex);
            return TerminateNow;
        }
    }
}
