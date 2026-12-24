using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Flyknit.Core.Desktop;

namespace Flyknit.Client.Services;

/// <summary>
/// 电脑操作的 Windows 驱动：用系统自带的 UI Automation（读屏软件用的「无障碍树」）读控件、点控件，不截图、不需要视觉模型。
/// - 读：控件视图树，限深度、个数、耗时；看不见的（滚出去的、折叠的）不读；密码框的值不读；
/// - 点：优先用控件自己的操作接口（Invoke / Toggle / 选中 / 展开），没有才把鼠标移过去点；
/// - 填：有 Value 接口就直接设值，没有就聚焦后全选再逐字输入（Unicode，不受输入法影响）；
/// - 操作后等一下再重读；同一个程序弹出了新窗口（对话框）就改读新窗口。
/// 能不能操作由 Core 的 DesktopRisk 先判，这里只负责做（但密码框在这里也再拦一次）。
/// 模拟键盘鼠标（SendInput）之前按 Core 的 DesktopInputGuard 核对前台窗口和焦点，对不上就不发（字会打错地方）；
/// 以管理员身份运行的程序（权限比我们高）Windows 不让发输入，列窗口时就标出来，不去试。
/// 每个对话一个实例（编号只对这个对话上次读到的内容有效）。UIA 调用都在后台线程做，不占界面线程。
/// </summary>
public sealed partial class UiaDesktopDriver : IDesktopDriver
{
    private const int MaxIndexed = 300;
    private const int MaxTexts = 150;
    private const int MaxDepth = 25;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(4);

    private readonly Action<DesktopWindow> _onAction;
    private readonly object _gate = new();
    private Dictionary<int, AutomationElement> _map = new();

    /// <param name="onAction">每次读、点、填之前调用（宿主用它显示「AI 正在操作」提示条）。</param>
    private readonly Action<int, int, string, string>? _onPoint;

    /// <param name="onAction">AI 要操作某个窗口了（显示顶部提示条）。</param>
    /// <param name="onPoint">AI 鼠标：动手前滑到控件上（屏幕物理像素 x、y，click / type，控件名）。</param>
    public UiaDesktopDriver(Action<DesktopWindow> onAction, Action<int, int, string, string>? onPoint = null)
    {
        _onAction = onAction;
        _onPoint = onPoint;
    }

    public DesktopSnapshot? Last { get; private set; }

    public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.Run(() => (IReadOnlyList<DesktopWindow>)ListWindows(), ct);

