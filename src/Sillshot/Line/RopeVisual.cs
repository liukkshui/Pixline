using System.Windows;
using System.Windows.Media;
using Sillshot.Core;
using Sillshot.UI.Apple;

namespace Sillshot.Line;

/// <summary>绳子配色模式。Grey 为双层明暗边缘保护（高复杂/混合背景专用）。</summary>
public enum LineTone
{
    /// <summary>亮色：银灰绳，适合深色桌面。</summary>
    Light,
    /// <summary>暗色：石墨灰绳，适合浅色桌面。</summary>
    Dark,
    /// <summary>混合/复杂背景：深色外轮廓 + 中性灰内芯 + 细微高光。</summary>
    Grey,
}

/// <summary>
/// 横贯条子的微立体细腻编织柔性绳索（纯矢量多层叠加，缓存并 Freeze StreamGeometry 零每帧重建）。
/// - 默认空载且静止时保持完全笔直的水平线；
/// - 挂载图片/便笺后采用 Fritsch–Carlson 保单调三次埃尔米特样条（原生三次 BezierTo）呈现顺滑自然的微垂弧度；
/// - 四层细腻材质：柔和底层阴影 → 自适应对比轮廓 → 编织质感主体（含极克制微暗交织丝）→ 上沿细微高光丝；
/// - 支持黑白分屏有限节点局部平滑渐变，以及 240ms 可无缝打断的连续颜色过渡动画（零常驻 Rendering 订阅）。
/// </summary>
public sealed class RopeVisual : FrameworkElement
{
    public const double AnchorY = 28;   // 水平基准与夹子锚点对齐高度（两端与空绳都在此高度）
    public const double EdgeY = 28;     // 两端固定高度，与空绳基准一致（无台阶落差）
    public const double Sag = 5;        // 默认段间下垂量
    public const double MaxSag = 30;    // 挂满时最大下沉量上限
    public const double HeightPx = 40;

    private const double ColorTransitionDurationMs = 240.0;

    private static readonly DashStyle SubtleWeaveDash = CreateDashStyle();

    private static DashStyle CreateDashStyle()
    {
        var dash = new DashStyle(new[] { 2.4, 2.2 }, 0.0);
        dash.Freeze();
        return dash;
    }

    private Point[] _pegs = Array.Empty<Point>();
    private LineTone _tone = LineTone.Light;
    private double _bounceOffset;
    private double _baseY = AnchorY;
    private double _thicknessScale = RopeThicknessValue.NormalScale;
    private StreamGeometry? _cachedGeometry;
    private double _cachedWidth = -1;
    private double _cachedBounce = double.NaN;

    // 颜色样式与 240ms 连续平滑过渡状态（仅在过渡期内短暂挂载 CompositionTarget.Rendering）。
    private RopeColorStyle _displayStyle = RopeColorStyle.LightOnDarkPreset;
    private RopeColorStyle _fromStyle = RopeColorStyle.LightOnDarkPreset;
    private RopeColorStyle _targetStyle = RopeColorStyle.LightOnDarkPreset;
    private bool _transitionActive;
    private long _transitionStartTick;

    // 缓存当前显示样式对应的冻结画笔，静止帧 OnRender 零分配。
    private RopeColorStyle? _penStyleKey;
    private Pen? _shadowPen;
    private Pen? _outlinePen;
    private Pen? _bodyPen;
    private Pen? _weavePen;
    private Pen? _highlightPen;

    private static readonly TranslateTransform ShadowOffset = Offset(1.25);
    private static readonly TranslateTransform EdgeOffset = Offset(0.42);
    private static readonly TranslateTransform WeaveOffset = Offset(0.22);
    private static readonly TranslateTransform LightOffset = Offset(-0.45);

    private static TranslateTransform Offset(double y)
    {
        var t = new TranslateTransform(0, y);
        t.Freeze();
        return t;
    }

    private Point[] _orderedPegs = Array.Empty<Point>();
    private readonly List<Point> _keys = new();
    private double[] _slopes = Array.Empty<double>(), _tangents = Array.Empty<double>();

    public RopeVisual()
    {
        Unloaded += (_, _) => StopColorTransition();
    }

    /// <summary>当前绳索的水平基准高度（DIP），默认 28，小屏随屏幕比例自适应上移。</summary>
    public double BaseY
    {
        get => _baseY;
        set
        {
            if (Math.Abs(_baseY - value) <= 0.05) return;
            _baseY = value;
            _cachedGeometry = null;
            InvalidateVisual();
        }
    }

