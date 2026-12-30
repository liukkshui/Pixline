using System.Windows;
using System.Windows.Media;

namespace Sillshot.Line;

/// <summary>绳子配色模式。Grey 为双层明暗边缘保护（高复杂/混合背景专用）。</summary>
public enum LineTone
{
    /// <summary>亮色：银白绳，适合深色桌面。</summary>
    Light,
    /// <summary>暗色：石墨灰绳，适合浅色桌面。</summary>
    Dark,
    /// <summary>混合/复杂背景：深色外轮廓 + 银灰内芯 + 细微高光。</summary>
    Grey,
}

/// <summary>
/// 横贯条子的微立体柔性绳索（纯矢量多层叠加，缓存并 Freeze StreamGeometry 零每帧重建）。
/// - 默认空载且静止时保持完全笔直的水平线；
/// - 挂载图片/便笺后采用 Fritsch–Carlson 保单调三次埃尔米特样条（原生三次 BezierTo）呈现顺滑自然的微垂弧度；
/// - 主体视觉粗细约 1.9 DIP，具备上沿高光、主体色、下沿暗部与克制柔影。
/// </summary>
public sealed class RopeVisual : FrameworkElement
{
    public const double AnchorY = 28;   // 水平基准与夹子锚点对齐高度（两端与空绳都在此高度）
    public const double EdgeY = 28;     // 两端固定高度，与空绳基准一致（无台阶落差）
    public const double Sag = 5;        // 默认段间下垂量
    public const double MaxSag = 30;    // 挂满时最大下沉量上限
    public const double HeightPx = 40;

    // --- 浅色背景：石墨灰微立体绳 ---
    private static readonly Pen DarkShadowPen = CreatePen(Color.FromArgb(0x22, 0x00, 0x00, 0x00), 2.5);
    private static readonly Pen DarkUnderPen = CreatePen(Color.FromArgb(0x8C, 0x25, 0x29, 0x30), 1.95);
    private static readonly Pen DarkBodyPen = CreatePen(Color.FromArgb(0xF2, 0x4A, 0x50, 0x5A), 1.85);
    private static readonly Pen DarkHighlightPen = CreatePen(Color.FromArgb(0x6E, 0xC2, 0xCB, 0xD8), 0.65);

    // --- 深色背景：银白微立体绳 ---
    private static readonly Pen LightShadowPen = CreatePen(Color.FromArgb(0x48, 0x00, 0x00, 0x00), 2.7);
    private static readonly Pen LightUnderPen = CreatePen(Color.FromArgb(0x88, 0x78, 0x82, 0x92), 1.95);
    private static readonly Pen LightBodyPen = CreatePen(Color.FromArgb(0xF5, 0xE2, 0xE7, 0xF0), 1.85);
    private static readonly Pen LightHighlightPen = CreatePen(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), 0.70);

    // --- 混合/复杂背景：双层明暗边缘保护 ---
    private static readonly Pen GreyShadowPen = CreatePen(Color.FromArgb(0x34, 0x00, 0x00, 0x00), 2.9);
    private static readonly Pen GreyOutlinePen = CreatePen(Color.FromArgb(0xDC, 0x27, 0x2C, 0x34), 2.45);
    private static readonly Pen GreyCorePen = CreatePen(Color.FromArgb(0xF5, 0xD6, 0xDC, 0xE6), 1.35);
    private static readonly Pen GreyHighlightPen = CreatePen(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF), 0.58);

    private Point[] _pegs = Array.Empty<Point>();
    private LineTone _tone = LineTone.Light;
    private double _bounceOffset;
    private double _baseY = AnchorY;
    private StreamGeometry? _cachedGeometry;
    private double _cachedWidth = -1;
    private double _cachedBounce = double.NaN;
    private string _cachedPegKey = string.Empty;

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

    public LineTone Tone
    {
        get => _tone;
        set
        {
            _tone = value;
            InvalidateVisual();
        }
    }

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

    public void Layout(double width, IReadOnlyList<double> centers)
        => Layout(width, centers, null);

    public void Layout(double width, IReadOnlyList<double> centers, IReadOnlyList<double>? sags)
    {
        _pegs = new Point[centers.Count];
        for (var i = 0; i < centers.Count; i++)
        {
            var sagY = sags is { Count: > 0 } ? sags[i] : Sag;
            _pegs[i] = new Point(centers[i], _baseY + sagY);
        }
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
        var (shadowPen, underPen, bodyPen, hlPen) = _tone switch
        {
            LineTone.Dark => (DarkShadowPen, DarkUnderPen, DarkBodyPen, DarkHighlightPen),
            LineTone.Grey => (GreyShadowPen, GreyOutlinePen, GreyCorePen, GreyHighlightPen),
            _ => (LightShadowPen, LightUnderPen, LightBodyPen, LightHighlightPen),
        };

        // 1. 柔和投影层
        dc.PushTransform(new TranslateTransform(0, 1.35));
        dc.DrawGeometry(null, shadowPen, geo);
        dc.Pop();

        // 2. 下沿暗部/轮廓层
        dc.PushTransform(new TranslateTransform(0, 0.50));
        dc.DrawGeometry(null, underPen, geo);
        dc.Pop();

        // 3. 绳索主体层
        dc.DrawGeometry(null, bodyPen, geo);

        // 4. 上沿高光丝层
        dc.PushTransform(new TranslateTransform(0, -0.48));
        dc.DrawGeometry(null, hlPen, geo);
        dc.Pop();
    }

    private StreamGeometry GetOrBuildGeometry(double w)
    {
        var pegKey = BuildPegKey();
        if (_cachedGeometry is not null &&
            Math.Abs(_cachedWidth - w) < 0.05 &&
            Math.Abs(_cachedBounce - _bounceOffset) < 0.05 &&
            string.Equals(_cachedPegKey, pegKey, StringComparison.Ordinal))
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
        _cachedPegKey = pegKey;
        return geo;
    }

    private List<Point> BuildOrderedKeys(double w)
    {
        var keys = new List<Point>(_pegs.Length + 2) { new(0, _baseY) };
        foreach (var p in _pegs.OrderBy(p => p.X))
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
    private static double[] ComputeMonotoneTangents(IReadOnlyList<Point> keys)
    {
        var n = keys.Count;
        var m = new double[n];
        var d = new double[n - 1];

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

    private string BuildPegKey()
    {
        if (_pegs.Length == 0) return string.Empty;
        return string.Join(";", _pegs.Select(p => $"{p.X:0.#},{p.Y:0.#}"));
    }

    private static Pen CreatePen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }
}
