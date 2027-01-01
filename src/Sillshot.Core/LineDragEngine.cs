namespace Sillshot.Core;

/// <summary>晾衣绳统一拖拽状态机状态。</summary>
public enum LineDragState
{
    Idle,
    Pressed,
    Dragging,
    Reordering,
    StackPending,
    StackReady,
    ExternalDragging,
    Settling,
    Cancelled,
}

/// <summary>拖拽目标的稳定逻辑槽位描述（与视觉动画偏移/缩放/摇摆完全解耦）。</summary>
public readonly record struct LineSlotDescriptor(
    Guid? ShotId,
    Guid? GroupId,
    bool Pinned,
    double LeftDip,
    double WidthDip,
    ShotKind? PrimaryKind)
{
    public Guid Key => ShotId ?? GroupId ?? Guid.Empty;
    public bool IsGroup => GroupId is not null;
    public double RightDip => LeftDip + WidthDip;
    public double CenterDip => LeftDip + WidthDip * 0.5;
}

/// <summary>叠放/排序目标评估结果。</summary>
public readonly record struct SlotHitEvaluation(
    LineDragState NextState,
    int TargetInsertIndex,
    Guid? CandidateTargetKey,
    bool IsTargetGroup);

/// <summary>展开图集内部成员拖拽放置意图。</summary>
public enum ExpandedMemberDropKind
{
    None,
    ReorderInsideGroup,
    DetachToLineSlot,
    ExternalCopyExport,
}

/// <summary>统一拖拽会话元数据（基于稳定 ID，绝不依赖易失效的临时数组下标）。</summary>
public sealed class LineDragSession
{
    public Guid? ShotId { get; init; }
    public Guid? GroupId { get; init; }
    public Guid? SourceGroupId { get; init; }
    public int OriginalGroupOrder { get; init; }
    public int OriginalLogicalIndex { get; init; }
    public bool OriginalPinned { get; init; }
    public double PressPointXDip { get; init; }
    public double PressPointYDip { get; init; }
    public double GrabOffsetXDip { get; init; }
    public double GrabOffsetYDip { get; init; }
    public double MonitorDpiScale { get; set; } = 1.0;

    public LineDragState State { get; set; } = LineDragState.Idle;
    public int CurrentInsertIndex { get; set; }
    public Guid? CandidateStackTargetKey { get; set; }
    public bool CandidateStackTargetIsGroup { get; set; }
    public long StackDwellStartTickMs { get; set; }
    public bool HasStartedExternalDrag { get; set; }
    public bool HasCommitted { get; set; }

    public Guid Key => ShotId ?? GroupId ?? Guid.Empty;
    public bool IsActive => State is not LineDragState.Idle and not LineDragState.Cancelled;
    public bool IsDraggingMovement => State is LineDragState.Dragging
        or LineDragState.Reordering
        or LineDragState.StackPending
        or LineDragState.StackReady
        or LineDragState.ExternalDragging;
}

/// <summary>
/// 晾衣绳拖拽方向判定、滞回防抖、三区叠放停留、动态让位偏移、边缘自动滚动与多屏混 DPI 虚影定位的纯逻辑引擎。
/// </summary>
public static class LineDragEngine
{
    // Explicit release in the central band is distinct from passing over it while sorting.
    public static bool IsStackDrop(double x, double y, double width, double height)
        => width > 1 && height > 1 && y >= 0 && y <= height
           && x >= width * LineMotionProfile.StackLeftInsertRatio
           && x <= width * LineMotionProfile.StackRightInsertRatio;

    public static int ExpandedDropOrder(int first, int visible, int total, double y, double pitch)
    {
        int row = (int)Math.Round(y / Math.Max(1, pitch));
        return Math.Clamp(first + Math.Clamp(row, 0, Math.Max(0, visible - 1)), 0, Math.Max(0, total - 1));
    }

