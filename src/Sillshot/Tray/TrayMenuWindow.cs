using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Sillshot.Core;
using Sillshot.Interop;
using Sillshot.UI;

namespace Sillshot.Tray;

/// <summary>托盘右键菜单的一项配置。</summary>
internal sealed record TrayMenuEntry(
    string Label,
    string Shortcut,
    string IconGeometry,
    Action? OnClick,
    bool Enabled = true,
    bool IsDanger = false);

/// <summary>
/// 与主页面视觉风格 100% 统一的 WPF 托盘右键菜单窗口。
/// 替代复古 WinForms ContextMenuStrip：圆角白底 + 柔和投影 + 线性矢量图标 + 浅蓝悬停高亮 + 多屏物理精确定位。
/// </summary>
internal sealed class TrayMenuWindow : Window
{
    private const double ShadowMarginH = 12;
    private const double ShadowMarginTop = 10;
    private const double ShadowMarginBottom = 14;

    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly PixelRect _workAreaPx;
    private readonly double _scale;
    private bool _closing;

    public TrayMenuWindow(
        int anchorX,
        int anchorY,
        IReadOnlyList<TrayMenuEntry[]> groups)
    {
        _anchorX = anchorX;
        _anchorY = anchorY;
        (_workAreaPx, _scale) = ScreenWorkArea.GetPhysicalWorkAreaAtPoint(anchorX, anchorY);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        var slide = new TranslateTransform(0, 4);
        var card = BuildCard(groups);
        card.RenderTransform = slide;
        Content = card;

        // 首次 Loaded 前隐藏在透明度 0，量完真实尺寸后用 SetWindowPos 物理定位再淡入，避免闪烁。
        Opacity = 0;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex | NativeMethods.WS_EX_TOOLWINDOW));
        };

        Loaded += (_, _) =>
        {
            PositionNearCursor();

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                NativeMethods.SetForegroundWindow(hwnd);
            Activate();
            Focus();

            if (SystemParameters.ClientAreaAnimation)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease });
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease });
            }
            else
            {
                Opacity = 1;
                slide.Y = 0;
            }
        };

        Deactivated += (_, _) => Dismiss();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Dismiss();
            }
        };
    }

    private Border BuildCard(IReadOnlyList<TrayMenuEntry[]> groups)
    {
        var stack = new StackPanel();
        stack.Children.Add(BuildHeader());
        stack.Children.Add(BuildSeparator());

        for (var g = 0; g < groups.Count; g++)
        {
            if (g > 0) stack.Children.Add(BuildSeparator());
            foreach (var entry in groups[g])
                stack.Children.Add(BuildItemRow(entry));
        }

        return new Border
        {
            Margin = new Thickness(ShadowMarginH, ShadowMarginTop, ShadowMarginH, ShadowMarginBottom),
            Background = new SolidColorBrush(Color.FromArgb(0xFC, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(4),
            MinWidth = 178,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 15,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.14,
                Color = Color.FromRgb(24, 37, 60),
            },
            Child = stack,
        };
    }

    private static FrameworkElement BuildHeader()
    {
        var header = new Grid { Margin = new Thickness(6, 3, 7, 3) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 与主界面左上角同款的纯黑极简晾衣绳矢量图标
        header.Children.Add(new Path
        {
            Width = 20, Height = 14, Stretch = Stretch.Uniform, Data = BrandMark.Symbol,
            Fill = new SolidColorBrush(Color.FromRgb(29,29,31)),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0)
        });

        var title = new TextBlock
        {
            Text = "轻幕",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var version = new TextBlock
        {
            Text = ReadVersionLabel(),
            FontFamily = new FontFamily("Segoe UI"), FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(110,119,135)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(version, 2);
        header.Children.Add(version);

        return header;
    }

    private static string ReadVersionLabel()
    {
        try
        {
            var asm = typeof(TrayMenuWindow).Assembly;
            var attrs = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyFileVersionAttribute), false);
            if (attrs.Length > 0 && attrs[0] is System.Reflection.AssemblyFileVersionAttribute fv &&
                !string.IsNullOrWhiteSpace(fv.Version))
            {
                var version = Version.TryParse(fv.Version, out var parsed) && parsed.Revision == 0
                    ? parsed.ToString(3) : fv.Version;
                return $"v{version}";
            }
            var v = asm.GetName().Version;
            return v is null ? "" : $"v{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return "";
        }
    }

    private static Border BuildSeparator() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF1)),
        Margin = new Thickness(8, 2, 8, 2),
    };

    private Border BuildItemRow(TrayMenuEntry entry)
    {
        var normalFg = new SolidColorBrush(Color.FromRgb(32, 39, 51));
        var normalIcon = new SolidColorBrush(Color.FromRgb(73, 84, 101));
        var hoverBg = new SolidColorBrush(entry.IsDanger ? Color.FromRgb(255, 239, 238) : Color.FromRgb(232, 242, 255));
        var hoverFg = new SolidColorBrush(entry.IsDanger ? Color.FromRgb(196, 45, 40) : Color.FromRgb(10, 94, 208));
        var shortcutNormal = new SolidColorBrush(Color.FromRgb(83, 96, 117));
        var keyBg = new SolidColorBrush(Color.FromRgb(242, 244, 248));
        var icon = new Path
        {
            Width = 24, Height = 24,
            Stretch = Stretch.None,
            Stroke = normalIcon,
            StrokeThickness = 1.85,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse(entry.IconGeometry),
            VerticalAlignment = VerticalAlignment.Center,

        };

        var label = new TextBlock
        {
            Text = entry.Label,
            FontSize = 12.5,
            Foreground = normalFg,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var shortcut = new TextBlock
        {
            Text = entry.Shortcut,
            FontSize = 11, FontFamily = new FontFamily("Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = shortcutNormal,

            VerticalAlignment = VerticalAlignment.Center,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Keep all glyphs on the same 24-unit artboard; never stretch individual path bounds.
        grid.Children.Add(new Viewbox
        {
            Width = 17, Height = 17, Margin = new Thickness(0,0,8,0),
            VerticalAlignment = VerticalAlignment.Center, Child = icon
        });
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        var key = new Border
        {
            Background = keyBg, CornerRadius = new CornerRadius(5),
            MinWidth = 40, Height = 17, Padding = new Thickness(6,0,6,0),
            Margin = new Thickness(10,0,0,0), VerticalAlignment = VerticalAlignment.Center,
            Child = shortcut, Visibility = string.IsNullOrWhiteSpace(entry.Shortcut) ? Visibility.Collapsed : Visibility.Visible
        };
        Grid.SetColumn(key, 2);
        grid.Children.Add(key);

        var row = new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 0, 6, 0),
            Margin = new Thickness(0),
            Background = Brushes.Transparent,
            Cursor = entry.Enabled ? Cursors.Hand : Cursors.Arrow,
            Opacity = entry.Enabled ? 1.0 : 0.43,
            Child = grid,
        };

        if (entry.Enabled)
        {
            row.MouseEnter += (_, _) =>
            {
                row.Background = hoverBg;
                label.Foreground = hoverFg;
                icon.Stroke = hoverFg;
                shortcut.Foreground = hoverFg;
                key.Background = Brushes.White;
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = Brushes.Transparent;
                label.Foreground = normalFg;
                icon.Stroke = normalIcon;
                shortcut.Foreground = shortcutNormal;
                key.Background = keyBg;
            };
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                var action = entry.OnClick;
                Dismiss();
                if (action is not null)
                    Dispatcher.BeginInvoke(action);
            };
        }

        return row;
    }

    private void PositionNearCursor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : _scale;

        var wPx = Math.Max(1, (int)Math.Round(ActualWidth * scale));
        var hPx = Math.Max(1, (int)Math.Round(ActualHeight * scale));
        var padPx = (int)Math.Round(ShadowMarginH * scale);
        var gapPx = (int)Math.Round(6 * scale);

        var placed = WindowSizing.PlacePopupNearCursor(_anchorX, _anchorY, wPx, hPx, _workAreaPx, padPx, gapPx);
        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            placed.Left, placed.Top, placed.Width, placed.Height,
            NativeMethods.SWP_NOACTIVATE);
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { /* 窗口可能已在关闭途中 */ }
    }
}
