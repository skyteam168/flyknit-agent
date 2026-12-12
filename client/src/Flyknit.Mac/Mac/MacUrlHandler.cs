using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;

namespace Flyknit.Client.Mac;

/// <summary>
/// flyknit:// 链接（对应 Windows 的 ShareLinkRegistration）：同事在浏览器里点「在 FlyknitBuddy 中打开」或
/// flyknit://share/编号，系统拉起（或切到）FlyknitBuddy。协议登记在 Info.plist 的 CFBundleURLTypes（pack-app.sh）。
///
/// Windows 把链接当启动参数传；Mac 不传参数，而是发一个「打开网址」的 Apple Event（'GURL'）。
/// 两条路都接上，谁先到算谁（同一个链接 2 秒内只处理一次）：
/// 1. NSAppleEventManager 直接登记 'GURL' 的处理方法；
/// 2. 给 NSApp 的 delegate 加 application:openURLs:（AppKit 自己接了这个事件时会转给它）。
/// 程序是被链接拉起来的时候，事件在 [NSApp run] 开始后才派发，所以要在窗口建好（run 之前）就登记。
/// 只认 flyknit://share/编号（Core 的 ShareFeature.FromArgs），别的链接一律不管：链接是别人发来的，不能借它让员工端做别的事。
/// </summary>
public static unsafe class MacUrlHandler
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const uint InternetEventClass = 0x4755524C; // 'GURL'
    private const uint GetUrlEventId = 0x4755524C;      // 'GURL'
    private const uint DirectObject = 0x2D2D2D2D;       // '----'

    private static Action<string>? _onShare;
    private static IntPtr _handler;
    private static string? _lastUrl;
    private static DateTime _lastAt;

    /// <summary>最近一次收到的分享编号（自检用）。</summary>
    public static string? LastShare { get; private set; }

    /// <summary>
    /// 员工双击了 Mac 开通包里的「双击开通.flyknit」（Info.plist 的 CFBundleDocumentTypes 认领 .flyknit）：
    /// 系统也走 application:openURLs:，交来的是 file:// 地址。登录窗口、主窗口各自接（见 MacLogin / MacMainWindow）。
    /// 只认 .flyknit 文件，别的文件不管。
    /// </summary>
    public static Action<string>? OnProvisionFile { get; set; }

    /// <summary>最近一次收到的开通文件路径（自检用）。</summary>
    public static string? LastProvisionFile { get; private set; }

    /// <summary>主线程上、[NSApp run] 之前调一次。onShare 收到分享编号。</summary>
    public static void Install(Action<string> onShare)
    {
        _onShare = onShare;
        if (_handler != IntPtr.Zero)
        {
            return;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitUrlHandler", IntPtr.Zero);
        if (cls == IntPtr.Zero)
        {
            cls = ObjC.Class("FlyknitUrlHandler");
        }
        else
        {
            // - (void)handleGetURL:(NSAppleEventDescriptor *)event withReplyEvent:(NSAppleEventDescriptor *)reply
            ObjC.class_addMethod(cls, ObjC.Sel("handleGetURL:withReplyEvent:"),
                (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnGetUrl, "v@:@@");
            ObjC.objc_registerClassPair(cls);
        }
        _handler = ObjC.New("FlyknitUrlHandler");
        var manager = ObjC.Send(ObjC.Class("NSAppleEventManager"), ObjC.Sel("sharedAppleEventManager"));
        SetEventHandler(manager, ObjC.Sel("setEventHandler:andSelector:forEventClass:andEventID:"),
            _handler, ObjC.Sel("handleGetURL:withReplyEvent:"), InternetEventClass, GetUrlEventId);

        var app = ObjC.App;
        var del = ObjC.Send(app, ObjC.Sel("delegate"));
        if (del != IntPtr.Zero)
        {
            // - (void)application:(NSApplication *)app openURLs:(NSArray<NSURL *> *)urls
            ObjC.class_replaceMethod(ObjC.object_getClass(del), ObjC.Sel("application:openURLs:"),
                (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnOpenUrls, "v@:@@");
            // NSApplication 设 delegate 时记下它会哪些方法：重新设一次
            ObjC.Send(app, ObjC.Sel("setDelegate:"), IntPtr.Zero);
            ObjC.Send(app, ObjC.Sel("setDelegate:"), del);
        }
        Log.Info("已登记 flyknit:// 链接");
    }

    /// <summary>直接交一个链接进来，和系统转来的走同一条路（自检用）。</summary>
    public static void Deliver(string url) => Handle(url);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnGetUrl(IntPtr self, IntPtr sel, IntPtr evt, IntPtr reply)
    {
        try
        {
            var param = SendKeyword(evt, ObjC.Sel("paramDescriptorForKeyword:"), DirectObject);
            var url = param == IntPtr.Zero ? null : ObjC.ToManaged(ObjC.Send(param, ObjC.Sel("stringValue")));
            Handle(url);
        }
        catch (Exception ex)
        {
            Log.Warn("处理 flyknit:// 链接失败", ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnOpenUrls(IntPtr self, IntPtr sel, IntPtr app, IntPtr urls)
    {
        try
        {
            var count = (long)ObjC.Send(urls, ObjC.Sel("count"));
            for (long i = 0; i < count; i++)
            {
                var url = ObjC.Send(urls, ObjC.Sel("objectAtIndex:"), (IntPtr)i);
                if (ObjC.SendReturnBool(url, ObjC.Sel("isFileURL")))
                {
                    HandleFile(ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("path"))));
                    continue;
                }
                Handle(ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("absoluteString"))));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("处理 flyknit:// 链接失败", ex);
        }
    }

    private static void HandleFile(string? path)
    {
        if (string.IsNullOrEmpty(path)
            || !path.EndsWith(Flyknit.Core.Setup.Provisioning.MacExtension, StringComparison.OrdinalIgnoreCase))
        {
            Log.Info("收到不认识的文件，不处理");
            return;
        }
        Log.Info("收到开通文件");
        LastProvisionFile = path;
        OnProvisionFile?.Invoke(path);
    }

    private static void Handle(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }
        // 两条路可能都收到同一个链接
        var now = DateTime.UtcNow;
        if (url == _lastUrl && now - _lastAt < TimeSpan.FromSeconds(2))
        {
            return;
        }
        _lastUrl = url;
        _lastAt = now;
        if (Flyknit.Core.Sharing.ShareFeature.FromArgs(new[] { url }) is not { } id)
        {
            Log.Info("收到不认识的 flyknit:// 链接，不处理");
            return;
        }
        Log.Info("收到分享链接");
        LastShare = id;
        _onShare?.Invoke(id);
    }

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void SetEventHandler(IntPtr receiver, IntPtr selector, IntPtr handler, IntPtr handlerSelector, uint eventClass, uint eventId);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendKeyword(IntPtr receiver, IntPtr selector, uint keyword);
}
