using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Core.Demonstrations;

namespace Flyknit.Client.Services;

public sealed partial class MacDesktopDriver
{
    /// <summary>
    /// 演示录制的桌面程序来源（Mac 版，对应 Windows 的 UiaDemoCapture，docs/demonstrations.md）：
    /// 用辅助功能接口「看」员工在程序里做了什么，不做任何操作、不截图。
    /// - 员工按下鼠标：只听不改的鼠标监听（CGEventTap listen-only）记下位置，后台线程查这个位置是什么控件（AXUIElementCopyElementAtPosition），
    ///   按 Core 的 <see cref="AxDemoRules"/> 记成「点 XX」/「在 XX 里选 YY」；Mac 没有 Windows 那样的「按钮被按下」事件，所以从鼠标反查；
    /// - 每 0.3 秒看一眼当前程序、窗口和焦点：换了窗口记「切到 XX」；焦点在输入框时记下进来时的内容，离开时变了才记「在 XX 里填 …」；
    ///   **密码框（AXSecureTextField）只报「填了」，不读内容**；
    /// - 不录 FlyknitBuddy 自己（包括浮动控制条）、程序坞、菜单栏右边的系统图标这些系统界面；AI 自己发的点击（带标记）也不算。
    /// 要辅助功能权限（电脑操作本来就要）：没有时开始录制直接告诉员工去哪里打开。
    /// </summary>
    public sealed class DemoCapture : IDemoCaptureSource
    {
        private const int MaxValue = 200;
        private static DemoCapture? _current;

        private readonly int _self = Environment.ProcessId;
        private readonly object _gate = new();
        private readonly BlockingCollection<CGPoint> _clicks = new(64);
        private Action<DemoEvent>? _sink;
        private Thread? _worker;
        private volatile bool _running;
        private bool _paused;
        private uint _window;
        private IntPtr _edit;
        private string _editBefore = "";
        private bool _editPassword;
        private IntPtr _tap;
        private IntPtr _source;

        /// <summary>收到过几次员工按鼠标（自检用）。</summary>
        public int MouseDowns { get; private set; }

        public async Task StartAsync(Action<DemoEvent> sink, CancellationToken ct)
        {
            if (!Trusted())
            {
                Trusted(prompt: true);
                throw new InvalidOperationException("录桌面程序要辅助功能权限：请在「系统设置 → 隐私与安全性 → 辅助功能」里打开 FlyknitBuddy，然后再试一次");
            }
            lock (_gate)
            {
                _sink = sink;
                _paused = false;
                _window = 0;
                ForgetEdit();
            }
            while (_clicks.TryTake(out _))
            {
            }
            _running = true;
            _current = this;
            // 鼠标监听要挂在主线程的 run loop 上
            await Flyknit.Client.Mac.MacMain.Run(() => { InstallTap(); return true; });
            _worker = new Thread(Work) { IsBackground = true, Name = "Demo capture" };
            _worker.Start();
        }

        /// <summary>
        /// 暂停：先把正在填的那一格报掉（暂停前填的算数），暂停期间的事件都不看；
        /// 继续时重新从「当前窗口」算起，第一次切窗口照常记「切到 XX」。
        /// </summary>
        public Task SetPausedAsync(bool paused) => Task.Run(() =>
        {
            lock (_gate)
            {
                if (paused)
                {
                    FlushEdit();
                }
                _paused = paused;
                _window = 0;
                ForgetEdit();
            }
        });

        public Task StopAsync() => Task.Run(async () =>
        {
            _running = false;
            try
            {
                await Flyknit.Client.Mac.MacMain.Run(() => { RemoveTap(); return true; });
            }
            catch (InvalidOperationException)
            {
                // 主窗口已经没了（退出时）：监听跟着进程一起没
            }
            _worker?.Join(TimeSpan.FromSeconds(2));
            _worker = null;
            lock (_gate)
            {
                FlushEdit();
                ForgetEdit();
                _sink = null;
            }
            if (_current == this)
            {
                _current = null;
            }
        });

        // ---------- 鼠标监听（主线程，只记位置，不在这里查控件：太慢系统会关掉监听） ----------

        private unsafe void InstallTap()
        {
            // 会话级、只听（kCGEventTapOptionListenOnly = 1）、左键 / 右键按下（kCGEventLeftMouseDown = 1、RightMouseDown = 3）
            _tap = CGEventTapCreate(1, 0, 1, (1UL << 1) | (1UL << 3), &OnMouse, IntPtr.Zero);
            if (_tap == IntPtr.Zero)
            {
                Log.Warn("演示录制：装不上鼠标监听，只能记切窗口和填写");
                return;
            }
            _source = CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
            CFRunLoopAddSource(CFRunLoopGetMain(), _source, CommonModes);
            CGEventTapEnable(_tap, true);
        }

