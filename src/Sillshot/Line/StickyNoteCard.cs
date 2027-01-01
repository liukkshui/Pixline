using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.UI.Apple;

namespace Sillshot.Line;

/// <summary>
/// 新版便笺纸张卡片（纯 WPF 矢量绘制）：
/// - 干净圆角纸张底板 + 柔和纸面明暗渐变 + 克制纸张投影（去掉旧版生硬深色顶条）；
/// - 真实右下角卷边折角（切角纸面 + 折角下方投影 + 背面翻折渐变 + 柔和折痕线）；
/// - 舒适内边距（避开顶部夹子与右下折角）；短文本居中，多行左对齐，保留原始换行与空格；
/// - 长文本底部柔和渐隐，悬停 400ms 后平滑纵向浏览（至底部渐隐消失，移开平滑复位）。
/// </summary>
public sealed class StickyNoteCard : Grid
{
    public const double CornerRadiusPx = 8.0;

    private readonly Path _shadowLayer = new() { IsHitTestVisible = false };
    private readonly Path _paperLayer = new();
    private readonly Path _foldShadowLayer = new() { IsHitTestVisible = false };
    private readonly Path _foldBackLayer = new() { IsHitTestVisible = false };
    private readonly Path _creaseLine = new() { IsHitTestVisible = false, StrokeThickness = 0.85 };
    private readonly Border _textClipHost = new() { ClipToBounds = true, IsHitTestVisible = false };
    private readonly Canvas _textScrollCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly TextBlock _textBlock = new()
    {
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.None,
        IsHitTestVisible = false,
    };
    private readonly TranslateTransform _scrollTransform = new();
    private readonly LinearGradientBrush _fadeMask;
    private readonly DropShadowEffect _paperShadow = new()
    {
        BlurRadius = 18,
        ShadowDepth = 4,
        Opacity = 0.24,
        Color = Colors.Black,
        Direction = 270,
    };

    private string _colorKey = NotePalette.Butter;
    private string? _lastRenderedText;
    private bool _isOverflow;
    private double _overflowHeight;
    private double _scrollPos;
    private double _scrollTarget;
    private double _topFade;    // 0 = 顶部全清；1 = 顶部柔雾渐隐（已向下滚动）
    private double _botFade;    // 0 = 底部全清；1 = 底部柔雾渐隐（下方还有正文）
    private bool _inside;
    private bool _waiting;
    private long _lastTick;
    private DispatcherTimer? _panTimer;

    public DropShadowEffect PaperShadow => _paperShadow;
    public TextBlock TextElement => _textBlock;
    public string ColorKey => _colorKey;
    public bool IsBrowsing => _inside && _isOverflow;
    public bool IsOverflow => _isOverflow;
    public event Action? OverflowChanged;