    private static List<DesktopWindow> ListWindows()
    {
        var self = Environment.ProcessId;
        var list = new List<DesktopWindow>();
        var elevated = new Dictionary<int, bool>();
        var children = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement w in children)
        {
            try
            {
                var c = w.Current;
                if (c.NativeWindowHandle == 0 || c.ProcessId == self || c.IsOffscreen || string.IsNullOrWhiteSpace(c.Name))
                {
                    continue;
                }
                if (!elevated.TryGetValue(c.ProcessId, out var high))
                {
                    elevated[c.ProcessId] = high = Integrity.HigherThanSelf(c.ProcessId);
                }
                list.Add(new DesktopWindow(c.NativeWindowHandle, c.Name, ProcessName(c.ProcessId), c.ProcessId, high));
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                // 窗口刚好关了
            }
        }
        return list;
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "";
        }
    }

    public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.Run(() =>
    {
        if (handle == 0 && Last is not null)
        {
            handle = Last.Window.Handle;
        }
        var window = ListWindows().FirstOrDefault(w => w.Handle == handle);
        if (window is null)
        {
            return DesktopActionResult.Fail($"找不到句柄为 {handle} 的窗口（可能已经关了），请用 desktop_windows 重新查看");
        }
        if (window.Elevated)
        {
            return DesktopActionResult.Fail(DesktopInputGuard.ElevatedMessage(window));
        }
        _onAction(window);
        return Snapshot(window);
    }, ct);

    public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Act(index, "click", (el, window) =>
    {
        Foreground(window.Handle);
        if (TryPattern<InvokePattern>(el, InvokePattern.Pattern, out var invoke))
        {
            invoke.Invoke();
        }
        else if (TryPattern<TogglePattern>(el, TogglePattern.Pattern, out var toggle))
        {
            toggle.Toggle();
        }
        else if (TryPattern<SelectionItemPattern>(el, SelectionItemPattern.Pattern, out var select))
        {
            select.Select();
        }
        else if (TryPattern<ExpandCollapsePattern>(el, ExpandCollapsePattern.Pattern, out var expand))
        {
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
            {
                expand.Collapse();
            }
            else
            {
                expand.Expand();
            }
        }
        else
        {
            // 没有控件接口，只能真的移鼠标去点：前台得是目标程序，鼠标落点也得在目标程序上（没被别的窗口挡住）
            if (FocusNow(null) is var focus && DesktopInputGuard.BeforeKeys(window, focus) is { } notFront)
            {
                return notFront;
            }
            return MouseClick(el, window) switch
            {
                ClickOutcome.Done => null,
                ClickOutcome.Covered => "要点的位置被别的窗口挡住了，没有点。请员工把挡住的窗口挪开，或重新读取",
                ClickOutcome.Blocked => DesktopInputGuard.InputBlocked,
                _ => "这个控件点不了（没有可点击的位置，可能被挡住或在屏幕外），可以先滚动或重新读取",
            };
        }
        return null;
    }, ct);

    public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Act(index, "type", (el, window) =>
    {
        if (el.Current.IsPassword)
        {
            return "密码框不能由 AI 填写";
        }
        Foreground(window.Handle);
        if (TryPattern<ValuePattern>(el, ValuePattern.Pattern, out var value) && !value.Current.IsReadOnly)
        {
            value.SetValue(text);
        }
        else
        {
            if (!el.Current.IsKeyboardFocusable)
            {
                return "这个控件不能输入文字";
            }
            el.SetFocus();
            Thread.Sleep(80);
            // 全选、打字都是模拟键盘：打之前核对焦点，打的过程中每一小段再核对一次（员工可能中途点了别处）
            if (DesktopInputGuard.BeforeTyping(window, FocusNow(el)) is { } wrong)
            {
                return wrong;
            }
            if (!Keyboard.Press(new DesktopKeys.Combo(true, false, false, "A")))
            {
                return DesktopInputGuard.InputBlocked;
            }
            foreach (var chunk in Chunks(text, 24))
            {
                ct.ThrowIfCancellationRequested();
                if (DesktopInputGuard.BeforeTyping(window, FocusNow(el)) is { } moved)
                {
                    return moved;
                }
                if (!Keyboard.Text(chunk))
                {
                    return DesktopInputGuard.InputBlocked;
                }
            }
        }
        if (submit)
        {
            ct.ThrowIfCancellationRequested();
            el.SetFocus();
            Thread.Sleep(60);
            if (DesktopInputGuard.BeforeTyping(window, FocusNow(el)) is { } wrong)
            {
                return "已填写，但没有按回车：" + wrong;
            }
            if (!Keyboard.Press(new DesktopKeys.Combo(false, false, false, "Enter")))
            {
                return DesktopInputGuard.InputBlocked;
            }
        }
        return null;
    }, ct);

    /// <summary>
    /// 密码保管箱代填（docs/password-vault.md）：再核对一次程序名和框的类型；密码不记日志、不进错误信息。
    /// </summary>
    public Task<DesktopActionResult> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> apps, CancellationToken ct) => Act(index, "type", (el, window) =>
    {
        if (!apps.Any(a => string.Equals(DesktopRisk.Normalize(a), DesktopRisk.Normalize(window.Process), StringComparison.OrdinalIgnoreCase)))
        {
            return "这个窗口不是保存账号时登记的程序，没有代填";
        }
        if (el.Current.IsPassword != password)
        {
            return password ? "这个控件不是密码框，没有代填" : "这是密码框，用户名不能填到这里";
        }
        Foreground(window.Handle);
        if (TryPattern<ValuePattern>(el, ValuePattern.Pattern, out var value) && !value.Current.IsReadOnly)
        {
            try
            {
                value.SetValue(secret);
                return null;
            }
            catch (InvalidOperationException)
            {
                // 有的密码框不接受 SetValue：改用键盘
            }
        }
        if (!el.Current.IsKeyboardFocusable)
        {
            return "这个控件不能输入文字";
        }
        el.SetFocus();
        Thread.Sleep(80);
        if (DesktopInputGuard.BeforeTyping(window, FocusNow(el)) is { } wrong)
        {
            return wrong;
        }
        if (!Keyboard.Press(new DesktopKeys.Combo(true, false, false, "A")))
        {
            return DesktopInputGuard.InputBlocked;
        }
        foreach (var chunk in Chunks(secret, 24))
        {
            ct.ThrowIfCancellationRequested();
            // 焦点被员工点走了就停：密码不能打进别的窗口
            if (DesktopInputGuard.BeforeTyping(window, FocusNow(el)) is { } moved)
            {
                return moved;
            }
            if (!Keyboard.Text(chunk))
            {
                return DesktopInputGuard.InputBlocked;
            }
        }
        return null;
    }, ct);

    private static IEnumerable<string> Chunks(string text, int size)
    {
        text = text.Replace("\r\n", "\n");
        var i = 0;
        while (i < text.Length)
        {
            var len = Math.Min(size, text.Length - i);
            // 不把代理对（生僻字、表情）拆到两段里
            if (i + len < text.Length && char.IsHighSurrogate(text[i + len - 1]))
            {
                len--;
            }
            yield return text.Substring(i, len);
            i += len;
        }
    }

    public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        _onAction(Last.Window);
        if (!Foreground(Last.Window.Handle))
        {
            return DesktopActionResult.Fail("没能切到这个窗口（可能已经关了或被别的窗口挡住），请重新读取", Last);
        }
        ct.ThrowIfCancellationRequested();
        if (DesktopInputGuard.BeforeKeys(Last.Window, FocusNow(null)) is { } notFront)
        {
            return DesktopActionResult.Fail(notFront, Last);
        }
        if (!Keyboard.Press(keys))
        {
            return DesktopActionResult.Fail(DesktopInputGuard.InputBlocked, Last);
        }
        return After(Last.Window);
    }, ct);

    public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        _onAction(Last.Window);
        AutomationElement? target;
        lock (_gate)
        {
            target = index > 0 && _map.TryGetValue(index, out var el) ? el : SafeFromHandle(Last.Window.Handle);
        }
        if (target is null)
        {
            return DesktopActionResult.Fail("找不到要滚动的控件，请重新读取", Last);
        }
        // 往上找能滚动的容器
        var walker = TreeWalker.ControlViewWalker;
        for (var e = target; e is not null; e = SafeParent(walker, e))
        {
            if (TryPattern<ScrollPattern>(e, ScrollPattern.Pattern, out var scroll))
            {
                var vertical = direction is "up" or "down";
                var step = direction is "up" or "left" ? ScrollAmount.LargeDecrement : ScrollAmount.LargeIncrement;
                for (var i = 0; i < amount; i++)
                {
                    if (vertical && scroll.Current.VerticallyScrollable)
                    {
                        scroll.ScrollVertical(step);
                    }
                    else if (!vertical && scroll.Current.HorizontallyScrollable)
                    {
                        scroll.ScrollHorizontal(step);
                    }
                }
                return After(Last.Window);
            }
        }
        // 没有滚动接口：鼠标移到上面滚滚轮（模拟鼠标，先核对前台）
        Foreground(Last.Window.Handle);
        if (DesktopInputGuard.BeforeKeys(Last.Window, FocusNow(null)) is { } notFront)
        {
            return DesktopActionResult.Fail(notFront, Last);
        }
        if (!Mouse.Wheel(target, direction, amount))
        {
            return DesktopActionResult.Fail("这里滚动不了", Last);
        }
        return After(Last.Window);
    }, ct);

    /// <summary>「指给我看」：AI 鼠标指到控件上并停在那里，不点、不填、不切前台、不发任何输入。</summary>
    public Task<DesktopActionResult> PointAsync(int index, string text, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        if (_onPoint is null)
        {
            return DesktopActionResult.Fail("这台电脑还不能「指给你看」");
        }
        AutomationElement? el;
        lock (_gate)
        {
            _map.TryGetValue(index, out el);
        }
        if (el is null)
        {
            return DesktopActionResult.Fail($"找不到编号 [{index}] 的控件，请重新读取窗口", Last);
        }
        _onAction(Last.Window);
        ct.ThrowIfCancellationRequested();
        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Width) || r.Width < 1 || r.Height < 1 || el.Current.IsOffscreen)
            {
                return DesktopActionResult.Fail($"[{index}] 现在不在屏幕上（可能要先滚动到它，或者窗口被最小化了），可以先请员工滚动或把窗口打开", Last);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return DesktopActionResult.Fail("界面可能变了，请重新读取窗口", Last);
        }
        PointAt(el, "guide", text);
        return DesktopActionResult.Done(Last);
    }, ct);

    private Task<DesktopActionResult> Act(int index, string verb, Func<AutomationElement, DesktopWindow, string?> action, CancellationToken ct) => Task.Run(() =>
    {
        if (Last is null)
        {
            return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取");
        }
        AutomationElement? el;
        lock (_gate)
        {
            _map.TryGetValue(index, out el);
        }
        if (el is null)
        {
            return DesktopActionResult.Fail($"找不到编号 [{index}] 的控件，请重新读取窗口", Last);
        }
        _onAction(Last.Window);
        ct.ThrowIfCancellationRequested(); // 员工按了 Esc / 点了停止：提示条出来之后、动手之前再看一眼
        try
        {
            if (!el.Current.IsEnabled)
            {
                return DesktopActionResult.Fail($"[{index}] 现在不可用（灰色），可能要先完成前面的步骤", Last);
            }
            PointAt(el, verb);
            ct.ThrowIfCancellationRequested();
            if (action(el, Last.Window) is { } error)
            {
                return DesktopActionResult.Fail(error, Last);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or ElementNotEnabledException)
        {
            return DesktopActionResult.Fail($"操作没成功（界面可能变了）：{ex.Message}。请重新读取窗口", Last);
        }
        return After(Last.Window);
    }, ct);

    /// <summary>AI 鼠标滑到控件上，等它到位（约 0.35 秒）再动手。只是显示，出错不影响操作。</summary>
    private void PointAt(AutomationElement el, string verb, string? label = null)
    {
        if (_onPoint is null)
        {
            return;
        }
        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Width) || r.Width < 1 || r.Height < 1)
            {
                return;
            }
            // 按钮点中间；输入框指在左边一点（像人去点输入框那样）
            var x = verb == "type" ? r.Left + Math.Min(r.Width / 2, 24) : r.Left + r.Width / 2;
            _onPoint((int)x, (int)(r.Top + r.Height / 2), verb, label ?? el.Current.Name ?? "");
            Thread.Sleep(380);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>操作后等界面反应，再读：同一个程序弹出了新窗口（对话框）就读新窗口。</summary>
    private DesktopActionResult After(DesktopWindow window)
    {
        Thread.Sleep(450);
        var fg = (long)GetForegroundWindow();
        var windows = ListWindows();
        var next = fg != 0 && fg != window.Handle ? windows.FirstOrDefault(w => w.Handle == fg && w.ProcessId == window.ProcessId) : null;
        if (next is not null)
        {
            return Snapshot(next);
        }
        if (windows.All(w => w.Handle != window.Handle))
        {
            var sibling = windows.FirstOrDefault(w => w.ProcessId == window.ProcessId);
            return sibling is null
                ? DesktopActionResult.Done(null)
                : Snapshot(sibling);
        }
        return Snapshot(window);
    }

    private DesktopActionResult Snapshot(DesktopWindow window)
    {
        var root = SafeFromHandle(window.Handle);
        if (root is null)
        {
            return DesktopActionResult.Fail("这个窗口读不了（可能已经关了，或是用管理员权限运行的程序）");
        }
        var elements = new List<DesktopElement>();
        var map = new Dictionary<int, AutomationElement>();
        var watch = Stopwatch.StartNew();
        var truncated = false;
        var texts = 0;
        var walker = TreeWalker.ControlViewWalker;

        void Walk(AutomationElement parent, int depth)
        {
            if (depth > MaxDepth)
            {
                return;
            }
            for (var child = SafeFirstChild(walker, parent); child is not null; child = SafeNext(walker, child))
            {
                if (map.Count >= MaxIndexed || watch.Elapsed > ReadBudget)
                {
                    truncated = true;
                    return;
                }
                AutomationElement.AutomationElementInformation c;
                try
                {
                    c = child.Current;
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
                {
                    continue;
                }
                if (c.IsOffscreen)
                {
                    continue; // 滚出去、折叠起来的：连同子控件都不读
                }
                var role = Role(child, c.ControlType);
                var name = (c.Name ?? "").Trim();
                if (role is not null)
                {
                    var index = map.Count + 1;
                    map[index] = child;
                    elements.Add(new DesktopElement
                    {
                        Index = index,
                        Role = role,
                        Name = name.Length > 0 ? name : (c.HelpText ?? "").Trim(),
                        Value = c.IsPassword ? "" : ValueOf(child),
                        Enabled = c.IsEnabled,
                        IsPassword = c.IsPassword,
                        Checked = CheckedOf(child),
                        Depth = depth,
                    });
                }
                else if (c.ControlType == ControlType.Text && name.Length > 0)
                {
                    if (texts++ < MaxTexts)
                    {
                        elements.Add(new DesktopElement { Index = 0, Role = "text", Name = name, Depth = depth });
                    }
                    else
                    {
                        truncated = true;
                    }
                }
                // 表格、列表、树、菜单的子项也要读；按钮、输入框里面一般没有要操作的东西
                if (role is null or "combobox" or "tree_item" or "menu_item" or "tab" or "split_button" or "cell")
                {
                    Walk(child, depth + 1);
                }
            }
        }

        try
        {
            Walk(root, 0);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
        {
            truncated = true;
        }
        var snap = new DesktopSnapshot(window, elements, truncated);
        lock (_gate)
        {
            _map = map;
            Last = snap;
        }
        return DesktopActionResult.Done(snap);
    }

    /// <summary>能操作的控件类型 → 角色；null = 不编号（纯文字、容器）。</summary>
    private static string? Role(AutomationElement el, ControlType t)
    {
        if (t == ControlType.Button) return "button";
        if (t == ControlType.Edit) return "edit";
        if (t == ControlType.CheckBox) return "checkbox";
        if (t == ControlType.RadioButton) return "radio";
        if (t == ControlType.ComboBox) return "combobox";
        if (t == ControlType.ListItem) return "list_item";
        if (t == ControlType.MenuItem) return "menu_item";
        if (t == ControlType.TabItem) return "tab";
        if (t == ControlType.TreeItem) return "tree_item";
        if (t == ControlType.DataItem) return "cell";
        if (t == ControlType.Hyperlink) return "link";
        if (t == ControlType.SplitButton) return "split_button";
        if (t == ControlType.Spinner) return "spinner";
        if (t == ControlType.Slider) return "slider";
        if (t == ControlType.Document && Has(el, ValuePattern.Pattern)) return "document";
        // 自绘控件：能 Invoke 的当按钮
        if ((t == ControlType.Custom || t == ControlType.Pane || t == ControlType.Image) && Has(el, InvokePattern.Pattern)) return "button";
        return null;
    }

    private static bool Has(AutomationElement el, AutomationPattern pattern)
    {
        try
        {
            return el.TryGetCurrentPattern(pattern, out _);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
        {
            return false;
        }
    }

    private static bool TryPattern<T>(AutomationElement el, AutomationPattern pattern, out T value) where T : class
    {
        value = null!;
        try
        {
            if (el.TryGetCurrentPattern(pattern, out var p) && p is T t)
            {
                value = t;
                return true;
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
        {
        }
        return false;
    }

    private static string ValueOf(AutomationElement el)
    {
        if (TryPattern<ValuePattern>(el, ValuePattern.Pattern, out var v))
        {
            try
            {
                var s = v.Current.Value ?? "";
                return s.Length > 200 ? s[..200] + "…" : s;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
            {
            }
        }
        if (TryPattern<SelectionPattern>(el, SelectionPattern.Pattern, out var sel))
        {
            try
            {
                return string.Join("、", sel.Current.GetSelection().Cast<AutomationElement>().Select(x => x.Current.Name).Take(5));
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
            {
            }
        }
        return "";
    }

    private static bool? CheckedOf(AutomationElement el)
    {
        if (TryPattern<TogglePattern>(el, TogglePattern.Pattern, out var t))
        {
            try
            {
                return t.Current.ToggleState == ToggleState.On;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
            {
            }
        }
        if (TryPattern<SelectionItemPattern>(el, SelectionItemPattern.Pattern, out var s) && el.Current.ControlType == ControlType.RadioButton)
        {
            try
            {
                return s.Current.IsSelected;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
            {
            }
        }
        return null;
    }

    private static AutomationElement? SafeFromHandle(long handle)
    {
        try
        {
            return AutomationElement.FromHandle(new IntPtr(handle));
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or ArgumentException or COMException)
        {
            return null;
        }
    }

    private static AutomationElement? SafeFirstChild(TreeWalker w, AutomationElement e)
    {
        try { return w.GetFirstChild(e); }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException) { return null; }
    }

    private static AutomationElement? SafeNext(TreeWalker w, AutomationElement e)
    {
        try { return w.GetNextSibling(e); }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException) { return null; }
    }

    private static AutomationElement? SafeParent(TreeWalker w, AutomationElement e)
    {
        try
        {
            var p = w.GetParent(e);
            return p == AutomationElement.RootElement ? null : p;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException) { return null; }
    }

    private enum ClickOutcome { NoPoint, Covered, Blocked, Done }

    private static ClickOutcome MouseClick(AutomationElement el, DesktopWindow window)
    {
        try
        {
            if (!el.TryGetClickablePoint(out var pt))
            {
                var r = el.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Height <= 0)
                {
                    return ClickOutcome.NoPoint;
                }
                pt = new System.Windows.Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
            }
            // 落点上的是不是目标程序（被别的窗口盖住时，点下去就点到别人身上了）
            var hit = WindowFromPoint(new POINT { X = (int)pt.X, Y = (int)pt.Y });
            GetWindowThreadProcessId(hit, out var hitPid);
            if (hit == IntPtr.Zero || hitPid != window.ProcessId)
            {
                return ClickOutcome.Covered;
            }
            return Mouse.Click((int)pt.X, (int)pt.Y) ? ClickOutcome.Done : ClickOutcome.Blocked;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or NoClickablePointException)
        {
            return ClickOutcome.NoPoint;
        }
    }

    /// <summary>
    /// 现在的前台窗口和键盘焦点（给 DesktopInputGuard 判断）。target 为 null 时只看前台。
    /// 焦点「在目标上」= 焦点控件就是它，或在它里面（组合框里的编辑框、表格单元格里的编辑器）。
    /// </summary>
    private static DesktopFocus FocusNow(AutomationElement? target)
    {
        var fg = GetForegroundWindow();
        var pid = 0u;
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out pid);
        }
        if (target is null)
        {
            return new DesktopFocus((long)fg, (int)pid, false, false);
        }
        var onTarget = false;
        var password = false;
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is not null)
            {
                password = focused.Current.IsPassword;
                var walker = TreeWalker.ControlViewWalker;
                for (var e = focused; e is not null && !onTarget; e = SafeParent(walker, e))
                {
                    onTarget = Automation.Compare(e, target);
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
        {
            // 读不到焦点：按「不在目标上」处理（宁可不打）
        }
        return new DesktopFocus((long)fg, (int)pid, onTarget, password);
    }

    private static bool Foreground(long handle)
    {
        var h = new IntPtr(handle);
        if (IsIconic(h))
        {
            ShowWindow(h, 9); // SW_RESTORE
        }
        SetForegroundWindow(h);
        Thread.Sleep(60);
        return GetForegroundWindow() == h;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// 进程的完整性级别（UIPI）：以管理员身份运行的程序是「高」，普通程序是「中」。低的不能给高的发键盘鼠标。
    /// 同一个员工的普通程序都查得到令牌；查令牌被拒（而我们自己不是高）基本就是管理员程序，也算「高」。
    /// </summary>
    private static class Integrity
    {
        private const int High = 0x3000;
        private static readonly int Self = LevelOf(Environment.ProcessId).Level ?? 0x2000; // 查不到自己就按「中」

        public static bool HigherThanSelf(int pid)
        {
            var (level, denied) = LevelOf(pid);
            return level is { } l ? l > Self : denied && Self < High;
        }

        /// <summary>（级别，查询是否被拒绝）。级别 0x2000 = 中，0x3000 = 高（管理员），0x4000 = 系统。</summary>
        private static (int? Level, bool Denied) LevelOf(int pid)
        {
            var process = OpenProcess(0x1000, false, (uint)pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (process == IntPtr.Zero)
            {
                return (null, Marshal.GetLastWin32Error() == 5);
            }
            try
            {
                if (!OpenProcessToken(process, 0x0008, out var token)) // TOKEN_QUERY
                {
                    return (null, Marshal.GetLastWin32Error() == 5);
                }
                try
                {
                    GetTokenInformation(token, 25, IntPtr.Zero, 0, out var size); // TokenIntegrityLevel
                    if (size == 0)
                    {
                        return (null, false);
                    }
                    var buffer = Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if (!GetTokenInformation(token, 25, buffer, size, out _))
                        {
                            return (null, false);
                        }
                        var sid = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                        var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                        return (count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1))), false);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
                finally
                {
                    CloseHandle(token);
                }
            }
            finally
            {
                CloseHandle(process);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, uint length, out uint returned);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    }

    /// <summary>SendInput 键盘：组合键、Unicode 文字。</summary>
    private static class Keyboard
    {
        private static readonly Dictionary<string, ushort> Vk = new(StringComparer.Ordinal)
        {
            ["Enter"] = 0x0D, ["Tab"] = 0x09, ["Esc"] = 0x1B, ["Space"] = 0x20, ["Backspace"] = 0x08, ["Delete"] = 0x2E,
            ["Up"] = 0x26, ["Down"] = 0x28, ["Left"] = 0x25, ["Right"] = 0x27, ["Home"] = 0x24, ["End"] = 0x23,
            ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        };

        private static ushort Code(string key)
        {
            if (Vk.TryGetValue(key, out var v))
            {
                return v;
            }
            if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 12)
            {
                return (ushort)(0x70 + f - 1);
            }
            return key.Length == 1 ? (ushort)char.ToUpperInvariant(key[0]) : (ushort)0;
        }

        /// <summary>返回 false = Windows 没把全部按键送出去（被拦下了）。</summary>
        public static bool Press(DesktopKeys.Combo combo)
        {
            var inputs = new List<Native.INPUT>();
            var mods = new List<ushort>();
            if (combo.Ctrl) mods.Add(0x11);
            if (combo.Shift) mods.Add(0x10);
            if (combo.Alt) mods.Add(0x12);
            foreach (var m in mods) inputs.Add(Native.Key(m, false));
            var key = Code(combo.Key);
            if (key == 0)
            {
                return true;
            }
            inputs.Add(Native.Key(key, false));
            inputs.Add(Native.Key(key, true));
            for (var i = mods.Count - 1; i >= 0; i--) inputs.Add(Native.Key(mods[i], true));
            var ok = Native.Send(inputs);
            Thread.Sleep(60);
            return ok;
        }

        public static bool Text(string text)
        {
            var inputs = new List<Native.INPUT>();
            foreach (var ch in text.Replace("\r\n", "\n"))
            {
                if (ch == '\n')
                {
                    inputs.Add(Native.Key(0x0D, false));
                    inputs.Add(Native.Key(0x0D, true));
                    continue;
                }
                inputs.Add(Native.Unicode(ch, false));
                inputs.Add(Native.Unicode(ch, true));
            }
            var ok = Native.Send(inputs);
            Thread.Sleep(60);
            return ok;
        }
    }

    private static class Mouse
    {
        public static bool Click(int x, int y)
        {
            Native.SetCursorPos(x, y);
            Thread.Sleep(40);
            var ok = Native.Send(new List<Native.INPUT> { Native.MouseButton(0x0002), Native.MouseButton(0x0004) }); // LEFTDOWN / LEFTUP
            Thread.Sleep(60);
            return ok;
        }

        public static bool Wheel(AutomationElement el, string direction, int amount)
        {
            try
            {
                var r = el.Current.BoundingRectangle;
                if (r.IsEmpty)
                {
                    return false;
                }
                Native.SetCursorPos((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
                var vertical = direction is "up" or "down";
                var delta = (direction is "up" or "right" ? 120 : -120) * 3;
                for (var i = 0; i < amount; i++)
                {
                    if (!Native.Send(new List<Native.INPUT> { Native.MouseWheel(delta, vertical) }))
                    {
                        return false;
                    }
                    Thread.Sleep(80);
                }
                return true;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
            {
                return false;
            }
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint Type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT Mi;
            [FieldOffset(0)] public KEYBDINPUT Ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int Dx;
            public int Dy;
            public int MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort Vk;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        private const uint InputMouse = 0;
        private const uint InputKeyboard = 1;
        private const uint KeyUp = 0x0002;
        private const uint KeyUnicode = 0x0004;

        public static INPUT Key(ushort vk, bool up) => new()
        {
            Type = InputKeyboard,
            U = new InputUnion { Ki = new KEYBDINPUT { Vk = vk, Flags = up ? KeyUp : 0 } },
        };

        public static INPUT Unicode(char ch, bool up) => new()
        {
            Type = InputKeyboard,
            U = new InputUnion { Ki = new KEYBDINPUT { Scan = ch, Flags = KeyUnicode | (up ? KeyUp : 0) } },
        };

        public static INPUT MouseButton(uint flags) => new() { Type = InputMouse, U = new InputUnion { Mi = new MOUSEINPUT { Flags = flags } } };

        public static INPUT MouseWheel(int delta, bool vertical) => new()
        {
            Type = InputMouse,
            U = new InputUnion { Mi = new MOUSEINPUT { MouseData = delta, Flags = vertical ? 0x0800u : 0x01000u } }, // WHEEL / HWHEEL
        };

        /// <summary>返回 false = 没有全部送达（UIPI 拦下、锁屏、安全桌面）。</summary>
        public static bool Send(List<INPUT> inputs) =>
            inputs.Count == 0 || SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>()) == inputs.Count;

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    }
}