    /// <summary>
    /// 依据相对按下点的 DIP 位移与当前状态判定拖拽意图（内置方向比例与滞回区防止临界抖动）。
    /// - 横向明显大于纵向 → Reordering；
    /// - 向下明显大于横向或离开卡片下方边界 → ExternalDragging；
    /// - 未达启动阈值 → 保持 Pressed。
    /// </summary>
    public static LineDragState EvaluateDragIntent(
        double dxDip,
        double dyDip,
        LineDragState currentState,
        bool cursorBelowCardBottom)
    {
        if (currentState == LineDragState.ExternalDragging)
            return LineDragState.ExternalDragging;

        double absX = Math.Abs(dxDip);
        double absY = Math.Abs(dyDip);
        double dist = Math.Sqrt(dxDip * dxDip + dyDip * dyDip);

        if (currentState == LineDragState.Pressed)
        {
            if (dist < LineMotionProfile.DragStartThresholdDip)
                return LineDragState.Pressed;

            if ((dyDip >= LineMotionProfile.DownwardPullThresholdDip && dyDip >= absX * 1.2) ||
                (cursorBelowCardBottom && dyDip >= LineMotionProfile.DragStartThresholdDip * 2.0 && dyDip > absX))
            {
                return LineDragState.ExternalDragging;
            }

            if (absX >= LineMotionProfile.HorizontalDragThresholdDip && absX >= absY * LineMotionProfile.DirectionRatio)
                return LineDragState.Reordering;

            return LineDragState.Dragging;
        }

        // 已处于 Dragging / Reordering / StackPending / StackReady 时应用滞回：
        // 只有明确向下拖拽并超过滞回门槛才切入 ExternalDragging，防止横向整理时手抖误拖出。
        double downSwitchThreshold = LineMotionProfile.DownwardPullThresholdDip +
            (currentState is LineDragState.Reordering or LineDragState.StackPending or LineDragState.StackReady
                ? LineMotionProfile.DirectionHysteresisDip * 2.0
                : 0.0);

        if (dyDip >= downSwitchThreshold &&
            (cursorBelowCardBottom || dyDip >= absX * LineMotionProfile.DirectionRatio))
        {
            return LineDragState.ExternalDragging;
        }

        if (currentState == LineDragState.Dragging)
        {
            if (absX >= LineMotionProfile.HorizontalDragThresholdDip && absX >= absY * 1.1)
                return LineDragState.Reordering;
        }

        return currentState;
    }

    /// <summary>
    /// 基于静止逻辑槽位坐标系评估当前光标对应的插入索引或叠放目标（彻底与视觉动画解耦）：
    /// - 左侧 25%：插在目标前方；
    /// - 中央 50%：若允许叠放且速度适中，停留满 250ms 晋升为 StackReady，否则保持 Reordering/StackPending；
    /// - 右侧 25%：插在目标后方。
    /// </summary>
    public static SlotHitEvaluation EvaluateSlotTarget(
        double cursorXDip,
        IReadOnlyList<LineSlotDescriptor> logicalSlots,
        int draggedLogicalIndex,
        bool draggedPinned,
        bool draggedIsGroup,
        Guid? previousPendingTargetKey,
        double dwellMs,
        double cursorSpeedDipPerSec,
        bool allowStack = true)
    {
        if (logicalSlots.Count == 0)
            return new SlotHitEvaluation(LineDragState.Reordering, 0, null, false);

        // 限定在同钉住分区内排序（不擅自更改钉住状态）
        int partitionStart = 0;
        int partitionEnd = logicalSlots.Count - 1;
        if (draggedPinned)
        {
            int lastPinned = -1;
            for (int i = 0; i < logicalSlots.Count; i++)
                if (logicalSlots[i].Pinned) lastPinned = i;
            if (lastPinned >= 0) partitionEnd = lastPinned;
        }
        else
        {
            int firstUnpinned = logicalSlots.Count;
            for (int i = 0; i < logicalSlots.Count; i++)
            {
                if (!logicalSlots[i].Pinned) { firstUnpinned = i; break; }
            }
            if (firstUnpinned < logicalSlots.Count) partitionStart = firstUnpinned;
        }

        // 1. 先检查是否命中某个非自身逻辑槽位
        for (int i = 0; i < logicalSlots.Count; i++)
        {
            if (i == draggedLogicalIndex) continue;
            var slot = logicalSlots[i];
            if (slot.WidthDip <= 1) continue;

            // 对当前已锁定的候选目标在边界应用滞回，防止反复闪烁
            double hyst = previousPendingTargetKey == slot.Key ? LineMotionProfile.StackZoneHysteresisDip : 0.0;
            double centralLeft = slot.LeftDip + slot.WidthDip * LineMotionProfile.StackLeftInsertRatio - hyst;
            double centralRight = slot.LeftDip + slot.WidthDip * LineMotionProfile.StackRightInsertRatio + hyst;

            if (allowStack && !draggedIsGroup && cursorXDip >= centralLeft && cursorXDip <= centralRight)
            {
                // 只有移动速度平稳且停留达到阈值才进入 StackReady；快速滑过只判定为排序
                if (cursorSpeedDipPerSec <= LineMotionProfile.StackMaxCursorSpeedDipPerSec)
                {
                    var state = previousPendingTargetKey == slot.Key && dwellMs >= LineMotionProfile.StackDwellMs
                        ? LineDragState.StackReady
                        : LineDragState.StackPending;
                    return new SlotHitEvaluation(state, ClampIndex(draggedLogicalIndex, partitionStart, partitionEnd), slot.Key, slot.IsGroup);
                }
            }
        }

        // 2. 计算横向排序插入索引（仅统计同钉住分区内的逻辑槽位中心点）
        int insertIndex = partitionStart;
        for (int i = partitionStart; i <= partitionEnd; i++)
        {
            if (i == draggedLogicalIndex) continue;
            var slot = logicalSlots[i];
            if (cursorXDip > slot.CenterDip)
                insertIndex++;
        }

        insertIndex = ClampIndex(insertIndex, partitionStart, partitionEnd);
        return new SlotHitEvaluation(LineDragState.Reordering, insertIndex, null, false);
    }

