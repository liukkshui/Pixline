using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.UI.Apple;

namespace Sillshot.Line;

/// <summary>
/// 叠放组视图（v1.2.6：继承物理摆动 / 展开一到底 / 展开态单张可操作）。
///
/// 状态机：
///   Collapsed（三张牌叠） ──单击牌身──▶ Expanded（纵向展开，能放多少显示多少，最多 12 张）
///      ▲                                      │ 单击顶卡 / 点组内空白 / 绳收起 / 滚出屏
///      └──────────── 收拢 120ms ────── Collapsing
///
/// ⚠ 为什么基类是 <see cref="Border"/> 而不是 ContentControl：
///   ContentControl 的**默认模板里没有 Border**，它不绘制 Background 属性——
///   WPF 的命中测试只看"实际绘制出来的东西"，所以
///   `ContentControl { Background = Brushes.Transparent }` 在空白区**完全不参与命中**，
///   而组内成员 PegView 又全部 IsHitTestVisible=false（手势归组统一接）。
///   两边一叠加 → 整块牌面没有任何可命中像素 → 左键/右键全部石沉大海。
///   Border 会真正绘制自己的 Background，透明色也照样占位，天然可命中。
///
/// ⚠ v1.2.6 的两处结构性变化：
///   1. 成员在展开态恢复 IsHitTestVisible —— 单张拖出/双击编辑复用 PegView 原生手势，
///      组只接管"成员之外"的点击（收起）。
///   2. 展开高度按屏幕可用高计算可见张数，而不是固定 2–6 —— 解决"铺到一半停住"。
/// </summary>
public sealed class StackPeg : Border
{
    private const double CollapseAnimMs = 120;

    // 扑克牌叠（收起态）：每层错位与微旋转。
    private const double LayerOffsetX = 6;
    private const double LayerOffsetY = 5;
    private const double LayerTilt = 1.2;

    /// <summary>展开态纵向步距系数：相框高 × 0.55（相邻两牌之间露出绳段）。</summary>
    public const double ExpandStepRatio = 0.55;

    /// <summary>展开时最多铺开这么多张（再多就翻页）。屏幕放得下才更多。</summary>
    public const int MaxExpandVisible = 12;

    private readonly ShotStore _store;
    private readonly PegOptions _options;
    private readonly List<Guid> _memberIds;
    private readonly ExpandViewport _viewport;

    private readonly Grid _root = new();
    private readonly List<PegView> _pegs = new();
    private readonly Border _previewCard = new();
    private readonly TextBlock _previewText = new();
    private readonly Border _collapseStrip = new();

    // v1.2.6 摆动：组按真实单摆积分，参数随成员数缩放。
    private readonly RotateTransform _swayTransform = new() { Angle = 0 };
    private SwayHost _sway = new(2);

    // v1.2.6 P1-3 收起态悬停：整体轻放大 + 顶牌上抬。
    // 为什么不用 LayoutTransform：它会触发布局重排，绳上其他相框会跟着抖一下；
    // RenderTransform 只影响绘制与命中，代价接近 0。
    private readonly ScaleTransform _hoverScale = new(1, 1);
    private readonly TranslateTransform _hoverLift = new(0, 0);
    private bool _hovered;

    public StackState State { get; private set; } = StackState.Collapsed;

    public enum StackState { Collapsed, Expanded, Collapsing }

    public bool IsExpanded => State == StackState.Expanded;

    public int MemberCount => _memberIds.Count;

    public int ExpandOffset => _viewport.Offset;

    public int HiddenBelow => _viewport.HiddenBelow;

    /// <summary>组内命中所需的最小成员数（<see cref="ShotStore.IsGroupAlive"/> 用 ≥2）。</summary>
    public int ExpandVisibleCount => _viewport.VisibleCount;

    public ShotKind Kind => ResolveShot(_memberIds[0])?.Kind ?? ShotKind.Image;

    /// <summary>展开/收拢/滚轮翻页/摆动需要绳层把 ticker 拉起来。</summary>
    public event Action? AnimationNeeded;

    /// <summary>状态或尺寸变化后需要绳层重排挂载位。</summary>
    public event Action? LayoutInvalidated;

    /// <summary>收起态下拽 → 请求整组拖出。</summary>
    public event Action<Guid>? StackDragRequested;

    /// <summary>
    /// 展开态某个成员被拖出并落成文件（groupId, shotId）。外层据此把它从组里摘掉，
    /// 剩余成员上移补齐；摘到只剩 1 张时组自动解散。
    /// </summary>
    public event Action<Guid, Guid>? MemberDetached;

    /// <summary>成员右键「从组中取出这一张」等组菜单委托，透传给组内每个 PegView。</summary>
    private Func<Guid, (string Header, Action Run)?>? _groupMenuRequested;
    public Func<Guid, (string Header, Action Run)?>? GroupMenuRequested
    {
        get => _groupMenuRequested;
        set
        {
            _groupMenuRequested = value;
            foreach (var peg in _pegs) peg.GroupMenuRequested = value;
        }
    }

    private LineTone _tone = LineTone.Light;
    public LineTone Tone
    {
        get => _tone;
        set
        {
            _tone = value;
            foreach (var peg in _pegs) peg.Tone = value;
        }
    }

    private void OnMemberAnimationNeeded() => AnimationNeeded?.Invoke();

    /// <summary>本组的 store 侧 id（RebuildPegs 建组时写入）。</summary>
    public Guid? GroupId { get; internal set; }

    /// <summary>挂载中心 X（DIP）：LayoutPegs 每次排布时回填，横向滚动位移按它重算。</summary>
    public double MountCenterX { get; set; }

    internal double ScreenScale => Math.Clamp(_options.ScreenScale, 0.66, 1.08);
    private double EffLayerOffsetX => Math.Round(LayerOffsetX * ScreenScale, 1);
    private double EffLayerOffsetY => Math.Round(LayerOffsetY * ScreenScale, 1);
    internal double AnchorYInStack => _pegs.FirstOrDefault()?.AnchorYInPeg ?? Math.Round(16.0 * (0.32 + 0.68 * ScreenScale), 1);

