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
    private readonly Dictionary<Guid, PegView> _pegPool = new();
    private readonly HashSet<Guid> _selectedMemberIds = new();
    private Guid? _selectionAnchorId;
    private readonly Border _previewCard = new();
    private readonly TextBlock _previewText = new();
    private readonly Border _collapseStrip = new();
    // 右侧极细临时滚动指示条（仅大型图集滚动时淡入，停止后自动淡出）
    private readonly Grid _scrollIndicatorHost = new();
    private readonly Border _scrollTrack = new();
    private readonly Border _scrollThumb = new();
    private readonly System.Windows.Threading.DispatcherTimer _scrollBarHideTimer;
    private readonly System.Windows.Threading.DispatcherTimer _collapseFinishTimer;
    private double _currentExpandStep = 48.0;
    private double _wheelAccumulator;
    private bool _adaptiveClipAuto;
    private double _adaptiveClipLuma = 0.5;
    private bool _adaptiveClipComplex;
    private const int MaxVirtualPoolSize = 24;

    // v1.2.6 摆动：组按真实单摆积分，参数随成员数缩放。
    private readonly RotateTransform _swayTransform = new() { Angle = 0 };
    private SwayHost _sway = new(2);

    // v1.2.6 P1-3 收起态悬停：整体轻放大 + 顶牌上抬。
    // 为什么不用 LayoutTransform：它会触发布局重排，绳上其他相框会跟着抖一下；
    // RenderTransform 只影响绘制与命中，代价接近 0。
    private readonly ScaleTransform _hoverScale = new(1, 1);
    private readonly TranslateTransform _hoverLift = new(0, 0);
    private readonly TranslateTransform _reorderShift = new(0, 0);
    private readonly Border _stackDropHalo = new()
    {
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1.5),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
        Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 7, ShadowDepth = 0, Opacity = 0.30, Color = Color.FromRgb(0x0A, 0x84, 0xFF)
        }
    };
    private bool _hovered;

    internal Func<StackPeg, MouseButtonEventArgs, bool>? StackPointerDownHandler { get; set; }
    internal Func<StackPeg, MouseEventArgs, bool>? StackPointerMoveHandler { get; set; }
    internal Func<StackPeg, MouseButtonEventArgs, bool>? StackPointerUpHandler { get; set; }
    internal Func<StackPeg, PegView, MouseButtonEventArgs, bool>? MemberPointerDownHandler { get; set; }
    internal Func<StackPeg, PegView, MouseEventArgs, bool>? MemberPointerMoveHandler { get; set; }
    internal Func<StackPeg, PegView, MouseButtonEventArgs, bool>? MemberPointerUpHandler { get; set; }
    internal bool SuppressHoverBrowse { get; set; }

    public StackState State { get; private set; } = StackState.Collapsed;

    public enum StackState { Collapsed, Expanded, Collapsing }

    public bool IsExpanded => State == StackState.Expanded;

    public int MemberCount => _memberIds.Count;

    public int ExpandOffset => _viewport.Offset;
    internal double DragMemberPitch => ExpandStep();

    public int HiddenBelow => _viewport.HiddenBelow;

    /// <summary>组内命中所需的最小成员数（<see cref="ShotStore.IsGroupAlive"/> 用 ≥2）。</summary>
    public int ExpandVisibleCount => _viewport.VisibleCount;

    public ShotKind Kind => ResolveShot(_memberIds[0])?.Kind ?? ShotKind.Image;

    /// <summary>展开/收拢/滚轮翻页/摆动需要绳层把 ticker 拉起来。</summary>
    public event Action? AnimationNeeded;

    /// <summary>状态或尺寸变化后需要绳层重排挂载位。</summary>
    public event Action? LayoutInvalidated;

    /// <summary>收起态或展开态公共夹子向外拖拽 → 请求整组批量导出。</summary>
    public event Action<Guid>? StackDragRequested;

    /// <summary>收起态 Ctrl+单击或菜单「加入多选」切换整组选中态。</summary>
    public event Action<Guid>? GroupSelectionToggleRequested;
    internal Func<bool>? CanStageBatch;
    internal Action? MemberSelectionChanged;
    internal Action<Guid>? AltMemberToggle;
    internal Func<FrameworkElement,Guid,bool>? MemberBatchMenu;
    internal Action<Guid,double>? MoveClip;
    private bool _clipHorizontal;

    /// <summary>收起态 Alt+单击加入/移出 Alt 快速合并会话。</summary>
    public event Action<Guid>? AltGroupSelectionToggleRequested;

    /// <summary>多选态右键菜单委托：若当前图集处于多选集合中，由 LineWindow 展示统一多选菜单。</summary>
    internal Func<FrameworkElement, Guid, bool>? MultiSelectContextMenuHandler { get; set; }

    /// <summary>轻量提示回调（如「已复制 6 张图片」）。</summary>
    internal Action<string>? TransientHintRequested { get; set; }

    private bool _groupSelected;
    public bool IsGroupSelected => _groupSelected;

    /// <summary>设置收起图集的整组选中态（蓝色细描边 + 右上角蓝色圆形勾选，不改卡片尺寸）。</summary>
    public void SetGroupSelected(bool selected)
    {
        if (_groupSelected == selected) return;
        _groupSelected = selected;
        if (_memberIds.Count > 0 && _pegPool.TryGetValue(_memberIds[0], out var cover))
            cover.SetSelected(selected);
    }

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

    /// <summary>自动颜色模式下根据图集位置的局部背景明暗协同调整成员夹子对比度。</summary>
    public void SetAdaptiveClipBackground(double localLuminance, bool isComplex, bool isAutoMode)
    {
        _adaptiveClipLuma = localLuminance;
        _adaptiveClipComplex = isComplex;
        _adaptiveClipAuto = isAutoMode;
        foreach (var peg in _pegs) peg.SetAdaptiveClipBackground(localLuminance, isComplex, isAutoMode);
    }

    public bool HasMemberSelection => _selectedMemberIds.Count > 0;
    public IReadOnlyCollection<Guid> SelectedMemberIds => _selectedMemberIds;
    public bool IsMemberSelected(Guid shotId) => _selectedMemberIds.Contains(shotId);

    /// <summary>组内成员是否处于可响应右键菜单的多选状态。</summary>
    public bool IsMemberMultiSelected(Guid shotId) => _selectedMemberIds.Count >= 2 && _selectedMemberIds.Contains(shotId);

    public bool HandleMemberClickSelection(Guid shotId, bool ctrl, bool shift)
    {
        if (State != StackState.Expanded || !_memberIds.Contains(shotId)) return false;
        if (!ctrl && !shift) return false;

        if (shift && _selectionAnchorId is { } anchor)
        {
            if (!ctrl) _selectedMemberIds.Clear();
            foreach (var id in StackExpandLayout.ComputeRangeSelection(_memberIds, anchor, shotId))
                _selectedMemberIds.Add(id);
        }
        else if (ctrl)
        {
            if (!_selectedMemberIds.Add(shotId))
                _selectedMemberIds.Remove(shotId);
            _selectionAnchorId = shotId;
        }
        else
        {
            _selectedMemberIds.Clear();
            _selectedMemberIds.Add(shotId);
            _selectionAnchorId = shotId;
        }

        SyncMemberSelectionVisuals();
        return true;
    }

    private void OnAltMember(Guid id) => AltMemberToggle?.Invoke(id);

    public void ToggleMemberSelection(Guid shotId)
    {
        if (!_memberIds.Contains(shotId)) return;
        if (!_selectedMemberIds.Add(shotId))
            _selectedMemberIds.Remove(shotId);
        _selectionAnchorId = shotId;
        SyncMemberSelectionVisuals();
    }

    public void SelectAllMembers()
    {
        if (State != StackState.Expanded || _memberIds.Count == 0) return;
        _selectedMemberIds.Clear();
        foreach (var id in _memberIds) _selectedMemberIds.Add(id);
        _selectionAnchorId = _memberIds[0];
        SyncMemberSelectionVisuals();
    }

    public void ClearMemberSelection()
    {
        if (_selectedMemberIds.Count == 0) return;
        _selectedMemberIds.Clear();
        _selectionAnchorId = null;
        SyncMemberSelectionVisuals();
    }

    private void SyncMemberSelectionVisuals()
    {
        foreach (var peg in _pegs)
            peg.SetSelected(_selectedMemberIds.Contains(peg.Shot.Id));
        MemberSelectionChanged?.Invoke();
    }

    private void OnMemberAnimationNeeded() => AnimationNeeded?.Invoke();

    /// <summary>本组的 store 侧 id（RebuildPegs 建组时写入）。</summary>
    public Guid? GroupId { get; internal set; }

    /// <summary>挂载中心 X（DIP）：LayoutPegs 每次排布时回填，横向滚动位移按它重算。</summary>
    public double MountCenterX { get; set; }

    internal double ScreenScale => Math.Clamp(_options.ScreenScale, 0.66, 1.08);
    private double EffLayerOffsetX => Math.Round(LayerOffsetX * ScreenScale, 1);
    private double EffLayerOffsetY => Math.Round(LayerOffsetY * ScreenScale, 1);
    internal double AnchorYInStack => _pegs.FirstOrDefault()?.AnchorYInPeg ?? Math.Round(14.0 * (0.32 + 0.68 * ScreenScale), 1);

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
        _scrollBarHideTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(900),
        };
        _scrollBarHideTimer.Tick += (_, _) =>
        {
            _scrollBarHideTimer.Stop();
            FadeScrollIndicator(0.0, 240);
        };
        _collapseFinishTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(210),
        };
        _collapseFinishTimer.Tick += (_, _) =>
        {
            _collapseFinishTimer.Stop();
            if (State == StackState.Collapsing)
            {
                State = StackState.Collapsed;
                EnsureMaterializedForCurrentState();
            }
        };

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
        BuildScrollIndicator();
        Child = _root;
        _root.RenderTransform = new TransformGroup { Children = { _hoverLift, _reorderShift } };

        RebuildMembers();
    }

    private void BuildScrollIndicator()
    {
        _scrollTrack.Width = 3;
        _scrollTrack.CornerRadius = new CornerRadius(1.5);
        _scrollTrack.Background = new SolidColorBrush(Color.FromArgb(0x2A, 0x80, 0x86, 0x92));
        _scrollTrack.HorizontalAlignment = HorizontalAlignment.Right;
        _scrollTrack.VerticalAlignment = VerticalAlignment.Stretch;

        _scrollThumb.Width = 3;
        _scrollThumb.Height = 28;
        _scrollThumb.CornerRadius = new CornerRadius(1.5);
        _scrollThumb.Background = new SolidColorBrush(Color.FromArgb(0xC8, 0x6C, 0x73, 0x80));
        _scrollThumb.HorizontalAlignment = HorizontalAlignment.Right;
        _scrollThumb.VerticalAlignment = VerticalAlignment.Top;

        _scrollIndicatorHost.Width = 6;
        _scrollIndicatorHost.HorizontalAlignment = HorizontalAlignment.Right;
        _scrollIndicatorHost.VerticalAlignment = VerticalAlignment.Top;
        _scrollIndicatorHost.IsHitTestVisible = false;
        _scrollIndicatorHost.Opacity = 0;
        _scrollIndicatorHost.Visibility = Visibility.Collapsed;
        _scrollIndicatorHost.Children.Add(_scrollTrack);
        _scrollIndicatorHost.Children.Add(_scrollThumb);
    }

    private void FadeScrollIndicator(double toOpacity, int ms)
    {
        if (Motion.Reduced)
        {
            _scrollIndicatorHost.BeginAnimation(OpacityProperty, null);
            _scrollIndicatorHost.Opacity = toOpacity;
            return;
        }
        _scrollIndicatorHost.BeginAnimation(OpacityProperty, new DoubleAnimation(toOpacity, Motion.Dur(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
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

    private Point? _clipDragDownPt;
    private bool _clipDragged;

    /// <summary>
    /// 展开态公共夹子命中层：
    /// - 单击：收起图集；
    /// - 向下向外拖拽：批量导出整个图集（不解散不移除）；
    /// - 悬停提示：「拖出整个图集 · N 张」。
    /// </summary>
    private void BuildCollapseStrip()
    {
        _collapseStrip.Height = PegView.ClipHeight + 2 * PegView.HitPad;
        _collapseStrip.Width = 22 + 2 * PegView.HitPad;
        _collapseStrip.Margin = new Thickness(0, PegView.ClipTop - PegView.HitPad, 0, 0);
        _collapseStrip.Background = Brushes.Transparent;
        _collapseStrip.HorizontalAlignment = HorizontalAlignment.Center;
        _collapseStrip.VerticalAlignment = VerticalAlignment.Top;
        _collapseStrip.Visibility = Visibility.Collapsed;
        _collapseStrip.Cursor = Cursors.Hand;
        _collapseStrip.ToolTip = $"拖出整个图集 · {_memberIds.Count} 张";
        _collapseStrip.MouseLeftButtonDown += (_, e) =>
        {
            if (State != StackState.Expanded) return;
            _clipDragDownPt = e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this);
            _clipDragged = false;
            _clipHorizontal = false;
            _collapseStrip.CaptureMouse();
            e.Handled = true;
        };
        _collapseStrip.MouseMove += (_, e) =>
        {
            if (_clipDragDownPt is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
            var cur = e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this);
            var delta = cur - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            if (_clipHorizontal || Math.Abs(delta.X) > Math.Abs(delta.Y))
            {
                _clipDragged = _clipHorizontal = true;
                _collapseStrip.Cursor = Cursors.SizeWE;
                e.Handled = true;
                return;
            }
            if (delta.Y < 12) return;
            _clipDragDownPt = null;
            _clipDragged = true;
            if (_collapseStrip.IsMouseCaptured) _collapseStrip.ReleaseMouseCapture();

            // 向下/向外拖动公共夹子 → 批量导出整个图集（仅复制副本，不解散图集）
            if (GroupId is { } gid)
                StackDragRequested?.Invoke(gid);
            e.Handled = true;
        };
        _collapseStrip.LostMouseCapture += (_, _) =>
        {
            _clipDragDownPt = null;
            _collapseStrip.Cursor = Cursors.Hand;
        };
        _collapseStrip.MouseLeftButtonUp += (_, e) =>
        {
            if (_clipDragDownPt is not Point origin) return;
            var dx = e.GetPosition(Window.GetWindow(this) ?? (IInputElement)this).X - origin.X;
            if (_collapseStrip.IsMouseCaptured) _collapseStrip.ReleaseMouseCapture();
            if (_clipHorizontal && GroupId is { } gid) MoveClip?.Invoke(gid, dx);
            var wasDragged = _clipDragged;
            _clipDragDownPt = null;
            _clipDragged = false;
            if (!wasDragged && State == StackState.Expanded) Collapse();
            e.Handled = true;
        };
        _collapseStrip.MouseRightButtonUp += (_, e) =>
        {
            ShowStackMenu();
            e.Handled = true;
        };
    }

    internal bool IsHovered => _hovered;
    internal IReadOnlyList<Guid> MemberIds => _memberIds;
    internal PegView? HoveredMember => _pegs.FirstOrDefault(p => p.IsHovered);
    internal bool IsDraggingOrPressed => _pressed || _pegs.Any(p => p.IsDraggingOrPressed);

    public event Action<StackPeg, bool>? HoverStateChanged;
    public event Action<StackPeg, Guid>? StackPreviewRequested;
    public event Action<StackPeg, Guid, Sillshot.Core.QuickPreview.PreviewInitialMode>? StackEditRequested;
    public event Action<PegView, bool>? MemberHoverStateChanged;

    internal void SetPreviewPaused(bool paused)
    {
        if (paused)
        {
            foreach (var p in _pegs) p.SetPreviewPaused(true);
            FreezeSway();
        }
    }

    internal void CopyTopPublic()
    {
        if (GroupId is { } gid) CopyTop(gid);
    }

    private Shot? ResolveShot(Guid id) => _store.Shots.FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// 按 store 现状同步成员列表，并对大型图集实行虚拟化实例化：
    /// 收起态仅实例化前 3 张，展开态仅实例化可见窗口及前后各 2 张缓冲，
    /// 避免 100 张图集同时构造全部视觉树或解码全部原图。
    /// </summary>
    private void RebuildMembers()
    {
        var validIds = new List<Guid>(_memberIds.Count);
        for (var i = 0; i < _memberIds.Count; i++)
        {
            if (ResolveShot(_memberIds[i]) is not null)
                validIds.Add(_memberIds[i]);
        }
        _memberIds.Clear();
        _memberIds.AddRange(validIds);

        var keepSet = new HashSet<Guid>(validIds);
        _selectedMemberIds.RemoveWhere(id => !keepSet.Contains(id));
        if (_selectionAnchorId is { } anc && !keepSet.Contains(anc)) _selectionAnchorId = null;

        // 移除已离开图集的旧 PegView
        var obsolete = new List<Guid>();
        foreach (var id in _pegPool.Keys)
        {
            if (!keepSet.Contains(id)) obsolete.Add(id);
        }
        foreach (var id in obsolete) RemovePooledPeg(id);

        // 确保覆盖视觉元素始终挂在最上层
        if (!_root.Children.Contains(_previewCard)) _root.Children.Add(_previewCard);
        if (!_root.Children.Contains(_collapseStrip)) _root.Children.Add(_collapseStrip);
        if (!_root.Children.Contains(_scrollIndicatorHost)) _root.Children.Add(_scrollIndicatorHost);
        if (!_root.Children.Contains(_stackDropHalo)) _root.Children.Add(_stackDropHalo);
        Panel.SetZIndex(_previewCard, 901);
        Panel.SetZIndex(_scrollIndicatorHost, 940);
        Panel.SetZIndex(_collapseStrip, 950);
        Panel.SetZIndex(_stackDropHalo, 960);

        _sway = new SwayHost(_memberIds.Count);
        _swayTransform.Angle = 0;

        _viewport.SetLength(_memberIds.Count);
        if (State == StackState.Expanded)
        {
            FitViewportToScreen();
            LayoutExpanded();
        }
        else LayoutCollapsed();
    }

    private PegView? GetOrCreatePeg(Guid shotId)
    {
        if (_pegPool.TryGetValue(shotId, out var existing))
        {
            existing.IsHitTestVisible = State == StackState.Expanded;
            existing.Tone = _tone;
            existing.SetAdaptiveClipBackground(_adaptiveClipLuma, _adaptiveClipComplex, _adaptiveClipAuto);
            existing.GroupMenuRequested = _groupMenuRequested;
            existing.SetSelected(_selectedMemberIds.Contains(shotId));
            existing.RefreshPinned();
            return existing;
        }

        var shot = ResolveShot(shotId);
        if (shot is null) return null;

        var peg = new PegView(shot, _store, allowTempFiles: true, _options)
        {
            IsHitTestVisible = State == StackState.Expanded,
            Tone = _tone,
            GroupMenuRequested = _groupMenuRequested,
        };
        peg.AttachSelectionBadge();
        peg.SetAdaptiveClipBackground(_adaptiveClipLuma, _adaptiveClipComplex, _adaptiveClipAuto);
        peg.SetSelected(_selectedMemberIds.Contains(shotId));
        peg.FreezeSway();
        peg.DraggedOut += OnMemberDraggedOut;
        peg.AnimationNeeded += OnMemberAnimationNeeded;
        peg.QuickPreviewRequested += OnMemberQuickPreviewRequested;
        peg.UnifiedEditRequested += OnMemberUnifiedEditRequested;
        peg.HoverStateChanged += OnMemberHoverStateChanged;
        peg.SelectionToggleRequested += ToggleMemberSelection;
        peg.AltSelectionToggleRequested += OnAltMember;
        peg.StackMemberContextMenuHandler = TryShowMemberMultiSelectMenu;
        peg.DragPointerDownHandler = (p, ev) => MemberPointerDownHandler?.Invoke(this, p, ev) == true;
        peg.DragPointerMoveHandler = (p, ev) => MemberPointerMoveHandler?.Invoke(this, p, ev) == true;
        peg.DragPointerUpHandler = (p, ev) => MemberPointerUpHandler?.Invoke(this, p, ev) == true;
        _pegPool[shotId] = peg;
        _root.Children.Add(peg);
        return peg;
    }

    private void RemovePooledPeg(Guid shotId)
    {
        if (!_pegPool.Remove(shotId, out var oldPeg)) return;
        oldPeg.DraggedOut -= OnMemberDraggedOut;
        oldPeg.AnimationNeeded -= OnMemberAnimationNeeded;
        oldPeg.QuickPreviewRequested -= OnMemberQuickPreviewRequested;
        oldPeg.UnifiedEditRequested -= OnMemberUnifiedEditRequested;
        oldPeg.HoverStateChanged -= OnMemberHoverStateChanged;
        oldPeg.SelectionToggleRequested -= ToggleMemberSelection;
        oldPeg.AltSelectionToggleRequested -= OnAltMember;
        oldPeg.StackMemberContextMenuHandler = null;
        _root.Children.Remove(oldPeg);
    }

    private void EnsureMaterializedForCurrentState()
    {
        int start, end;
        if (State == StackState.Expanded)
        {
            (start, end) = StackExpandLayout.ComputeVirtualRange(
                _memberIds.Count, _viewport.Offset, _viewport.Count, StackExpandLayout.VirtualBufferCount);
        }
        else
        {
            start = 0;
            end = Math.Min(3, _memberIds.Count);
        }

        var required = new HashSet<Guid>();
        if (_memberIds.Count > 0) required.Add(_memberIds[0]); // 封面常驻
        for (var i = start; i < end; i++)
        {
            var id = _memberIds[i];
            required.Add(id);
            GetOrCreatePeg(id);
        }

        // 超过虚拟池上限时，回收离当前视口最远的未显示成员（绝不回收正在拖动的成员）。
        // Keep the first viewport warm, not the entire scrolling cache after collapse.
        int poolLimit = State == StackState.Collapsed
            ? StackExpandLimit.Clamp(_options.StackExpandVisibleMax) + StackExpandLayout.VirtualBufferCount
            : MaxVirtualPoolSize;
        if (_pegPool.Count > poolLimit)
        {
            var center = State == StackState.Expanded ? _viewport.Offset + _viewport.Count / 2 : 0;
            var evictCandidates = _pegPool
                .Where(kv => !required.Contains(kv.Key) && !kv.Value.IsDraggingOrPressed)
                .OrderByDescending(kv =>
                {
                    var idx = _memberIds.IndexOf(kv.Key);
                    return idx < 0 ? int.MaxValue : Math.Abs(idx - center);
                })
                .Take(_pegPool.Count - poolLimit)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var id in evictCandidates) RemovePooledPeg(id);
        }

        _pegs.Clear();
        for (var i = 0; i < _memberIds.Count; i++)
        {
            if (_pegPool.TryGetValue(_memberIds[i], out var peg))
                _pegs.Add(peg);
        }
    }

    internal PegView? TryGetMaterializedMember(Guid shotId) =>
        _pegPool.TryGetValue(shotId, out var peg) ? peg : null;

    /// <summary>组内纵向拖拽排序实时让位预览（不修改 store，仅平移受影响可见成员）。</summary>
    internal void PreviewMemberReorder(Guid draggedShotId, int targetOrder)
    {
        if (State != StackState.Expanded) return;
        var fromOrder = _memberIds.IndexOf(draggedShotId);
        if (fromOrder < 0) return;

        var clampedTarget = Math.Clamp(targetOrder, 0, _memberIds.Count - 1);
        var step = ExpandStep();

        for (var i = _viewport.Offset; i < Math.Min(_memberIds.Count, _viewport.Offset + _viewport.Count); i++)
        {
            var id = _memberIds[i];
            if (id == draggedShotId) continue;
            if (!_pegPool.TryGetValue(id, out var peg)) continue;

            double shiftY = 0;
            if (fromOrder < clampedTarget && i > fromOrder && i <= clampedTarget)
                shiftY = -step;
            else if (fromOrder > clampedTarget && i >= clampedTarget && i < fromOrder)
                shiftY = step;

            peg.AnimateReorderOffset(0, shiftY, 150);
        }
    }

    internal void ClearMemberReorderPreview()
    {
        foreach (var peg in _pegPool.Values)
            peg.AnimateReorderOffset(0, 0, 140);
    }

    /// <summary>预览窗口关闭后恢复之前的图集滚动偏移与当前成员可见性。</summary>
    internal void RestoreExpandOffset(int offset)
    {
        if (State != StackState.Expanded) return;
        var maxOffset = Math.Max(0, _memberIds.Count - _viewport.Count);
        var target = Math.Clamp(offset, 0, maxOffset);
        if (target == _viewport.Offset) return;
        _viewport.ScrollBy(target - _viewport.Offset);
        LayoutExpanded();
    }

    /// <summary>外部通知成员列表变化（组内淘汰/编辑换图）。</summary>
    internal void RefreshMembers(IReadOnlyList<Guid> memberIds)
    {
        // Reveal a newly dropped cover even if this expanded stack was scrolled.
        if (memberIds.Count > _memberIds.Count && !_memberIds.Contains(memberIds[0]))
            _viewport.Reset();
        _memberIds.Clear();
        _memberIds.AddRange(memberIds);
        RebuildMembers();
    }

    /// <summary>
    /// 成员向下拖出副本 ≠ 从图集移除成员（第 07 项需求）：
    /// 仅当明确通过上提抽牌或图集内部拖出到绳子空位时才触发 MemberDetached。
    /// </summary>
    private void OnMemberDraggedOut(Guid shotId, DragDropEffects effects)
    {
        if (effects != DragDropEffects.Move) return;
        if (GroupId is not { } gid) return;
        if (!_memberIds.Contains(shotId)) return;
        Log.Info($"成员显式摘出 group={gid} shot={shotId} effects={effects}");
        MemberDetached?.Invoke(gid, shotId);
    }

    internal UIElement CreateStackGhostVisual(out double cardWidthDip, out double cardHeightDip)
    {
        if (_pegs.Count > 0)
            return _pegs[0].CreateGhostVisual(out cardWidthDip, out cardHeightDip);
        cardWidthDip = 160;
        cardHeightDip = 96;
        return new Border { Width = cardWidthDip, Height = cardHeightDip, CornerRadius = new CornerRadius(10), Background = Brushes.White };
    }

    internal void SetDragLiftedVisual(bool lifted)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.LiftMs, reduced);
        double scale = lifted ? LineMotionProfile.LiftScale : (_hovered ? 1.025 : 1.0);
        if (lifted) FreezeSway();
        BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, scale, dur);
        BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, scale, dur);
    }

    internal void SetExternalDragSourceVisual(bool active)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.GhostFadeInMs, reduced);
        double opacity = active ? LineMotionProfile.SourceExternalDragOpacity : 1.0;
        if (dur <= 0) { _root.BeginAnimation(OpacityProperty, null); _root.Opacity = opacity; }
        else _root.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(dur)));
    }

    internal double DragOffsetX => _reorderShift.X;
    internal void SetStackTargetHighlight(bool active)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.LiftMs, reduced);
        if (active)
        {
            FreezeSway();
            // Use the visible cover, not the stack's shadow and animation padding.
            if (_pegs.Count == 0) return;
            var cover = _pegs[0];
            var frame = cover.FrameBounds;
            _stackDropHalo.HorizontalAlignment = HorizontalAlignment.Center;
            _stackDropHalo.VerticalAlignment = VerticalAlignment.Top;
            _stackDropHalo.Width = frame.Width;
            _stackDropHalo.Height = frame.Height;
            _stackDropHalo.Margin = new Thickness(0, frame.Top + cover.Margin.Top, 0, 0);
            _stackDropHalo.Visibility = Visibility.Visible;
            BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, LineMotionProfile.StackTargetScale, dur);
            BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, LineMotionProfile.StackTargetScale, dur);
        }
        else
        {
            _stackDropHalo.Visibility = Visibility.Collapsed;
            double rest = _hovered ? 1.025 : 1.0;
            BeginAnim(_hoverScale, ScaleTransform.ScaleXProperty, rest, dur);
            BeginAnim(_hoverScale, ScaleTransform.ScaleYProperty, rest, dur);
        }
    }

    internal void SetImmediateReorderTranslation(double dx, double dy)
    {
        _reorderShift.BeginAnimation(TranslateTransform.XProperty, null);
        _reorderShift.BeginAnimation(TranslateTransform.YProperty, null);
        _reorderShift.X = dx;
        _reorderShift.Y = dy;
    }

    internal void AnimateReorderOffset(double targetX, double targetY, int? customMs = null)
    {
        bool reduced = UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int dur = LineMotionProfile.EffectiveDurationMs(customMs ?? LineMotionProfile.ShiftNeighborMs, reduced);
        if (dur <= 0)
        {
            SetImmediateReorderTranslation(targetX, targetY);
            return;
        }
        BeginAnim(_reorderShift, TranslateTransform.XProperty, targetX, dur);
        BeginAnim(_reorderShift, TranslateTransform.YProperty, targetY, dur);
    }

    internal void ResetDragVisualsImmediate()
    {
        SetImmediateReorderTranslation(0, 0);
        _root.BeginAnimation(OpacityProperty, null);
        _root.Opacity = 1.0;
        _stackDropHalo.Visibility = Visibility.Collapsed;
        SetDragLiftedVisual(false);
    }

    internal void PlaySettleFeedback(double impulseDeg = 2.0)
    {
        SetDragLiftedVisual(false);
        if (UI.Apple.Motion.Reduced || !SystemParameters.ClientAreaAnimation) return;
        double radVel = Math.Clamp(impulseDeg, -LineMotionProfile.SettleMaxSwayDeg, LineMotionProfile.SettleMaxSwayDeg) * Math.PI / 180.0 * 2.5;
        _sway.Nudge(radVel);
        AnimationNeeded?.Invoke();
    }

    internal void SuppressNextClickExpand()
    {
        _dragged = true;
        _pressed = false;
        _moved = true;
    }

    private void OnMemberQuickPreviewRequested(Guid shotId) =>
        StackPreviewRequested?.Invoke(this, shotId);

    private void OnMemberUnifiedEditRequested(Guid shotId, Sillshot.Core.QuickPreview.PreviewInitialMode mode) =>
        StackEditRequested?.Invoke(this, shotId, mode);

    private void OnMemberHoverStateChanged(PegView peg, bool hovered) =>
        MemberHoverStateChanged?.Invoke(peg, hovered);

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

    /// <summary>收起态布局：仅前 3 张可见（虚拟化），顶层完整、底下两层右下错位 + 微旋转。</summary>
    private void LayoutCollapsed()
    {
        EnsureMaterializedForCurrentState();
        if (_memberIds.Count == 0 || !_pegPool.TryGetValue(_memberIds[0], out var cover))
        {
            Width = Math.Round(PegView.MaxFrameWidth * ScreenScale) + Math.Round(PegView.ShadowSide * ScreenScale) * 2;
            Height = Math.Round((PegView.FrameTop + 88 + PegView.ShadowBottom) * ScreenScale);
            UpdateSwayOrigin();
            return;
        }

        double maxW = cover.Width;
        double maxH = cover.Height;
        for (var i = 0; i < Math.Min(3, _memberIds.Count); i++)
        {
            if (_pegPool.TryGetValue(_memberIds[i], out var p))
            {
                if (p.Width > maxW) maxW = p.Width;
                if (p.Height > maxH) maxH = p.Height;
            }
        }

        Width = maxW;
        Height = maxH + EffLayerOffsetY * 2 + Math.Round(PegView.ShadowBottom * ScreenScale);

        foreach (var (id, peg) in _pegPool)
        {
            var idx = _memberIds.IndexOf(id);
            if (idx < 0 || idx >= 3)
            {
                peg.Visibility = Visibility.Collapsed;
                continue;
            }

            peg.Visibility = Visibility.Visible;
            var dx = EffLayerOffsetX * idx;
            var dy = EffLayerOffsetY * idx;
            var tilt = (idx - 1) * LayerTilt;   // 顶 0°，中 +1.2°，底 −1.2°

            peg.HorizontalAlignment = HorizontalAlignment.Center;
            peg.VerticalAlignment = VerticalAlignment.Top;
            peg.Margin = new Thickness(dx, dy, 0, 0);
            peg.SetStackedMemberStyle(stacked: true, showClip: idx == 0);
            peg.SetStackCount(idx == 0 ? _memberIds.Count : 0, true);
            peg.SetSelected(idx == 0 && _groupSelected);
            Panel.SetZIndex(peg, _memberIds.Count - idx);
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
        _scrollIndicatorHost.Visibility = Visibility.Collapsed;
        _scrollBarHideTimer.Stop();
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
        HoverStateChanged?.Invoke(this, true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (State == StackState.Collapsed) _pegs.FirstOrDefault()?.EndBrowse();
        ApplyHover(false);
        HoverStateChanged?.Invoke(this, false);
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

    private static (double X, double Y, double Angle, double Scale) CaptureLiveVisualTransform(PegView peg)
    {
        double x = 0, y = 0, angle = 0, scale = 1.0;
        if (peg.RenderTransform is TransformGroup grp)
        {
            foreach (var child in grp.Children)
            {
                if (child is TranslateTransform tr) { x += tr.X; y += tr.Y; }
                else if (child is RotateTransform rt) { angle += rt.Angle; }
                else if (child is ScaleTransform sc) { scale *= sc.ScaleX; }
            }
        }
        else if (peg.RenderTransform is RotateTransform rt)
        {
            angle = rt.Angle;
        }
        else if (peg.RenderTransform is TranslateTransform tr)
        {
            x = tr.X;
            y = tr.Y;
        }
        return (x, y, angle, scale);
    }

    /// <summary>
    /// 展开：按所属显示器真实可用工作区（避让任务栏）动态计算可见张数与步距，
    /// 封面保持视觉稳定，其余卡片以 22ms 错峰（总错峰封顶 140ms）210ms 自然减速滑出，
    /// 支持收起动画中途点击直接从当前视觉位置平滑反向展开。
    /// </summary>
    public void Expand()
    {
        if (State == StackState.Expanded || _memberIds.Count == 0) return;

        // 若正处于收起动画中途，捕获各可见成员实时视觉位置用于平滑反向展开。
        Dictionary<Guid, (double X, double Y, double Angle, double Scale)>? midCollapseVisuals = null;
        if (State == StackState.Collapsing)
        {
            _collapseFinishTimer.Stop();
            midCollapseVisuals = new Dictionary<Guid, (double, double, double, double)>();
            foreach (var (id, p) in _pegPool)
            {
                if (p.Visibility != Visibility.Visible) continue;
                var live = CaptureLiveVisualTransform(p);
                midCollapseVisuals[id] = (p.Margin.Left + live.X, p.Margin.Top + live.Y, live.Angle, live.Scale);
            }
        }

        _pressed = false;
        _wheelAccumulator = 0;
        foreach (var peg in _pegPool.Values) peg.ResetClickSequence();
        ApplyHover(false);
        FreezeSway();
        State = StackState.Expanded;
        FitViewportToScreen();
        _viewport.Reset();

        SetMembersHitTest(true);
        _collapseStrip.ToolTip = $"拖出整个图集 · {_memberIds.Count} 张";
        _collapseStrip.Visibility = Visibility.Visible;

        LayoutExpanded();
        if (_memberIds.Count > 0 && _pegPool.TryGetValue(_memberIds[0], out var cover))
            cover.PlayClipPinch(5.5, 150);
        PlayExpandAnimation(wheelDelta: 0, midCollapseVisuals: midCollapseVisuals);

        UpdatePreviewCard();
        UpdateScrollIndicator(showTemporarily: false);

        Log.Debug($"叠放展开 group={GroupId} n={_memberIds.Count} visible={_viewport.Count} " +
                  $"hidden={_viewport.HiddenBelow} pool={_pegPool.Count} size={Width:0.#}x{Height:0.#}");

        AnimationNeeded?.Invoke();
        LayoutInvalidated?.Invoke();
    }

    /// <summary>
    /// 收起。instant=true 时不播动画、不留残影；
    /// 否则捕获每个可见成员的实时视觉坐标（含中途未播完的展开动画偏移），自然归拢至封面位置。
    /// </summary>
    public void Collapse(bool instant = false)
    {
        if (State == StackState.Collapsed) return;

        _collapseFinishTimer.Stop();
        _scrollBarHideTimer.Stop();
        _wheelAccumulator = 0;
        ClearMemberSelection();

        Dictionary<Guid, (double X, double Y, double Angle)>? prevExpandedVisual = null;
        if (!instant && !Motion.Reduced && State == StackState.Expanded)
        {
            prevExpandedVisual = new Dictionary<Guid, (double, double, double)>();
            foreach (var (id, p) in _pegPool)
            {
                if (p.Visibility != Visibility.Visible) continue;
                var live = CaptureLiveVisualTransform(p);
                prevExpandedVisual[id] = (p.Margin.Left + live.X, p.Margin.Top + live.Y, live.Angle);
            }
        }

        State = (instant || Motion.Reduced) ? StackState.Collapsed : StackState.Collapsing;
        _viewport.Reset();

        SetMembersHitTest(false);
        _collapseStrip.Visibility = Visibility.Collapsed;
        LayoutCollapsed();

        if (instant || Motion.Reduced)
        {
            State = StackState.Collapsed;
            FreezeSway();
        }
        else
        {
            if (prevExpandedVisual is not null) PlayCollapseAnimation(prevExpandedVisual);
            _collapseFinishTimer.Start();
            Nudge(0.18);   // 轻柔落位回弹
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
    /// 按所属显示器实际可用工作区（精确避让任务栏，支持混合 DPI/负坐标/上下屏）与卡片尺寸
    /// 自适应计算展开可见张数与步距；超出可用空间时自动进入图集内部滚动模式。
    /// </summary>
    private void FitViewportToScreen()
    {
        var top = Canvas.GetTop(this);
        if (double.IsNaN(top) || top < 0) top = 0;

        double workBottomDip;
        if (_parentWindow is { } win)
        {
            var g = win.Geometry;
            var b = g.PhysicalBounds;
            var (workPx, scale) = Sillshot.UI.ScreenWorkArea.GetPhysicalWorkAreaAtPoint(
                b.Left + b.Width / 2, b.Top + b.Height / 2);
            var effScale = scale > 0 ? scale : (g.Scale > 0 ? g.Scale : 1.0);
            workBottomDip = (workPx.Bottom - b.Top) / effScale;
            if (workBottomDip <= 120 || double.IsNaN(workBottomDip))
                workBottomDip = g.DipHeight;
        }
        else
        {
            workBottomDip = _options.ScreenDipHeight > 0 ? _options.ScreenDipHeight : SystemParameters.WorkArea.Height;
        }

        var topCardH = TopFrameHeight();
        var maxCardH = _pegPool.Count > 0 ? _pegPool.Values.Max(p => p.FrameBounds.Height) : topCardH;
        var chromeTop = (_pegPool.Count > 0 ? _pegPool.Values.First().EffectiveFrameTop : PegView.FrameTop * ScreenScale);
        var chromeBottom = Math.Round(PegView.ShadowBottom * ScreenScale) + 28;

        var metrics = StackExpandLayout.Compute(
            memberCount: _memberIds.Count,
            stackTopDip: top,
            workAreaBottomDip: workBottomDip,
            topCardHeightDip: topCardH,
            maxCardHeightDip: Math.Max(topCardH, maxCardH),
            chromeTopDip: chromeTop,
            chromeBottomDip: chromeBottom,
            scrollOffset: _viewport.Offset,
            maxVisibleCap: StackExpandLimit.Clamp(_options.StackExpandVisibleMax));

        _currentExpandStep = metrics.StepDip;
        _viewport.VisibleCount = Math.Max(1, metrics.VisibleCount);
        _viewport.SetLength(_memberIds.Count);
    }

    /// <summary>展开态布局：仅对当前可见窗口内成员排版，其余保持折叠以节省轻薄本开销。</summary>
    private void LayoutExpanded()
    {
        EnsureMaterializedForCurrentState();
        var windowCount = _viewport.Count;
        var step = ExpandStep();

        // PegView.Width already includes both shadow margins.
        var maxW = 0.0;
        for (var i = _viewport.Offset; i < Math.Min(_memberIds.Count, _viewport.Offset + windowCount); i++)
        {
            if (_pegPool.TryGetValue(_memberIds[i], out var p) && p.Width > maxW)
                maxW = p.Width;
        }

        if (maxW > 0) Width = maxW;
        var maxBottom = 0.0;
        var visibleSet = new HashSet<Guid>();

        PegView? prevVisiblePeg = null;
        for (var i = _viewport.Offset; i < Math.Min(_memberIds.Count, _viewport.Offset + windowCount); i++)
        {
            var id = _memberIds[i];
            if (!_pegPool.TryGetValue(id, out var peg)) continue;
            visibleSet.Add(id);

            peg.Visibility = Visibility.Visible;
            peg.HorizontalAlignment = HorizontalAlignment.Center;
            peg.VerticalAlignment = VerticalAlignment.Top;
            var row = i - _viewport.Offset;
            var topY = row * step;
            peg.Margin = new Thickness(0, topY, 0, 0);
            double covered = row == 0 || prevVisiblePeg is null
                ? 0
                : Math.Max(0, prevVisiblePeg.FrameBounds.Height - step);
            peg.SetStackedMemberStyle(stacked: true, showClip: row == 0, expanded: true, coveredTop: covered);
            peg.SetStackCount(0, false);
            peg.SetSelected(_selectedMemberIds.Contains(id));
            Panel.SetZIndex(peg, _memberIds.Count - row);

            var bottom = topY + peg.Height;
            if (bottom > maxBottom) maxBottom = bottom;
            prevVisiblePeg = peg;
        }

        foreach (var (id, peg) in _pegPool)
        {
            if (!visibleSet.Contains(id))
                peg.Visibility = Visibility.Collapsed;
        }

        var needsScroll = _memberIds.Count > _viewport.Count;
        Height = Math.Max(PegView.FrameTop + TopFrameHeight() + PegView.ShadowBottom, maxBottom)
                 + (needsScroll ? 30 : 0);

        UpdateSwayOrigin();
        UpdatePreviewCard();
        UpdateScrollIndicator(showTemporarily: false);
    }

    private void UpdatePreviewCard()
    {
        var needsScroll = _memberIds.Count > _viewport.Count;
        _previewCard.Visibility = needsScroll ? Visibility.Visible : Visibility.Collapsed;
        _previewText.Text = $"{_viewport.Offset + 1}–{_viewport.Offset + _viewport.Count} / {_memberIds.Count}";
        _previewText.ToolTip = "滚轮翻看 · 单击顶部夹子收起";
    }

    private void UpdateScrollIndicator(bool showTemporarily)
    {
        var needsScroll = State == StackState.Expanded && _memberIds.Count > _viewport.Count;
        if (!needsScroll)
        {
            _scrollIndicatorHost.Visibility = Visibility.Collapsed;
            _scrollBarHideTimer.Stop();
            return;
        }

        var trackTop = Math.Round(PegView.FrameTop * ScreenScale) + 6;
        var trackHeight = Math.Max(48, Height - trackTop - 36);
        _scrollIndicatorHost.Margin = new Thickness(0, trackTop, 2, 0);
        _scrollIndicatorHost.Height = trackHeight;
        _scrollIndicatorHost.Visibility = Visibility.Visible;

        var ratio = Math.Clamp(_viewport.Count / (double)_memberIds.Count, 0.14, 0.92);
        var thumbH = Math.Max(20, trackHeight * ratio);
        var maxOffset = Math.Max(1, _memberIds.Count - _viewport.Count);
        var progress = Math.Clamp(_viewport.Offset / (double)maxOffset, 0.0, 1.0);
        var thumbTop = (trackHeight - thumbH) * progress;

        _scrollThumb.Height = thumbH;
        _scrollThumb.Margin = new Thickness(0, thumbTop, 0, 0);

        if (showTemporarily)
        {
            FadeScrollIndicator(0.68, 110);
            _scrollBarHideTimer.Stop();
            _scrollBarHideTimer.Start();
        }
    }

    private double ExpandStep()
    {
        if (_currentExpandStep >= StackExpandLayout.MinRecognizableStepDip)
            return _currentExpandStep;
        var step = Math.Max(StackExpandLayout.MinRecognizableStepDip, TopFrameHeight() * ExpandStepRatio);
        if (_pegPool.Values.Any(p => p.HasPanPreview))
            step = Math.Max(step, _pegPool.Values.Max(p => p.FrameBounds.Height) * ExpandStepRatio);
        return step;
    }

    private double TopFrameHeight()
    {
        if (_memberIds.Count == 0 || !_pegPool.TryGetValue(_memberIds[0], out var peg)) return 88;
        return peg.Shot.Kind == ShotKind.Text ? peg.EffectiveNoteHeight : peg.FrameBounds.Height;
    }

    /// <summary>
    /// 展开动画：封面保持视觉位置稳定，其余卡片从封面下方以 22ms 轻微错峰（总错峰 <= 140ms）
    /// 与 210ms 自然减速曲线依次滑出；支持从收起中途反向平滑播放。
    /// </summary>
    private void PlayExpandAnimation(
        int wheelDelta = 0,
        Dictionary<Guid, (double X, double Y, double Angle, double Scale)>? midCollapseVisuals = null)
    {
        if (Motion.Reduced)
        {
            for (var i = _viewport.Offset; i < Math.Min(_memberIds.Count, _viewport.Offset + _viewport.Count); i++)
            {
                if (_pegPool.TryGetValue(_memberIds[i], out var p))
                    p.RenderTransform = Transform.Identity;
            }
            return;
        }

        var step = ExpandStep();
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var visibleCount = _viewport.Count;

        for (var i = _viewport.Offset; i < Math.Min(_memberIds.Count, _viewport.Offset + visibleCount); i++)
        {
            var id = _memberIds[i];
            if (!_pegPool.TryGetValue(id, out var peg) || peg.Visibility != Visibility.Visible) continue;
            var row = i - _viewport.Offset;
            if (row < 0) continue;

            peg.Opacity = 1;
            double startX, startY, startAngle, startScale;
            int durMs;
            int delayMs;

            if (wheelDelta != 0)
            {
                startX = 0;
                startY = wheelDelta > 0 ? -step * 0.72 : step * 0.72;
                startAngle = 0;
                startScale = 1.0;
                durMs = 175;
                delayMs = 0;
            }
            else if (midCollapseVisuals is not null && midCollapseVisuals.TryGetValue(id, out var live))
            {
                // 从收起动画中途的实时位置平滑反向滑回展开位置
                var expandedY = row * step;
                startX = live.X;
                startY = live.Y - expandedY;
                startAngle = live.Angle;
                startScale = live.Scale;
                durMs = 200;
                delayMs = 0;
            }
            else
            {
                var collapsedLayer = Math.Min(row, 2);
                var collapsedX = EffLayerOffsetX * collapsedLayer;
                var collapsedY = EffLayerOffsetY * collapsedLayer;
                var expandedY = row * step;

                startX = collapsedX;
                startY = collapsedY - expandedY;
                startAngle = row == 0 ? 0 : (collapsedLayer - 1) * LayerTilt;
                startScale = row == 0 ? 1.0 : 0.97;
                durMs = StackExpandLayout.CardAnimDurationMs;
                delayMs = StackExpandLayout.ComputeStaggerDelayMs(row, visibleCount);
            }

            var scale = new ScaleTransform(startScale, startScale, peg.Width / 2, peg.AnchorYInPeg);
            var rotate = new RotateTransform(startAngle, peg.Width / 2, peg.AnchorYInPeg);
            var translate = new TranslateTransform(startX, startY);
            peg.RenderTransform = new TransformGroup { Children = { scale, rotate, translate } };

            if (row == 0 && wheelDelta == 0 && midCollapseVisuals is null) continue; // 封面原位保持稳定

            var dur = Motion.Dur(durMs);
            var delay = TimeSpan.FromMilliseconds(delayMs);

            if (Math.Abs(startY) > 0.1)
            {
                translate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(startY, 0, dur) { EasingFunction = ease, BeginTime = delay });
            }
            if (Math.Abs(startX) > 0.1)
            {
                translate.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(startX, 0, dur) { EasingFunction = ease, BeginTime = delay });
            }
            if (Math.Abs(startAngle) > 0.05)
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(startAngle, 0, dur) { EasingFunction = ease, BeginTime = delay });
            }
            if (Math.Abs(startScale - 1.0) > 0.001)
            {
                var grow = new DoubleAnimation(startScale, 1.0, dur) { EasingFunction = ease, BeginTime = delay };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            }
        }
    }

    /// <summary>收起动画：保留在叠放里的前 3 张从实时展开位置自然归拢到封面位置。</summary>
    private void PlayCollapseAnimation(Dictionary<Guid, (double X, double Y, double Angle)> prevExpandedVisual)
    {
        var dur = Motion.Dur(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var i = 0; i < Math.Min(_memberIds.Count, 3); i++)
        {
            var id = _memberIds[i];
            if (!_pegPool.TryGetValue(id, out var peg)) continue;
            if (!prevExpandedVisual.TryGetValue(id, out var live)) continue;

            var targetX = EffLayerOffsetX * i;
            var targetY = EffLayerOffsetY * i;
            var targetTilt = (i - 1) * LayerTilt;

            var fromX = live.X - targetX;
            var fromY = live.Y - targetY;
            if (Math.Abs(fromY) < 0.8 && Math.Abs(fromX) < 0.8 && Math.Abs(live.Angle - targetTilt) < 0.1) continue;

            var rotate = new RotateTransform(live.Angle, peg.Width / 2, peg.AnchorYInPeg);
            var translate = new TranslateTransform(fromX, fromY);
            peg.RenderTransform = new TransformGroup { Children = { rotate, translate } };

            translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(fromX, 0, dur) { EasingFunction = ease });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(live.Angle, targetTilt, dur) { EasingFunction = ease });
        }
    }

    // ---------------- 滚轮纵向预览（支持鼠标滚轮与触控板平滑滚动） ----------------

    /// <summary>
    /// 展开态滚轮：正增量=上滚=看前面，负增量=下滚=看后续。
    /// 到达边界后停止不循环；触控板小增量累积触发；滚动时右侧细指示条淡入，停止后淡出。
    /// </summary>
    public bool TurnExpandWheel(int delta)
    {
        if (State != StackState.Expanded || _memberIds.Count <= _viewport.Count) return false;

        int steps;
        if (Math.Abs(delta) >= 120)
        {
            _wheelAccumulator = 0;
            steps = delta > 0 ? -1 : 1;
        }
        else
        {
            _wheelAccumulator += delta;
            if (Math.Abs(_wheelAccumulator) < 60) return false;
            steps = _wheelAccumulator > 0 ? -1 : 1;
            _wheelAccumulator = 0;
        }

        var moved = _viewport.ScrollBy(steps);
        if (moved)
        {
            LayoutExpanded();
            PlayExpandAnimation(wheelDelta: delta);
            UpdateScrollIndicator(showTemporarily: true);
            Log.Debug($"叠放纵向预览 group={GroupId} offset={_viewport.Offset}/{_memberIds.Count} " +
                      $"hiddenBelow={_viewport.HiddenBelow} pool={_pegPool.Count}");
        }
        else
        {
            // 到达边界时仍轻微提示滚动指示条位置，不循环跳转
            UpdateScrollIndicator(showTemporarily: true);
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

        // 收起动画中途再次点击：立刻平滑反向展开，而不是强制瞬跳。
        if (State == StackState.Collapsing)
        {
            Expand();
            e.Handled = true;
            return;
        }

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

        // 收起态 Alt+单击：快速组合（支持图集与图片、多图集混合合并）
        if (GroupId is { } altGid &&
            (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || Interop.NativeMethods.IsAltPressed()))
        {
            AltGroupSelectionToggleRequested?.Invoke(altGid);
            e.Handled = true;
            return;
        }

        // 收起态 Ctrl+单击：加入/取消临时多选（不展开图集、不自动合并）
        if (GroupId is { } ctrlGid && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            GroupSelectionToggleRequested?.Invoke(ctrlGid);
            e.Handled = true;
            return;
        }

        // 收起态：若 LineWindow 统一拖拽协调器接管，则交给协调器统一仲裁横向排序/向下拖出/单击展开
        if (StackPointerDownHandler is not null && StackPointerDownHandler(this, e))
        {
            e.Handled = true;
            return;
        }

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
        if (State == StackState.Collapsed && StackPointerMoveHandler is not null && StackPointerMoveHandler(this, e))
        {
            e.Handled = true;
            return;
        }
        if (State == StackState.Collapsed && !_pressed && !SuppressHoverBrowse) _pegs.FirstOrDefault()?.BrowseAt(e);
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

        if (State == StackState.Collapsed && StackPointerUpHandler is not null && StackPointerUpHandler(this, e))
        {
            FinishPress();
            _dragged = false;
            _topPulled = false;
            e.Handled = true;
            return;
        }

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

    // ---------------- 叠组右键菜单（收起态 & 展开多选态） ----------------

    private void ShowStackMenu()
    {
        if (GroupId is not { } gid || !_store.IsGroupAlive(gid)) return;

        // 若该图集已处于多选集合中，展示统一多选右键菜单
        if (MultiSelectContextMenuHandler?.Invoke(this, gid) == true) return;

        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

        var copyAllItem = new MenuItem { Header = "复制整个图集" };
        copyAllItem.Click += async (_, _) =>
        {
            var members = _store.GetGroup(gid);
            var res = await Sillshot.Services.BatchExportService.CopyShotsToClipboardAsync(members, CanStageBatch?.Invoke() == true);
            if (res.Success)
            {
                var msg = res.SkippedCount > 0
                    ? $"已复制 {res.CopiedCount} 张图片（跳过 {res.SkippedCount} 项不可用）"
                    : $"已复制 {res.CopiedCount} 张图片";
                TransientHintRequested?.Invoke(msg);
            }
            else
            {
                TransientHintRequested?.Invoke(res.Error ?? "复制图集失败");
            }
        };
        menu.Items.Add(copyAllItem);

        var exportAllItem = new MenuItem { Header = "导出整个图集…" };
        exportAllItem.Click += async (_, _) =>
        {
            var members = _store.GetGroup(gid);
            var (exported, skipped, _) = await Sillshot.Services.BatchExportService.ExportShotsToFolderAsync(members);
            if (exported > 0)
            {
                var msg = skipped > 0
                    ? $"已导出 {exported} 项（跳过 {skipped} 项不可用）"
                    : $"已导出 {exported} 项";
                TransientHintRequested?.Invoke(msg);
            }
        };
        menu.Items.Add(exportAllItem);

        var expandItem = new MenuItem { Header = State == StackState.Expanded ? "收起图集" : "展开图集" };
        expandItem.Click += (_, _) =>
        {
            if (State == StackState.Expanded) Collapse();
            else Expand();
        };
        menu.Items.Add(expandItem);

        var unstackItem = new MenuItem { Header = "解散图集" };
        unstackItem.Click += (_, _) =>
        {
            _store.Unstack(gid);
            Log.Info($"解散图集 group={gid}");
        };
        menu.Items.Add(unstackItem);

        var selectItem = new MenuItem { Header = _groupSelected ? "取消多选" : "加入多选" };
        selectItem.Click += (_, _) => GroupSelectionToggleRequested?.Invoke(gid);
        menu.Items.Add(selectItem);

        menu.Items.Add(new Separator());

        var removeItem = new MenuItem { Header = "移除图集" };
        removeItem.Click += (_, _) =>
        {
            if (_store.RemoveGroup(gid)) Log.Info($"移除图集 group={gid}（可撤销）");
        };
        menu.Items.Add(removeItem);

        LineMenu.Show(this, menu);
    }

    /// <summary>展开态右键多选成员时展示批量管理菜单；非多选返回 false 走单张成员菜单。</summary>
    private bool TryShowMemberMultiSelectMenu(PegView member, Guid shotId)
    {
        if (MemberBatchMenu?.Invoke(member, shotId) == true) return true;
        if (State != StackState.Expanded || GroupId is not { } gid || !IsMemberMultiSelected(shotId))
            return false;

        var selectedIds = _memberIds.Where(id => _selectedMemberIds.Contains(id)).ToList();
        if (selectedIds.Count < 2) return false;

        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

        var batchCopy = new MenuItem { Header = "复制所选    Ctrl+C" };
        batchCopy.Click += async (_, _) =>
        {
            var shots = selectedIds.Select(ResolveShot).OfType<Shot>().ToArray();
            var result = await Sillshot.Services.BatchExportService.CopyShotsToClipboardAsync(shots, CanStageBatch?.Invoke() == true);
            TransientHintRequested?.Invoke(result.Error ?? $"已复制 {result.CopiedCount} 项，跳过 {result.SkippedCount} 项");
        };
        menu.Items.Add(batchCopy);
        var batchSave = new MenuItem { Header = $"批量另存为…（{selectedIds.Count} 项）", FontWeight = FontWeights.SemiBold };
        batchSave.Click += (_, _) =>
        {
            var shots = selectedIds.Select(ResolveShot).Where(s => s is not null).Cast<Shot>().ToList();
            SaveMembersToFolder(gid, shots);
        };
        menu.Items.Add(batchSave);

        var batchDetach = new MenuItem { Header = "从图集中取出" };
        batchDetach.Click += (_, _) =>
        {
            ClearMemberSelection();
            _store.DetachMembersFromGroup(gid, selectedIds);
        };
        menu.Items.Add(batchDetach);

        var batchRemove = new MenuItem { Header = "移除所选项目" };
        batchRemove.Click += (_, _) =>
        {
            ClearMemberSelection();
            _store.RemoveSelectionBatch(selectedIds.Select(LineSelectionItem.ForShot).ToArray());
        };
        menu.Items.Add(batchRemove);

        menu.Items.Add(new Separator());

        var clearSel = new MenuItem { Header = "取消选择" };
        clearSel.Click += (_, _) => ClearMemberSelection();
        menu.Items.Add(clearSel);

        LineMenu.Show(member, menu);
        return true;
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

    private async void SaveMembersToFolder(Guid gid, IReadOnlyList<Shot> members)
    {
        if (members.Count == 0) return;

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择保存文件夹（图片保留原分辨率，便笺保存为 UTF-8 文本，自动避开重名）",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        var n = 0;
        var saved = 0;
        foreach (var shot in members)
        {
            try
            {
                if (shot.Kind == ShotKind.Text)
                {
                    var baseName = $"note-{shot.CreatedAt:yyyyMMdd-HHmmss}-{++n}";
                    var path = StackExpandLayout.BuildUniqueFilePath(dialog.SelectedPath, baseName, ".txt", System.IO.File.Exists);
                    await using var output = new System.IO.FileStream(path, System.IO.FileMode.CreateNew,
                        System.IO.FileAccess.Write, System.IO.FileShare.None, 4096, useAsync: true);
                    await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(shot.Text ?? string.Empty));
                }
                else
                {
                    using var lease = shot.Asset?.AcquireUsageLock();
                    var full = shot.Asset is { } asset ? await asset.GetFullImageAsync() : shot.GetFullImage();
                    if (full is null) throw new System.IO.IOException("未能读取原图");
                    var baseName = $"shot-{shot.CreatedAt:yyyyMMdd-HHmmss}-{++n}";
                    var path = StackExpandLayout.BuildUniqueFilePath(dialog.SelectedPath, baseName, ".png", System.IO.File.Exists);
                    await System.Threading.Tasks.Task.Run(() =>
                    {
                        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(full));
                        using var fs = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None);
                        encoder.Save(fs);
                    });
                }
                saved++;
            }
            catch (Exception ex)
            {
                Log.Error($"批量保存失败 shot={shot.Id}", ex);
            }
        }
        Log.Info($"批量保存完成 group={gid} saved={saved}/{members.Count}");
        if (saved != members.Count)
            System.Windows.MessageBox.Show($"已保存 {saved} 项，{members.Count - saved} 项未能保存。请检查文件夹权限、磁盘空间和原图是否可用。", "Pixline");
    }
}