        private void RemoveTap()
        {
            if (_tap == IntPtr.Zero)
            {
                return;
            }
            CGEventTapEnable(_tap, false);
            if (_source != IntPtr.Zero)
            {
                CFRunLoopRemoveSource(CFRunLoopGetMain(), _source, CommonModes);
                CFRelease(_source);
                _source = IntPtr.Zero;
            }
            CFMachPortInvalidate(_tap);
            CFRelease(_tap);
            _tap = IntPtr.Zero;
        }

        [UnmanagedCallersOnly]
        private static IntPtr OnMouse(IntPtr proxy, uint type, IntPtr e, IntPtr user)
        {
            try
            {
                var self = _current;
                if (self is null)
                {
                    return e;
                }
                // 系统嫌回调慢或员工输密码时会临时关掉监听：重新打开
                if (type is 0xFFFFFFFE or 0xFFFFFFFF)
                {
                    if (self._tap != IntPtr.Zero && self._running)
                    {
                        CGEventTapEnable(self._tap, true);
                    }
                    return e;
                }
                if ((type is 1 or 3) && CGEventGetIntegerValueField(e, 42 /* kCGEventSourceUserData */) != InjectedMarker)
                {
                    self._clicks.TryAdd(CGEventGetLocation(e));
                }
            }
            catch (Exception)
            {
                // 回调里不能把异常抛回系统
            }
            return e;
        }

        // ---------- 后台线程：查控件、看焦点 ----------

        private void Work()
        {
            while (_running)
            {
                try
                {
                    if (_clicks.TryTake(out var point, 300))
                    {
                        MouseDowns++;
                        Pooled(() => { OnClick(point); return 0; });
                    }
                    else
                    {
                        Pooled(() => { Poll(); return 0; });
                    }
                }
                catch (Exception ex)
                {
                    Log.Info($"演示录制：处理界面事件失败：{ex.Message}");
                }
            }
        }

        private void OnClick(CGPoint point)
        {
            var system = AXUIElementCreateSystemWide();
            var hit = IntPtr.Zero;
            try
            {
                AXUIElementSetMessagingTimeout(system, 1f);
                if (AXUIElementCopyElementAtPosition(system, (float)point.X, (float)point.Y, out hit) != 0 || hit == IntPtr.Zero)
                {
                    return;
                }
                var pid = PidOf(hit);
                var app = AppName(pid);
                if (pid == _self || AxDemoRules.IgnoredApp(app))
                {
                    return;
                }
                // 从点到的控件往外走几层（点到按钮里的文字、图标算点了按钮），给 Core 判断
                var chain = new List<AxNode>();
                var elements = new List<IntPtr>();
                var current = hit;
                CFRetain(current);
                for (var depth = 0; depth < AxDemoRules.MaxClimb + 8 && current != IntPtr.Zero; depth++)
                {
                    elements.Add(current);
                    var role = Str(current, "AXRole") ?? "";
                    var subrole = Str(current, "AXSubrole") ?? "";
                    var kind = Role(role, subrole) ?? (role == "AXWindow" ? "window" : "group");
                    chain.Add(new AxNode(role, subrole, AxDemoRules.IsPassword(role, subrole) ? "" : Name(current, kind)));
                    if (role is "AXWindow" or "AXApplication")
                    {
                        break;
                    }
                    current = CopyAttr(current, "AXParent");
                }
                try
                {
                    lock (_gate)
                    {
                        if (_sink is null || _paused)
                        {
                            return;
                        }
                        // 点的还是正在填的那一格（挪光标）：不算离开
                        if (_edit == IntPtr.Zero || !CFEqual(_edit, hit))
                        {
                            FlushEdit();
                        }
                        // 点到另一个程序的窗口：先记「切到 XX」，再记点了什么（不然顺序反了）
                        var window = CopyAttr(hit, "AXWindow");
                        if (window != IntPtr.Zero)
                        {
                            NoteWindow(window, app);
                            Release(window);
                        }
                        if (AxDemoRules.Click(chain) is { } click)
                        {
                            Emit(new DemoEvent
                            {
                                Kind = click.Kind,
                                Label = click.Label,
                                Value = click.Value,
                                Role = click.Role,
                                App = app,
                                Bounds = BoundsOfElement(elements[click.Depth]),
                            });
                        }
                    }
                }
                finally
                {
                    foreach (var el in elements)
                    {
                        Release(el);
                    }
                }
            }
            finally
            {
                Release(hit);
                Release(system);
            }
        }

