using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Sillshot.Core;
using Sillshot.UI.Apple;

namespace Sillshot.UI;

/// <summary>
/// 自定义 Masonry 瀑布流面板：
/// - 单一 ScrollViewer 内多个日期分组各自独立计算；
/// - 统一列宽，水平/垂直间距默认 14 DIP；
/// - 按顺序分配至当前累计高度最小的列（相同时靠左）；
/// - 支持基于 TranslateTransform 的 FLIP 平滑重排动画（不在每帧重算布局）。
/// </summary>
public sealed class MasonryPanel : Panel
{
    public const int FlipDurationMs = 200;
    private const int MaxAnimatedItems = 60;

    private double _minColumnWidth = 205;
    private double _spacing = MasonryLayout.DefaultSpacing;
    private MasonryResult _lastLayout;
    private double _lastMeasureWidth;

    public double MinColumnWidth
    {
        get => _minColumnWidth;
        set
        {
            var next = Math.Max(80, value);
            if (Math.Abs(next - _minColumnWidth) <= 0.1) return;
            _minColumnWidth = next;
            InvalidateMeasure();
        }
    }

    public double Spacing
    {
        get => _spacing;
        set
        {
            var next = Math.Max(0, value);
            if (Math.Abs(next - _spacing) <= 0.1) return;
            _spacing = next;
            InvalidateMeasure();
        }
    }

    public int ColumnCount => _lastLayout.ColumnCount;
    public double ColumnWidth => _lastLayout.ColumnWidth;

    /// <summary>记录当前面板内每个按 Tag（Guid）标识的子元素的布局左上角位置，叠加当前动画偏移以支持连续重排。</summary>
    public Dictionary<Guid, Point> CapturePositions()
    {
        var map = new Dictionary<Guid, Point>(InternalChildren.Count);
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] is not FrameworkElement el || el.Tag is not Guid id) continue;
            if (_lastLayout.Placements is null || i >= _lastLayout.Placements.Length) continue;
            var p = _lastLayout.Placements[i];
            var ox = 0.0;
            var oy = 0.0;
            if (el.RenderTransform is TranslateTransform tt)
            {
                ox = tt.X;
                oy = tt.Y;
            }
            map[id] = new Point(p.X + ox, p.Y + oy);
        }
        return map;
    }

    /// <summary>
    /// 使用 FLIP 思路对位置变化超过 1 DIP 的可见子元素播放 TranslateTransform 滑移补位动画。
    /// 大批量或禁用动画时自动降级为瞬时落位。
    /// </summary>
    public void AnimateFlip(
        IReadOnlyDictionary<Guid, Point> previousPositions,
        double viewportTop,
        double viewportBottom,
        bool allowAnimation)
    {
        if (!allowAnimation || Motion.Reduced || previousPositions.Count == 0) return;
        if (_lastLayout.Placements is null || _lastLayout.Placements.Length != InternalChildren.Count) return;

        var animated = 0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = Motion.Dur(FlipDurationMs);

        for (var i = 0; i < InternalChildren.Count; i++)
        {
            if (animated >= MaxAnimatedItems) break;
            if (InternalChildren[i] is not FrameworkElement el || el.Tag is not Guid id) continue;
            if (!previousPositions.TryGetValue(id, out var oldPos)) continue;

            var p = _lastLayout.Placements[i];
            // 只动画处于可见区附近的卡片，减少离屏 GPU/时钟开销。
            if (p.Y + p.Height < viewportTop - 120 || p.Y > viewportBottom + 120) continue;

            var dx = oldPos.X - p.X;
            var dy = oldPos.Y - p.Y;
            if (Math.Abs(dx) < 1.0 && Math.Abs(dy) < 1.0) continue;

            var tt = el.RenderTransform as TranslateTransform;
            if (tt is null || tt.IsFrozen)
            {
                tt = new TranslateTransform();
                el.RenderTransform = tt;
            }

            if (Math.Abs(dx) >= 1.0)
            {
                var ax = new DoubleAnimation(dx, 0, dur) { EasingFunction = ease };
                ax.Completed += (_, _) =>
                {
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.X = 0;
                };
                tt.BeginAnimation(TranslateTransform.XProperty, ax);
            }
            if (Math.Abs(dy) >= 1.0)
            {
                var ay = new DoubleAnimation(dy, 0, dur) { EasingFunction = ease };
                ay.Completed += (_, _) =>
                {
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.Y = 0;
                };
                tt.BeginAnimation(TranslateTransform.YProperty, ay);
            }
            animated++;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : (_lastMeasureWidth > 0 ? _lastMeasureWidth : _minColumnWidth);
        _lastMeasureWidth = width;

        var cols = MasonryLayout.ComputeColumnCount(width, _minColumnWidth, _spacing);
        var colWidth = MasonryLayout.ComputeColumnWidth(width, cols, _spacing);

        var count = InternalChildren.Count;
        var heights = new double[count];
        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            child.Measure(new Size(colWidth, double.PositiveInfinity));
            heights[i] = Math.Max(1, Math.Ceiling(child.DesiredSize.Height));
        }

        _lastLayout = MasonryLayout.Arrange(width, _minColumnWidth, heights, _spacing);
        return new Size(width, Math.Ceiling(_lastLayout.TotalHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return new Size(finalSize.Width, 0);

        var width = finalSize.Width > 0 ? finalSize.Width : _lastMeasureWidth;
        var placements = _lastLayout.Placements;

        // 若可用宽度在 Arrange 阶段发生变化，补算一次位置确保对齐准确。
        if (placements is null || placements.Length != count || Math.Abs(width - _lastMeasureWidth) > 0.5)
        {
            var heights = new double[count];
            for (var i = 0; i < count; i++)
                heights[i] = Math.Max(1, Math.Ceiling(InternalChildren[i].DesiredSize.Height));
            _lastLayout = MasonryLayout.Arrange(width, _minColumnWidth, heights, _spacing);
            _lastMeasureWidth = width;
            placements = _lastLayout.Placements;
        }

        for (var i = 0; i < count; i++)
        {
            var p = placements[i];
            InternalChildren[i].Arrange(new Rect(Math.Round(p.X), Math.Round(p.Y), Math.Round(p.Width), Math.Round(p.Height)));
        }

        return new Size(width, Math.Ceiling(_lastLayout.TotalHeight));
    }
}
