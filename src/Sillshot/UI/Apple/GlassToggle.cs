namespace Sillshot.UI.Apple;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

/// <summary>
/// 苹果风格开关（v1.1）—— 对标 iOS UISwitch，替换设置面板里的所有 CheckBox。
///
/// ── 尺寸 ──
/// 51×31 是 iOS 开关的标准比例（1.645:1）。轨道是胶囊（圆角 = 高/2），
/// 圆钮直径 27，四周留 2px —— 这组数字直接照抄 iOS 17，不自己调。
/// 设置面板里一排开关如果尺寸不一，视觉上会立刻散架，所以做成常量锁死。
///
/// ── 颜色 ──
/// 开态用系统绿 #34C759，关态用 #E9E9EA —— 这两个是 iOS 的取值。
/// 不用 CheckBox 的勾选图形是因为它做不出"轨道染色 + 圆钮滑动"这套语义。
///
/// ── 动画 ──
/// v1.2.4：圆钮位移 110ms、轨道变色 100ms —— 与全局动效令牌（Motion.Fast）对齐。
/// 苹果开关的"滑过去再轻轻刹住"用 EaseOut 表达；原 220ms 是 iOS 系统值，
/// 桌面鼠标点按节奏更快，100ms 级反馈让开关"跟上手"。
///
/// ── 交互 ──
/// 点轨道任意位置都能切换（不是只有圆钮能点）；回车/空格键盘可操作；
/// 悬停时关态轨道略微提亮，提示"这里可以点"。
/// </summary>
public sealed class GlassToggle : Grid
{
    private const double TrackWidth = 51;
    private const double TrackHeight = 31;
    private const double KnobSize = 27;
    private const double KnobPadding = 2;

    /// <summary>iOS 系统绿，开态轨道。</summary>
    private static readonly Color OnColor = Color.FromRgb(0x34, 0xC7, 0x59);

    /// <summary>iOS 关态轨道（浅灰）。</summary>
    private static readonly Color OffColor = Color.FromRgb(0xE9, 0xE9, 0xEA);

    private readonly Border _track = new();
    private readonly Border _knob = new();
    private readonly TranslateTransform _knobShift = new();

    private bool _isOn;
    private bool _hover;

    public GlassToggle()
    {
        Width = TrackWidth;
        Height = TrackHeight;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;
        Focusable = true;
        SnapsToDevicePixels = true;

        _track.CornerRadius = new CornerRadius(TrackHeight / 2);
        _track.Width = TrackWidth;
        _track.Height = TrackHeight;
        _track.Background = new SolidColorBrush(OffColor);
        _track.ClipToBounds = true;

        _knob.Width = KnobSize;
        _knob.Height = KnobSize;
        _knob.CornerRadius = new CornerRadius(KnobSize / 2);
        _knob.HorizontalAlignment = HorizontalAlignment.Left;
        _knob.VerticalAlignment = VerticalAlignment.Center;
        _knob.Margin = new Thickness(KnobPadding, 0, 0, 0);
        _knob.Background = Brushes.White;
        _knob.RenderTransform = _knobShift;

        // 圆钮必须带阴影：iOS 的钮是"浮"在轨道上的，没有阴影就贴成一片平色块。
        _knob.Effect = new DropShadowEffect
        {
            Color = Color.FromArgb(0x33, 0, 0, 0),
            BlurRadius = 5,
            ShadowDepth = 1,
            Direction = 270,
            Opacity = 0.6,
        };

        Children.Add(_track);
        Children.Add(_knob);

        MouseLeftButtonDown += OnMouseDown;
        MouseEnter += (_, _) => { _hover = true; PaintTrack(); };
        MouseLeave += (_, _) => { _hover = false; PaintTrack(); };
        KeyDown += OnKeyDown;
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1.0 : 0.45;
    }

    /// <summary>开关状态。程序化赋值不触发动画抖动（同值直接返回）。</summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            AnimateKnob(value);
            PaintTrack(animate: true);
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>状态变化（用户点击或程序赋值都会触发）。</summary>
    public event EventHandler? CheckedChanged;

    /// <summary>当前圆钮的水平偏移，单位像素。供单测/诊断断言"开关真的滑过去了"。</summary>
    public double KnobOffset => _knobShift.X;

    /// <summary>圆钮最终应停的位置：开态贴右。</summary>
    public static double OffsetFor(bool on) =>
        on ? TrackWidth - KnobSize - KnobPadding * 2 : 0;

    /// <summary>
    /// 程序化设置初值，**不播动画**。
    /// 设置面板构造时要把控件拨到配置值，如果这时播动画，用户会看到一排开关一起滑，
    /// 像加载动画一样——所以初值必须瞬时到位。
    /// </summary>
    public void SetInitial(bool on)
    {
        _isOn = on;
        _knobShift.BeginAnimation(TranslateTransform.XProperty, null);
        _knobShift.X = OffsetFor(on);
        PaintTrack();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsEnabled) return;
        Focus();
        IsOn = !IsOn;
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsEnabled) return;
        if (e.Key is Key.Enter or Key.Space)
        {
            IsOn = !IsOn;
            e.Handled = true;
        }
    }

    private void AnimateKnob(bool on)
    {
        // v1.2.4：与全局动效令牌对齐（Fast 100ms，EaseOut 近似临界阻尼 spring）
        var slide = new DoubleAnimation(OffsetFor(on), Motion.Fast)
        {
            EasingFunction = Motion.SettleEase,
        };
        _knobShift.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void PaintTrack(bool animate = false)
    {
        var target = _isOn ? OnColor : OffColor;

        // 关态悬停略微提亮：苹果控件都有这个"可点"暗示，不加会显得死板。
        if (_hover && !_isOn) target = Lighten(target, 0.10);

        var brush = new SolidColorBrush(target);
        if (animate)
        {
            var from = (_track.Background as SolidColorBrush)?.Color ?? target;
            var fade = new ColorAnimation(from, target, Motion.Fast)
            {
                EasingFunction = Motion.SettleEase,
            };
            brush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
        }

        _track.Background = brush;
    }

    private static Color Lighten(Color c, double amount)
    {
        static byte Mix(byte v, double a) => (byte)Math.Clamp(v + (255 - v) * a, 0, 255);
        return Color.FromRgb(Mix(c.R, amount), Mix(c.G, amount), Mix(c.B, amount));
    }
}