    /// <summary>绳子粗细缩放系数（0.80 = 细，1.00 = 标准，1.20 = 粗）。</summary>
    public double ThicknessScale
    {
        get => _thicknessScale;
        set
        {
            var next = Math.Clamp(value, 0.75, 1.35);
            if (Math.Abs(_thicknessScale - next) <= 0.001) return;
            _thicknessScale = next;
            _penStyleKey = null;
            InvalidateVisual();
        }
    }

    public LineTone Tone
    {
        get => _tone;
        set
        {
            var preset = PresetForTone(value);
            if (_tone == value && !_transitionActive && _displayStyle.VisuallyEquals(preset)) return;
            _tone = value;
            ApplyStyle(preset, animate: false);
        }
    }

    public RopeColorStyle CurrentStyle => _targetStyle;

    public bool UseLightForeground
    {
        get => _tone == LineTone.Light;
        set => Tone = value ? LineTone.Light : LineTone.Dark;
    }

    /// <summary>绳子整体回弹偏移（新增下沉 / 移除上弹），与夹子/卡片锚点同步。</summary>
    public double BounceOffset
    {
        get => _bounceOffset;
        set
        {
            if (Math.Abs(_bounceOffset - value) <= 0.01) return;
            _bounceOffset = value;
            InvalidateVisual();
        }
    }

    public static RopeColorStyle PresetForTone(LineTone tone) => tone switch
    {
        LineTone.Dark => RopeColorStyle.DarkOnLightPreset,
        LineTone.Grey => RopeColorStyle.ComplexPreset,
        _ => RopeColorStyle.LightOnDarkPreset,
    };

    public static LineTone ToneForStyle(RopeColorStyle style) => style.Mode switch
    {
        RopeVisualMode.DarkOnLight => LineTone.Dark,
        RopeVisualMode.ComplexDualOutline => LineTone.Grey,
        RopeVisualMode.SplitGradient => style.GlobalBackgroundLuminance < 0.5 ? LineTone.Light : LineTone.Dark,
        _ => LineTone.Light,
    };

    /// <summary>
    /// 应用新的智能配色（支持单色、复杂双层轮廓、黑白分屏平滑渐变）。
    /// 当新颜色在过渡途中到达时，直接从当前实际显示颜色继续过渡，绝不跳回初始色。
    /// </summary>
    public void ApplyStyle(RopeColorStyle style, bool animate)
    {
        _tone = ToneForStyle(style);
        if (_targetStyle.VisuallyEquals(style) && (!_transitionActive || !animate))
        {
            if (!animate && !_displayStyle.VisuallyEquals(style))
            {
                StopColorTransition();
                _displayStyle = style;
                _fromStyle = style;
                _targetStyle = style;
                InvalidateVisual();
            }
            return;
        }

        if (!animate || Motion.Reduced || !IsLoaded || !IsVisible)
        {
            StopColorTransition();
            _fromStyle = style;
            _targetStyle = style;
            _displayStyle = style;
            InvalidateVisual();
            return;
        }

        // 从当前正在显示的中间帧起跳，保证连续过渡不跳色。
        _fromStyle = _displayStyle;
        _targetStyle = style;
        _transitionStartTick = Environment.TickCount64;
        if (!_transitionActive)
        {
            _transitionActive = true;
            CompositionTarget.Rendering += OnColorTransitionFrame;
        }
    }

    public void StopColorTransition()
    {
        if (!_transitionActive) return;
        _transitionActive = false;
        CompositionTarget.Rendering -= OnColorTransitionFrame;
    }

    private void OnColorTransitionFrame(object? sender, EventArgs e)
    {
        if (!_transitionActive) return;
        var elapsed = Environment.TickCount64 - _transitionStartTick;
        var rawT = Math.Clamp(elapsed / ColorTransitionDurationMs, 0.0, 1.0);
        // CubicEase Out：起手柔和、落位自然。
        var inv = 1.0 - rawT;
        var eased = 1.0 - inv * inv * inv;

        _displayStyle = RopeColorStyle.Lerp(_fromStyle, _targetStyle, eased);
        InvalidateVisual();

        if (rawT >= 1.0)
        {
            _displayStyle = _targetStyle;
            StopColorTransition();
        }
    }

    public void Layout(double width, IReadOnlyList<double> centers)
        => Layout(width, centers, null);

