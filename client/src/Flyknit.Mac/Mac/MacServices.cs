using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Setup;

namespace Flyknit.Client.Mac;

/// <summary>
/// 访达右键菜单（对应 Windows 资源管理器右键菜单）：用 macOS 的「服务」。
/// 菜单项写在 Info.plist 的 NSServices 里（pack-app.sh），文字按系统语言取 ServicesMenu.strings；
/// 员工在访达里右键文件 →「发给 FlyknitBuddy 提问 / 总结 / 翻译」，右键文件夹 →「在这里用 FlyknitBuddy 办事」
/// （菜单项多时系统把它们收进「服务」子菜单）。
///
/// 系统把选中的文件放在一块剪贴板上，调本程序登记的方法（主线程）；后面和 Windows 一样交给界面开对话 / 加工作区。
/// Info.plist 里的菜单项是固定的，设置里关掉「右键菜单」时菜单还在，点了不做事（记日志）；
/// 员工也可以在「系统设置 → 键盘 → 键盘快捷键 → 服务」里把这几项关掉。
/// </summary>
public static unsafe class MacServices
{
    private static Action<ShellAction, IReadOnlyList<string>>? _handler;
    private static IntPtr _provider;

    /// <summary>最近一次收到的请求（自检用）。</summary>
    public static (ShellAction Action, IReadOnlyList<string> Paths)? Last { get; private set; }

    /// <summary>Info.plist 里登记的方法名（NSMessage）。改这里要同时改 pack-app.sh。</summary>
    public static readonly IReadOnlyDictionary<string, ShellAction> Messages = new Dictionary<string, ShellAction>
    {
        ["flyknitAsk"] = ShellAction.Ask,
        ["flyknitSummarize"] = ShellAction.Summarize,
        ["flyknitTranslate"] = ShellAction.Translate,
        ["flyknitWorkspace"] = ShellAction.Workspace,
    };

    /// <summary>主线程上调一次。</summary>
    public static void Install(Action<ShellAction, IReadOnlyList<string>> handler)
    {
        _handler = handler;
        if (_provider != IntPtr.Zero)
        {
            return;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitServicesProvider", IntPtr.Zero);
        if (cls == IntPtr.Zero)
        {
            cls = ObjC.Class("FlyknitServicesProvider");
        }
        else
        {
            // - (void)flyknitAsk:(NSPasteboard *)pboard userData:(NSString *)data error:(NSString **)error
            ObjC.class_addMethod(cls, ObjC.Sel("flyknitAsk:userData:error:"), (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnAsk, "v@:@@^@");
            ObjC.class_addMethod(cls, ObjC.Sel("flyknitSummarize:userData:error:"), (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnSummarize, "v@:@@^@");
            ObjC.class_addMethod(cls, ObjC.Sel("flyknitTranslate:userData:error:"), (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnTranslate, "v@:@@^@");
            ObjC.class_addMethod(cls, ObjC.Sel("flyknitWorkspace:userData:error:"), (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnWorkspace, "v@:@@^@");
            ObjC.objc_registerClassPair(cls);
        }
        _provider = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
        ObjC.Send(ObjC.App, ObjC.Sel("setServicesProvider:"), _provider);
        // 刚装好 / 换了位置时让系统重新读一遍菜单项，不用等员工注销
        try
        {
            NSUpdateDynamicServices();
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    /// <summary>直接调登记的方法，和访达调的一样（自检用）。</summary>
    public static void Invoke(string message, IntPtr pasteboard) =>
        ObjC.Send(_provider, ObjC.Sel(message + ":userData:error:"), pasteboard, IntPtr.Zero, IntPtr.Zero);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnAsk(IntPtr self, IntPtr sel, IntPtr board, IntPtr data, IntPtr error) => Handle(ShellAction.Ask, board);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSummarize(IntPtr self, IntPtr sel, IntPtr board, IntPtr data, IntPtr error) => Handle(ShellAction.Summarize, board);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnTranslate(IntPtr self, IntPtr sel, IntPtr board, IntPtr data, IntPtr error) => Handle(ShellAction.Translate, board);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnWorkspace(IntPtr self, IntPtr sel, IntPtr board, IntPtr data, IntPtr error) => Handle(ShellAction.Workspace, board);

    private static void Handle(ShellAction action, IntPtr board)
    {
        try
        {
            var paths = MacClipboard.ReadFiles(board);
            Log.Info($"访达服务：{action}，{paths.Count} 项");
            if (paths.Count == 0)
            {
                return;
            }
            Last = (action, paths);
            _handler?.Invoke(action, paths);
        }
        catch (Exception ex)
        {
            // 回调里不能把异常抛回系统
            Log.Warn("访达服务处理失败", ex);
        }
    }

    [DllImport("/System/Library/Frameworks/AppKit.framework/AppKit")]
    private static extern void NSUpdateDynamicServices();
}
