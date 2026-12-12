using System;
using System.Diagnostics;
using Flyknit.Client.Bridge;
using Flyknit.Core.Agent;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版系统通知：先用系统自带的 osascript「display notification」弹横幅（不带按钮）。
/// 确认不在通知上直接点 —— 横幅只提醒「有操作等你确认」，员工回到窗口里确认，确认闸门不变。
/// 以后签名打包成 .app 再换成 UNUserNotificationCenter（带按钮、点通知回到任务）。
/// </summary>
public sealed class NotificationService
{
#pragma warning disable CS0067 // Mac 横幅还没有按钮和点击回调，事件暂时不会触发
    public event Action<string, ConfirmChoice>? ConfirmAnswered;
    public event Action<string>? OpenRequested;
#pragma warning restore CS0067

    public bool Available { get; } = OperatingSystem.IsMacOS();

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
        try
        {
            // 文字放进参数（argv）里交给脚本，不拼进 AppleScript 源码，任务标题里有引号也不会变成脚本
            var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv\ndisplay notification (item 2 of argv) with title (item 1 of argv)\nend run");
            psi.ArgumentList.Add(Clip(title, 60));
            psi.ArgumentList.Add(Clip(body, 180));
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("显示系统通知失败", ex);
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
