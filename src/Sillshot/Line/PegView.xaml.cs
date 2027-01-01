using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Core.Physics;
using Sillshot.Diagnostics;
using Sillshot.Services;
using Microsoft.Win32;

namespace Sillshot.Line;

/// <summary>
/// 挂在绳子上的一个相框。尺寸按图片比例缩进「200 宽 × 实例最大高度」的框里，普通图完整显示，长图和超宽图仅在缩略图内取景；
/// 顶部夹子（Clip）的中心就是绳子锚点，摆动绕它旋转。
/// 手势：单击反馈、拖动拖出、双击打开、右键/长按菜单。
/// </summary>
public partial class PegView : UserControl
{
    // 高度预算：18(顶) + MaxFrameHeight(相框) + 24(底)，Canvas.Top 再加 RopeVisual.AnchorY 的余量。
    // 相框高度上限现在是**实例值**（PegOptions.MaxFrameHeight，默认 40% → 88）：
    // 默认 18 + 88 + 24 = 130，比 LineHeight 220 宽松，悬垂/下拽都有余量。
    // 这里的式子与构造函数里的 Height 赋值必须一致——写死一个常数会让框变矮了、PegView 还按旧高度排，
    // 夹子与相框脱开、绳子穿不到框上。
    public const double MaxFrameWidth = 200;
    public const double FrameTop = 21;
    public const double ClipTop = 3.5;
    public const double ClipHeight = 26;
    public const double ShadowSide = 12;
    public const double ShadowBottom = 24;

    /// <summary>便笺（文本卡片）尺寸（DIP）：比原来的 200×162 小一圈，够放两行预览。</summary>
    public const double NoteWidth = 160;
    public const double NoteHeight = 120;

    /// <summary>
    /// 单实例相框高度的理论上限（DIP）：条子总高扣除顶部夹子区与底部阴影。
    /// 设置里高度百分比极端（接近 100%）时相框会长出条子总高，被窗口裁掉，
    /// 所以构造时把 <see cref="PegOptions.MaxFrameHeight"/> 夹到这里（默认 40% 远低于它）。
    /// </summary>
    public const double MaxFrameHeightBudget = PegLayout.LineHeight - FrameTop - ShadowBottom;   // 178

    private const int LongPressMilliseconds = 550;

    /// <summary>挂上时的起始摆角（弧度）。真实单摆用弧度。约 -15°——调小以免晃得太夸张。</summary>
    private const double DropStartRadians = -Math.PI / 12;

    /// <summary>条子呼出时给相框的轻微初始摆角（约 4.5°），只做"被带动的余韵"。</summary>
    /// <summary>呼出时的初始摆角（约 4.5°）。只做"被绳子带动"的余韵，不喧宾夺主。</summary>
    private const double RevealStartRadians = Math.PI / 40;

    /// <summary>
    /// 呼出时的初始角速度。只给角度会让相框单边回落到 0、看不出"晃"；
    /// 配一个角速度才有来回摆动的感觉。
    /// </summary>
    private const double RevealKickRadiansPerSec = 0.35;

    /// <summary>挂上时的初始角速度（弧度/秒），给摆动一点"被甩上去"的惯性。</summary>
    private const double DropKickRadiansPerSec = 0.75;

    /// <summary>摆动允许达到的最大角度（度）。region 留白按它算，改大要同步。</summary>
    public const double MaxSwayAngle = 30;

    /// <summary>往下拽的判定距离（DIP）：超过它才真的开始拖出。</summary>
    private const double PullReleaseDistance = 40;

    /// <summary>最多能往下拽多远（DIP）：再多也不继续下坠，免得相框飞走。</summary>
    private const double PullMaxDistance = 150;

