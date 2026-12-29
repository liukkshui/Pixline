using Sillshot.Core.Physics;

namespace Sillshot.Line;

/// <summary>
/// 叠放组的摆动宿主（v1.2.6）。
///
/// 单张相框的摆动在 <see cref="PegView"/> 里：真实单摆 <c>Pendulum(-0.26, 0.6, L=1.3, c=0.30)</c>，
/// 幅角上限 30°。组是一摞纸，物理上更重：摆长更长、阻尼略小、起始角速度更小、幅角上限更低，
/// 但**同一套方程、同一套静止阈值**，所以肉眼看是同一套东西在动，不是两套动画。
///
/// 参数随成员数缩放：
///   L  = 1.7 + 0.08·min(n,6)        —— 纸越厚摆长越长，周期越长（√(L/1.3) 关系）
///   ω0 = 0.42                        —— 单张的 0.6 × 0.7
///   c  = 0.26                        —— 单张 0.30 略降，尾段还能看出摆动
///   θmax = 18° · (1 - 0.06·min(n-2,4)) —— 2 张 18°、6 张 ≈ 13.7°，8 张不会甩出画面
///
/// 静止阈值与 <c>Pendulum</c> 内部一致（|θ|&lt;0.03 rad 且 |ω|&lt;0.05），
/// 否则组会比单张多烧几百帧积分。
/// </summary>
public sealed class SwayHost
{
    private const double StartTheta = -0.26;      // rad，与单张同一起手角
    private const double StartOmega = 0.42;       // rad/s
    private const double Damping = 0.26;

    private readonly Pendulum _pendulum;

    /// <summary>本组允许的最大摆角（度）。</summary>
    public double MaxAngle { get; }

    /// <summary>当前摆角（度）。UI 直接写进 RotateTransform.Angle。</summary>
    public double Angle { get; private set; }

    /// <summary>是否已经停稳（ticker 靠它判断何时可以停）。</summary>
    public bool IsSettled { get; private set; } = true;

    public SwayHost(int memberCount)
    {
        var n = Math.Max(2, memberCount);
        var length = 1.7 + 0.08 * Math.Min(n, 6);
        MaxAngle = 18 * (1 - 0.06 * Math.Min(n - 2, 4));
        _pendulum = new Pendulum(0, 0, length, Damping) { Gravity = 9.81 };
        Angle = 0;
    }

    /// <summary>挂上新图：给一个起始角 + 一小段角速度，像被顺手挂上去。</summary>
    public void Drop()
    {
        _pendulum.SetState(StartTheta, StartOmega);
        Angle = _pendulum.Theta * 180 / Math.PI;
        IsSettled = false;
    }

    /// <summary>补一脚角速度（拖出回弹、展开开场、收拢落位）。</summary>
    public void Nudge(double velocity)
    {
        if (Math.Abs(velocity) < 1e-6) return;
        _pendulum.Kick(velocity);
        IsSettled = false;
    }

    /// <summary>立刻停摆归零（组被冻结/隐藏时调，别再白烧积分）。</summary>
    public void Reset()
    {
        _pendulum.SetState(0, 0);
        Angle = 0;
        IsSettled = true;
    }

    // Dampen without overshoot during the hover delay. Clear momentum so leaving
    // a preview cannot restart the swing, even on a low refresh rate display.
    internal static bool SettleForPreview(Pendulum pendulum, double dt)
    {
        double angle = pendulum.Theta * Math.Exp(-Math.Max(0,dt) / .045);
        if (Math.Abs(angle) < .001) angle = 0;
        pendulum.SetState(angle, 0);
        return angle == 0;
    }

    internal bool StepPreview(double dt)
    {
        IsSettled = SettleForPreview(_pendulum, dt);
        Angle = _pendulum.Theta * 180 / Math.PI;
        return IsSettled;
    }

    /// <summary>
    /// 推进一帧。返回 true 表示已停稳。
    /// <paramref name="allowed"/> 为 false 时（例如组处于展开态）按 0.8 衰减角速度收向 0，
    /// 而不是硬切——硬切会在展开瞬间看到牌面"啪"地回正。
    /// </summary>
    public bool Step(double dt, bool allowed)
    {
        if (IsSettled && Angle == 0) return true;

        if (!allowed)
        {
            var theta = _pendulum.Theta * 0.80;
            var omega = _pendulum.Omega * 0.80;
            if (Math.Abs(theta) < 1e-4) theta = 0;
            if (Math.Abs(omega) < 1e-4) omega = 0;
            _pendulum.SetState(theta, omega);
            Angle = theta * 180 / Math.PI;
            if (theta == 0 && omega == 0)
            {
                Angle = 0;
                IsSettled = true;
                return true;
            }
            IsSettled = false;
            return false;
        }

        var settled = _pendulum.Step(dt);
        Angle = _pendulum.Theta * 180 / Math.PI;
        IsSettled = settled && Angle == 0;
        return IsSettled;
    }
}
