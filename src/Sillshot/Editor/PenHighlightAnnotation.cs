namespace Sillshot.Editor;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Sillshot.Core;

/// <summary>
/// 荧光笔（v1.2.1 由「画笔高亮」改名 + 多色化）。
///
/// 语义与 <see cref="SpotlightAnnotation"/> **同一条**：**轨迹带覆盖的区域保持明亮，
/// 其余压暗**——不是给轨迹涂一层半透明色。区别只在「洞」的形状：
/// 聚光灯的洞是矩形/椭圆，荧光笔的洞是一条**带**（轨迹 + 笔刷半径）。
///
/// 实现选型 = **(b) 像素级**（见 <see cref="PenHighlightMask.DimOutsideBand"/>）：
/// 压暗时跳过带内像素，等价于"先整图压暗、再把带内像素原样保留"，但少一遍拷贝。
///
/// **v1.2.1 多色**：新增 <see cref="Tint"/>——带内像素向该色**着色**（保留原亮度纹理），
/// 带外像素照旧压暗。旧版带内完全"原样保留"，七个色板对它形同虚设；
/// 现在涂红色得到红色荧光带，涂黄色得到黄色荧光带。着色强度 0.35：
/// 能明显看出颜色、又不把底下文字盖死（荧光笔的核心诉求是"能看清被划过的字"）。
/// Tint 为 null（旧调用点）时保持旧行为：带内原样。
/// </summary>
public sealed class PenHighlightAnnotation : Annotation
{
    /// <summary>
    /// 预览提示色。**v1.2.1 起预览直接用 <see cref="Tint"/>**（跟色板），
    /// 这个字段只作为 Tint 为 null 时的兜底提示色。
    /// </summary>
    internal static readonly Color HintColor = Color.FromArgb(0x77, 0xFF, 0xF2, 0xC4);

    /// <summary>带内像素向 Tint 着色的强度（0=原样，1=纯色）。见类注释的 0.35 取舍。</summary>
    public const double TintStrength = 0.35;

    private readonly IReadOnlyList<Vec2> _path;
    private readonly double _radius;
    private readonly int _blockSize;
    private readonly Color _dim;
    private readonly double _opacity;
    private readonly Color? _tint;

    public PenHighlightAnnotation(
        IReadOnlyList<Vec2> path, double radius, Color dim, double opacity,
        int blockSize = 9, Color? tint = null)
    {
        // 轨迹为空时整条标注毫无意义（Bounds 为空、像素阶段什么都不做），
        // 但也不该抛——上层可能传空列表，安全退化成"什么都不画"。
        _path = path ?? Array.Empty<Vec2>();
        _radius = double.IsNaN(radius) ? 0.0 : Math.Max(0.0, radius);
        _blockSize = Math.Max(2, blockSize);       // 与 MosaicBlock 的既有夹取一致
        _dim = dim;
        _opacity = SpotlightMask.ClampOpacity(opacity);
        _tint = tint;
    }

