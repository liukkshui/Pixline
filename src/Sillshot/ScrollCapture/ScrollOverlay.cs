namespace Sillshot.ScrollCapture;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Sillshot.Diagnostics;
using Sillshot.Interop;

/// <summary>长截图视觉状态：驱动选区外框色、状态指示灯与「自动滚/暂停」按钮外观。</summary>
public enum ScrollVisualState
{
    Normal,
    AutoScrolling,
    Warning,
}

/// <summary>
/// 长截图覆盖层（v0.5.8 选区外框 + v1.2.6 可点玻璃工具条 + 实时缩略预览条 + 状态边框反馈）。
///
/// 选区窗口与预览窗口均开启 <c>WS_EX_TRANSPARENT | WS_EX_LAYERED</c>（鼠标穿透）
/// 及 <c>WDA_EXCLUDEFROMCAPTURE</c>（截图排除）；
/// 工具条窗口开启 <c>WS_EX_NOACTIVATE</c> + <c>WDA_EXCLUDEFROMCAPTURE</c>，
/// 点按钮即可触发自动滚/暂停/完成/取消，且不抢占目标窗口焦点、不被截进长图。
/// </summary>
public sealed class ScrollOverlay : IDisposable
{
    /// <summary>选区边框粗细（DIP）。与常规截图一致。</summary>
    private const double SelectionThickness = 2.0;

    /// <summary>暗幕浓度：0x24 ≈ 14%，与常规截图一致。</summary>
    private const byte DimAlpha = 0x24;

