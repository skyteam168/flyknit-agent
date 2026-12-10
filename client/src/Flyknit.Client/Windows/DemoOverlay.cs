using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Flyknit.Client.Services;
using Flyknit.Core.Demonstrations;

namespace Flyknit.Client.Windows;

/// <summary>
/// 演示录制时屏幕上的提示（docs/demonstrations.md「录制时」），让员工一直知道「FlyknitBuddy 正在录」：
/// - **框线**：红框框住正在录的那个窗口（桌面程序跟着员工切换的前台窗口走，浏览器就是 AI 浏览器窗口），
///   左上角标「FlyknitBuddy 正在录制 · 窗口名」；暂停时变成琥珀色「已暂停录制」；
/// - **控制条**：屏幕下方居中，录制中 / 已暂停、用时、步数、刚记下的那一步；暂停 / 继续、撤销上一步、完成、放弃；可以拖开；
/// - **闪一下**：桌面程序里记下一步时，在那个按钮 / 输入框上闪一个框和「第 N 步」（浏览器里由页面脚本自己闪）；
/// - 桌面程序开始前倒数 3 秒，FlyknitBuddy 主窗口自己让开；结束后主窗口回来，直接到审阅步骤。
/// 框线和闪框鼠标点不到（点穿），控制条不抢焦点；这些都是 FlyknitBuddy 自己的窗口，录制本来就不录自己。
/// </summary>
public sealed class DemoOverlay : IDemoIndicator
{
    private static readonly Color Red = Color.FromRgb(0xE5, 0x48, 0x4D);
    private static readonly Color Amber = Color.FromRgb(0xF5, 0xA5, 0x24);

    private readonly Func<DemonstrationFeature?> _feature;
    private readonly Func<IntPtr> _browserWindow;
    private readonly Action<bool> _mainWindow;
    private Hud? _hud;
    private RecFrame? _frame;
    private Flash? _flash;
    private DispatcherTimer? _timer;
    private DemoIndicatorState? _state;
    private IntPtr _target;

    /// <param name="feature">录制功能（控制条上的按钮调它）。</param>
    /// <param name="browserWindow">AI 浏览器窗口的句柄（浏览器录制时框它）。</param>
    /// <param name="mainWindow">true：FlyknitBuddy 主窗口回到前台；false：让开（最小化）。</param>
    public DemoOverlay(Func<DemonstrationFeature?> feature, Func<IntPtr> browserWindow, Action<bool> mainWindow)
    {
        _feature = feature;
        _browserWindow = browserWindow;
        _mainWindow = mainWindow;
    }

    private static Dispatcher? Ui => Application.Current?.Dispatcher;