    /// <summary>
    /// 覆盖矩形 = 轨迹包围盒外扩笔刷半径（**精确值，不是块网格**）。
    /// </summary>
    public override Rect Bounds
    {
        get
        {
            if (_path.Count == 0) return Rect.Empty;

            var minX = double.MaxValue;
            var minY = double.MaxValue;
            var maxX = double.MinValue;
            var maxY = double.MinValue;

            foreach (var p in _path)
            {
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            // 全是 NaN 点：与空轨迹同义（没有可覆盖的东西）。
            if (minX == double.MaxValue) return Rect.Empty;

            // 外扩笔刷半径（带是轨迹两侧各 r），保底 1 像素避免零面积矩形。
            return new Rect(
                minX - _radius, minY - _radius,
                Math.Max(1, maxX - minX + _radius * 2),
                Math.Max(1, maxY - minY + _radius * 2));
        }
    }

    /// <summary>涂抹轨迹（原图像素坐标）。</summary>
    public IReadOnlyList<Vec2> Path => _path;

    /// <summary>笔刷半径（像素）。</summary>
    public double Radius => _radius;

    /// <summary>块大小（像素）。与涂抹式马赛克一致（9）。</summary>
    public int BlockSize => _blockSize;

    /// <summary>暗幕颜色。</summary>
    public Color Dim => _dim;

    /// <summary>暗度（0..1，构造时已夹取）。</summary>
    public double Opacity => _opacity;

    /// <summary>带内着色（v1.2.1 跟随色板）。null = 旧行为（带内原样）。</summary>
    public Color? Tint => _tint;

    /// <summary>
    /// 预览：沿轨迹画一条**带宽 = 2×半径**的半透明折线（圆头），
    /// 颜色 = <see cref="Tint"/>（跟色板；null 时退回旧暖白）。
    ///
    /// 画的是**真实的带**（线宽就是 2r），不是块——块与带在边缘相差最多 9px，
    /// 画块会让用户看到"预览比成图宽一圈"。
    ///
    /// 单点轨迹也画（退化成一个圆盘），否则用户按下鼠标第一下没有任何反馈。
    /// </summary>
    public override void Render(Canvas layer, double ox, double oy, double s)
    {
        // NaN / 0 / 负数的 scale 会造出 NaN 线宽，直接让 WPF 抛。
        if (!(s > 0)) return;
        if (_path.Count == 0) return;
        if (!(_radius > 0)) return;

        var thickness = Math.Max(1.5, 2 * _radius * s);
        var baseColor = _tint ?? HintColor;
        // 预览透明度与烘焙着色强度观感对齐：0.35 实色 ≈ 0.55 透明覆盖。
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(0xFF * (0.35 + TintStrength)), baseColor.R, baseColor.G, baseColor.B));

        if (_path.Count == 1)
        {
            // 单点：一个圆盘。用 Ellipse 而不是"长度为 0 的 Polyline"——
            // WPF 对零长折线在圆头下是否画出圆盘没有明确保证，显式画椭圆更可靠。
            var d = thickness;
            var disc = new System.Windows.Shapes.Ellipse
            {
                Width = d,
                Height = d,
                Fill = brush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(disc, ox + _path[0].X * s - d / 2);
            Canvas.SetTop(disc, oy + _path[0].Y * s - d / 2);
            layer.Children.Add(disc);
            return;
        }

        var poly = new System.Windows.Shapes.Polyline
        {
            Stroke = brush,
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
        };
        foreach (var p in _path)
        {
            poly.Points.Add(new Point(ox + p.X * s, oy + p.Y * s));
        }
        layer.Children.Add(poly);
    }

    /// <summary>
    /// 烘焙阶段的像素处理由 <see cref="AnnotationRenderer"/> 统一做（它拿得到原图）。
    /// 显式留空比不重写更清楚。
    /// </summary>
    public override void Draw(DrawingContext dc, Rect imageBounds)
    {
        // 空实现：见 AnnotationRenderer.Bake 的「荧光笔」像素阶段。
    }

    /// <summary>
    /// 把「带以外的像素压暗、带内像素向 <see cref="Tint"/> 着色」。
    /// **由 <see cref="AnnotationRenderer"/> 调用**，因为它才持有原图像素。
    ///
    /// 返回被压暗的像素数（探针用）。
    /// </summary>
    public int ApplyToPixels(byte[] pixels, int width, int height)
    {
        var dimmed = PenHighlightMask.DimOutsideBand(
            pixels, width, height, _path, _radius, _blockSize,
            _dim.B, _dim.G, _dim.R, _opacity);

        // 着色在压暗之后做（压暗只动带外，着色只动带内，互不干扰）。
        if (_tint is { } tint)
        {
            PenHighlightMask.TintBand(
                pixels, width, height, _path, _radius, _blockSize,
                tint.B, tint.G, tint.R, TintStrength);
        }

        return dimmed;
    }

    /// <summary>
    /// 平移轨迹 <c>_path</c> 的每个点，返回新实例。
    /// 笔刷半径、块大小、暗幕色、不透明度、着色色全部保留。
    /// </summary>
    public override Annotation Translate(double dx, double dy)
    {
        var moved = new Vec2[_path.Count];
        for (var i = 0; i < _path.Count; i++)
        {
            moved[i] = new Vec2(_path[i].X + dx, _path[i].Y + dy);
        }
        return new PenHighlightAnnotation(
            moved, _radius, _dim, _opacity, _blockSize, _tint);
    }
}
