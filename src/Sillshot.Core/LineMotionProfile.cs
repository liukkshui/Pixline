namespace Sillshot.Core;

/// <summary>
/// 晾衣绳拖拽、排序、叠放、虚影与物理回弹的统一动效与交互参数配置。
/// 集中管理所有时间、缩放、透明度、阈值与速度曲线常数，避免散落魔法数字。
/// </summary>
public static class LineMotionProfile
{
    // ---- 缩放参数 ----
    public const double PressScale = 0.98;
    public const double LiftScale = 1.04;
    public const double StackTargetScale = 1.03;
    public const double GhostScale = 1.02;

    // ---- 动画时长（毫秒）----
    public const int PressMs = 80;
    public const int LiftMs = 120;
    public const int ShiftNeighborMs = 200;
    public const int StackDwellMs = 250;
    public const int SnapMs = 150;
    public const int DropBounceMs = 240;
    public const int CancelReturnMs = 180;
    public const int GhostFadeInMs = 120;
    public const int GhostFadeOutMs = 120;

    // ---- 透明度与倾斜/摆动角度 ----
    public const double GhostOpacity = 0.80;
    public const double SourceExternalDragOpacity = 0.85;
    public const double PlaceholderOpacity = 0.32;
    public const double GhostMaxTiltDeg = 4.0;
    public const double SettleMaxSwayDeg = 3.0;
    public const double NeighborShiftSwayDeg = 1.5;

    // ---- 拖拽启动与方向判定阈值（DIP，禁止使用未换算的物理像素）----
    public const double DragStartThresholdDip = 7.0;
    public const double HorizontalDragThresholdDip = 10.0;
    public const double DownwardPullThresholdDip = 24.0;
    public const double DirectionRatio = 1.3;
    public const double DirectionHysteresisDip = 6.0;

    // ---- 叠放分区与防误叠放 ----
    public const double StackLeftInsertRatio = 0.25;
    public const double StackRightInsertRatio = 0.75;
    public const double StackZoneHysteresisDip = 6.0;
    public const double StackMaxCursorSpeedDipPerSec = 260.0;

    // ---- 边缘自动滚动 ----
    public const double EdgeScrollZoneDip = 60.0;
    public const int EdgeScrollDelayMs = 150;
    public const double EdgeScrollMaxSpeedDipPerSec = 750.0;
    public const double EdgeScrollMinSpeedDipPerSec = 140.0;

    /// <summary>减少动画模式下将装饰时长折算为 0（立即落位）或极短淡入淡出。</summary>
    public static int EffectiveDurationMs(int normalMs, bool reducedMotion) =>
        reducedMotion ? 0 : Math.Max(0, normalMs);
}
