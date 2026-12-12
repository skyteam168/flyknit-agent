using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Flyknit.Client.Bridge;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Agent;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版系统通知：装成 .app 时用系统通知中心（UNUserNotificationCenter），通知算在 FlyknitBuddy 名下；
/// 拿不到（没装成 .app、员工没允许、出错）才退回 osascript「display notification」。
/// 为什么不一直用 osascript：Sonoma 上它的通知算「脚本编辑器」的，很多电脑上根本不弹，
/// 快捷键没权限时的提示（去开屏幕录制 / 辅助功能）就像「按了没反应」。
/// 确认不在通知上直接点 —— 横幅只提醒「有操作等你确认」，员工回到窗口里确认，确认闸门不变。
/// </summary>
public sealed class NotificationService
{
#pragma warning disable CS0067 // Mac 横幅还没有按钮和点击回调，事件暂时不会触发
    public event Action<string, ConfirmChoice>? ConfirmAnswered;
    public event Action<string>? OpenRequested;
#pragma warning restore CS0067

    public bool Available { get; } = OperatingSystem.IsMacOS();

    // 0 = 还不知道，1 = 员工允许了，2 = 用不了（没 bundle id / 没允许 / 出错）→ 用 osascript
    private volatile int _center;

    public NotificationService()
    {
        if (Available)
        {
            RequestAuthorization();
        }
    }

    /// <summary>启动时问一次通知权限（系统只在第一次弹框，之后直接回答上次的选择）。</summary>
    private void RequestAuthorization()
    {
        try
        {
            if (!NativeLibrary.TryLoad("/System/Library/Frameworks/UserNotifications.framework/UserNotifications", out _))
            {
                _center = 2;
                return;
            }
            var pool = ObjC.objc_autoreleasePoolPush();
            try
            {
                // 没有 bundle id（比如开发时 dotnet run）时 currentNotificationCenter 会直接抛 ObjC 异常把进程带走，先判
                var bundle = ObjC.Send(ObjC.Class("NSBundle"), ObjC.Sel("mainBundle"));
                var center = Center();
                if (ObjC.ToManaged(ObjC.Send(bundle, ObjC.Sel("bundleIdentifier"))) is not { Length: > 0 } || center == IntPtr.Zero)
                {
                    _center = 2;
                    return;
                }
                // 回调参数是 (BOOL granted, NSError *error)：BOOL 在寄存器里，只认最低一个字节
                var block = ObjCBlock.Create((granted, error) =>
                {
                    _center = (granted.ToInt64() & 0xFF) != 0 ? 1 : 2;
                    Log.Info(_center == 1 ? "系统通知：已允许" : "系统通知：员工没允许或拿不到，改用备用方式");
                });
                // UNAuthorizationOptionSound = 1<<1，Alert = 1<<2
                ObjC.SendUIntObj(center, ObjC.Sel("requestAuthorizationWithOptions:completionHandler:"), (nuint)((1 << 1) | (1 << 2)), block);
            }
            finally
            {
                ObjC.objc_autoreleasePoolPop(pool);
            }
        }
        catch (Exception ex)
        {
            _center = 2;
            Log.Warn("申请系统通知权限失败", ex);
        }
    }

    private static IntPtr Center()
    {
        var cls = ObjC.Class("UNUserNotificationCenter");
        return cls == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(cls, ObjC.Sel("currentNotificationCenter"));
    }

    /// <summary>用系统通知中心发一条；发不了返回 false。</summary>
    private bool ShowWithCenter(string title, string body)
    {
        if (_center != 1)
        {
            return false;
        }
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var center = Center();
            if (center == IntPtr.Zero)
            {
                return false;
            }
            var content = ObjC.Send(ObjC.Send(ObjC.Class("UNMutableNotificationContent"), ObjC.Sel("alloc")), ObjC.Sel("init"));
            ObjC.Send(content, ObjC.Sel("setTitle:"), ObjC.Str(title));
            ObjC.Send(content, ObjC.Sel("setBody:"), ObjC.Str(body));
            ObjC.Send(content, ObjC.Sel("setSound:"), ObjC.Send(ObjC.Class("UNNotificationSound"), ObjC.Sel("defaultSound")));
            var request = ObjC.Send(ObjC.Class("UNNotificationRequest"), ObjC.Sel("requestWithIdentifier:content:trigger:"),
                ObjC.Str(Guid.NewGuid().ToString("N")), content, IntPtr.Zero);
            ObjC.Send(content, ObjC.Sel("release"));
            var block = ObjCBlock.Create((error, _) =>
            {
                if (error != IntPtr.Zero)
                {
                    Log.Warn("系统通知发送失败：" + ObjC.ToManaged(ObjC.Send(error, ObjC.Sel("localizedDescription"))));
                }
            });
            ObjC.Send(center, ObjC.Sel("addNotificationRequest:withCompletionHandler:"), request, block);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("系统通知发送失败", ex);
            return false;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public void ShowNotice(string title, string body) => Show(title, body);

    public void ShowConfirm(PendingConfirm p) =>
        Show(NativeStrings.T("toast.appName"), NativeStrings.T("ball.waiting"));

    public void ShowFinished(RunFinishedInfo info)
    {
        var title = info.StopReason switch
        {
            null => NativeStrings.T("toast.failed"),
            AgentStopReason.Completed => NativeStrings.T("toast.done"),
            _ => NativeStrings.T("toast.paused"),
        };
        Show(title, info.Title.Length > 0 ? info.Title : NativeStrings.T("toast.appName"));
    }

    public void RemoveConfirm(string requestId) { }

    public void RemoveFinished(string conversationId) { }

    public void ClearAll() { }

    private void Show(string title, string body)
    {
        if (!Available)
        {
            return;
        }
        title = Clip(title, 60);
        body = Clip(body, 180);
        if (ShowWithCenter(title, body))
        {
            return;
        }
        try
        {
            // 文字放进参数（argv）里交给脚本，不拼进 AppleScript 源码，任务标题里有引号也不会变成脚本
            var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv\ndisplay notification (item 2 of argv) with title (item 1 of argv)\nend run");
            psi.ArgumentList.Add(title);
            psi.ArgumentList.Add(body);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("显示系统通知失败", ex);
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
