namespace Sillshot.ScrollCapture;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;
using Sillshot.UI;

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
/// 自动模式优先选区外布局，让远控和录屏能看到浮层。标准模式使用系统捕获排除。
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
    private static readonly Color Ink = Color.FromRgb(30,40,56);
    private static readonly Brush TextInk = Freeze(new SolidColorBrush(Ink));
    private static readonly Brush GlassEdge = Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0xCC, 0xD5, 0xE2)));
    private static readonly Brush Frost = Freeze(new LinearGradientBrush(
        Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xEA, 0xF3, 0xF7, 0xFD), 70));

    private static readonly Brush AutoIdleBg = Freeze(new SolidColorBrush(Color.FromArgb(0x17, 0x16, 0x36, 0x62)));
    private static readonly Brush AutoRunningBg = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xDC, 0xA6)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private Window? _selectionWindow;
    private Window? _toolbar;
    private Window? _previewWindow;

    private Rectangle? _sel;
    private Border? _sizeTag;
    private TextBlock? _sizeText;
    private Ellipse? _statusDot;
    private TextBlock? _status;
    private TextBlock? _hint;
    private Button? _btnPause, _btnUndo;
    public event Action? UndoRequested;
    public event Action? PauseRequested;
    public bool HasPreview => _previewImage != null;
    public void SetPaused(bool paused)
    {
        if (_btnPause == null) return;
        if (_compact) SetIcon(_btnPause, paused ? Glyph.Resume : Glyph.Pause);
        else _btnPause.Content = paused ? "继续" : "暂停";
    }

    public void SetUndo(bool enabled)
    {
        if (_btnUndo == null) return;
        _btnUndo.IsEnabled = enabled;
        _btnUndo.Opacity = enabled ? 1 : .42;
    }
    private Button? _btnAuto;
    private Image? _previewImage;
    private ScrollViewer? _previewScroll;
    private TextBlock? _previewMeta;

    private Int32Rect _rectPx;
    private bool _streamed, _compact;
    internal bool HasToolbar => _toolbar != null;
    internal string DisplayMode { get; set; } = "auto";
    private static bool Exclude(Window window) =>
        WindowCaptureExclusion.ExcludeFromCapture(new WindowInteropHelper(window).Handle);
    private bool _disposed;

    public event Action? Confirmed;
    public event Action? Cancelled;
    public event Action? AlignRequested;
    public event Action? AutoRequested;
    public event Action? UpRequested;
    private Button? _up;

    internal static bool ShowBorders = true;

    public void Show(Int32Rect rectPx, double scale)
    {
        Close();
        if (!(scale > 0)) throw new ArgumentOutOfRangeException(nameof(scale));

        _rectPx = rectPx;


        var centerX = rectPx.X + rectPx.Width / 2;
        var centerY = rectPx.Y + rectPx.Height / 2;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(centerX,centerY));
        var (monitorWorkPx, monitorScale) = ScreenWorkArea.GetPhysicalWorkAreaAtPoint(centerX, centerY);
        var region = new PixelRect(rectPx.X,rectPx.Y,rectPx.Width,rectPx.Height);
        var layout = WindowSizing.ComputeScrollOverlayLayout(region,monitorWorkPx,monitorScale);
        bool Overlaps(PhysicalWindowPlacement p) => p.X < region.Right && p.X+p.WidthPx > region.Left &&
            p.Y < region.Bottom && p.Y+p.HeightPx > region.Top;
        // 远控软件可能直接镜像物理显示器，不可只靠虚拟显卡名称判断。
        if (Overlaps(layout.Toolbar))
            layout = WindowSizing.ForStreamedDisplay(layout,region,monitorWorkPx,monitorScale,null,1);
        bool outside = _streamed = DisplayMode switch
        {
            "standard" => false,
            "stream" => true,
            _ => !Overlaps(layout.Toolbar) || System.Windows.Forms.Screen.AllScreens.Length > 1
                || System.Windows.Forms.SystemInformation.TerminalServerSession
                || ScrollDisplay.IsStreamed(screen.DeviceName)
        };
        BuildSelectionWindow(layout.Selection);
        if (!outside && !Exclude(_selectionWindow!))
        {
            Close();
            outside = _streamed = true;
            BuildSelectionWindow(layout.Selection);
        }
        if (outside && Overlaps(layout.Toolbar))
        {
            var other = System.Windows.Forms.Screen.AllScreens
                .Where(m => m.DeviceName != screen.DeviceName).OrderByDescending(m => m.Primary).FirstOrDefault();
            if (other != null)
            {
                var bounds = other.Bounds;
                var (alternate,dpi) = ScreenWorkArea.GetPhysicalWorkAreaAtPoint(
                    bounds.Left+bounds.Width/2,bounds.Top+bounds.Height/2);
                layout = WindowSizing.ForStreamedDisplay(layout,region,monitorWorkPx,monitorScale,alternate,dpi);
            }
        }
        Log.Info($"长截图浮层 device={screen.DeviceName} scale={monitorScale} streamed={_streamed} " +
            $"region={region} toolbar={layout.Toolbar.X},{layout.Toolbar.Y} preview={layout.Preview != null}");

        if (layout.Preview is { } previewPlacement)
        {
            BuildPreviewWindow(previewPlacement);
            if (!outside && !Exclude(_previewWindow!))
                Log.Info("长截图：预览排除失败，预览已在选区外");
        }
        if (outside && Overlaps(layout.Toolbar))
        {
            Log.Info("长截图：无安全工具条位置，仅使用快捷键");
            return;
        }
        BuildToolbar(layout.Toolbar);
        if (outside || Exclude(_toolbar!) || !Overlaps(layout.Toolbar)) return;

        // Retry once in outside mode before the first live capture.
        var previous = DisplayMode;
        DisplayMode = "stream";
        try { Show(rectPx,scale); } finally { DisplayMode = previous; }
    }

    private void BuildSelectionWindow(PhysicalWindowPlacement placement)
    {
        const double SaveMargin = 6.0;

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
                Margin = new Thickness(_streamed ? 2 : SaveMargin - SelectionThickness / 2),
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
                Margin = new Thickness(_streamed ? 0 : SaveMargin - SelectionThickness - 2),
            };
            grid.Children.Add(halo);
        }

        _sizeText = new TextBlock
        {
            Text = $"{_rectPx.Width} × {_rectPx.Height}",
            Foreground = TextInk,
            FontSize = 11,
        };
        _sizeTag = new Border
        {
            Background = Frost,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 3),
            BorderBrush = GlassEdge,
            BorderThickness = new Thickness(1),
            Child = _sizeText,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Margin = new Thickness(SaveMargin, 0, 0, 0),
        };
        Action? clipBorder = null;
        if (!_streamed) grid.Children.Add(_sizeTag);
        else
        {
            // The toolbar already shows dimensions. Cut a transparent physical hole
            // with a 1px guard, including at fractional DPI and negative origins.
            clipBorder = () =>
            {
                if (grid.ActualWidth <= 0 || grid.ActualHeight <= 0) return;
                double dx = grid.ActualWidth / placement.WidthPx;
                double dy = grid.ActualHeight / placement.HeightPx;
                var outer = new Rect(0,0,grid.ActualWidth,grid.ActualHeight);
                var hole = new Rect((_rectPx.X-placement.X-1)*dx,(_rectPx.Y-placement.Y-1)*dy,
                    (_rectPx.Width+2)*dx,(_rectPx.Height+2)*dy);
                grid.Clip = new CombinedGeometry(GeometryCombineMode.Exclude,
                    new RectangleGeometry(outer),new RectangleGeometry(hole));
            };
            grid.SizeChanged += (_,_) => clipBorder();
        }

        _selectionWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            Content = grid,
            IsHitTestVisible = false,
            Focusable = false,
            ShowActivated = false,
        };

        ScreenWorkArea.AttachPhysicalPlacement(_selectionWindow, placement, topmost: true, noActivate: true);
        _selectionWindow.Loaded += (_, _) =>
        {
            clipBorder?.Invoke();
            ApplyPassThrough(_selectionWindow);
        };
        _selectionWindow.Show();
    }

    /// <summary>
    /// 实时长图缩略预览条：优先贴在选区右侧外沿，右侧不够放左侧，全屏无侧边空隙时自动隐藏。
    /// 鼠标完全穿透 + WDA_EXCLUDEFROMCAPTURE，绝不挡操作也不进长图。
    /// </summary>
    private void BuildPreviewWindow(PhysicalWindowPlacement placement)
    {
        _previewMeta = new TextBlock
        {
            Text = "实时预览",
            Foreground = new SolidColorBrush(Color.FromRgb(63,76,95)),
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
        RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.Linear);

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
        _previewMeta.TextTrimming = TextTrimming.CharacterEllipsis;
        if (placement.DipWidth < 120) _previewMeta.FontSize = 10;
        layout.Children.Add(_previewMeta);

        var imgHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            ClipToBounds = true,
            Child = _previewScroll,
        };
        Grid.SetRow(imgHost, 1);
        layout.Children.Add(imgHost);

        var shell = new Border
        {
            Background = Frost,
            BorderBrush = GlassEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10),
            Margin = new Thickness(6),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.16,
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
            Content = shell,
            IsHitTestVisible = false,
            Focusable = false,
            ShowActivated = false,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
        };

        ScreenWorkArea.AttachPhysicalPlacement(_previewWindow, placement, topmost: true, noActivate: true);
        _previewWindow.Loaded += (_, _) => ApplyPassThrough(_previewWindow);
        _previewWindow.Show();
    }

    private FrameworkElement BuildToolbarContent(bool vertical)
    {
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
            Foreground = TextInk,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal };
        statusRow.Children.Add(_statusDot);
        statusRow.Children.Add(_status);

        _hint = new TextBlock
        {
            Text = "A 向下 · Shift+A 向上 · Enter 完成",
            Foreground = new SolidColorBrush(Color.FromRgb(63,76,95)),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.None,
        };

        var leftInfo = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
        };
        leftInfo.Children.Add(statusRow);
        leftInfo.Children.Add(_hint);

        _btnAuto = MakeToolbarButton("向下 (A)", AutoIdleBg, Ink, () => AutoRequested?.Invoke());
        _up = MakeToolbarButton("向上",AutoIdleBg,Ink,() => UpRequested?.Invoke());
        _up.ToolTip = "向上自动滚动，或在聊天栏按 Shift+A";
        _up.Margin = new Thickness(5,0,0,0);
        _btnAuto.ToolTip = "向下自动滚动。也可将鼠标放在目标栏内按 A 锁定滚动位置";
        var btnOk = MakeToolbarButton("完成", new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), Colors.White, () => Confirmed?.Invoke());
        var btnCancel = MakeToolbarButton("取消", AutoIdleBg, Ink, () => Cancelled?.Invoke());
        btnOk.Margin = new Thickness(6, 0, 0, 0);
        btnCancel.Margin = new Thickness(6, 0, 0, 0);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _btnUndo = MakeToolbarButton("撤销",AutoIdleBg,Ink,() => UndoRequested?.Invoke());
        _btnPause = MakeToolbarButton("暂停",AutoIdleBg,Ink,() => PauseRequested?.Invoke());
        _btnUndo.ToolTip = "撤销上一次拼接 (Ctrl+Z)";
        _btnPause.ToolTip = "暂停或继续采集 (空格) · 右键手动对齐 (M)";
        _btnPause.PreviewMouseRightButtonUp += (_,e) => { e.Handled = true; AlignRequested?.Invoke(); };
        _btnPause.Margin = _btnAuto.Margin = new Thickness(5,0,0,0);
        SetUndo(false);
        actions.Children.Add(_btnUndo);
        actions.Children.Add(_btnPause);
        actions.Children.Add(_up);
        actions.Children.Add(_btnAuto);
        actions.Children.Add(btnOk);
        actions.Children.Add(btnCancel);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(leftInfo);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        if (vertical)
        {
            actions.Orientation = Orientation.Vertical;
            var icons = new[] { Glyph.Undo, Glyph.Pause, Glyph.Up, Glyph.Down, Glyph.Done, Glyph.Cancel };
            var tips = new[] { "撤销 Ctrl+Z", "暂停或继续 空格", "向上 Shift+A", "向下 A", "完成 Enter", "取消 Esc" };
            for (int i = 0; i < actions.Children.Count; i++)
            {
                var button = (Button)actions.Children[i];
                button.Margin = new Thickness(0,4,0,0);
                button.ToolTip = tips[i];
                System.Windows.Automation.AutomationProperties.SetName(button,tips[i]);
                if (_compact)
                {
                    button.Width = button.Height = 34;
                    button.Padding = new Thickness(0);
                    button.Margin = new Thickness(0, i is 2 or 4 ? 9 : 4, 0, 0);
                    SetIcon(button, icons[i]);
                }
            }
            row.ColumnDefinitions.Clear();
            Grid.SetColumn(actions,0);
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(actions,1);
            leftInfo.Margin = new Thickness(0,0,0,4);
            _status.FontSize = 11;
            _status.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
            _hint.Width = _compact ? 36 : 114;
            _hint.TextWrapping = TextWrapping.Wrap;
            _hint.MaxHeight = 44;
            _hint.TextTrimming = TextTrimming.CharacterEllipsis;
            _statusDot.Margin = new Thickness(0,0,4,0);
            statusRow.HorizontalAlignment = HorizontalAlignment.Center;
            if (_compact)
            {
                _statusDot.Margin = new Thickness(0,0,0,3);
                _hint.TextAlignment = TextAlignment.Center;
                _hint.Height = 28;
                _hint.Margin = new Thickness(0);
                leftInfo.Margin = new Thickness(0);
            }
        }

        // Measure the complete label and all six buttons before scaling. In particular,
        // mixed-DPI windows can initially have fewer available DIPs than requested.
        var panel = new Grid { MinWidth = 520, MinHeight = 64, Margin = new Thickness(10) };
        if (vertical)
        {
            panel.MinWidth = _compact ? 52 : 140;
            panel.MinHeight = 0;
            panel.Margin = new Thickness(6);
        }
        // Keep the shadow effect off the text and controls.
        panel.Children.Add(new Border
        {
            Background = Frost,
            BorderBrush = GlassEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 12, ShadowDepth = 2, Direction = 270,
                Opacity = 0.17, Color = Colors.Black,
            },
        });
        row.Margin = vertical ? new Thickness(8) : new Thickness(15, 8, 13, 8);
        row.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(row);
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            Child = panel,
        };
    }

    private void BuildToolbar(PhysicalWindowPlacement placement)
    {
        _compact = placement.DipWidth < 100;
        _toolbar = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            Focusable = false,
            Content = BuildToolbarContent(placement.DipHeight > placement.DipWidth),
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
        };

        ScreenWorkArea.AttachPhysicalPlacement(_toolbar, placement, topmost: true, noActivate: true);
        if (_compact) UpdateHint("滚动");
        _toolbar.PreviewKeyDown += OnKeyDown;
        _toolbar.Loaded += (_, _) => ApplyToolWindow(_toolbar);
        _toolbar.Show();
    }

    private enum Glyph { Undo, Pause, Resume, Up, Down, Stop, Done, Cancel }

    // A fixed 20-DIP artboard preserves optical weight and alignment at every DPI.
    private static void SetIcon(Button button, Glyph glyph)
    {
        if (button.Tag is Glyph current && current == glyph) return;
        button.Tag = glyph;
        var (data, tip) = glyph switch
        {
            Glyph.Undo => ("M7.5,3.8 L3,8.3 7.5,12.8 M3.5,8.3 H12.5 C18.5,8.3 18.5,16.3 12.5,16.3 H9", "撤销上次拼接 (Ctrl+Z)"),
            Glyph.Pause => ("M7,4.5 V15.5 M13,4.5 V15.5", "暂停 (空格)"),
            Glyph.Resume => ("M6,4.2 Q6,3.2 7,3.8 L16,9.3 Q17,10 16,10.7 L7,16.2 Q6,16.8 6,15.8 Z", "继续 (空格)"),
            Glyph.Up => ("M4,9.5 L10,3.5 16,9.5 M10,4 V16.5", "向上自动滚动 (Shift+A)"),
            Glyph.Down => ("M4,10.5 L10,16.5 16,10.5 M10,16 V3.5", "向下自动滚动 (A)"),
            Glyph.Stop => ("M6,4 H14 Q16,4 16,6 V14 Q16,16 14,16 H6 Q4,16 4,14 V6 Q4,4 6,4 Z", "停止自动滚动 (A)"),
            Glyph.Done => ("M3.5,10 L8,14.5 16.5,5.8", "完成 (Enter)"),
            Glyph.Cancel => ("M4.8,4.8 L15.2,15.2 M15.2,4.8 L4.8,15.2", "取消 (Esc)"),
            _ => throw new ArgumentOutOfRangeException(nameof(glyph))
        };
        bool filled = glyph is Glyph.Stop or Glyph.Resume;
        var ink = glyph switch
        {
            Glyph.Done => Brushes.White,
            Glyph.Stop => new SolidColorBrush(Color.FromRgb(148,67,0)),
            Glyph.Up or Glyph.Down => new SolidColorBrush(Color.FromRgb(13,94,184)),
            _ => TextInk
        };
        button.Content = new System.Windows.Shapes.Path
        {
            Width = 20, Height = 20, Stretch = Stretch.None, Data = Geometry.Parse(data),
            IsHitTestVisible = false, Fill = filled ? ink : null, Stroke = filled ? null : ink,
            StrokeThickness = glyph == Glyph.Pause ? 3 : glyph == Glyph.Done ? 2.4 : 1.9,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        button.Background = glyph switch
        {
            Glyph.Done => new SolidColorBrush(Color.FromRgb(0,119,245)),
            Glyph.Stop => AutoRunningBg,
            Glyph.Up or Glyph.Down => new SolidColorBrush(Color.FromArgb(200,215,233,255)),
            _ => new SolidColorBrush(Color.FromArgb(165,255,255,255))
        };
        button.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(button,tip);
    }

    private static Button MakeToolbarButton(string text, Brush background, Color foreground, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(8, 0, 8, 0),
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
        else if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.None)
        { e.Handled = true; AlignRequested?.Invoke(); }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            AutoRequested?.Invoke();
        }
    }

    private void ApplyPassThrough(Window win)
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


        }
        catch (Exception ex) { Log.Error("设置覆盖层扩展样式失败", ex); }
    }

    public void UpdateStatus(string text) { if (_status is not null) _status.Text = text; }

    public void UpdateHint(string text)
    {
        if (_hint == null || Equals(_hint.ToolTip,text)) return;
        _hint.ToolTip = text;
        if (!_compact) { _hint.Text = text; return; }
        var label = text.Split('·')[0].Trim();
        _hint.Text = label switch
        {
            "正在滚动" => "滚动中",
            "正在向上滚动" or "向上滚动" => "上滚",
            "正在向下滚动" or "向下滚动" => "下滚",
            "正在拼接" or "已向上拼接" or "已向下拼接" => "拼接中",
            "正在调整" => "调整中",
            "已接续" => "已接续",
            "已到顶部" => "到顶",
            "已到底部" => "到底",
            "滚动未响应" => "未响应",
            "请稍微回滚" => "请回滚",
            "建议手动滚动" or "手动滚动" or "已停止自动滚动" => "手动",
            "采集已暂停" => "已暂停",
            "当前帧未接上" => "请回滚",
            _ => label
        };
    }

    /// <summary>同步选区边框颜色、状态指示灯和「自动滚 / 暂停」按钮状态。</summary>
    private ScrollVisualState? _appliedState;
    public void SetVisualState(ScrollVisualState state)
    {
        if (_appliedState == state) return;
        _appliedState = state;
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
        if (_up != null) _up.Visibility = state == ScrollVisualState.AutoScrolling ? Visibility.Collapsed : Visibility.Visible;
        if (_btnAuto is not null)
        {
            if (_compact)
            {
                // Keep Done and Cancel stationary when the two direction buttons merge.
                bool running = state == ScrollVisualState.AutoScrolling;
                _btnAuto.Height = running ? 72 : 34;
                _btnAuto.Margin = new Thickness(0,running ? 9 : 4,0,0);
                SetIcon(_btnAuto,running ? Glyph.Stop : Glyph.Down);
                return;
            }
            if (state == ScrollVisualState.AutoScrolling)
            {
                _btnAuto.Content = "停止 (A)";
                _btnAuto.ToolTip = "停止自动滚动 (A)";
                _btnAuto.Background = AutoRunningBg;
            }
            else
            {
                _btnAuto.Content = "向下 (A)";
                _btnAuto.ToolTip = "向下滚动 (A)";
                _btnAuto.Background = AutoIdleBg;
            }
        }
    }

    /// <summary>刷新右侧实时缩略预览并自动滚到底部最新画面。</summary>
    public void UpdatePreview(BitmapSource image, int height, bool top)
    {
        if (_previewImage is null || _previewMeta is null) return;
        _previewImage.Source = image;
        _previewMeta.Text = _previewWindow?.Width < 160 ? $"{height} px" : $"{_rectPx.Width}×{height} · 约 {height / (double)Math.Max(1,_rectPx.Height):0.#} 屏";
        if (_sizeText is not null) _sizeText.Text = $"{_rectPx.Width} × {height}";
        if (top) _previewScroll?.ScrollToTop(); else _previewScroll?.ScrollToEnd();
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
        _appliedState = null;
        if (_toolbar is not null) { try { _toolbar.Close(); } catch { } _toolbar = null; }
        if (_previewImage is not null) _previewImage.Source = null;
        if (_previewWindow is not null) { try { _previewWindow.Close(); } catch { } _previewWindow = null; }
        if (_selectionWindow is not null) { try { _selectionWindow.Close(); } catch { } _selectionWindow = null; }
        _sel = null;
        _sizeTag = null;
        _sizeText = null;
        _statusDot = null;
        _status = null;
        _hint = null;
        _up = _btnPause = _btnUndo = _btnAuto = null;
        _previewImage = null;
        _previewScroll = null;
        _previewMeta = null;
    }

    public void Dispose() { if (_disposed) return; _disposed = true; Close(); }
}
