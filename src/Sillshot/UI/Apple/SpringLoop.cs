using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace Sillshot.UI.Apple;

/// <summary>
/// spring 的统一时钟（v1.2.7）。
///
/// WPF 的 <see cref="CompositionTarget.Rendering"/> 对应 macOS 的 CADisplayLink：
/// 跟着合成器刷新走，不用 DispatcherTimer（那个在 UI 忙的时候会漂）。
/// 所有 spring 共用一条时钟，避免每个动效各起一个计时器。
/// </summary>
public static class SpringLoop
{
    private static readonly List<(AppleSpring S, Action<double> OnValue)> Items = new();
    private static TimeSpan _last;
    private static bool _hooked;

    /// <summary>把 spring 挂上时钟；每帧推进后用当前值回调。</summary>
    public static void Drive(AppleSpring spring, Action<double> onValue)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (!ReferenceEquals(Items[i].S, spring)) continue;
            Items[i] = (spring, onValue);
            return;
        }

        Items.Add((spring, onValue));
        onValue(spring.Value);

        if (_hooked) return;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
        _hooked = true;
    }

    /// <summary>摘掉某个 spring（窗口关闭、控件卸载时调用，避免时钟持有已死的目标）。</summary>
    public static void Stop(AppleSpring spring)
    {
        Items.RemoveAll(i => ReferenceEquals(i.S, spring));
        if (Items.Count > 0 || !_hooked) return;
        CompositionTarget.Rendering -= OnFrame;
        _hooked = false;
    }

    /// <summary>摘掉所有 spring（程序退出前清理）。</summary>
    public static void StopAll()
    {
        Items.Clear();
        if (!_hooked) return;
        CompositionTarget.Rendering -= OnFrame;
        _hooked = false;
    }

    private static void OnFrame(object? sender, EventArgs e)
    {
        var now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        var dt = _last == TimeSpan.Zero ? 1.0 / 60.0 : (now - _last).TotalSeconds;
        _last = now;

        // 掉帧或断点调试后 dt 可能非常大：夹住上限，避免一帧跳过整个动画
        dt = Math.Clamp(dt, 1.0 / 240.0, 1.0 / 20.0);

        for (var i = Items.Count - 1; i >= 0; i--)
        {
            var (spring, callback) = Items[i];
            spring.Advance(dt);
            callback(spring.Value);
            if (!spring.IsRunning) Items.RemoveAt(i);
        }

        if (Items.Count == 0 && _hooked)
        {
            CompositionTarget.Rendering -= OnFrame;
            _hooked = false;
        }
    }
}

/// <summary>
/// spring 参数工厂：统一处理「减少动画」的系统偏好。
///
/// 减少动画时不是不做，而是换成更短、无过冲的等价过渡——
/// 反馈仍然存在，只是不再有前庭刺激（位移和回弹）。
/// </summary>
public static class Springs
{
    /// <summary>默认 UI：临界阻尼、无过冲（move / reposition 出厂值）。</summary>
    public static AppleSpring CriticallyDamped(double response = 0.35) => Make(1.0, response);

    /// <summary>带手速的场景（拖拽释放、弹窗弹出）：允许轻微回弹。</summary>
    public static AppleSpring Momentum(double damping = 0.8, double response = 0.3) => Make(damping, response);

    /// <summary>
    /// 建一个 spring，并按系统偏好降级：减少动画时阻尼拉到临界、响应缩短 45%，
    /// 得到一段短促、无回弹、无位移感的过渡。
    /// </summary>
    public static AppleSpring Make(double damping, double response) =>
        Motion.Reduced
            ? new AppleSpring { Damping = 1.0, Response = Math.Max(0.12, response * 0.55) }
            : new AppleSpring { Damping = damping, Response = response };

    /// <summary>减少动画时位移减半（配合 <see cref="Make"/> 使用）。</summary>
    public static double Travel(double distance) => Motion.Reduced ? distance * 0.5 : distance;
}
