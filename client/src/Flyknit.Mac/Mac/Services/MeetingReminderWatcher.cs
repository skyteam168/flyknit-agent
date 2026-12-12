using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Flyknit.Core.Meetings;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版开会提醒：员工打开了才跑，每 10 秒问一次系统音频「哪些进程此刻在录音」
/// （macOS 14 起 Core Audio 的进程对象：kAudioHardwarePropertyProcessObjectList + kAudioProcessPropertyIsRunningInput），
/// 把这些进程的可执行文件路径交给 Core 的 <see cref="MeetingReminderGate"/> 认是不是会议软件。
/// 和 Windows 一样只看「谁在用麦克风」，不录音、不碰音频数据，也不用员工额外授权。
/// 14 以前的系统没有这个接口：打开了也不提醒，日志里写一句。
/// </summary>
public sealed unsafe class MeetingReminderWatcher : IDisposable
{
    private readonly Func<bool> _recording;
    private readonly Action<string> _remind;
    private readonly MeetingReminderGate _gate = new();
    private Timer? _timer;
    private int _busy;

    public MeetingReminderWatcher(Func<bool> recording, Action<string> remind)
    {
        _recording = recording;
        _remind = remind;
    }

    /// <summary>这台 Mac 能不能查「谁在用麦克风」。</summary>
    public static bool Supported => OperatingSystem.IsMacOSVersionAtLeast(14);

    public void SetEnabled(bool on)
    {
        if (on && _timer is null)
        {
            if (!Supported)
            {
                Log.Info("开会提醒：macOS 14 以前的系统查不到哪个程序在用麦克风，不提醒");
                return;
            }
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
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

    /// <summary>此刻在录音的进程的可执行文件路径。默认不含自己（自检时含自己，用来确认查得到）。</summary>
    public static List<string> InUse(bool includeSelf = false)
    {
        var result = new List<string>();
        var list = new PropertyAddress { Selector = ProcessObjectList, Scope = Global, Element = 0 };
        uint size = 0;
        if (AudioObjectGetPropertyDataSize(SystemObject, ref list, 0, IntPtr.Zero, ref size) != 0 || size == 0)
        {
            return result;
        }
        var ids = new uint[size / sizeof(uint)];
        fixed (uint* p = ids)
        {
            if (AudioObjectGetPropertyData(SystemObject, ref list, 0, IntPtr.Zero, ref size, p) != 0)
            {
                return result;
            }
        }
        var self = Environment.ProcessId;
        foreach (var id in ids.AsSpan(0, (int)(size / sizeof(uint))))
        {
            if (Read(id, IsRunningInput) == 0)
            {
                continue;
            }
            var pid = (int)Read(id, ProcessPid);
            if (pid <= 0 || (pid == self && !includeSelf))
            {
                continue;
            }
            if (PathOf(pid) is { } path)
            {
                result.Add(path);
            }
        }
        return result;
    }

    private static uint Read(uint objectId, uint selector)
    {
        var address = new PropertyAddress { Selector = selector, Scope = Global, Element = 0 };
        uint value = 0;
        uint size = sizeof(uint);
        return AudioObjectGetPropertyData(objectId, ref address, 0, IntPtr.Zero, ref size, &value) == 0 ? value : 0;
    }

    /// <summary>系统记的本进程可执行文件路径（和 InUse 里的同一种写法，自检比对用）。</summary>
    public static string? SelfPath => PathOf(Environment.ProcessId);

    private static string? PathOf(int pid)
    {
        var buffer = stackalloc byte[PathMax];
        var length = proc_pidpath(pid, buffer, PathMax);
        return length > 0 ? Encoding.UTF8.GetString(buffer, length) : null;
    }

    public void Dispose() => SetEnabled(false);

    private const uint SystemObject = 1;                 // kAudioObjectSystemObject
    private const uint Global = 0x676C6F62;              // 'glob'
    private const uint ProcessObjectList = 0x70727323;   // 'prs#'
    private const uint ProcessPid = 0x70706964;          // 'ppid'
    private const uint IsRunningInput = 0x70697269;      // 'piri'
    private const int PathMax = 4096;                    // PROC_PIDPATHINFO_MAXSIZE

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyDataSize(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier,
        ref uint dataSize);

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyData(uint objectId, ref PropertyAddress address, uint qualifierSize, IntPtr qualifier,
        ref uint dataSize, void* data);

    [DllImport("/usr/lib/libSystem.dylib")]
    private static extern int proc_pidpath(int pid, byte* buffer, uint size);
}
