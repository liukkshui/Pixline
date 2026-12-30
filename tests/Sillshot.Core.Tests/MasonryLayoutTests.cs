using Sillshot.Core;
using Xunit;

public sealed class MasonryLayoutTests
{
    [Theory]
    [InlineData(160, 205, 1)]
    [InlineData(424, 205, 2)]   // 2*205 + 14 = 424
    [InlineData(643, 205, 3)]   // 3*205 + 2*14 = 643
    [InlineData(900, 205, 4)]
    [InlineData(900, 300, 2)]   // 3*300 + 28 = 928 > 900
    [InlineData(928, 300, 3)]
    public void ComputesColumnCountByWidthAndSpacing(double width, double minW, int expectedCols)
    {
        Assert.Equal(expectedCols, MasonryLayout.ComputeColumnCount(width, minW, 14.0));
    }

    [Fact]
    public void PlacesNextItemIntoShortestColumnAndBreaksTiesLeft()
    {
        var heights = new double[] { 200, 100, 150, 90, 80 };
        var result = MasonryLayout.Arrange(643, 205, heights, spacing: 14.0);

        Assert.Equal(3, result.ColumnCount);
        Assert.Equal(0, result.Placements[0].Column); // 全 0 → 最左
        Assert.Equal(1, result.Placements[1].Column);
        Assert.Equal(2, result.Placements[2].Column);
        Assert.Equal(1, result.Placements[3].Column); // col1 高度 114 最小
        Assert.Equal(114, result.Placements[3].Y, 3);
        Assert.Equal(2, result.Placements[4].Column); // col2 高度 164 < col0(214), col1(218)
        Assert.Equal(164, result.Placements[4].Y, 3);
        Assert.Equal(244, result.TotalHeight, 3);     // max(200, 114+90, 164+80) = 244
    }

    [Fact]
    public void EqualColumnWidthsAndConsistentSpacing()
    {
        var heights = new double[] { 120, 240, 180, 160 };
        var result = MasonryLayout.Arrange(700, 205, heights, spacing: 14.0);

        Assert.Equal(3, result.ColumnCount);
        var expectedColW = (700 - 28.0) / 3.0;
        Assert.Equal(expectedColW, result.ColumnWidth, 3);
        Assert.Equal(0, result.Placements[0].X, 3);
        Assert.Equal(expectedColW + 14.0, result.Placements[1].X, 3);
        Assert.Equal((expectedColW + 14.0) * 2, result.Placements[2].X, 3);
        Assert.All(result.Placements, p => Assert.Equal(expectedColW, p.Width, 3));
    }

    [Fact]
    public void EmptyInputProducesZeroHeight()
    {
        var result = MasonryLayout.Arrange(800, 205, Array.Empty<double>(), spacing: 14.0);
        Assert.Empty(result.Placements);
        Assert.Equal(0, result.TotalHeight);
    }
}
