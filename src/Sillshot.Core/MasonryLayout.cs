namespace Sillshot.Core;

/// <summary>单张卡片在瀑布流中的排布结果（纯值类型）。</summary>
public readonly record struct MasonryPlacement(
    int Column,
    double X,
    double Y,
    double Width,
    double Height);

/// <summary>一组瀑布流的完整排布结果。</summary>
public readonly record struct MasonryResult(
    int ColumnCount,
    double ColumnWidth,
    double TotalHeight,
    MasonryPlacement[] Placements);

/// <summary>
/// 纵向对齐、横向按最小累计高度分配的 Masonry 瀑布流布局算法（纯函数，无 WPF 依赖）。
/// </summary>
public static class MasonryLayout
{
    public const double DefaultSpacing = 14.0;

    /// <summary>根据可用宽度与最小列宽计算列数（至少 1 列）。</summary>
    public static int ComputeColumnCount(
        double availableWidth,
        double minColumnWidth,
        double spacing = DefaultSpacing)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return 1;
        var minW = Math.Max(40, minColumnWidth);
        var gap = Math.Max(0, spacing);
        var cols = (int)Math.Floor((availableWidth + gap) / (minW + gap));
        return Math.Max(1, cols);
    }

    /// <summary>根据列数计算统一列宽。</summary>
    public static double ComputeColumnWidth(
        double availableWidth,
        int columnCount,
        double spacing = DefaultSpacing)
    {
        var cols = Math.Max(1, columnCount);
        var gap = Math.Max(0, spacing);
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return 1;
        return Math.Max(1, (availableWidth - gap * (cols - 1)) / cols);
    }

    /// <summary>
    /// 按给定顺序分配每张卡片到当前累计高度最小的列（高度相同时优先最左侧）。
    /// </summary>
    public static MasonryResult Arrange(
        double availableWidth,
        double minColumnWidth,
        IReadOnlyList<double> itemHeights,
        double spacing = DefaultSpacing)
    {
        var gap = Math.Max(0, spacing);
        var cols = ComputeColumnCount(availableWidth, minColumnWidth, gap);
        var colWidth = ComputeColumnWidth(availableWidth, cols, gap);
        var count = itemHeights.Count;
        var placements = new MasonryPlacement[count];
        var colHeights = new double[cols];

        for (var i = 0; i < count; i++)
        {
            var bestCol = 0;
            var bestY = colHeights[0];
            for (var c = 1; c < cols; c++)
            {
                if (colHeights[c] < bestY - 0.001)
                {
                    bestY = colHeights[c];
                    bestCol = c;
                }
            }

            var rawH = itemHeights[i];
            var h = double.IsFinite(rawH) && rawH > 0 ? rawH : 1;
            var x = bestCol * (colWidth + gap);
            placements[i] = new MasonryPlacement(bestCol, x, bestY, colWidth, h);
            colHeights[bestCol] = bestY + h + gap;
        }

        var maxHeight = 0.0;
        for (var c = 0; c < cols; c++)
        {
            if (colHeights[c] > maxHeight) maxHeight = colHeights[c];
        }
        // 去掉最后一张卡片底部的多余垂直间距。
        var totalHeight = count > 0 ? Math.Max(0, maxHeight - gap) : 0;
        return new MasonryResult(cols, colWidth, totalHeight, placements);
    }
}
