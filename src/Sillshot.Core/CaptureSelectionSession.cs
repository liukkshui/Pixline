using System.Windows;

namespace Sillshot.Core;

/// <summary>截图覆盖层的框选交互状态。</summary>
public enum CaptureSelectionMode
{
    /// <summary>空闲（未按下左键拖动）。</summary>
    Idle,

    /// <summary>自由矩形框选（拖动活动端点调整选区大小与方向）。</summary>
    Selecting,

    /// <summary>按住 Alt 整体移动选区（宽高保持完全不变，同步平移两端点）。</summary>
    MovingSelection,
}

/// <summary>
/// 截图框选与「按住 Alt 整体移动选区」的纯核心状态机（物理像素整数空间）。
///
/// 设计要点：
/// 1. 所有坐标、选区与偏移均为物理像素整数，仅在 UI 绘制边界与 DIP 换算，无累计浮点误差；
/// 2. 完整维护锚点 (Anchor) 与活动端点 (Active)，支持左上/右上/左下/右下四个方向及反向跨锚点拖动；
/// 3. 移动时使用相对基准坐标差计算位移，并在撞击屏幕边界的轴上重锚定，避免反向移动产生空行程；
/// 4. 退出移动模式时计算 CursorOffset = Active - Cursor，确保松开 Alt 瞬间与后续移动零跳动；
/// 5. 启动时若检测到 Alt 仍按下（如 Alt+Z / Alt+C 热键残留），忽略本次残留直至左右 Alt 全部释放；
/// 6. 独立跟踪左/右 Alt，单侧松开而另一侧仍按着时不提前退出移动状态。
/// </summary>
public sealed class CaptureSelectionSession
{
    private int _moveBaseRectX;
    private int _moveBaseRectY;
    private int _moveBaseRectW;
    private int _moveBaseRectH;
    private int _moveBaseCursorX;
    private int _moveBaseCursorY;
    private int _anchorRelX;
    private int _anchorRelY;
    private int _activeRelX;
    private int _activeRelY;
    private int _cursorOffsetX;
    private int _cursorOffsetY;

    public int ScreenWidth { get; }
    public int ScreenHeight { get; }
    public int OriginX { get; }
    public int OriginY { get; }

    public CaptureSelectionMode Mode { get; private set; } = CaptureSelectionMode.Idle;
    public bool IsDragging => Mode != CaptureSelectionMode.Idle;
    public bool IsMoving => Mode == CaptureSelectionMode.MovingSelection;

    public Int32Rect Selection { get; private set; }

    /// <summary>当前选区对应的屏幕绝对物理像素矩形（支持负坐标显示器）。</summary>
    public Int32Rect SelectedScreenRectPx => new(
        Selection.X + OriginX,
        Selection.Y + OriginY,
        Selection.Width,
        Selection.Height);

    /// <summary>自由框选时的固定锚点（相对冻结帧左上角，物理像素）。</summary>
    public int AnchorX { get; private set; }
    public int AnchorY { get; private set; }

    /// <summary>自由框选时的活动端点（相对冻结帧左上角，物理像素）。</summary>
    public int ActiveX { get; private set; }
    public int ActiveY { get; private set; }

    public bool IsLeftAltDown { get; private set; }
    public bool IsRightAltDown { get; private set; }
    public bool IsAnyAltDown => IsLeftAltDown || IsRightAltDown;

    /// <summary>进入截图时 Alt 仍按下（热键残留），在该标志清除前禁止触发选区移动。</summary>
    public bool IgnoreInitialAlt { get; private set; }

    public CaptureSelectionSession(int screenWidth, int screenHeight, int originX = 0, int originY = 0)
    {
        if (screenWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(screenWidth), screenWidth, "屏幕宽度必须为正整数");
        if (screenHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(screenHeight), screenHeight, "屏幕高度必须为正整数");

        ScreenWidth = screenWidth;
        ScreenHeight = screenHeight;
        OriginX = originX;
        OriginY = originY;
    }

    /// <summary>
    /// 统一将窗口内 DIP 坐标换算为相对冻结帧的物理像素整数（兼容混合 DPI 与自定义缩放）。
    /// </summary>
    public static (int X, int Y) DipToPhysicalPixel(double dipX, double dipY, double scale)
    {
        // 加 1e-6 避免 120 / 1.25 * 1.25 = 119.999999 被截断少 1px。
        int x = (int)Math.Floor(dipX * scale + 1e-6);
        int y = (int)Math.Floor(dipY * scale + 1e-6);
        return (x, y);
    }

