using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Desktop;

namespace Flyknit.Client.Services;

/// <summary>
/// 电脑操作的 Mac 驱动（对应 Windows 的 UiaDesktopDriver）：用系统的辅助功能接口（AXUIElement，读屏软件 VoiceOver 读的那棵树）
/// 读控件、点控件，不截图、不需要视觉模型。要员工在「系统设置 → 隐私与安全性 → 辅助功能」里允许 FlyknitBuddy。
/// - 读：限深度、个数、耗时；密码框（AXSecureTextField）的值不读；
/// - 点：优先用控件自己的「按下」（AXPress），列表行用「选中」，都没有才把鼠标移过去点；
/// - 填：能直接设值就设值（不经过键盘焦点），不能才聚焦后 ⌘A 再逐字输入（Unicode，不受输入法影响）；
/// - 模拟键盘鼠标之前按 Core 的 DesktopInputGuard 核对前台程序和焦点，对不上就不发（字会打错地方）；
/// - 按键里的 Ctrl 按 ⌘ 发（Core 的 DesktopKeys 在 Mac 上已经把 ⌘Tab、⌘空格、⌘⇧Q 这类系统组合拦下）。
/// 能不能操作由 Core 的 DesktopRisk 先判（程序白名单、永远不能操作的程序、确认），这里只负责做（密码框在这里也再拦一次）。
/// 每个对话一个实例（编号只对这个对话上次读到的内容有效）。AX 调用都在后台线程做。
/// </summary>
public sealed partial class MacDesktopDriver : IDesktopDriver
{
    private const int MaxIndexed = 300;
    private const int MaxTexts = 150;
    private const int MaxDepth = 25;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(4);

    /// <summary>我们自己发的键盘鼠标事件带这个标记：员工按的 Esc 才停 AI（<see cref="MacDesktopEscape"/>）。</summary>
    internal const long InjectedMarker = 0x464C594B; // 'FLYK'

    private readonly Action<DesktopWindow> _onAction;
    private readonly Action<double, double, string, string>? _onPoint;
    private readonly object _gate = new();
    private readonly Dictionary<int, IntPtr> _map = new();
    private readonly List<IntPtr> _owned = new();
    private IntPtr _windowElement;

    /// <param name="onAction">AI 要操作某个窗口了（显示顶部提示条）。</param>
    /// <param name="onPoint">AI 鼠标：动手前滑到控件上（全局坐标 x、y，click / type，控件名）。</param>
    public MacDesktopDriver(Action<DesktopWindow> onAction, Action<double, double, string, string>? onPoint = null)
    {
        _onAction = onAction;
        _onPoint = onPoint;
    }

    public DesktopSnapshot? Last { get; private set; }

    /// <summary>有没有辅助功能权限；prompt = 没有时弹系统提示（带「打开系统设置」按钮）。</summary>
    public static bool Trusted(bool prompt = false)
    {
        try
        {
            if (!prompt)
            {
                return AXIsProcessTrusted();
            }
            var key = Cf("AXTrustedCheckOptionPrompt");
            var options = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"),
                ObjC.SendBool(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), true), key);
            return AXIsProcessTrustedWithOptions(options);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public const string NotTrustedMessage =
        "FlyknitBuddy 还没有「辅助功能」权限，读不了也操作不了别的程序。请员工打开「系统设置 → 隐私与安全性 → 辅助功能」，" +
        "打开 FlyknitBuddy（没有就点 + 加进去），然后再试";

