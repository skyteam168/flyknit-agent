using System;
using System.Diagnostics;
using Flyknit.Core.Settings;

namespace Flyknit.Client.Services;

/// <summary>
/// Mac 版锁屏运行：用系统自带的 caffeinate 挡住睡眠（-i）、需要时让屏幕亮着（-d），
/// 带 -w 本进程号：FlyknitBuddy 退出（哪怕是崩溃）caffeinate 也跟着退，不会把电脑一直挡着不睡。
/// 不要管理员权限，不改系统电源设置；IT 用 pmset -g assertions 能看到是谁在挡。
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    private readonly object _gate = new();
    private Process? _caffeinate;

    public AwakeRequest Current { get; private set; } = AwakeRequest.None;

    public void Set(AwakeRequest request)
    {
        lock (_gate)
        {
            if (request == Current)
            {
                return;
            }
            Stop();
            Current = request;
            if (!request.System && !request.Display)
            {
                return;
            }
            try
            {
                var psi = new ProcessStartInfo("/usr/bin/caffeinate") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(request.Display ? "-di" : "-i");
                psi.ArgumentList.Add("-w");
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                _caffeinate = Process.Start(psi);
            }
            catch (Exception ex)
            {
                Log.Warn("锁屏运行：caffeinate 启动失败", ex);
            }
        }
    }

    private void Stop()
    {
        try
        {
            if (_caffeinate is { HasExited: false } p)
            {
                p.Kill();
            }
        }
        catch (Exception)
        {
            // 已经退了
        }
        _caffeinate?.Dispose();
        _caffeinate = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Stop();
        }
    }
}
