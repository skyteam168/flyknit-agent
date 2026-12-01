using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Flyknit.Core.Desktop;

namespace Flyknit.Client.Windows;

/// <summary>
/// 电脑操作期间「员工按实体 Esc 就停」（docs/computer-use.md 3.7）：提示条显示时装一个低级键盘钩子，收起时卸掉。
/// 判断规则在 Core 的 <see cref="DesktopEscape"/>（AI 自己发的 Esc、在 FlyknitBuddy 窗口里按的 Esc 都不算）。
/// 钩子只听不拦：Esc 照常传给当前窗口。必须在界面线程（有消息循环的线程）上装，回调里只做最少的事，
/// 停止任务交给界面线程稍后做（低级钩子回调超时 Windows 会把钩子摘掉）。
/// </summary>
internal sealed class EscapeStopHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;

    private readonly Action _onStop;
    private readonly HookProc _proc; // 留着引用，免得委托被回收后 Windows 调到野指针
    private IntPtr _hook;

    public EscapeStopHook(Action onStop)
    {
        _onStop = onStop;
        _proc = Callback;
    }

    public bool Active => _hook != IntPtr.Zero;

    public void Start()
    {
        if (_hook != IntPtr.Zero)
        {
            return;
        }
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(module?.ModuleName), 0);
        if (_hook == IntPtr.Zero)
        {
            // 装不上（极少见）：提示条上的「停止」按钮照常能用
            Services.Log.Error($"电脑操作：Esc 停止钩子装不上（错误 {Marshal.GetLastWin32Error()}），只能用提示条上的「停止」");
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
        if (code >= 0)
        {
            var msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var fg = GetForegroundWindow();
            uint pid = 0;
            if (fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out pid);
            }
            if (DesktopEscape.IsStop(info.VkCode, info.Flags, msg is WmKeyDown or WmSysKeyDown, pid == (uint)Environment.ProcessId))
            {
                // 不在钩子回调里做事：交给界面线程
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(_onStop);
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
