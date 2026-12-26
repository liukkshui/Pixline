using System;

namespace Sillshot.UI.Apple;

/// <summary>
/// Apple 参数化的单值 spring（v1.2.7）。
///
/// WPF 没有原生 spring：固定时长的 Storyboard 在"抓取—反向—再抓取"时会撞墙，
/// 而手势驱动的动效必须能从当前屏幕值随时改向。这里用二阶系统的解析解实现，
/// 参数与 Apple 的 <c>damping</c>（阻尼比）/ <c>response</c>（响应秒）一一对应。
///
/// 解析解而不是数值积分：帧率抖动时步长会变，半隐式欧拉在欠阻尼下会累积误差，
/// 解析解每帧按绝对时间求值，表现稳定且与帧率无关。
/// </summary>
public sealed class AppleSpring
{
    private double _x0;
    private double _v0;
    private double _elapsed;
    private bool _running;

    /// <summary>当前值（屏幕值）。</summary>
    public double Value { get; private set; }

    /// <summary>当前速度（单位/秒）。重定向时可作为初速度交给新目标。</summary>
    public double Velocity { get; private set; }

    /// <summary>目标值。</summary>
    public double Target { get; private set; }

    /// <summary>阻尼比：1.0 = 临界阻尼（不过冲）；0.8 左右 = 有回弹，只给带手速的场景。</summary>
    public double Damping { get; init; } = 1.0;

    /// <summary>响应时间（秒）：值接近目标的速度，越小越跟手。不是"总时长"。</summary>
    public double Response { get; init; } = 0.35;

    /// <summary>是否仍在运动。</summary>
    public bool IsRunning => _running;

    /// <summary>
    /// 重定向：以当前屏幕值为新起点。传入 <paramref name="velocity"/> 可把用户手速接进动画，
    /// 消除"拖拽结束 → 动画开始"之间的速度断层。
    /// </summary>
    public void Retarget(double target, double velocity = double.NaN)
    {
        _x0 = Value;
        _v0 = double.IsNaN(velocity) ? Velocity : velocity;
        Target = target;
        _elapsed = 0;
        _running = Math.Abs(target - Value) > 1e-4 || Math.Abs(_v0) > 1e-3;
        if (!_running)
        {
            Value = target;
            Velocity = 0;
        }
    }

    /// <summary>推进到下一帧。dt 为实际帧间隔（秒）。</summary>
    public void Advance(double dt)
    {
        if (!_running) return;
        _elapsed += Math.Max(0, dt);

        var w = 2 * Math.PI / Math.Max(0.05, Response);
        var z = Math.Clamp(Damping, 0.05, 4.0);
        var t = _elapsed;
        double x0 = _x0 - Target, v0 = _v0, x;

        if (Math.Abs(z - 1.0) < 1e-3)
        {
            // 临界阻尼：最快且不过冲
            var e = Math.Exp(-w * t);
            x = e * (x0 + (v0 + w * x0) * t);
            Velocity = e * (v0 - w * (v0 + w * x0) * t);
        }
        else if (z < 1.0)
        {
            // 欠阻尼：会越过目标再回来（只在有动量的场景用）
            var wd = w * Math.Sqrt(1 - z * z);
            var e = Math.Exp(-z * w * t);
            double a = x0, b = (v0 + z * w * x0) / wd;
            var cos = Math.Cos(wd * t);
            var sin = Math.Sin(wd * t);
            x = e * (a * cos + b * sin);
            Velocity = e * (-z * w * (a * cos + b * sin) + (-a * wd * sin + b * wd * cos));
        }
        else
        {
            // 过阻尼：缓慢收口，无过冲
            var s = Math.Sqrt(z * z - 1);
            var r1 = -w * (z - s);
            var r2 = -w * (z + s);
            var c1 = (v0 - r2 * x0) / (r1 - r2);
            var c2 = x0 - c1;
            x = c1 * Math.Exp(r1 * t) + c2 * Math.Exp(r2 * t);
            Velocity = c1 * r1 * Math.Exp(r1 * t) + c2 * r2 * Math.Exp(r2 * t);
        }

        Value = Target + x;
        if (Math.Abs(x) < 1e-3 && Math.Abs(Velocity) < 1e-2)
        {
            Value = Target;
            Velocity = 0;
            _running = false;
        }
    }

    /// <summary>
    /// Apple 出货的动量投影（指数衰减形态，不是物理教材的 v²/2a）。
    /// 用释放速度估算"如果继续惯性滑行会停在哪"，再据此选吸附目标。
    /// </summary>
    /// <param name="velocity">释放速度（单位/秒）。</param>
    /// <param name="decelerationRate">0.998 常规；0.99 更利落。</param>
    public static double Project(double velocity, double decelerationRate = 0.998) =>
        velocity / 1000.0 * decelerationRate / (1 - decelerationRate);

    /// <summary>
    /// 橡皮筋：越界越难拖。硬停读起来像"卡住"，连续阻力读起来像"到头了但还在响应"。
    /// </summary>
    public static double Rubber(double overshoot, double dimension, double constant = 0.55) =>
        overshoot * dimension * constant / (dimension + constant * Math.Abs(overshoot));
}
