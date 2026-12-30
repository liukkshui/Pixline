namespace Sillshot.UI.Apple;

using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

/// <summary>
/// 设计令牌（v1.2.4）—— Theme.xaml 的代码侧镜像。
///
/// WPF 没有原生 spring，用 CubicEase(0.2,0.8,0.2,1) 贝塞尔近似临界阻尼
/// spring（damping 1.0, response 0.3~0.4s）——急出缓停、无过冲。
/// XAML 的 KeySpline 资源与这里的缓动是同一条曲线的两种写法。
///
/// 进入与退出同路径同缓动族，退出更快（Settle 300ms / Dismiss 200ms）。
/// 反馈在按下瞬间出现（Fast 100ms），不等 click。
/// </summary>
public static class Motion
{
    /// <summary>即时反馈：按下、悬停、选中态切换。</summary>
    public static readonly Duration Fast = new(TimeSpan.FromMilliseconds(100));

    /// <summary>进入/切换：面板、页面、弹层出现。</summary>
    public static readonly Duration Settle = new(TimeSpan.FromMilliseconds(300));

    /// <summary>退出：与进入同路径，略快（空间一致性原则）。</summary>
    public static readonly Duration Dismiss = new(TimeSpan.FromMilliseconds(200));

    /// <summary>列表项逐级入场：每项错开 30ms，最多 8 项参与。</summary>
    public static readonly TimeSpan StaggerStep = TimeSpan.FromMilliseconds(30);
    public const int StaggerMaxItems = 8;
    public static readonly Duration StaggerItem = new(TimeSpan.FromMilliseconds(220));

    /// <summary>临界阻尼近似：急出缓停、无过冲。默认 UI 全部用它。</summary>
    public static CubicEase SettleEase { get; } = new() { EasingMode = EasingMode.EaseOut };

    /// <summary>退出用加速曲线：离开比进入快，且不在原地等。</summary>
    public static CubicEase DismissEase { get; } = new() { EasingMode = EasingMode.EaseIn };

    /// <summary>缓动贝塞尔参数（0.2, 0.8, 0.2, 1），XAML KeySpline 与此对应。</summary>
    public static readonly (double C1, double C2, double C3, double C4) SettleSpline = (0.2, 0.8, 0.2, 1);

    /// <summary>
    /// 建一条淡入 + 上浮 8px 的进入动画。y 不从 0 起跳（从 8 滑到 0），
    /// 与「从哪里来」的空间隐喻一致。
    /// </summary>
    public static void FadeSlideIn(UIElement el, Duration? duration = null, double slideFrom = 8,
        TimeSpan? beginAt = null)
    {
        var tf = new TranslateTransform(0, slideFrom);
        el.RenderTransform = tf;
        el.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, duration ?? Settle) { EasingFunction = SettleEase };
        if (beginAt is { } t) fade.BeginTime = t;
        var rise = new DoubleAnimation(slideFrom, 0, duration ?? Settle) { EasingFunction = SettleEase };
        if (beginAt is { } t2) rise.BeginTime = t2;

        el.BeginAnimation(UIElement.OpacityProperty, fade);
        tf.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    /// <summary>淡入（无位移）。适合覆盖层、遮罩这类"材质出现"。</summary>
    public static void FadeIn(UIElement el, Duration? duration = null)
    {
        el.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, duration ?? Settle) { EasingFunction = SettleEase };
        el.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    // ---------------- 减少动画（v1.2.6 P2-3） ----------------

    /// <summary>
    /// 系统"减少动画"是否开着（设置 → 辅助功能 → 视觉效果 → 动画效果）。
    ///
    /// 读 <see cref="SystemParameters.ClientAreaAnimation"/> 而不是自己去注册
    /// 系统设置变更通知：这个属性是 WPF 维护的，会在设置变化时刷新，
    /// 每次做动画时现读一次就够，不用缓存，也不会出现"读过一次就过期"。
    /// </summary>
    /// <summary>用户设置中的「动态效果」开关（设置页控制，与系统减少动画共同生效）。</summary>
    public static bool DynamicEffectsEnabled { get; set; } = true;

    public static bool Reduced => !SystemParameters.ClientAreaAnimation || !DynamicEffectsEnabled;

    /// <summary>
    /// 按系统偏好给时长打折扣：减少动画时把 120ms 以上的过渡压到 60ms，
    /// 100ms 级的即时反馈（按下、悬停）保持不变——它们是"确认操作收到了"的反馈，
    /// 砍掉反而让人以为点了没反应。60ms 仍是一段可见的过渡，不是硬切。
    /// </summary>
    public static Duration Dur(int milliseconds)
    {
        if (!Reduced) return new Duration(TimeSpan.FromMilliseconds(milliseconds));
        return new Duration(TimeSpan.FromMilliseconds(Math.Min(milliseconds, 60)));
    }

    /// <inheritdoc cref="Dur(int)"/>
    public static Duration Dur(Duration duration) => Dur((int)duration.TimeSpan.TotalMilliseconds);
}