    public void Layout(double width, IReadOnlyList<double> centers, IReadOnlyList<double>? sags)
    {
        bool changed = _pegs.Length != centers.Count;
        if (changed) _pegs = new Point[centers.Count];
        for (var i = 0; i < centers.Count; i++)
        {
            var sagY = sags is { Count: > 0 } ? sags[i] : Sag;
            var point = new Point(centers[i], _baseY + sagY);
            changed |= point != _pegs[i];
            _pegs[i] = point;
        }
        if (!changed && Width == width && Height == _baseY + MaxSag + 10) return;
        if (changed) _orderedPegs = _pegs.OrderBy(p => p.X).ToArray();
        Width = width;
        Height = _baseY + MaxSag + 10;
        _cachedGeometry = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = Width > 0 ? Width : ActualWidth;
        if (w <= 0) return;

        var geo = GetOrBuildGeometry(w);
        EnsurePensForDisplayStyle();

        // 1. 底层：极轻微柔和阴影
        dc.PushTransform(ShadowOffset);
        dc.DrawGeometry(null, _shadowPen, geo);
        dc.Pop();

        // 2. 边缘：根据背景自适应的对比轮廓（复杂背景自动增强双层轮廓保护）
        if (_displayStyle.Mode == RopeVisualMode.ComplexDualOutline)
        {
            dc.DrawGeometry(null, _outlinePen, geo);
        }
        else
        {
            dc.PushTransform(EdgeOffset);
            dc.DrawGeometry(null, _outlinePen, geo);
            dc.Pop();
        }

        // 3. 主体：带细腻编织明暗变化的绳索主体
        dc.DrawGeometry(null, _bodyPen, geo);
        dc.PushTransform(WeaveOffset);
        dc.DrawGeometry(null, _weavePen, geo);
        dc.Pop();

        // 4. 上层：沿绳索方向延伸的细微高光丝
        dc.PushTransform(LightOffset);
        dc.DrawGeometry(null, _highlightPen, geo);
        dc.Pop();
    }

    private void EnsurePensForDisplayStyle()
    {
        if (ReferenceEquals(_penStyleKey, _displayStyle) && _bodyPen is not null)
            return;

        _penStyleKey = _displayStyle;
        var s = _displayStyle;
        var isComplex = s.Mode == RopeVisualMode.ComplexDualOutline;

        var k = _thicknessScale;
        var shadowThickness = (isComplex ? 2.75 : 2.50) * k;
        var outlineThickness = (isComplex ? 2.55 : 2.10) * k;
        var bodyThickness = (isComplex ? 1.48 : 1.90) * k;
        var weaveThickness = (isComplex ? 0.90 : 1.05) * k;
        var hlThickness = (isComplex ? 0.56 : 0.62) * k;

        if (s.UseGradient)
        {
            _shadowPen = CreateGradientPen(s.Stops, static st => st.Shadow, shadowThickness);
            _outlinePen = CreateGradientPen(s.Stops, static st => st.Outline, outlineThickness);
            _bodyPen = CreateGradientPen(s.Stops, static st => st.Body, bodyThickness);
            _weavePen = CreateGradientPen(s.Stops, static st => st.WeaveAccent, weaveThickness, SubtleWeaveDash);
            _highlightPen = CreateGradientPen(s.Stops, static st => st.Highlight, hlThickness);
        }
        else
        {
            _shadowPen = CreatePen(ToWpf(s.Shadow), shadowThickness);
            _outlinePen = CreatePen(ToWpf(s.Outline), outlineThickness);
            _bodyPen = CreatePen(ToWpf(s.Body), bodyThickness);
            _weavePen = CreatePen(ToWpf(s.WeaveAccent), weaveThickness, SubtleWeaveDash);
            _highlightPen = CreatePen(ToWpf(s.Highlight), hlThickness);
        }
    }

