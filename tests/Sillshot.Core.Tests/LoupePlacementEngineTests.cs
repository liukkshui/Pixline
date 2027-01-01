using System.Windows;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class LoupePlacementEngineTests
{
    private const double LoupeW = 156.0;
    private const double LoupeH = 136.0;
    private const double TagW = 78.0;
    private const double TagH = 22.0;

    private static LoupeLayoutInput IdleInput(
        double cx, double cy, double sw = 1536, double sh = 864,
        bool hasOtherTag = false, Rect otherTag = default) => new(
        CursorX: cx,
        CursorY: cy,
        ScreenWidth: sw,
        ScreenHeight: sh,
        LoupeWidth: LoupeW,
        LoupeHeight: LoupeH,
        IsDragging: false,
        IsMovingSelection: false,
        HasSelection: false,
        SelectionRect: Rect.Empty,
        AnchorX: 0,
        AnchorY: 0,
        ActiveX: 0,
        ActiveY: 0,
        HasSizeTag: false,
        SizeTagWidth: 0,
        SizeTagHeight: 0,
        HasOtherTag: hasOtherTag,
        OtherTagRect: otherTag);

    private static LoupeLayoutInput DragInput(
        double cx, double cy,
        double anchorX, double anchorY,
        double activeX, double activeY,
        bool moving = false,
        double sw = 1536, double sh = 864,
        bool hasSizeTag = true)
    {
        double left = Math.Min(anchorX, activeX);
        double top = Math.Min(anchorY, activeY);
        double w = Math.Abs(activeX - anchorX);
        double h = Math.Abs(activeY - anchorY);
        var sel = new Rect(left, top, w, h);
        return new LoupeLayoutInput(
            CursorX: cx,
            CursorY: cy,
            ScreenWidth: sw,
            ScreenHeight: sh,
            LoupeWidth: LoupeW,
            LoupeHeight: LoupeH,
            IsDragging: true,
            IsMovingSelection: moving,
            HasSelection: w > 0 && h > 0,
            SelectionRect: sel,
            AnchorX: anchorX,
            AnchorY: anchorY,
            ActiveX: activeX,
            ActiveY: activeY,
            HasSizeTag: hasSizeTag && w > 0 && h > 0,
            SizeTagWidth: TagW,
            SizeTagHeight: TagH,
            HasOtherTag: false,
            OtherTagRect: Rect.Empty);
    }

    private static void AssertInsideScreen(Rect rect, double sw, double sh)
    {
        Assert.True(rect.Left >= 0 && rect.Top >= 0, $"越出左上界: {rect}");
        Assert.True(rect.Right <= sw + 1e-6 && rect.Bottom <= sh + 1e-6, $"越出右下界: {rect} vs {sw}x{sh}");
    }

    private static void AssertDoesNotCoverPoint(Rect rect, double px, double py)
    {
        Assert.False(px >= rect.Left && px <= rect.Right && py >= rect.Top && py <= rect.Bottom,
            $"放大镜 {rect} 遮挡了光标/端点 ({px},{py})");
    }

    [Fact]
    public void ScreenCenter_DefaultsToBottomRightWith20DipGap()
    {
        // 1. 屏幕中央默认位置
        var engine = new LoupePlacementEngine();
        var res = engine.Compute(IdleInput(768, 432));

        Assert.Equal(LoupeQuadrant.BottomRight, res.Quadrant);
        Assert.Equal(768 + LoupePlacementEngine.CursorGap, res.LoupeRect.X);
        Assert.Equal(432 + LoupePlacementEngine.CursorGap, res.LoupeRect.Y);
        Assert.Equal(LoupeW, res.LoupeRect.Width);
        Assert.Equal(LoupeH, res.LoupeRect.Height);
    }

    [Theory]
    [InlineData(5, 5, LoupeQuadrant.BottomRight)]       // 左上角
    [InlineData(1530, 5, LoupeQuadrant.BottomLeft)]     // 右上角
    [InlineData(5, 858, LoupeQuadrant.TopRight)]        // 左下角
    [InlineData(1530, 858, LoupeQuadrant.TopLeft)]      // 右下角
    public void FourScreenCorners_KeepLoupeInsideScreenAndClearOfCursor(
        double cx, double cy, LoupeQuadrant expected)
    {
        // 2. 四个角落的位置避让
        var engine = new LoupePlacementEngine();
        var res = engine.Compute(IdleInput(cx, cy));

        Assert.Equal(expected, res.Quadrant);
        AssertInsideScreen(res.LoupeRect, 1536, 864);
        AssertDoesNotCoverPoint(res.LoupeRect, cx, cy);
    }

    [Theory]
    [InlineData(768, 4, LoupeQuadrant.BottomRight)]     // 上边界
    [InlineData(768, 860, LoupeQuadrant.TopRight)]      // 下边界
    [InlineData(4, 432, LoupeQuadrant.BottomRight)]     // 左边界
    [InlineData(1532, 432, LoupeQuadrant.BottomLeft)]   // 右边界
    public void FourScreenEdges_AvoidOverflowingCurrentMonitor(
        double cx, double cy, LoupeQuadrant expected)
    {
        // 3. 四条屏幕边界的位置避让
        var engine = new LoupePlacementEngine();
        var res = engine.Compute(IdleInput(cx, cy));

        Assert.Equal(expected, res.Quadrant);
        AssertInsideScreen(res.LoupeRect, 1536, 864);
        AssertDoesNotCoverPoint(res.LoupeRect, cx, cy);
    }

    [Fact]
    public void CriticalEdgeOscillation_DoesNotFlickerWithin16DipHysteresisBand()
    {
        // 4. 临界区域反复移动不横跳
        // 右边界临界点：1536 - 4 - 20 - 156 = 1356
        var engine = new LoupePlacementEngine();
        Assert.Equal(LoupeQuadrant.BottomRight, engine.Compute(IdleInput(1350, 400)).Quadrant);

        // 越过临界点，切至左侧
        Assert.Equal(LoupeQuadrant.BottomLeft, engine.Compute(IdleInput(1360, 400)).Quadrant);

        // 在 [1342, 1364] 临界区反复横移 100 次（均未离开右边界 16 DIP 恢复缓冲 1340）：0 次横跳
        for (int i = 0; i < 100; i++)
        {
            double x = (i % 2 == 0) ? 1342 : 1364;
            var res = engine.Compute(IdleInput(x, 400));
            Assert.Equal(LoupeQuadrant.BottomLeft, res.Quadrant);
            AssertInsideScreen(res.LoupeRect, 1536, 864);
        }

        // 真正远离右边缘超过 16 DIP 恢复缓冲后（<= 1340），自然恢复默认右下
        Assert.Equal(LoupeQuadrant.BottomRight, engine.Compute(IdleInput(1335, 400)).Quadrant);
    }

    [Theory]
    [InlineData(600, 400, 820, 560, LoupeQuadrant.BottomRight)] // 向右下拖
    [InlineData(820, 400, 600, 560, LoupeQuadrant.BottomLeft)]  // 向左下拖
    [InlineData(600, 560, 820, 400, LoupeQuadrant.TopRight)]    // 向右上拖
    [InlineData(820, 560, 600, 400, LoupeQuadrant.TopLeft)]     // 向左上拖
    public void FourDragDirections_PlaceLoupeOutsideSelection(
        double ax, double ay, double px, double py, LoupeQuadrant expected)
    {
        // 5. 四个方向拖动框选
        var engine = new LoupePlacementEngine();
        var input = DragInput(px, py, ax, ay, px, py);
        var res = engine.Compute(input);

        Assert.Equal(expected, res.Quadrant);
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(res.LoupeRect, input.SelectionRect));
        AssertDoesNotCoverPoint(res.LoupeRect, px, py);
    }

    [Fact]
    public void NearFullScreenSelection_KeepsLoupeVisibleAndCursorClear()
    {
        // 6. 超大选区避让（接近全屏时允许覆盖部分选区，但必须完整在屏内且不遮光标/操作端点）
        var engine = new LoupePlacementEngine();
        var input = DragInput(1528, 856, 8, 8, 1528, 856);
        var res = engine.Compute(input);

        AssertInsideScreen(res.LoupeRect, 1536, 864);
        AssertDoesNotCoverPoint(res.LoupeRect, 1528, 856);
        Assert.Equal(LoupeQuadrant.TopLeft, res.Quadrant);
    }

    [Fact]
    public void TinySelection_DoesNotCauseDirectionJitter()
    {
        // 7. 极小选区避让（小于 12 DIP 缓冲时保持初始方向稳定）
        var engine = new LoupePlacementEngine();
        engine.Compute(IdleInput(600, 400)); // 初始 BottomRight

        // 围绕起点 (600, 400) 拉出 4~8 DIP 极小选区反复四向轻晃
        (double x, double y)[] tinyMoves =
        [
            (605, 405), (595, 404), (594, 395), (606, 396), (592, 392), (608, 408)
        ];
        foreach (var (x, y) in tinyMoves)
        {
            var res = engine.Compute(DragInput(x, y, 600, 400, x, y));
            Assert.Equal(LoupeQuadrant.BottomRight, res.Quadrant);
        }
    }

    [Fact]
    public void CrossingDragOrigin_UsesHysteresisBufferThenSwitchesSmoothly()
    {
        // 8. 鼠标穿过框选起点
        var engine = new LoupePlacementEngine();
        // 先向右下拖出明显选区
        Assert.Equal(LoupeQuadrant.BottomRight, engine.Compute(DragInput(720, 500, 600, 400, 720, 500)).Quadrant);

        // 穿过起点仅 6 DIP（仍在 12 DIP 缓冲内），不立即跳动
        Assert.Equal(LoupeQuadrant.BottomRight, engine.Compute(DragInput(594, 394, 600, 400, 594, 394)).Quadrant);

        // 明确越过起点超过 12 DIP 后，平滑切至左上方保持在选区外部
        var switched = engine.Compute(DragInput(560, 360, 600, 400, 560, 360));
        Assert.Equal(LoupeQuadrant.TopLeft, switched.Quadrant);
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(switched.LoupeRect, new Rect(560, 360, 40, 40)));
    }

    [Fact]
    public void SmallReverseMouseMovement_DoesNotFlipQuadrant()
    {
        // 9. 鼠标小幅反向移动（大选区收缩但未越过锚点，方向完全不变）
        var engine = new LoupePlacementEngine();
        Assert.Equal(LoupeQuadrant.BottomRight, engine.Compute(DragInput(900, 650, 400, 250, 900, 650)).Quadrant);

        // 光标向左上回缩 80 DIP，但活动端点仍在锚点右下方
        var res1 = engine.Compute(DragInput(860, 610, 400, 250, 860, 610));
        var res2 = engine.Compute(DragInput(820, 570, 400, 250, 820, 570));
        Assert.Equal(LoupeQuadrant.BottomRight, res1.Quadrant);
        Assert.Equal(LoupeQuadrant.BottomRight, res2.Quadrant);
    }

    [Fact]
    public void AltMoveSelection_LocksQuadrantAvoidsEdgesAndResumesAfterRelease()
    {
        // 10. Alt 移动选区兼容性
        var session = new CaptureSelectionSession(1920, 1080);
        var engine = new LoupePlacementEngine();

        // 从右下向左上拉框 → 期望 TopLeft
        session.BeginSelection(900, 700);
        session.UpdatePointer(500, 400);
        var r1 = engine.Compute(DragInput(500, 400, session.AnchorX, session.AnchorY, session.ActiveX, session.ActiveY, sw: 1920, sh: 1080));
        Assert.Equal(LoupeQuadrant.TopLeft, r1.Quadrant);

        // 按住 Alt 向右下方移动选区（未触边）：保持进入前的 TopLeft，不抖动且选区宽高不变
        Assert.True(session.OnAltKeyDown(false, false, 500, 400));
        session.UpdatePointer(700, 550);
        Assert.Equal(new Int32Rect(700, 550, 400, 300), session.Selection);
        var rMove = engine.Compute(DragInput(700, 550, session.AnchorX, session.AnchorY, session.ActiveX, session.ActiveY, moving: true, sw: 1920, sh: 1080));
        Assert.Equal(LoupeQuadrant.TopLeft, rMove.Quadrant);

        // 按住 Alt 拖向屏幕左上角：TopLeft 放不下时按边界避让且完整留在屏内
        session.UpdatePointer(20, 20);
        Assert.Equal(400, session.Selection.Width);
        Assert.Equal(300, session.Selection.Height);
        var rEdge = engine.Compute(DragInput(20, 20, session.AnchorX, session.AnchorY, session.ActiveX, session.ActiveY, moving: true, sw: 1920, sh: 1080));
        AssertInsideScreen(rEdge.LoupeRect, 1920, 1080);
        AssertDoesNotCoverPoint(rEdge.LoupeRect, 20, 20);

        // 移回屏幕中部并松开 Alt：恢复自由框选避让逻辑
        session.UpdatePointer(500, 400);
        Assert.True(session.OnAltKeyUp(false, 500, 400));
        var rAfter = engine.Compute(DragInput(500, 400, session.AnchorX, session.AnchorY, session.ActiveX, session.ActiveY, moving: false, sw: 1920, sh: 1080));
        Assert.Equal(LoupeQuadrant.TopLeft, rAfter.Quadrant);
    }

    [Fact]
    public void SizeTagAndLoupe_CoordinateWithoutOverlapInSinglePass()
    {
        // 11. 放大镜与尺寸标签重叠处理（优先调放大镜方向；若仍重叠则自动移尺寸标签）
        var engine = new LoupePlacementEngine();

        // 场景 A：选区顶部贴近屏幕顶边、光标贴近左上角附近，尺寸标签与放大镜极易冲突
        var res = engine.Compute(DragInput(
            cx: 40, cy: 12,
            anchorX: 400, anchorY: 220,
            activeX: 40, activeY: 12,
            sw: 1536, sh: 864,
            hasSizeTag: true));

        Assert.True(res.HasSizeTag);
        AssertInsideScreen(res.LoupeRect, 1536, 864);
        AssertInsideScreen(res.SizeTagRect, 1536, 864);
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(res.LoupeRect, res.SizeTagRect));

        // 场景 B：极窄且极矮的角落选区，单次计算后两者依然互不覆盖
        var tight = engine.Compute(DragInput(
            cx: 1510, cy: 18,
            anchorX: 1470, anchorY: 40,
            activeX: 1510, activeY: 18,
            sw: 1536, sh: 864,
            hasSizeTag: true));
        AssertInsideScreen(tight.LoupeRect, 1536, 864);
        AssertInsideScreen(tight.SizeTagRect, 1536, 864);
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(tight.LoupeRect, tight.SizeTagRect));
    }

    [Fact]
    public void NegativeOriginSecondaryMonitor_KeepsLoupeStrictlyWithinLocalMonitorBounds()
    {
        // 12. 多屏负坐标（副屏位于主屏左上 (-1920, -1080) @ 175% DPI）
        const int originX = -1920, originY = -1080;
        const int physW = 2360, physH = 1640;
        const double scale = 1.75;
        double dipW = physW / scale;
        double dipH = physH / scale;

        var engine = new LoupePlacementEngine();
        // 鼠标位于副屏右下角物理像素 (originX + physW - 5, originY + physH - 5)
        double localCursorX = (physW - 5) / scale;
        double localCursorY = (physH - 5) / scale;
        var res = engine.Compute(IdleInput(localCursorX, localCursorY, dipW, dipH));

        Assert.Equal(LoupeQuadrant.TopLeft, res.Quadrant);
        AssertInsideScreen(res.LoupeRect, dipW, dipH);
        AssertDoesNotCoverPoint(res.LoupeRect, localCursorX, localCursorY);

        // 换算回全局物理坐标也必须严格落在副屏矩形内，绝不跨入主屏
        double globalRightPx = originX + res.LoupeRect.Right * scale;
        double globalBottomPx = originY + res.LoupeRect.Bottom * scale;
        Assert.True(globalRightPx <= originX + physW + 1e-3);
        Assert.True(globalBottomPx <= originY + physH + 1e-3);
    }

    [Theory]
    [InlineData(1920, 1080, 1.0)]   // 100% 横屏
    [InlineData(1920, 1080, 1.25)]  // 125%
    [InlineData(2560, 1440, 1.5)]   // 150%
    [InlineData(2360, 1640, 1.75)]  // 175%
    [InlineData(3840, 2160, 2.0)]   // 200%
    [InlineData(1080, 1920, 1.25)]  // 竖屏 125%
    public void MixedDpiAndPortraitDisplays_KeepLoupeInsideBoundsAtAllEdges(
        int physW, int physH, double scale)
    {
        // 13. 混合 DPI 坐标转换及竖屏显示器
        double dipW = physW / scale;
        double dipH = physH / scale;
        var engine = new LoupePlacementEngine();

        (double x, double y)[] probes =
        [
            (0, 0),
            (dipW - 1, 0),
            (0, dipH - 1),
            (dipW - 1, dipH - 1),
            (dipW / 2, dipH / 2),
        ];

        foreach (var (x, y) in probes)
        {
            var res = engine.Compute(IdleInput(x, y, dipW, dipH));
            AssertInsideScreen(res.LoupeRect, dipW, dipH);
            AssertDoesNotCoverPoint(res.LoupeRect, x, y);
        }
    }

    [Fact]
    public void RapidContinuousMouseMovement_FollowsDirectlyWithZeroHeapAllocation()
    {
        // 14. 快速连续移动鼠标：直接跟随无滞后，且计算路径零托管堆分配
        var engine = new LoupePlacementEngine();
        // 预热（含 JIT）
        engine.Compute(DragInput(300, 300, 100, 100, 300, 300));

        bool allInside = true;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            double x = (i * 19.0) % 1536.0;
            double y = (i * 13.0) % 864.0;
            var res = engine.Compute(DragInput(x, y, 768, 432, x, y));
            if (res.LoupeRect.Left < 0 || res.LoupeRect.Top < 0 ||
                res.LoupeRect.Right > 1536.0 + 1e-6 || res.LoupeRect.Bottom > 864.0 + 1e-6)
            {
                allInside = false;
            }
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.True(allInside);
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void RepeatedStartAndExitSessions_ResetStateCleanly()
    {
        // 15. 连续启动和退出截图后的状态重置
        var engine = new LoupePlacementEngine();

        // 第一次会话：停在屏幕右下角（TopLeft）并曾进入 Alt 移动锁定
        engine.Compute(DragInput(1520, 850, 900, 500, 1520, 850, moving: true));
        Assert.Equal(LoupeQuadrant.TopLeft, engine.CurrentQuadrant);

        // 退出并开启新一次截图会话：重置后必须回到默认 BottomRight
        engine.Reset();
        var next = engine.Compute(IdleInput(600, 400));
        Assert.Equal(LoupeQuadrant.BottomRight, next.Quadrant);
        Assert.Equal(600 + LoupePlacementEngine.CursorGap, next.LoupeRect.X);
        Assert.Equal(400 + LoupePlacementEngine.CursorGap, next.LoupeRect.Y);
    }

    [Theory]
    [InlineData(500, 8, 900, 320)]
    [InlineData(500, 8, 504, 12)]
    [InlineData(500, 420, 504, 424)]
    [InlineData(1533, 860, 1535, 863)]
    public void TagClearsPointerEvenWhenLensDoesNotOverlapIt(int x, int y, int ax, int ay)
    {
        var result = new LoupePlacementEngine().Compute(DragInput(x, y, ax, ay, x, y));
        Assert.True(result.HasSizeTag);
        AssertInsideScreen(result.SizeTagRect, 1536, 864);
        var keepout = new Rect(x - 10, y - 10, 20, 20);
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(keepout, result.SizeTagRect));
        Assert.Equal(0.0, LoupePlacementEngine.IntersectionArea(result.LoupeRect, result.SizeTagRect));
    }
}
