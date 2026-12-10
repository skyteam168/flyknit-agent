using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Flyknit.Client.Windows;

/// <summary>
/// 托盘右键菜单：圆角卡片（参照豆包、千问的托盘菜单），替换原来 WinForms 的 ContextMenuStrip。
/// 顶部是图标和名字，下面分组列出常用操作，每项带图标、右侧显示快捷键或开关；跟随浅色 / 深色主题。
/// 点外面、按 Esc、点完一项都会关掉。位置按物理像素贴着鼠标（任务栏在哪边都能完整显示）。
/// </summary>
public sealed class TrayMenu : Window
{
    /// <summary>菜单里的一项。Toggle 不为 null 时右侧是开关，点了切换、菜单不关。</summary>
    public sealed record Item(string Glyph, string Text, Action OnClick, string Gesture = "", bool? Toggle = null, bool Danger = false);

    private static TrayMenu? _open;

    private readonly Palette _p;
    private readonly System.Drawing.Point _anchor;
    private bool _closing;

    private TrayMenu(string title, string subtitle, IReadOnlyList<Item?> items, string theme, System.Drawing.Point anchor)
    {
        _p = Palette.For(theme);
        _anchor = anchor;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowActivated = true;
        Opacity = 0;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13.5;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var stack = new StackPanel { MinWidth = 248 };
        stack.Children.Add(Header(title, subtitle));
        stack.Children.Add(Separator());
        foreach (var item in items)
        {
            stack.Children.Add(item is null ? Separator() : Row(item));
        }

        var card = new Border
        {
            Background = _p.Background,
            BorderBrush = _p.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(6),
            Margin = new Thickness(14, 10, 14, 18), // 留出阴影的位置
            Child = stack,
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = _p.Dark ? 0.5 : 0.18, Color = Color.FromRgb(0x10, 0x18, 0x28) },
            RenderTransform = new TranslateTransform(0, 6),
        };
        Content = card;

