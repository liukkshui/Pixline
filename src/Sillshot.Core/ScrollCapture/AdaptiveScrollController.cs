namespace Sillshot.Core.ScrollCapture;

/// <summary>自适应自动滚动的运行阶段。</summary>
public enum ScrollSpeedPhase
{
    /// <summary>初始阶段：保守步长，校准滚动方向、每滚轮实际位移与拼接质量。</summary>
    Initial,
    /// <summary>稳定阶段：连续 3 次高置信度成功后平滑提速并缩短等待时间。</summary>
    Stable,
    /// <summary>风险阶段：出现低置信度/重叠不足/位移超预期/高动态占比时主动减速并加长稳定等待。</summary>
    Risk,
    /// <summary>恢复阶段：失败恢复成功后保守起步并缓慢提速，不直接回到最高速度。</summary>
    Recovery,
    /// <summary>停止阶段：已确认到达页面顶部/底部、上限或滚动目标无响应。</summary>
    Stopped,
}

/// <summary>单轮滚动或手动采样的明确语义结果。</summary>
public enum ScrollStepOutcome
{
    AppendedNewContent,
    RevisitedExisting,
    DuplicateFrame,
    StillScrolling,
    LocalDynamicOnly,
    MatchFailed,
    ReachedTop,
    ReachedBottom,
    TargetUnresponsive,
}

/// <summary>下一轮自动滚动的动态调度指令。</summary>
public readonly record struct ScrollStepCommand(
    int Notches,
    int TargetDistancePx,
    int MotionStartWaitMs,
    int SettleFloorMs,
    int SettleTimeoutMs,
    int InterStepDelayMs,
    ScrollSpeedPhase Phase);

/// <summary>单轮自动滚动完成后的反馈输入。</summary>
public readonly record struct ScrollStepFeedback(
    bool ScrollPosted,
    int SentNotches,
    int Direction,
    int ActualDy,
    int OverlapRows,
    bool GrewCanvas,
    bool IsStill,
    bool IsLocalDynamicOnly,
    bool MatchFailed,
    bool WasRecovered,
    double Confidence,
    double ReliableStaticRatio,
    int MotionStartMs,
    int SettleElapsedMs,
    ScrollPosition? StartPosition = null,
    ScrollPosition? EndPosition = null);

/// <summary>
/// 自适应滚动控制器：
/// - 根据真实拼接位移持续校准每滚轮单位的实际像素位移（px/notch），绝不把发送次数当像素；
/// - 基于连续拼接质量、置信度与可靠静态区域占比在五阶段间平滑调速；
/// - 综合指令发送状态、历史有效位移、UIA 边界进度、响应延迟与连续静止次数，
///   准确区分「已到顶部」「已到底部」与「滚动目标未响应」。
/// </summary>
public sealed class AdaptiveScrollController
{
    public const double InitialStepRatio = 0.25;
    public const double NormalMinStepRatio = 0.35;
    public const double NormalMaxStepRatio = 0.50;
    public const double MaxStepRatio = 0.60;
    public const double MinStepRatio = 0.08;
    public const int StablePromotionStreak = 3;
    public const int MaxNotchesPerStep = 6;

    private readonly int _viewportHeight;
    private readonly int _maxAutoScreens;

    private int _effectiveHeight;
    private double _targetRatio = InitialStepRatio;
    private double _estimatedPxPerNotch;
    private bool _hasCalibratedPxPerNotch;
    private double _emaResponseMs = 70.0;
    private double _emaSettleMs = 110.0;

    private int _consecutiveHighConfidence;
    private int _consecutiveStillRounds;
    private int _totalMovedPx;
    private int _successfulRounds;
    private int _lastDirection = 1;
    private bool _waitingLazyLoad;

    public ScrollSpeedPhase Phase { get; private set; } = ScrollSpeedPhase.Initial;
    public ScrollStepOutcome LastOutcome { get; private set; } = ScrollStepOutcome.DuplicateFrame;
    public double TargetStepRatio => _targetRatio;
    public double EstimatedPixelsPerNotch => _estimatedPxPerNotch;
    public int TotalMovedPixels => _totalMovedPx;
    public int ConsecutiveStillRounds => _consecutiveStillRounds;
    public int EffectiveContentHeight => _effectiveHeight;

