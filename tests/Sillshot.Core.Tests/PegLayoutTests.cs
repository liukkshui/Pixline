using Sillshot.Core;
using Xunit;

public class PegLayoutTests
{
    [Theory]
    [InlineData(20, 44.0)]
    [InlineData(40, 88.0)]
    [InlineData(90, 198.0)]
    public void PercentOfLineHeight(int percent, double expected)
    {
        Assert.Equal(expected, PegLayout.MaxFrameHeight(percent), 3);
    }

    [Theory]
    [InlineData(8, 9)]
    [InlineData(9, 9)]
    [InlineData(11, 11)]
    [InlineData(16, 16)]
    [InlineData(20, 16)]
    public void ClampsFontSize(int input, int expected)
    {
        Assert.Equal(expected, PegLayout.NoteFontSize(input));
    }

    [Theory]
    [InlineData(720, 220, true)]   // 展开图集内部
    [InlineData(612, 220, true)]   // 展开图集左侧 10 DIP 缓冲内
    [InlineData(830, 410, true)]   // 展开图集右下 10 DIP 缓冲内
    [InlineData(590, 220, false)]  // 展开图集左侧空白区（红线以上，应自动收起）
    [InlineData(900, 220, false)]  // 展开图集右侧空白区（红线以上，应自动收起）
    [InlineData(400, 50, true)]    // 顶部绳带及 10 DIP 缓冲内
    [InlineData(1200, 120, true)]  // 另一张可见截图内部
    [InlineData(720, 430, false)]  // 展开图集正下方（红线以下）
    [InlineData(-5, 20, false)]    // 屏幕左边界外
    [InlineData(1600, 20, false)]  // 屏幕右边界外
    public void ExpandedLineHitTestExcludesBlankSpace(double dipX, double dipY, bool expected)
    {
        var activeRects = new[]
        {
            new DipRect(620, 20, 200, 380),  // 展开图集
            new DipRect(1120, 20, 160, 140), // 另一张可见截图
        };

        var actual = PegLayout.IsCursorInExpandedLine(
            dipX, dipY, screenDipWidth: 1536, ropeBandBottom: 44, activeRects);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(2560, 1440, 1.08)]
    [InlineData(1920, 1080, 1.033)]
    [InlineData(1536, 864, 0.869)]
    [InlineData(1280, 720, 0.753)]
    [InlineData(1097, 617, 0.668)]
    [InlineData(960, 540, 0.66)]
    public void ScreenScaleAdaptsAcrossLargeAndSmallMonitors(double dipW, double dipH, double expectedApprox)
    {
        var actual = PegLayout.ComputeScreenScale(dipW, dipH);
        Assert.InRange(actual, 0.66, 1.08);
        Assert.Equal(expectedApprox, actual, 2);
    }

    [Theory]
    [InlineData(200, 120, false)]   // 常态无图集：左侧空白区（虽然在 220 DIP 带内）
    [InlineData(780, 120, false)]   // 常态无图集：两张卡片中间空白间隙
    [InlineData(1300, 120, false)]  // 常态无图集：右侧空白区
    [InlineData(520, 175, false)]   // 常态无图集：矮图下方空白区
    [InlineData(520, 90, true)]     // 常态无图集：卡片本体内部
    [InlineData(960, 110, true)]    // 常态无图集：另一张卡片内部
    [InlineData(200, 34, true)]     // 常态无图集：顶部窄绳带内
    public void NonExpandedNormalLineExcludesBlankSpaceWithinHeightBand(double dipX, double dipY, bool expected)
    {
        var activeRects = new[]
        {
            new DipRect(430, 20, 180, 120),
            new DipRect(880, 20, 160, 130),
        };

        var actual = PegLayout.IsCursorInExpandedLine(
            dipX, dipY, screenDipWidth: 1536, ropeBandBottom: 39, activeRects, pad: 8.0);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EmptyRopeExcludesLowerBlankBand()
    {
        Assert.True(PegLayout.IsCursorInExpandedLine(400, 30, 1536, 39, Array.Empty<DipRect>(), pad: 8.0));
        Assert.False(PegLayout.IsCursorInExpandedLine(400, 90, 1536, 39, Array.Empty<DipRect>(), pad: 8.0));
    }
}