    /// <summary>
    /// 计算横向排序动态让位时，每个逻辑槽位需要施加的水平平移量（DIP）。
    /// - 被拖拽项本身返回 0（由拖拽偏移直接控制）；
    /// - 从 fromIndex 向右拖到 insertIndex：(fromIndex, insertIndex] 向左让位 -slotSpacing；
    /// - 从 fromIndex 向左拖到 insertIndex：[insertIndex, fromIndex) 向右让位 +slotSpacing。
    /// </summary>
    public static double[] ComputeReorderDisplacements(
        int slotCount,
        int fromIndex,
        int insertIndex,
        double slotSpacingDip)
    {
        var offsets = new double[Math.Max(0, slotCount)];
        if (slotCount <= 0)
            return offsets;

        insertIndex = Math.Clamp(insertIndex, 0, slotCount - 1);
        if (fromIndex == insertIndex) return offsets;

        if (fromIndex < insertIndex)
        {
            for (int i = Math.Max(0, fromIndex + 1); i <= insertIndex; i++)
                offsets[i] = -slotSpacingDip;
        }
        else
        {
            for (int i = insertIndex; i < Math.Min(fromIndex, slotCount); i++)
                offsets[i] = slotSpacingDip;
        }

        return offsets;
    }

    /// <summary>
    /// 边缘自动滚动速度（DIP/s，左负右正，0 表示不滚动）。
    /// 越靠近边缘速度越快（连续平方根/线性过渡），停留不足 EdgeScrollDelayMs 不触发。
    /// </summary>
    public static double ComputeEdgeScrollVelocity(
        double cursorXDip,
        double viewportWidthDip,
        double edgeDwellMs,
        bool canScrollLeft,
        bool canScrollRight,
        LineDragState state)
    {
        // 仅在横向排序/拖动状态下触发，普通悬停与外部拖放绝不滚动晾衣绳
        if (state is not (LineDragState.Reordering or LineDragState.Dragging or LineDragState.StackPending))
            return 0.0;
        if (viewportWidthDip <= LineMotionProfile.EdgeScrollZoneDip * 2)
            return 0.0;
        if (edgeDwellMs < LineMotionProfile.EdgeScrollDelayMs)
            return 0.0;

        double zone = LineMotionProfile.EdgeScrollZoneDip;
        if (canScrollLeft && cursorXDip <= zone)
        {
            double ratio = Math.Clamp(1.0 - Math.Max(0.0, cursorXDip) / zone, 0.0, 1.0);
            double speed = LineMotionProfile.EdgeScrollMinSpeedDipPerSec +
                           (LineMotionProfile.EdgeScrollMaxSpeedDipPerSec - LineMotionProfile.EdgeScrollMinSpeedDipPerSec) * ratio;
            return -speed;
        }

        double distRight = viewportWidthDip - cursorXDip;
        if (canScrollRight && distRight <= zone)
        {
            double ratio = Math.Clamp(1.0 - Math.Max(0.0, distRight) / zone, 0.0, 1.0);
            double speed = LineMotionProfile.EdgeScrollMinSpeedDipPerSec +
                           (LineMotionProfile.EdgeScrollMaxSpeedDipPerSec - LineMotionProfile.EdgeScrollMinSpeedDipPerSec) * ratio;
            return speed;
        }

        return 0.0;
    }