        Deactivated += (_, _) => CloseMenu();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseMenu();
            }
        };
        Loaded += (_, _) =>
        {
            Place();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            card.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            Activate();
        };
    }

    /// <summary>在鼠标位置（物理像素）弹出菜单；已经开着一个就先关掉。</summary>
    public static void ShowAt(string title, string subtitle, IReadOnlyList<Item?> items, string theme, System.Drawing.Point cursor)
    {
        _open?.CloseMenu();
        var menu = new TrayMenu(title, subtitle, items, theme, cursor);
        _open = menu;
        menu.Show();
    }

    private void CloseMenu()
    {
        if (_closing)
        {
            return;
        }
        _closing = true;
        if (_open == this)
        {
            _open = null;
        }
        Close();
    }

    // ---------- 内容 ----------

    private UIElement Header(string title, string subtitle)
    {
        var grid = new Grid { Margin = new Thickness(10, 8, 10, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var logo = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = _p.Accent,
            ClipToBounds = true,
            Child = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/Assets/flyknitbuddy.png")),
                Stretch = Stretch.UniformToFill,
            },
        };
        logo.Clip = new RectangleGeometry(new Rect(0, 0, 32, 32), 9, 9);
        grid.Children.Add(logo);
        var text = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, Foreground = _p.Text });
        if (subtitle.Length > 0)
        {
            text.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = _p.Subtle, Margin = new Thickness(0, 1, 0, 0) });
        }
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private UIElement Separator() => new Border { Height = 1, Margin = new Thickness(10, 4, 10, 4), Background = _p.Line };

    private UIElement Row(Item item)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = item.Glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            Foreground = item.Danger ? _p.Subtle : _p.Icon,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(icon);

        var label = new TextBlock { Text = item.Text, Foreground = _p.Text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        Action<bool>? setToggle = null;
        if (item.Toggle is { } on)
        {
            var (sw, set) = Switch(on);
            setToggle = set;
            Grid.SetColumn(sw, 2);
            grid.Children.Add(sw);
        }
        else if (item.Gesture.Length > 0)
        {
            var g = new TextBlock { Text = item.Gesture, Foreground = _p.Subtle, FontSize = 12, Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(g, 2);
            grid.Children.Add(g);
        }

        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 0, 10, 0),
            Height = 38,
            Cursor = Cursors.Hand,
            Child = grid,
        };
        row.MouseEnter += (_, _) =>
        {
            row.Background = item.Danger ? _p.DangerWash : _p.Hover;
            if (item.Danger)
            {
                label.Foreground = _p.Danger;
                icon.Foreground = _p.Danger;
            }
        };
        row.MouseLeave += (_, _) =>
        {
            row.Background = Brushes.Transparent;
            label.Foreground = _p.Text;
            icon.Foreground = item.Danger ? _p.Subtle : _p.Icon;
        };
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (setToggle is not null)
            {
                // 开关：就地切换，菜单留着（和系统托盘菜单的勾选项一样，员工能看到切换结果）
                var now = row.Tag is not true;
                row.Tag = now;
                setToggle(now);
                item.OnClick();
                return;
            }
            CloseMenu();
            // 等菜单关掉再执行（截图之类的要先让菜单从屏幕上消失）
            Dispatcher.BeginInvoke(item.OnClick, System.Windows.Threading.DispatcherPriority.Background);
        };
        row.Tag = item.Toggle ?? false;
        return row;
    }

    private (FrameworkElement View, Action<bool> Set) Switch(bool on)
    {
        var knob = new Ellipse { Width = 14, Height = 14, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0, 0, 0) };
        var knobMove = new TranslateTransform(on ? 16 : 0, 0);
        knob.RenderTransform = knobMove;
        var track = new Border
        {
            Width = 34,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = on ? _p.Accent : _p.SwitchOff,
            Margin = new Thickness(24, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid { Children = { knob } },
        };
        knob.VerticalAlignment = VerticalAlignment.Center;
        return (track, value =>
        {
            track.Background = value ? _p.Accent : _p.SwitchOff;
            knobMove.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(value ? 16 : 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase() });
        });
    }

    // ---------- 位置 ----------

    /// <summary>
    /// 贴着鼠标摆：默认在鼠标左上方（任务栏在底部时菜单往上长），放不下就翻到另一边，最后夹在工作区里。
    /// 用物理像素算、SetWindowPos 摆，多屏、不同缩放都不会错位。
    /// </summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var area = System.Windows.Forms.Screen.FromPoint(_anchor).WorkingArea;
        // 卡片四周留了阴影边距：让卡片（而不是透明边）贴着鼠标
        var padX = (int)(14 * dpi.DpiScaleX);
        var padTop = (int)(10 * dpi.DpiScaleY);
        var padBottom = (int)(18 * dpi.DpiScaleY);
        var x = _anchor.X - w + padX;
        if (x < area.Left)
        {
            x = _anchor.X - padX;
        }
        var y = _anchor.Y - h + padBottom;
        if (y < area.Top)
        {
            y = _anchor.Y - padTop;
        }
        x = Math.Max(area.Left, Math.Min(x, area.Right - w));
        y = Math.Max(area.Top, Math.Min(y, area.Bottom - h));
        SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010); // HWND_TOPMOST, SWP_NOSIZE | SWP_NOACTIVATE
        SetForegroundWindow(hwnd); // 托盘菜单要拿到前台，点别处时才会收到 Deactivated
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // ---------- 配色 ----------

    private sealed record Palette(bool Dark, Brush Background, Brush Border, Brush Line, Brush Text, Brush Subtle, Brush Icon,
        Brush Hover, Brush Accent, Brush SwitchOff, Brush Danger, Brush DangerWash)
    {
        public static Palette For(string theme)
        {
            var dark = theme == "dark" || (theme != "light" && SystemUsesDarkTheme());
            return dark
                ? new Palette(true, Hex("#F02A2D33"), Hex("#3A3F47"), Hex("#363B43"), Hex("#ECEEF1"), Hex("#8E959F"), Hex("#C6CBD2"),
                    Hex("#3A3F48"), Hex("#5B6CF0"), Hex("#59606B"), Hex("#FF8A80"), Hex("#4A2C2E"))
                : new Palette(false, Hex("#FAFFFFFF"), Hex("#E4E7EC"), Hex("#EDEFF3"), Hex("#1F2330"), Hex("#8B92A0"), Hex("#4A5262"),
                    Hex("#F1F3F7"), Hex("#3446C9"), Hex("#C9CED8"), Hex("#D93A3A"), Hex("#FDECEC"));
        }

        private static bool SystemUsesDarkTheme()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static SolidColorBrush Hex(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
    }
}