    /// <summary>紧凑视觉命中矩形（剔除左右透明阴影留边与底部多余空白）。</summary>
    internal DipRect GetVisualHitRect(double canvasLeft, double canvasTop)
    {
        if (_pegs.Count == 0)
        {
            var w = ActualWidth > 0 ? ActualWidth : Width;
            var h = ActualHeight > 0 ? ActualHeight : Height;
            return new DipRect(canvasLeft, canvasTop, w, h);
        }

        if (State == StackState.Expanded)
        {
            var minX = double.MaxValue;
            var minY = double.MaxValue;
            var maxX = double.MinValue;
            var maxY = double.MinValue;
            foreach (var peg in _pegs)
            {
                if (peg.Visibility != Visibility.Visible) continue;
                var px = (Width - peg.Width) / 2.0 + peg.Margin.Left;
                var py = peg.Margin.Top;
                var r = peg.GetVisualHitRect(canvasLeft + px, canvasTop + py);
                minX = Math.Min(minX, r.Left);
                minY = Math.Min(minY, r.Top);
                maxX = Math.Max(maxX, r.Right);
                maxY = Math.Max(maxY, r.Bottom);
            }
            if (minX < maxX && minY < maxY)
            {
                if (_previewCard.Visibility == Visibility.Visible) maxY += 26;
                return new DipRect(minX, minY, maxX - minX, maxY - minY);
            }
        }

        var topPeg = _pegs[0];
        var baseLeft = canvasLeft + (Width - topPeg.Width) / 2.0;
        var baseRect = topPeg.GetVisualHitRect(baseLeft, canvasTop);
        var extraLayers = Math.Clamp(_pegs.Count - 1, 0, 2);
        return new DipRect(
            baseRect.Left,
            baseRect.Top,
            baseRect.Width + EffLayerOffsetX * extraLayers,
            baseRect.Height + EffLayerOffsetY * extraLayers);
    }

    public StackPeg(ShotStore store, IReadOnlyList<Guid> memberIds, PegOptions options)
    {
        _store = store;
        _options = options;
        _memberIds = memberIds.ToList();
        _viewport = new ExpandViewport(StackExpandLimit.Clamp(options.StackExpandVisibleMax));

        // Border 会真正绘制它 → 整块矩形可命中。这是上一版"点不动"的根因修复点。
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        SnapsToDevicePixels = true;
        Focusable = false;
        Cursor = Cursors.Hand;
        ClipToBounds = false;
        RenderTransform = new TransformGroup
        {
            // 顺序要紧：先缩放再旋转，缩放中心才不会把摆动的旋转中心一起搬走。
            // 注意别设 RenderTransformOrigin——它会把各子变换的 Center 再叠一遍，
            // 摆动中心由 _swayTransform.CenterX/Y 单独负责。
            Children = { _hoverScale, _swayTransform },
        };

        BuildCollapsedVisual();
        BuildCollapseStrip();
        Child = _root;
        _root.RenderTransform = _hoverLift;

        RebuildMembers();
    }

    // ---------------- 收起态外观 ----------------

