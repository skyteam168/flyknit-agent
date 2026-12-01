namespace Flyknit.Core.Desktop;

/// <summary>
/// 员工按实体 Esc 立刻停掉电脑操作（docs/computer-use.md 3.7）。
/// 宿主在提示条显示期间装一个低级键盘钩子，每个按键交给 <see cref="IsStop"/> 判断：
/// - 只认员工真的按下的 Esc：AI 自己用 SendInput 发的 Esc（desktop_key Esc 关对话框）带「注入」标记，不算；
/// - 员工在 FlyknitBuddy 自己的窗口里按 Esc（关弹窗、取消确认）不算，那是在用 FlyknitBuddy，不是要停 AI；
/// - 只看按下，不看松开（一次按键只停一次）。
/// Esc 照常传给当前窗口，不吞掉：钩子只是「听」，不改变员工的键盘。
/// </summary>
public static class DesktopEscape
{
    public const uint VkEscape = 0x1B;

    /// <summary>KBDLLHOOKSTRUCT.flags：LLKHF_INJECTED（SendInput 等程序发的）</summary>
    public const uint FlagInjected = 0x10;

    /// <summary>KBDLLHOOKSTRUCT.flags：LLKHF_LOWER_IL_INJECTED（低权限进程发的）</summary>
    public const uint FlagLowerIlInjected = 0x02;

    public static bool IsStop(uint vk, uint flags, bool keyDown, bool foregroundIsSelf) =>
        keyDown && vk == VkEscape && (flags & (FlagInjected | FlagLowerIlInjected)) == 0 && !foregroundIsSelf;
}

/// <summary>
/// 模拟键盘输入之前，当前的焦点情况（驱动从 Windows 读出来交给 <see cref="DesktopInputGuard"/> 判断）。
/// </summary>
/// <param name="ForegroundHandle">前台窗口句柄（0 = 读不到，比如锁屏、UAC 弹窗）。</param>
/// <param name="ForegroundProcessId">前台窗口所属进程。</param>
/// <param name="FocusedIsTarget">键盘焦点就在要填的那个控件上（或它里面）。</param>
/// <param name="FocusedIsPassword">键盘焦点在密码框上。</param>
public sealed record DesktopFocus(long ForegroundHandle, int ForegroundProcessId, bool FocusedIsTarget, bool FocusedIsPassword);

/// <summary>
/// 模拟键盘（SendInput）的字会打进「当前有焦点的地方」，不一定是 AI 以为的那个输入框：
/// 员工点了别的窗口、程序弹了个框、焦点跳到了密码框……字就打错地方了（甚至打进聊天软件发出去）。
/// 所以每次用模拟键盘前都核对一遍，对不上就不打，告诉 AI 重新读取。用控件接口直接设值（ValuePattern）不经过焦点，不用核对。
/// </summary>
public static class DesktopInputGuard
{
    /// <summary>填文字前：前台是目标程序、焦点就在目标输入框上、不是密码框。返回 null = 可以打；否则是给 AI 的说明。</summary>
    public static string? BeforeTyping(DesktopWindow target, DesktopFocus focus)
    {
        if (BeforeKeys(target, focus) is { } error)
        {
            return error;
        }
        if (focus.FocusedIsPassword)
        {
            return "焦点跳到了密码框上，没有输入（密码不能由 AI 填写）。请重新读取窗口";
        }
        if (!focus.FocusedIsTarget)
        {
            return "键盘焦点不在要填的输入框上（可能弹出了别的框，或员工点了别处），没有输入。请重新读取窗口后再填";
        }
        return null;
    }

    /// <summary>按键前：前台必须是目标程序（同一个程序弹出的对话框也算）。</summary>
    public static string? BeforeKeys(DesktopWindow target, DesktopFocus focus)
    {
        if (focus.ForegroundHandle == 0)
        {
            return "现在没有前台窗口（可能锁屏了，或弹出了系统权限确认框），没有输入。请员工处理后再继续";
        }
        if (focus.ForegroundProcessId != target.ProcessId)
        {
            return $"「{target.Title}」不在最前面（员工可能切到了别的窗口），为免打到别的程序里，没有输入。请重新读取窗口";
        }
        return null;
    }

    /// <summary>以管理员身份运行（权限比 FlyknitBuddy 高）的程序：Windows 不让低权限程序给它发键盘鼠标，读也常常读不全。</summary>
    public static string ElevatedMessage(DesktopWindow w) =>
        $"「{w.Title}」是以管理员身份运行的，权限比 FlyknitBuddy 高，Windows 不允许 AI 操作它。" +
        "请员工用普通方式重新打开这个程序（不要选「以管理员身份运行」），或者请 IT 处理";

    /// <summary>SendInput 只送达了一部分（被 Windows 拦下：目标权限更高、屏幕锁了、切到了安全桌面）。</summary>
    public const string InputBlocked = "键盘鼠标输入被 Windows 拦下了（目标程序权限更高、屏幕已锁定或弹出了系统确认框），操作可能只做了一半。请重新读取窗口确认";
}
