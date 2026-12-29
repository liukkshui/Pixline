using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class ScreenTopologyTests
{
    [Fact]
    public void SingleMonitor_NeverSharedTop()
    {
        var main = new PixelRect(0, 0, 1920, 1080);
        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(main, new[] { main }, 960));
    }

    [Fact]
    public void VerticalStack_BottomMonitorTopEdgeIsSharedWithinUpperHorizontalSpan()
    {
        var upper = new PixelRect(0, 0, 1920, 1080);
        var lower = new PixelRect(0, 1080, 1920, 1080);
        var all = new[] { upper, lower };

        // 上屏顶边不是共享接缝
        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(upper, all, 500));
        // 下屏顶边紧贴上屏底边 → 是共享接缝
        Assert.True(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, 0));
        Assert.True(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, 960));
        Assert.True(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, 1919));
    }

    [Fact]
    public void VerticalStack_OffsetWiderLowerMonitor_UnsharedWingsStillTrigger()
    {
        var upper = new PixelRect(0, 0, 1920, 1080);
        var lower = new PixelRect(-320, 1080, 2560, 1440);
        var all = new[] { upper, lower };

        // 左侧超出上屏宽度的区域是真实外部顶边
        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, -100));
        // 中间与上屏相接的区域是共享接缝
        Assert.True(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, 600));
        // 右侧超出上屏宽度的区域是真实外部顶边
        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, all, 2100));
    }

    [Fact]
    public void SideBySide_TopEdgesAreNotShared()
    {
        var left = new PixelRect(0, 0, 1920, 1080);
        var right = new PixelRect(1920, 0, 2560, 1440);
        var all = new[] { left, right };

        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(left, all, 500));
        Assert.False(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(right, all, 2500));
    }

    [Fact]
    public void VerticalStack_SmallSeamGapWithinTolerance_StillRecognizedAsShared()
    {
        var upper = new PixelRect(0, 0, 1920, 1080);
        var lower = new PixelRect(0, 1082, 1920, 1080);
        Assert.True(ScreenTopology.IsTopEdgeSharedWithAnotherMonitor(lower, new[] { upper, lower }, 500));
    }
}