    /// <summary>截图覆盖层启动时记录初始 Alt 按键状态；若热键 Alt 尚未松开则标记忽略残留。</summary>
    public void InitializeAltState(bool leftAltDown, bool rightAltDown)
    {
        IsLeftAltDown = leftAltDown;
        IsRightAltDown = rightAltDown;
        IgnoreInitialAlt = leftAltDown || rightAltDown;
    }

    /// <summary>鼠标左键按下，开始一次新的自由框选。</summary>
    public void BeginSelection(int cursorX, int cursorY)
    {
        int clampedX = Math.Clamp(cursorX, 0, ScreenWidth);
        int clampedY = Math.Clamp(cursorY, 0, ScreenHeight);

        AnchorX = clampedX;
        AnchorY = clampedY;
        ActiveX = clampedX;
        ActiveY = clampedY;
        _cursorOffsetX = 0;
        _cursorOffsetY = 0;
        Selection = default;
        Mode = CaptureSelectionMode.Selecting;
    }

    /// <summary>
    /// 鼠标移动时更新选区：自由框选模式无比例限制（Shift 不影响）；
    /// 移动模式严格保持宽高不变并约束在当前屏幕内，撞边轴实时重锚定以消除反向空行程。
    /// </summary>
    public bool UpdatePointer(int cursorX, int cursorY)
    {
        if (Mode == CaptureSelectionMode.Idle)
            return false;

        if (Mode == CaptureSelectionMode.Selecting)
        {
            ActiveX = Math.Clamp(cursorX + _cursorOffsetX, 0, ScreenWidth);
            ActiveY = Math.Clamp(cursorY + _cursorOffsetY, 0, ScreenHeight);
            Selection = SelectionMath.Normalize(AnchorX, AnchorY, ActiveX, ActiveY);
            return true;
        }

        // MovingSelection：以移动基准整数差计算位移，绝不累加浮点误差。
        _lastMoveX = cursorX;
        _lastMoveY = cursorY;
        int maxX = Math.Max(0, ScreenWidth - _moveBaseRectW);
        int maxY = Math.Max(0, ScreenHeight - _moveBaseRectH);

        int rawX = _moveBaseRectX + (cursorX - _moveBaseCursorX);
        int newX = Math.Clamp(rawX, 0, maxX);
        if (newX != rawX)
        {
            // 撞到左/右边界时将该轴重锚定到当前光标，使反向回拉 1px 即刻响应（无空行程）。
            _moveBaseRectX = newX;
            _moveBaseCursorX = cursorX;
        }

        int rawY = _moveBaseRectY + (cursorY - _moveBaseCursorY);
        int newY = Math.Clamp(rawY, 0, maxY);
        if (newY != rawY)
        {
            _moveBaseRectY = newY;
            _moveBaseCursorY = cursorY;
        }

        Selection = new Int32Rect(newX, newY, _moveBaseRectW, _moveBaseRectH);
        AnchorX = newX + _anchorRelX;
        AnchorY = newY + _anchorRelY;
        ActiveX = newX + _activeRelX;
        ActiveY = newY + _activeRelY;
        return true;
    }

