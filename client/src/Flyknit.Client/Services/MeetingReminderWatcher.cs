using System;
using System.Collections.Generic;
using System.Threading;
using Flyknit.Core.Meetings;
using Microsoft.Win32;

namespace Flyknit.Client.Services;

/// <summary>
/// 开会提醒：员工打开了才跑，每 10 秒看一眼 Windows 记的「谁在用麦克风」（只读注册表，不碰音频），
/// 发现腾讯会议、钉钉、Teams 这类会议软件刚开始用麦克风，就通知一次。逻辑在 Core 的 <see cref="MeetingReminderGate"/>。
/// </summary>
public sealed class MeetingReminderWatcher : IDisposable
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    private readonly Func<bool> _recording;
    private readonly Action<string> _remind;
    private readonly MeetingReminderGate _gate = new();
    private System.Threading.Timer? _timer;
    private int _busy;

    public MeetingReminderWatcher(Func<bool> recording, Action<string> remind)
    {
        _recording = recording;
        _remind = remind;
    }

    public void SetEnabled(bool on)
    {
        if (on && _timer is null)
        {
            _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
            Log.Info("开会提醒已打开");
        }
        else if (!on && _timer is not null)
        {
            _timer.Dispose();
            _timer = null;
            Log.Info("开会提醒已关闭");
        }
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }
        try
        {
            var app = _gate.Observe(InUse(), DateTimeOffset.Now, _recording());
            if (app is not null)
            {
                _remind(app);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("开会提醒检查失败：" + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>此刻在用麦克风的项（NonPackaged 下的路径键 + 商店包名）</summary>
    private static List<string> InUse()
    {
        var result = new List<string>();
        using var root = Registry.CurrentUser.OpenSubKey(Root);
        if (root is null)
        {
            return result;
        }
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(name);
            if (key is null)
            {
                continue;
            }
            if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var app in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(app);
                    if (sub is not null && Using(sub))
                    {
                        result.Add(app);
                    }
                }
            }
            else if (Using(key))
            {
                result.Add(name);
            }
        }
        return result;
    }

    private static bool Using(RegistryKey key) =>
        key.GetValue("LastUsedTimeStart") is long start && start > 0 && key.GetValue("LastUsedTimeStop") is long stop && stop == 0;

    public void Dispose() => SetEnabled(false);
}