    private void BuildCollapsedVisual()
    {
        _previewCard.CornerRadius = new CornerRadius(6);
        _previewCard.Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x22));
        _previewCard.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        _previewCard.BorderThickness = new Thickness(1);
        _previewCard.Padding = new Thickness(8, 3, 8, 3);
        _previewCard.HorizontalAlignment = HorizontalAlignment.Center;
        _previewCard.VerticalAlignment = VerticalAlignment.Bottom;
        _previewCard.Margin = new Thickness(0, 0, 0, 2);
        _previewCard.Visibility = Visibility.Collapsed;
        _previewCard.IsHitTestVisible = false;
        _previewText.Foreground = Brushes.White;
        _previewText.FontSize = 11;
        _previewText.Text = string.Empty;
        _previewCard.Child = _previewText;
    }

    /// <summary>
    /// 展开态"点顶卡收起"的命中层：盖在第一张牌的夹子区（高 = FrameTop），
    /// Background 透明但仍然占位，所以点夹子 = 收起；牌身仍归成员自己。
    /// </summary>
    private void BuildCollapseStrip()
    {
        _collapseStrip.Height = PegView.ClipHeight + 2*PegView.HitPad;
        _collapseStrip.Width = 14 + 2*PegView.HitPad;
        _collapseStrip.Margin = new Thickness(0,PegView.ClipTop-PegView.HitPad,0,0);
        _collapseStrip.Background = Brushes.Transparent;
        _collapseStrip.HorizontalAlignment = HorizontalAlignment.Center;
        _collapseStrip.VerticalAlignment = VerticalAlignment.Top;
        _collapseStrip.Visibility = Visibility.Collapsed;
        _collapseStrip.Cursor = Cursors.Hand;
        _collapseStrip.ToolTip = "点这里收起叠放";
        _collapseStrip.MouseLeftButtonUp += (_, e) =>
        {
            if (State == StackState.Expanded) Collapse();
            e.Handled = true;
        };
        _collapseStrip.MouseRightButtonUp += (_, e) =>
        {
            ShowStackMenu();
            e.Handled = true;
        };
    }

    private Shot? ResolveShot(Guid id) => _store.Shots.FirstOrDefault(s => s.Id == id);

    /// <summary>按 store 现状重建成员相框；失效 id 剔除。</summary>
    private void RebuildMembers()
    {
        foreach (var peg in _pegs)
        {
            peg.DraggedOut -= OnMemberDraggedOut;
            peg.AnimationNeeded -= OnMemberAnimationNeeded;
            _root.Children.Remove(peg);
        }
        _pegs.Clear();

        for (var i = _memberIds.Count - 1; i >= 0; i--)
        {
            var shot = ResolveShot(_memberIds[i]);
            if (shot is null)
            {
                _memberIds.RemoveAt(i);
                continue;
            }
            // 收起态手势归组（整块牌面统一接）；展开态恢复命中，单张操作交给 PegView 自己。
            // allowTempFiles: true —— 展开态拖出单张是"真正落成文件"，没有临时文件就落不进文件夹。
            var peg = new PegView(shot, _store, allowTempFiles: true, _options)
            {
                IsHitTestVisible = State == StackState.Expanded,
                Tone = _tone,
                GroupMenuRequested = _groupMenuRequested,
            };
            // Only the group swings on arrival. Clear the member's latent drop
            // angle before its first mouse release wakes the physics ticker.
            peg.FreezeSway();
            _pegs.Insert(0, peg);
            peg.DraggedOut += OnMemberDraggedOut;
            peg.AnimationNeeded += OnMemberAnimationNeeded;
            _root.Children.Add(peg);
        }

        // 徽章与预览牌永远压在最上层（成员是后加的，会盖住先加的元素）。
        if (!_root.Children.Contains(_previewCard)) _root.Children.Add(_previewCard);
        if (!_root.Children.Contains(_collapseStrip)) _root.Children.Add(_collapseStrip);
        Panel.SetZIndex(_previewCard, 901);
        Panel.SetZIndex(_collapseStrip, 950);

        // 成员数变了，单摆参数要跟着变（组越厚摆得越慢、幅度越小）。
        _sway = new SwayHost(_memberIds.Count);
        _swayTransform.Angle = 0;

        _viewport.SetLength(_memberIds.Count);
        if (State == StackState.Expanded) LayoutExpanded();
        else LayoutCollapsed();
    }

    /// <summary>外部通知成员列表变化（组内淘汰/编辑换图）。</summary>
    internal void RefreshMembers(IReadOnlyList<Guid> memberIds)
    {
        _memberIds.Clear();
        _memberIds.AddRange(memberIds);
        RebuildMembers();
    }

    /// <summary>成员被拖出且落点接收了数据：交给外层摘组（本类不直接改 store，避免双份状态）。</summary>
    private void OnMemberDraggedOut(Guid shotId, DragDropEffects effects)
    {
        if (GroupId is not { } gid) return;
        if (!_memberIds.Contains(shotId)) return;
        Log.Info($"成员拖出 group={gid} shot={shotId} effects={effects}");
        MemberDetached?.Invoke(gid, shotId);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hit)
    {
        if (IsExpanded) return base.HitTestCore(hit);
        // Translate through the live lift, rotation and layer transforms.
        for (int i=0; i<Math.Min(3,_pegs.Count); i++)
        {
            var peg = _pegs[i];
            if (peg.Visibility == Visibility.Visible && peg.StackContains(this,hit.HitPoint))
                return new PointHitTestResult(this,hit.HitPoint);
        }
        return null;
    }

    /// <summary>收起态布局：最多三张可见，顶层完整、底下两层右下错位 + 微旋转。</summary>
    private void LayoutCollapsed()
    {
        if (_pegs.Count == 0)
        {
            Width = Math.Round(PegView.MaxFrameWidth * ScreenScale) + Math.Round(PegView.ShadowSide * ScreenScale) * 2;
            Height = Math.Round((PegView.FrameTop + 88 + PegView.ShadowBottom) * ScreenScale);
            UpdateSwayOrigin();
            return;
        }

        Width = _pegs.Max(p => p.Width);
        Height = _pegs.Take(3).Max(p => p.Height) + EffLayerOffsetY * 2 + Math.Round(PegView.ShadowBottom * ScreenScale);

        for (var i = 0; i < _pegs.Count; i++)
        {
            var peg = _pegs[i];
            peg.Visibility = i < 3 ? Visibility.Visible : Visibility.Collapsed;

            var dx = EffLayerOffsetX * i;
            var dy = EffLayerOffsetY * i;
            var tilt = (i - 1) * LayerTilt;   // 顶 0°，中 +1.2°，底 −1.2°

            peg.HorizontalAlignment = HorizontalAlignment.Center;
            peg.VerticalAlignment = VerticalAlignment.Top;
            peg.Margin = new Thickness(dx, dy, 0, 0);
            peg.SetStackedMemberStyle(stacked: true, showClip: i == 0);
            if (i < 3) peg.SetStackCount(i == 0 ? _memberIds.Count : 0, true);
            Panel.SetZIndex(peg, _pegs.Count - i);
            peg.RenderTransform = new RotateTransform
            {
                Angle = tilt,
                CenterX = peg.Width / 2,
                CenterY = peg.AnchorYInPeg,
            };
            ClearAnimations(peg);
        }

        _previewCard.Visibility = Visibility.Collapsed;
        _collapseStrip.Visibility = Visibility.Collapsed;
        UpdateSwayOrigin();
    }

    /// <summary>清掉成员身上的动画残留（透明度/位移），恢复常态。</summary>
    private static void ClearAnimations(PegView peg)
    {
        peg.BeginAnimation(OpacityProperty, null);
        peg.Opacity = 1;
        if (peg.RenderTransform is TranslateTransform tf)
        {
            tf.BeginAnimation(TranslateTransform.YProperty, null);
            tf.Y = 0;
        }
    }

    /// <summary>旋转圆心对准顶层那张牌的夹子（转起来像绕夹子摆，而不是绕牌中心）。</summary>
    private void UpdateSwayOrigin()
    {
        var w = Width > 0 ? Width : ActualWidth;
        var anchorY = AnchorYInStack;
        _swayTransform.CenterX = w / 2;
        _swayTransform.CenterY = anchorY;
        // 悬停缩放绕整组中心：绕夹子放大会让下半截往右下方跑，看着像在挪位。
        _hoverScale.CenterX = w / 2;
        _hoverScale.CenterY = ActualHeight > 0 ? ActualHeight / 2 : anchorY;
    }

    // ---------------- 收起态悬停（v1.2.6 P1-3） ----------------

    /// <summary>
    /// 收起的一摞在绳上只有一张牌大，用户看不出"这儿还压着 5 张"。
    /// 指针进来给两个小动作：整组放大 2.5%（140ms）、顶牌上抬 3dip（160ms）。
    /// 展开态不整体放大——成员各自已有 1.03 的悬停反馈，组再放大会让整块跳一下。
    /// </summary>
    private void ApplyHover(bool on)
    {
        if (_hovered == on && !_pressed) return;
        _hovered = on;

        if (on && State != StackState.Collapsed) return;

        var scale = on ? (_pressed ? .98 : 1.025) : 1.0;
        var ms = on ? 140 : 180;
        BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, scale, ms);
        BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, scale, ms);
        BeginAnim(_hoverLift, TranslateTransform.YProperty, on ? -3.0 : 0.0, 160);
    }

    private static void BeginAnim(Animatable target, DependencyProperty prop, double to, int ms)
    {
        target.BeginAnimation(prop, new DoubleAnimation(to, Motion.Dur(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        });
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (_pressed && !PhysicalLeftButtonDown) FinishPress();
        ApplyHover(true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (State == StackState.Collapsed) _pegs.FirstOrDefault()?.EndBrowse();
        ApplyHover(false);
    }

    // ---------------- 摆动（v1.2.6） ----------------

    /// <summary>组是否已经停稳（绳层据此决定 ticker 能不能停）。</summary>
    public bool IsSettled => _sway.IsSettled && _swayTransform.Angle == 0 && _pegs.All(p => p.IsSettled);

    /// <summary>当前摆角（度），供自检与日志。</summary>
    public double SwayAngle => _swayTransform.Angle;

    /// <summary>推进一帧。展开态不摆（一摞摊开的纸不会整体晃），按指数衰减收向 0；同时推进成员回正。</summary>
    public bool StepSway(double dt)
    {
        var browsing = State == StackState.Collapsed
            ? _pegs.Count > 0 && _pegs[0].IsBrowsing
            : _pegs.Any(p => p.IsBrowsing);
        var settled = browsing ? _sway.StepPreview(dt)
                               : _sway.Step(dt, allowed: State != StackState.Expanded);
        _swayTransform.Angle = _sway.Angle;
        foreach (var peg in _pegs)
        {
            if (!peg.IsSettled && !peg.StepSway(dt)) settled = false;
        }
        return settled;
    }

    /// <summary>挂上新图时给一个起手角（与 PegView.PlayDrop 同源）。</summary>
    public void PlayDrop()
    {
        _sway.Drop();
        _swayTransform.Angle = _sway.Angle;
        AnimationNeeded?.Invoke();
    }

    /// <summary>补一脚角速度：展开开场、收起落位、整组拖出回弹。</summary>
    public void Nudge(double velocity)
    {
        _sway.Nudge(velocity);
        AnimationNeeded?.Invoke();
    }

    /// <summary>隐藏/冻结时立刻归零，别再白烧积分。</summary>
    public void FreezeSway()
    {
        _sway.Reset();
        _swayTransform.Angle = 0;
        foreach (var peg in _pegs) peg.FreezeSway();
    }

    // ---------------- 展开 / 收起 ----------------

    /// <summary>
    /// 展开：按屏幕可用高度算能放几张，全部铺开（不再固定 4 张翻页）。
    /// 只有张数多到屏幕放不下时才保留翻页——这时预览牌显示还有几张。
    /// </summary>
    public void Expand()
    {
        if (State == StackState.Expanded || _memberIds.Count == 0) return;

        _pressed = false;
        ApplyHover(false);
        State = StackState.Expanded;
        FitViewportToScreen();
        _viewport.Reset();

        SetMembersHitTest(true);
        _collapseStrip.Visibility = Visibility.Visible;

        // 顺序：先按展开态把尺寸/边距/可见性摆好（此时不动 RenderTransform），
        // 再起 stagger 动画——反了会被随后的布局重置掐死。
        LayoutExpanded();
        _pegs.FirstOrDefault()?.PlayClipPinch(5.5, 150);
        PlayExpandAnimation();

        UpdatePreviewCard();

        Log.Debug($"叠放展开 group={GroupId} n={_memberIds.Count} visible={_viewport.Count} " +
                  $"hidden={_viewport.HiddenBelow} size={Width:0.#}x{Height:0.#}");

        AnimationNeeded?.Invoke();
        LayoutInvalidated?.Invoke();
    }

    /// <summary>收起。instant=true 时（绳收起/截图隐藏）不播动画、不留残影。</summary>
    public void Collapse(bool instant = false)
    {
        if (State == StackState.Collapsed) return;

        // 记录展开态各可见牌的当前纵向位置，供收起动画从原位顺滑折回。
        Dictionary<PegView, double>? prevExpandedTop = null;
        if (!instant && State == StackState.Expanded)
        {
            prevExpandedTop = new Dictionary<PegView, double>();
            for (var i = 0; i < _pegs.Count; i++)
            {
                var p = _pegs[i];
                if (p.Visibility == Visibility.Visible) prevExpandedTop[p] = p.Margin.Top;
            }
        }

        State = instant ? StackState.Collapsed : StackState.Collapsing;
        _viewport.Reset();

        SetMembersHitTest(false);
        _collapseStrip.Visibility = Visibility.Collapsed;
        LayoutCollapsed();

        if (instant)
        {
            State = StackState.Collapsed;
            FreezeSway();
        }
        else
        {
            if (prevExpandedTop is not null) PlayCollapseAnimation(prevExpandedTop);

            // Collapsing 只是"动画期"的标记：不再吞输入（点进来立刻落定并继续处理），
            // 定时器只负责在没有后续交互时把状态落定。
            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(210),
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (State == StackState.Collapsing) State = StackState.Collapsed;
            };
            timer.Start();
            Nudge(0.22);   // 落位轻摆
        }

        Log.Debug($"叠放收起 group={GroupId} instant={instant}");
        LayoutInvalidated?.Invoke();
    }

    /// <summary>绳收起时冻结：展开态直接折叠，并清掉一切动画残留。</summary>
    public void Freeze()
    {
        FinishPress();
        if (State != StackState.Collapsed) Collapse(instant: true);
        foreach (var peg in _pegs) ClearAnimations(peg);
        FreezeSway();
    }

    /// <summary>展开态成员恢复命中：单张拖出、双击编辑、单击复制都由 PegView 自己处理。</summary>
    private void SetMembersHitTest(bool hit)
    {
        foreach (var peg in _pegs) peg.IsHitTestVisible = hit;
    }

    /// <summary>
    /// 把滚动倾角同步给成员（v1.2.6）。展开态时成员就在绳带里，
    /// 整排滚动它们也得跟普通相框一起偏，否则展开中的那摞会"钉住不动"。
    /// </summary>
    internal void SetScrollTilt(double degrees)
    {
        foreach (var peg in _pegs) peg.ScrollTilt = degrees;
    }

    /// <summary>滚动期把成员也纳入摆动抑制（与普通相框同一条时序）。</summary>
    internal void SuppressMembersSway(bool suppress)
    {
        foreach (var peg in _pegs) peg.SuppressSway = suppress;
    }

    /// <summary>
    /// 用屏幕可用高度反推"能铺几张"：一到底优先，用户设置只作为下限。
    /// 可用高 = 工作区高 − 组顶端位置（组挂着往下长，超出屏就看不到了）。
    /// </summary>
    private void FitViewportToScreen()
    {
        var userMax = StackExpandLimit.Clamp(_options.StackExpandVisibleMax);
        var step = ExpandStep();
        if (step <= 0) { _viewport.VisibleCount = userMax; return; }

        var top = Canvas.GetTop(this);
        if (double.IsNaN(top) || top < 0) top = 0;
        // 使用当前所在显示器的真实逻辑高度（而非主屏 WorkArea），并将展开上限控制在屏幕高度 62% 内。
        var screenH = _parentWindow?.Geometry.DipHeight ?? _options.ScreenDipHeight;
        if (double.IsNaN(screenH) || screenH <= 0) screenH = SystemParameters.WorkArea.Height;
        var avail = Math.Max(140, screenH * 0.62 - top);
        var fixedH = (_pegs.FirstOrDefault()?.EffectiveFrameTop ?? PegView.FrameTop * ScreenScale)
                     + TopFrameHeight()
                     + Math.Round(PegView.ShadowBottom * ScreenScale) + 28;

        var fit = (int)Math.Floor(Math.Max(0, avail - fixedH) / step) + 1;
        var take = Math.Clamp(Math.Min(userMax, Math.Max(2, fit)), 2, MaxExpandVisible);

        // VisibleCount 变了要先 SetLength 重算 offset 上限。
        _viewport.VisibleCount = take;
        _viewport.SetLength(_memberIds.Count);

        if (take != userMax)
        {
            Log.Debug($"叠放可见张数 group={GroupId} user={userMax} fit={fit} take={take} avail={avail:0}");
        }
    }

    /// <summary>展开态布局：窗口内成员纵向错位排布。</summary>
    private void LayoutExpanded()
    {
        var windowCount = _viewport.Count;
        var maxW = _pegs.Count > 0 ? _pegs.Max(p => p.Width) : Math.Round(PegView.MaxFrameWidth * ScreenScale);
        var step = ExpandStep();

        Width = maxW + Math.Round(PegView.ShadowSide * ScreenScale) * 2;
        var maxBottom = 0.0;

        for (var i = 0; i < _pegs.Count; i++)
        {
            var peg = _pegs[i];
            var inWindow = i >= _viewport.Offset && i < _viewport.Offset + windowCount;
            if (!inWindow)
            {
                peg.Visibility = Visibility.Collapsed;
                continue;
            }

            peg.Visibility = Visibility.Visible;
            peg.HorizontalAlignment = HorizontalAlignment.Center;
            peg.VerticalAlignment = VerticalAlignment.Top;
            var row = i - _viewport.Offset;
            var topY = row * step;
            peg.Margin = new Thickness(0, topY, 0, 0);
            double covered = row == 0 ? 0 : Math.Max(0,_pegs[i-1].FrameBounds.Height-step);
            peg.SetStackedMemberStyle(stacked: true, showClip: row == 0, expanded: true, coveredTop: covered);
            peg.SetStackCount(0, false);
            Panel.SetZIndex(peg, _pegs.Count - row);

            var bottom = topY + peg.Height;
            if (bottom > maxBottom) maxBottom = bottom;
        }

        Height = Math.Max(PegView.FrameTop + TopFrameHeight() + PegView.ShadowBottom, maxBottom)
                 + (_viewport.HiddenBelow > 0 ? 30 : 0);

        UpdateSwayOrigin();
        UpdatePreviewCard();
    }

    private void UpdatePreviewCard()
    {
        _previewCard.Visibility = _viewport.HiddenBelow > 0 ? Visibility.Visible : Visibility.Collapsed;
        _previewText.Text = $"{_viewport.Offset + 1}–{_viewport.Offset + _viewport.Count} / {_memberIds.Count} 张";
        _previewText.ToolTip = "滚轮翻看 · 单击顶部收起";
    }

    private double ExpandStep()
    {
        var step = Math.Max(12,TopFrameHeight()*ExpandStepRatio);
        // A short top shot must not cover a lower card's badge when expanded.
        if (_pegs.Any(p => p.HasPanPreview))
            step = Math.Max(step,_pegs.Max(p => p.FrameBounds.Height)*ExpandStepRatio);
        return step;
    }

    private double TopFrameHeight()
    {
        if (_pegs.Count == 0) return 88;
        var peg = _pegs[0];
        return peg.Shot.Kind == ShotKind.Text ? peg.EffectiveNoteHeight : peg.FrameBounds.Height;
    }

    /// <summary>
    /// 展开动画：每张牌从收起态的真实叠放位置与微倾角顺滑抽拉展开到各自槽位。
    /// 先写入初始变换再起延迟动画，彻底消除 BeginTime 延迟期间闪现到终点的跳动；
    /// 保持 Opacity = 1，不触发分层窗口透明穿透。
    /// </summary>
    private void PlayExpandAnimation(int wheelDelta = 0)
    {
        var step = ExpandStep();
        var ease = new System.Windows.Media.Animation.QuarticEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
        };

        for (var i = 0; i < _pegs.Count; i++)
        {
            var peg = _pegs[i];
            if (peg.Visibility != Visibility.Visible) continue;
            var row = i - _viewport.Offset;
            if (row < 0) continue;

            peg.Opacity = 1;

            double startX, startY, startAngle, startScale;
            int durMs;
            int delayMs;

            if (wheelDelta != 0)
            {
                // 展开态纵向滚轮翻页：沿滚动方向顺滑挪动一格，不重播顶部发牌。
                startX = 0;
                startY = wheelDelta > 0 ? -step * 0.85 : step * 0.85;
                startAngle = 0;
                startScale = 1.0;
                durMs = 190;
                delayMs = 0;
            }
            else
            {
                // 从收起态真实位置（最多前 3 层错位 + 微旋转）自然抽出展开。
                var collapsedLayer = Math.Min(row, 2);
                var collapsedX = EffLayerOffsetX * collapsedLayer;
                var collapsedY = EffLayerOffsetY * collapsedLayer;
                var expandedY = row * step;

                startX = collapsedX;
                startY = collapsedY - expandedY;
                startAngle = row == 0 ? 0 : (collapsedLayer - 1) * LayerTilt;
                startScale = row == 0 ? 1.0 : 0.96;
                durMs = 260;
                delayMs = Math.Min(row, 6) * 20;
            }

            var scale = new ScaleTransform(startScale, startScale, peg.Width / 2, PegView.ClipTop + PegView.ClipHeight / 2);
            var rotate = new RotateTransform(startAngle, peg.Width / 2, PegView.ClipTop + PegView.ClipHeight / 2);
            var translate = new TranslateTransform(startX, startY);
            peg.RenderTransform = new TransformGroup { Children = { scale, rotate, translate } };

            if (row == 0 && wheelDelta == 0) continue; // 顶牌原位不动，下面各牌从它背后抽出

            var dur = Sillshot.UI.Apple.Motion.Dur(durMs);
            var delay = TimeSpan.FromMilliseconds(delayMs);

            translate.BeginAnimation(TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(startY, 0, dur)
                { EasingFunction = ease, BeginTime = delay });

            if (Math.Abs(startX) > 0.1)
            {
                translate.BeginAnimation(TranslateTransform.XProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(startX, 0, dur)
                    { EasingFunction = ease, BeginTime = delay });
            }
            if (Math.Abs(startAngle) > 0.05)
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(startAngle, 0, dur)
                    { EasingFunction = ease, BeginTime = delay });
            }
            if (Math.Abs(startScale - 1.0) > 0.001)
            {
                var grow = new System.Windows.Media.Animation.DoubleAnimation(startScale, 1.0, dur)
                { EasingFunction = ease, BeginTime = delay };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            }
        }
    }

    /// <summary>收起动画：前 3 张留在扑克牌叠里的卡片从展开原位顺滑折回叠放位。</summary>
    private void PlayCollapseAnimation(Dictionary<PegView, double> prevExpandedTop)
    {
        var dur = Sillshot.UI.Apple.Motion.Dur(200);
        var ease = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
        };

        for (var i = 0; i < Math.Min(_pegs.Count, 3); i++)
        {
            var peg = _pegs[i];
            if (!prevExpandedTop.TryGetValue(peg, out var oldTop)) continue;

            var targetX = EffLayerOffsetX * i;
            var targetY = EffLayerOffsetY * i;
            var targetTilt = (i - 1) * LayerTilt;

            var fromX = -targetX;
            var fromY = oldTop - targetY;
            if (Math.Abs(fromY) < 1 && Math.Abs(fromX) < 1) continue;

            var rotate = new RotateTransform(0, peg.Width / 2, PegView.ClipTop + PegView.ClipHeight / 2);
            var translate = new TranslateTransform(fromX, fromY);
            peg.RenderTransform = new TransformGroup { Children = { rotate, translate } };

            translate.BeginAnimation(TranslateTransform.XProperty,
                new System.Windows.Media.Animation.DoubleAnimation(fromX, 0, dur) { EasingFunction = ease });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, targetTilt, dur) { EasingFunction = ease });
        }
    }

    // ---------------- 滚轮纵向预览 ----------------

    /// <summary>
    /// 展开态滚轮：正增量=上滚=看更早（上方），负增量=下滚=看下方藏起的。
    /// 返回 true 表示窗口动过；到顶/到底返回 false，绳层据此冒泡为横向翻页。
    /// </summary>
    public bool TurnExpandWheel(int delta)
    {
        if (State != StackState.Expanded) return false;
        var moved = _viewport.ScrollBy(delta > 0 ? -1 : 1);
        if (moved)
        {
            LayoutExpanded();
            PlayExpandAnimation(wheelDelta: delta);
            Log.Debug($"叠放纵向预览 group={GroupId} offset={_viewport.Offset}/{_memberIds.Count} " +
                      $"hiddenBelow={_viewport.HiddenBelow}");
        }
        return moved;
    }

    /// <summary>展开态命中测试（窗口 DIP 坐标）。</summary>
    public bool HitTestExpand(double dipX, double dipY)
    {
        if (State != StackState.Expanded) return false;
        var rect = new Rect(Canvas.GetLeft(this), Canvas.GetTop(this),
                            ActualWidth > 0 ? ActualWidth : Width,
                            ActualHeight > 0 ? ActualHeight : Height);
        return rect.Contains(dipX, dipY);
    }

    private LineWindow? _parentWindow;

    internal void AttachTo(LineWindow owner) => _parentWindow = owner;

    // ---------------- 输入 ----------------

    private Point _pressPoint;
    private bool _pressed, _moved;
    private const double ClickSlop = 6;

    private void FinishPress()
    {
        if (!_pressed) return;
        _pressed = false;
        var scale = _hovered ? 1.025 : 1;
        BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, scale, 110);
        BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, scale, 110);
        BeginAnim(_hoverLift, TranslateTransform.YProperty, RestLift, 120);
    }

    private const int VkLButton = 0x01;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// 左键此刻是否真的按在物理键上。
    /// 不用 <see cref="MouseEventArgs.LeftButton"/>：条子是非激活的分层窗口，鼠标移动事件
    /// 有时由系统重派，读到的按钮状态会短暂显示为 Released，把按下态误清掉 → 单击展开丢失。
    /// 物理键状态不经过 WPF 的事件缓存，判断稳定。
    /// </summary>
    private static bool PhysicalLeftButtonDown => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
    private bool _dragged;
    private bool _topPulled;
    private long _pressAt;

    /// <summary>下拽触发整组拖出的判定距离。</summary>
    private const double StackDragReleaseDistance = 40;

    /// <summary>上提抽走顶牌（视觉最上层那张）的判定距离。比下拽略小：抽出是轻动作。</summary>
    private const double TopPullDistance = 36;

    /// <summary>按下到抬起的最大间隔：超过这个时间的一次抬起不再算作单击。</summary>
    private const long StackClickMaxHoldMs = 900;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (State == StackState.Collapsed) _pegs.FirstOrDefault()?.EndBrowse();

        // Collapsing 不吞输入：立刻落定成收起态，然后按正常收起态流程继续走
        // （旧版在这里 return，导致收起动画期内的点击全部丢失）。
        if (State == StackState.Collapsing) State = StackState.Collapsed;

        Log.Debug($"stack 按下 group={GroupId} state={State} size={ActualWidth:0.#}x{ActualHeight:0.#}");

        if (State == StackState.Expanded)
        {
            // 展开态：成员已恢复命中，能走到这里说明点的是組内空白或预览牌 → 收起。
            // v1.2.6：成员自己吃掉的点击不能连带收起整组（修复"点一张照片整摞收起来"）。
            if (!ReferenceEquals(e.OriginalSource,_collapseStrip) && !IsMemberSource(e.OriginalSource))
            {
                Collapse();
                Log.Debug($"叠放收起(点空白) group={GroupId}");
            }
            e.Handled = true;
            return;
        }

        // 收起态：只记下按下的起点，抬起时再判定是"单击展开"还是"下拽拖出"。
        // 这里刻意**不做鼠标捕获**：条子是非激活的分层窗口，捕获随时会被系统或别的元素抢走，
        // 一旦抢走按下状态就会作废，单击（展开）跟着丢。而单击根本不需要捕获——
        // 只有"鼠标已经离开元素还能收到抬起"才需要，那种场景是拖出，由移动阈值单独判。
        _pressPoint = e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this);
        _moved = false;
        BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, .98, 75);
        BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, .98, 75);
        _pressed = true;
        _dragged = false;
        _topPulled = false;
        _pressAt = Environment.TickCount64;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (State == StackState.Collapsed && !_pressed) _pegs.FirstOrDefault()?.BrowseAt(e);
        if (!_pressed || State != StackState.Collapsed) return;

        // 按键已经不在了（抬起事件没落到这里）→ 这次按下作废，别让它影响下一次。
        if (!PhysicalLeftButtonDown)
        {
            FinishPress();
            return;
        }

        var delta = e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this) - _pressPoint;
        if (delta.LengthSquared > ClickSlop * ClickSlop) _moved = true;

        // 往上提够远 → 抽走视觉最上层那张（v1.2.6 P1-4）。
        // 与下拽整摞是同一套手势的另一半：往下是"整摞一起拿"，往上是"只抽一张"。
        // 走 MemberDetached 那条既有链路（外层去 store 摘成员），不在这里改 store。
        if (delta.Y <= -TopPullDistance)
        {
            FinishPress();
            _dragged = false;
            _topPulled = true;
            BeginAnim(_hoverLift, TranslateTransform.YProperty, RestLift, 90);
            OnMemberDraggedOut(TopMemberId, DragDropEffects.Move);
            e.Handled = true;
            return;
        }

        // 上提过程里整摞轻轻跟手，给出"再往上就抽出来"的预兆；
        // 跟手要先把动画时钟摘掉，否则依赖属性被动画压住，本地赋值不生效。
        if (!_topPulled && delta.Y < 0)
        {
            _hoverLift.BeginAnimation(TranslateTransform.YProperty, null);
            _hoverLift.Y = Math.Max(delta.Y * 0.5, -TopPullDistance * 0.55);
        }

        if (Math.Abs(delta.Y) < StackDragReleaseDistance) return;

        // 往下拽够远 → 整组拖出（收起态语义：整摞一起拿）。
        FinishPress();
        _dragged = true;
        if (GroupId is { } gid) StackDragRequested?.Invoke(gid);
        e.Handled = true;
    }

    /// <summary>视觉最上层那张（GroupOrder = 0，ZIndex 最高）。上提抽牌抽的就是它。</summary>
    private Guid TopMemberId => _memberIds.Count > 0 ? _memberIds[0] : Guid.Empty;

    /// <summary>没有手势在手时，整组该停的位置（悬停时抬起 3dip）。</summary>
    private double RestLift => _hovered ? -3.0 : 0.0;

    /// <summary>
    /// 事件源是否落在某个成员 PegView 的子树内。
    /// 展开态成员要点自己那一下（复制/拖出/双击预览），组不能顺手把整摞收起来。
    /// </summary>
    private bool IsMemberSource(object? source)
    {
        if (source is not DependencyObject d) return false;
        foreach (var peg in _pegs)
        {
            if (ReferenceEquals(d, peg)) return true;
            if (d is Visual v && peg.IsAncestorOf(v)) return true;
        }
        return false;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        var wasPressed = _pressed;
        var wasDragged = _dragged;
        var wasTopPulled = _topPulled;
        var held = Environment.TickCount64 - _pressAt;
        FinishPress();
        _dragged = false;
        _topPulled = false;

        // 上提没到阈值就松手：整摞滑回原位，别停在半截。
        if (wasTopPulled || Math.Abs(_hoverLift.Y - RestLift) > 0.5)
            BeginAnim(_hoverLift, TranslateTransform.YProperty, RestLift, 140);

        // 按住没拽、且抬起紧跟按下 = 单击：收起态 → 展开。
        if (wasPressed && !_moved && !wasDragged && !wasTopPulled
            && (e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this) - _pressPoint).LengthSquared <= ClickSlop*ClickSlop
            && State == StackState.Collapsed && held <= StackClickMaxHoldMs)
        {
            Expand();
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Log.Debug($"stack 右键 group={GroupId} state={State}");
        ShowStackMenu();
        e.Handled = true;
    }

    // ---------------- 叠组右键菜单 ----------------

    private void ShowStackMenu()
    {
        if (GroupId is not { } gid || !_store.IsGroupAlive(gid)) return;

        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        var isText = Kind == ShotKind.Text;

        var expandItem = new MenuItem { Header = State == StackState.Expanded ? "收起叠放" : "展开叠放" };
        expandItem.Click += (_, _) =>
        {
            if (State == StackState.Expanded) Collapse();
            else Expand();
        };
        menu.Items.Add(expandItem);
        menu.Items.Add(new Separator());

        var saveItem = new MenuItem { Header = "全部另存为…" };
        saveItem.Click += (_, _) => SaveAll(gid);
        menu.Items.Add(saveItem);

        var copyItem = new MenuItem { Header = isText ? "复制全部文字" : "复制全部图片" };
        copyItem.Click += (_, _) => CopyAll(gid);
        menu.Items.Add(copyItem);

        var saveTopItem = new MenuItem { Header = isText ? "复制顶张文字" : "复制顶张图片" };
        saveTopItem.Click += (_, _) => CopyTop(gid);
        menu.Items.Add(saveTopItem);

        menu.Items.Add(new Separator());

        var unstackItem = new MenuItem { Header = "拆开叠放" };
        unstackItem.Click += (_, _) =>
        {
            _store.Unstack(gid);
            Log.Info($"拆开叠放 group={gid}");
        };
        menu.Items.Add(unstackItem);

        var removeItem = new MenuItem { Header = "移除整组" };
        removeItem.Click += (_, _) =>
        {
            if (_store.RemoveGroup(gid)) Log.Info($"移除整组 group={gid}（可撤销）");
        };
        menu.Items.Add(removeItem);

        LineMenu.Show(this, menu);
    }

    /// <summary>复制顶张（展开态快速取第一张，不必先拖出来）。</summary>
    private async void CopyTop(Guid gid)
    {
        var members = _store.GetGroup(gid);
        if (members.Count == 0) return;
        var top = members[0];

        if (top.Kind == ShotKind.Text)
        {
            if (Sillshot.Services.ClipboardService.TrySetText(top.Text ?? string.Empty, out var err))
                Log.Info($"复制顶张文字 group={gid}");
            else Log.Error($"复制顶张文字失败 group={gid}: {err}");
            return;
        }

        using var lease = top.Asset?.AcquireUsageLock();
        var topImage = top.Asset is { } asset ? await asset.GetFullImageAsync() : top.GetFullImage();
        if (topImage is null) return;
        if (Sillshot.Services.ClipboardService.TrySetImage(topImage, out var error))
            Log.Info($"复制顶张图片 group={gid}");
        else Log.Error($"复制顶张图片失败 group={gid}: {error}");
    }

    private async void SaveAll(Guid gid)
    {
        var members = _store.GetGroup(gid);
        if (members.Count == 0) return;

        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选一个文件夹，整组逐张保存",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        var n = 0;
        foreach (var shot in members)
        {
            try
            {
                if (shot.Kind == ShotKind.Text)
                {
                    var path = System.IO.Path.Combine(dialog.SelectedPath,
                        $"note-{shot.CreatedAt:yyyyMMdd-HHmmss}-{++n}.txt");
                    System.IO.File.WriteAllText(path, shot.Text ?? string.Empty,
                        new System.Text.UTF8Encoding(false));
                }
                else
                {
                    using var lease = shot.Asset?.AcquireUsageLock();
                    var full = shot.Asset is { } asset ? await asset.GetFullImageAsync() : shot.GetFullImage();
                    if (full is null) continue;
                    var path = System.IO.Path.Combine(dialog.SelectedPath,
                        $"shot-{shot.CreatedAt:yyyyMMdd-HHmmss}-{++n}.png");
                    await System.Threading.Tasks.Task.Run(() =>
                    {
                        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(full));
                        using var fs = System.IO.File.Create(path);
                        encoder.Save(fs);
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Error($"全部另存为失败 shot={shot.Id}", ex);
            }
        }
        Log.Info($"全部另存完成 group={gid} n={n} dir={dialog.SelectedPath}");
    }

    private async void CopyAll(Guid gid)
    {
        var members = _store.GetGroup(gid);
        if (members.Count == 0) return;

        var isText = members[0].Kind == ShotKind.Text;
        if (isText)
        {
            var joined = string.Join("\r\n", members.Select(m => m.Text ?? string.Empty));
            if (Sillshot.Services.ClipboardService.TrySetText(joined, out var err))
                Log.Info($"复制全部文字 group={gid} n={members.Count}");
            else Log.Error($"复制全部文字失败 group={gid}: {err}");
            return;
        }

        // 图片组：剪贴板一次只装得下一张位图 —— 放顶图，组内其余靠"整组拖出"落文件。
        var top = members.FirstOrDefault(m => m.Kind == ShotKind.Image);
        if (top is null) return;
        using var lease = top.Asset?.AcquireUsageLock();
        var topImage = top.Asset is { } asset ? await asset.GetFullImageAsync() : top.GetFullImage();
        if (topImage is null) return;

        if (Sillshot.Services.ClipboardService.TrySetImage(topImage, out var error))
            Log.Info($"复制全部图片 group={gid} n={members.Count}（剪贴板放顶图）");
        else Log.Error($"复制全部图片失败 group={gid}: {error}");
    }
}
