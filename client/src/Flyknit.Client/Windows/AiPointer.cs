using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Flyknit.Client.Windows;

/// <summary>
/// AI 鼠标（docs/computer-use.md「看得见 AI 在点哪里」）：AI 操作桌面程序时，屏幕上一个带「AI」说明的紫色光标
/// 从上一个位置滑到要点 / 要填的控件上，落下时一圈波纹，旁边写「AI 正在点『保存』」。
/// 和员工自己的鼠标分开：AI 用控件接口点的时候员工的鼠标不动。窗口点穿、不抢焦点，几秒没动作自己淡掉。
/// 位置按物理像素（本程序按每屏 DPI 感知，UIA 给的就是物理像素），用 SetWindowPos 摆。
/// </summary>
public sealed class AiPointer : Window
{
    private static readonly Color Indigo = Color.FromRgb(0x1E, 0x66, 0xFD);
    // 「指给我看」用绿色：员工一眼分得清「AI 在点」和「请你点这里」
    private static readonly Color Guide = Color.FromRgb(0x16, 0xA3, 0x4A);
    private readonly SolidColorBrush _fill = new(Indigo);
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromSeconds(1.6) };
    private readonly TextBlock _label = new() { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 };
    private readonly Ellipse _ring = new() { Width = 28, Height = 28, Stroke = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xFF)), StrokeThickness = 2, Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5) };
    private readonly DispatcherTimer _glide = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly DispatcherTimer _fade = new() { Interval = TimeSpan.FromSeconds(3.5) };
    // 光标尖在窗口里的位置（窗口左上角往里留出波纹的地方）
    private const int TipX = 16;
    private const int TipY = 16;
    private double _fromX, _fromY, _toX, _toY;
    private DateTime _glideStart;
    private bool _placed;

    public AiPointer()
    {
        Title = "FlyknitBuddy AI";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        IsHitTestVisible = false;
        Width = 340;
        Height = 64;

        var canvas = new Canvas();
        Canvas.SetLeft(_ring, TipX - 14);
        Canvas.SetTop(_ring, TipY - 14);
        _ring.RenderTransform = new ScaleTransform(1, 1);
        canvas.Children.Add(_ring);
        var arrow = new Path
        {
            Data = Geometry.Parse("M0,0 L0,19 L5.5,14 L9,22 L12.5,20.5 L9,13 L17,13 Z"),
            Fill = _fill,
            Stroke = Brushes.White,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1.5, Direction = 300, Opacity = 0.4 },
        };
        Canvas.SetLeft(arrow, TipX);
        Canvas.SetTop(arrow, TipY);
        canvas.Children.Add(arrow);
        var bubble = new Border
        {
            Background = _fill,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 4),
            Child = _label,
        };
        Canvas.SetLeft(bubble, TipX + 20);
        Canvas.SetTop(bubble, TipY + 18);
        canvas.Children.Add(bubble);
        Content = canvas;

        _glide.Tick += (_, _) => Step();
        _pulse.Tick += (_, _) => Ripple();
        _fade.Tick += (_, _) =>
        {
            _fade.Stop();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(400)));
        };
    }

    /// <summary>
    /// 滑到屏幕上的 (x, y)（物理像素），说明文字换成 <paramref name="text"/>。
    /// <paramref name="guide"/>：「指给我看」，绿色、一直停在那里一下下地闪（等员工自己点），不自己淡掉。
    /// </summary>
    public void MoveTo(int x, int y, string text, bool guide = false)
    {
        _label.Text = text;
        _fill.Color = guide ? Guide : Indigo;
        _pulse.Stop();
        if (guide)
        {
            _pulse.Start();
        }
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        if (!IsVisible)
        {
            Show();
        }
        if (!_placed)
        {
            // 第一次：从目标下方一点滑上来，员工能看到它「过来」
            _fromX = x - 60;
            _fromY = y + 80;
            _placed = true;
        }
        else
        {
            _fromX = _toX;
            _fromY = _toY;
        }
        _toX = x;
        _toY = y;
        _glideStart = DateTime.Now;
        _glide.Start();
        _fade.Stop();
        if (!guide)
        {
            _fade.Start();
        }
        Step();
    }

    public void HideNow()
    {
        _glide.Stop();
        _fade.Stop();
        _pulse.Stop();
        _placed = false;
        Hide();
    }

    private void Step()
    {
        var t = Math.Min(1, (DateTime.Now - _glideStart).TotalMilliseconds / 320);
        var e = 1 - Math.Pow(1 - t, 3); // 先快后慢
        Place((int)(_fromX + (_toX - _fromX) * e), (int)(_fromY + (_toY - _fromY) * e));
        if (t >= 1)
        {
            _glide.Stop();
            Ripple();
        }
    }

    private void Ripple()
    {
        var grow = new DoubleAnimation(0.4, 1.8, TimeSpan.FromMilliseconds(600));
        ((ScaleTransform)_ring.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        ((ScaleTransform)_ring.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        _ring.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, TimeSpan.FromMilliseconds(600)));
    }

    private void Place(int x, int y)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        // 只挪位置、压到最上面，不改大小、不激活
        SetWindowPos(hwnd, new IntPtr(-1), x - TipX, y - TipY, 0, 0, 0x0001 | 0x0010 | 0x0040);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：鼠标点穿，不抢焦点，不在 Alt+Tab 里
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x00000020 | 0x00080000 | 0x08000000 | 0x00000080);
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