    public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!Trusted(prompt: true))
        {
            throw new InvalidOperationException(NotTrustedMessage);
        }
        return (IReadOnlyList<DesktopWindow>)Pooled(() =>
        {
            lock (_gate)
            {
                using var listing = ListWindows();
                return listing.Windows.Select(w => w.Window).ToList();
            }
        });
    }, ct);

    public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        if (!Trusted())
        {
            return DesktopActionResult.Fail(NotTrustedMessage);
        }
        lock (_gate)
        {
            if (handle == 0 && Last is not null)
            {
                handle = Last.Window.Handle;
            }
            using var listing = ListWindows();
            var hit = listing.Windows.FirstOrDefault(w => w.Window.Handle == handle);
            if (hit.Element == IntPtr.Zero)
            {
                return DesktopActionResult.Fail($"找不到句柄为 {handle} 的窗口（可能已经关了），请用 desktop_windows 重新查看");
            }
            _onAction(hit.Window);
            return Snapshot(hit.Window, hit.Element);
        }
    }), ct);

    public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Act(index, "click", (el, window) =>
    {
        Activate(window);
        var actions = ActionNames(el);
        if (actions.Contains("AXPress"))
        {
            return AXUIElementPerformAction(el, Cf("AXPress")) == 0 ? null : "这个控件没有响应「按下」，请重新读取窗口";
        }
        if (Settable(el, "AXSelected") && AXUIElementSetAttributeValue(el, Cf("AXSelected"), CfTrue) == 0)
        {
            return null;
        }
        if (actions.Contains("AXConfirm") && AXUIElementPerformAction(el, Cf("AXConfirm")) == 0)
        {
            return null;
        }
        // 没有控件接口，只能真的移鼠标去点：前台得是目标程序，落点上的控件也得是目标程序的（没被别的窗口挡住）
        if (DesktopInputGuard.BeforeKeys(window, FocusNow(window, IntPtr.Zero)) is { } notFront)
        {
            return notFront;
        }
        if (Center(el) is not { } point)
        {
            return "读不到这个控件的位置，点不了。请重新读取窗口";
        }
        if (OwnerAt(point) != window.ProcessId)
        {
            return "这个控件被别的窗口挡住了（或已经不在屏幕上），没有点击。请重新读取窗口";
        }
        MouseClick(point);
        return null;
    }, ct);

    public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Act(index, "type", (el, window) =>
    {
        if (IsSecure(el))
        {
            return "这是密码框，AI 不能填写";
        }
        Activate(window);
        if (SetText(el, text) is { } error)
        {
            return error;
        }
        if (submit)
        {
            Thread.Sleep(150);
            if (DesktopInputGuard.BeforeTyping(window, FocusNow(window, el)) is { } notReady)
            {
                return "已填好，但" + notReady;
            }
            Keys.Press(36, 0); // 回车
        }
        return null;
    }, ct);

    public Task<DesktopActionResult> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> apps, CancellationToken ct) =>
        Act(index, "type", (el, window) =>
        {
            if (!apps.Any(a => DesktopRisk.Normalize(a).Equals(DesktopRisk.Normalize(window.Process), StringComparison.OrdinalIgnoreCase)))
            {
                return "这个程序不是保管箱里这条账号登记的程序，没有代填";
            }
            var secure = IsSecure(el);
            if (password != secure)
            {
                return password ? "这个控件不是密码框，没有填密码" : "这是密码框，没有填用户名";
            }
            Activate(window);
            // 不记录 secret；出错信息里也不带
            return SetText(el, secret) is null ? null : "没能填进去，请员工自己输入";
        }, ct);

    public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取要操作的窗口");
            }
            _onAction(last.Window);
            Activate(last.Window);
            Thread.Sleep(120);
            if (DesktopInputGuard.BeforeKeys(last.Window, FocusNow(last.Window, IntPtr.Zero)) is { } error)
            {
                return DesktopActionResult.Fail(error, last);
            }
            if (Keys.Code(keys.Key) is not { } code)
            {
                return DesktopActionResult.Fail($"这台电脑不认识按键 {keys.Key}", last);
            }
            ulong flags = 0;
            if (keys.Ctrl) flags |= 0x100000; // ⌘
            if (keys.Shift) flags |= 0x20000;
            if (keys.Alt) flags |= 0x80000; // ⌥
            Keys.Press(code, flags);
            return After(last.Window);
        }
    }), ct);

    public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取要操作的窗口");
            }
            _onAction(last.Window);
            var target = index == 0 ? _windowElement : _map.GetValueOrDefault(index);
            if (target == IntPtr.Zero)
            {
                return DesktopActionResult.Fail($"没有编号为 {index} 的控件，请重新读取窗口", last);
            }
            Activate(last.Window);
            Thread.Sleep(120);
            if (DesktopInputGuard.BeforeKeys(last.Window, FocusNow(last.Window, IntPtr.Zero)) is { } error)
            {
                return DesktopActionResult.Fail(error, last);
            }
            if (Center(target) is not { } point || OwnerAt(point) != last.Window.ProcessId)
            {
                return DesktopActionResult.Fail("要滚动的地方被别的窗口挡住了（或不在屏幕上），没有滚动。请重新读取窗口", last);
            }
            var lines = Math.Clamp(amount, 1, 20) * 3;
            var (dy, dx) = direction switch
            {
                "up" => (lines, 0),
                "left" => (0, lines),
                "right" => (0, -lines),
                _ => (-lines, 0),
            };
            Mouse.Scroll(point, dy, dx);
            return After(last.Window);
        }
    }), ct);

    /// <summary>「指给我看」：AI 鼠标指到控件上并停在那里，不点、不填、不发任何输入。</summary>
    public Task<DesktopActionResult> PointAsync(int index, string text, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取要操作的窗口");
            }
            if (_onPoint is null)
            {
                return DesktopActionResult.Fail("这台电脑还不能「指给你看」");
            }
            if (!_map.TryGetValue(index, out var el) || last.Element(index) is null)
            {
                return DesktopActionResult.Fail($"没有编号为 {index} 的控件（编号只对最近一次读取有效），请重新读取窗口", last);
            }
            if (Bounds(el) is null)
            {
                return DesktopActionResult.Fail($"[{index}] 现在不在屏幕上（可能要先滚动到它），可以先请员工滚动", last);
            }
            _onAction(last.Window);
            PointAt(el, "guide", text);
            return DesktopActionResult.Done(last);
        }
    }), ct);

    // ---------- 公共流程 ----------

    private Task<DesktopActionResult> Act(int index, string verb, Func<IntPtr, DesktopWindow, string?> action, CancellationToken ct) => Task.Run(() => Pooled(() =>
    {
        lock (_gate)
        {
            if (Last is not { } last)
            {
                return DesktopActionResult.Fail("还没有读过窗口：先用 desktop_read 读取要操作的窗口");
            }
            if (!_map.TryGetValue(index, out var el) || last.Element(index) is not { } info)
            {
                return DesktopActionResult.Fail($"没有编号为 {index} 的控件（编号只对最近一次读取有效），请重新读取窗口", last);
            }
            if (!info.Enabled)
            {
                return DesktopActionResult.Fail($"「{info.Name}」现在不可用（灰的），请先完成前面的步骤", last);
            }
            _onAction(last.Window);
            PointAt(el, verb, info.Name);
            string? error;
            try
            {
                error = action(el, last.Window);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"操作没成功：{ex.GetType().Name}";
            }
            return error is null ? After(last.Window) : DesktopActionResult.Fail(error, last);
        }
    }), ct);

    /// <summary>操作后等一下再重读；同一个程序弹出了新窗口（对话框）就改读新窗口。</summary>
    private DesktopActionResult After(DesktopWindow window)
    {
        Thread.Sleep(450);
        using var listing = ListWindows();
        var mine = listing.Windows.Where(w => w.Window.ProcessId == window.ProcessId).ToList();
        var focused = mine.Count == 0 ? IntPtr.Zero : CopyAttr(mine[0].App, "AXFocusedWindow");
        try
        {
            var next = mine.FirstOrDefault(w => focused != IntPtr.Zero && CFEqual(w.Element, focused));
            if (next.Element == IntPtr.Zero)
            {
                next = mine.FirstOrDefault(w => w.Window.Handle == window.Handle);
            }
            if (next.Element == IntPtr.Zero)
            {
                return DesktopActionResult.Done(null); // 窗口关了（比如点了「确定」后对话框消失）
            }
            return Snapshot(next.Window, next.Element);
        }
        finally
        {
            Release(focused);
        }
    }

    // ---------- 读 ----------

    /// <summary>一个窗口：Element 属于这次列出来的窗口数组（挂在 _owned 上），App 是这个程序的 AX 对象（借用 <see cref="Listing.Apps"/> 里的）。</summary>
    private readonly record struct Found(DesktopWindow Window, IntPtr Element, IntPtr App);

    /// <summary>一次列窗口的结果。用完 Dispose：放掉各程序的 AX 对象（窗口数组下次读的时候一起放）。</summary>
    private sealed class Listing : IDisposable
    {
        public List<Found> Windows { get; } = new();
        public List<IntPtr> Apps { get; } = new();

        public void Dispose()
        {
            foreach (var app in Apps)
            {
                CFRelease(app);
            }
            Apps.Clear();
        }
    }

    /// <summary>所有普通程序（在程序坞里有图标的）看得见的窗口。调用方持有 _gate。</summary>
    private Listing ListWindows()
    {
        var listing = new Listing();
        var self = Environment.ProcessId;
        var apps = ObjC.Send(ObjC.Send(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("runningApplications"));
        var count = ObjC.SendReturnNInt(apps, ObjC.Sel("count"));
        for (nint i = 0; i < count; i++)
        {
            var running = ObjC.SendIndex(apps, ObjC.Sel("objectAtIndex:"), (nuint)i);
            if (ObjC.SendReturnNInt(running, ObjC.Sel("activationPolicy")) != 0 || ObjC.SendReturnBool(running, ObjC.Sel("isHidden")))
            {
                continue;
            }
            var pid = (int)ObjC.SendReturnNInt(running, ObjC.Sel("processIdentifier"));
            if (pid <= 0 || pid == self)
            {
                continue;
            }
            var app = AXUIElementCreateApplication(pid);
            if (app == IntPtr.Zero)
            {
                continue;
            }
            listing.Apps.Add(app);
            AXUIElementSetMessagingTimeout(app, 0.8f);
            var windows = CopyAttr(app, "AXWindows");
            if (windows == IntPtr.Zero)
            {
                continue;
            }
            _owned.Add(windows);
            var process = ProcessName(running);
            var n = ObjC.SendReturnNInt(windows, ObjC.Sel("count"));
            for (nint j = 0; j < n; j++)
            {
                var w = ObjC.SendIndex(windows, ObjC.Sel("objectAtIndex:"), (nuint)j);
                var title = Str(w, "AXTitle");
                if (string.IsNullOrWhiteSpace(title) || Bool(w, "AXMinimized") == true || _AXUIElementGetWindow(w, out var id) != 0 || id == 0)
                {
                    continue;
                }
                listing.Windows.Add(new Found(new DesktopWindow(id, title, process, pid), w, app));
            }
        }
        return listing;
    }

    /// <summary>进程名：可执行文件名（「Microsoft Excel」「WeChat」），IT 的程序名单按它判断。</summary>
    private static string ProcessName(IntPtr running)
    {
        var url = ObjC.Send(running, ObjC.Sel("executableURL"));
        var name = url == IntPtr.Zero ? null : ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("lastPathComponent")));
        return name ?? ObjC.ToManaged(ObjC.Send(running, ObjC.Sel("localizedName"))) ?? "";
    }

    private DesktopActionResult Snapshot(DesktopWindow window, IntPtr element)
    {
        lock (_gate)
        {
            // 上次读的编号作废：先留住这次要读的窗口，再放掉之前留着的 AX 对象（窗口数组、子控件数组）
            CFRetain(element);
            foreach (var item in _owned)
            {
                CFRelease(item);
            }
            _owned.Clear();
            _owned.Add(element);
            _map.Clear();
            _windowElement = element;

            var elements = new List<DesktopElement>();
            var started = Stopwatch.StartNew();
            var indexed = 0;
            var texts = 0;
            var truncated = false;

            void Visit(IntPtr el, int depth)
            {
                if (depth > MaxDepth || started.Elapsed > ReadBudget || indexed >= MaxIndexed)
                {
                    truncated = true;
                    return;
                }
                var role = Str(el, "AXRole") ?? "";
                var subrole = Str(el, "AXSubrole") ?? "";
                var kind = Role(role, subrole);
                if (kind is not null && Bool(el, "AXHidden") != true)
                {
                    var secure = subrole == "AXSecureTextField";
                    var name = Name(el, kind);
                    if (kind == "text")
                    {
                        if (name.Length > 0 && texts < MaxTexts)
                        {
                            texts++;
                            elements.Add(new DesktopElement { Role = "text", Name = name, Depth = depth });
                        }
                    }
                    else
                    {
                        indexed++;
                        _map[indexed] = el;
                        elements.Add(new DesktopElement
                        {
                            Index = indexed,
                            Role = kind,
                            Name = name,
                            Value = secure || kind is not ("edit" or "combobox" or "slider" or "spinner") ? "" : Clip(Str(el, "AXValue") ?? NumberText(el)),
                            Enabled = Bool(el, "AXEnabled") != false,
                            IsPassword = secure,
                            Checked = kind is "checkbox" or "radio" ? Number(el, "AXValue") is { } v ? v != 0 : null : null,
                            Depth = depth,
                        });
                    }
                    // 按钮、输入框这类控件里面不再往下读（里面是装饰）
                    if (kind is "button" or "edit" or "checkbox" or "radio" or "combobox" or "link" or "menu_item" or "text" or "slider" or "spinner")
                    {
                        return;
                    }
                }
                var children = CopyAttr(el, "AXChildren");
                if (children == IntPtr.Zero)
                {
                    return;
                }
                _owned.Add(children);
                var n = ObjC.SendReturnNInt(children, ObjC.Sel("count"));
                for (nint i = 0; i < n; i++)
                {
                    Visit(ObjC.SendIndex(children, ObjC.Sel("objectAtIndex:"), (nuint)i), kind is null ? depth : depth + 1);
                    if (truncated)
                    {
                        return;
                    }
                }
            }

            Visit(element, 0);
            var snap = new DesktopSnapshot(window, elements, truncated);
            Last = snap;
            return DesktopActionResult.Done(snap);
        }
    }

    private static string? Role(string role, string subrole) => role switch
    {
        "AXButton" or "AXDisclosureTriangle" => "button",
        "AXMenuButton" => "split_button",
        "AXTextField" or "AXTextArea" or "AXSearchField" => "edit",
        "AXCheckBox" => "checkbox",
        "AXRadioButton" when subrole == "AXTabButton" => "tab",
        "AXRadioButton" => "radio",
        "AXPopUpButton" or "AXComboBox" => "combobox",
        "AXMenuItem" or "AXMenuBarItem" => "menu_item",
        "AXRow" when subrole == "AXOutlineRow" => "tree_item",
        "AXRow" => "list_item",
        "AXCell" => "cell",
        "AXLink" => "link",
        "AXStaticText" => "text",
        "AXSlider" => "slider",
        "AXIncrementor" => "spinner",
        "AXTab" => "tab",
        _ => null,
    };

    private static string Name(IntPtr el, string kind)
    {
        if (kind == "text")
        {
            return Clip(Str(el, "AXValue") ?? Str(el, "AXTitle") ?? "", 200);
        }
        var name = Str(el, "AXTitle");
        if (string.IsNullOrWhiteSpace(name))
        {
            // 输入框的标签常常是旁边的一段文字（AXTitleUIElement）
            var title = CopyAttr(el, "AXTitleUIElement");
            if (title != IntPtr.Zero)
            {
                name = Str(title, "AXValue") ?? Str(title, "AXTitle");
                Release(title);
            }
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Str(el, "AXDescription") ?? Str(el, "AXPlaceholderValue") ?? Str(el, "AXHelp");
        }
        if (string.IsNullOrWhiteSpace(name) && kind is "list_item" or "tree_item" or "cell")
        {
            name = FirstText(el, 3);
        }
        return Clip(name ?? "");
    }

    /// <summary>行、单元格里第一段文字（当名字）。</summary>
    private static string? FirstText(IntPtr el, int depth)
    {
        if (depth == 0)
        {
            return null;
        }
        var children = CopyAttr(el, "AXChildren");
        if (children == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var n = ObjC.SendReturnNInt(children, ObjC.Sel("count"));
            for (nint i = 0; i < n; i++)
            {
                var child = ObjC.SendIndex(children, ObjC.Sel("objectAtIndex:"), (nuint)i);
                if ((Str(child, "AXRole") == "AXStaticText" ? Str(child, "AXValue") : FirstText(child, depth - 1)) is { Length: > 0 } text)
                {
                    return text;
                }
            }
            return null;
        }
        finally
        {
            Release(children);
        }
    }

    private static string Clip(string s, int max = 120)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    // ---------- 动手 ----------

    /// <summary>把目标程序和窗口拿到前台（AI 点之前员工看得到在操作哪个窗口）。</summary>
    private void Activate(DesktopWindow window)
    {
        var running = ObjC.Send(ObjC.Class("NSRunningApplication"), ObjC.Sel("runningApplicationWithProcessIdentifier:"), (IntPtr)window.ProcessId);
        if (running != IntPtr.Zero && !ObjC.SendReturnBool(running, ObjC.Sel("isActive")))
        {
            ObjC.SendNInt(running, ObjC.Sel("activateWithOptions:"), 2); // NSApplicationActivateIgnoringOtherApps
            Thread.Sleep(150);
        }
        if (_windowElement != IntPtr.Zero)
        {
            AXUIElementPerformAction(_windowElement, Cf("AXRaise"));
        }
    }

    /// <summary>填文字：能设值就设值；不能就聚焦、核对焦点、⌘A、逐字输入。</summary>
    private static string? SetText(IntPtr el, string text)
    {
        AXUIElementSetAttributeValue(el, Cf("AXFocused"), CfTrue);
        if (Settable(el, "AXValue"))
        {
            var value = CFStringCreateWithCString(IntPtr.Zero, text, 0x08000100);
            try
            {
                if (AXUIElementSetAttributeValue(el, Cf("AXValue"), value) == 0)
                {
                    return null;
                }
            }
            finally
            {
                Release(value);
            }
        }
        Thread.Sleep(120);
        var pid = PidOf(el);
        var window = new DesktopWindow(0, "", "", pid);
        if (DesktopInputGuard.BeforeTyping(window, FocusNow(window, el)) is { } error)
        {
            return error;
        }
        Keys.Press(0, 0x100000); // ⌘A 全选，新内容替换旧内容
        Keys.Text(text);
        return null;
    }

    /// <summary>现在的前台程序和键盘焦点（给 DesktopInputGuard 判断）。</summary>
    private static DesktopFocus FocusNow(DesktopWindow window, IntPtr target)
    {
        var front = ObjC.Send(ObjC.Send(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace")), ObjC.Sel("frontmostApplication"));
        var frontPid = front == IntPtr.Zero ? 0 : (int)ObjC.SendReturnNInt(front, ObjC.Sel("processIdentifier"));
        if (frontPid == 0)
        {
            return new DesktopFocus(0, 0, false, false);
        }
        var app = AXUIElementCreateApplication(frontPid);
        var focused = app == IntPtr.Zero ? IntPtr.Zero : CopyAttr(app, "AXFocusedUIElement");
        try
        {
            var isTarget = target != IntPtr.Zero && focused != IntPtr.Zero && (CFEqual(focused, target) || IsInside(focused, target));
            var isPassword = focused != IntPtr.Zero && Str(focused, "AXSubrole") == "AXSecureTextField";
            return new DesktopFocus(1, frontPid, isTarget, isPassword);
        }
        finally
        {
            Release(focused);
            Release(app);
        }
    }

    /// <summary>焦点在目标控件里面（比如组合框里的输入部分）。</summary>
    private static bool IsInside(IntPtr focused, IntPtr target)
    {
        var current = CopyAttr(focused, "AXParent");
        for (var i = 0; i < 4 && current != IntPtr.Zero; i++)
        {
            if (CFEqual(current, target))
            {
                Release(current);
                return true;
            }
            var parent = CopyAttr(current, "AXParent");
            Release(current);
            current = parent;
        }
        Release(current);
        return false;
    }

    private static int PidOf(IntPtr el) => AXUIElementGetPid(el, out var pid) == 0 ? pid : 0;

    /// <summary>屏幕上这个点归哪个进程（被挡住了就不是目标程序）。</summary>
    private static int OwnerAt(CGPoint point)
    {
        var system = AXUIElementCreateSystemWide();
        try
        {
            if (AXUIElementCopyElementAtPosition(system, (float)point.X, (float)point.Y, out var el) != 0 || el == IntPtr.Zero)
            {
                return 0;
            }
            var pid = PidOf(el);
            Release(el);
            return pid;
        }
        finally
        {
            Release(system);
        }
    }

    private static bool IsSecure(IntPtr el) => Str(el, "AXSubrole") == "AXSecureTextField";

    /// <summary>AI 鼠标滑到控件上，等它到位（约 0.35 秒）再动手。只是显示，出错不影响操作。</summary>
    private void PointAt(IntPtr el, string verb, string name)
    {
        if (_onPoint is null || Bounds(el) is not { } r)
        {
            return;
        }
        try
        {
            // 按钮点中间；输入框指在左边一点（像人去点输入框那样）
            var x = verb == "type" ? r.Position.X + Math.Min(r.Size.Width / 2, 24) : r.Position.X + r.Size.Width / 2;
            _onPoint(x, r.Position.Y + r.Size.Height / 2, verb, name);
            Thread.Sleep(380);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("电脑操作：AI 鼠标显示失败", ex);
        }
    }

    private static CGPoint? Center(IntPtr el) =>
        Bounds(el) is { } r ? new CGPoint { X = r.Position.X + r.Size.Width / 2, Y = r.Position.Y + r.Size.Height / 2 } : null;

    /// <summary>控件在屏幕上的位置和大小（全局坐标，左上角原点）。</summary>
    private static (CGPoint Position, CGSize Size)? Bounds(IntPtr el)
    {
        var position = CopyAttr(el, "AXPosition");
        var size = CopyAttr(el, "AXSize");
        try
        {
            if (position == IntPtr.Zero || size == IntPtr.Zero)
            {
                return null;
            }
            var p = default(CGPoint);
            var s = default(CGSize);
            if (!AXValueGetValue(position, 1, ref p) || !AXValueGetValueSize(size, 2, ref s) || s.Width < 1 || s.Height < 1)
            {
                return null;
            }
            return (p, s);
        }
        finally
        {
            Release(position);
            Release(size);
        }
    }

    private static HashSet<string> ActionNames(IntPtr el)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (AXUIElementCopyActionNames(el, out var names) != 0 || names == IntPtr.Zero)
        {
            return set;
        }
        var n = ObjC.SendReturnNInt(names, ObjC.Sel("count"));
        for (nint i = 0; i < n; i++)
        {
            if (ObjC.ToManaged(ObjC.SendIndex(names, ObjC.Sel("objectAtIndex:"), (nuint)i)) is { } name)
            {
                set.Add(name);
            }
        }
        Release(names);
        return set;
    }

    private static void MouseClick(CGPoint point)
    {
        Mouse.Move(point);
        Thread.Sleep(60);
        Mouse.Button(point, down: true);
        Thread.Sleep(40);
        Mouse.Button(point, down: false);
    }

    // ---------- 属性读写 ----------

    private static IntPtr CopyAttr(IntPtr el, string name) =>
        AXUIElementCopyAttributeValue(el, Cf(name), out var value) == 0 ? value : IntPtr.Zero;

    private static string? Str(IntPtr el, string name)
    {
        var value = CopyAttr(el, name);
        if (value == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return CFGetTypeID(value) == CFStringGetTypeID() ? ObjC.ToManaged(value) : null;
        }
        finally
        {
            Release(value);
        }
    }

    private static bool? Bool(IntPtr el, string name)
    {
        var value = CopyAttr(el, name);
        if (value == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var type = CFGetTypeID(value);
            if (type == CFBooleanGetTypeID())
            {
                return CFBooleanGetValue(value);
            }
            return type == CFNumberGetTypeID() ? ObjC.SendReturnNInt(value, ObjC.Sel("integerValue")) != 0 : null;
        }
        finally
        {
            Release(value);
        }
    }

    private static long? Number(IntPtr el, string name)
    {
        var value = CopyAttr(el, name);
        if (value == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var type = CFGetTypeID(value);
            if (type == CFBooleanGetTypeID())
            {
                return CFBooleanGetValue(value) ? 1 : 0;
            }
            return type == CFNumberGetTypeID() ? ObjC.SendReturnNInt(value, ObjC.Sel("integerValue")) : null;
        }
        finally
        {
            Release(value);
        }
    }

    private static string NumberText(IntPtr el) => Number(el, "AXValue")?.ToString() ?? "";

    private static bool Settable(IntPtr el, string name) =>
        AXUIElementIsAttributeSettable(el, Cf(name), out var settable) == 0 && settable != 0;

    private static readonly Dictionary<string, IntPtr> Strings = new();

    /// <summary>常用的属性名（CFString），建一次一直留着。</summary>
    private static IntPtr Cf(string value)
    {
        lock (Strings)
        {
            if (!Strings.TryGetValue(value, out var s))
            {
                Strings[value] = s = CFStringCreateWithCString(IntPtr.Zero, value, 0x08000100);
            }
            return s;
        }
    }

    private static IntPtr _true;

    private static IntPtr CfTrue
    {
        get
        {
            if (_true == IntPtr.Zero)
            {
                var lib = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
                _true = Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, "kCFBooleanTrue"));
            }
            return _true;
        }
    }

    private static void Release(IntPtr value)
    {
        if (value != IntPtr.Zero)
        {
            CFRelease(value);
        }
    }

    private static T Pooled<T>(Func<T> work)
    {
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            return work();
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    // ---------- 模拟键盘鼠标（CGEvent，带「我们发的」标记） ----------

    private static class Keys
    {
        private static readonly Dictionary<string, ushort> Map = new(StringComparer.Ordinal)
        {
            ["Enter"] = 36, ["Tab"] = 48, ["Space"] = 49, ["Backspace"] = 51, ["Esc"] = 53, ["Delete"] = 117,
            ["Left"] = 123, ["Right"] = 124, ["Down"] = 125, ["Up"] = 126, ["Home"] = 115, ["End"] = 119, ["PageUp"] = 116, ["PageDown"] = 121,
            ["F1"] = 122, ["F2"] = 120, ["F3"] = 99, ["F4"] = 118, ["F5"] = 96, ["F6"] = 97, ["F7"] = 98, ["F8"] = 100,
            ["F9"] = 101, ["F10"] = 109, ["F11"] = 103, ["F12"] = 111,
            ["A"] = 0, ["S"] = 1, ["D"] = 2, ["F"] = 3, ["H"] = 4, ["G"] = 5, ["Z"] = 6, ["X"] = 7, ["C"] = 8, ["V"] = 9, ["B"] = 11,
            ["Q"] = 12, ["W"] = 13, ["E"] = 14, ["R"] = 15, ["Y"] = 16, ["T"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21,
            ["6"] = 22, ["5"] = 23, ["9"] = 25, ["7"] = 26, ["8"] = 28, ["0"] = 29, ["O"] = 31, ["U"] = 32, ["I"] = 34, ["P"] = 35,
            ["L"] = 37, ["J"] = 38, ["K"] = 40, ["N"] = 45, ["M"] = 46,
        };

        public static ushort? Code(string key) => Map.TryGetValue(key, out var code) ? code : null;

        public static void Press(ushort code, ulong flags)
        {
            Post(code, true, flags, null);
            Post(code, false, flags, null);
        }

        /// <summary>逐段输入 Unicode 文字（每个事件最多 20 个字符，不受输入法影响）。</summary>
        public static void Text(string text)
        {
            for (var i = 0; i < text.Length; i += 20)
            {
                var chunk = text.Substring(i, Math.Min(20, text.Length - i));
                Post(0, true, 0, chunk);
                Post(0, false, 0, chunk);
                Thread.Sleep(8);
            }
        }

        private static void Post(ushort code, bool down, ulong flags, string? text)
        {
            var e = CGEventCreateKeyboardEvent(IntPtr.Zero, code, down);
            if (e == IntPtr.Zero)
            {
                return;
            }
            CGEventSetFlags(e, flags);
            if (text is not null)
            {
                CGEventKeyboardSetUnicodeString(e, (nuint)text.Length, text);
            }
            CGEventSetIntegerValueField(e, 42 /* kCGEventSourceUserData */, InjectedMarker);
            CGEventPost(0 /* kCGHIDEventTap */, e);
            CFRelease(e);
        }
    }

    private static class Mouse
    {
        public static void Move(CGPoint p) => Post(5 /* mouseMoved */, p);

        public static void Button(CGPoint p, bool down) => Post(down ? 1u : 2u /* leftMouseDown / Up */, p);

        public static void Scroll(CGPoint p, int dy, int dx)
        {
            Move(p);
            Thread.Sleep(40);
            IntPtr e;
            try
            {
                e = CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1 /* line */, 2, dy, dx, 0);
            }
            catch (EntryPointNotFoundException)
            {
                return; // macOS 12 没有这个接口：不滚
            }
            if (e == IntPtr.Zero)
            {
                return;
            }
            CGEventSetLocation(e, p);
            CGEventSetIntegerValueField(e, 42, InjectedMarker);
            CGEventPost(0, e);
            CFRelease(e);
        }

        private static void Post(uint type, CGPoint p)
        {
            var e = CGEventCreateMouseEvent(IntPtr.Zero, type, p, 0);
            if (e == IntPtr.Zero)
            {
                return;
            }
            CGEventSetIntegerValueField(e, 42, InjectedMarker);
            CGEventPost(0, e);
            CFRelease(e);
        }
    }

    // ---------- 系统接口 ----------

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double Width;
        public double Height;
    }

    private const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
    [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrustedWithOptions(IntPtr options);
    [DllImport(AppServices)] private static extern IntPtr AXUIElementCreateApplication(int pid);
    [DllImport(AppServices)] private static extern IntPtr AXUIElementCreateSystemWide();
    [DllImport(AppServices)] private static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
    [DllImport(AppServices)] private static extern int AXUIElementSetAttributeValue(IntPtr element, IntPtr attribute, IntPtr value);
    [DllImport(AppServices)] private static extern int AXUIElementIsAttributeSettable(IntPtr element, IntPtr attribute, out byte settable);
    [DllImport(AppServices)] private static extern int AXUIElementPerformAction(IntPtr element, IntPtr action);
    [DllImport(AppServices)] private static extern int AXUIElementCopyActionNames(IntPtr element, out IntPtr names);
    [DllImport(AppServices)] private static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);
    [DllImport(AppServices)] private static extern int AXUIElementGetPid(IntPtr element, out int pid);
    [DllImport(AppServices)] private static extern int AXUIElementCopyElementAtPosition(IntPtr application, float x, float y, out IntPtr element);
    [DllImport(AppServices, EntryPoint = "AXValueGetValue")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXValueGetValue(IntPtr value, int type, ref CGPoint point);
    [DllImport(AppServices, EntryPoint = "AXValueGetValue")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXValueGetValueSize(IntPtr value, int type, ref CGSize size);

    /// <summary>AX 窗口 → 窗口编号（系统私有接口，Hammerspoon、Rectangle 这类工具都在用；拿不到的窗口就不列）。</summary>
    [DllImport(AppServices)] private static extern int _AXUIElementGetWindow(IntPtr element, out uint windowId);

    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRetain(IntPtr value);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFEqual(IntPtr a, IntPtr b);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFBooleanGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFArrayGetTypeID();
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFBooleanGetValue(IntPtr value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);

    [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort keyCode, [MarshalAs(UnmanagedType.I1)] bool keyDown);
    [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, CGPoint point, uint button);
    [DllImport(CoreGraphics, EntryPoint = "CGEventCreateScrollWheelEvent2")] private static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);
    [DllImport(CoreGraphics)] private static extern void CGEventSetFlags(IntPtr e, ulong flags);
    [DllImport(CoreGraphics)] private static extern void CGEventSetLocation(IntPtr e, CGPoint point);
    [DllImport(CoreGraphics)] private static extern void CGEventSetIntegerValueField(IntPtr e, int field, long value);
    [DllImport(CoreGraphics)] private static extern void CGEventKeyboardSetUnicodeString(IntPtr e, nuint length, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(CoreGraphics)] private static extern void CGEventPost(int tap, IntPtr e);
}