    /// <summary>
    /// 根据光标物理屏幕坐标、原始抓取点偏移（DIP）与目标显示器真实 DPI 计算虚影窗口的物理左上角坐标。
    /// 严格按当前显示器 DPI 换算，支持负坐标显示器与混合 DPI 跨屏，不跳回主屏、不强制居中吸附。
    /// </summary>
    public static (int X, int Y, int WidthPx, int HeightPx) ComputeGhostPhysicalBounds(
        int cursorScreenPxX,
        int cursorScreenPxY,
        double grabOffsetDipX,
        double grabOffsetDipY,
        double ghostWidthDip,
        double ghostHeightDip,
        double targetMonitorDpiScale)
    {
        double scale = double.IsFinite(targetMonitorDpiScale) && targetMonitorDpiScale > 0
            ? targetMonitorDpiScale
            : 1.0;

        int grabPxX = (int)Math.Round(grabOffsetDipX * scale);
        int grabPxY = (int)Math.Round(grabOffsetDipY * scale);
        int widthPx = Math.Max(1, (int)Math.Round(ghostWidthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Round(ghostHeightDip * scale));

        return (cursorScreenPxX - grabPxX, cursorScreenPxY - grabPxY, widthPx, heightPx);
    }

    /// <summary>
    /// 根据鼠标水平瞬时速度计算虚影倾斜角度（夹在 ±GhostMaxTiltDeg 内，停止时平滑回正）。
    /// </summary>
    public static double ComputeGhostTiltAngle(double velocityXDipPerSec, bool reducedMotion)
    {
        if (reducedMotion || !double.IsFinite(velocityXDipPerSec)) return 0.0;
        double normalized = Math.Clamp(velocityXDipPerSec / 1400.0, -1.0, 1.0);
        return normalized * LineMotionProfile.GhostMaxTiltDeg;
    }

    /// <summary>
    /// 判定展开图集内成员拖拽的放置意图：
    /// - 留在图集水平范围内且在纵向展开列内 → ReorderInsideGroup（并算出新组序）；
    /// - 拖出图集左右边界且仍在晾衣绳垂直带内 → DetachToLineSlot（独立取出到绳子）；
    /// - 拖到图集底部下方 → ExternalCopyExport（导出副本，不改变图集成员关系）。
    /// </summary>
    public static (ExpandedMemberDropKind Kind, int TargetMemberOrder) EvaluateExpandedMemberDrop(
        double cursorXDip,
        double cursorYDip,
        double stackLeftDip,
        double stackWidthDip,
        double stackTopDip,
        double stackBottomDip,
        int memberCount,
        double memberPitchDip)
    {
        if (memberCount <= 0)
            return (ExpandedMemberDropKind.None, 0);

        // 拖出展开图集底部明显距离 → 外部导出副本（绝不改变图集）
        if (cursorYDip > stackBottomDip + LineMotionProfile.DownwardPullThresholdDip)
            return (ExpandedMemberDropKind.ExternalCopyExport, 0);

        // 横向拉出图集卡片左右范围（加 16 DIP 缓冲）→ 独立取出为绳上单卡
        if (cursorXDip < stackLeftDip - 16.0 || cursorXDip > stackLeftDip + stackWidthDip + 16.0)
            return (ExpandedMemberDropKind.DetachToLineSlot, 0);

        // 留在图集内部 → 计算目标组内顺序
        double pitch = Math.Max(1.0, memberPitchDip);
        int idx = (int)Math.Round((cursorYDip - stackTopDip) / pitch);
        idx = Math.Clamp(idx, 0, memberCount - 1);
        return (ExpandedMemberDropKind.ReorderInsideGroup, idx);
    }

    private static int ClampIndex(int value, int min, int max)
    {
        if (max < min) return min;
        return Math.Clamp(value, min, max);
    }
}