    // 夹子/相框的明暗两套配色：深色桌面配亮色，浅色桌面配深色。
    private static readonly Brush PinnedClip = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xB1, 0x4E)));
    private static readonly Brush LightClip = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)));
    private static readonly Brush DarkClip = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)));

    // 中性灰夹子：深灰主体 + 浅灰描边。跟绳子一样用双色，任何背景上都有轮廓。
    private static readonly Brush GreyClip = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x74)));
    private static readonly Brush GreyClipEdge = Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE4)));

    // 内描边：白框配白描边，黑框配黑描边，否则浅色桌面上的白框没有轮廓。
    private static readonly Brush LightFrameBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkFrameBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0x10, 0x10, 0x14)));
    private static readonly Brush LightFrameFill = Freeze(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkFrameFill = Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0x00, 0x00, 0x00)));
    private static readonly Brush GreyFrameBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0xC8, 0xC8, 0xD0)));
    private static readonly Brush GreyFrameFill = Freeze(new SolidColorBrush(Color.FromArgb(0x18, 0x80, 0x80, 0x88)));

    // 真实单摆：长度 1.3、阻尼 0.32（欠阻尼），挂上新图后真实来回晃好几下才停。
    // 起手再加一点角速度，让单摆有"被挂上时甩了一下"的惯性，而不是纯从静止回落。
    private readonly Pendulum _pendulum = new(-0.26, 0.6, 1.3, 0.30) { Gravity = 9.81 };

    // 往下拽的弹簧：独立于摆动。故意做软（刚性低、阻尼小），拉下去有"被重物坠着"的手感，
    // 松手回弹时也会稍微冲过原位再落回。
    private readonly Spring _pullSpring = new(0) { Damping = 11, Stiffness = 70 };

    /// <summary>摆动是否已停稳（LineWindow 的 ticker 靠它判断何时可以停）。</summary>
    private bool _settled = true;
    private readonly ShotStore _store;
    private readonly Guid _shotId;
    private readonly DispatcherTimer _longPress;
    private readonly bool _allowTempFiles;
    private readonly PegOptions _options;

    private Point _pressPoint;
    private bool _pressed;
    private bool _dragged;
    // Capture can be lost before MouseUp. Match the first down on this exact
    // control; native ClickCount still provides system time and distance limits.
    [ThreadStatic] private static WeakReference<PegView>? _firstClickPeg;
    private bool _useLightForeground = true;
    private LineTone _tone = LineTone.Light;

    public Shot Shot { get; }

    /// <summary>由 LineWindow.LayoutPegs 写入的绳子锚点 X（DIP）。</summary>
    public double CenterX { get; set; }

    // ---- v1.2.5 批量多选 ----

    /// <summary>Ctrl+单击 / 菜单「加入/取消多选」：请求切换该条目的多选状态。
    /// 参数 = 条目 id。选择集由 LineWindow 统一维护，PegView 只上报意图。</summary>
    public event Action<Guid>? SelectionToggleRequested;

    /// <summary>按住 Alt+单击：进入/切换快速多选合并模式，松开 Alt 后立即合并。</summary>
    public event Action<Guid>? AltSelectionToggleRequested;

    /// <summary>请求打开统一快速预览（空格或右键菜单）。</summary>
    public event Action<Guid>? QuickPreviewRequested;

    /// <summary>请求在统一预览与编辑中心原地打开图片标注或便笺编辑。</summary>
    public event Action<Guid, Sillshot.Core.QuickPreview.PreviewInitialMode>? UnifiedEditRequested;

    /// <summary>鼠标悬停进出卡片通知（供 LineWindow 按需挂载/卸载临时空格监听）。</summary>
    public event Action<PegView, bool>? HoverStateChanged;

    /// <summary>由 LineWindow 统一拖拽协调器接管的鼠标手势委托（返回 true 表示已接管）。</summary>
    internal Func<PegView, MouseButtonEventArgs, bool>? DragPointerDownHandler { get; set; }
    internal Func<PegView, MouseEventArgs, bool>? DragPointerMoveHandler { get; set; }
    internal Func<PegView, MouseButtonEventArgs, bool>? DragPointerUpHandler { get; set; }
    internal bool SuppressHoverBrowse { get; set; }

    internal bool IsHovered => _hovered;
    internal bool IsDraggingOrPressed => _dragged || _pressed;
    internal void CopyCurrentToClipboard() => CopyOrCopyText();
    internal void CancelClickForDrag() { ResetClickSequence(); _dragged = true; _pressed = false; }

    /// <summary>构造轻量无夹子拖拽虚影视觉内容（复用已有缩略图/便笺外观，绝不解码完整原图）。</summary>
    internal UIElement CreateGhostVisual(out double cardWidthDip, out double cardHeightDip)
    {
        if (Shot.Kind == ShotKind.Text)
        {
            cardWidthDip = NoteCard.Width > 10 ? NoteCard.Width : 156;
            cardHeightDip = NoteCard.Height > 10 ? NoteCard.Height : 112;
            var ghostNote = new StickyNoteCard { Width = cardWidthDip, Height = cardHeightDip };
            ghostNote.SetColor(Shot.NoteColorKey);
            ghostNote.SetContent(
                NoteTextPolicy.BuildCardPreviewText(Shot.Text),
                _options.FontFamily,
                EffectiveNoteFontSize,
                _options.Bold ? FontWeights.Bold : FontWeights.Normal,
                _options.Italic ? FontStyles.Italic : FontStyles.Normal);
            return ghostNote;
        }

        cardWidthDip = Frame.Width > 10 ? Frame.Width : 160;
        cardHeightDip = Frame.Height > 10 ? Frame.Height : 96;
        var img = new Image
        {
            Source = _pan?.Image ?? Preview.Source,
            Stretch = Stretch.UniformToFill,
            Width = cardWidthDip,
            Height = cardHeightDip,
            SnapsToDevicePixels = true,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var border = new Border
        {
            Width = cardWidthDip,
            Height = cardHeightDip,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Background = Brushes.WhiteSmoke,
            Clip = new RectangleGeometry(new Rect(0, 0, cardWidthDip, cardHeightDip), 10, 10),
            OpacityMask = PanSurface.Visibility == Visibility.Visible ? PanSurface.OpacityMask : Frame.OpacityMask,
            Child = img,
        };
        return border;
    }

    internal void SetDragPressedVisual(bool pressed)
    {
        _pressDown = pressed;
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.PressMs, reduced);
        if (pressed)
        {
            FreezeSway();
            EndBrowse();
            AnimateScaleTo(LineMotionProfile.PressScale, dur);
            ClipControl.AnimateOpenTo(2.0, Math.Max(40, dur));
        }
        else
        {
            AnimateScaleTo(_hovered ? 1.035 : 1.0, dur);
            ClipControl.AnimateOpenTo(0, Math.Max(40, dur));
        }
    }

    internal void SetDragLiftedVisual(bool lifted)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.LiftMs, reduced);
        if (lifted)
        {
            FreezeSway();
            EndBrowse();
            AnimateScaleTo(LineMotionProfile.LiftScale, dur);
            FrameShadow.BlurRadius = 28;
            FrameShadow.ShadowDepth = 8;
            FrameShadow.Opacity = 0.36;
            ClipControl.AnimateOpenTo(4.0, Math.Max(50, dur));
        }
        else
        {
            AnimateScaleTo(_hovered ? 1.035 : 1.0, dur);
            FrameShadow.BlurRadius = 20;
            FrameShadow.ShadowDepth = 5;
            FrameShadow.Opacity = 0.28;
            ClipControl.AnimateOpenTo(0, Math.Max(50, dur));
        }
    }

    internal void SetExternalDragSourceVisual(bool active)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.GhostFadeInMs, reduced);
        double targetOpacity = active ? LineMotionProfile.SourceExternalDragOpacity : 1.0;
        if (dur <= 0)
        {
            Body.BeginAnimation(OpacityProperty, null);
            Body.Opacity = targetOpacity;
        }
        else
        {
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(dur))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        ClipControl.AnimateOpenTo(active ? 5.0 : 0.0, active ? 100 : 140);
    }

    internal void SetStackTargetHighlight(bool active)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.LiftMs, reduced);
        if (active)
        {
            FreezeSway();
            if (Shot.Kind == ShotKind.Text && NoteCard.Width > 0)
            {
                DropHalo.Width = NoteCard.Width;
                DropHalo.Height = NoteCard.Height;
            }
            DropHalo.Visibility = Visibility.Visible;
            AnimateScaleTo(LineMotionProfile.StackTargetScale, dur);
        }
        else
        {
            DropHalo.Visibility = Visibility.Collapsed;
            AnimateScaleTo(_hovered ? 1.035 : 1.0, dur);
        }
    }

    internal void SetImmediateReorderTranslation(double dx, double dy)
    {
        ReorderShift.BeginAnimation(TranslateTransform.XProperty, null);
        ReorderShift.BeginAnimation(TranslateTransform.YProperty, null);
        ReorderShift.X = dx;
        ReorderShift.Y = dy;
    }

    internal void AnimateReorderOffset(double targetX, double targetY, double inertiaSwayDeg = 0, int? customMs = null)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int durMs = LineMotionProfile.EffectiveDurationMs(customMs ?? LineMotionProfile.ShiftNeighborMs, reduced);
        if (durMs <= 0)
        {
            SetImmediateReorderTranslation(targetX, targetY);
            return;
        }

        var dur = TimeSpan.FromMilliseconds(durMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ReorderShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = ease });
        ReorderShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(targetY, dur) { EasingFunction = ease });

        if (Math.Abs(inertiaSwayDeg) > 0.1)
            ImpulseSway(Math.Clamp(inertiaSwayDeg, -LineMotionProfile.NeighborShiftSwayDeg, LineMotionProfile.NeighborShiftSwayDeg));
    }

    internal double DragOffsetX => ReorderShift.X;
    internal void ShowStackDropHint(bool show)
    {
        StackDropHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Frame.Opacity = NoteCard.Opacity = show ? 0.55 : 1;
    }

    internal void ResetDragVisualsImmediate()
    {
        ShowStackDropHint(false);
        SetImmediateReorderTranslation(0, 0);
        Body.BeginAnimation(OpacityProperty, null);
        Body.Opacity = 1.0;
        DropHalo.Visibility = Visibility.Collapsed;
        FrameShadow.BlurRadius = 20;
        FrameShadow.ShadowDepth = 5;
        FrameShadow.Opacity = 0.28;
        ClipControl.AnimateOpenTo(0, 60);
        _pressDown = false;
        AnimateScaleTo(_hovered ? 1.035 : 1.0, 0);
    }

    internal void PlaySettleFeedback(double impulseDeg = 2.2)
    {
        SetDragLiftedVisual(false);
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        if (!reduced)
        {
            double clamped = Math.Clamp(impulseDeg, -LineMotionProfile.SettleMaxSwayDeg, LineMotionProfile.SettleMaxSwayDeg);
            ImpulseSway(clamped);
        }
    }

    internal void ImpulseSway(double angleDeg)
    {
        if (UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation) return;
        _pendulum.Kick(angleDeg * Math.PI / 180.0 * 3.0);
        AnimationNeeded?.Invoke();
    }

    private void AnimateScaleTo(double target, int durationMs)
    {
        if (durationMs <= 0)
        {
            HoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            HoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            HoverScale.ScaleX = target;
            HoverScale.ScaleY = target;
            return;
        }
        var dur = TimeSpan.FromMilliseconds(durationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        HoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, dur) { EasingFunction = ease });
        HoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(target, dur) { EasingFunction = ease });
    }
    internal void SetPreviewPaused(bool paused)
    {
        if (paused)
        {
            EndBrowse();
            FreezeSway();
        }
    }

    /// <summary>
    /// 本相框被拖出且落点真的接收了数据（DoDragDrop 返回非 None）后触发。
    /// 叠放组用它判断"成员被用户拿走"，从而把自己从组里摘掉、剩余成员上移补齐。
    /// </summary>
    public event Action<Guid, DragDropEffects>? DraggedOut;

    /// <summary>
    /// 右键时向绳层询问叠放动作（选择集 ≥2 且本条目在选中集内时返回高亮项）。
    /// 由 LineWindow 用 <see cref="GetStackMenuAction"/> 实现。
    /// </summary>
    public Func<Guid, (int Count, string Header, Action Run)?>? StackMenuRequested;

    /// <summary>
    /// 组内成员专用菜单项（v1.2.6 P1-2）：由 LineWindow 提供「从组中取出这一张」。
    /// 不在任何有效组里时返回 null，菜单不插这一项。
    /// </summary>
    public Func<Guid, (string Header, Action Run)?>? GroupMenuRequested;

    /// <summary>展开图集多选右键菜单回调：若当前成员处于图集多选态，由 StackPeg 接管批量菜单。</summary>
    internal Func<PegView, Guid, bool>? StackMemberContextMenuHandler;

    /// <summary>晾衣绳全局多选右键菜单回调：若当前独立卡片属于多选集合且去重总数 ≥ 2，由 LineWindow 接管。</summary>
    internal Func<FrameworkElement, Guid, bool>? MultiSelectContextMenuHandler;

    /// <summary>当前多选数量（绳层回填）——用于"混杂类型"禁用提示项的显示判断。</summary>
    public Func<int>? StackSelectionCount;

    /// <summary>诊断用：本相框绑定的 shot id（构造时就定下，不经过解析）。</summary>
    internal Guid ShotIdForDiag => _shotId;

    /// <summary>诊断用：走一遍正式解析路径，看双击/复制时到底会落到哪一条。</summary>
    internal bool TryResolveShotForDiag(out Shot shot) => TryResolveShot(out shot);

    /// <summary>多选状态变化（加入/退出），参数 = 是否选中。由 LineWindow 调用。</summary>
    public void SetSelected(bool selected)
    {
        if (_isSelected == selected) return;
        _isSelected = selected;
        ClipControl.IsSelected = selected;
        PaintSelection();
    }

    private bool _isSelected;

    /// <summary>是否处于多选状态。</summary>
    public bool IsSelected => _isSelected;

    /// <summary>多选序号徽章（组内顺序）；未选中时不显示。由 LineWindow 写。</summary>
    public int SelectionOrder { get; set; }

    /// <summary>给选中视觉留的角标层。SetSelected 时由 PaintSelection 填充。</summary>
    private readonly System.Windows.Controls.Border _selectionBadge = new()
    {
        CornerRadius = new CornerRadius(8),
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
        Padding = new Thickness(6, 1, 6, 2),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 2, 2, 0),
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false,
    };

    private readonly System.Windows.Controls.TextBlock _selectionBadgeText = new()
    {
        Foreground = Brushes.White,
        FontSize = 11,
        Text = "1",
    };

    /// <summary>选中态视觉：右上角蓝底白字序号徽章（规划 3.4）。角标 L 形留待后续细化。</summary>
    private void PaintSelection()
    {
        if (_isSelected)
        {
            _selectionBadgeText.Text = _isStackedMember || SelectionOrder == 0 ? "✓" : SelectionOrder.ToString();
            _selectionBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _selectionBadge.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>把多选徽章挂进视觉树（构造后由 LineWindow 调一次即可长期存在）。</summary>
    public void AttachSelectionBadge()
    {
        _selectionBadge.Child = _selectionBadgeText;
        if (!Body.Children.Contains(_selectionBadge)) Body.Children.Add(_selectionBadge);
    }

    /// <summary>本实例所在屏幕的自适应比例因子。</summary>
    internal double ScreenScale => Math.Clamp(_options.ScreenScale, 0.66, 1.08);
    internal double ClipScale => Math.Clamp(0.32 + 0.68 * ScreenScale, 0.76, 1.06);
    internal double EffectiveFrameTop => Math.Round(FrameTop * ClipScale, 1);
    internal double EffectiveClipMarginTop => Math.Round(3.5 * ClipScale, 1);
    internal double AnchorYInPeg => EffectiveClipMarginTop + ClipControl.EffectivePivotY;
    internal double EffectiveShadowSide => Math.Round(ShadowSide * ScreenScale, 1);
    internal double EffectiveShadowBottom => Math.Round(ShadowBottom * ScreenScale, 1);
    private double EffectiveMaxFrameWidth => Math.Round(MaxFrameWidth * ScreenScale);
    internal double EffectiveNoteWidth => Math.Round(NoteWidth * ScreenScale);
    internal double EffectiveNoteHeight => Math.Round(NoteHeight * ScreenScale);
    private double EffectiveNoteFontSize => Math.Max(9.0, Math.Round(_options.FontSize * Math.Max(0.86, ScreenScale), 1));

    /// <summary>相框本体相对 PegView 的矩形；命中测试/拖拽都以它为准。</summary>
    public Rect FrameBounds
    {
        get
        {
            // 文本便笺走 NoteCard。
            if (Shot.Kind == ShotKind.Text)
            {
                return new Rect((Width - NoteCard.Width) / 2, EffectiveFrameTop, NoteCard.Width, NoteCard.Height);
            }

            return new Rect((Width - Frame.Width) / 2, EffectiveFrameTop, Frame.Width, Frame.Height);
        }
    }

    /// <summary>紧凑视觉命中矩形（仅覆盖夹子顶边至卡片底边，不含外围透明阴影留边）。</summary>
    internal DipRect GetVisualHitRect(double canvasLeft, double canvasTop)
    {
        var fb = FrameBounds;
        var top = EffectiveClipMarginTop;
        var bottom = fb.Bottom;
        return new DipRect(canvasLeft + fb.Left, canvasTop + top, fb.Width, Math.Max(0, bottom - top));
    }

    /// <summary>
    /// 动画中相框**可能**扫过的范围（DIP，PegView 局部坐标）。
    ///
    /// 条子用窗口 region 裁出可见区域，region 太紧会把甩出去的相框切掉一半。
    /// 放大摆动/下拽之后，必须按最坏情况留边：旋转到最大角度时相框角点甩出的距离，
    /// 加上最多能往下拽的距离，再加阴影扩散。LineWindow 用这个矩形算 region 留白。
    /// </summary>
    public Rect AnimationBounds
    {
        get
        {
            // 以夹子中心为轴旋转，最大摆角时相框四角扫出的包围盒。
            var rad = MaxSwayAngle * Math.PI / 180.0;
            var pivotX = Width / 2;
            var pivotY = ClipTop + ClipHeight / 2;

            // 相框相对支点的四个角，逐个旋转后取包围盒。
            var corners = new[]
            {
                new Point(FrameBounds.Left - pivotX, FrameBounds.Top - pivotY),
                new Point(FrameBounds.Right - pivotX, FrameBounds.Top - pivotY),
                new Point(FrameBounds.Left - pivotX, FrameBounds.Bottom - pivotY),
                new Point(FrameBounds.Right - pivotX, FrameBounds.Bottom - pivotY),
            };

            var minX = double.MaxValue;
            var maxX = double.MinValue;
            var minY = double.MaxValue;
            var maxY = double.MinValue;
            foreach (var c in corners)
            {
                var x = c.X * Math.Cos(rad) - c.Y * Math.Sin(rad);
                var y = c.X * Math.Sin(rad) + c.Y * Math.Cos(rad);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            // 回到 PegView 坐标，并补上下拽与阴影扩散的余量。
            var shadowMargin = ShadowSide;
            return new Rect(
                pivotX + minX - shadowMargin,
                pivotY + minY - shadowMargin,
                (maxX - minX) + shadowMargin * 2,
                (maxY - minY) + shadowMargin * 2 + PullMaxDistance);
        }
    }

    public double SwayAngle
    {
        get => Sway.Angle;
        set => Sway.Angle = value;
    }

    /// <summary>
    /// 相框与夹子的配色。Grey 用双色（深灰主体 + 浅灰描边），深浅背景都能看清。
    /// 由 LineWindow 在展开前决定，设置里也能固定成某一档。
    /// </summary>
    public LineTone Tone
    {
        get => _tone;
        set
        {
            _tone = value;
            _useLightForeground = value == LineTone.Light;
            // 不做"值没变就跳过"：相框是重建时新建的，视觉状态必须每次重刷。
            RefreshPinned();
        }
    }

    /// <summary>兼容旧调用点：true = 亮色，false = 暗色。</summary>
    public bool UseLightForeground
    {
        get => _useLightForeground;
        set => Tone = value ? LineTone.Light : LineTone.Dark;
    }

    /// <summary>自动颜色模式下根据该卡片位置的局部背景明暗协同调整夹子对比度。</summary>
    public void SetAdaptiveClipBackground(double localLuminance, bool isComplex, bool isAutoMode)
    {
        ClipControl.SetAdaptiveBackground(localLuminance, isComplex, isAutoMode);
    }

    public PegView(Shot shot, ShotStore store, bool allowTempFiles, PegOptions? options = null)
    {
        InitializeComponent();
        Unloaded += (_, _) => { _pan?.Reset(); NoteCard.ResetPan(); ClipControl.StopAnimations(); _copiedTimer?.Stop(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { _pan?.Reset(); NoteCard.ResetPan(); ClipControl.StopAnimations(); } };
        Shot = shot;
        _shotId = shot.Id;
        _store = store;
        _allowTempFiles = allowTempFiles;
        // 不传就按默认（88 高上限 + 11 号微软雅黑），保持旧调用点的行为语义。
        _options = options ?? PegOptions.Default;

        _longPress = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(LongPressMilliseconds)
        };
        _longPress.Tick += OnLongPressTick;

        // 文本便笺：新版干净纸张 + 真实右下角折角 + 六色配色 + 长文本渐隐浏览。
        ClipControl.ClipScale = ClipScale;
        ClipControl.Margin = new Thickness(0, EffectiveClipMarginTop, 0, 0);
        Frame.Margin = new Thickness(0, EffectiveFrameTop, 0, 0);
        NoteCard.Margin = new Thickness(0, EffectiveFrameTop, 0, 0);
        DropHalo.Margin = new Thickness(0, EffectiveFrameTop, 0, 0);
        CopiedBadge.Margin = new Thickness(0, EffectiveFrameTop + 8, 0, 0);
        if (ScreenScale < 0.92)
        {
            var badgeScale = new ScaleTransform(Math.Max(0.82, ScreenScale), Math.Max(0.82, ScreenScale));
            badgeScale.Freeze();
            SizePill.LayoutTransform = badgeScale;
            PanBadge.LayoutTransform = badgeScale;
        }

        if (shot.Kind == ShotKind.Text)
        {
            Frame.Visibility = Visibility.Collapsed;
            NoteCard.Visibility = Visibility.Visible;

            NoteCard.Width = EffectiveNoteWidth;
            NoteCard.Height = EffectiveNoteHeight;
            NoteCard.OverflowChanged += () => HasPanPreview = NoteCard.IsOverflow;
            NoteCard.SetColor(shot.NoteColorKey);
            NoteCard.SetContent(
                shot.Text ?? string.Empty,
                _options.FontFamily,
                EffectiveNoteFontSize,
                _options.Bold ? FontWeights.Bold : FontWeights.Normal,
                _options.Italic ? FontStyles.Italic : FontStyles.Normal);
            HasPanPreview = NoteCard.IsOverflow;
            Width = EffectiveNoteWidth + EffectiveShadowSide * 2;
            Height = EffectiveFrameTop + EffectiveNoteHeight + EffectiveShadowBottom;

            RefreshPinned();
            Body.RenderTransformOrigin = new Point(0.5, AnchorYInPeg / Height);
            return;
        }

        ApplyImageGeometry(shot);
        RefreshPinned();

        // 拖入成组的落点（v1.2.6 P2-1/P2-2）：只有图片相框接受"另一张图"落进来。
        // 便笺拖出的是纯文本，语义上不能成组，所以不挂。
        AllowDrop = true;
        DragOver += OnPegDragOver;
        DragLeave += OnPegDragLeave;
        Drop += OnPegDrop;
    }

    /// <summary>本相框被另一张相框拖入并落下：交给绳层去成组（本类不直接改 store）。</summary>
    /// <remarks>
    /// 用单播委托而不是 event：PegView 在 RebuildPegs 里可能复用同一个实例，
    /// 每次挂 event 都会多留一个订阅，几次下来同一次落点会触发多遍成组。
    /// 与 <see cref="GroupMenuRequested"/> / <see cref="StackMenuRequested"/> 保持同一种写法。
    /// </remarks>
    public Action<Guid, Guid>? GroupDropHandler;

    private void OnPegDragOver(object sender, DragEventArgs e)
    {
        var src = ShotDragService.ReadShotId(e.Data);
        var ok = src is { } sid && sid != _shotId;
        // 源 DoDragDrop 仅允许 Copy（防止资源管理器把缓存目录的临时文件移走），落点必须匹配 Copy。
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        ApplyDropTarget(ok);
        e.Handled = true;
    }

    private void OnPegDragLeave(object sender, DragEventArgs e) => ApplyDropTarget(false);

    private void OnPegDrop(object sender, DragEventArgs e)
    {
        ApplyDropTarget(false);
        var src = ShotDragService.ReadShotId(e.Data);
        if (src is not { } sid || sid == _shotId)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        Log.Info($"相框落点成组 target={_shotId} source={sid}");
        GroupDropHandler?.Invoke(_shotId, sid);
        e.Handled = true;
    }

    /// <summary>
    /// 落点预览：亮一圈强调色。
    /// 只动可见性、不做缩放——悬停已经在改 HoverScale，两个动画叠在同一个属性上会互相打断。
    /// </summary>
    private void ApplyDropTarget(bool on)
    {
        var vis = on ? Visibility.Visible : Visibility.Collapsed;
        if (DropHalo.Visibility == vis) return;
        DropHalo.Visibility = vis;
    }

    private Guid? _renderedAssetId;
    private int _renderedRevision = -1;

    /// <summary>
    /// 按当前图片元数据重算相框尺寸、裁剪矩形与旋转轴（优先缩略图，零整图常驻）。
    /// 构造时调一次；「编辑标注」原地换图后也会再调一次。
    /// </summary>
    private System.Threading.CancellationTokenSource? _cover;
    private async void ApplyImageGeometry(Shot shot)
    {
        var pw = shot.PixelWidth;
        var ph = shot.PixelHeight;
        if (pw <= 0 || ph <= 0) return;

        _pan?.Reset();
        var layout = PegThumbnail.Fit(pw, ph, EffectiveMaxFrameWidth, EffectiveMaxFrameHeight);
        bool canPan = layout.Crop != PegCrop.None;
        HasPanPreview = canPan;

        var thumbW = Math.Max(64, (int)Math.Ceiling(layout.Width * 2));
        var thumbH = Math.Max(64, (int)Math.Ceiling(layout.Height * 2));
        _cover?.Cancel();
        _cover?.Dispose();
        _cover = new();
        var token = _cover.Token;
        _pan = null;
        Preview.Source = null;
        PanSurface.Fill = null;
        PanLabel.Text = layout.Crop == PegCrop.Wide ? "↔ 宽图" : "↕ 长图";
        UpdatePanBadge();
        SizeLabel.Text = $"{pw}×{ph}";   // 尺寸标签 11px YaHei UI

        var (frameWidth, frameHeight) = (layout.Width, layout.Height);
        Frame.Width = frameWidth;
        Frame.Height = frameHeight;
        // 长图/超宽图需要开放式渐隐边缘，彻底移除外层 Border 描边与开放侧圆角，避免残留黑灰框线。
        Frame.BorderThickness = layout.IsSpecial ? new Thickness(0) : new Thickness(0.6);
        Frame.CornerRadius = layout.IsSpecial ? new CornerRadius(0) : new CornerRadius(10);
        Width = frameWidth + EffectiveShadowSide * 2;
        Height = EffectiveFrameTop + frameHeight + EffectiveShadowBottom;
        PreviewClip.Rect = new Rect(0, 0, frameWidth, frameHeight);
        Body.RenderTransformOrigin = new Point(0.5, AnchorYInPeg / Height);

        _renderedAssetId = shot.Asset?.Id;
        _renderedRevision = shot.ImageRevision;
        var asset = shot.Asset;
        BitmapSource? thumb = asset == null
            ? shot.GetFullImage()
            : asset.TryGetCachedThumbnail(thumbW, thumbH, layout.Crop, "peg");

        if (thumb == null && asset != null)
        {
            try
            {
                thumb = await asset.GetThumbnailAsync(thumbW, thumbH, layout.Crop, "peg", token);
            }
            catch (OperationCanceledException) { return; }
            if (token.IsCancellationRequested || asset != shot.Asset || _renderedRevision != shot.ImageRevision) return;
        }
        if (thumb == null) { _renderedRevision = -1; return; }
        Preview.Source = canPan ? null : thumb;
        Preview.Visibility = canPan ? Visibility.Collapsed : Visibility.Visible;
        PanSurface.Visibility = canPan ? Visibility.Visible : Visibility.Collapsed;
        PanSurface.Fill = PanSurface.OpacityMask = null;
        PanSurface.Clip = null;
        PanSurface.RadiusX = PanSurface.RadiusY = layout.IsSpecial ? 0 : 10;
        _pan = canPan ? new ThumbnailPan(PanSurface, thumb, layout, asset) : null;
        UpdatePanBadge();
    }

    /// <summary>
    /// 钉住状态/配色变化：只换夹子颜色。
    ///
    /// 相框本体**不再有任何边框和底色**——那圈 1px 半透明白边会在 125% 缩放下
    /// 渲染成约 1.5px 的浅色线，横贯照片顶部，看起来像"一条高光带"。
    /// 圆角裁剪已经把四角收进框内，不需要描边来界定边缘。
    /// </summary>
    private int _stackCount;
    private bool _lastPinnedVisual;
    private bool _hasPinnedVisual;
    private DispatcherTimer? _copiedTimer;
    internal MetalClipControl ClipElement => ClipControl;

    /// <summary>同步夹子状态与便笺色彩/内容（钉住用香槟金、图集用石墨灰数字夹，永不被绳子自动色覆盖）。</summary>
    public void RefreshPinned()
    {
        if (Shot.Kind == ShotKind.Image)
        {
            if (Shot.Asset is not null)
            {
                if (_renderedAssetId != Shot.Asset.Id || _renderedRevision != Shot.ImageRevision)
                    ApplyImageGeometry(Shot);
            }
            else if (Shot.Image is not null && !ReferenceEquals(_pan?.Image ?? Preview.Source, Shot.Image))
            {
                ApplyImageGeometry(Shot);
            }
        }
        else if (Shot.Kind == ShotKind.Text)
        {
            if (!string.Equals(NoteCard.ColorKey, Shot.NoteColorKey, StringComparison.OrdinalIgnoreCase))
                NoteCard.SetColor(Shot.NoteColorKey);
            NoteCard.SetContent(
                Shot.Text ?? string.Empty,
                _options.FontFamily,
                EffectiveNoteFontSize,
                _options.Bold ? FontWeights.Bold : FontWeights.Normal,
                _options.Italic ? FontStyles.Italic : FontStyles.Normal);
            HasPanPreview = NoteCard.IsOverflow;
        }

        ClipControl.RopeTone = _tone;
        var isPinnedVisual = Shot.Pinned && Shot.GroupId is null && _stackCount < 2;
        var targetTone = _stackCount >= 2
            ? MetalClipTone.StackedGraphite
            : isPinnedVisual
                ? MetalClipTone.PinnedGold
                : MetalClipTone.NormalSilver;

        var animate = _hasPinnedVisual && _lastPinnedVisual != isPinnedVisual && _stackCount < 2;
        ClipControl.SetToneAnimated(targetTone, animate);
        _lastPinnedVisual = isPinnedVisual;
        _hasPinnedVisual = true;
    }

    private Border? _cardPad, _clipPad;
    internal const double HitPad = 4;

    // Alpha 1 keeps the extra hit area reachable in a layered Windows window.
    private Border AddHitPad()
    {
        var pad = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        Body.Children.Insert(0, pad);
        return pad;
    }

    internal void SetStackCount(int count, bool collapsed)
    {
        _stackCount = Math.Max(0, count);
        ClipControl.StackCount = _stackCount;
        RefreshPinned();

        if (collapsed)
        {
            _cardPad ??= AddHitPad();
            _cardPad.Margin = new Thickness(0, EffectiveFrameTop - HitPad, 0, 0);
            _cardPad.Width = FrameBounds.Width + 2 * HitPad;
            _cardPad.Height = FrameBounds.Height + 2 * HitPad;
            _cardPad.Visibility = Visibility.Visible;
            if (count >= 2)
            {
                _clipPad ??= AddHitPad();
                _clipPad.Margin = new Thickness(0, EffectiveClipMarginTop - HitPad, 0, 0);
                _clipPad.Width = ClipControl.Width + 2 * HitPad;
                _clipPad.Height = ClipControl.Height + 2 * HitPad;
                _clipPad.Visibility = Visibility.Visible;
            }
        }
        if (!collapsed && _cardPad != null) _cardPad.Visibility = Visibility.Collapsed;
        if (count < 2 && _clipPad != null) _clipPad.Visibility = Visibility.Collapsed;
    }

    internal void PlayClipPinch(double peakDeg = 6.0, int durationMs = 155) =>
        ClipControl.PlayPinch(peakDeg, durationMs);

    internal bool StackContains(UIElement host, Point point)
    {
        var p = host.TranslatePoint(point, Body);
        var card = FrameBounds;
        card.Inflate(HitPad, HitPad);
        if (card.Contains(p)) return true;
        if (ClipControl.Visibility != Visibility.Visible) return false;
        var clip = new Rect((Width - ClipControl.Width) / 2, EffectiveClipMarginTop, ClipControl.Width, ClipControl.Height);
        clip.Inflate(HitPad, HitPad);
        return clip.Contains(p);
    }

    private void ShowCopiedFeedback()
    {
        CopiedBadge.Visibility = Visibility.Visible;
        if (UI.Apple.Motion.Reduced)
        {
            CopiedBadge.Opacity = 1;
        }
        else
        {
            CopiedBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, UI.Apple.Motion.Dur(120)));
        }

        _copiedTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1050) };
        _copiedTimer.Stop();
        _copiedTimer.Tick -= HideCopiedFeedback;
        _copiedTimer.Tick += HideCopiedFeedback;
        _copiedTimer.Start();
    }

    private void HideCopiedFeedback(object? sender, EventArgs e)
    {
        _copiedTimer?.Stop();
        if (UI.Apple.Motion.Reduced)
        {
            CopiedBadge.Opacity = 0;
            CopiedBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var fadeOut = new DoubleAnimation(1, 0, UI.Apple.Motion.Dur(180));
        fadeOut.Completed += (_, _) =>
        {
            CopiedBadge.BeginAnimation(OpacityProperty, null);
            CopiedBadge.Opacity = 0;
            CopiedBadge.Visibility = Visibility.Collapsed;
        };
        CopiedBadge.BeginAnimation(OpacityProperty, fadeOut);
    }

    // ---------------- 手势 ----------------

    // v1.2.6 悬停预览：进入 140 ms 放大到 1.035，离开 180 ms 回落（进入快、离开从容）。
    // 按下再乘 0.97 —— 反馈必须在按下当帧，不等抬起。
    private const double HoverScaleUp = 1.028;
    private const double PressScaleDown = 0.98;
    private const double HoverLiftDip = -2.0;
    private const int HoverInMs = 140;
    private const int HoverOutMs = 180;
    private const int PressMs = 90;

    private bool _hovered;
    private bool _pressDown;

    private void ApplyHoverScale(int ms)
    {
        var target = (_hovered ? HoverScaleUp : 1.0) * (_pressDown ? PressScaleDown : 1.0);
        var liftTarget = _hovered ? HoverLiftDip : 0.0;
        var anim = new DoubleAnimation(target, UI.Apple.Motion.Dur(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        var liftAnim = new DoubleAnimation(liftTarget, UI.Apple.Motion.Dur(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        HoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        HoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        HoverLift.BeginAnimation(TranslateTransform.YProperty, liftAnim);
        ClipControl.IsHovered = _hovered;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        BrowseAt(e);
        _hovered = true;
        ApplyHoverScale(HoverInMs);
        HoverStateChanged?.Invoke(this, true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        EndBrowse();
        _hovered = false;
        ApplyHoverScale(HoverOutMs);
        HoverStateChanged?.Invoke(this, false);
    }

    internal void ResetClickSequence()
    {
        if (_firstClickPeg?.TryGetTarget(out var first) == true && ReferenceEquals(first, this))
            _firstClickPeg = null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        bool samePeg = _firstClickPeg?.TryGetTarget(out var first) == true && ReferenceEquals(first, this);
        _firstClickPeg = null;
        EndBrowse();
        try
        {
            // 按住 Alt+单击 = 快速多选合并模式（松开 Alt 立刻合并）。
            // 使用 GetAsyncKeyState 兜底：条子为 WS_EX_NOACTIVATE 无焦点窗口，读物理键态最可靠。
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || Interop.NativeMethods.IsAltPressed())
            {
                CancelPress();
                AltSelectionToggleRequested?.Invoke(Shot.Id);
                e.Handled = true;
                return;
            }

            // v1.2.5：Ctrl+单击 = 切换多选。命中即消费，不进入拖拽或双击预览手势。
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                CancelPress();
                SelectionToggleRequested?.Invoke(Shot.Id);
                e.Handled = true;
                return;
            }

            // Shift 修饰键操作不触发普通双击预览。
            var hasModifiers = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)) != 0
                               || Interop.NativeMethods.IsAltPressed();

            if (e.ClickCount == 2 && samePeg && !hasModifiers)
            {
                CancelPress();
                QuickPreviewRequested?.Invoke(Shot.Id);
                e.Handled = true;
                return;
            }

            if (e.ClickCount == 1 && !hasModifiers) _firstClickPeg = new(this);
            _dragged = false;
            _pressPoint = e.GetPosition(this);
            _pressed = true;
            _pressDown = true;

            // 若 LineWindow 统一拖拽协调器已挂载，由协调器接管按压与方向仲裁（避免双状态冲突）
            if (DragPointerDownHandler is not null && DragPointerDownHandler(this, e))
            {
                _longPress.Start();
                e.Handled = true;
                return;
            }

            // 按下当帧就给反馈：80ms 轻微缩小至 98%
            SetDragPressedVisual(true);
            CaptureMouse();
            _longPress.Start();
        }
        catch (Exception ex)
        {
            Log.Error($"相框按下处理失败 shot={_shotId}", ex);
            CancelPress();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!SuppressHoverBrowse) BrowseAt(e);
        if (DragPointerMoveHandler is not null && DragPointerMoveHandler(this, e))
        {
            _longPress.Stop();
            e.Handled = true;
            return;
        }
        if (!_pressed) return;

        try
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                CancelPress();
                return;
            }

            var delta = e.GetPosition(this) - _pressPoint;

            // 往下拽：鼠标往下拉，相框跟着下坠一段（最多 PullMaxDistance）。
            // 这是"物理拽动"——相框被绳子牵着往下沉，而不是硬跟光标。
            ApplyPull(delta.Y);

            // 拖动时的"惯性倾斜"：相框顺着移动方向歪一点，像被拖拽的惯性带偏。
            ApplyDragTilt(delta.X);

            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            // 只有"往下拽够远"才真的拖出。横向甩动或轻微抖动不触发，
            // 否则轻点一下相框就会飞出去——这是往下拽这个交互的关键。
            if (delta.Y < PullReleaseDistance &&
                Math.Abs(delta.X) < PullReleaseDistance)
            {
                return;
            }

            ResetClickSequence();
            _dragged = true;
            CancelPress();

            // 按下期间 store 可能已经把它淘汰：按 id 重新取，取不到就安静作罢。
            if (!TryResolveShot(out var shot)) return;
            ClipControl.AnimateOpenTo(6.5, 110);
            try
            {
                var effects = ShotDragService.Drag(this, shot.Id, _store, allowTempFile: _allowTempFiles);
                if (effects != DragDropEffects.None) DraggedOut?.Invoke(shot.Id, effects);
            }
            finally
            {
                ClipControl.AnimateOpenTo(0, 140);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"拖出处理失败 shot={_shotId}", ex);
            CancelPress();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        try
        {
            if (DragPointerUpHandler is not null && DragPointerUpHandler(this, e))
            {
                _longPress.Stop();
                _pressed = false;
                _dragged = false;
                e.Handled = true;
                return;
            }


            _pressed = false;
            _dragged = false;
            if (_pressDown)
            {
                _pressDown = false;
                ApplyHoverScale(_hovered ? HoverInMs : HoverOutMs);
            }
            _longPress.Stop();
            ClearDragTilt();
            ReleaseMouseCapture();
            // 全局已彻底取消单击复制：单击不写入剪贴板、不打开预览，仅保留按压反馈与拖拽/双击预览。
        }
        catch (Exception ex)
        {
            Log.Error($"相框左键抬起处理失败 shot={_shotId}", ex);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        CancelPress();
        ShowMenu();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _longPress.Stop();
        if (!_dragged) _pressed = false;
    }

    private void OnLongPressTick(object? sender, EventArgs e)
    {
        _longPress.Stop();
        if (!_pressed) return;

        // 长按 = 菜单：吃掉这次按下，松手时不能再复制或拖。
        _pressed = false;
        ResetClickSequence();
        _dragged = true;
        ReleaseMouseCapture();
        ShowMenu();
    }

    private void CancelPress()
    {
        _longPress.Stop();
        _pressed = false;
        if (_pressDown)
        {
            _pressDown = false;
            ApplyHoverScale(_hovered ? HoverInMs : HoverOutMs);
        }
        ClearDragTilt();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    // ---------------- 菜单动作 ----------------

    /// <summary>单击按条目类型分发：图片复制位图，文本复制文本。</summary>
    private void CopyOrCopyText()
    {
        if (Shot.Kind == ShotKind.Text) CopyText();
        else CopyImage();
    }

    /// <summary>复制位图回剪贴板。</summary>
    private async void CopyImage()
    {
        if (!TryResolveShot(out var shot)) return;
        using var lease = shot.Asset?.AcquireUsageLock();
        var full = shot.Asset is { } resource ? await resource.GetFullImageAsync() : shot.GetFullImage();
        if (full is null) return;

        if (!ClipboardService.TrySetImage(full, out var error))
        {
            Log.Error($"复制失败 shot={shot.Id}: {error}");
            return;
        }

        Log.Info($"复制成功 shot={shot.Id} {full.PixelWidth}x{full.PixelHeight}");
        ShowCopiedFeedback();
    }

    /// <summary>复制便笺文本回剪贴板。</summary>
    private void CopyText()
    {
        if (!TryResolveShot(out var shot)) return;
        var text = shot.Text ?? string.Empty;

        if (!ClipboardService.TrySetText(text, out var error))
        {
            Log.Error($"复制文本失败 shot={shot.Id}: {error}");
            return;
        }

        Log.Info($"复制文本成功 shot={shot.Id} 长度={text.Length}");
        ShowCopiedFeedback();
    }

    /// <summary>双击文本便笺：只读窗口显示全文。</summary>
    private void OpenReadOnlyText()
    {
        if (!TryResolveShot(out var shot)) return;

        try
        {
            var text = shot.Text ?? string.Empty;
            UI.AssetViewer.Open((BitmapSource?)null, text);
            Log.Info($"展开便笺全文 shot={shot.Id} 长度={text.Length}");
        }
        catch (Exception ex)
        {
            Log.Error($"展开便笺失败 shot={shot.Id}", ex);
        }
    }

    private void OpenShot()
    {
        if (!TryResolveShot(out var shot)) return;

        // 文本便笺：双击展开读全文。
        if (shot.Kind == ShotKind.Text)
        {
            OpenReadOnlyText();
            return;
        }

        // 双击与右键菜单「打开」都走这里。「打开」用 shell 按文件路径调系统看图/默认编辑器，
        // 必须要一个物理文件；WriteTempFiles=false（设置里关了临时文件）时不落盘，
        // 就没有可打开的文件。统一在这里防住：不生文件、不崩，明确提示用户先去设置里启用。
        if (!_allowTempFiles)
        {
            if (shot.Asset is not null) UI.AssetViewer.Open(shot.Asset, null);
            else UI.AssetViewer.Open(shot.GetFullImage(), null);
            return;
        }

        try
        {
            using var lease = shot.Asset?.AcquireUsageLock();
            var path = shot.Asset?.GetOrCreateDragFile(true) ?? (shot.GetFullImage() is { } img ? ShotDragService.WriteTemp(img) : null);
            if (string.IsNullOrEmpty(path)) return;
            var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Log.Info($"打开截图 shot={shot.Id} path={path} 进程={process?.ProcessName ?? "(shell)"}");
        }
        catch (Exception ex)
        {
            Log.Error($"打开截图失败 shot={shot.Id}", ex);
        }
    }

    private async void SaveAs()
    {
        if (!TryResolveShot(out var shot)) return;

        // 文本便笺：存成 UTF-8 .txt。
        if (shot.Kind == ShotKind.Text)
        {
            SaveAsText();
            return;
        }

        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存截图",
                Filter = "PNG 图片|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"shot-{shot.CreatedAt:yyyyMMdd-HHmmss}.png"
            };

            var owner = Window.GetWindow(this);
            var accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (accepted != true) return;

            using var lease = shot.Asset?.AcquireUsageLock();
            var full = shot.Asset is { } resource ? await resource.GetFullImageAsync() : shot.GetFullImage();
            if (full is null) return;

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(full));
            using var file = File.Create(dialog.FileName);
            encoder.Save(file);
            Log.Info($"另存为成功 shot={shot.Id} path={dialog.FileName}");
        }
        catch (Exception ex)
        {
            Log.Error($"另存为失败 shot={shot.Id}", ex);
        }
    }

    /// <summary>便笺另存为 UTF-8 .txt（无 BOM）。</summary>
    private void SaveAsText()
    {
        if (!TryResolveShot(out var shot)) return;

        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存便笺",
                Filter = "文本文件|*.txt",
                DefaultExt = ".txt",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"note-{shot.CreatedAt:yyyyMMdd-HHmmss}.txt"
            };

            var owner = Window.GetWindow(this);
            var accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (accepted != true) return;

            // 用 UTF8Encoding(false) = 无 BOM。WPF 里默认 Encoding.UTF8 带 BOM，
            // 拖到记事本第一行会出现零宽字符；显式去掉。
            var utf8NoBom = new System.Text.UTF8Encoding(false);
            File.WriteAllText(dialog.FileName, shot.Text ?? string.Empty, utf8NoBom);
            Log.Info($"另存为便笺成功 shot={shot.Id} path={dialog.FileName}");
        }
        catch (Exception ex)
        {
            Log.Error($"另存为便笺失败 shot={shot.Id}", ex);
        }
    }

    private void RemoveShot()
    {
        if (!TryResolveShot(out _)) return;

        ClipControl.AnimateOpenTo(6.5, 100);
        if (UI.Apple.Motion.Reduced)
        {
            _store.Remove(_shotId);
            Log.Info($"从菜单移除截图 shot={_shotId}，可撤销={_store.CanUndo}");
            return;
        }

        var fade = new DoubleAnimation(1, 0, UI.Apple.Motion.Dur(130));
        fade.Completed += (_, _) =>
        {
            _store.Remove(_shotId);
            Log.Info($"从菜单移除截图 shot={_shotId}，可撤销={_store.CanUndo}");
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private void ShowMenu()
    {
        if (!TryResolveShot(out var shot)) return;

        try
        {
            if (StackMemberContextMenuHandler?.Invoke(this, shot.Id) == true)
                return;
            if (MultiSelectContextMenuHandler?.Invoke(this, shot.Id) == true)
                return;

            var menu = new ContextMenu
            {
                PlacementTarget = this,
                Placement = PlacementMode.MousePoint
            };

            var inValidGroup = shot.GroupId is { } memberGid && _store.IsGroupAlive(memberGid);
            if (inValidGroup)
            {
                var mPreview = new MenuItem { Header = "空格预览" };
                mPreview.Click += (_, _) => QuickPreviewRequested?.Invoke(shot.Id);
                menu.Items.Add(mPreview);

                var mCopy = new MenuItem { Header = shot.Kind == ShotKind.Text ? "复制文字" : "复制" };
                mCopy.Click += (_, _) => CopyOrCopyText();
                menu.Items.Add(mCopy);

                var mEdit = new MenuItem { Header = "编辑" };
                var editMode = shot.Kind == ShotKind.Text
                    ? Sillshot.Core.QuickPreview.PreviewInitialMode.NoteEdit
                    : Sillshot.Core.QuickPreview.PreviewInitialMode.ImageEdit;
                mEdit.Click += (_, _) => UnifiedEditRequested?.Invoke(shot.Id, editMode);
                menu.Items.Add(mEdit);

                var mSave = new MenuItem { Header = "另存为…" };
                mSave.Click += (_, _) => SaveAs();
                menu.Items.Add(mSave);

                if (shot.Kind == ShotKind.Text)
                {
                    var mColorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 2) };
                    foreach (var scheme in NotePalette.All)
                    {
                        var isCurrent = string.Equals(NotePalette.NormalizeKey(shot.NoteColorKey), scheme.Key, StringComparison.Ordinal);
                        var swatch = new Border
                        {
                            Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
                            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(scheme.BaseHex)),
                            BorderBrush = isCurrent
                                ? new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))
                                : new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
                            BorderThickness = new Thickness(isCurrent ? 2 : 1),
                            Margin = new Thickness(0, 0, 6, 0),
                            Cursor = Cursors.Hand,
                            ToolTip = scheme.DisplayName,
                        };
                        var key = scheme.Key;
                        swatch.MouseLeftButtonUp += (_, ev) =>
                        {
                            _store.SetNoteColor(shot.Id, key);
                            menu.IsOpen = false;
                            ev.Handled = true;
                        };
                        mColorRow.Children.Add(swatch);
                    }
                    menu.Items.Add(new MenuItem
                    {
                        Header = new StackPanel
                        {
                            Children =
                            {
                                new TextBlock { Text = "便笺颜色", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) },
                                mColorRow,
                            }
                        },
                        StaysOpenOnClick = true,
                    });
                }

                menu.Items.Add(new Separator());

                // 当前已经是封面的成员不重复提供「设为图集封面」
                if (shot.GroupOrder > 0)
                {
                    var gid = shot.GroupId!.Value;
                    var setCoverItem = new MenuItem { Header = "设为图集封面" };
                    setCoverItem.Click += (_, _) => _store.SetGroupCover(gid, shot.Id);
                    menu.Items.Add(setCoverItem);
                }

                if (GroupMenuRequested?.Invoke(shot.Id) is { } mGm)
                {
                    var detachItem = new MenuItem { Header = "从图集中取出" };
                    detachItem.Click += (_, _) => mGm.Run();
                    menu.Items.Add(detachItem);
                }

                var mSelect = new MenuItem { Header = _isSelected ? "取消多选" : "加入多选" };
                mSelect.Click += (_, _) => SelectionToggleRequested?.Invoke(Shot.Id);
                menu.Items.Add(mSelect);

                menu.Items.Add(new Separator());

                var mRemove = new MenuItem { Header = "移除" };
                mRemove.Click += (_, _) => RemoveShot();
                menu.Items.Add(mRemove);

                LineMenu.Show(this, menu);
                return;
            }

            // ---- v1.2.5 叠放入口（选择集 ≥2 时置顶，规划 2.2）----
            // LineWindow 持有选择集：有有效叠放动作就给高亮首项；
            // 混杂类型时给禁用说明项（可见比隐藏更具解释性）。
            var stackAction = StackMenuRequested?.Invoke(shot.Id);
            if (stackAction is { } sa)
            {
                var stackItem = new MenuItem { Header = sa.Header, FontWeight = FontWeights.SemiBold };
                stackItem.Click += (_, _) => sa.Run();
                menu.Items.Add(stackItem);
            }
            else if (StackSelectionCount?.Invoke() is { } count && count >= 2)
            {
                var disabled = new MenuItem
                {
                    Header = "图片与便笺不能混叠",
                    IsEnabled = false,
                };
                menu.Items.Add(disabled);
            }

            // ---- v1.2.6 组内成员：从组中取出（P1-2 的菜单入口）----
            // 与「拖出组」同一个存储语义（DetachMember），剩 1 张自动解散，
            // 所以两条路径不会出现"菜单拆了但组还在"和"拖出拆了但组不在"的分叉。
            if (GroupMenuRequested?.Invoke(shot.Id) is { } gm)
            {
                var groupItem = new MenuItem { Header = gm.Header };
                groupItem.Click += (_, _) => gm.Run();
                menu.Items.Add(groupItem);
            }

            // ---- v1.2.5 多选段（菜单首组）----
            if (_isSelected)
            {
                var unselectItem = new MenuItem { Header = "取消多选" };
                unselectItem.Click += (_, _) => SelectionToggleRequested?.Invoke(Shot.Id);
                menu.Items.Add(unselectItem);
            }
            else
            {
                var selectItem = new MenuItem { Header = "加入多选" };
                selectItem.Click += (_, _) => SelectionToggleRequested?.Invoke(Shot.Id);
                menu.Items.Add(selectItem);
            }
            menu.Items.Add(new Separator());

            // 统一快速预览 + 显式复制（取消默认复制后保留右键复制入口）
            var previewItem = new MenuItem { Header = "快速预览 (Space)" };
            previewItem.Click += (_, _) => QuickPreviewRequested?.Invoke(shot.Id);
            menu.Items.Add(previewItem);

            var copyItem = new MenuItem { Header = shot.Kind == ShotKind.Text ? "复制文字" : "复制图片" };
            copyItem.Click += (_, _) => CopyOrCopyText();
            menu.Items.Add(copyItem);
            menu.Items.Add(new Separator());

            var pinItem = new MenuItem { Header = shot.Pinned ? "取消钉住" : "钉住" };
            pinItem.Click += (_, _) => TogglePinned();

            // 编辑标注（图片）/ 编辑文字（便笺）：统一进入 QuickPreviewWindow 原地编辑，不弹独立编辑窗。
            if (shot.Kind == ShotKind.Image)
            {
                var editItem = new MenuItem { Header = "编辑标注…" };
                editItem.Click += (_, _) => UnifiedEditRequested?.Invoke(shot.Id, Sillshot.Core.QuickPreview.PreviewInitialMode.ImageEdit);
                menu.Items.Add(editItem);
                menu.Items.Add(new Separator());
            }
            else if (shot.Kind == ShotKind.Text)
            {
                var editTextItem = new MenuItem { Header = "编辑文字…" };
                editTextItem.Click += (_, _) => UnifiedEditRequested?.Invoke(shot.Id, Sillshot.Core.QuickPreview.PreviewInitialMode.NoteEdit);
                menu.Items.Add(editTextItem);

                var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 2) };
                foreach (var scheme in NotePalette.All)
                {
                    var isCurrent = string.Equals(NotePalette.NormalizeKey(shot.NoteColorKey), scheme.Key, StringComparison.Ordinal);
                    var swatch = new Border
                    {
                        Width = 18,
                        Height = 18,
                        CornerRadius = new CornerRadius(9),
                        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(scheme.BaseHex)),
                        BorderBrush = isCurrent
                            ? new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))
                            : new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
                        BorderThickness = new Thickness(isCurrent ? 2 : 1),
                        Margin = new Thickness(0, 0, 6, 0),
                        Cursor = Cursors.Hand,
                        ToolTip = scheme.DisplayName,
                    };
                    var key = scheme.Key;
                    swatch.MouseLeftButtonUp += (_, ev) =>
                    {
                        _store.SetNoteColor(shot.Id, key);
                        menu.IsOpen = false;
                        ev.Handled = true;
                    };
                    colorRow.Children.Add(swatch);
                }

                var colorItem = new MenuItem
                {
                    Header = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = "便笺颜色", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) },
                            colorRow,
                        }
                    },
                    StaysOpenOnClick = true,
                };
                menu.Items.Add(colorItem);
                menu.Items.Add(new Separator());
            }

            var openItem = new MenuItem { Header = "打开" };
            openItem.Click += (_, _) => OpenShot();

            var saveItem = new MenuItem { Header = "另存为…" };
            saveItem.Click += (_, _) => SaveAs();

            var removeItem = new MenuItem { Header = "移除" };
            removeItem.Click += (_, _) => RemoveShot();

            menu.Items.Add(pinItem);
            menu.Items.Add(openItem);
            menu.Items.Add(saveItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(removeItem);
            LineMenu.Show(this, menu);
        }
        catch (Exception ex)
        {
            Log.Error($"打开截图菜单失败 shot={shot.Id}", ex);
        }
    }

    public static event Action<BitmapSource, BitmapSource>? EditedSink;
    public static event Action<BitmapSource, Guid?>? EditedAssetSink;
    public static event Action? EditorClosed;

    /// <summary>显式关联的历史记录便笺同步回调（仅在 Shot.LinkedHistoryId 存在时由统一编辑中心调用）。</summary>
    public static Action<Guid, string>? LinkedHistoryTextUpdater { get; set; }

    internal static void NotifyEditedAsset(BitmapSource edited, BitmapSource? source, Guid? sourceAssetId)
    {
        if (source is not null) EditedSink?.Invoke(edited, source);
        EditedAssetSink?.Invoke(edited, sourceAssetId);
        EditorClosed?.Invoke();
    }

    /// <summary>
    /// 编辑后是否覆盖绳上原图（v1.0，来自 <see cref="Core.AppSettings.OverwriteOnEdit"/>）。
    ///
    /// 静态的理由同上：设置对所有相框统一生效。
    /// 默认 true 保持升级前的行为。
    /// </summary>
    public static bool OverwriteOnEdit { get; set; } = true;

    private void TogglePinned()
    {
        if (!TryResolveShot(out var shot)) return;

        // 先算目标值再写 store：SetPinned 会原地改 shot.Pinned，事后再取反就写反了。
        var target = !shot.Pinned;
        _store.SetPinned(shot.Id, target);
        Log.Info($"切换钉住 shot={shot.Id} pinned={target}");
    }

    /// <summary>
    /// 手势真正执行时再按 id 取一次：store 会淘汰/撤销，PegView 实例还会被复用，
    /// 只有 id 是稳定的。
    /// </summary>
    private bool TryResolveShot(out Shot shot)
    {
        var current = _store.Shots.FirstOrDefault(s => s.Id == _shotId);
        if (current is null)
        {
            shot = Shot;
            Log.Debug($"手势忽略：shot={_shotId} 已不在架上");
            return false;
        }

        shot = current;
        return true;
    }

    // ---------------- 动画/尺寸 ----------------

    // The fade reveals a neutral backing rather than a white overlay.
    private ThumbnailPan? _pan;
    private bool _showBadge = true;
    private double _coveredTop;
    internal bool IsBrowsing => _pan?.IsBrowsing == true || NoteCard.IsBrowsing;
    internal bool HasPanPreview { get; private set; }

    private void UpdatePanBadge()
    {
        PanBadge.Visibility = _showBadge && _pan?.IsSpecial == true ? Visibility.Visible : Visibility.Collapsed;
        SizePill.Visibility = _showBadge && _pan?.IsSpecial != true ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void BrowseAt(MouseEventArgs e)
    {
        if (!_showBadge || e.LeftButton != MouseButtonState.Released) return;
        if (Shot.Kind == ShotKind.Text)
        {
            var nw = NoteCard.ActualWidth > 0 ? NoteCard.ActualWidth : NoteCard.Width;
            var nh = NoteCard.ActualHeight > 0 ? NoteCard.ActualHeight : NoteCard.Height;
            var np = e.GetPosition(NoteCard);
            if (np.X < 0 || np.Y < 0 || np.X > nw || np.Y > nh)
            {
                NoteCard.OnPointerLeave();
            }
            else
            {
                if (_coveredTop > 0)
                    np.Y = Math.Max(0, np.Y - _coveredTop) * nh / Math.Max(1, nh - _coveredTop);
                NoteCard.OnPointerMove(np);
                if (NoteCard.IsBrowsing && !_settled) RequestAnimation();
            }
            return;
        }
        if (_pan == null) return;
        var p = e.GetPosition(Frame);
        if (p.X < 0 || p.Y < 0 || p.X > Frame.Width || p.Y > Frame.Height) _pan.Leave();
        else
        {
            // Map just the exposed strip of an expanded card onto its full range.
            if (_coveredTop > 0)
                p.Y = Math.Max(0, p.Y - _coveredTop) * Frame.Height / Math.Max(1, Frame.Height - _coveredTop);
            _pan.Move(p);
        }
    }
    internal void EndBrowse()
    {
        _pan?.Leave();
        NoteCard.OnPointerLeave();
    }

    /// <summary>
    /// 实到手的相框高度上限：设置里的值，再夹进条子高度预算（顶 18 + 底 24 之外的部分）。
    /// 百分比填到 90/100 时相框会长出条子总高、被窗口裁掉，这里兜底而不是让 UI 去截。
    /// </summary>
    private double EffectiveMaxFrameHeight =>
        Math.Clamp(Math.Round(_options.MaxFrameHeight * ScreenScale), 36, MaxFrameHeightBudget * ScreenScale);

    /// <summary>
    /// 新截图落下：像真衣服挂在绳上那样，来回晃几下再停。
    ///
    /// 用真实单摆凑出手感：
    /// - 起始摆角约 -24°（rad≈-0.42，够明显，让人看见"它被挂上去了"）
    /// - 再 Kkick 一点角速度（rad/s），抵消"从静止释放会先往一边走"的单调回落，
    ///   带上"被挂上时甩了一下"的惯性
    /// 目标平衡就是 0（绳在中间）。每帧由 LineWindow 的 ticker 推进，直到振幅进入静止阈值。
    /// </summary>
    public void PlayDrop()
    {
        _dragged = false;
        _pullSpring.JumpTo(0);
        Pull.Y = 0;

        // 起手给一个"被挂歪"的角度 + 一个小角速度，两个一起才有衣服那种惯性。
        _pendulum.SetState(-DropStartRadians, _pendulum.Omega + DropKickRadiansPerSec);

        // 立刻写进视觉：否则第一帧会先直着出现，再跳到起始角；夹子轻张合呼应挂入动作。
        Sway.Angle = _pendulum.Theta * 180 / Math.PI;
        UpdateShadowFromSway(_pendulum.Theta * 180 / Math.PI);
        ClipControl.PlayPinch(6.5, 160);
        _settled = false;
    }

    public void Nudge(double velocity) => _pendulum.Kick(velocity);

    /// <summary>
    /// 条子从屏顶滑下来时，让相框轻轻晃一下（方向由调用方交错给定）。
    /// 幅度很小（RevealStartRadians），只做"被绳子带动"的余韵，不喧宾夺主。
    /// </summary>
    public void PlayRevealSway(int direction)
    {
        _pendulum.SetState(direction * RevealStartRadians, direction * RevealKickRadiansPerSec);
        Sway.Angle = _pendulum.Theta * 180 / Math.PI;
        UpdateShadowFromSway(Sway.Angle);
        _settled = false;
        AnimationNeeded?.Invoke();
    }

    /// <summary>
    /// 立刻停在当前摆角归零、清掉角速度（不跑动画）。
    /// 条子收起时调用：那之后没人看它晃，继续积分只是白烧 CPU；
    /// 再次展开时由 PlayRevealSway 重新加载，所以不需要保留状态。
    /// </summary>
    public void FreezeSway()
    {
        _pan?.Reset();
        NoteCard.ResetPan();
        ClipControl.StopAnimations();
        _pendulum.SetState(0, 0);
        _pullSpring.JumpTo(0);
        Pull.Y = 0;
        Sway.Angle = 0;
        UpdateShadowFromSway(0);
        _settled = true;
    }

    /// <summary>
    /// 推进一帧：摆动（真实单摆）+ 下拽（弹簧）都算，再把值写进视觉。
    /// 返回 true 表示两个都已停稳（LineWindow 的 ticker 靠这个判断何时可以停）。
    /// </summary>
    public bool StepSway(double dt)
    {
        var swaySettled = IsBrowsing
            ? SwayHost.SettleForPreview(_pendulum, dt)
            : _pendulum.Step(dt);
        var pullSettled = _pullSpring.Step(dt);

        // 滚动期摆动处理（v1.2.6 改写）：早先是"每帧乘 0.80 硬衰减到 0"，
        // 结果是滚动时整排相框僵直不动，像被钉住——把"手里被推走"的感觉一起抹掉了。
        // 现在改成：抑制期摆角 = 滚动倾角 ScrollTilt（由 LineWindow 按滚动速度给出，
        // 上限 ±6°），单摆状态照常快衰减，等滚动停下再把倾角交还给单摆。
        if (_suppressSway)
        {
            var theta = _pendulum.Theta * 0.80;
            var omega = _pendulum.Omega * 0.80;
            if (Math.Abs(theta) < 1e-4) theta = 0;
            if (Math.Abs(omega) < 1e-4) omega = 0;
            _pendulum.SetState(theta, omega);
        }

        var swayDeg = _suppressSway && !IsBrowsing ? ScrollTilt : _pendulum.Theta * 180 / Math.PI;
        Sway.Angle = swayDeg;
        Pull.Y = _pullSpring.Value;
        UpdateShadowFromSway(swayDeg);

        _settled = swaySettled && pullSettled &&
                   (!_suppressSway || (Math.Abs(ScrollTilt) < 0.01 && _pendulum.Theta == 0));
        return _settled;
    }

    /// <summary>
    /// 滚动期倾角（度，正 = 顺时针）。由 <see cref="LineWindow"/> 每次滚动写入，
    /// 抑制解除时会被当作单摆初值交还，所以视觉上不会有跳变。
    /// </summary>
    public double ScrollTilt { get; set; }

    /// <summary>
    /// 滚动进行中时置 true：抑制相框摆动，避免横向位移与 pendulum 互相搅乱。
    /// 由 <see cref="LineWindow"/> 在滚动开始/停止时切换。
    /// </summary>
    public bool SuppressSway
    {
        get => _suppressSway;
        set
        {
            if (_suppressSway == value) return;
            // v1.2.6：解除抑制时把当前滚动倾角当单摆初值交还。
            // 少了这一步，±6° 会在一帧内跳回单摆的自然角，看起来像"弹了一下"。
            if (!value) _pendulum.SetState(ScrollTilt * Math.PI / 180, 0);
            _suppressSway = value;
            if (!value) RequestAnimation();   // 解除抑制后让 ticker 继续推进自然回摆
        }
    }

    private bool _suppressSway;

    /// <summary>摆动静止判定的只读快照，供 LineWindow 布局时参考。</summary>
    /// <summary>是否在叠放组内（使用轻盈阴影，避免多张叠放时阴影堆成灰框并被硬裁切）。</summary>
    private bool _isStackedMember;

    /// <summary>由 StackPeg 控制：叠放成员改用轻盈阴影，非顶张隐藏夹子。</summary>
    internal void SetStackedMemberStyle(bool stacked, bool showClip, bool expanded = false, double coveredTop = 0)
    {
        _isStackedMember = stacked;
        _coveredTop = coveredTop;
        if (stacked && expanded)
        {
            // The upper part may be covered by the preceding card.
            _selectionBadge.VerticalAlignment = VerticalAlignment.Bottom;
            _selectionBadge.HorizontalAlignment = HorizontalAlignment.Left;
            var frame = FrameBounds;
            _selectionBadge.Margin = new Thickness(frame.Left + 5, 0, 0, Math.Max(0, Height - frame.Bottom) + 5);
        }
        _showBadge = !stacked || expanded || showClip;
        _pan?.Reset();
        UpdatePanBadge();
        ClipControl.Visibility = showClip ? Visibility.Visible : Visibility.Collapsed;
        if (stacked)
        {
            FrameShadow.BlurRadius = 10;
            FrameShadow.ShadowDepth = 3;
            FrameShadow.Opacity = 0.14;
            NoteCard.PaperShadow.BlurRadius = 10;
            NoteCard.PaperShadow.ShadowDepth = 3;
            NoteCard.PaperShadow.Opacity = 0.14;
        }
    }

    public bool IsSettled => _settled;

    /// <summary>
    /// 需要推进动画时通知宿主（LineWindow）启动 ticker。
    /// 拖动下拽/松手回弹发生在条子静止之后，此时 ticker 已停，没人推进弹簧；
    /// 没有这个回调，相框会卡在下坠位置不动。
    /// </summary>
    public event Action? AnimationNeeded;

    private void RequestAnimation()
    {
        _settled = false;
        AnimationNeeded?.Invoke();
    }

    /// <summary>
    /// 阴影跟着"摆动 + 下拽"走：
    /// - 摆动：相框往哪边荡，影子朝反方向偏、越荡越糊
    /// - 下拽：越往下沉，影子越散、越淡（像离桌面越来越远）
    ///
    /// 真做投影分离相位得渲染渐变，这里只调 DropShadowEffect 的三个参数，
    /// 成本为零，视觉上足够让相框"离屏幕有距离"。
    /// </summary>
    private void UpdateShadowFromSway(double angle)
    {
        var ratio = Math.Clamp(Math.Abs(angle) / MaxSwayAngle, 0.0, 1.0);
        var pullRatio = Math.Clamp(_pullSpring.Value / PullMaxDistance, 0.0, 1.0);

        // 影子方向：相框往左荡（angle<0）时影子偏右，反之偏左。偏摆幅度拉大到 22°。
        FrameShadow.Direction = angle < 0 ? 270 + 22 * ratio : 270 - 22 * ratio;

        // 深度/模糊/浓度：摆动是主项，下拽再叠一层"沉下去"的感觉。
        if (_isStackedMember)
        {
            FrameShadow.ShadowDepth = 3 + 6 * ratio + 4 * pullRatio;
            FrameShadow.BlurRadius = 10 + 8 * ratio + 6 * pullRatio;
            FrameShadow.Opacity = 0.16 + 0.08 * ratio - 0.06 * pullRatio;
        }
        else
        {
            FrameShadow.ShadowDepth = 5 + 16 * ratio + 8 * pullRatio;
            FrameShadow.BlurRadius = 22 + 26 * ratio + 18 * pullRatio;
            FrameShadow.Opacity = 0.42 + 0.18 * ratio - 0.20 * pullRatio;
        }

        // 便笺纸张同步阴影。
        NoteCard.PaperShadow.Direction = FrameShadow.Direction;
        NoteCard.PaperShadow.ShadowDepth = FrameShadow.ShadowDepth;
        NoteCard.PaperShadow.BlurRadius = FrameShadow.BlurRadius;
        NoteCard.PaperShadow.Opacity = Math.Min(0.32, FrameShadow.Opacity);
    }

    /// <summary>
    /// 往下拽：鼠标下移 → 相框跟着下沉，但有上限、有滞后感。
    ///
    /// 只跟向下（deltaY &gt; 0）；往上推不动它，因为衣服挂绳上不会被往上顶。
    /// 下坠量按 0.55 折算：光标走 100px、相框沉 55px，比硬跟更有"被绳子牵住"的感觉。
    /// </summary>
    private void ApplyPull(double offsetY)
    {
        if (offsetY <= 0)
        {
            // 往上/没动：让弹簧把相框拉回绳子位置
            _pullSpring.Target = 0;
            return;
        }

        // 跟得更实（0.78）：原来 0.55 太"粘"，看不出是在被拽。
        var target = Math.Min(offsetY * 0.78, PullMaxDistance);
        _pullSpring.Target = target;
        RequestAnimation();
    }

    /// <summary>
    /// 按压拖动时把相框顺着水平位移方向掰一点（最大 8°），松手/取消时弹回。
    /// 配合下拽一起用：往下拽时相框略微前倾，像被手指捏着往下拉。
    /// </summary>
    private void ApplyDragTilt(double offsetX)
    {
        const double maxTiltDeg = 8.0;
        const double fullTiltAtPx = 40.0;

        var normalized = Math.Clamp(offsetX / fullTiltAtPx, -1.0, 1.0);
        Sway.Angle = -normalized * maxTiltDeg;   // 往右拖 → 相框顺时针歪
        UpdateShadowFromSway(Sway.Angle);
    }

    /// <summary>松手/取消：下拽交给弹簧回弹，不是瞬间归位（摆动是真实单摆，自身会回到平衡 0）。</summary>
    private void ReleasePullAndTilt()
    {
        _pullSpring.Target = 0;
        RequestAnimation();
    }

    private void ClearDragTilt() => ReleasePullAndTilt();

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
