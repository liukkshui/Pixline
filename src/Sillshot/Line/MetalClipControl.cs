using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Sillshot.UI.Apple;

namespace Sillshot.Line;

/// <summary>金属夹子材质状态（与绳子自动明暗独立，金色与石墨灰数字夹永不被覆盖）。</summary>
public enum MetalClipTone
{
    /// <summary>普通状态：哑光拉丝钛银金属。</summary>
    NormalSilver,
    /// <summary>钉住状态：低饱和香槟金色金属。</summary>
    PinnedGold,
    /// <summary>叠放图集状态：深空石墨灰金属（夹身加宽并居中显示白色数字）。</summary>
    StackedGraphite,
}

/// <summary>
/// 极简对称单层 CNC 倒角哑光金属扁夹（WPF 纯矢量绘制，静态画刷与画笔均 Freeze 复用，无常驻 Timer）。
/// 直接挂载于 PegView 内部视觉树中，随卡片/叠放组绕同一绳锚整体刚性摆动、缩放与拖拽。
/// 支持钛银 / 香槟金（160ms 平滑过渡） / 石墨灰数字夹 / 多选冰蓝边缘四种状态及克制微弹性按压呼吸动效。
/// </summary>
public sealed class MetalClipControl : FrameworkElement
{
    public const double DefaultWidth = 14.0;
    public const double ClipHeight = 26.0;
    public const double PivotY = 10.5;

    private MetalClipTone _tone = MetalClipTone.NormalSilver;
    private int _stackCount;
    private bool _isSelected;
    private bool _isHovered;
    private double _openAngle;
    private double _goldBlend;
    private double _clipScale = 1.0;
    private LineTone _ropeTone = LineTone.Light;
    // 背景明暗适配档位：0 = 中性/手动默认，-1 = 深背景提亮，+1 = 浅背景沉稳压深；
    // 复杂背景时通过增强轮廓与倒角高光提升辨识度（不破坏独立材质与用户手动色相）。
    private int _bgContrastTier;
    private bool _bgComplex;
    private bool _adaptiveEnabled;
    private readonly AnimatableProxy _animProxy;

    public double ClipScale
    {
        get => _clipScale;
        set
        {
            var next = Math.Clamp(value, 0.76, 1.06);
            if (Math.Abs(_clipScale - next) <= 0.005) return;
            _clipScale = next;
            Width = EffectiveWidthForCount(_stackCount);
            Height = Math.Round(ClipHeight * _clipScale, 1);
            InvalidateVisual();
        }
    }

    public double EffectivePivotY => PivotY * _clipScale;

    public double EffectiveWidthForCount(int count) => Math.Round(WidthForCount(count) * _clipScale, 1);

    public MetalClipTone Tone
    {
        get => _tone;
        set
        {
            if (_tone == value) return;
            _tone = value;
            _goldBlend = value == MetalClipTone.PinnedGold ? 1.0 : 0.0;
            InvalidateVisual();
        }
    }