    private static Color ToWpf(RgbaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    private static Pen CreateGradientPen(
        RopeColorStop[] stops,
        Func<RopeColorStop, RgbaColor> selector,
        double thickness,
        DashStyle? dashStyle = null)
    {
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
        };
        for (var i = 0; i < stops.Length; i++)
        {
            grad.GradientStops.Add(new GradientStop(ToWpf(selector(stops[i])), stops[i].Offset));
        }
        grad.Freeze();

        var pen = new Pen(grad, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (dashStyle is not null)
        {
            pen.DashStyle = dashStyle;
            pen.DashCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }

    private StreamGeometry GetOrBuildGeometry(double w)
    {
        if (_cachedGeometry is not null &&
            Math.Abs(_cachedWidth - w) < 0.05 &&
            Math.Abs(_cachedBounce - _bounceOffset) < 0.05)
        {
            return _cachedGeometry;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (_pegs.Length == 0)
            {
                // 默认空绳静止时保持完全笔直水平线；刚清空的瞬间允许柔和回弹并收敛回直线。
                ctx.BeginFigure(new Point(0, _baseY), false, false);
                if (Math.Abs(_bounceOffset) < 0.02)
                {
                    ctx.LineTo(new Point(w, _baseY), true, false);
                }
                else
                {
                    var midY = _baseY + _bounceOffset * 1.333;
                    ctx.QuadraticBezierTo(
                        new Point(w / 2.0, midY),
                        new Point(w, _baseY),
                        true, true);
                }
            }
            else
            {
                var keys = BuildOrderedKeys(w);
                ctx.BeginFigure(keys[0], false, false);
                if (keys.Count == 2)
                {
                    ctx.LineTo(keys[1], true, false);
                }
                else
                {
                    var tangents = ComputeMonotoneTangents(keys);
                    for (var i = 0; i < keys.Count - 1; i++)
                    {
                        var p0 = keys[i];
                        var p1 = keys[i + 1];
                        var dx = p1.X - p0.X;
                        var c1 = new Point(p0.X + dx / 3.0, p0.Y + tangents[i] * dx / 3.0);
                        var c2 = new Point(p1.X - dx / 3.0, p1.Y - tangents[i + 1] * dx / 3.0);
                        ctx.BezierTo(c1, c2, p1, true, true);
                    }
                }
            }
        }
        geo.Freeze();

        _cachedGeometry = geo;
        _cachedWidth = w;
        _cachedBounce = _bounceOffset;
        return geo;
    }

    private List<Point> BuildOrderedKeys(double w)
    {
        var keys = _keys;
        keys.Clear();
        keys.Add(new Point(0, _baseY));
        foreach (var p in _orderedPegs)
        {
            if (p.X <= 1.0 || p.X >= w - 1.0) continue;
            var candidate = new Point(p.X, p.Y + _bounceOffset);
            if (keys.Count > 1 && Math.Abs(candidate.X - keys[^1].X) < 1.0)
            {
                // 合并几乎重合的节点，避免斜率分母过小产生尖刺。
                var prev = keys[^1];
                keys[^1] = new Point((prev.X + candidate.X) * 0.5, Math.Max(prev.Y, candidate.Y));
            }
            else
            {
                keys.Add(candidate);
            }
        }
        keys.Add(new Point(w, _baseY));
        return keys;
    }

    /// <summary>
    /// Fritsch–Carlson 保单调三次埃尔米特切线计算，确保非均匀间距下绳弧顺滑自然、无鼓包反翘。
    /// </summary>
    private double[] ComputeMonotoneTangents(IReadOnlyList<Point> keys)
    {
        var n = keys.Count;
        if (_tangents.Length < n)
        {
            _tangents = new double[n];
            _slopes = new double[n - 1];
        }
        var m = _tangents;
        var d = _slopes;

        for (var i = 0; i < n - 1; i++)
        {
            var dx = keys[i + 1].X - keys[i].X;
            d[i] = dx > 1e-6 ? (keys[i + 1].Y - keys[i].Y) / dx : 0.0;
        }

        m[0] = d[0];
        m[n - 1] = d[n - 2];

        for (var i = 1; i < n - 1; i++)
        {
            if (d[i - 1] * d[i] <= 0)
            {
                m[i] = 0.0;
            }
            else
            {
                m[i] = (d[i - 1] + d[i]) * 0.5;
            }
        }

        for (var i = 0; i < n - 1; i++)
        {
            if (Math.Abs(d[i]) < 1e-9)
            {
                m[i] = 0.0;
                m[i + 1] = 0.0;
                continue;
            }

            var a = m[i] / d[i];
            var b = m[i + 1] / d[i];
            var s = a * a + b * b;
            if (s > 9.0)
            {
                var tau = 3.0 / Math.Sqrt(s);
                m[i] = tau * a * d[i];
                m[i + 1] = tau * b * d[i];
            }
        }

        return m;
    }

    private static Pen CreatePen(Color color, double thickness, DashStyle? dashStyle = null)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (dashStyle is not null)
        {
            pen.DashStyle = dashStyle;
            pen.DashCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }
}
