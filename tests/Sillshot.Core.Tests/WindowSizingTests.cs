using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class WindowSizingTests
{
    [Theory]
    [InlineData(1366, 728, 984, 568)]
    [InlineData(1280, 680, 922, 530)]
    [InlineData(1536, 824, 1106, 643)]
    [InlineData(1920, 1040, 1360, 811)]
    [InlineData(2048, 1114, 1360, 869)]
    public void ComputeHomeWindow_AdaptsToTypicalWorkAreas(double workW, double workH, double expectedW, double expectedH)
    {
        var b = WindowSizing.ComputeHomeWindow(0, 0, workW, workH);
        Assert.Equal(expectedW, b.Width);
        Assert.Equal(expectedH, b.Height);
        Assert.Equal(Math.Round((workW - expectedW) / 2.0), b.Left);
        Assert.Equal(Math.Round((workH - expectedH) / 2.0), b.Top);
        Assert.True(b.Width <= workW - 48);
        Assert.True(b.Height <= workH - 40);
    }

    [Fact]
    public void ComputeHomeWindow_RestoresSavedSizeAndCentersOnTargetMonitor()
    {
        var b = WindowSizing.ComputeHomeWindow(1920, 0, 1920, 1040, 1100, 720);
        Assert.Equal(1100, b.Width);
        Assert.Equal(720, b.Height);
        Assert.Equal(1920 + (1920 - 1100) / 2.0, b.Left);
        Assert.Equal((1040 - 720) / 2.0, b.Top);
    }

    [Fact]
    public void ComputeHomeWindow_ShrinksSavedSizeWhenMonitorIsSmaller()
    {
        var b = WindowSizing.ComputeHomeWindow(0, 0, 1280, 680, 1600, 950);
        Assert.Equal(1232, b.Width);
        Assert.Equal(640, b.Height);
    }

    [Fact]
    public void ComputeHomeWindow_ClampsSavedSizeBelowMinimum()
    {
        var b = WindowSizing.ComputeHomeWindow(0, 0, 1920, 1040, 400, 300);
        Assert.Equal(760, b.Width);
        Assert.Equal(500, b.Height);
    }

    [Fact]
    public void ClampToWorkArea_PullsOffscreenWindowBackInside()
    {
        var b = WindowSizing.ClampToWorkArea(2200, 900, 1400, 800, 0, 0, 1280, 680);
        Assert.Equal(1232, b.Width);
        Assert.Equal(640, b.Height);
        Assert.Equal(48, b.Left);
        Assert.Equal(40, b.Top);
    }

    [Fact]
    public void ComputeAssetViewer_TextNote_ScalesAndClamps()
    {
        var small = WindowSizing.ComputeAssetViewer(0, 0, 1280, 680, null, null);
        Assert.Equal(614, small.Width);
        Assert.Equal(449, small.Height);

        var large = WindowSizing.ComputeAssetViewer(0, 0, 2560, 1400, null, null);
        Assert.Equal(760, large.Width);
        Assert.Equal(640, large.Height);
    }

    [Fact]
    public void ComputeAssetViewer_Images_RespectAspectAndBounds()
    {
        // 横图：超出上限按比例缩放
        var wide = WindowSizing.ComputeAssetViewer(0, 0, 1536, 824, 3840, 2160);
        Assert.True(wide.Width <= Math.Round(1536 * 0.78));
        Assert.True(wide.Height <= Math.Round(824 * 0.82));

        // 竖长图：高度贴上限、宽度不撑爆
        var tall = WindowSizing.ComputeAssetViewer(0, 0, 1536, 824, 800, 4000);
        Assert.True(tall.Height <= Math.Round(824 * 0.82));
        Assert.Equal(tall.MinWidth, tall.Width);

        // 小图：满足最小窗口尺寸
        var tiny = WindowSizing.ComputeAssetViewer(0, 0, 1536, 824, 200, 120);
        Assert.Equal(460, tiny.Width);
        Assert.Equal(300, tiny.Height);
    }

    [Fact]
    public void ToPhysicalCentered_PlacesCorrectlyOnMixedDpiSecondaryMonitor()
    {
        // 主上副下：副屏位于 y=1080，125% 缩放（1920x1030 物理工作区）
        var lowerWorkPx = new PixelRect(0, 1080, 1920, 1030);
        const double scale = 1.25;
        var dipBounds = WindowSizing.ComputeHomeWindow(0, 0, 1920 / scale, 1030 / scale);
        var placement = WindowSizing.ToPhysicalCentered(lowerWorkPx, scale, dipBounds);

        Assert.True(placement.X >= lowerWorkPx.Left && placement.X + placement.WidthPx <= lowerWorkPx.Right);
        Assert.True(placement.Y >= lowerWorkPx.Top && placement.Y + placement.HeightPx <= lowerWorkPx.Bottom);
        Assert.Equal((int)Math.Round(dipBounds.Width * scale), placement.WidthPx);
        Assert.Equal((int)Math.Round(dipBounds.Height * scale), placement.HeightPx);
    }

    [Fact]
    public void ComputeScrollOverlayLayout_SecondaryMonitor_StaysInsideTargetMonitor()
    {
        // 主上副下且副屏缩放 150%，物理工作区 y=1080..2100
        var work = new PixelRect(0, 1080, 1920, 1020);
        var selection = new PixelRect(300, 1200, 900, 600);
        var layout = WindowSizing.ComputeScrollOverlayLayout(selection, work, 1.5);

        Assert.True(layout.Selection.Y < selection.Top);
        Assert.NotNull(layout.Preview);
        Assert.True(layout.Preview!.Value.X >= selection.Right); // 右侧空间充足，预览放右侧
        Assert.True(layout.Preview.Value.Y >= work.Top && layout.Preview.Value.Y + layout.Preview.Value.HeightPx <= work.Bottom);
        Assert.True(layout.Toolbar.X >= work.Left && layout.Toolbar.X + layout.Toolbar.WidthPx <= work.Right);
        Assert.True(layout.Toolbar.Y >= work.Top && layout.Toolbar.Y + layout.Toolbar.HeightPx <= work.Bottom);
    }

    [Fact]
    public void ComputeScrollOverlayLayout_FullWidthSelection_HidesPreviewAndClampsToolbar()
    {
        var work = new PixelRect(-1920, 0, 1920, 1040);
        var selection = new PixelRect(-1900, 20, 1880, 1000);
        var layout = WindowSizing.ComputeScrollOverlayLayout(selection, work, 1.0);

        Assert.Null(layout.Preview);
        Assert.True(layout.Toolbar.X >= work.Left && layout.Toolbar.X + layout.Toolbar.WidthPx <= work.Right);
        Assert.True(layout.Toolbar.Y >= work.Top && layout.Toolbar.Y + layout.Toolbar.HeightPx <= work.Bottom);
    }

    [Fact]
    public void PlacePopupNearCursor_BottomTaskbar_OpensUpwardAndStaysInWorkArea()
    {
        var work = new PixelRect(0, 0, 1920, 1032);
        var rect = WindowSizing.PlacePopupNearCursor(1780, 1055, 252, 340, work, shadowPadPx: 12, gapPx: 6);
        var cardLeft = rect.Left + 12;
        var cardRight = rect.Right - 12;
        var cardTop = rect.Top + 12;
        var cardBottom = rect.Bottom - 12;

        Assert.True(cardLeft >= work.Left && cardRight <= work.Right);
        Assert.True(cardTop >= work.Top && cardBottom <= work.Bottom);
        Assert.Equal(work.Bottom - 6, cardBottom);
    }

    [Fact]
    public void PlacePopupNearCursor_TopTaskbar_OpensDownward()
    {
        var work = new PixelRect(0, 48, 1920, 1032);
        var rect = WindowSizing.PlacePopupNearCursor(120, 20, 252, 320, work, shadowPadPx: 12, gapPx: 6);
        Assert.Equal(work.Top + 6, rect.Top + 12);
        Assert.Equal(120, rect.Left + 12);
    }

    [Fact]
    public void PlacePopupNearCursor_RightEdgeAndSecondaryMonitor_ClampsProperly()
    {
        var work = new PixelRect(-1920, 1080, 1920, 1020);
        var rect = WindowSizing.PlacePopupNearCursor(-20, 2110, 252, 300, work, shadowPadPx: 12, gapPx: 6);
        Assert.True(rect.Left + 12 >= work.Left);
        Assert.True(rect.Right - 12 <= work.Right);
        Assert.True(rect.Top + 12 >= work.Top);
        Assert.True(rect.Bottom - 12 <= work.Bottom);
    }

    [Fact]
    public void ScrollToolbar_ReservesFullHeightOrFlipsAboveOnLowerMonitor()
    {
        var work = new PixelRect(0, 1080, 1920, 1040);
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            int gap = (int)Math.Ceiling(4 * scale);
            int height = (int)Math.Ceiling(88 * scale);
            foreach (int overflow in new[] { 0, 1 })
            {
                var selection = new PixelRect(500, work.Bottom - height - gap*2 - 509 + overflow, 1110, 509);
                var bar = WindowSizing.ComputeScrollOverlayLayout(selection, work, scale).Toolbar;
                Assert.Equal(height, bar.HeightPx);
                Assert.True(overflow == 0 ? bar.Y >= selection.Bottom : bar.Y + height <= selection.Top);
                Assert.True(bar.Y >= work.Top && bar.Y + height <= work.Bottom);
            }
        }
    }

    [Fact]
    public void ScrollToolbar_FullScreenSelectionCannotOverlapTaskbar()
    {
        var work = new PixelRect(-1080, 0, 1080, 1840);
        var selection = new PixelRect(-1080, 0, 1080, 1920);
        var bar = WindowSizing.ComputeScrollOverlayLayout(selection, work, 1.5).Toolbar;
        Assert.True(bar.Y + bar.HeightPx <= work.Bottom);
        Assert.True(bar.Y >= work.Top);
        Assert.Equal(132, bar.HeightPx);
    }

    private static bool Overlaps(PixelRect a, PixelRect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    [Fact]
    public void ForStreamedDisplay_WithRoomBelow_KeepsToolbarAndPreviewOutsideSelection()
    {
        // 贴合用户副屏：GameViewer 虚拟屏 -241,1080 2360x1556（工作区）@ 1.75
        var work = new PixelRect(-241, 1080, 2360, 1556);
        var region = new PixelRect(120, 1200, 1200, 800);
        var baseLayout = WindowSizing.ComputeScrollOverlayLayout(region, work, 1.75);
        var layout = WindowSizing.ForStreamedDisplay(baseLayout, region, work, 1.75, null, 1.0);

        var barRect = new PixelRect(layout.Toolbar.X, layout.Toolbar.Y, layout.Toolbar.WidthPx, layout.Toolbar.HeightPx);
        Assert.False(Overlaps(barRect, region));
        Assert.NotNull(layout.Preview);
        var previewRect = new PixelRect(layout.Preview!.Value.X, layout.Preview.Value.Y, layout.Preview.Value.WidthPx, layout.Preview.Value.HeightPx);
        Assert.False(Overlaps(previewRect, region));
        Assert.False(Overlaps(previewRect, barRect));
    }

    [Fact]
    public void ForStreamedDisplay_TallSelectionWithSideSpace_MovesToolbarToSide()
    {
        var work = new PixelRect(0, 1080, 2360, 1556);
        var region = new PixelRect(100, 1090, 1200, 1530); // 上下都放不下工具条
        var baseLayout = WindowSizing.ComputeScrollOverlayLayout(region, work, 1.5);
        var layout = WindowSizing.ForStreamedDisplay(baseLayout, region, work, 1.5, null, 1.0);

        var barRect = new PixelRect(layout.Toolbar.X, layout.Toolbar.Y, layout.Toolbar.WidthPx, layout.Toolbar.HeightPx);
        Assert.False(Overlaps(barRect, region));
        Assert.True(barRect.Left >= region.Right);
    }

    [Fact]
    public void ForStreamedDisplay_AlmostFullScreen_MovesToolbarToAlternateMonitor()
    {
        var work = new PixelRect(-241, 1080, 2360, 1556);
        var primaryWork = new PixelRect(0, 0, 1920, 1020);
        var region = new PixelRect(-230, 1090, 2340, 1530); // 四周都放不下工具条
        var baseLayout = WindowSizing.ComputeScrollOverlayLayout(region, work, 1.75);
        var layout = WindowSizing.ForStreamedDisplay(baseLayout, region, work, 1.75, primaryWork, 1.25);

        var barRect = new PixelRect(layout.Toolbar.X, layout.Toolbar.Y, layout.Toolbar.WidthPx, layout.Toolbar.HeightPx);
        Assert.False(Overlaps(barRect, region));
        Assert.True(barRect.Left >= primaryWork.Left && barRect.Right <= primaryWork.Right);
        Assert.True(barRect.Top >= primaryWork.Top && barRect.Bottom <= primaryWork.Bottom);
    }

    [Fact]
    public void ForStreamedDisplay_PreviewOverlappingToolbar_ShortensOrHidesPreview()
    {
        var work = new PixelRect(0, 1080, 2360, 1556);
        var region = new PixelRect(100, 1090, 1200, 1530);
        var baseLayout = WindowSizing.ComputeScrollOverlayLayout(region, work, 1.5);

        // 构造一个会与侧边工具条重叠的预览窗：上方空间充足 → 缩短高度
        var tallPreview = new PhysicalWindowPlacement(region.Right + 20, 1100, 300, 1200, 200, 800, 1, 1);
        var layoutShort = WindowSizing.ForStreamedDisplay(
            baseLayout with { Preview = tallPreview }, region, work, 1.5, null, 1.0);
        Assert.NotNull(layoutShort.Preview);
        Assert.True(layoutShort.Preview!.Value.Y + layoutShort.Preview.Value.HeightPx <= layoutShort.Toolbar.Y);

        // 上方空间不足 120*scale → 隐藏预览
        var lowPreview = tallPreview with { Y = layoutShort.Toolbar.Y - 80, HeightPx = 400 };
        var layoutHidden = WindowSizing.ForStreamedDisplay(
            baseLayout with { Preview = lowPreview }, region, work, 1.5, null, 1.0);
        Assert.Null(layoutHidden.Preview);
    }

    [Fact]
    public void PreviewChoosesLargestTierThatFits()
    {
        var work = new PixelRect(-241,1080,2360,1556);
        foreach (var (gap,dip) in new[] { (340,184), (280,140), (210,100), (150,0) })
        {
            var r = new PixelRect(work.Left,work.Top+120,work.Width-gap,810);
            var layout = WindowSizing.ComputeScrollOverlayLayout(r,work,1.75);
            Assert.Equal((double)dip,layout.Preview?.DipWidth ?? 0);
            if (layout.Preview is { } p) Assert.True(p.X >= r.Right && p.X+p.WidthPx <= work.Right);
        }
    }

    [Fact]
    public void VerticalToolbarStaysOnGameViewerBeforeUsingPrimary()
    {
        var work = new PixelRect(-241,1080,2360,1556);
        foreach (var (gap,dip) in new[] { (405,152), (180,64) })
        foreach (bool left in new[] { true,false })
        {
            var r = new PixelRect(work.Left+(left ? gap : 0),work.Top,work.Width-gap,work.Height);
            var layout = WindowSizing.ForStreamedDisplay(WindowSizing.ComputeScrollOverlayLayout(r,work,1.75),
                r,work,1.75,new PixelRect(0,0,1920,1020),1.25);
            var bar = layout.Toolbar;
            var rect = new PixelRect(bar.X,bar.Y,bar.WidthPx,bar.HeightPx);
            Assert.Equal((double)dip,bar.DipWidth);
            Assert.True(work.Contains(rect));
            Assert.False(Overlaps(rect,r));
            if (layout.Preview is { } p) Assert.False(Overlaps(rect,new PixelRect(p.X,p.Y,p.WidthPx,p.HeightPx)));
        }
    }
}