    public int StackCount
    {
        get => _stackCount;
        set
        {
            var next = Math.Max(0, value);
            if (_stackCount == next) return;
            _stackCount = next;
            var targetW = EffectiveWidthForCount(_stackCount);
            if (Math.Abs(Width - targetW) > 0.1) Width = targetW;
            InvalidateVisual();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            InvalidateVisual();
        }
    }

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered == value) return;
            _isHovered = value;
            InvalidateVisual();
        }
    }

    public LineTone RopeTone
    {
        get => _ropeTone;
        set
        {
            if (_ropeTone == value) return;
            _ropeTone = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// 在自动颜色模式下根据该夹子所处位置的局部背景亮度微调明暗关系：
    /// 浅背景偏深中性金属、深背景偏亮中性金属、复杂背景强化细微高光与边缘轮廓；
    /// 手动模式下关闭背景漂移，完整保留独立材质与用户设定。
    /// </summary>
    public void SetAdaptiveBackground(double localLuminance, bool isComplex, bool isAutoMode)
    {
        var tier = !isAutoMode
            ? 0
            : localLuminance > 0.56 ? 1 : (localLuminance < 0.44 ? -1 : _bgContrastTier);
        var complex = isAutoMode && isComplex;

        if (_adaptiveEnabled == isAutoMode && _bgContrastTier == tier && _bgComplex == complex)
            return;

        _adaptiveEnabled = isAutoMode;
        _bgContrastTier = tier;
        _bgComplex = complex;
        InvalidateVisual();
    }

    /// <summary>兼容既有调用点：用于驱动单层夹的微弹性按压呼吸强度（0~12）。</summary>
    public double OpenAngle
    {
        get => _openAngle;
        set
        {
            _openAngle = Math.Clamp(value, 0, 12);
            InvalidateVisual();
        }
    }

    public static double WidthForCount(int count) => count switch
    {
        >= 100 => 30.0,
        >= 10 => 24.0,
        >= 2 => 19.0,
        _ => DefaultWidth,
    };

    public MetalClipControl()
    {
        Width = DefaultWidth;
        Height = ClipHeight;
        SnapsToDevicePixels = false;
        IsHitTestVisible = false;
        _animProxy = new AnimatableProxy(this);
    }

    /// <summary>平滑切换银色 ↔ 香槟金（不破坏几何尺寸与结构）。</summary>
    public void SetToneAnimated(MetalClipTone target, bool animate)
    {
        var previous = _tone;
        _tone = target;
        var toGold = target == MetalClipTone.PinnedGold ? 1.0 : 0.0;

        if (!animate || Motion.Reduced ||
            previous == MetalClipTone.StackedGraphite || target == MetalClipTone.StackedGraphite)
        {
            _animProxy.BeginAnimation(AnimatableProxy.GoldBlendProperty, null);
            _goldBlend = toGold;
            InvalidateVisual();
            return;
        }

        var anim = new DoubleAnimation(_goldBlend, toGold, Motion.Dur(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            _animProxy.BeginAnimation(AnimatableProxy.GoldBlendProperty, null);
            _goldBlend = toGold;
            InvalidateVisual();
        };
        _animProxy.BeginAnimation(AnimatableProxy.GoldBlendProperty, anim);
    }

    /// <summary>驱动单层夹微弹性按压呼吸至指定强度（拖拽开始/取消、删除等）。</summary>
    public void AnimateOpenTo(double targetDegrees, int durationMs = 130)
    {
        targetDegrees = Math.Clamp(targetDegrees, 0, 8.5);
        if (Motion.Reduced)
        {
            _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, null);
            _openAngle = targetDegrees;
            InvalidateVisual();
            return;
        }

        var anim = new DoubleAnimation(_openAngle, targetDegrees, Motion.Dur(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, null);
            _openAngle = targetDegrees;
            InvalidateVisual();
        };
        _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, anim);
    }

    /// <summary>执行一次轻快的微弹性按压呼吸脉冲（新照片上绳 / 图集展开）。</summary>
    public void PlayPinch(double peakDegrees = 6.5, int durationMs = 160)
    {
        peakDegrees = Math.Clamp(peakDegrees, 2.0, 8.0);
        if (Motion.Reduced) return;

        var total = Math.Max(100, durationMs);
        var kf = new DoubleAnimationUsingKeyFrames();
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(peakDegrees, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(total * 0.42)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(total)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });
        kf.Completed += (_, _) =>
        {
            _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, null);
            _openAngle = 0;
            InvalidateVisual();
        };
        _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, kf);
    }

    public void StopAnimations()
    {
        _animProxy.BeginAnimation(AnimatableProxy.OpenAngleProperty, null);
        _animProxy.BeginAnimation(AnimatableProxy.GoldBlendProperty, null);
        _openAngle = 0;
        _goldBlend = _tone == MetalClipTone.PinnedGold ? 1.0 : 0.0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = Width > 0 ? Width : EffectiveWidthForCount(_stackCount);
        var h = Height > 0 ? Height : Math.Round(ClipHeight * _clipScale, 1);
        var pivot = new Point(w / 2.0, EffectivePivotY);
        var p = ResolvePalette();
        var s = _clipScale;

        var pushedScale = false;
        if (_openAngle > 0.01)
        {
            var ratio = Math.Clamp(_openAngle / 6.5, 0.0, 1.2);
            dc.PushTransform(new ScaleTransform(1.0 + ratio * 0.045, 1.0 - ratio * 0.045, pivot.X, pivot.Y));
            pushedScale = true;
        }

        var bodyW = Math.Max(9.5, w - 1.6 * s);
        var bodyLeft = (w - bodyW) / 2.0;
        var bodyRect = new Rect(bodyLeft, 1.0 * s, bodyW, h - 2.0 * s);
        var corner = 3.0 * s;

        // 1. 下部卡片接触阴影（仅贴于卡片表面，不悬空落在绳子与照片间的透明缝隙里）。
        var contactRect = new Rect(bodyLeft - 0.3 * s, 17.2 * s, bodyW + 0.6 * s, Math.Max(2, h - 15.6 * s));
        dc.DrawRoundedRectangle(ContactShadowBrush, null, contactRect, 3.2 * s, 3.2 * s);

        // 2. 一体成型 CNC 倒角金属扁夹主体。
        dc.DrawRoundedRectangle(p.FrontFill, p.OutlinePen, bodyRect, corner, corner);

        // 3. 纵向柔和金属拉丝光泽带（极克制）。
        dc.DrawRoundedRectangle(p.SheenBrush, null,
            new Rect(bodyLeft + 1.2 * s, 1.8 * s, Math.Max(2.0, bodyW * 0.36), Math.Max(2, h - 3.6 * s)), 1.8 * s, 1.8 * s);

        // 4. 内缩 0.65 DIP 的 CNC 微倒角高光内框与顶部反光丝。
        var inset = 0.65 * s;
        var innerRect = new Rect(bodyRect.Left + inset, bodyRect.Top + inset, Math.Max(2, bodyRect.Width - inset * 2), Math.Max(2, bodyRect.Height - inset * 2));
        dc.DrawRoundedRectangle(null, p.InnerBevelPen, innerRect, 2.35 * s, 2.35 * s);
        dc.DrawLine(p.TopHighlightPen,
            new Point(bodyRect.Left + 2.4 * s, bodyRect.Top + 0.55 * s),
            new Point(bodyRect.Right - 2.4 * s, bodyRect.Top + 0.55 * s));

        // 5. 普通银色 / 钉住金色：对称防滑微凹压槽双细线。
        if (_stackCount < 2)
        {
            var grooveY = h - 5.2 * s;
            var gx1 = bodyLeft + 3.0 * s;
            var gx2 = bodyLeft + bodyW - 3.0 * s;
            if (gx2 > gx1)
            {
                dc.DrawLine(p.GrooveDarkPen, new Point(gx1, grooveY), new Point(gx2, grooveY));
                dc.DrawLine(p.GrooveLightPen, new Point(gx1, grooveY + 0.65 * s), new Point(gx2, grooveY + 0.65 * s));
            }
        }

        // 6. 悬停轻微提亮（不做开合）。
        if (_isHovered)
        {
            dc.DrawRoundedRectangle(HoverGlintBrush, null, bodyRect, corner, corner);
        }

        // 7. 多选状态：克制冰蓝边缘高亮，不破坏金属材质。
        if (_isSelected)
        {
            dc.DrawRoundedRectangle(SelectionTintBrush, SelectionEdgePen, bodyRect, corner, corner);
        }

        // 8. 图集数字：严格水平+垂直居中绘制清晰白色无衬线数字，不显示 ×。
        if (_stackCount >= 2)
        {
            var label = _stackCount > 99 ? "99+" : _stackCount.ToString(CultureInfo.InvariantCulture);
            var baseFont = label.Length switch { >= 3 => 9.0, 2 => 10.0, _ => 11.0 };
            var fontSize = Math.Max(8.0, baseFont * Math.Max(0.86, s));
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                CountTypeface,
                fontSize,
                Brushes.White,
                dpi > 0 ? dpi : 1.0);
            var tx = bodyRect.Left + (bodyRect.Width - ft.Width) / 2.0;
            var ty = bodyRect.Top + (bodyRect.Height - ft.Height) / 2.0;
            dc.DrawText(ft, new Point(tx, ty));
        }

        if (pushedScale) dc.Pop();
    }

    private ClipPalette ResolvePalette()
    {
        if (_tone == MetalClipTone.StackedGraphite)
        {
            return _adaptiveEnabled && _bgComplex ? GraphiteComplexPalette : GraphitePalette;
        }
        if (_goldBlend >= 0.999)
        {
            return _adaptiveEnabled && _bgComplex ? GoldComplexPalette : GoldPalette;
        }
        if (_goldBlend <= 0.001)
        {
            if (!_adaptiveEnabled) return SilverPalette;
            if (_bgComplex) return SilverComplexPalette;
            return _bgContrastTier switch
            {
                > 0 => SilverOnLightPalette,
                < 0 => SilverOnDarkPalette,
                _ => SilverPalette,
            };
        }
        return InterpolateSilverGold(_goldBlend);
    }

    private sealed class AnimatableProxy(MetalClipControl owner) : Animatable
    {
        private readonly MetalClipControl _owner = owner;

        public static readonly DependencyProperty OpenAngleProperty =
            DependencyProperty.Register(
                nameof(OpenAngle),
                typeof(double),
                typeof(AnimatableProxy),
                new PropertyMetadata(0.0, OnOpenAngleChanged));

        public static readonly DependencyProperty GoldBlendProperty =
            DependencyProperty.Register(
                nameof(GoldBlend),
                typeof(double),
                typeof(AnimatableProxy),
                new PropertyMetadata(0.0, OnGoldBlendChanged));

        public double OpenAngle
        {
            get => (double)GetValue(OpenAngleProperty);
            set => SetValue(OpenAngleProperty, value);
        }

        public double GoldBlend
        {
            get => (double)GetValue(GoldBlendProperty);
            set => SetValue(GoldBlendProperty, value);
        }

        private static void OnOpenAngleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var o = ((AnimatableProxy)d)._owner;
            o._openAngle = (double)e.NewValue;
            o.InvalidateVisual();
        }

        private static void OnGoldBlendChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var o = ((AnimatableProxy)d)._owner;
            o._goldBlend = (double)e.NewValue;
            o.InvalidateVisual();
        }

        protected override Freezable CreateInstanceCore() => new AnimatableProxy(_owner);
    }

    private readonly record struct ClipPalette(
        Brush FrontFill,
        Brush SheenBrush,
        Pen OutlinePen,
        Pen InnerBevelPen,
        Pen TopHighlightPen,
        Pen GrooveDarkPen,
        Pen GrooveLightPen);

    private static readonly Typeface CountTypeface = new(
        new FontFamily("Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Brush ContactShadowBrush = FreezeBrush(new LinearGradientBrush(
        Color.FromArgb(0x3A, 0x00, 0x00, 0x00),
        Color.FromArgb(0x00, 0x00, 0x00, 0x00),
        90));

    private static readonly Brush HoverGlintBrush = FreezeBrush(new LinearGradientBrush(
        Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
        90));

    private static readonly Brush SelectionTintBrush = FreezeBrush(new SolidColorBrush(Color.FromArgb(0x22, 0x0A, 0x84, 0xFF)));
    private static readonly Pen SelectionEdgePen = FreezePen(Color.FromArgb(0xD9, 0x0A, 0x84, 0xFF), 1.0);

    private static readonly ClipPalette SilverPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xF3, 0xF6, 0xFA), Color.FromRgb(0xDC, 0xE2, 0xEA), Color.FromRgb(0xBC, 0xC5, 0xD1), Color.FromRgb(0xA1, 0xAA, 0xB8)],
        outline: Color.FromArgb(0x9E, 0x62, 0x6B, 0x79),
        bevelTop: Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF),
        bevelBot: Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF),
        topHl: Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF),
        grooveDark: Color.FromArgb(0x52, 0x4E, 0x57, 0x64),
        grooveLight: Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));

    // 自动模式·浅色背景：偏深沉的哑光中性钛灰银，在白底网页上立体清晰不发白。
    private static readonly ClipPalette SilverOnLightPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xD8, 0xDE, 0xE6), Color.FromRgb(0xBE, 0xC6, 0xD1), Color.FromRgb(0x9C, 0xA4, 0xB2), Color.FromRgb(0x82, 0x8B, 0x99)],
        outline: Color.FromArgb(0xC2, 0x44, 0x4B, 0x56),
        bevelTop: Color.FromArgb(0xC0, 0xF4, 0xF7, 0xFB),
        bevelBot: Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
        topHl: Color.FromArgb(0xCC, 0xF5, 0xF8, 0xFC),
        grooveDark: Color.FromArgb(0x68, 0x35, 0x3B, 0x46),
        grooveLight: Color.FromArgb(0x9C, 0xEE, 0xF2, 0xF7));

    // 自动模式·深色背景：清亮通透的拉丝亮银，搭配柔和暗边轮廓。
    private static readonly ClipPalette SilverOnDarkPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xF6, 0xF8, 0xFC), Color.FromRgb(0xE2, 0xE7, 0xEE), Color.FromRgb(0xC5, 0xCD, 0xD8), Color.FromRgb(0xAC, 0xB5, 0xC2)],
        outline: Color.FromArgb(0xC4, 0x2A, 0x30, 0x3A),
        bevelTop: Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF),
        bevelBot: Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF),
        topHl: Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF),
        grooveDark: Color.FromArgb(0x5A, 0x46, 0x4F, 0x5C),
        grooveLight: Color.FromArgb(0xC6, 0xFF, 0xFF, 0xFF));

    // 自动模式·复杂背景：强化细微外轮廓与倒角高光对比，防止融入花哨画面。
    private static readonly ClipPalette SilverComplexPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xE8, 0xEC, 0xF2), Color.FromRgb(0xCE, 0xD5, 0xDF), Color.FromRgb(0xAE, 0xB7, 0xC4), Color.FromRgb(0x92, 0x9B, 0xA8)],
        outline: Color.FromArgb(0xDA, 0x26, 0x2B, 0x34),
        bevelTop: Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF),
        bevelBot: Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF),
        topHl: Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF),
        grooveDark: Color.FromArgb(0x66, 0x32, 0x38, 0x42),
        grooveLight: Color.FromArgb(0xBE, 0xFF, 0xFF, 0xFF));

    private static readonly ClipPalette GoldPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xF7, 0xEC, 0xD2), Color.FromRgb(0xE6, 0xD1, 0xA4), Color.FromRgb(0xCC, 0xAF, 0x78), Color.FromRgb(0xAE, 0x8F, 0x56)],
        outline: Color.FromArgb(0xA4, 0x7A, 0x5E, 0x30),
        bevelTop: Color.FromArgb(0xDC, 0xFF, 0xF8, 0xE6),
        bevelBot: Color.FromArgb(0x28, 0xFF, 0xF2, 0xD0),
        topHl: Color.FromArgb(0xEA, 0xFF, 0xFA, 0xEB),
        grooveDark: Color.FromArgb(0x5A, 0x6A, 0x4F, 0x24),
        grooveLight: Color.FromArgb(0xA8, 0xFF, 0xF4, 0xD8));

    // 复杂背景下的香槟金：严格保持原香槟金色相，仅轻微加强外轮廓与内倒角高光。
    private static readonly ClipPalette GoldComplexPalette = BuildPalette(
        frontStops: [Color.FromRgb(0xF7, 0xEC, 0xD2), Color.FromRgb(0xE6, 0xD1, 0xA4), Color.FromRgb(0xCC, 0xAF, 0x78), Color.FromRgb(0xAE, 0x8F, 0x56)],
        outline: Color.FromArgb(0xD4, 0x58, 0x41, 0x1D),
        bevelTop: Color.FromArgb(0xEC, 0xFF, 0xFA, 0xEC),
        bevelBot: Color.FromArgb(0x30, 0xFF, 0xF4, 0xD6),
        topHl: Color.FromArgb(0xF4, 0xFF, 0xFC, 0xF0),
        grooveDark: Color.FromArgb(0x66, 0x58, 0x40, 0x1C),
        grooveLight: Color.FromArgb(0xB8, 0xFF, 0xF7, 0xE0));

    private static readonly ClipPalette GraphitePalette = BuildPalette(
        frontStops: [Color.FromRgb(0x68, 0x6F, 0x7C), Color.FromRgb(0x52, 0x58, 0x64), Color.FromRgb(0x40, 0x45, 0x4F), Color.FromRgb(0x31, 0x35, 0x3E)],
        outline: Color.FromArgb(0xB6, 0x1F, 0x23, 0x2B),
        bevelTop: Color.FromArgb(0x6C, 0xD6, 0xDD, 0xEA),
        bevelBot: Color.FromArgb(0x16, 0xB8, 0xC2, 0xD4),
        topHl: Color.FromArgb(0x88, 0xE0, 0xE6, 0xF0),
        grooveDark: Color.FromArgb(0x66, 0x18, 0x1B, 0x22),
        grooveLight: Color.FromArgb(0x40, 0xC8, 0xD0, 0xDE));

    private static readonly ClipPalette GraphiteComplexPalette = BuildPalette(
        frontStops: [Color.FromRgb(0x68, 0x6F, 0x7C), Color.FromRgb(0x52, 0x58, 0x64), Color.FromRgb(0x40, 0x45, 0x4F), Color.FromRgb(0x31, 0x35, 0x3E)],
        outline: Color.FromArgb(0xDC, 0x17, 0x1A, 0x21),
        bevelTop: Color.FromArgb(0x98, 0xE2, 0xE8, 0xF4),
        bevelBot: Color.FromArgb(0x28, 0xC4, 0xCE, 0xDE),
        topHl: Color.FromArgb(0xB0, 0xEA, 0xEF, 0xF8),
        grooveDark: Color.FromArgb(0x70, 0x14, 0x17, 0x1D),
        grooveLight: Color.FromArgb(0x54, 0xD4, 0xDC, 0xE8));

    private static ClipPalette InterpolateSilverGold(double t)
    {
        static Color Lerp(Color a, Color b, double k) => Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * k),
            (byte)Math.Round(a.R + (b.R - a.R) * k),
            (byte)Math.Round(a.G + (b.G - a.G) * k),
            (byte)Math.Round(a.B + (b.B - a.B) * k));

        return BuildPalette(
            frontStops:
            [
                Lerp(Color.FromRgb(0xF3, 0xF6, 0xFA), Color.FromRgb(0xF7, 0xEC, 0xD2), t),
                Lerp(Color.FromRgb(0xDC, 0xE2, 0xEA), Color.FromRgb(0xE6, 0xD1, 0xA4), t),
                Lerp(Color.FromRgb(0xBC, 0xC5, 0xD1), Color.FromRgb(0xCC, 0xAF, 0x78), t),
                Lerp(Color.FromRgb(0xA1, 0xAA, 0xB8), Color.FromRgb(0xAE, 0x8F, 0x56), t),
            ],
            outline: Lerp(Color.FromArgb(0x9E, 0x62, 0x6B, 0x79), Color.FromArgb(0xA4, 0x7A, 0x5E, 0x30), t),
            bevelTop: Lerp(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xDC, 0xFF, 0xF8, 0xE6), t),
            bevelBot: Lerp(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x28, 0xFF, 0xF2, 0xD0), t),
            topHl: Lerp(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xEA, 0xFF, 0xFA, 0xEB), t),
            grooveDark: Lerp(Color.FromArgb(0x52, 0x4E, 0x57, 0x64), Color.FromArgb(0x5A, 0x6A, 0x4F, 0x24), t),
            grooveLight: Lerp(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xA8, 0xFF, 0xF4, 0xD8), t));
    }

    private static ClipPalette BuildPalette(
        Color[] frontStops,
        Color outline,
        Color bevelTop,
        Color bevelBot,
        Color topHl,
        Color grooveDark,
        Color grooveLight)
    {
        var front = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0.18, 1),
            GradientStops = new GradientStopCollection
            {
                new(frontStops[0], 0.0),
                new(frontStops[1], 0.34),
                new(frontStops[2], 0.72),
                new(frontStops[3], 1.0),
            }
        };
        front.Freeze();

        var sheen = new LinearGradientBrush(
            Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
            0);
        sheen.Freeze();

        var bevelBrush = new LinearGradientBrush(bevelTop, bevelBot, 90);
        bevelBrush.Freeze();
        var bevelPen = new Pen(bevelBrush, 0.58)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        bevelPen.Freeze();

        return new ClipPalette(
            FrontFill: front,
            SheenBrush: sheen,
            OutlinePen: FreezePen(outline, 0.65),
            InnerBevelPen: bevelPen,
            TopHighlightPen: FreezePen(topHl, 0.72),
            GrooveDarkPen: FreezePen(grooveDark, 0.65),
            GrooveLightPen: FreezePen(grooveLight, 0.55));
    }

    private static Brush FreezeBrush(Brush b) { b.Freeze(); return b; }

    private static Pen FreezePen(Color color, double thickness)
    {
        var p = new Pen(FreezeBrush(new SolidColorBrush(color)), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        p.Freeze();
        return p;
    }
}