    /// <summary>
    /// 响应 Alt 按下事件。
    /// 仅当非自动重复、非启动残留 Alt、已进入自由框选且当前存在有效选区时进入移动模式。
    /// </summary>
    public bool OnAltKeyDown(bool isRightAlt, bool isRepeat, int cursorX, int cursorY)
    {
        if (isRepeat)
            return false;

        if (isRightAlt)
            IsRightAltDown = true;
        else
            IsLeftAltDown = true;

        if (IgnoreInitialAlt)
            return false;

        if (Mode == CaptureSelectionMode.Selecting && SelectionMath.IsUsable(Selection))
        {
            EnterMoveMode(cursorX, cursorY);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 响应 Alt 松开事件。
    /// 若另一侧 Alt 仍处于按下状态，则保持移动模式；双侧均松开时才解除残留拦截或退出移动模式。
    /// </summary>
    public bool OnAltKeyUp(bool isRightAlt, int cursorX, int cursorY)
    {
        if (isRightAlt)
            IsRightAltDown = false;
        else
            IsLeftAltDown = false;

        if (IsAnyAltDown)
            return false;

        if (IgnoreInitialAlt)
            IgnoreInitialAlt = false;

        if (Mode == CaptureSelectionMode.MovingSelection)
        {
            // 键盘消息可能先于最后一帧鼠标移动，先按平移规则结算位移。
            // 跨屏拖出后，松键坐标可能被系统折回屏内。该轴沿用末帧，避免选区跳回。
            UpdatePointer(
                _lastMoveX < 0 || _lastMoveX >= ScreenWidth ? _lastMoveX : cursorX,
                _lastMoveY < 0 || _lastMoveY >= ScreenHeight ? _lastMoveY : cursorY);
            ExitMoveMode(cursorX, cursorY);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 在现有鼠标事件中校验真实物理 Alt 状态，作为键盘事件丢失（如焦点抖动或窗口切换）的安全兜底。
    /// 返回是否引发了模式切换（Selecting ↔ MovingSelection）。
    /// </summary>
    public bool ReconcileAltState(bool leftAltPhysicalDown, bool rightAltPhysicalDown, int cursorX, int cursorY)
    {
        bool wasAnyDown = IsAnyAltDown;
        bool nowAnyDown = leftAltPhysicalDown || rightAltPhysicalDown;

        IsLeftAltDown = leftAltPhysicalDown;
        IsRightAltDown = rightAltPhysicalDown;

        if (IgnoreInitialAlt)
        {
            if (!nowAnyDown)
                IgnoreInitialAlt = false;
            return false;
        }

        if (Mode == CaptureSelectionMode.MovingSelection && !nowAnyDown)
        {
            ExitMoveMode(cursorX, cursorY);
            return true;
        }

        // 仅在物理状态从「未按下」新变为「按下」且当前存在有效选区时补救进入移动模式，
        // 避免「开始框选前就一直按着 Alt」在拉出选区后误切入移动模式。
        if (Mode == CaptureSelectionMode.Selecting && !wasAnyDown && nowAnyDown && SelectionMath.IsUsable(Selection))
        {
            EnterMoveMode(cursorX, cursorY);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 鼠标左键抬起提交选区：
    /// 若在移动模式中松开左键，直接按移动逻辑完成最后一次坐标同步并提交当前选区，
    /// 绝不退回普通自由框选重新计算。
    /// </summary>
    public Int32Rect CompleteSelection(int cursorX, int cursorY)
    {
        if (Mode == CaptureSelectionMode.Idle)
            return Selection;

        UpdatePointer(cursorX, cursorY);
        var finalRect = Selection;
        Mode = CaptureSelectionMode.Idle;
        _cursorOffsetX = 0;
        _cursorOffsetY = 0;
        return finalRect;
    }

    /// <summary>采纳外部选区（例如单击窗口嗅探框或按 Enter 确认）。</summary>
    public void AdoptSelection(Int32Rect rect)
    {
        Selection = SelectionMath.Clamp(rect, ScreenWidth, ScreenHeight);
        Mode = CaptureSelectionMode.Idle;
        _cursorOffsetX = 0;
        _cursorOffsetY = 0;
    }

    /// <summary>丢弃当前选区并退出框选/移动状态（鼠标捕获丢失、空拖复位、Esc/右键取消）。</summary>
    public void Reset()
    {
        Mode = CaptureSelectionMode.Idle;
        Selection = default;
        _cursorOffsetX = 0;
        _cursorOffsetY = 0;
    }

    /// <summary>窗口失焦（例如 Alt+Tab 切走）时清理按键与移动状态，防止回来后卡死在移动模式。</summary>
    public bool OnWindowDeactivated(int cursorX, int cursorY)
    {
        // 切回窗口时仍按着的 Alt 不算新的按键。
        IgnoreInitialAlt = IgnoreInitialAlt || IsAnyAltDown;
        IsLeftAltDown = false;
        IsRightAltDown = false;

        if (Mode == CaptureSelectionMode.MovingSelection)
        {
            ExitMoveMode(cursorX, cursorY);
            return true;
        }

        return false;
    }

    private int _lastMoveX, _lastMoveY;

    private void EnterMoveMode(int cursorX, int cursorY)
    {
        _lastMoveX = cursorX;
        _lastMoveY = cursorY;
        _moveBaseRectX = Selection.X;
        _moveBaseRectY = Selection.Y;
        _moveBaseRectW = Selection.Width;
        _moveBaseRectH = Selection.Height;
        _moveBaseCursorX = cursorX;
        _moveBaseCursorY = cursorY;

        // 保留锚点与活动端点相对选区左上角的精确位置，完整记录四个框选方向。
        _anchorRelX = AnchorX - Selection.X;
        _anchorRelY = AnchorY - Selection.Y;
        _activeRelX = ActiveX - Selection.X;
        _activeRelY = ActiveY - Selection.Y;

        Mode = CaptureSelectionMode.MovingSelection;
    }

    private void ExitMoveMode(int cursorX, int cursorY)
    {
        // 记录活动端点相对当前鼠标的精确整数偏移：
        // 松开 Alt 瞬间及后续静止时选区绝对零跳动；再拖动时从当前活动端点平滑增减宽高。
        _cursorOffsetX = ActiveX - cursorX;
        _cursorOffsetY = ActiveY - cursorY;
        Mode = CaptureSelectionMode.Selecting;
    }
}