    private static void OnUi(Action action)
    {
        if (Ui is not { } d)
        {
            return;
        }
        d.InvokeAsync(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error("演示录制：提示显示失败", ex);
            }
        });
    }

    // ---------- IDemoIndicator ----------

    public Task<bool> CountdownAsync(DemoIndicatorState state, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Ui is not { } d)
        {
            done.TrySetResult(true);
            return done.Task;
        }
        d.InvokeAsync(async () =>
        {
            try
            {
                _mainWindow(false);
                var hud = EnsureHud();
                var cancelled = false;
                hud.Countdown(() => cancelled = true);
                for (var n = 3; n > 0 && !cancelled && !ct.IsCancellationRequested; n--)
                {
                    hud.SetCountdown(n);
                    await Task.Delay(1000, CancellationToken.None);
                }
                if (cancelled || ct.IsCancellationRequested)
                {
                    CloseAll();
                    _mainWindow(true);
                    done.TrySetResult(false);
                    return;
                }
                done.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Log.Error("演示录制：倒数失败", ex);
                done.TrySetResult(true);
            }
        });
        return done.Task;
    }

    public void Update(DemoIndicatorState state) => OnUi(() =>
    {
        _state = state;
        EnsureHud().Show(state, Language);
        _frame ??= new RecFrame();
        _frame.SetPaused(state.Paused, Title(_target, state.Source));
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }
        Tick();
    });

    public void StepRecorded(DemoStep step, DemoBounds? bounds) => OnUi(() =>
    {
        _hud?.Recorded(DemoDraft.Describe(step, Language));
        if (bounds is { } b && !b.IsEmpty)
        {
            (_flash ??= new Flash()).Play(b, NativeStrings.T("demo.step").Replace("{n}", (_state?.Count ?? step.Id).ToString()));
        }
    });

    public void Hide() => OnUi(() =>
    {
        var wasShown = _hud is not null;
        CloseAll();
        if (wasShown)
        {
            // 录完回到 FlyknitBuddy：界面已经切到「审阅步骤」
            _mainWindow(true);
        }
    });

    private static string Language => NativeStrings.Language;

    private Hud EnsureHud()
    {
        if (_hud is null)
        {
            _hud = new Hud();
            _hud.Clicked += OnHudAction;
        }
        return _hud;
    }

    private void CloseAll()
    {
        _timer?.Stop();
        _timer = null;
        _state = null;
        _target = IntPtr.Zero;
        _hud?.Close();
        _hud = null;
        _frame?.Close();
        _frame = null;
        _flash?.Close();
        _flash = null;
    }

    private async void OnHudAction(string action)
    {
        if (_feature() is not { } feature)
        {
            return;
        }
        try
        {
            switch (action)
            {
                case "pause":
                    await feature.PauseAsync(!feature.Paused);
                    break;
                case "undo":
                    await feature.UndoAsync();
                    break;
                case "finish":
                    await feature.FinishAsync();
                    break;
                case "discard":
                    await feature.DiscardAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"演示录制：控制条操作 {action} 失败", ex);
        }
    }

    /// <summary>跟着目标窗口走：位置、大小、切换窗口；刷新用时。</summary>
    private void Tick()
    {
        if (_state is not { } state || _frame is null)
        {
            return;
        }
        _hud?.Tick(state, DateTime.Now);
        var target = state.Source == "browser" ? _browserWindow() : PickDesktopTarget(_target);
        _target = target;
        if (target == IntPtr.Zero || !IsWindowVisible(target) || IsIconic(target) || !TryGetBounds(target, out var rect))
        {
            _frame.Hide();
            return;
        }
        _frame.SetPaused(state.Paused, Title(target, state.Source));
        _frame.Place(rect);
        _hud?.PlaceNear(target);
    }

    /// <summary>
    /// 桌面程序：框员工正在用的前台窗口。前台是 FlyknitBuddy 自己（点了控制条、看了一眼主窗口）时框原来那个；
    /// 前台是桌面、任务栏时不框。
    /// </summary>
    private static IntPtr PickDesktopTarget(IntPtr current)
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return current;
        }
        var root = GetAncestor(fg, 2); // GA_ROOT
        if (root == IntPtr.Zero)
        {
            root = fg;
        }
        GetWindowThreadProcessId(root, out var pid);
        if (pid == (uint)Environment.ProcessId)
        {
            return current;
        }
        var cls = ClassName(root);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return IntPtr.Zero;
        }
        return root;
    }

    private static string Title(IntPtr hwnd, string source)
    {
        if (source == "browser")
        {
            return NativeStrings.T("demo.frame.browser");
        }
        if (hwnd == IntPtr.Zero)
        {
            return "";
        }
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        var text = sb.ToString().Trim();
        return text.Length > 40 ? text[..40] + "…" : text;
    }

    private static string ClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>窗口在屏幕上的位置（物理像素，去掉 Win10/11 看不见的阴影边），不超出它所在的屏幕。</summary>
    private static bool TryGetBounds(IntPtr hwnd, out RECT rect)
    {
        if (DwmGetWindowAttribute(hwnd, 9, out rect, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(hwnd, out rect))
        {
            return false;
        }
        var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
        rect.Left = Math.Max(rect.Left, screen.Left);
        rect.Top = Math.Max(rect.Top, screen.Top);
        rect.Right = Math.Min(rect.Right, screen.Right);
        rect.Bottom = Math.Min(rect.Bottom, screen.Bottom);
        return rect.Right - rect.Left > 40 && rect.Bottom - rect.Top > 30;
    }

    // ---------- 控制条 ----------

    private sealed class Hud : Window
    {
        private readonly Border _dot = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _state = new() { Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _clock = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)), FontSize = 13, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas, Segoe UI") };
        private readonly TextBlock _count = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)), FontSize = 13, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _line = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xCB, 0xD3)), FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 520 };
        private readonly TextBlock _big = new() { Foreground = Brushes.White, FontSize = 30, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _countText = new() { Foreground = Brushes.White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        private readonly Button _pause;
        private readonly Button _undo;
        private readonly Button _finish;
        private readonly Button _discard;
        private readonly Button _cancel;
        private readonly StackPanel _main = new();
        private readonly StackPanel _countdown = new() { Orientation = Orientation.Horizontal };
        private Action? _onCancel;
        private bool _confirmDiscard;
        private bool _moved;
        private IntPtr _placedFor;

        public event Action<string>? Clicked;

        public Hud()
        {
            Title = "FlyknitBuddy";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            SizeToContent = SizeToContent.WidthAndHeight;

            _pause = MakeButton("", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), () => Clicked?.Invoke("pause"));
            _undo = MakeButton(NativeStrings.T("demo.hud.undo"), Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), () => Clicked?.Invoke("undo"));
            _finish = MakeButton(NativeStrings.T("demo.hud.finish"), Color.FromRgb(0x22, 0xA0, 0x6B), () => Clicked?.Invoke("finish"));
            _discard = MakeButton(NativeStrings.T("demo.hud.discard"), Color.FromArgb(0x00, 0, 0, 0), OnDiscard);
            _cancel = MakeButton(NativeStrings.T("demo.hud.cancel"), Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), () => _onCancel?.Invoke());
            _discard.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));

            var head = new StackPanel { Orientation = Orientation.Horizontal };
            // 左边这一块按住能拖开（挡住要点的地方时）
            var grip = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, VerticalAlignment = VerticalAlignment.Center };
            grip.Children.Add(_dot);
            grip.Children.Add(_state);
            grip.Children.Add(_clock);
            grip.Children.Add(_count);
            grip.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    _moved = true;
                    try
                    {
                        DragMove();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            };
            head.Children.Add(grip);
            head.Children.Add(new Border { Width = 1, Background = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(14, 2, 10, 2) });
            head.Children.Add(_pause);
            head.Children.Add(_undo);
            head.Children.Add(_finish);
            head.Children.Add(_discard);
            _main.Children.Add(head);
            _main.Children.Add(_line);

            _countdown.Children.Add(_big);
            _countdown.Children.Add(_countText);
            _countdown.Children.Add(_cancel);

            var body = new Grid();
            body.Children.Add(_main);
            body.Children.Add(_countdown);
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1F, 0x29, 0x37)),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 10, 10, 10),
                Margin = new Thickness(12),
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Direction = 270, Opacity = 0.35 },
                Child = body,
            };

            var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            _dot.BeginAnimation(OpacityProperty, pulse);
            SizeChanged += (_, _) => Place(_placedFor);
        }

        private static Button MakeButton(string text, Color background, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                Margin = new Thickness(4, 0, 0, 0),
                Padding = new Thickness(12, 4, 12, 4),
                Background = new SolidColorBrush(background),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                FontSize = 12,
                Cursor = Cursors.Hand,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            b.Click += (_, _) => onClick();
            return b;
        }

        /// <summary>倒数模式：大数字 + 「N 秒后开始录制，请切到要操作的程序」+ 取消。</summary>
        public void Countdown(Action onCancel)
        {
            _onCancel = onCancel;
            _main.Visibility = Visibility.Collapsed;
            _countdown.Visibility = Visibility.Visible;
            if (!IsVisible)
            {
                Show();
            }
        }

        public void SetCountdown(int n)
        {
            _big.Text = n.ToString();
            _countText.Text = NativeStrings.T("demo.hud.countdown").Replace("{n}", n.ToString());
            Place(IntPtr.Zero);
        }

        public void Show(DemoIndicatorState state, string lang)
        {
            _countdown.Visibility = Visibility.Collapsed;
            _main.Visibility = Visibility.Visible;
            var color = state.Paused ? Amber : Red;
            _dot.Background = new SolidColorBrush(color);
            _state.Text = NativeStrings.T(state.Paused ? "demo.hud.paused" : "demo.hud.recording");
            _pause.Content = NativeStrings.T(state.Paused ? "demo.hud.resume" : "demo.hud.pause");
            _undo.IsEnabled = state.Count > 0;
            _undo.Opacity = state.Count > 0 ? 1 : 0.45;
            _count.Text = "· " + NativeStrings.T("demo.hud.steps").Replace("{n}", state.Count.ToString());
            if (state.Paused)
            {
                _line.Text = NativeStrings.T("demo.hud.pausedHint");
            }
            else if (state.Last is { } last)
            {
                _line.Text = NativeStrings.T("demo.hud.last").Replace("{step}", DemoDraft.Describe(last, lang));
            }
            else if (state.Count == 0)
            {
                _line.Text = NativeStrings.T(state.Source == "browser" ? "demo.hud.hintBrowser" : "demo.hud.hint");
            }
            ResetDiscard();
            if (!IsVisible)
            {
                Show();
            }
            Tick(state, DateTime.Now);
        }

        /// <summary>刚记下一步：下面那行换成这一步，亮一下。</summary>
        public void Recorded(string text)
        {
            _line.Text = NativeStrings.T("demo.hud.last").Replace("{step}", text);
            _line.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(400)));
        }

        public void Tick(DemoIndicatorState state, DateTime now)
        {
            var used = now - state.StartedAt;
            if (used < TimeSpan.Zero)
            {
                used = TimeSpan.Zero;
            }
            var left = state.Deadline - now;
            _clock.Text = $"{(int)used.TotalMinutes:00}:{used.Seconds:00}";
            if (left <= TimeSpan.FromMinutes(5))
            {
                _clock.Foreground = new SolidColorBrush(Amber);
                _clock.Text += "  " + NativeStrings.T("demo.hud.left").Replace("{m}", Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)).ToString());
            }
        }

        private void OnDiscard()
        {
            // 放弃要点两次，免得误点把录好的都扔了
            if (!_confirmDiscard)
            {
                _confirmDiscard = true;
                _discard.Content = NativeStrings.T("demo.hud.discardConfirm");
                _discard.Background = new SolidColorBrush(Red);
                _discard.Foreground = Brushes.White;
                return;
            }
            Clicked?.Invoke("discard");
        }

        private void ResetDiscard()
        {
            _confirmDiscard = false;
            _discard.Content = NativeStrings.T("demo.hud.discard");
            _discard.Background = Brushes.Transparent;
            _discard.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
        }

        /// <summary>放在目标窗口所在屏幕的下方居中（菜单、工具栏大多在上面，放下面挡得最少）；员工拖过就不再自动摆。</summary>
        public void PlaceNear(IntPtr target)
        {
            if (!_moved && target != _placedFor)
            {
                Place(target);
            }
            Raise();
        }

        private void Place(IntPtr target)
        {
            if (_moved || !IsVisible)
            {
                return;
            }
            _placedFor = target;
            var dpi = VisualTreeHelper.GetDpi(this);
            var screen = target != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(target) : System.Windows.Forms.Screen.PrimaryScreen;
            var area = screen is null
                ? SystemParameters.WorkArea
                : new Rect(screen.WorkingArea.Left / dpi.DpiScaleX, screen.WorkingArea.Top / dpi.DpiScaleY,
                    screen.WorkingArea.Width / dpi.DpiScaleX, screen.WorkingArea.Height / dpi.DpiScaleY);
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Bottom - ActualHeight - 8;
        }

        /// <summary>主窗口（置顶模式）、别的置顶窗口可能盖住控制条：隔一会儿重新压到最上面，不激活。</summary>
        private void Raise()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：点按钮不抢走正在录的窗口的焦点，不出现在 Alt+Tab 里
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x00000080);
        }
    }

    // ---------- 框线 ----------

    /// <summary>点穿的透明窗口，四周一圈红框，左上角一个标签。按物理像素摆在目标窗口外面一点。</summary>
    private sealed class RecFrame : Window
    {
        private readonly Border _border = new() { BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(8) };
        private readonly Border _tag = new() { CornerRadius = new CornerRadius(0, 0, 8, 0), Padding = new Thickness(10, 3, 10, 4), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        private readonly TextBlock _tagText = new() { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold };
        private RECT _placed;

        public RecFrame()
        {
            Title = "FlyknitBuddy";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            IsHitTestVisible = false;
            _tag.Child = _tagText;
            var grid = new Grid();
            grid.Children.Add(_border);
            grid.Children.Add(_tag);
            Content = grid;
        }

        public void SetPaused(bool paused, string title)
        {
            var color = paused ? Amber : Red;
            _border.BorderBrush = new SolidColorBrush(color);
            _border.Effect = new DropShadowEffect { Color = color, BlurRadius = 12, ShadowDepth = 0, Opacity = 0.6 };
            _tag.Background = new SolidColorBrush(color);
            var head = NativeStrings.T(paused ? "demo.frame.paused" : "demo.frame.recording");
            _tagText.Text = (paused ? "❚❚ " : "● ") + (title.Length > 0 ? $"{head} · {title}" : head);
        }

        public void Place(RECT r)
        {
            if (!IsVisible)
            {
                Show();
            }
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            // 每次都压到最上面（不激活）；位置没变时只调层次
            var same = r.Left == _placed.Left && r.Top == _placed.Top && r.Right == _placed.Right && r.Bottom == _placed.Bottom;
            _placed = r;
            const int pad = 3;
            SetWindowPos(hwnd, new IntPtr(-1), r.Left - pad, r.Top - pad, r.Right - r.Left + pad * 2, r.Bottom - r.Top + pad * 2,
                0x0010 | 0x0040 | (same ? 0x0001u | 0x0002u : 0u));
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：鼠标点穿，不抢焦点
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x00000020 | 0x00080000 | 0x08000000 | 0x00000080);
        }
    }

    // ---------- 记下一步时闪一下 ----------

    private sealed class Flash : Window
    {
        private readonly TextBlock _label = new() { Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold };

        public Flash()
        {
            Title = "FlyknitBuddy";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            IsHitTestVisible = false;
            var grid = new Grid();
            grid.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Red),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(0x22, Red.R, Red.G, Red.B)),
            });
            grid.Children.Add(new Border
            {
                Background = new SolidColorBrush(Red),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(-2, -2, 0, 0),
                Child = _label,
            });
            Content = grid;
        }

        public void Play(DemoBounds b, string label)
        {
            _label.Text = label;
            if (!IsVisible)
            {
                Show();
            }
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            const int pad = 4;
            SetWindowPos(hwnd, new IntPtr(-1), b.X - pad, b.Y - pad, b.Width + pad * 2, b.Height + pad * 2, 0x0010 | 0x0040);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(900)) { BeginTime = TimeSpan.FromMilliseconds(300) });
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x00000020 | 0x00080000 | 0x08000000 | 0x00000080);
        }
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
