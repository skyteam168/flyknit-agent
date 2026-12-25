using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flyknit.Client.Windows;

/// <summary>
/// 电脑操作期间「员工一动鼠标就停」（docs/computer-use.md 3.8）：提示条显示时装一个低级鼠标钩子，收起时卸掉。
/// 判断规则在 Core 的 <see cref="Flyknit.Core.Desktop.DesktopTakeover"/>（AI 自己发的、在 FlyknitBuddy 窗口上的、AI 刚动完的都不算）。
/// 钩子只听不拦：鼠标照常能用。回调里只做最少的事，停止任务交给界面线程稍后做（低级钩子回调超时 Windows 会把钩子摘掉）。
/// </summary>
internal sealed class MouseTakeoverHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const uint LlmhfInjected = 0x01;
    private const uint LlmhfLowerIlInjected = 0x02;

    /// <summary>(dx, dy, 程序发的, 在自己窗口上) → 要不要停；按键时 dx = dy = NaN。</summary>
    private readonly Func<double, double, bool, bool, bool> _judge;
    private readonly Action _onTakeover;
    private readonly HookProc _proc; // 留着引用，免得委托被回收后 Windows 调到野指针
    private IntPtr _hook;
    private POINT? _last;
    private bool _fired;

    public MouseTakeoverHook(Func<double, double, bool, bool, bool> judge, Action onTakeover)
    {
        _judge = judge;
        _onTakeover = onTakeover;
        _proc = Callback;
    }

    public void Start()
    {
        if (_hook != IntPtr.Zero)
        {
            return;
        }
        _last = null;
        _fired = false;
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WhMouseLl, _proc, GetModuleHandle(module?.ModuleName), 0);
        if (_hook == IntPtr.Zero)
        {
            // 装不上（极少见）：Esc 和提示条上的「停止」照常能用
            Services.Log.Error($"电脑操作：鼠标接管钩子装不上（错误 {Marshal.GetLastWin32Error()}），员工动鼠标不会自动停");
        }
    }

    public void Stop()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    public void Dispose() => Stop();

    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_fired)
        {
            try
            {
                var msg = wParam.ToInt32();
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var injected = (info.Flags & (LlmhfInjected | LlmhfLowerIlInjected)) != 0;
                bool stop;
                if (msg == WmMouseMove)
                {
                    var last = _last;
                    _last = info.Pt;
                    stop = last is { } p && _judge(info.Pt.X - p.X, info.Pt.Y - p.Y, injected, OverSelf(info.Pt));
                }
                else if (msg is WmLButtonDown or WmRButtonDown or WmMButtonDown)
                {
                    stop = _judge(double.NaN, double.NaN, injected, OverSelf(info.Pt));
                }
                else
                {
                    stop = false;
                }
                if (stop)
                {
                    _fired = true; // 一次就够：剩下的交给界面线程，不在钩子回调里做事
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(_onTakeover);
                }
            }
            catch (Exception)
            {
                // 钩子回调里不能抛：出错就当没动
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static bool OverSelf(POINT pt)
    {
        var hit = WindowFromPoint(pt);
        if (hit == IntPtr.Zero)
        {
            return false;
        }
        GetWindowThreadProcessId(hit, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