    private static readonly Color DimColor = Color.FromArgb(DimAlpha, 0, 0, 0);
    private static readonly Brush BorderNormalBrush = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Brush BorderAutoBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    private static readonly Brush BorderWarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));
    private static readonly Brush DotNormalBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)));
    private static readonly Brush DotAutoBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    private static readonly Brush DotWarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));
    private static readonly Brush AutoIdleBg = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush AutoRunningBg = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private Window? _selectionWindow;
    private Window? _toolbar;
    private Window? _previewWindow;

    private Rectangle? _sel;
    private Border? _sizeTag;
    private TextBlock? _sizeText;
    private Ellipse? _statusDot;
    private TextBlock? _status;
    private TextBlock? _hint;
    private Button? _btnAuto;
    private Image? _previewImage;
    private ScrollViewer? _previewScroll;
    private TextBlock? _previewMeta;

    private Int32Rect _rectPx;
    private double _scale = 1.0;
    private bool _disposed;

    public event Action? Confirmed;
    public event Action? Cancelled;
    public event Action? AutoRequested;

    internal static bool ShowBorders = true;

    public void Show(Int32Rect rectPx, double scale)
    {
        Close();
        if (!(scale > 0)) throw new ArgumentOutOfRangeException(nameof(scale));

        _rectPx = rectPx;
        _scale = scale;

        BuildSelectionWindow();
        BuildPreviewWindow();
        BuildToolbar();
    }

    private void BuildSelectionWindow()
    {
        const double SaveMargin = 6.0;

        var left = _rectPx.X / _scale - SaveMargin;
        var top = _rectPx.Y / _scale - SaveMargin;
        var w = Math.Max(1.0, _rectPx.Width / _scale) + SaveMargin * 2;
        var h = Math.Max(1.0, _rectPx.Height / _scale) + SaveMargin * 2;

        var grid = new Grid { Background = Brushes.Transparent };

        if (ShowBorders)
        {
            _sel = new Rectangle
            {
                Stroke = BorderNormalBrush,
                StrokeThickness = SelectionThickness,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(SaveMargin - SelectionThickness / 2),
            };
            grid.Children.Add(_sel);

            var halo = new Rectangle
            {
                Stroke = new SolidColorBrush(DimColor),
                StrokeThickness = 4,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(SaveMargin - SelectionThickness - 2),
            };
            grid.Children.Add(halo);
        }

        _sizeText = new TextBlock
        {
            Text = $"{_rectPx.Width} × {_rectPx.Height}",
            Foreground = Brushes.White,
            FontSize = 11,
        };
        _sizeTag = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 3),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = _sizeText,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Margin = new Thickness(SaveMargin, 0, 0, 0),
        };
        grid.Children.Add(_sizeTag);

        _selectionWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = left,
            Top = top,
            Width = w,
            Height = h,
            Content = grid,
            IsHitTestVisible = false,
            Focusable = false,
            ShowActivated = false,
        };

        _selectionWindow.Loaded += (_, _) => ApplyPassThrough(_selectionWindow);
        _selectionWindow.Show();
    }

    /// <summary>
    /// 实时长图缩略预览条：优先贴在选区右侧外沿，右侧不够放左侧，全屏无侧边空隙时自动隐藏。
    /// 鼠标完全穿透 + WDA_EXCLUDEFROMCAPTURE，绝不挡操作也不进长图。
    /// </summary>
    private void BuildPreviewWindow()
    {
        const double previewW = 172.0;
        const double gap = 14.0;

        var left = _rectPx.X / _scale;
        var top = _rectPx.Y / _scale;
        var w = _rectPx.Width / _scale;
        var h = _rectPx.Height / _scale;
        var wa = SystemParameters.WorkArea;

        double px;
        if (left + w + gap + previewW <= wa.Right - 6)
            px = left + w + gap;
        else if (left - gap - previewW >= wa.Left + 6)
            px = left - gap - previewW;
        else
            return; // 选区几乎占满屏幕宽度，不强行遮挡内容

        var previewH = Math.Clamp(h, 220, Math.Min(560, wa.Height - 40));
        var py = Math.Clamp(top, wa.Top + 10, Math.Max(wa.Top + 10, wa.Bottom - previewH - 10));

        _previewMeta = new TextBlock
        {
            Text = "实时预览",
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 0, 0, 6),
        };

        _previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.Fant);

        _previewScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _previewImage,
            IsHitTestVisible = false,
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(_previewMeta);

        var imgHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0x44, 0x00, 0x00, 0x00)),
            ClipToBounds = true,
            Child = _previewScroll,
        };
        Grid.SetRow(imgHost, 1);
        layout.Children.Add(imgHost);

        var shell = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1A, 0x1A, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10),
            Margin = new Thickness(6),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.32,
                Color = Colors.Black,
            },
            Child = layout,
        };

        _previewWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = px - 6,
            Top = py - 6,
            Width = previewW + 12,
            Height = previewH + 12,
            Content = shell,
            IsHitTestVisible = false,
            Focusable = false,
            ShowActivated = false,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
        };

        _previewWindow.Loaded += (_, _) => ApplyPassThrough(_previewWindow);
        _previewWindow.Show();
    }

    private void BuildToolbar()
    {
        var left = _rectPx.X / _scale;
        var top = _rectPx.Y / _scale;
        var w = _rectPx.Width / _scale;
        var h = _rectPx.Height / _scale;
        var wa = SystemParameters.WorkArea;

        _statusDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = DotNormalBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        _status = new TextBlock
        {
            Text = "已抓首帧…",
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal };
        statusRow.Children.Add(_statusDot);
        statusRow.Children.Add(_status);

        _hint = new TextBlock
        {
            Text = "滚动页面拼接 · A 自动滚 · Enter 完成",
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var leftInfo = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
        };
        leftInfo.Children.Add(statusRow);
        leftInfo.Children.Add(_hint);

        _btnAuto = MakeToolbarButton("自动滚 (A)", AutoIdleBg, Colors.White, () => AutoRequested?.Invoke());
        var btnOk = MakeToolbarButton("完成", new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), Colors.White, () => Confirmed?.Invoke());
        var btnCancel = MakeToolbarButton("取消", new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), Color.FromRgb(0xD8, 0xD8, 0xE0), () => Cancelled?.Invoke());
        btnOk.Margin = new Thickness(6, 0, 0, 0);
        btnCancel.Margin = new Thickness(6, 0, 0, 0);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(_btnAuto);
        actions.Children.Add(btnOk);
        actions.Children.Add(btnCancel);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(leftInfo);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        var panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1C, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 9, 12, 9),
            Margin = new Thickness(10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 20,
                ShadowDepth = 5,
                Direction = 270,
                Opacity = 0.36,
                Color = Colors.Black,
            },
            Child = row,
        };

        const double toolbarW = 500.0;
        const double toolbarH = 76.0;

        // 优先放选区下方，放不下放上方，再放不下内浮于选区底部，且左右夹紧在工作区内。
        double toolbarTop;
        if (top + h + 8 + toolbarH <= wa.Bottom)
            toolbarTop = top + h + 4;
        else if (top - toolbarH - 4 >= wa.Top)
            toolbarTop = top - toolbarH - 4;
        else
            toolbarTop = Math.Max(wa.Top + 4, top + h - toolbarH - 8);

        var toolbarLeft = Math.Clamp(left + (w - toolbarW) / 2, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - toolbarW - 4));

        _toolbar = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            Focusable = false,
            Left = toolbarLeft,
            Top = toolbarTop,
            Width = toolbarW,
            Height = toolbarH,
            Content = panel,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
        };

        _toolbar.PreviewKeyDown += OnKeyDown;
        _toolbar.Loaded += (_, _) => ApplyToolWindow(_toolbar);
        _toolbar.Show();
    }

    private static Button MakeToolbarButton(string text, Brush background, Color foreground, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(11, 0, 11, 0),
            Background = background,
            Foreground = new SolidColorBrush(foreground),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Cursor = Cursors.Hand,
            Focusable = false,
            BorderThickness = new Thickness(0),
        };

        // 极简暗色圆角胶囊模板，悬停微提亮
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "Chrome";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });

        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        contentFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        contentFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        contentFactory.SetBinding(FrameworkElement.MarginProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        borderFactory.AppendChild(contentFactory);

        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86, "Chrome"));
        tpl.Triggers.Add(hoverTrigger);
        btn.Template = tpl;

        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Confirmed?.Invoke(); }
        else if (e.Key == Key.Escape) { e.Handled = true; Cancelled?.Invoke(); }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            AutoRequested?.Invoke();
        }
    }

    private static void ApplyPassThrough(Window win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;

            var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex |= NativeMethods.WS_EX_TRANSPARENT;
            ex |= NativeMethods.WS_EX_LAYERED;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            WindowCaptureExclusion.ExcludeFromCapture(hwnd);
        }
        catch (Exception ex) { Log.Error("设置选区窗口样式失败", ex); }
    }

    private static void ApplyToolWindow(Window win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;
            var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex |= NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            WindowCaptureExclusion.ExcludeFromCapture(hwnd);
        }
        catch (Exception ex) { Log.Error("设置覆盖层扩展样式失败", ex); }
    }

    public void UpdateStatus(string text) { if (_status is not null) _status.Text = text; }

    public void UpdateHint(string text) { if (_hint is not null) _hint.Text = text; }

    /// <summary>同步选区边框颜色、状态指示灯和「自动滚 / 暂停」按钮状态。</summary>
    public void SetVisualState(ScrollVisualState state)
    {
        if (_sel is not null)
        {
            _sel.Stroke = state switch
            {
                ScrollVisualState.AutoScrolling => BorderAutoBrush,
                ScrollVisualState.Warning => BorderWarnBrush,
                _ => BorderNormalBrush,
            };
        }
        if (_statusDot is not null)
        {
            _statusDot.Fill = state switch
            {
                ScrollVisualState.AutoScrolling => DotAutoBrush,
                ScrollVisualState.Warning => DotWarnBrush,
                _ => DotNormalBrush,
            };
        }
        if (_btnAuto is not null)
        {
            if (state == ScrollVisualState.AutoScrolling)
            {
                _btnAuto.Content = "暂停 (A)";
                _btnAuto.Background = AutoRunningBg;
            }
            else
            {
                _btnAuto.Content = "自动滚 (A)";
                _btnAuto.Background = AutoIdleBg;
            }
        }
    }

    /// <summary>刷新右侧实时缩略预览并自动滚到底部最新画面。</summary>
    public void UpdatePreview(BitmapSource image)
    {
        if (_previewImage is null || _previewMeta is null) return;
        _previewImage.Source = image;
        _previewMeta.Text = $"实时预览  {image.PixelWidth}×{image.PixelHeight}";
        if (_sizeText is not null) _sizeText.Text = $"{image.PixelWidth} × {image.PixelHeight}";
        _previewScroll?.ScrollToEnd();
    }

    internal static bool UseHideFallback = false;

    public void HideForCapture()
    {
        if (!UseHideFallback) return;
        try { if (_selectionWindow is not null) _selectionWindow.Visibility = Visibility.Hidden; } catch { }
        try { if (_previewWindow is not null) _previewWindow.Visibility = Visibility.Hidden; } catch { }
        try { if (_toolbar is not null) _toolbar.Visibility = Visibility.Hidden; } catch { }
    }

    public void RestoreAfterCapture()
    {
        if (!UseHideFallback) return;
        try { if (_selectionWindow is not null) _selectionWindow.Visibility = Visibility.Visible; } catch { }
        try { if (_previewWindow is not null) _previewWindow.Visibility = Visibility.Visible; } catch { }
        try { if (_toolbar is not null) _toolbar.Visibility = Visibility.Visible; } catch { }
    }

    public void Close()
    {
        if (_toolbar is not null) { try { _toolbar.Close(); } catch { } _toolbar = null; }
        if (_previewWindow is not null) { try { _previewWindow.Close(); } catch { } _previewWindow = null; }
        if (_selectionWindow is not null) { try { _selectionWindow.Close(); } catch { } _selectionWindow = null; }
        _sel = null;
        _sizeTag = null;
        _sizeText = null;
        _statusDot = null;
        _status = null;
        _hint = null;
        _btnAuto = null;
        _previewImage = null;
        _previewScroll = null;
        _previewMeta = null;
    }

    public void Dispose() { if (_disposed) return; _disposed = true; Close(); }
}