        private void Poll()
        {
            var system = AXUIElementCreateSystemWide();
            var app = IntPtr.Zero;
            var window = IntPtr.Zero;
            var focused = IntPtr.Zero;
            try
            {
                AXUIElementSetMessagingTimeout(system, 1f);
                app = CopyAttr(system, "AXFocusedApplication");
                var pid = app == IntPtr.Zero ? 0 : PidOf(app);
                var name = AppName(pid);
                lock (_gate)
                {
                    if (_sink is null || _paused)
                    {
                        return;
                    }
                    if (pid == 0 || pid == _self || AxDemoRules.IgnoredApp(name))
                    {
                        // 切回 FlyknitBuddy（看步骤）或系统界面：正在填的那一格算填完
                        FlushEdit();
                        return;
                    }
                    window = CopyAttr(app, "AXFocusedWindow");
                    if (window != IntPtr.Zero)
                    {
                        NoteWindow(window, name);
                    }
                    focused = CopyAttr(app, "AXFocusedUIElement");
                    var role = focused == IntPtr.Zero ? "" : Str(focused, "AXRole") ?? "";
                    var subrole = focused == IntPtr.Zero ? "" : Str(focused, "AXSubrole") ?? "";
                    var isEdit = AxDemoRules.IsEdit(role) || AxDemoRules.IsPassword(role, subrole);
                    if (_edit != IntPtr.Zero && (!isEdit || !CFEqual(_edit, focused)))
                    {
                        FlushEdit();
                    }
                    if (isEdit && _edit == IntPtr.Zero)
                    {
                        _edit = focused;
                        focused = IntPtr.Zero; // 交给 _edit 持有
                        _editPassword = AxDemoRules.IsPassword(role, subrole);
                        _editBefore = _editPassword ? "" : ValueOf(_edit);
                    }
                }
            }
            finally
            {
                Release(focused);
                Release(window);
                Release(app);
                Release(system);
            }
        }

        /// <summary>换了窗口（按窗口编号比）就记「切到 XX」。调用方持有 _gate。</summary>
        private void NoteWindow(IntPtr window, string app)
        {
            if (_AXUIElementGetWindow(window, out var id) != 0 || id == 0 || id == _window)
            {
                return;
            }
            _window = id;
            Emit(new DemoEvent { Kind = "open", App = app, Title = Clip(Str(window, "AXTitle") ?? "") });
        }

        /// <summary>离开输入框时：内容变了才报；密码框只报「填了」。调用方持有 _gate。</summary>
        private void FlushEdit()
        {
            var edit = _edit;
            _edit = IntPtr.Zero;
            if (edit == IntPtr.Zero)
            {
                return;
            }
            try
            {
                if (_sink is null)
                {
                    return;
                }
                // 输入框已经关掉了（对话框点了确定）：读不到角色，这一格不报
                if (Str(edit, "AXRole") is null)
                {
                    return;
                }
                var value = _editPassword ? "" : ValueOf(edit);
                if (!AxDemoRules.ReportInput(_editPassword, _editBefore, value))
                {
                    return;
                }
                var pid = PidOf(edit);
                Emit(new DemoEvent
                {
                    Kind = "input",
                    Label = Name(edit, "edit"),
                    Role = "textbox",
                    Password = _editPassword,
                    Value = _editPassword ? null : value,
                    Hints = Str(edit, "AXIdentifier") ?? "",
                    App = AppName(pid),
                    Bounds = BoundsOfElement(edit),
                });
            }
            finally
            {
                Release(edit);
            }
        }

        private void ForgetEdit()
        {
            Release(_edit);
            _edit = IntPtr.Zero;
            _editBefore = "";
            _editPassword = false;
        }

        private void Emit(DemoEvent e) => _sink?.Invoke(e with { Source = "desktop" });

        private static string ValueOf(IntPtr el)
        {
            var v = Str(el, "AXValue") ?? "";
            return v.Length > MaxValue ? v[..MaxValue] : v;
        }

        private static string AppName(int pid)
        {
            if (pid <= 0)
            {
                return "";
            }
            var running = ObjC.Send(ObjC.Class("NSRunningApplication"), ObjC.Sel("runningApplicationWithProcessIdentifier:"), (IntPtr)pid);
            return running == IntPtr.Zero ? "" : ProcessName(running);
        }

        /// <summary>控件在屏幕上的位置（点，左上角原点），给提示用。</summary>
        private static DemoBounds? BoundsOfElement(IntPtr el) =>
            Bounds(el) is { } r ? new DemoBounds((int)r.Position.X, (int)r.Position.Y, (int)r.Size.Width, (int)r.Size.Height) : null;

        private static IntPtr CommonModes
        {
            get
            {
                var lib = NativeLibrary.Load(CoreFoundation);
                return Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, "kCFRunLoopCommonModes"));
            }
        }

        [DllImport(CoreGraphics)]
        private static unsafe extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong mask,
            delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr> callback, IntPtr userInfo);

        [DllImport(CoreGraphics)] private static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);
        [DllImport(CoreGraphics)] private static extern long CGEventGetIntegerValueField(IntPtr e, int field);
        [DllImport(CoreGraphics)] private static extern CGPoint CGEventGetLocation(IntPtr e);
        [DllImport(CoreFoundation)] private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);
        [DllImport(CoreFoundation)] private static extern void CFMachPortInvalidate(IntPtr port);
        [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetMain();
        [DllImport(CoreFoundation)] private static extern void CFRunLoopAddSource(IntPtr loop, IntPtr source, IntPtr mode);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopRemoveSource(IntPtr loop, IntPtr source, IntPtr mode);
    }
}
