namespace Sillshot.UI.Apple;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

/// <summary>设置页玻璃开关，沿用原有尺寸、输入方式和事件契约。</summary>
public sealed class GlassToggle : Grid
{
    private const double TrackWidth = 51;
    private const double TrackHeight = 31;
    private const double KnobSize = 27;
    private const double KnobPadding = 2;

    private static readonly Color OnColor = Color.FromRgb(0x08, 0x78, 0xF5);
    private static readonly Color OffColor = Color.FromRgb(0xB3, 0xBF, 0xCE);
    private readonly ScaleTransform _lens = new();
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
        _knob.Background = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.White,0),new(Color.FromArgb(236,247,253,255),.38),
            new(Color.FromArgb(205,223,240,255),.83),new(Colors.White,1)
        },90);
        _knob.BorderBrush = Brushes.White;
        _knob.BorderThickness = new Thickness(1);
        _knob.RenderTransformOrigin = new Point(.5,.5);
        _knob.RenderTransform = new TransformGroup { Children = { _lens, _knobShift } };

        // 圆钮必须带阴影：iOS 的钮是"浮"在轨道上的，没有阴影就贴成一片平色块。
        _knob.Effect = new DropShadowEffect
        {
            Color = Color.FromArgb(0x33, 0, 0, 0),
            BlurRadius = 5,
            ShadowDepth = 1,
            Direction = 270,
            Opacity = 0.23,
        };

        Children.Add(_track);
        Children.Add(new Border
        {
            CornerRadius = _track.CornerRadius, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(52,255,255,255),
                Color.FromArgb(18,0,51,142),90),
            BorderBrush = new LinearGradientBrush(Color.FromArgb(44,7,48,101),
                Color.FromArgb(130,255,255,255),90),
            BorderThickness = new Thickness(1)
        });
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
        ResetKnob(on);
        PaintTrack();
    }

    private void ResetKnob(bool on)
    {
        _knobShift.BeginAnimation(TranslateTransform.XProperty, null);
        _knobShift.X = OffsetFor(on);
        _lens.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _knob.BeginAnimation(OpacityProperty, null);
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
        double from = _knobShift.X;
        double width = _lens.ScaleX;
        double opacity = _knob.Opacity;
        ResetKnob(on);
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation) return;
        var duration = TimeSpan.FromMilliseconds(235);
        _knobShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(from, OffsetFor(on), duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            });
        DoubleAnimationUsingKeyFrames Pulse(double start, double middle)
        {
            var a = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
            a.KeyFrames.Add(new LinearDoubleKeyFrame(start, KeyTime.FromPercent(0)));
            a.KeyFrames.Add(new SplineDoubleKeyFrame(middle, KeyTime.FromPercent(.49), new KeySpline(.35,0,.55,1)));
            a.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromPercent(1), new KeySpline(.35,0,.45,1)));
            return a;
        }
        _lens.BeginAnimation(ScaleTransform.ScaleXProperty, Pulse(width,1.23));
        _knob.BeginAnimation(OpacityProperty, Pulse(opacity,.66));
    }

    private void PaintTrack(bool animate = false)
    {
        var target = _isOn ? OnColor : OffColor;

        // 关态悬停略微提亮：苹果控件都有这个"可点"暗示，不加会显得死板。
        if (_hover && !_isOn) target = Lighten(target, 0.10);

        var brush = new SolidColorBrush(target);
        if (animate && IsLoaded && SystemParameters.ClientAreaAnimation)
        {
            var from = (_track.Background as SolidColorBrush)?.Color ?? target;
            var fade = new ColorAnimation(from, target, Motion.Fast)
            {
                EasingFunction = Motion.SettleEase, FillBehavior = FillBehavior.Stop,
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
