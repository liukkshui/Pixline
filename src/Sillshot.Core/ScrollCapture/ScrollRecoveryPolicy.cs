namespace Sillshot.Core.ScrollCapture;

/// <summary>分级失败恢复动作。</summary>
public enum RecoveryAction
{
    /// <summary>第一级：暂停滚动，等待画面进一步稳定后原地重新采样并匹配。</summary>
    ResampleCurrent,

    /// <summary>第二级：使用分块动态掩码与多区域位移共识交叉重评当前帧。</summary>
    ReevaluateWithBlockConsensus,

    /// <summary>第三级：判断可能滚过头/重叠不足时，有限次小步反向回滚并重新等待稳定。</summary>
    SmallReverseScroll,

    /// <summary>第四级：达到恢复上限，安全暂停并保留全部已成功拼接画布，交由用户手动接续。</summary>
    PauseAndKeepCanvas,
}

/// <summary>恢复策略决策结果。</summary>
public readonly record struct RecoveryDecision(
    RecoveryAction Action,
    int Level,
    int WaitMs,
    int ReverseNotches,
    string UserHint);

/// <summary>
/// 4 级有限重试自动失败恢复控制器。
///
/// 约束：
/// - 严格执行最大尝试次数、单次失败最多 1 次小步反向回滚（禁止盲目连续反向滚动）、以及总时间预算；
/// - 短暂的 1/2 级内部恢复保持静默/轻提示，仅在进入 3/4 级或持续异常时提醒用户；
/// - 严禁降低匹配阈值制造假成功，严禁在失败后继续向前滚。
/// </summary>
public sealed class ScrollRecoveryPolicy
{
    public const int DefaultMaxAttempts = 4;
    public const int DefaultMaxReverseAttempts = 1;
    public const int DefaultTimeBudgetMs = 1800;

    private readonly int _maxAttempts;
    private readonly int _maxReverseAttempts;
    private readonly int _timeBudgetMs;

    private int _attempts;
    private int _reverseAttempts;
    private long _startedAtMs;
    private bool _inRecovery;

    public int Attempts => _attempts;
    public int ReverseAttempts => _reverseAttempts;
    public bool IsRecovering => _inRecovery;

    public ScrollRecoveryPolicy(
        int maxAttempts = DefaultMaxAttempts,
        int maxReverseAttempts = DefaultMaxReverseAttempts,
        int timeBudgetMs = DefaultTimeBudgetMs)
    {
        _maxAttempts = Math.Max(1, maxAttempts);
        _maxReverseAttempts = Math.Clamp(maxReverseAttempts, 0, 2);
        _timeBudgetMs = Math.Max(300, timeBudgetMs);
    }

    /// <summary>恢复成功或切换模式/新一轮截图时重置恢复状态。</summary>
    public void Reset()
    {
        _attempts = 0;
        _reverseAttempts = 0;
        _startedAtMs = 0;
        _inRecovery = false;
    }

    /// <summary>
    /// 决定下一步恢复动作。
    /// </summary>
    /// <param name="nowMs">当前单调时钟（毫秒）。</param>
    /// <param name="targetReliable">当前滚动目标是否有效可见且曾经产生过有效滚动。</param>
    /// <param name="suspectedOvershoot">是否疑似滚动距离过大/重叠不足（如单轮发送 > 1 格或大跨步）。</param>
    public RecoveryDecision NextStep(long nowMs, bool targetReliable, bool suspectedOvershoot)
    {
        if (!_inRecovery)
        {
            _inRecovery = true;
            _startedAtMs = nowMs;
            _attempts = 0;
            _reverseAttempts = 0;
        }

        long elapsed = nowMs - _startedAtMs;
        if (_attempts >= _maxAttempts || elapsed >= _timeBudgetMs)
            return PauseDecision();

        _attempts++;
        return _attempts switch
        {
            // 第一级：原地等待进一步稳定并重新采样（排除动画中间帧/延迟渲染）
            1 => new RecoveryDecision(
                RecoveryAction.ResampleCurrent,
                Level: 1,
                WaitMs: 75,
                ReverseNotches: 0,
                UserHint: "正在调整"),

            // 第二级：以分块动态掩码 + 多区域位移共识交叉重评（排除动态区/导航栏干扰）
            2 => new RecoveryDecision(
                RecoveryAction.ReevaluateWithBlockConsensus,
                Level: 2,
                WaitMs: 55,
                ReverseNotches: 0,
                UserHint: "正在调整"),

            // 第三级：仅在目标可靠、疑似滚过头且未超过反向回滚上限时小步回滚 1 格
            3 when targetReliable && suspectedOvershoot && _reverseAttempts < _maxReverseAttempts =>
                ConsumeReverse(),

            // 第三级条件不满足或已用完回滚额度时，再做一次短暂稳定重采，之后进入第四级安全暂停
            3 => new RecoveryDecision(
                RecoveryAction.ResampleCurrent,
                Level: 3,
                WaitMs: 110,
                ReverseNotches: 0,
                UserHint: "正在调整"),

            _ => PauseDecision(),
        };
    }

    private RecoveryDecision ConsumeReverse()
    {
        _reverseAttempts++;
        return new RecoveryDecision(
            RecoveryAction.SmallReverseScroll,
            Level: 3,
            WaitMs: 90,
            ReverseNotches: 1,
            UserHint: "正在调整");
    }

    private static RecoveryDecision PauseDecision() => new(
        RecoveryAction.PauseAndKeepCanvas,
        Level: 4,
        WaitMs: 0,
        ReverseNotches: 0,
        UserHint: "请稍微回滚");
}