    public AdaptiveScrollController(int viewportHeight, int maxAutoScreens = 8)
    {
        if (viewportHeight < 16)
            throw new ArgumentOutOfRangeException(nameof(viewportHeight));

        _viewportHeight = viewportHeight;
        _effectiveHeight = viewportHeight;
        _maxAutoScreens = Math.Max(1, maxAutoScreens);
        // 保守初始估计：按单格 ~96px（典型 Windows 3 行滚轮），首次真实位移后立即校准。
        _estimatedPxPerNotch = Math.Clamp(viewportHeight * 0.14, 36.0, 140.0);
    }

    public void Reset(int direction = 1)
    {
        _effectiveHeight = _viewportHeight;
        _targetRatio = InitialStepRatio;
        _estimatedPxPerNotch = Math.Clamp(_viewportHeight * 0.14, 36.0, 140.0);
        _hasCalibratedPxPerNotch = false;
        _emaResponseMs = 70.0;
        _emaSettleMs = 110.0;
        _consecutiveHighConfidence = 0;
        _consecutiveStillRounds = 0;
        _totalMovedPx = 0;
        _successfulRounds = 0;
        _lastDirection = direction < 0 ? -1 : 1;
        _waitingLazyLoad = false;
        Phase = ScrollSpeedPhase.Initial;
        LastOutcome = ScrollStepOutcome.DuplicateFrame;
    }

    /// <summary>规划下一轮自动滚动的步长、等待时间与超时上限。</summary>
    public ScrollStepCommand PlanNextStep()
    {
        int targetPx = Math.Clamp(
            (int)Math.Round(_effectiveHeight * _targetRatio),
            Math.Max(24, (int)Math.Round(_effectiveHeight * MinStepRatio)),
            Math.Max(32, (int)Math.Round(_effectiveHeight * MaxStepRatio)));

        int notches;
        if (!_hasCalibratedPxPerNotch || Phase == ScrollSpeedPhase.Initial)
        {
            // 首次/初始阶段保守使用 1 格滚轮探测真实像素位移。
            notches = 1;
        }
        else
        {
            double raw = targetPx / Math.Max(12.0, _estimatedPxPerNotch);
            notches = (int)Math.Round(raw);
            notches = Math.Clamp(notches, 1, MaxNotchesPerStep);

            // 风险或恢复阶段限制单步最大格数，防止过冲丢重叠。
            if (Phase == ScrollSpeedPhase.Risk)
                notches = Math.Min(notches, 2);
            else if (Phase == ScrollSpeedPhase.Recovery)
                notches = Math.Min(notches, Math.Max(1, _consecutiveHighConfidence + 1));
        }

        // 根据目标应用实测响应速度与当前风险阶段动态设定等待参数：
        // 快速页面少等待；平滑滚动/风险阶段给足稳定窗口；延迟加载等待时适当延展超时。
        int motionStartWait = (int)Math.Clamp(_emaResponseMs * 2.2 + 75, 130, 340);
        int settleFloor = Phase switch
        {
            ScrollSpeedPhase.Stable => (int)Math.Clamp(_emaSettleMs * 0.45, 36, 95),
            ScrollSpeedPhase.Risk => (int)Math.Clamp(_emaSettleMs * 0.85 + 30, 80, 190),
            ScrollSpeedPhase.Recovery => (int)Math.Clamp(_emaSettleMs * 0.70 + 20, 65, 150),
            _ => (int)Math.Clamp(_emaSettleMs * 0.60, 50, 130),
        };
        int settleTimeout = Phase switch
        {
            ScrollSpeedPhase.Stable => (int)Math.Clamp(_emaSettleMs * 3.2 + 320, 520, 950),
            ScrollSpeedPhase.Risk => (int)Math.Clamp(_emaSettleMs * 3.8 + 480, 750, 1250),
            _ => (int)Math.Clamp(_emaSettleMs * 3.5 + 400, 650, 1100),
        };
        if (_waitingLazyLoad)
        {
            // 静止时先等异步加载；仅延长超时上限并不能阻止提前判稳。
            motionStartWait = Math.Min(500, motionStartWait + 150);
            settleTimeout = Math.Min(1350, settleTimeout + 250);
            notches = 1;
        }

        int interStepDelay = Phase switch
        {
            ScrollSpeedPhase.Stable => 10,
            ScrollSpeedPhase.Risk => 45,
            ScrollSpeedPhase.Recovery => 30,
            _ => 20,
        };

        return new ScrollStepCommand(
            Notches: notches,
            TargetDistancePx: targetPx,
            MotionStartWaitMs: motionStartWait,
            SettleFloorMs: settleFloor,
            SettleTimeoutMs: settleTimeout,
            InterStepDelayMs: interStepDelay,
            Phase: Phase);
    }