    public StickyNoteCard()
    {
        SnapsToDevicePixels = false;
        ClipToBounds = false;

        _shadowLayer.Effect = _paperShadow;
        _fadeMask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 96),
            GradientStops = new GradientStopCollection
            {
                // 顶部动态柔雾渐入渐出（index 0, 1, 2）
                new(Colors.Black, 0.00),
                new(Colors.Black, 0.09),
                new(Colors.Black, 0.22),
                // 底部动态柔雾渐入渐出（index 3, 4, 5）
                new(Colors.Black, 0.74),
                new(Colors.Black, 0.88),
                new(Colors.Black, 1.00),
            }
        };

        _textBlock.RenderTransform = _scrollTransform;
        _textScrollCanvas.Children.Add(_textBlock);
        _textClipHost.Child = _textScrollCanvas;

        Children.Add(_shadowLayer);
        Children.Add(_paperLayer);
        Children.Add(_textClipHost);
        Children.Add(_foldShadowLayer);
        Children.Add(_foldBackLayer);
        Children.Add(_creaseLine);

        SizeChanged += (_, _) => RebuildGeometryAndOverflow();
        SetColor(_colorKey);
    }

    public void SetColor(string? colorKey)
    {
        var scheme = NotePalette.Get(colorKey);
        _colorKey = scheme.Key;

        var topColor = ParseColor(scheme.TopHex);
        var botColor = ParseColor(scheme.BottomHex);
        var foldBack = ParseColor(scheme.FoldBackHex);
        var crease = ParseColor(scheme.CreaseHex);
        var ink = ParseColor(scheme.InkHex);

        var paperBrush = new LinearGradientBrush(topColor, botColor, 65);
        paperBrush.Freeze();
        _paperLayer.Fill = paperBrush;
        _shadowLayer.Fill = paperBrush;

        var edgeBrush = new SolidColorBrush(Color.FromArgb(0x36, crease.R, crease.G, crease.B));
        edgeBrush.Freeze();
        _paperLayer.Stroke = edgeBrush;
        _paperLayer.StrokeThickness = 0.75;

        var foldBrush = new LinearGradientBrush(
            Lighten(foldBack, 0.14),
            Darken(foldBack, 0.06),
            225);
        foldBrush.Freeze();
        _foldBackLayer.Fill = foldBrush;

        var foldStroke = new SolidColorBrush(Color.FromArgb(0x55, crease.R, crease.G, crease.B));
        foldStroke.Freeze();
        _foldBackLayer.Stroke = foldStroke;
        _foldBackLayer.StrokeThickness = 0.55;

        var foldShadowBrush = new LinearGradientBrush(
            Color.FromArgb(0x42, 0x00, 0x00, 0x00),
            Color.FromArgb(0x00, 0x00, 0x00, 0x00),
            45);
        foldShadowBrush.Freeze();
        _foldShadowLayer.Fill = foldShadowBrush;

        var creaseBrush = new SolidColorBrush(Color.FromArgb(0x66, crease.R, crease.G, crease.B));
        creaseBrush.Freeze();
        _creaseLine.Stroke = creaseBrush;

        var inkBrush = new SolidColorBrush(ink);
        inkBrush.Freeze();
        _textBlock.Foreground = inkBrush;
    }

    public void SetContent(string? rawText, string fontFamily, double fontSizeDip, FontWeight weight, FontStyle style)
    {
        // 小卡片仅排版有界摘要，绝不对十万字便笺全量生成 TextBlock Runs；完整原文保存在 Shot.Text。
        var text = NoteTextPolicy.BuildCardPreviewText(
            rawText,
            NoteTextPolicy.LineNoteCardMaxChars,
            NoteTextPolicy.LineNoteCardMaxLines);
        var textChanged = _lastRenderedText is not null && !string.Equals(_lastRenderedText, text, StringComparison.Ordinal);
        _lastRenderedText = text;

        NoteTypography.Apply(_textBlock, text, fontFamily, fontSizeDip, weight, style, enforceLineHeight: false);

        // 保留原始换行和空格；短文本适当居中，多行或较长文本左对齐。
        var hasNewLine = text.Contains('\n');
        var isShort = !hasNewLine && text.Trim().Length <= 18;
        _textBlock.TextAlignment = isShort ? TextAlignment.Center : TextAlignment.Left;
        _textBlock.VerticalAlignment = isShort ? VerticalAlignment.Center : VerticalAlignment.Top;
        _textBlock.HorizontalAlignment = HorizontalAlignment.Stretch;

        ResetPan();
        RebuildGeometryAndOverflow();

        if (textChanged && IsLoaded && !Motion.Reduced)
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0.25, 1.0, Motion.Dur(160))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            _textClipHost.BeginAnimation(OpacityProperty, fade);
        }
    }

    public void OnPointerMove(Point localPoint)
    {
        if (!_isOverflow) return;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        if (h <= 0) return;

        var t = Math.Clamp(localPoint.Y / h, 0, 1);
        // 与长截图滑动行程一致：上 18% 稳停首行、下 18% 稳停末行，无需移到最边缘。
        var mapped = Math.Clamp((t - 0.18) / 0.64, 0, 1);
        _scrollTarget = mapped * _overflowHeight;

        if (!_inside)
        {
            _inside = _waiting = true;
            EnsureTimer();
            _panTimer!.Stop();
            _panTimer.Interval = TimeSpan.FromMilliseconds(160);
            _panTimer.Start();
        }
        else if (!_waiting && _panTimer is { IsEnabled: false })
        {
            StartPanLoop();
        }
    }

    public void OnPointerLeave()
    {
        if (!_inside) return;
        _inside = _waiting = false;
        _scrollTarget = 0;
        var targetBot = _isOverflow ? 1.0 : 0.0;
        if (_scrollPos > 0.5 || _topFade > 0.01 || Math.Abs(_botFade - targetBot) > 0.01) StartPanLoop();
        else _panTimer?.Stop();
    }

    public void ResetPan()
    {
        _panTimer?.Stop();
        _inside = _waiting = false;
        _scrollTarget = 0;
        _scrollPos = 0;
        _topFade = 0;
        _botFade = _isOverflow ? 1.0 : 0.0;
        _scrollTransform.Y = 0;
        UpdateFadeMask();
    }

    private void EnsureTimer()
    {
        if (_panTimer is not null) return;
        _panTimer = new DispatcherTimer(DispatcherPriority.Render);
        _panTimer.Tick += OnPanTick;
    }

    private void StartPanLoop()
    {
        if (Motion.Reduced)
        {
            _scrollPos = _scrollTarget;
            _topFade = _isOverflow && _scrollPos > 1.5 ? 1.0 : 0.0;
            _botFade = _isOverflow && _scrollPos < _overflowHeight - 1.5 ? 1.0 : 0.0;
            _scrollTransform.Y = -_scrollPos;
            UpdateFadeMask();
            return;
        }
        EnsureTimer();
        _lastTick = Environment.TickCount64;
        _panTimer!.Interval = TimeSpan.FromMilliseconds(16);
        _panTimer.Start();
    }

    private void OnPanTick(object? sender, EventArgs e)
    {
        if (_waiting)
        {
            _waiting = false;
            _panTimer?.Stop();
            if (Math.Abs(_scrollTarget - _scrollPos) > 0.5) StartPanLoop();
            return;
        }

        var now = Environment.TickCount64;
        var dt = Math.Max(1, now - _lastTick);
        _lastTick = now;
        var amount = SystemParameters.ClientAreaAnimation && !Motion.Reduced
            ? 1.0 - Math.Exp(-dt / 60.0)
            : 1.0;

        _scrollPos += (_scrollTarget - _scrollPos) * amount;
        if (Math.Abs(_scrollPos - _scrollTarget) < 0.35) _scrollPos = _scrollTarget;

        // 顶部/底部柔雾渐隐按滚动位置平滑过渡，避免任何一刀硬切。
        var topFadeTarget = _isOverflow && _scrollPos > 1.5 ? Math.Clamp(_scrollPos / 12.0, 0.0, 1.0) : 0.0;
        var remainBot = Math.Max(0.0, _overflowHeight - _scrollPos);
        var botFadeTarget = _isOverflow && remainBot > 1.5 ? Math.Clamp(remainBot / 12.0, 0.0, 1.0) : 0.0;

        _topFade += (topFadeTarget - _topFade) * amount;
        if (Math.Abs(_topFade - topFadeTarget) < 0.01) _topFade = topFadeTarget;

        _botFade += (botFadeTarget - _botFade) * amount;
        if (Math.Abs(_botFade - botFadeTarget) < 0.01) _botFade = botFadeTarget;

        _scrollTransform.Y = -_scrollPos;
        UpdateFadeMask();

        if (Math.Abs(_scrollPos - _scrollTarget) < 0.35 &&
            Math.Abs(_topFade - topFadeTarget) < 0.01 &&
            Math.Abs(_botFade - botFadeTarget) < 0.01)
        {
            _panTimer?.Stop();
        }
    }

    private void UpdateFadeMask()
    {
        if (!_isOverflow)
        {
            _textClipHost.OpacityMask = null;
            return;
        }
        _textClipHost.OpacityMask = _fadeMask;

        // 顶部渐隐：_topFade = 0 → 全不透明(255)；_topFade = 1 → 顶部平滑羽化至 0 完全透明。
        var top0 = (byte)Math.Round(255 * (1.0 - _topFade));
        var top1 = (byte)Math.Round(255 - 125 * _topFade);
        _fadeMask.GradientStops[0].Color = Color.FromArgb(top0, 0, 0, 0);
        _fadeMask.GradientStops[1].Color = Color.FromArgb(top1, 0, 0, 0);

        // 底部渐隐：_botFade = 1 → 底部平滑羽化至 0 完全透明；_botFade = 0 → 末行全清(255)。
        var bot1 = (byte)Math.Round(255 - 130 * _botFade);
        var bot0 = (byte)Math.Round(255 * (1.0 - _botFade));
        _fadeMask.GradientStops[4].Color = Color.FromArgb(bot1, 0, 0, 0);
        _fadeMask.GradientStops[5].Color = Color.FromArgb(bot0, 0, 0, 0);
    }

    private void RebuildGeometryAndOverflow()
    {
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w < 24 || h < 24) return;

        var r = CornerRadiusPx;
        var fold = Math.Clamp(Math.Min(w, h) * 0.15, 13.5, 18.0);

        // 主纸张轮廓（右下角斜切形成真实折角缺口，其余三角圆角）。
        var paperGeo = new StreamGeometry();
        using (var ctx = paperGeo.Open())
        {
            ctx.BeginFigure(new Point(r, 0), true, true);
            ctx.LineTo(new Point(w - r, 0), true, false);
            ctx.QuadraticBezierTo(new Point(w, 0), new Point(w, r), true, false);
            ctx.LineTo(new Point(w, h - fold), true, false);
            ctx.QuadraticBezierTo(new Point(w - fold * 0.25, h - fold * 0.18), new Point(w - fold, h), true, false);
            ctx.LineTo(new Point(r, h), true, false);
            ctx.QuadraticBezierTo(new Point(0, h), new Point(0, h - r), true, false);
            ctx.LineTo(new Point(0, r), true, false);
            ctx.QuadraticBezierTo(new Point(0, 0), new Point(r, 0), true, false);
        }
        paperGeo.Freeze();
        _paperLayer.Data = paperGeo;
        _shadowLayer.Data = paperGeo;

        // 折角翻起背面（略带弧度的纸角卷起）。
        var foldBackGeo = new StreamGeometry();
        using (var ctx = foldBackGeo.Open())
        {
            ctx.BeginFigure(new Point(w - fold, h), true, true);
            ctx.QuadraticBezierTo(
                new Point(w - fold * 0.86, h - fold * 0.72),
                new Point(w - fold * 0.72, h - fold * 0.78),
                true, false);
            ctx.QuadraticBezierTo(
                new Point(w - fold * 0.48, h - fold * 0.90),
                new Point(w, h - fold),
                true, false);
            ctx.QuadraticBezierTo(
                new Point(w - fold * 0.24, h - fold * 0.24),
                new Point(w - fold, h),
                true, false);
        }
        foldBackGeo.Freeze();
        _foldBackLayer.Data = foldBackGeo;

        // 折角下方投向纸面的局部柔和阴影。
        var foldShadowGeo = new StreamGeometry();
        using (var ctx = foldShadowGeo.Open())
        {
            ctx.BeginFigure(new Point(w - fold - 3.5, h), true, true);
            ctx.LineTo(new Point(w - fold * 0.72 - 3.0, h - fold * 0.78 - 2.5), true, false);
            ctx.LineTo(new Point(w, h - fold - 3.0), true, false);
            ctx.LineTo(new Point(w, h - fold), true, false);
            ctx.LineTo(new Point(w - fold * 0.72, h - fold * 0.78), true, false);
            ctx.LineTo(new Point(w - fold, h), true, false);
        }
        foldShadowGeo.Freeze();
        _foldShadowLayer.Data = foldShadowGeo;

        // 柔和折痕线。
        var creaseGeo = new StreamGeometry();
        using (var ctx = creaseGeo.Open())
        {
            ctx.BeginFigure(new Point(w - fold, h - 0.5), false, false);
            ctx.QuadraticBezierTo(
                new Point(w - fold * 0.62, h - fold * 0.62),
                new Point(w - 0.5, h - fold),
                true, false);
        }
        creaseGeo.Freeze();
        _creaseLine.Data = creaseGeo;

        // 紧凑舒适内边距：刚好避开夹子下缘与右下折角，避免上下空出过多空白。
        var padX = Math.Round(Math.Clamp(w * 0.068, 8.0, 11.5), 1);
        var padTop = Math.Round(Math.Clamp(h * 0.10, 10.5, 13.0), 1);
        var padBot = Math.Round(Math.Clamp(h * 0.065, 6.5, 9.0), 1);
        _textClipHost.Margin = new Thickness(padX, padTop, padX, padBot);
        var innerW = Math.Max(20, w - padX * 2);
        var innerH = Math.Max(20, h - padTop - padBot);
        _fadeMask.StartPoint = new Point(0, 0);
        _fadeMask.EndPoint = new Point(0, innerH);
        _textScrollCanvas.Width = innerW;
        _textScrollCanvas.Height = innerH;
        _textBlock.Width = innerW;
        _textBlock.Measure(new Size(innerW, double.PositiveInfinity));
        var desiredH = _textBlock.DesiredSize.Height;
        _textBlock.Height = Math.Max(innerH, desiredH);
        Canvas.SetLeft(_textBlock, 0);
        Canvas.SetTop(_textBlock, 0);
        _overflowHeight = Math.Max(0, desiredH - innerH);
        var nextOverflow = _overflowHeight > 2.0;
        var overflowChanged = nextOverflow != _isOverflow;
        _isOverflow = nextOverflow;

        if (!_isOverflow)
        {
            _scrollPos = 0;
            _scrollTarget = 0;
            _topFade = 0;
            _botFade = 0;
            _scrollTransform.Y = 0;
        }
        else
        {
            _scrollPos = Math.Clamp(_scrollPos, 0, _overflowHeight);
            _topFade = _scrollPos > 1.5 ? Math.Clamp(_scrollPos / 12.0, 0.0, 1.0) : 0.0;
            var remainBot = Math.Max(0.0, _overflowHeight - _scrollPos);
            _botFade = remainBot > 1.5 ? Math.Clamp(remainBot / 12.0, 0.0, 1.0) : 0.0;
        }
        UpdateFadeMask();
        if (overflowChanged) OverflowChanged?.Invoke();
    }

    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)Math.Clamp(c.R + (255 - c.R) * amount, 0, 255),
        (byte)Math.Clamp(c.G + (255 - c.G) * amount, 0, 255),
        (byte)Math.Clamp(c.B + (255 - c.B) * amount, 0, 255));

    private static Color Darken(Color c, double amount) => Color.FromRgb(
        (byte)Math.Clamp(c.R * (1 - amount), 0, 255),
        (byte)Math.Clamp(c.G * (1 - amount), 0, 255),
        (byte)Math.Clamp(c.B * (1 - amount), 0, 255));
}
