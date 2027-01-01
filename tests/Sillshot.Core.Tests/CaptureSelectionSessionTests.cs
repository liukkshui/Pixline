using System.Windows;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class CaptureSelectionSessionTests
{
    [Fact]
    public void FreeSelection_AllowsArbitraryAspectRatio_WithoutSquareConstraint()
    {
        // 覆盖 1. 自由框选 & 2. Shift 不再限制比例（自由矩形不受比例约束）
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 120);
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);

        session.UpdatePointer(900, 320); // 800 x 200 非正方形
        Assert.Equal(new Int32Rect(100, 120, 800, 200), session.Selection);

        session.UpdatePointer(250, 920); // 150 x 800 竖长矩形
        Assert.Equal(new Int32Rect(100, 120, 150, 800), session.Selection);

        var committed = session.CompleteSelection(250, 920);
        Assert.Equal(new Int32Rect(100, 120, 150, 800), committed);
        Assert.Equal(CaptureSelectionMode.Idle, session.Mode);
    }

    [Theory]
    [InlineData(100, 100, 900, 700, 100, 50)]  // 1. 左上 → 右下
    [InlineData(900, 100, 100, 700, 100, 50)]  // 2. 右上 → 左下
    [InlineData(100, 700, 900, 100, 100, 50)]  // 3. 左下 → 右上
    [InlineData(900, 700, 100, 100, 100, 50)]  // 4. 右下 → 左上
    public void FourDragDirections_MovePreservesSizeAndAnchorDirection(
        int startX, int startY, int endX, int endY, int dx, int dy)
    {
        // 覆盖 3. 四种方向框选后整体移动 & 4. 移动过程中保持宽高不变
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(startX, startY);
        session.UpdatePointer(endX, endY);

        var beforeRect = session.Selection;
        Assert.Equal(800, beforeRect.Width);
        Assert.Equal(600, beforeRect.Height);

        // 覆盖 5. Alt 按下瞬间位置不变
        Assert.True(session.OnAltKeyDown(isRightAlt: false, isRepeat: false, endX, endY));
        Assert.Equal(CaptureSelectionMode.MovingSelection, session.Mode);
        Assert.Equal(beforeRect, session.Selection);

        // 整体平移 (dx, dy)
        session.UpdatePointer(endX + dx, endY + dy);
        var movedRect = new Int32Rect(beforeRect.X + dx, beforeRect.Y + dy, beforeRect.Width, beforeRect.Height);
        Assert.Equal(movedRect, session.Selection);
        Assert.Equal(startX + dx, session.AnchorX);
        Assert.Equal(startY + dy, session.AnchorY);
        Assert.Equal(endX + dx, session.ActiveX);
        Assert.Equal(endY + dy, session.ActiveY);

        // 覆盖 6. Alt 松开瞬间位置不变
        Assert.True(session.OnAltKeyUp(isRightAlt: false, endX + dx, endY + dy));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);
        Assert.Equal(movedRect, session.Selection);

        // 松开后鼠标原地不动（同坐标 MouseMove），选区绝对不能变化
        session.UpdatePointer(endX + dx, endY + dy);
        Assert.Equal(movedRect, session.Selection);
    }

    [Fact]
    public void ResizeAfterMove_SmoothlyAdjustsFromMovedActiveCorner_NoJump()
    {
        // 覆盖 7. 移动后继续调整宽高（文档示例：800x600 右移 100 → 仍 800x600 → 右移 20 → 820x600）
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(900, 700);
        Assert.Equal(new Int32Rect(100, 100, 800, 600), session.Selection);

        Assert.True(session.OnAltKeyDown(false, false, 900, 700));
        session.UpdatePointer(1000, 700); // 向右移 100px
        Assert.Equal(new Int32Rect(200, 100, 800, 600), session.Selection);

        Assert.True(session.OnAltKeyUp(false, 1000, 700));
        Assert.Equal(new Int32Rect(200, 100, 800, 600), session.Selection);

        // 鼠标不动，选区完全不变
        session.UpdatePointer(1000, 700);
        Assert.Equal(new Int32Rect(200, 100, 800, 600), session.Selection);

        // 鼠标再向右移动 20px，平滑变为 820x600
        session.UpdatePointer(1020, 700);
        Assert.Equal(new Int32Rect(200, 100, 820, 600), session.Selection);
    }

    [Fact]
    public void RepeatedAltToggleInSingleDrag_RemainsExactWithoutDrift()
    {
        // 覆盖 8. 同一次框选反复切换移动模式
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(200, 200);
        session.UpdatePointer(500, 400); // 300x200

        // 第 1 次移动 (+50, +30) -> (250, 230, 300, 200)
        Assert.True(session.OnAltKeyDown(false, false, 500, 400));
        session.UpdatePointer(550, 430);
        Assert.True(session.OnAltKeyUp(false, 550, 430));
        Assert.Equal(new Int32Rect(250, 230, 300, 200), session.Selection);

        // 调整大小 (+40, +60) -> (250, 230, 340, 260)
        session.UpdatePointer(590, 490);
        Assert.Equal(new Int32Rect(250, 230, 340, 260), session.Selection);

        // 第 2 次移动 (-100, -80) -> (150, 150, 340, 260)
        Assert.True(session.OnAltKeyDown(true, false, 590, 490));
        session.UpdatePointer(490, 410);
        Assert.True(session.OnAltKeyUp(true, 490, 410));
        Assert.Equal(new Int32Rect(150, 150, 340, 260), session.Selection);

        // 第 3 次快速按下又松开（光标未动），绝不跳动
        Assert.True(session.OnAltKeyDown(false, false, 490, 410));
        Assert.True(session.OnAltKeyUp(false, 490, 410));
        Assert.Equal(new Int32Rect(150, 150, 340, 260), session.Selection);

        // 再微调 (-20, +10) -> (150, 150, 320, 270)
        session.UpdatePointer(470, 420);
        Assert.Equal(new Int32Rect(150, 150, 320, 270), session.Selection);
    }

    [Fact]
    public void ScreenEdgesAndCorners_ClampPositionWithoutShrinkingSelection()
    {
        // 覆盖 9. 选区到达四个屏幕边界 & 10. 选区到达四个屏幕角落
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(500, 300);
        session.UpdatePointer(1300, 900); // 800x600

        Assert.True(session.OnAltKeyDown(false, false, 1300, 900));

        // 右边界
        session.UpdatePointer(3000, 900);
        Assert.Equal(new Int32Rect(1120, 300, 800, 600), session.Selection);

        // 右下角
        session.UpdatePointer(3000, 2000);
        Assert.Equal(new Int32Rect(1120, 480, 800, 600), session.Selection);

        // 左下角
        session.UpdatePointer(-500, 2000);
        Assert.Equal(new Int32Rect(0, 480, 800, 600), session.Selection);

        // 左上角
        session.UpdatePointer(-500, -500);
        Assert.Equal(new Int32Rect(0, 0, 800, 600), session.Selection);

        // 右上角
        session.UpdatePointer(2500, -500);
        Assert.Equal(new Int32Rect(1120, 0, 800, 600), session.Selection);
    }

    [Fact]
    public void ReverseFromEdge_RespondsImmediatelyWithNoDeadZoneAndNoJumpOnRelease()
    {
        // 覆盖 11. 边界反向移动（无空行程）+ 到达边界后松开 Alt 不跳动
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(500, 200);
        session.UpdatePointer(1300, 800); // 800x600

        Assert.True(session.OnAltKeyDown(false, false, 1300, 800));

        // 先拖到右边界并继续超推 400px（鼠标到 2320）
        session.UpdatePointer(2320, 800);
        Assert.Equal(new Int32Rect(1120, 200, 800, 600), session.Selection);

        // 向左回拉仅 10px（到 2310）：应立刻响应向左移动 10px，绝无 400px 空行程
        session.UpdatePointer(2310, 800);
        Assert.Equal(new Int32Rect(1110, 200, 800, 600), session.Selection);

        // 再次推回右边界（到 1919）并松开 Alt
        session.UpdatePointer(2350, 800);
        Assert.Equal(new Int32Rect(1120, 200, 800, 600), session.Selection);
        Assert.True(session.OnAltKeyUp(false, 1919, 800));
        Assert.Equal(new Int32Rect(1120, 200, 800, 600), session.Selection);

        // 松开后原地 MouseMove 不跳动；向左移 20px 平滑缩小为 780x600
        session.UpdatePointer(1919, 800);
        Assert.Equal(new Int32Rect(1120, 200, 800, 600), session.Selection);
        session.UpdatePointer(1899, 800);
        Assert.Equal(new Int32Rect(1120, 200, 780, 600), session.Selection);
    }

    [Fact]
    public void NegativeOriginMonitor_ComputesExactAbsoluteScreenRect()
    {
        // 覆盖 12. 负坐标显示器（副屏位于主屏左侧/上方，origin = (-1920, -1080)）
        var session = new CaptureSelectionSession(1920, 1080, originX: -1920, originY: -1080);
        session.BeginSelection(200, 150);
        session.UpdatePointer(600, 450); // 相对 (200, 150, 400, 300)
        Assert.Equal(new Int32Rect(-1720, -930, 400, 300), session.SelectedScreenRectPx);

        Assert.True(session.OnAltKeyDown(false, false, 600, 450));
        session.UpdatePointer(450, 350); // 平移 (-150, -100)
        Assert.Equal(new Int32Rect(50, 50, 400, 300), session.Selection);
        Assert.Equal(new Int32Rect(-1870, -1030, 400, 300), session.SelectedScreenRectPx);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    [InlineData(1.35)] // 自定义 DPI
    public void MixedDpiConversion_PreservesExactPhysicalSelectionThroughMove(double scale)
    {
        // 覆盖 13. 混合 DPI 缩放与自定义 DPI
        var session = new CaptureSelectionSession(2560, 1440);
        var (sx, sy) = CaptureSelectionSession.DipToPhysicalPixel(120 / scale, 240 / scale, scale);
        var (ex, ey) = CaptureSelectionSession.DipToPhysicalPixel(920 / scale, 840 / scale, scale);
        Assert.Equal((120, 240), (sx, sy));
        Assert.Equal((920, 840), (ex, ey));

        session.BeginSelection(sx, sy);
        session.UpdatePointer(ex, ey);
        Assert.Equal(new Int32Rect(120, 240, 800, 600), session.Selection);

        Assert.True(session.OnAltKeyDown(false, false, ex, ey));
        var (mx, my) = CaptureSelectionSession.DipToPhysicalPixel(1020 / scale, 900 / scale, scale);
        session.UpdatePointer(mx, my);
        Assert.Equal(new Int32Rect(220, 300, 800, 600), session.Selection);

        Assert.True(session.OnAltKeyUp(false, mx, my));
        Assert.Equal(new Int32Rect(220, 300, 800, 600), session.Selection);
    }

    [Fact]
    public void ZeroOrTinySelection_CannotEnterMoveMode()
    {
        // 覆盖 14. 零面积选区（及 < 4x4 无效选区）禁止进入移动模式
        var session = new CaptureSelectionSession(1920, 1080);

        // Idle 状态按 Alt 无效
        Assert.False(session.OnAltKeyDown(false, false, 100, 100));
        Assert.Equal(CaptureSelectionMode.Idle, session.Mode);

        // 零面积选区按 Alt 无效
        session.BeginSelection(100, 100);
        Assert.False(session.OnAltKeyDown(false, false, 100, 100));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);

        // 3x3 小于可用阈值仍无效
        session.UpdatePointer(103, 103);
        Assert.False(SelectionMath.IsUsable(session.Selection));
        Assert.False(session.OnAltKeyDown(true, false, 103, 103));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);
    }

    [Fact]
    public void LostCapture_AndDeactivated_CleanUpMoveState()
    {
        // 覆盖 15. 鼠标捕获丢失 & Alt+Tab 窗口失焦清理移动状态
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(400, 300);
        Assert.True(session.OnAltKeyDown(false, false, 400, 300));
        Assert.True(session.IsMoving);

        // 模拟 Alt+Tab 窗口失焦：安全退出移动并清理 Alt 态
        Assert.True(session.OnWindowDeactivated(400, 300));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);
        Assert.False(session.IsAnyAltDown);

        // 模拟丢失鼠标捕获：彻底复位
        session.Reset();
        Assert.Equal(CaptureSelectionMode.Idle, session.Mode);
        Assert.Equal(default, session.Selection);
    }

    [Fact]
    public void MouseUpWhileAltHeld_CommitsMovedSelectionWithoutRecalculatingAsResize()
    {
        // 覆盖 16. 按住 Alt 松开鼠标直接提交移动后的选区
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(500, 400); // 400x300

        Assert.True(session.OnAltKeyDown(false, false, 500, 400));
        session.UpdatePointer(700, 500); // 移至 (300, 200, 400, 300)

        // 按住 Alt 期间鼠标抬起（伴随最后 10px 位移）
        var committed = session.CompleteSelection(710, 505);
        Assert.Equal(new Int32Rect(310, 205, 400, 300), committed);
        Assert.Equal(CaptureSelectionMode.Idle, session.Mode);
    }

    [Fact]
    public void InitialHotkeyAltResidual_IsIgnoredUntilFullyReleased()
    {
        // 覆盖 17. Alt+Z / Alt+C 启动残留按键拦截
        var session = new CaptureSelectionSession(1920, 1080);
        session.InitializeAltState(leftAltDown: true, rightAltDown: false);
        Assert.True(session.IgnoreInitialAlt);

        // 残留 Alt 未松开时开始拉框，绝不能误入移动模式
        session.BeginSelection(100, 100);
        session.UpdatePointer(400, 300);
        Assert.False(session.OnAltKeyDown(false, false, 400, 300));
        Assert.False(session.ReconcileAltState(true, false, 400, 300));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);

        // 残留 Alt 完整释放后，拦截解除
        session.OnAltKeyUp(false, 400, 300);
        Assert.False(session.IgnoreInitialAlt);
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);

        // 新按下 Alt 才正常进入移动模式
        Assert.True(session.OnAltKeyDown(false, false, 400, 300));
        Assert.Equal(CaptureSelectionMode.MovingSelection, session.Mode);
    }

    [Fact]
    public void BothLeftAndRightAlt_StayMovingUntilBothReleased_AndIgnoresKeyRepeat()
    {
        // 覆盖 18. 左右 Alt 同时按下 & 键盘自动重复去重
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(500, 400);

        // 按下左 Alt 进入移动
        Assert.True(session.OnAltKeyDown(isRightAlt: false, isRepeat: false, 500, 400));
        Assert.True(session.IsMoving);

        // 键盘自动重复事件被忽略，不会重置移动基准
        session.UpdatePointer(560, 440);
        Assert.False(session.OnAltKeyDown(isRightAlt: false, isRepeat: true, 560, 440));
        Assert.Equal(new Int32Rect(160, 140, 400, 300), session.Selection);

        // 同时按下右 Alt
        Assert.False(session.OnAltKeyDown(isRightAlt: true, isRepeat: false, 560, 440));
        Assert.True(session.IsLeftAltDown);
        Assert.True(session.IsRightAltDown);

        // 松开左 Alt，但右 Alt 仍按着 -> 不应提前退出移动模式
        Assert.False(session.OnAltKeyUp(isRightAlt: false, 560, 440));
        Assert.Equal(CaptureSelectionMode.MovingSelection, session.Mode);

        // 继续移动仍保持宽高不变
        session.UpdatePointer(600, 460);
        Assert.Equal(new Int32Rect(200, 160, 400, 300), session.Selection);

        // 松开右 Alt -> 此时双 Alt 全释放，才退出移动模式且零跳动
        Assert.True(session.OnAltKeyUp(isRightAlt: true, 600, 460));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);
        Assert.Equal(new Int32Rect(200, 160, 400, 300), session.Selection);
    }

    [Fact]
    public void EscOrRightClickCancel_ClearsSelectionAndMoveState()
    {
        // 覆盖 19. Esc 和右键取消（完整清理选区与移动状态）
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(200, 200);
        session.UpdatePointer(600, 500);
        Assert.True(session.OnAltKeyDown(false, false, 600, 500));
        session.UpdatePointer(650, 550);

        session.Reset();
        Assert.Equal(CaptureSelectionMode.Idle, session.Mode);
        Assert.False(session.IsDragging);
        Assert.False(session.IsMoving);
        Assert.Equal(default, session.Selection);
    }

    [Fact]
    public void CrossOriginalAnchorAfterMove_FlipsDirectionSmoothly()
    {
        // 覆盖 20. 选区反向跨越锚点
        var session = new CaptureSelectionSession(1920, 1080);
        // 初始从右下 (800, 600) 向左上 (400, 300) 框选
        session.BeginSelection(800, 600);
        session.UpdatePointer(400, 300); // Selection=(400,300,400,300), Anchor=(800,600), Active=(400,300)

        // 按住 Alt 向右移 100、向下移 50
        Assert.True(session.OnAltKeyDown(false, false, 400, 300));
        session.UpdatePointer(500, 350);
        // Anchor 平移到 (900, 650)，Active 平移到 (500, 350)
        Assert.Equal(new Int32Rect(500, 350, 400, 300), session.Selection);
        Assert.Equal((900, 650), (session.AnchorX, session.AnchorY));
        Assert.Equal((500, 350), (session.ActiveX, session.ActiveY));

        // 松开 Alt 后拖动活动端点越过新锚点 (900, 650) 到 (1100, 850)
        Assert.True(session.OnAltKeyUp(false, 500, 350));
        session.UpdatePointer(1100, 850);
        Assert.Equal(new Int32Rect(900, 650, 200, 200), session.Selection);
        Assert.Equal((900, 650), (session.AnchorX, session.AnchorY));
        Assert.Equal((1100, 850), (session.ActiveX, session.ActiveY));
    }

    [Fact]
    public void ReconcileAltState_RecoversFromLostKeyUpEvent()
    {
        // 键盘事件丢失兜底：鼠标移动中检测到物理 Alt 已松开，自动安全退出移动模式且零跳动
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(500, 400);
        Assert.True(session.OnAltKeyDown(false, false, 500, 400));
        session.UpdatePointer(600, 450); // Selection=(200,150,400,300)

        // 模拟 KeyUp 丢失，鼠标事件里 reconcile 发现左右 Alt 均已松开
        Assert.True(session.ReconcileAltState(false, false, 600, 450));
        Assert.Equal(CaptureSelectionMode.Selecting, session.Mode);
        Assert.Equal(new Int32Rect(200, 150, 400, 300), session.Selection);

        session.UpdatePointer(630, 450);
        Assert.Equal(new Int32Rect(200, 150, 430, 300), session.Selection);
    }

    [Fact]
    public void SelectionMath_TranslateClamped_PreservesSizeAtAllBounds()
    {
        var rect = new Int32Rect(100, 100, 800, 600);
        Assert.Equal(new Int32Rect(1120, 480, 800, 600), SelectionMath.TranslateClamped(rect, 5000, 5000, 1920, 1080));
        Assert.Equal(new Int32Rect(0, 0, 800, 600), SelectionMath.TranslateClamped(rect, -5000, -5000, 1920, 1080));
        Assert.Equal(new Int32Rect(250, 180, 800, 600), SelectionMath.TranslateClamped(rect, 150, 80, 1920, 1080));
    }

    [Fact]
    public void AltRelease_AppliesPendingMotionBeforeResizing()
    {
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(500, 400);
        session.OnAltKeyDown(false, false, 500, 400);
        session.UpdatePointer(540, 420);
        session.OnAltKeyUp(false, 570, 425);
        Assert.Equal(new Int32Rect(170, 125, 400, 300), session.Selection);
        Assert.Equal(new Int32Rect(170, 125, 410, 300), session.CompleteSelection(580, 425));
    }

    [Fact]
    public void Deactivation_RequiresFreshAltPressToResumeMoving()
    {
        var session = new CaptureSelectionSession(1920, 1080);
        session.BeginSelection(100, 100);
        session.UpdatePointer(500, 400);
        session.OnAltKeyDown(false, false, 500, 400);
        session.OnWindowDeactivated(500, 400);
        session.ReconcileAltState(true, false, 500, 400);
        Assert.False(session.IsMoving);
        session.ReconcileAltState(false, false, 500, 400);
        Assert.True(session.OnAltKeyDown(false, false, 500, 400));
    }
}