    /// <summary>消费单轮反馈并更新阶段、步长校准及到顶/到底判定。</summary>
    public ScrollStepOutcome RecordStep(in ScrollStepFeedback fb)
    {
        if (fb.Direction != 0)
            _lastDirection = fb.Direction < 0 ? -1 : 1;

        if (!fb.ScrollPosted)
        {
            Phase = ScrollSpeedPhase.Stopped;
            LastOutcome = ScrollStepOutcome.TargetUnresponsive;
            return LastOutcome;
        }

        // 1. 匹配失败：进入风险阶段并主动降速（绝不继续加速）
        if (fb.MatchFailed)
        {
            _consecutiveHighConfidence = 0;
            Phase = ScrollSpeedPhase.Risk;
            _targetRatio = Math.Clamp(_targetRatio * 0.65, MinStepRatio, NormalMinStepRatio);
            LastOutcome = ScrollStepOutcome.MatchFailed;
            return LastOutcome;
        }

        int absDy = Math.Abs(fb.ActualDy);

        // 2. 无位移（重复帧或仅局部动态刷新）
        if (fb.IsStill || absDy == 0)
        {
            _consecutiveStillRounds++;

            // 借助 UIA 滚动百分比辅助区分「真实到达顶/底」与「目标无响应」
            bool nativeAtBoundary = IsAtNativeBoundary(fb.EndPosition ?? fb.StartPosition, _lastDirection);

            // 若从未成功滚动过任何像素：说明滚动目标未生效（而非到达页面边缘）
            if (_successfulRounds == 0 && !nativeAtBoundary)
            {
                if (_consecutiveStillRounds >= 2)
                {
                    Phase = ScrollSpeedPhase.Stopped;
                    LastOutcome = ScrollStepOutcome.TargetUnresponsive;
                    return LastOutcome;
                }
                LastOutcome = fb.IsLocalDynamicOnly ? ScrollStepOutcome.LocalDynamicOnly : ScrollStepOutcome.DuplicateFrame;
                return LastOutcome;
            }

            // 曾经成功滚动过（或 UIA 明确已达 0%/100%）：
            // 给延迟加载/异步渲染页面留 1 轮额外确认（避免仅因连续两帧相同误判到底），最多等 2~3 轮。
            int requiredStill = nativeAtBoundary ? 2 : 3;
            _waitingLazyLoad = _consecutiveStillRounds < requiredStill;
            if (_consecutiveStillRounds >= requiredStill)
            {
                Phase = ScrollSpeedPhase.Stopped;
                LastOutcome = !nativeAtBoundary && fb.EndPosition is { Percent: >= 0 and <= 100 }
                    ? ScrollStepOutcome.TargetUnresponsive
                    : (_lastDirection < 0 ? ScrollStepOutcome.ReachedTop : ScrollStepOutcome.ReachedBottom);
                return LastOutcome;
            }

            LastOutcome = fb.IsLocalDynamicOnly ? ScrollStepOutcome.LocalDynamicOnly : ScrollStepOutcome.DuplicateFrame;
            return LastOutcome;
        }

        // 3. 产生了有效位移：校准实际 px/notch、有效内容高度与响应速度
        _consecutiveStillRounds = 0;
        _waitingLazyLoad = false;
        _successfulRounds++;
        _totalMovedPx += absDy;

        if (fb.SentNotches > 0)
        {
            double observedPxPerNotch = (double)absDy / fb.SentNotches;
            if (!_hasCalibratedPxPerNotch)
            {
                _estimatedPxPerNotch = Math.Clamp(observedPxPerNotch, 12.0, _viewportHeight * 0.9);
                _hasCalibratedPxPerNotch = true;
            }
            else
            {
                // 平滑 EMA 更新，防止单次抖动造成步长忽快忽慢
                _estimatedPxPerNotch = Math.Clamp(_estimatedPxPerNotch * 0.65 + observedPxPerNotch * 0.35, 12.0, _viewportHeight * 0.9);
            }
        }

        // 更新有效内容高度估计（排除固定顶/底导航栏占用的重叠损失）
        if (fb.OverlapRows > 0)
        {
            int observedEffective = Math.Clamp(fb.OverlapRows + absDy, _viewportHeight / 3, _viewportHeight);
            _effectiveHeight = (int)Math.Round(_effectiveHeight * 0.6 + observedEffective * 0.4);
        }

        if (fb.MotionStartMs > 0)
            _emaResponseMs = _emaResponseMs * 0.7 + Math.Clamp(fb.MotionStartMs, 16, 400) * 0.3;
        if (fb.SettleElapsedMs > 0)
            _emaSettleMs = _emaSettleMs * 0.7 + Math.Clamp(fb.SettleElapsedMs, 30, 700) * 0.3;

        // 4. 评估本轮质量并平滑更新阶段与目标步长比例
        double overlapRatio = (double)fb.OverlapRows / Math.Max(1, _effectiveHeight);
        double actualRatio = (double)absDy / Math.Max(1, _effectiveHeight);
        bool overshoot = actualRatio > _targetRatio * 1.45 || actualRatio > MaxStepRatio;
        bool lowConfidence = fb.Confidence < 0.72 || overlapRatio < 0.25;
        bool heavyDynamic = fb.ReliableStaticRatio < 0.55;

        if (fb.WasRecovered)
        {
            // 恢复成功后进入保守恢复阶段，严禁立即回到最高速
            Phase = ScrollSpeedPhase.Recovery;
            _consecutiveHighConfidence = 0;
            _targetRatio = Math.Clamp(Math.Min(_targetRatio * 0.72, InitialStepRatio), MinStepRatio, NormalMinStepRatio);
        }
        else if (lowConfidence || overshoot || heavyDynamic)
        {
            // 风险阶段：主动降低滚动距离、增大重叠比例
            Phase = ScrollSpeedPhase.Risk;
            _consecutiveHighConfidence = 0;
            double factor = heavyDynamic ? 0.75 : overshoot ? 0.72 : 0.80;
            double cap = heavyDynamic ? 0.32 : NormalMaxStepRatio;
            _targetRatio = Math.Clamp(_targetRatio * factor, MinStepRatio, cap);
        }
        else
        {
            _consecutiveHighConfidence++;
            switch (Phase)
            {
                case ScrollSpeedPhase.Initial:
                    if (_consecutiveHighConfidence >= StablePromotionStreak)
                    {
                        Phase = ScrollSpeedPhase.Stable;
                        _targetRatio = Math.Clamp(NormalMinStepRatio, MinStepRatio, MaxStepRatio);
                    }
                    else
                    {
                        // 初始阶段温和过渡
                        _targetRatio = Math.Clamp(_targetRatio + 0.04, InitialStepRatio, NormalMinStepRatio);
                    }
                    break;

                case ScrollSpeedPhase.Stable:
                    // 平滑提速，不超过 60% 有效内容高度
                    _targetRatio = Math.Clamp(_targetRatio + 0.04, NormalMinStepRatio, MaxStepRatio);
                    break;

                case ScrollSpeedPhase.Risk:
                    if (_consecutiveHighConfidence >= 2)
                    {
                        Phase = ScrollSpeedPhase.Recovery;
                        _targetRatio = Math.Clamp(_targetRatio + 0.03, MinStepRatio, NormalMinStepRatio);
                    }
                    break;

                case ScrollSpeedPhase.Recovery:
                    // 恢复阶段缓慢提速：至少连续 3 次高置信度才重回 Stable
                    if (_consecutiveHighConfidence >= StablePromotionStreak)
                    {
                        Phase = ScrollSpeedPhase.Stable;
                        _targetRatio = Math.Clamp(_targetRatio + 0.04, NormalMinStepRatio, NormalMaxStepRatio);
                    }
                    else
                    {
                        _targetRatio = Math.Clamp(_targetRatio + 0.025, MinStepRatio, NormalMinStepRatio);
                    }
                    break;
            }
        }

        // 检查单轮最大屏幕数上限（防止无限瀑布流永不停止）
        if (_totalMovedPx >= _viewportHeight * _maxAutoScreens)
            Phase = ScrollSpeedPhase.Stopped;

        LastOutcome = fb.GrewCanvas ? ScrollStepOutcome.AppendedNewContent : ScrollStepOutcome.RevisitedExisting;
        return LastOutcome;
    }

    /// <summary>外部判定已达单轮最大屏幕数。</summary>
    public bool ReachedAutoLimit => _totalMovedPx >= _viewportHeight * _maxAutoScreens;

    public static bool IsAtNativeBoundary(ScrollPosition? pos, int direction)
    {
        if (pos is not { Percent: >= 0 and <= 100 } p) return false;
        if (direction < 0) return p.Percent <= 0.15;
        if (direction > 0) return p.Percent >= 99.85;
        return false;
    }
}
