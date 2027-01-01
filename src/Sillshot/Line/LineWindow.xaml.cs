using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Core.Physics;
using Sillshot.Diagnostics;
using Sillshot.Interop;
using Sillshot.Services;

namespace Sillshot.Line;

public partial class LineWindow : Window
{
    // 与 PegLayout.LineHeight 同值，但这里是**视图层**的一份独立定义：条子滑动距离、
    // 光标命中带的底缘都按它算。纯逻辑侧（高度百分比换算）用 PegLayout.LineHeight，
    // 两者必须保持一致，改一处要同步另一处。这次暂不合并（合并会牵动布局预算，风险大于收益）。
    public const double LineHeight = 220;

    // 「离开收起」延迟（spec §7：鼠标移出条子 400ms 后自动收起）。
    // 注意这是鼠标离开的收起延迟，与热区呼出/展开的 dwell 150ms 是两回事，别混。
    private const int RetractDelayMs = 400;

    // 夹子占 19..41、绳线在 26..32：给 16..44 一条横贯全宽的“绳子带”，
    // 否则窗口 region 会把绳子和夹子裁掉，绳子只在相框后面露一截。
    private const double RopeBandTop = 16;
    private const double RopeBandBottom = 44;

    // 摆动时相框底角会甩出 sin(30°)*相框高；相框高上限随设置变（默认 88），
    // 不能再按旧的 162 估余量——region/命中带留白按 PegView.AnimationBounds 现算，
    // 这里的竖向余量只剩阴影（blur 24 + depth 6），相框顶 18、底 24 已含在 PegView 高度里。

    // 右边的两个“工具”也必须进 region，否则鼠标根本看不见它们。
    // 撤销钉在绳子带里（16..42），拖出时才让垃圾桶（4..50）顶掉它，二者不共存。
    private const double ChromeMarginRight = 10;
    private const double UndoWidth = 34;
    private const double UndoHeight = 26;
    private const double UndoTop = 16;
    private const double TrashWidth = 132;
    private const double TrashHeight = 46;
    private const double TrashTop = 4;

    private readonly ShotStore _store;
    private readonly Dictionary<Guid, PegView> _pegById = new();
    private readonly Dictionary<Guid, StackPeg> _stackById = new();
    private readonly List<PegView> _ordered = new();

    // ---- v1.2.5 批量多选 ----

    /// <summary>多选集合（本屏范围的用户操作）。有序列表保留点选顺序 = 叠放后的组序。</summary>
    private readonly List<Guid> _selection = new();
    private readonly List<Guid> _selectedGroups = new();
    private MergeUndoSnapshot? _lastMergeUndo;

    /// <summary>是否正处于「按住 Alt 多选、松开 Alt 立刻合并」会话中。</summary>
    private bool _altMergeSession;
    private IntPtr _altForeground;

    /// <summary>仅在 Alt 快速合并会话期间运行的轻量按键监听（25ms），松开 Alt 即停。</summary>
    private readonly DispatcherTimer _altWatchTimer;

    /// <summary>按需空格快速预览监听：仅在绳子展开且光标悬停有效卡片时挂载，离开立即卸载。</summary>
    private readonly LineSpaceHook _spaceHook = new();
    private PegView? _hoveredPeg;
    private StackPeg? _hoveredStack;
    private readonly HashSet<Guid> _liveShotIds = new();
    private readonly RopeVisual _rope = new() { IsHitTestVisible = false };
    private readonly Dictionary<FrameworkElement, double> _mountBaseTops = new();
    private readonly Spring _ropeBounce = new(0) { Target = 0, Damping = 14, Stiffness = 260 };
    private LineTone? _lastAutoTone;
    private readonly Spring _spring = new(-LineHeight) { Target = -LineHeight, Damping = 16 };

    /// <summary>滚动过渡的横向弹簧：接近临界阻尼（ζ≈0.97），顺滑减速落位、不生硬回弹。</summary>
    private readonly Spring _scrollSlide = new(0) { Damping = 28, Stiffness = 210 };
    private double _lastSlotSpacing = 200;
    private double _dragPreviewOffset;
    private bool _ropeDragging;

    /// <summary>翻页离场中的幽灵卡片：沿同一滑动弹簧继续滑出边缘并淡出缩放，避免凭空消失。</summary>
    private sealed class ExitingMount
    {
        public required FrameworkElement View;
        public double BaseLeft;
    }
    private readonly List<ExitingMount> _exitingMounts = new();

    /// <summary>
    /// 整排相框的过渡位移量（DIP）：越大越"跳"，越小越"滑"。
    /// v3.0 从 46 收到 44：滚一格只挪不到半个相框宽，滚轮切图更跟手。
    /// </summary>
    private const double ScrollSlideDistance = 44;

    // ---- 滚动惯性（v1.2.6）----
    //
    // 三件事，全部复用上面那条 _scrollSlide 位移通道，不新开动画计时器：
    //   1) 速度估算：用相邻两次滚轮的间隔折出"步/秒"，连滚越快位移越远（投影的离散版）。
    //   2) 滚动倾角：整排相框按速度倾斜（上限 ±6°），替代原先"滚动期把摆角压成 0"的僵直感。
    //   3) 橡皮筋：已经到边界还要推，位移按 o·D·0.55/(D+0.55|o|) 压缩——越推越硬。

    /// <summary>滚动倾角上限（度）。超过 6° 就像牌被甩出去了，不像"被推着走"。</summary>
    private const double MaxScrollTilt = 6;

    /// <summary>单次"推到头"的过冲量（DIP），与 ScrollSlideDistance 同量级。</summary>
    private const double RubberPush = 44;

    /// <summary>过冲累积上限（DIP）：再推也不会更远，只更硬。</summary>
    private const double RubberMax = 160;

    /// <summary>平滑后的滚动速度（步/秒）；两次滚轮间隔 &gt; 400 ms 视为停顿，从 0 重算。</summary>
    private double _scrollSpeed;

    /// <summary>上一次滚轮的 TickCount64，用于折速度。</summary>
    private long _lastScrollTick;

    /// <summary>当前滚动倾角目标（度，正 = 顺时针）。</summary>
    private double _scrollTilt;

    /// <summary>上次重建时已知的条目 ID 集合：用来精确识别「真正新入队的截图/便笺」。</summary>
    private readonly HashSet<Guid> _knownShotIds = new();

    /// <summary>
    /// 新进视口的相框的入场偏移（DIP）：从一侧轻滑进来，避免凭空闪现。
    /// v3.0 从 28 收到 24：入场滑动更短促，快速连续滚动时不会糊成一片。
    /// </summary>
    private const double ScrollEnterDistance = 24;
    private readonly DispatcherTimer _ticker;
    private readonly DispatcherTimer _retractTimer;
    private readonly ShelfScroll _shelf;
    private readonly Sillshot.Core.ViewportPage _viewport;
    /// <summary>常驻的光标轮询：条子静止时 ticker 会停，但"移开就收起"必须一直盯。</summary>
    private readonly DispatcherTimer _cursorWatch;
    private DateTime _lastTick;
    private Guid _lastNewestId;
    private int _lastCount = -1;
    private bool _rebuildQueued;
    private bool _dragActive;
    /// <summary>当前配色：true=亮色（深色桌面）。展开前采样桌面亮度决定。</summary>
    private bool _useLightForeground = true;
    /// <summary>当前配色档位（含中性灰）。</summary>
    private LineTone _tone = LineTone.Light;
    /// <summary>这次展开开始的时间戳（Environment.TickCount64）：配合自动收起的宽限期。</summary>
    private long _openedAtTick;
    private HwndSource? _source;
    private bool _closed;
    private int _loggedPegCount = -1;
    private double _loggedWidth = -1;

    /// <summary>滚动期摆动抑制状态（v0.3.6）：避免横向位移与 pendulum 打架。</summary>
    private bool _swaySuppressed;

    /// <summary>滚动停稳后延时解除摆动抑制（约 120ms），避免刚停又滚的抖动。</summary>
    private readonly DispatcherTimer _swayRelease;

    public bool IsOpen { get; private set; }

    /// <summary>窗口已关（重建/退出）：调用方不能再 Show 它。</summary>
    public bool IsClosed => _closed;

    /// <summary>每屏最多显示的挂载数（视口宽度）。由 ScreenManager 在读设置后传入。</summary>
    public int VisibleCount { get; set; } = 5;

    /// <summary>设置窗改了「每屏显示数」：原位更新并立即按新窗口重排（ViewOffset 随之 clamp）。</summary>
    public void SetVisibleCount(int count)
    {
        VisibleCount = Math.Clamp(count, 1, 20);
        if (_closed) return;
        RebuildPegs();
    }

    /// <summary>
    /// 视口起始下标：绳子上只渲染 [ViewOffset, ViewOffset+VisibleCount) 的条目。
    /// 写入时 clamp 到合法范围（由 <see cref="Sillshot.Core.ViewportPage"/> 保证）。
    /// </summary>
    public int ViewOffset => _viewport.Offset;

    /// <summary>
    /// 已渲染的可见条数（= min(VisibleCount, 剩余未滑的部分)），供布局/region 使用。
    /// </summary>
    public int ViewCount => _viewport.Count;

    /// <summary>本窗口所在显示器的物理边界与缩放；DPI/拓扑变化后由 ScreenManager 或 OnDpiChanged 更新。</summary>
    public ScreenGeometry Geometry { get; private set; }

    /// <summary>ScreenManager 填的显示器标识，只用于日志与重建时保持展开状态。</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>主屏那条线才响应托盘的“显示/隐藏”。</summary>
    public bool IsPrimary { get; init; }

    /// <summary>拖出相框时是否同时写临时 PNG 文件（受设置窗 WriteTempFiles 控制）。</summary>
    public bool AllowTempFiles { get; init; } = true;
    internal Func<bool>? BatchFilePolicy { get; init; }
    private bool CanStageBatch => BatchFilePolicy?.Invoke() ?? AllowTempFiles;

    /// <summary>绳子/夹子配色模式：auto / light / dark / grey（见 AppSettings.LineColorMode）。</summary>
    public string LineColorMode { get; init; } = LineColorModeValue.Auto;

    /// <summary>全进程共享的多显示器自动颜色调度器（由 ScreenManager 注入）。</summary>
    internal RopeColorScheduler? ColorScheduler { get; init; }

    /// <summary>当前绳索在窗口内的基准 Y（DIP），供采样器精确对齐绳索物理带。</summary>
    internal double EffectiveRopeBaseY => EffectiveRopeY;

    /// <summary>当前窗口是否需要参与自动背景颜色采样（隐藏、收起或手动模式时均跳过）。</summary>
    internal bool IsAutoColorEligible =>
        !_closed && IsVisible && IsOpen &&
        LineColorModeValue.Normalize(LineColorMode) == LineColorModeValue.Auto;

    /// <summary>拖拽、排序、叠放或图集展开期间暂时冻结自动颜色，交互结束后恢复。</summary>
    internal bool IsColorSamplingFrozen =>
        _dragSession is not null || _expandedStack is { IsExpanded: true };

    // X coordinates relative to this monitor's full-width physical sample strip.
    internal int GetClipExclusions(Span<(int StartX, int EndX)> ranges)
    {
        var count = 0;
        var scale = Geometry.Scale > 0 ? Geometry.Scale : 1.0;
        foreach (var mount in _orderedMounts)
        {
            if (count == ranges.Length) break;
            var center = Canvas.GetLeft(mount) + mount.Width * 0.5;
            if (!double.IsFinite(center) || mount.Visibility != Visibility.Visible) continue;
            var members = mount is StackPeg stack ? stack.MemberIds.Count : 1;
            var radius = MetalClipControl.WidthForCount(members) * 0.55 + 3;
            ranges[count++] = ((int)Math.Floor((center - radius) * scale),
                               (int)Math.Ceiling((center + radius) * scale));
        }
        return count;
    }

    private RopeColorStyle _currentRopeStyle = RopeColorStyle.LightOnDarkPreset;

    /// <summary>
    /// 相框/便笺的渲染选项（高度上限、便笺字体字号等），由 ScreenManager 从设置构造后传入。
    /// 每条线的所有相框共用一份快照；改设置要靠重建窗口生效（构造函数里已按它算好尺寸）。
    /// </summary>
    private readonly PegOptions _options;
    private PegOptions _effectiveOptions;

    private double ScreenScale => _effectiveOptions.ScreenScale;
    private double EffectiveRopeY => Math.Round(19.0 + 9.0 * ScreenScale);
    private double EffectiveRopeBandTop => Math.Max(4.0, EffectiveRopeY - 12.0 * ScreenScale);
    private double EffectiveRopeBandBottom => EffectiveRopeY + 14.0 * ScreenScale;

    public LineWindow(ScreenGeometry geometry, ShotStore store, PegOptions? options = null)
    {
        InitializeComponent();
        _store = store;
        _options = options ?? PegOptions.Default;
        Geometry = geometry;
        _effectiveOptions = _options.ForScreen(geometry);
        _rope.ThicknessScale = _options.RopeThicknessScale;
        _rope.BaseY = EffectiveRopeY;
        _viewport = new Sillshot.Core.ViewportPage(VisibleCount);
        _shelf = new ShelfScroll(this);

        // WPF 的 Left/Top/Width/Height 全是 DIP，这里只当作创建窗口时的提示；
        // 真实外框在 SourceInitialized 里用 SetWindowPos 按物理像素钉死。
        Left = geometry.Left / geometry.Scale;
        Top = geometry.Top / geometry.Scale;
        Width = geometry.DipWidth;
        Height = geometry.DipHeight;
        Slide.Y = -LineHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _ticker = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(8)
        };
        _ticker.Tick += OnTick;

        // 滚动停稳后 ~120ms 解除摆动抑制，恢复自然回摆。
        _swayRelease = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _swayRelease.Tick += (_, _) =>
        {
            _swayRelease.Stop();
            if (_closed) return;
            _swaySuppressed = false;
            foreach (var peg in _ordered) peg.SuppressSway = false;
            foreach (var stack in _stackById.Values) stack.SuppressMembersSway(false);
        };

        // 「离开收起」：鼠标移出条子后启动 400ms 计时，tick 到点且鼠标确已不在条子上才收起；
        // 鼠标一回到条子上就取消，防止误收正在操作/刚截完图鼠标还停在屏顶的条子。
        _retractTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(RetractDelayMs)
        };
        _retractTimer.Tick += OnRetractTick;

        // 条子静止时 _ticker 会停，所以"移开就收起"不能只挂在 ticker 上。
        // 这个轮询常驻（只在条子展开时工作），50ms 一次，够跟手又不费 CPU。
        _cursorWatch = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _cursorWatch.Tick += OnCursorWatch;

        _altWatchTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _altWatchTimer.Tick += OnAltWatchTick;

        _spaceHook.CanInterceptSpace = CanInterceptLineSpace;
        _spaceHook.SpaceTriggered = OnLineSpaceTriggered;
        _spaceHook.CopyTriggered = OnLineCtrlCTriggered;
        Sillshot.UI.QuickPreview.QuickPreviewService.Shared.StateChanged += OnQuickPreviewStateChanged;

        SourceInitialized += (_, _) =>
        {
            WindowChrome.MakeToolWindow(this);
            _source = (HwndSource)PresentationSource.FromVisual(this)!;
            _source.AddHook(NoActivateHook);
            ApplyPlacement(log: true);
            };

        // SourceInitialized 之后 WPF 还可能按自己的 DIP 尺寸再摆一次；Loaded 是最后一次纠偏。
        Loaded += (_, _) =>
        {
            ApplyPlacement(log: true);
            LayoutPegs();
        };

        // 窗口关掉后 timer 不能再碰已经拆掉的视觉树（重建时会换新条子）。
        Closed += (_, _) =>
        {
            if (_closed) return;
            _closed = true;
            _ticker.Stop();
            _ticker.Tick -= OnTick;
            _retractTimer.Stop();
            _retractTimer.Tick -= OnRetractTick;
            _cursorWatch.Stop();
            _cursorWatch.Tick -= OnCursorWatch;
            _altWatchTimer.Stop();
            _altWatchTimer.Tick -= OnAltWatchTick;
            _altMergeSession = false;
            CancelActiveDrag();
            _rope.StopColorTransition();
            ColorScheduler?.NotifyActivityChanged();
            _hoveredPeg = null;
            _hoveredStack = null;
            _spaceHook.Dispose();
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.StateChanged -= OnQuickPreviewStateChanged;
            UnsubscribeStore();
            _source?.RemoveHook(NoActivateHook);
            _source = null;
        };

        Stage.Children.Add(_rope);
        // 绳子位于所有相框之下；单层金属夹随相框刚性整体摆动。
        Panel.SetZIndex(_rope, int.MinValue);
        PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape)
            {
                if (_dragSession is not null)
                {
                    CancelActiveDrag();
                    ke.Handled = true;
                    return;
                }
                if (_altMergeSession || _selection.Count > 0 || _selectedGroups.Count > 0)
                {
                    ClearSelection();
                    ke.Handled = true;
                    return;
                }
                if (_expandedStack is { IsExpanded: true } exp)
                {
                    if (exp.HasMemberSelection) exp.ClearMemberSelection();
                    else exp.Collapse();
                    ke.Handled = true;
                    return;
                }
            }
            else if (ke.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control &&
                     _expandedStack is { IsExpanded: true } expStack &&
                     !IsUnifiedDragging && !LineMenu.IsAnyOpen &&
                     !Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen &&
                     (ReferenceEquals(_hoveredStack, expStack) || HitTestExpandAtCursor(expStack)))
            {
                expStack.SelectAllMembers();
                ke.Handled = true;
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && _dragSession is not null)
                CancelActiveDrag();
        };
        _store.Changed += OnStoreChanged;
        PreviewDragOver += OnNativeCardReturn;
        PreviewDrop += OnNativeCardReturn;
        PreviewDragLeave += (_, _) =>
        {
            if (ShotDragService.CurrentShotId.HasValue) ClearStackHighlight();
        };
        ShotDragService.DragStarted += OnDragStarted;
        ShotDragService.DragEnded += OnDragEnded;

        // 首帧不是“新图落下”：先把基线种好，避免刚建好的窗口重播落下动画并空转 ticker。
        _lastCount = _store.Shots.Count;
        _lastNewestId = NewestShotId();
        foreach (var s in _store.Shots)
        {
            _knownShotIds.Add(s.Id);
            _liveShotIds.Add(s.Id);
        }
        RebuildPegs();
    }

    /// <summary>
    /// 重建/退出时关掉窗口。从未 Show 过的窗口没有 HWND，直接退订即可，
    /// 避免对未创建的窗口调用 Close()。
    /// </summary>
    public void Dispose()
    {
        if (_closed) return;
        if (IsLoaded || IsVisible)
        {
            Close();   // Closed 处理器负责清理
            return;
        }

        _closed = true;
        _ticker.Stop();
        _ticker.Tick -= OnTick;
        _retractTimer.Stop();
        _retractTimer.Tick -= OnRetractTick;
        _cursorWatch.Stop();
        _cursorWatch.Tick -= OnCursorWatch;
        _altWatchTimer.Stop();
        _altWatchTimer.Tick -= OnAltWatchTick;
        _altMergeSession = false;
        CancelActiveDrag();
        _rope.StopColorTransition();
        ColorScheduler?.NotifyActivityChanged();
        _hoveredPeg = null;
        _hoveredStack = null;
        _spaceHook.Dispose();
        Sillshot.UI.QuickPreview.QuickPreviewService.Shared.StateChanged -= OnQuickPreviewStateChanged;
        UnsubscribeStore();
        _source?.RemoveHook(NoActivateHook);
        _source = null;
    }

    private void UnsubscribeStore()
    {
        _store.Changed -= OnStoreChanged;
        ShotDragService.DragStarted -= OnDragStarted;
        ShotDragService.DragEnded -= OnDragEnded;
    }

    /// <summary>
    /// 把窗口外框钉成显示器的物理像素矩形。WPF 的 DIP 尺寸不乘缩放；
    /// 只有这里用物理像素，且在 SourceInitialized / Loaded / DPI 变化后都要重新钉。
    /// </summary>
    private void ApplyPlacement(bool log)
    {
        if (_closed || _source is null) return;
        var hwnd = _source.Handle;
        if (hwnd == IntPtr.Zero) return;

        var g = Geometry;
        var ok = NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            g.Left, g.Top, g.Width, g.Height,
            NativeMethods.SWP_NOACTIVATE);

        if (!log) return;

        NativeMethods.GetWindowRect(hwnd, out var rect);
        var dpi = VisualTreeHelper.GetDpi(this);
        Log.Info(
            $"line 放置 device={DeviceName} bounds={g.PhysicalBounds} " +
            $"rect={rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top} " +
            $"actual={ActualWidth:0.##}x{ActualHeight:0.##}dip dpi={dpi.DpiScaleX:0.###} ok={ok}");
    }

    /// <summary>缩放变化：物理边界不变，DIP 尺寸和物理外框都要按新缩放重算。</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        var scale = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : Geometry.Scale;
        var prevScale = _effectiveOptions.ScreenScale;
        Geometry = Geometry.WithScale(scale);
        _effectiveOptions = _options.ForScreen(Geometry);
        _rope.BaseY = EffectiveRopeY;
        Width = Geometry.DipWidth;
        Height = Geometry.DipHeight;
        Log.Info($"line DPI 变化 device={DeviceName} {oldDpi.DpiScaleX:0.###}→{newDpi.DpiScaleX:0.###} " +
                 $"dip={Width:0.##}x{Height:0.##} uiScale={_effectiveOptions.ScreenScale:0.###}");

        ApplyPlacement(log: true);
        if (Math.Abs(_effectiveOptions.ScreenScale - prevScale) > 0.01)
        {
            foreach (var peg in _pegById.Values.ToList()) Stage.Children.Remove(peg);
            _pegById.Clear();
            foreach (var stack in _stackById.Values.ToList()) DetachStackPeg(stack);
            _stackById.Clear();
            RebuildPegs();
        }
        else
        {
            LayoutPegs();
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        // 同步快速预览服务：若当前有条目被删除，立即安全切邻或关闭预览。
        var currentIds = new HashSet<Guid>(_store.Shots.Select(s => s.Id));
        _lastMergeUndo = null; // 防止后续结构修改后仍把旧合并快照覆盖回去
        _selection.RemoveAll(id => !currentIds.Contains(id));
        _selectedGroups.RemoveAll(id => !_store.IsGroupAlive(id));
        if (Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen)
        {
            foreach (var oldId in _liveShotIds)
            {
                if (!currentIds.Contains(oldId))
                    Sillshot.UI.QuickPreview.QuickPreviewService.Shared.NotifyItemRemoved(oldId);
            }
        }
        _liveShotIds.Clear();
        foreach (var id in currentIds) _liveShotIds.Add(id);

        // Never commit indices computed against a stale layout after an external change.
        if (_dragSession is { HasStartedExternalDrag: false, HasCommitted: false })
            CancelActiveDrag();
        // 一次 store 变更只重建一次：连续 Changed（改钉 + 裁剪）合并到下一轮 UI 消息。
        if (_closed || _rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !_rebuildQueued) return;
            _rebuildQueued = false;
            RebuildPegs();
        }));
    }

    /// <summary>
    /// 把 store 的内容同步成 Canvas 上的相框。
    ///
    /// 顺序（v0.3.8 调整）：钉住的在前；组内**更早的在左、更新的在右**。
    /// 也就是说新内容从右边进来，符合"从左往右读时间"的直觉。
    /// </summary>
    private void RebuildPegs(int scrollStepDelta = 0)
    {
        if (_closed) return;

        // 消费 ShotStore 统一手动排序真源（钉住区在前，同分区内按用户手动 SortOrder 升序）。
        // 若当前拖拽会话引用的对象已被外部删除，先安全取消拖拽避免脏状态。
        if (_dragSession is { HasStartedExternalDrag: false } ds)
        {
            bool stillExists = ds.ShotId is { } sid
                ? _store.FindById(sid) is not null
                : ds.GroupId is { } gid && _store.IsGroupAlive(gid);
            if (!stillExists) CancelActiveDrag();
        }

        var orderedSlots = _store.GetOrderedSlots();
        var slots = orderedSlots
            .Select(s => (s.ShotId, s.GroupId, Members: s.Members, s.Pinned))
            .ToList();

        var newestId = NewestShotId();

        // 视口分页：只有 [ViewOffset, ViewOffset+VisibleCount) 的占位被渲染。
        _viewport.VisibleCount = Math.Clamp(VisibleCount, 1, 20);
        _viewport.SetLength(slots.Count);

        // 有真正新入队的截图/便笺时（不受叠放组槽位数变少或满容量淘汰影响），自动跳回最新一张所在页。
        var hasNewNewest = scrollStepDelta == 0 && newestId != Guid.Empty && !_knownShotIds.Contains(newestId);
        if (hasNewNewest)
        {
            var newestIndex = slots.FindIndex(x => x.ShotId == newestId);
            if (newestIndex >= 0 && _viewport.JumpToItem(newestIndex))
            {
                _scrollSlide.JumpTo(0);
                Log.Debug($"跳转到新图 index={newestIndex} viewOffset={_viewport.Offset}");
            }
        }

        var windowStart = _viewport.Offset;
        var window = slots.Skip(windowStart).Take(_viewport.Count).ToList();

        var curOffset = _ropeDragging ? _dragPreviewOffset : _scrollSlide.Value;
        var exitShift = scrollStepDelta * _lastSlotSpacing;
        if (scrollStepDelta != 0)
        {
            foreach (var m in _exitingMounts) m.BaseLeft -= exitShift;
        }

        // 拆掉不再可见的挂载位（翻页时转为离场幽灵平滑滑出淡出，普通增删直接移除）。
        var keepPeg = new HashSet<Guid>(window.Where(x => x.ShotId is not null).Select(x => x.ShotId!.Value));
        foreach (var id in _pegById.Keys.Where(k => !keepPeg.Contains(k)).ToList())
        {
            var peg = _pegById[id];
            if (ReferenceEquals(peg, _draggedElement) && _dragSession is { HasCommitted: false }) continue;
            _pegById.Remove(id);
            if (scrollStepDelta != 0 && IsVisible)
            {
                var left = Canvas.GetLeft(peg);
                if (double.IsNaN(left)) left = 0;
                StartExitMount(peg, (left - curOffset) - exitShift);
            }
            else
            {
                Stage.Children.Remove(peg);
            }
        }
        var keepStack = new HashSet<Guid>(window.Where(x => x.GroupId is not null).Select(x => x.GroupId!.Value));
        foreach (var id in _stackById.Keys.Where(k => !keepStack.Contains(k)).ToList())
        {
            var stack = _stackById[id];
            if (ReferenceEquals(stack, _draggedElement) && _dragSession is { HasCommitted: false }) continue;
            _stackById.Remove(id);
            if (scrollStepDelta != 0 && IsVisible)
            {
                var left = Canvas.GetLeft(stack);
                if (double.IsNaN(left)) left = 0;
                DetachStackPeg(stack, removeFromStage: false);
                StartExitMount(stack, (left - curOffset) - exitShift);
            }
            else
            {
                DetachStackPeg(stack);
            }
        }

        var newestZ = slots.Count + 1;
        _ordered.Clear();
        _stackSlots.Clear();
        _orderedMounts.Clear();
        var slotIdx = 0;
        foreach (var slot in window)
        {
            if (slot.ShotId is { } sid)
            {
                var shot = _store.Shots.First(s => s.Id == sid);
                if (!_pegById.TryGetValue(sid, out var peg))
                {
                    peg = new PegView(shot, _store, AllowTempFiles, _effectiveOptions) { Tone = _tone };
                    peg.AnimationNeeded += StartTicking;
                    peg.SelectionToggleRequested += OnSelectionToggleRequested;
                    peg.AltSelectionToggleRequested += OnAltSelectionToggleRequested;
                    peg.QuickPreviewRequested += id => OpenLineQuickPreview(id, explicitStack: null, toggle: false);
                    peg.UnifiedEditRequested += (id, mode) => OpenLineQuickPreview(id, explicitStack: null, initialMode: mode);
                    peg.HoverStateChanged += OnPegHoverChanged;
                    peg.StackMenuRequested = GetStackMenuAction;
                    peg.StackSelectionCount = () => ResolveSelectedUniqueShots().Count;
                    peg.GroupMenuRequested = GetGroupMenuAction;
                    peg.MultiSelectContextMenuHandler = (owner, id) => TryShowMultiSelectionMenu(owner, id, null);
                    peg.GroupDropHandler = OnGroupDropRequested;
                    WirePegUnifiedDrag(peg);
                    peg.AttachSelectionBadge();
                    _pegById.Add(sid, peg);
                    Stage.Children.Add(peg);
                }
                else
                {
                    peg.RefreshPinned();
                }
                peg.SetSelected(_selection.Contains(sid));
                Panel.SetZIndex(peg, sid == newestId ? newestZ : slots.Count - slotIdx);
                _ordered.Add(peg);
                _orderedMounts.Add(peg);
            }
            else if (slot.GroupId is { } gid)
            {
                var members = slot.Members;
                if (!_stackById.TryGetValue(gid, out var stack))
                {
                    stack = new StackPeg(_store, members.Select(m => m.Id).ToList(), _effectiveOptions)
                    {
                        GroupId = gid,
                        Tone = _tone,
                        GroupMenuRequested = GetGroupMenuAction,
                    };
                    stack.StackDragRequested += OnStackDragRequested;
                    stack.GroupSelectionToggleRequested += OnGroupSelectionToggleRequested;
                    stack.AltGroupSelectionToggleRequested += OnAltGroupSelectionToggleRequested;
                    stack.MultiSelectContextMenuHandler = (owner, id) => TryShowMultiSelectionMenu(owner, null, id);
                    stack.TransientHintRequested = ShowTransientHint;
                    stack.CanStageBatch = () => CanStageBatch;
                    stack.MemberSelectionChanged = RefreshSelectionBadges;
                    stack.AltMemberToggle = id =>
                    {
                        if (!_altMergeSession) ClearSelection();
                        stack.ToggleMemberSelection(id);
                        ContinueOrFinishAltMergeSession();
                    };
                    stack.MemberBatchMenu = (owner, id) =>
                        (_selection.Count != 0 || _selectedGroups.Count != 0) &&
                        TryShowMultiSelectionMenu(owner, id, null);
                    stack.MoveClip = (group, dx) =>
                    {
                        var index = _store.GetOrderedSlots().ToList().FindIndex(x => x.GroupId == group);
                        var step = (int)Math.Round(dx / Math.Max(60, _lastSlotSpacing));
                        if (index >= 0 && step != 0) _store.ReorderSlot(null, group, index + step);
                    };
                    stack.MemberDetached += OnStackMemberDetached;
                    stack.HoverStateChanged += OnStackHoverChanged;
                    stack.MemberHoverStateChanged += OnPegHoverChanged;
                    stack.StackPreviewRequested += (st, sid) => OpenLineQuickPreview(sid, explicitStack: st, toggle: false);
                    stack.StackEditRequested += (st, sid, mode) => OpenLineQuickPreview(sid, explicitStack: st, initialMode: mode);
                    WireStackUnifiedDrag(stack);
                    RegisterStackPeg(stack);
                    _stackById.Add(gid, stack);
                    Stage.Children.Add(stack);
                    // 拖拽叠放原地合拢时播放克制的 ≤2° 落位微摆（绝不猛甩 -15° 造成视觉闪烁）。
                    if (IsVisible)
                    {
                        if (_suppressNextStackDrop) stack.PlaySettleFeedback(1.8);
                        else stack.PlayDrop();
                    }
                    // v1.2.5 加固：立即按显式尺寸强制测量+排列。
                    // Canvas 的布局 pass 由窗口驱动,新子元素首帧前 ActualWidth=0;
                    // 这里主动跑一遍,保证当帧即可见、可命中,不依赖下一帧布局。
                    stack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    stack.Arrange(new Rect(new Point(0, 0), new Size(stack.Width, stack.Height)));
                }
                else
                {
                    stack.RefreshMembers(members.Select(m => m.Id).ToList());
                }
                stack.SetGroupSelected(_selectedGroups.Contains(gid));
                Panel.SetZIndex(stack, slots.Count - slotIdx);
                _stackSlots.Add(stack);
                _orderedMounts.Add(stack);
            }
            slotIdx++;
        }

        LayoutPegs();

        // 只有"真正新入队"才播落下与绳子轻沉回弹（连续触发自动合并，不叠加震动）。
        if (IsVisible && hasNewNewest)
        {
            if (_pegById.TryGetValue(newestId, out var newestPeg))
            {
                newestPeg.PlayDrop();
                TriggerRopeBounce(3.0);
                StartTicking();
            }
        }
        else if (IsVisible && _lastCount > 0 && _store.Shots.Count < _lastCount)
        {
            TriggerRopeBounce(-2.5);
            StartTicking();
        }

        _lastCount = _store.Shots.Count;
        _lastNewestId = newestId;
        _knownShotIds.Clear();
        foreach (var s in _store.Shots) _knownShotIds.Add(s.Id);
    }

    /// <summary>本次布局渲染出来的叠放位（LayoutPegs 用）。</summary>
    private readonly List<StackPeg> _stackSlots = new();

    /// <summary>按 slots 归并顺序排列的混合挂载位（独立相框 + 叠放组），保证排布顺序与分页一致。</summary>
    private readonly List<FrameworkElement> _orderedMounts = new();

    /// <summary>展开/收起引起的组布局失效：重排挂载位（保留给旧调用点，现由 RegisterStackPeg 的委托承担）。</summary>
    private void OnStackLayoutInvalidated()
    {
        if (_closed) return;
        LayoutPegs();
        StartTicking();
    }

    /// <summary>store 里“最新”的那张（创建时间最近；同一时刻取列表靠后的）。</summary>
    private Guid NewestShotId()
    {
        return _store.Shots
            .Select((shot, index) => (Shot: shot, Index: index))
            .OrderByDescending(x => x.Shot.CreatedAt)
            .ThenByDescending(x => x.Index)
            .Select(x => x.Shot.Id)
            .FirstOrDefault();
    }

    private void LayoutPegs()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(width) || width < 0) width = 0;

        // v1.2.5：挂载位 = 独立相框 + 叠放组，严格按 _orderedMounts（slots 归并序）排布。
        // ⚠ mountW 一律用 declared 尺寸——ActualWidth 在新元素首帧布局前恒为 0,
        //   读它会把组宽算成 0、整排挤到同一个点("错位/点不开"的来源之一)。
        var mounts = new List<(FrameworkElement View, double MountWidth, double MountHeight)>();
        _stackSlots.Clear();
        foreach (var el in _orderedMounts)
        {
            if (el is PegView peg)
            {
                mounts.Add((peg, peg.FrameBounds.Width + peg.EffectiveShadowSide * 2, peg.Height));
            }
            else if (el is StackPeg stack && Stage.Children.Contains(stack))
            {
                _stackSlots.Add(stack);
                mounts.Add((stack, stack.Width, stack.Height));
                Log.Debug($"stack 挂载 group={stack.GroupId} size={stack.ActualWidth:0.#}x{stack.ActualHeight:0.#} " +
                          $"declared={stack.Width:0.#}x{stack.Height:0.#} state={stack.State}");
            }
        }

        _mountBaseTops.Clear();
        if (mounts.Count == 0)
        {
            _rope.BaseY = EffectiveRopeY;
            _rope.Layout(width, Array.Empty<double>());
            UpdateChrome();
            LogPegLayout(width);
            return;
        }

        var side = Math.Round(24.0 * ScreenScale);
        var maxMount = mounts.Max(m => m.MountWidth);
        var usable = Math.Max(0, width - side * 2 - maxMount);

        // 展开的组需要横向呼吸空间：与相邻占位的最小间距放大（规划 5.1）。
        var expandedBonus = mounts.Any(m => m.View is StackPeg { IsExpanded: true }) ? Math.Round(60.0 * ScreenScale) : 0;

        // 空间不够时允许相框叠压（步长缩小），但绝不飞到屏幕外；空间富余时也不摊得太开。
        var maxSpacing = Math.Round(260.0 * ScreenScale);
        var spacing = mounts.Count > 1 ? Math.Min(maxSpacing, usable / (mounts.Count - 1)) : 0;
        // 整排水平居中，并在窄屏时保底间距，避免摆动时两两叠压。
        var minSpacing = maxMount * 1.2 + expandedBonus;
        if (mounts.Count > 1)
        {
            spacing = Math.Min(maxSpacing, Math.Max(minSpacing, usable / (mounts.Count - 1)));
            _lastSlotSpacing = spacing;
        }
        else
        {
            _lastSlotSpacing = Math.Max(Math.Round(140.0 * ScreenScale), maxMount * 1.2);
        }
        var rowWidth = (mounts.Count - 1) * spacing + maxMount;
        var startX = Math.Max(side, (width - rowWidth) / 2);

        var centers = new List<double>(mounts.Count);
        // 悬垂：挂载越多（weight 越大）绳子中段坠得越柔和自然，并随屏幕比例缩放。
        var weight = _store.Shots.Count;
        var maxSag = SuspensionLine.MaxSag(width, weight, baseSag: 4.8 * ScreenScale, capacity: 28);
        var sags = new double[mounts.Count];
        _rope.BaseY = EffectiveRopeY;
        for (var i = 0; i < mounts.Count; i++)
        {
            var (view, mountW, mountH) = mounts[i];
            var center = startX + maxMount / 2 + i * spacing;
            centers.Add(center);

            // v1.2.5 修复"错位"：ApplyScrollOffset 按每个相框自己的 CenterX 重算
            // Canvas.Left，CenterX 没写就会全回到 0 基准——横向一滚叠放位和普通相框
            // 就全部错位。挂载位统一回填 CenterX（StackPeg 也走同一通道）。
            if (view is PegView pv) pv.CenterX = center;
            if (view is StackPeg sp) sp.MountCenterX = center;

            Canvas.SetLeft(view, center - mountW / 2);

            // 展开组从挂载点纵向向下长出：顶部对齐绳锚，向下延伸由 StackPeg 自己的
            // Height 承载（LayoutExpanded 已按窗口张数算好）。
            var anchorInMount = view switch
            {
                PegView pegView => pegView.AnchorYInPeg,
                StackPeg stackPeg => stackPeg.AnchorYInStack,
                _ => PegView.ClipTop + PegView.ClipHeight / 2,
            };
            sags[i] = SuspensionLine.SagAt(width / 2, maxSag, width, center);
            var baseTop = EffectiveRopeY + sags[i] - anchorInMount;
            _mountBaseTops[view] = baseTop;
            Canvas.SetTop(view, baseTop + _ropeBounce.Value);
        }

        _rope.Layout(width, centers, sags);
        if (!IsColorSamplingFrozen) SyncClipsAdaptiveBackground(_currentRopeStyle, _tone);
        UpdateChrome();
        LogPegLayout(width);
    }

    private void TriggerRopeBounce(double impulseOffset)
    {
        if (UI.Apple.Motion.Reduced) return;
        // 连续快速截图/删除时合并到同一弹簧，钳制在 ±4 DIP 内避免持续震荡。
        var next = Math.Clamp(_ropeBounce.Value + impulseOffset, -4.0, 4.0);
        _ropeBounce.JumpTo(next);
        _ropeBounce.Target = 0;
        _rope.BounceOffset = next;
    }

    /// <summary>从 Stage 上的现存 StackPeg 收集挂载位（含展开加高的实际高度）。</summary>
    private void CollectStacks(List<(FrameworkElement View, double MountWidth, double MountHeight)> mounts)
    {
        foreach (var kv in _stackById)
        {
            var stack = kv.Value;
            if (!Stage.Children.Contains(stack)) continue;
            _stackSlots.Add(stack);
            // mountW 用 declared：ActualWidth 在首帧布局前是 0,不能用。
            mounts.Add((stack, stack.Width, stack.Height));
            Log.Debug($"stack 挂载 group={kv.Key} size={stack.ActualWidth:0.#}x{stack.ActualHeight:0.#} " +
                      $"declared={stack.Width:0.#}x{stack.Height:0.#} state={stack.State}");
        }
    }

    /// <summary>相框数量或条子宽度变化时记一行，方便从日志核对“都在屏内”。</summary>
    private void LogPegLayout(double width)
    {
        if (_ordered.Count == _loggedPegCount && Math.Abs(width - _loggedWidth) <= 0.5) return;
        _loggedPegCount = _ordered.Count;
        _loggedWidth = width;
        var right = _ordered.Count > 0
            ? _ordered.Max(p => Canvas.GetLeft(p) + p.Width)
            : 0;
        Log.Info($"line 相框布局 device={DeviceName} n={_ordered.Count} " +
                 $"width={width:0.##}dip right={right:0.##}dip");
    }

    // ---------------- v1.2.5 批量多选与叠放 ----------------

    private List<LineSelectionItem> BuildSelectionItems()
    {
        var items = new List<LineSelectionItem>(_selection.Count + _selectedGroups.Count);
        foreach (var gid in _selectedGroups)
        {
            if (_store.IsGroupAlive(gid)) items.Add(LineSelectionItem.ForGroup(gid));
        }
        foreach (var sid in _selection)
        {
            if (_store.FindById(sid) is not null) items.Add(LineSelectionItem.ForShot(sid));
        }
        if (_expandedStack is { HasMemberSelection: true } expanded)
            foreach (var id in expanded.MemberIds)
                if (expanded.IsMemberSelected(id)) items.Add(LineSelectionItem.ForShot(id));
        return items;
    }

    internal IReadOnlyList<Shot> ResolveSelectedUniqueShots() =>
        ShotBatchOperations.ResolveUniqueShots(_store, BuildSelectionItems());

    internal bool IsShotInMultiSelection(Guid shotId) =>
        (_selection.Contains(shotId) || _expandedStack?.IsMemberSelected(shotId) == true) && ResolveSelectedUniqueShots().Count >= 2;

    internal bool IsGroupInMultiSelection(Guid groupId) =>
        _selectedGroups.Contains(groupId) && ResolveSelectedUniqueShots().Count >= 2;

    /// <summary>Ctrl+单击 / 菜单「加入/取消多选」：切换独立卡片选择集并刷新徽章。</summary>
    private void OnSelectionToggleRequested(Guid shotId)
    {
        if (!_selection.Remove(shotId))
            _selection.Add(shotId);
        RefreshSelectionBadges();
        Log.Debug($"多选变更 unique={ResolveSelectedUniqueShots().Count}");
    }

    /// <summary>收起态图集 Ctrl+单击 / 菜单「加入多选」：切换整组临时多选态。</summary>
    private void OnGroupSelectionToggleRequested(Guid groupId)
    {
        if (!_selectedGroups.Remove(groupId))
            _selectedGroups.Add(groupId);
        RefreshSelectionBadges();
        Log.Debug($"图集多选变更 unique={ResolveSelectedUniqueShots().Count}");
    }

    /// <summary>按住 Alt+单击独立卡片：加入/移出 Alt 快速合并会话；松开 Alt 后自动合并。</summary>
    private void OnAltSelectionToggleRequested(Guid shotId)
    {
        if (!_altMergeSession) ClearSelection();
        if (!_selection.Remove(shotId))
            _selection.Add(shotId);
        ContinueOrFinishAltMergeSession();
    }

    /// <summary>按住 Alt+单击图集：加入/移出 Alt 快速合并会话（支持多图集与独立图混合合并）。</summary>
    private void OnAltGroupSelectionToggleRequested(Guid groupId)
    {
        if (!_altMergeSession) ClearSelection();
        if (!_selectedGroups.Remove(groupId))
            _selectedGroups.Add(groupId);
        ContinueOrFinishAltMergeSession();
    }

    private void ContinueOrFinishAltMergeSession()
    {
        if (NativeMethods.IsAltPressed())
        {
            if (!_altMergeSession) _altForeground = NativeMethods.GetForegroundWindow();
            _altMergeSession = true;
            _retractTimer.Stop();
            if (!_altWatchTimer.IsEnabled) _altWatchTimer.Start();
            RefreshSelectionBadges();
            Log.Debug($"Alt 快速组合 unique={ResolveSelectedUniqueShots().Count}");
        }
        else
        {
            RefreshSelectionBadges();
            CompleteAltMergeSession();
        }
    }

    /// <summary>轮询物理 Alt 键态（仅在 Alt 快速合并会话期间运行），松开后立即触发合并。</summary>
    private void OnAltWatchTick(object? sender, EventArgs e)
    {
        if (_closed || !IsOpen || !_altMergeSession)
        {
            _altWatchTimer.Stop();
            _altMergeSession = false;
            return;
        }

        // 绳窗不激活：Esc 和切走窗口未必会产生本窗键盘事件。
        if (NativeMethods.GetAsyncKeyState(0x1B) < 0 ||
            NativeMethods.GetForegroundWindow() != _altForeground)
        {
            ClearSelection();
            return;
        }
        if (!NativeMethods.IsAltPressed())
            CompleteAltMergeSession();
    }

    /// <summary>松开 Alt 结束快速组合：去重 ≥2 项（且不全在同一图集内）立即合并，仅 1 项不做结构修改。</summary>
    private void CompleteAltMergeSession()
    {
        _altWatchTimer.Stop();
        _altMergeSession = false;

        var items = BuildSelectionItems();
        var uniqueCount = ShotBatchOperations.CountUniqueShots(_store, items);
        if (uniqueCount >= 2 && items.Count >= 2)
        {
            StackSelection(clearOnMixed: true);
        }
        else
        {
            ClearSelection();
        }
    }

    /// <summary>按选择集刷新各独立卡片与图集的蓝色勾选态与顶部数量提示。</summary>
    private void RefreshSelectionBadges()
    {
        var uniqueCount = ResolveSelectedUniqueShots().Count;
        SelectedCountBadge.Visibility = uniqueCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedCountText.Text = _altMergeSession
            ? $"松开 Alt 合并 · {uniqueCount} 张"
            : $"已选 {uniqueCount} 张";

        for (var i = 0; i < _selection.Count; i++)
        {
            if (_pegById.TryGetValue(_selection[i], out var peg))
            {
                peg.SelectionOrder = i + 1;
                peg.SetSelected(true);
            }
        }
        foreach (var kv in _pegById)
        {
            if (!_selection.Contains(kv.Key)) kv.Value.SetSelected(false);
        }
        foreach (var kv in _stackById)
        {
            kv.Value.SetGroupSelected(_selectedGroups.Contains(kv.Key));
        }
    }

    /// <summary>清空全部多选（独立卡片与图集）并撤徽章。</summary>
    private void ClearSelection()
    {
        _altWatchTimer.Stop();
        _altMergeSession = false;
        _selection.Clear();
        _selectedGroups.Clear();
        _expandedStack?.ClearMemberSelection();
        RefreshSelectionBadges();
    }

    /// <summary>统一合并当前多选集合（支持多图、多图集及混合合并，保留原顺序与钉住态，支持撤销）。</summary>
    private void StackSelection() => StackSelection(clearOnMixed: false);

    private void StackSelection(bool clearOnMixed)
    {
        var items = BuildSelectionItems();
        var unique = ShotBatchOperations.ResolveUniqueShots(_store, items);
        if (unique.Count < 2)
        {
            ShowTransientHint("先选中至少两张再合并");
            if (clearOnMixed) ClearSelection();
            return;
        }

        var groupId = _store.MergeSelectionIntoGroup(items, out var undoSnapshot);
        if (groupId is null)
        {
            if (clearOnMixed) ClearSelection();
            return;
        }

        _lastMergeUndo = undoSnapshot;
        ClearSelection();
        UpdateChrome();
        ShowTransientHint($"已合并为图集 · {unique.Count} 张（可撤销）");
        Log.Info($"混合合并图集成功 group={groupId} n={unique.Count}");
    }

    /// <summary>多选状态下右键任意已选项目，展示针对整个选择集合的统一右键菜单。</summary>
    private bool TryShowMultiSelectionMenu(FrameworkElement owner, Guid? shotId, Guid? groupId)
    {
        bool isMemberOfSelection = (shotId is { } sid && _selection.Contains(sid)) ||
                                   (groupId is { } gid && _selectedGroups.Contains(gid));
        if (shotId is { } mid && _expandedStack?.IsMemberSelected(mid) == true) isMemberOfSelection = true;
        if (!isMemberOfSelection) { ClearSelection(); return false; }

        var items = BuildSelectionItems();
        var uniqueShots = ShotBatchOperations.ResolveUniqueShots(_store, items);
        if (uniqueShots.Count < 2) return false;

        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

        var header = new MenuItem
        {
            Header = $"已选择 {uniqueShots.Count} 张图片",
            IsEnabled = false,
            FontWeight = FontWeights.SemiBold,
        };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());

        var copySel = new MenuItem { Header = "复制所选    Ctrl+C" };
        copySel.Click += async (_, _) =>
        {
            var res = await Sillshot.Services.BatchExportService.CopyShotsToClipboardAsync(uniqueShots, CanStageBatch);
            if (res.Success)
            {
                var msg = res.SkippedCount > 0
                    ? $"已复制 {res.CopiedCount} 张图片（跳过 {res.SkippedCount} 项不可用）"
                    : $"已复制 {res.CopiedCount} 张图片";
                ShowTransientHint(msg);
            }
            else ShowTransientHint(res.Error ?? "复制失败");
        };
        menu.Items.Add(copySel);

        var exportSel = new MenuItem { Header = "导出所选…" };
        exportSel.Click += async (_, _) =>
        {
            var (exported, skipped, _) = await Sillshot.Services.BatchExportService.ExportShotsToFolderAsync(uniqueShots);
            if (exported > 0)
            {
                ShowTransientHint(skipped > 0
                    ? $"已导出 {exported} 项（跳过 {skipped} 项不可用）"
                    : $"已导出 {exported} 项");
            }
        };
        menu.Items.Add(exportSel);

        var mergeSel = new MenuItem { Header = "合并为图集", IsEnabled = items.Count > 1 && (uniqueShots.Any(x => x.GroupId == null) || uniqueShots.Select(x => x.GroupId).Distinct().Count() > 1) };
        mergeSel.Click += (_, _) => StackSelection(clearOnMixed: true);
        menu.Items.Add(mergeSel);

        menu.Items.Add(new Separator());

        var cancelSel = new MenuItem { Header = "取消选中    Esc" };
        cancelSel.Click += (_, _) => ClearSelection();
        menu.Items.Add(cancelSel);

        var removeSel = new MenuItem { Header = "移除所选" };
        removeSel.Click += (_, _) =>
        {
            var n = _store.RemoveSelectionBatch(items);
            ClearSelection();
            if (n > 0) ShowTransientHint($"已移除 {n} 项（可撤销）");
        };
        menu.Items.Add(removeSel);

        LineMenu.Show(owner, menu);
        return true;
    }

    /// <summary>
    /// 一张相框被拖到另一张相框上：把两张叠成一组（v1.2.6 P2-1）。
    ///
    /// 两张都可能已经在别的组里，直接 Stack 会在旧组留下 GroupId 指向自己、
    /// GroupOrder 却断档的成员。所以先各自从旧组里摘出来，再新建组。
    /// </summary>
    private void OnGroupDropRequested(Guid targetShotId, Guid sourceShotId)
    {
        try
        {
            if (targetShotId == sourceShotId) return;

            var groupId = _store.StackByDrag(sourceShotId, targetShotId, null);
            if (groupId is null)
            {
                ShowTransientHint("这两张无法叠放（可能已被清理）");
                return;
            }

            RebuildPegs();
            Log.Info($"拖入成组 group={groupId} target={targetShotId} source={sourceShotId}");
        }
        catch (Exception ex)
        {
            Log.Error($"拖入成组失败 target={targetShotId} source={sourceShotId}", ex);
        }
    }

    /// <summary>把新造的 StackPeg 接进绳层（RebuildPegs 建组时调用）。</summary>
    private void WireStackPeg(StackPeg stack)
    {
        RegisterStackPeg(stack);
    }

    /// <summary>
    /// 右键已有多选集的相框时，菜单顶部出现「叠放这 N 张」入口。
    /// 由 PegView.ShowMenu 在选择集 ≥2 时通过回调询问绳层（v1.2.5 规划 2.2）。
    /// 返回 null 表示不显示该项（选择不足或类型混杂——混杂时由 UI 显禁用项）。
    /// </summary>
    public (int Count, string Header, Action Run)? GetStackMenuAction(Guid forShotId)
    {
        if (_selection.Count < 2) return null;
        if (!_selection.Contains(forShotId)) return null;

        var kinds = _selection
            .Select(id => _store.FindById(id)?.Kind)
            .Where(k => k is not null)
            .Select(k => k!.Value)
            .Distinct()
            .ToList();
        // 混杂：不给叠放项（PegView 层显禁用提示项）。
        if (kinds.Count > 1) return null;

        var kindText = kinds[0] == ShotKind.Image ? "图" : "便笺";
        return (_selection.Count, $"叠放这 {_selection.Count} 张{kindText}", StackSelection);
    }

    /// <summary>
    /// 组内成员的「从组中取出这一张」（v1.2.6 P1-2 的菜单入口）。
    /// 与展开态把成员拖出去走同一个存储语义，剩下的自动上移补齐、剩 1 张自动解散。
    /// </summary>
    public (string Header, Action Run)? GetGroupMenuAction(Guid forShotId)
    {
        var shot = _store.FindById(forShotId);
        if (shot?.GroupId is not { } gid) return null;
        var members = _store.GetGroup(gid);
        if (members.Count < 2) return null;

        var left = members.Count - 1;
        return ($"从组中取出这一张（剩 {left} 张）", () =>
        {
            var stillAlive = _store.DetachMember(gid, forShotId);
            Log.Info($"菜单取出成员 group={gid} shot={forShotId} → {(stillAlive ? "组仍有效" : "组已解散")}");
            RebuildPegs();
        });
    }

    /// <summary>短暂提示气泡（类型隔离校验等），1.8s 自动消失，不需要用户点。</summary>
    private void ShowTransientHint(string message)
    {
        var hint = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8, 14, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 70, 0, 0),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = message,
                Foreground = Brushes.White,
                FontSize = 13,
            },
        };
        Panel.SetZIndex(hint, int.MaxValue);
        Root.Children.Add(hint);

        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1800),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var anim = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
            anim.Completed += (_, _) => Root.Children.Remove(hint);
            hint.BeginAnimation(OpacityProperty, anim);
        };
        timer.Start();
    }


    /// <summary>
    /// 右边工具区的可见性：拖出时只有垃圾桶，平时只有（可撤销时）↩。
    /// 改完必须调用 LayoutPegs 重新定位。
    /// </summary>
    private void UpdateChrome()
    {
        if (_closed) return;

        TrashZone.Visibility = _dragActive && !ShotDragService.IsBatchDragging ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.Visibility = !_dragActive && (_store.CanUndo || _lastMergeUndo is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // 拖出 = 全局 OLE 拖拽：拖动期间鼠标会离开本窗口，只有 DragStarted/DragEnded 这对事件
    // 能可靠地界定“垃圾桶该不该存在”。
    private void OnDragStarted(Guid shotId)
    {
        if (_closed) return;
        _dragActive = true;
        UpdateChrome();
    }

    private void OnDragEnded()
    {
        if (_closed) return;
        _dragActive = false;
        UpdateChrome();
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_lastMergeUndo is { } mergeSnap)
            {
                _lastMergeUndo = null;
                if (_store.UndoMerge(mergeSnap))
                {
                    UpdateChrome();
                    ShowTransientHint("已撤销图集合并");
                    Log.Info("撤销上一次图集合并成功");
                    return;
                }
            }

            // v1.2.5：撤销栈顶若是一组的成员，按组恢复（撤销粒度 = 组）。
            var groupRestored = _store.UndoGroup();
            if (groupRestored > 0)
            {
                Log.Info($"撤销成功：恢复一个叠放组 n={groupRestored}");
            }
            else
            {
                var restored = _store.Undo();
                Log.Info(restored ? "撤销成功：恢复一张截图" : "撤销未生效：目标已被淘汰或已无可撤销项");
            }
        }
        catch (Exception ex)
        {
            Log.Error("撤销失败", ex);
        }

        // Undo 失败（目标被淘汰）时 store 不发 Changed，撤销按钮得自己刷新。
        UpdateChrome();
    }

    private void OnTrashDragOver(object sender, DragEventArgs e)
    {
        // v1.2.5：单张与整组拖拽都接（垃圾桶按当前拖拽对象决定）。
        e.Effects = _dragActive &&
                    (ShotDragService.CurrentShotId is not null || ShotDragService.CurrentGroupId is not null)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnTrashDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!_dragActive) return;

        // v1.2.5：整组拖入 → RemoveGroup（撤销粒度 = 组，一次 Ctrl+Z 全恢复）。
        if (ShotDragService.CurrentGroupId is { } gid)
        {
            var removed = _store.RemoveGroup(gid);
            e.Effects = DragDropEffects.Copy;
            Log.Info($"拖入垃圾桶(整组) group={gid} 移除={removed} 可撤销={_store.CanUndo}");
            return;
        }

        var id = ShotDragService.CurrentShotId;
        if (id is null) return;

        var removed1 = _store.Remove(id.Value);
        e.Effects = DragDropEffects.Copy;
        Log.Info($"拖入垃圾桶 shot={id} 移除={removed1} 可撤销={_store.CanUndo}");
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        // 自己拖出去的那次不算拖入：否则把相框拖回条子上会复制出一张重复图。
        var incoming = !_dragActive && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = incoming ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        try
        {
            e.Handled = true;
            if (_dragActive || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

            // 只认图片扩展名；null/空列表/不支持的类型都安静拒绝。
            var path = ImageFileFilter.FirstSupported(files);
            if (path is null)
            {
                Log.Info("拖入被忽略：没有受支持的图片文件");
                e.Effects = DragDropEffects.None;
                return;
            }

            var image = LoadDroppedImage(path);
            _store.Add(image);
            SlideIn();
            e.Effects = DragDropEffects.Copy;
            Log.Info($"拖入截图成功 path={path} {image.PixelWidth}x{image.PixelHeight} 共{_store.Shots.Count}张");
        }
        catch (Exception ex)
        {
            e.Effects = DragDropEffects.None;
            Log.Error("拖入截图失败", ex);
        }
    }

    /// <summary>
    /// 从磁盘解码但不锁文件：OnLoad 在 EndInit 时就把像素读进内存，之后关流也不会失效。
    /// 注意不能加 BitmapCreateOptions.IgnoreImageCache —— 没有 UriSource 时 WPF 的
    /// FinalizeCreation 会在 ImagingCache.RemoveFromCache 里抛 ArgumentNullException。
    /// </summary>
    private static BitmapSource LoadDroppedImage(string path)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        LayoutPegs();

        // WM_DPICHANGED 会让 WPF 按建议矩形改物理尺寸；若 DIP 尺寸偏离整块屏，重新钉死外框。
        if (_closed || _source is null || (!IsLoaded && !IsVisible)) return;
        if (Math.Abs(ActualWidth - Geometry.DipWidth) > 0.5 ||
            Math.Abs(ActualHeight - Geometry.DipHeight) > 0.5)
        {
            ApplyPlacement(log: false);
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = (now - _lastTick).TotalSeconds;
        _lastTick = now;

        var slideSettled = _spring.Step(dt);
        Slide.Y = _spring.Value;

        // 滚动过渡：只让**相框**横向滑一下，绳子保持不动。
        // 之前把 RenderTransform 加在 Stage 上，而绳子是 Stage 的子元素，
        // 于是整条绳跟着一起平移，视觉上像绳子被拖着走，很别扭。
        //
        // v0.3.6：这是**唯一**的横向位移通道。早先还有个 EnterOffset 逐帧衰减，
        // 两条位移各自衰减、互相拉扯，就是"频繁滚动时动画打架"的根源，已移除。
        var bounceSettled = _ropeBounce.Step(dt);
        if (Math.Abs(_ropeBounce.Value) > 0.01 || !bounceSettled)
        {
            _rope.BounceOffset = _ropeBounce.Value;
            foreach (var kv in _mountBaseTops)
            {
                if (Stage.Children.Contains(kv.Key))
                    Canvas.SetTop(kv.Key, kv.Value + _ropeBounce.Value);
            }
        }
        else if (Math.Abs(_rope.BounceOffset) > 0.01)
        {
            _rope.BounceOffset = 0;
            foreach (var kv in _mountBaseTops)
            {
                if (Stage.Children.Contains(kv.Key))
                    Canvas.SetTop(kv.Key, kv.Value);
            }
        }

        var scrollSettled = _ropeDragging || _scrollSlide.Step(dt);
        if (!_ropeDragging && scrollSettled)
        {
            _scrollSlide.JumpTo(0);
        }
        var currentOffset = _ropeDragging ? _dragPreviewOffset : _scrollSlide.Value;
        ApplyScrollOffset(currentOffset);

        // 滚动倾角跟随当前真实水平速度平滑衰减，停稳时自然回正到 0°，不再突兀跳变。
        var targetTilt = _ropeDragging ? 0 : ScrollTiltFor(_scrollSlide.Velocity * 0.45);
        if (Math.Abs(targetTilt - _scrollTilt) > 0.02 || Math.Abs(_scrollTilt) > 0.02)
        {
            var alpha = 1.0 - Math.Exp(-18.0 * Math.Clamp(dt, 0, 1.0 / 30.0));
            _scrollTilt += (targetTilt - _scrollTilt) * alpha;
            if (Math.Abs(_scrollTilt) < 0.03 && Math.Abs(targetTilt) < 0.03) _scrollTilt = 0;
            foreach (var peg in _ordered) peg.ScrollTilt = _scrollTilt;
            foreach (var stack in _stackById.Values) stack.SetScrollTilt(_scrollTilt);
            if (Math.Abs(_scrollTilt) > 0) scrollSettled = false;
        }

        var pegsSettled = true;
        foreach (var peg in _ordered)
        {
            if (!peg.StepSway(dt)) pegsSettled = false;
        }

        // v1.2.6：叠放组按真实单摆走同一条 tick 通道——组不自己起 DispatcherTimer，
        // 否则两条时钟相位不同，组和单张会看出"两种摆动"。
        foreach (var stack in _stackById.Values)
        {
            if (!stack.StepSway(dt)) pegsSettled = false;
        }

        // 滑入/滑出停稳还不算完：还有任何相框在摆、滚动过渡或绳子回弹没停，就要继续 tick。
        if (slideSettled && pegsSettled && scrollSettled && bounceSettled)
        {
            _ticker.Stop();
            Log.Debug($"ticker settled device={DeviceName} target={_spring.Target:0.##} slideY={Slide.Y:0.##}");
        }
    }

    internal void ResetInteraction()
    {
        if (_closed) return;
        CancelActiveDrag();
        ClearSelection();
        LineMenu.CloseFor(this);
        if (Mouse.Captured is DependencyObject d && Window.GetWindow(d) == this) Mouse.Capture(null);
    }

    internal void SuspendInteraction()
    {
        ResetInteraction();
        if (_closed || !IsOpen) return;
        SlideOut();
        _spring.JumpTo(-LineHeight);
        Slide.Y = -LineHeight;
        _ticker.Stop();
        Hide();
    }

    public void SlideIn()
    {
        if (_closed) return;

        // 用 IsOpen 判断"是不是真的从收起状态重新展开"。
        // 不能用 IsVisible：SlideOut 只是把窗口滑出屏幕、并没有 Hide()，
        // 所以收起后 IsVisible 依然是 true —— 用它判断会让每次呼出都被当作
        // "已经展开着"，于是永远不播摆动（那正是"呼出没有摇摆"的原因）。
        var wasRetracted = !IsOpen;

        IsOpen = true;
        _openedAtTick = Environment.TickCount64;   // 重新给宽限期

        // 无闪烁采样器通过 BitBlt(SRCCOPY) 自动跳过自身分层窗口，因此从收起态重新展开或首次显示时均可安全刷新。
        if (wasRetracted || !IsVisible) RefreshForegroundForDesktop();

        if (!IsVisible) Show();
        _spring.Target = 0;
        StartTicking();
        StartCursorWatch();
        ColorScheduler?.NotifyActivityChanged();

        // 「再次呼出时重新加载物理动画」：只有从收起状态重新展开才给相框起摆。
        // 若上一轮本来就没收起（鼠标贴在顶边反复触发 Hotspot），重复给所有相框
        // 重置摆角会让物理引擎反复从零积分 —— 那既抖又白烧 CPU，正是卡顿的来源。
        if (wasRetracted) PlayRevealSway();
    }

    /// <summary>
    /// 条子从屏顶滑下来时，给每个相框一个很小的初始摆角，方向左右交错，
    /// 幅度只有挂新图时的一半左右——目的是"被带动的余韵"，不是喧宾夺主。
    /// 之后靠同一个 penduluem 自然衰减停住。
    /// </summary>
    private void PlayRevealSway()
    {
        if (_ordered.Count == 0) return;

        for (var i = 0; i < _ordered.Count; i++)
        {
            // 交错方向：偶数向右、奇数向左，视觉上像整条绳被晃了一下。
            var dir = i % 2 == 0 ? 1 : -1;
            _ordered[i].PlayRevealSway(dir);
        }
    }

    /// <summary>
    /// 按设置的配色模式决定绳子/夹子用哪一档：
    /// auto 走智能稀疏背景感知（独立每屏状态 + 局部渐变 + 夹子明暗协同），
    /// 手动模式直接使用固定预设，完全不执行任何背景采样。
    /// </summary>
    private void RefreshForegroundForDesktop()
    {
        var normalized = LineColorModeValue.Normalize(LineColorMode);
        if (normalized == LineColorModeValue.Auto)
        {
            var style = ColorScheduler is not null
                ? ColorScheduler.SampleImmediateForLine(this)
                : RopeVisual.PresetForTone(LightnessProbe.ProbeTone(Geometry, _lastAutoTone));
            ApplyAdaptiveRopeStyle(style, animate: false);
            return;
        }

        var manualTone = normalized switch
        {
            LineColorModeValue.Light => LineTone.Light,
            LineColorModeValue.Dark => LineTone.Dark,
            LineColorModeValue.Grey => LineTone.Grey,
            _ => LineTone.Dark,
        };
        var manualStyle = RopeVisual.PresetForTone(manualTone);
        _currentRopeStyle = manualStyle;
        _tone = manualTone;
        _useLightForeground = manualTone == LineTone.Light;

        _rope.ApplyStyle(manualStyle, animate: false);
        foreach (var peg in _ordered)
        {
            peg.Tone = manualTone;
            peg.SetAdaptiveClipBackground(0.5, isComplex: false, isAutoMode: false);
        }
        foreach (var stack in _stackById.Values)
        {
            stack.Tone = manualTone;
            stack.SetAdaptiveClipBackground(0.5, isComplex: false, isAutoMode: false);
        }

        Log.Debug($"前景配色(手动) applied device={DeviceName} mode={LineColorMode} -> {manualTone} pegs={_ordered.Count}");
    }

    /// <summary>即时调整绳子粗细缩放系数（无需重建窗口）。</summary>
    public void SetRopeThicknessScale(double scale) => _rope.ThicknessScale = scale;

    /// <summary>由共享调度器回调：将新的自适应配色平滑过渡到本屏绳索与对应位置的单夹片。</summary>
    internal void ApplyAdaptiveRopeStyle(RopeColorStyle style, bool animate)
    {
        if (_closed) return;
        _currentRopeStyle = style;
        var tone = RopeVisual.ToneForStyle(style);
        _tone = tone;
        _lastAutoTone = tone;
        _useLightForeground = tone == LineTone.Light;

        _rope.ApplyStyle(style, animate);
        SyncClipsAdaptiveBackground(style, tone);
    }

    private void SyncClipsAdaptiveBackground(RopeColorStyle style, LineTone tone)
    {
        var w = ActualWidth > 1 ? ActualWidth : Geometry.DipWidth;
        if (w <= 1) w = 1920.0;
        var isAuto = LineColorModeValue.Normalize(LineColorMode) == LineColorModeValue.Auto;

        foreach (var peg in _ordered)
        {
            peg.Tone = tone;
            var left = Canvas.GetLeft(peg);
            var cx = !double.IsNaN(left) ? left + peg.Width * 0.5 : w * 0.5;
            var localLuma = style.SampleBackgroundLuminanceAt(Math.Clamp(cx / w, 0.0, 1.0));
            peg.SetAdaptiveClipBackground(localLuma, style.IsComplexBackground, isAuto);
        }
        foreach (var stack in _stackById.Values)
        {
            stack.Tone = tone;
            var left = Canvas.GetLeft(stack);
            var cx = double.IsFinite(left) ? left + stack.Width * 0.5 : w * 0.5;
            var localLuma = style.SampleBackgroundLuminanceAt(Math.Clamp(cx / w, 0.0, 1.0));
            stack.SetAdaptiveClipBackground(localLuma, style.IsComplexBackground, isAuto);
        }
    }

    /// <summary>
    /// 显示器重建后恢复「本来展开」的条子：直接出现在终点，不重播滑入动画，
    /// 避免每次重建都闪一下或在屏幕上再滑一次。
    /// </summary>
    public void ShowRestored()
    {
        if (_closed) return;
        IsOpen = true;
        _openedAtTick = Environment.TickCount64;
        _spring.JumpTo(0);
        Slide.Y = 0;
        if (!IsVisible) Show();
        RefreshForegroundForDesktop();
        StartCursorWatch();
        ColorScheduler?.NotifyActivityChanged();
    }

    /// <summary>晾衣绳收起时触发（供 App 回收可重建滑动预览缓存）。</summary>
    public static event Action? AnyRetracted;

    public void SlideOut()
    {
        if (_closed) return;
        LineMenu.CloseFor(this);
        // v1.2.5：绳收起前先把展开的叠放组折叠（规划 4.4 联动时序），
        // 展开项不随绳一起伸出屏幕外。
        CollapseExpandedStack(instant: true);
        IsOpen = false;
        _spring.Target = -LineHeight;
        StartTicking();
        // 收起是明确的用户指令，同时撤销任何挂起的自动收起，避免动画期间再被 tick 误拽。
        _retractTimer.Stop();
        _cursorWatch.Stop();
        _hoveredPeg = null;
        _hoveredStack = null;
        _spaceHook.SetActive(false);
        if (_altMergeSession) ClearSelection();

        // 「自动收起时立刻暂停」：条子正在滑出屏幕，没人在看相框晃，
        // 继续积分只是白烧 CPU（频繁收起+呼出时这就是顿挫的来源）。
        // 直接把摆动冻结；下次展开由 PlayRevealSway 重新加载。
        foreach (var peg in _ordered) peg.FreezeSway();
        // v1.2.5：展开态的叠放组同步冻结/复位——组内成员相框的 RenderTransform
        // 由 StackPeg 管理，绳收起时不能让摆动残角把组身带歪。
        foreach (var stack in _stackById.Values) stack.Freeze();
        ClearExitingMounts();
        ColorScheduler?.NotifyActivityChanged();
        AnyRetracted?.Invoke();
    }

    /// <summary>
    /// 鼠标进入条子：取消待收起的计时。正在操作条子（拖相框、点撤销、刚截完图鼠标还停在屏顶）
    /// 时这点很关键——不能因为指针短暂越界就被 400ms 后误收。
    /// </summary>
    private void OnRootMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _retractTimer.Stop();
    }

    /// <summary>
    /// 鼠标离开条子：启动 400ms 自动收起计时。tick 里还会再确认光标确实不在条子上才收。
    /// （WPF 的 Enter/Leave 在 region 裁剪过的分层窗口上不可靠，真正的判定在 OnRetractTick
    ///   和 _cursorWatch 里用 GetCursorPos 复核，这两个事件只是快速路径。）
    /// </summary>
    private void OnRootMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_closed || !IsVisible) return;   // 截图 Hide 等不可见场景不该排自动收起
        _retractTimer.Stop();
        _retractTimer.Start();
    }

    /// <summary>
    /// 光标是否落在"条子可见范围"里（物理像素判定）。
    ///
    /// 为什么不用 IsMouseOver：本窗口是被 region 裁剪过的透明分层窗口，
    /// WPF 的进出事件在这种窗口上不可靠——裁掉的地方永不产生 Enter，
    /// 光标从别的窗口滑进来也可能收不到，于是"移开就收起"时灵时不灵。
    /// 这里直接问 GetCursorPos，判定范围 = 屏幕顶边到条子当前底边。
    /// </summary>
    private bool IsCursorInsideLine()
    {
        var cursor = NativeMethods.CursorPhysical();
        if (cursor is null) return false;

        var g = Geometry;
        var b = g.PhysicalBounds;
        if (cursor.Value.X < b.Left || cursor.Value.X >= b.Right || cursor.Value.Y < b.Top)
            return false;

        // 统一精确保活判定（空绳、常态卡片、收起态/展开态图集共用）：
        // 仅保留顶部窄绳带、各可见卡片/图集的紧凑视觉矩形及撤销/垃圾桶工具按钮为保活区，
        // 其余左右空白处、卡片间隙与矮图下方空白区一律判定为已离开，及时触发自动收起。
        var dipX = (cursor.Value.X - b.Left) / g.Scale;
        var screenDipY = (cursor.Value.Y - b.Top) / g.Scale;
        var dipY = screenDipY - Slide.Y;

        if (IsOpen && Slide.Y < -0.5 && screenDipY <= EffectiveRopeBandBottom + 10.0)
            return true;

        var activeRects = new List<DipRect>();
        foreach (var peg in _ordered)
        {
            if (peg.Visibility != Visibility.Visible || !Stage.Children.Contains(peg)) continue;
            var left = Canvas.GetLeft(peg);
            var top = Canvas.GetTop(peg);
            if (double.IsNaN(left) || double.IsNaN(top)) continue;
            activeRects.Add(peg.GetVisualHitRect(left, top));
        }
        foreach (var stack in _stackById.Values)
        {
            if (stack.Visibility != Visibility.Visible || !Stage.Children.Contains(stack)) continue;
            var left = Canvas.GetLeft(stack);
            var top = Canvas.GetTop(stack);
            if (double.IsNaN(left) || double.IsNaN(top)) continue;
            activeRects.Add(stack.GetVisualHitRect(left, top));
        }
        if (UndoButton.Visibility == Visibility.Visible)
        {
            activeRects.Add(new DipRect(
                g.DipWidth - ChromeMarginRight - UndoWidth,
                UndoTop,
                UndoWidth,
                UndoHeight));
        }
        if (TrashZone.Visibility == Visibility.Visible)
        {
            activeRects.Add(new DipRect(
                g.DipWidth - ChromeMarginRight - TrashWidth,
                TrashTop,
                TrashWidth,
                TrashHeight));
        }

        return PegLayout.IsCursorInExpandedLine(
            dipX, dipY, g.DipWidth, EffectiveRopeBandBottom, activeRects, pad: 8.0);
    }

    private void OnRetractTick(object? sender, EventArgs e)
    {
        _retractTimer.Stop();
        if (LineMenu.IsOpenFor(this)) return;
        if (Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen) return;
        // 双重确认：计时走满 + 光标确实已不在条子上，才收起。
        if (_closed || !IsOpen) return;
        if (IsCursorInsideLine()) return;
        // v1.2.5：OLE 拖拽、统一排序拖拽、图集多选操作期间冻结自动收起。
        if (ShotDragService.IsDragging || IsUnifiedDragging ||
            _expandedStack is { IsExpanded: true, HasMemberSelection: true }) return;
        SlideOut();
    }

    /// <summary>
    /// 常驻光标轮询：条子展开期间一直盯着光标位置。
    /// 光标不在条子上 → 排一次 400ms 后收起；光标回到条子上 → 立刻取消。
    ///
    /// 关键：条子刚展开时给一个宽限期（长度来自设置 PegOptions.DwellMs，默认 1.5 秒）。
    /// 截图完成后条子是程序自动弹出来的，此时光标必然不在条子上（用户还在拖框），
    /// 没有宽限期就会 400ms 后立刻被收回，用户根本看不到刚截的图。
    /// </summary>
    private void OnCursorWatch(object? sender, EventArgs e)
    {
        if (_closed || !IsOpen || !IsVisible || LineMenu.IsOpenFor(this) ||
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen)
        {
            _retractTimer.Stop();
            return;
        }

        // 刚展开的宽限期内不判收起，让用户有时间看到条子并把光标移进来。
        // 宽限期长度来自设置（PegOptions.DwellMs）；_options 是构造时快照，
        // 改动设置后由 ScreenManager 重建窗口带入新值，故这里直接读即可。
        if (Environment.TickCount64 - _openedAtTick < _options.DwellMs) return;

        // v1.2.5：OLE 拖拽（单张/整组）、图集多选期间冻结自动收起；Alt 快速多选合并期间同样保持展开。
        if (ShotDragService.IsDragging || IsUnifiedDragging || _altMergeSession ||
            _expandedStack is { IsExpanded: true, HasMemberSelection: true })
        {
            _retractTimer.Stop();
            return;
        }

        if (IsCursorInsideLine())
        {
            _retractTimer.Stop();
        }
        else if (!_retractTimer.IsEnabled)
        {
            _retractTimer.Start();
        }
    }

    /// <summary>
    /// 遮蔽基类 Show/Hide：截图前 App 调 line.Hide() 时窗口一起藏好，恢复时再放回。
    /// （底板层已移除：条子现在直接浮在桌面上，不再有铺满屏幕的深色背景。）
    /// </summary>
    public new void Show()
    {
        if (_closed) return;
        base.Show();
    }

    public new void Hide()
    {
        base.Hide();
        ColorScheduler?.NotifyActivityChanged();
    }

    /// <summary>是否有相框正在摆动/下拽（决定 region 用大留白还是紧留白）。</summary>
    private bool AnyPegAnimating()
    {
        foreach (var peg in _ordered)
        {
            if (!peg.IsSettled) return true;
        }
        return false;
    }

    private void StartTicking()
    {
        _lastTick = DateTime.UtcNow;
        if (!_ticker.IsEnabled) _ticker.Start();
    }

    private void StartCursorWatch()
    {
        if (_closed) return;
        if (!_cursorWatch.IsEnabled) _cursorWatch.Start();
    }

    // ---------------- 横向滚动（滚轮 / 拖绳 / 触摸板） ----------------
    //
    // 命中区域只收敛到「绳带 + 任一可见 PegView」，绝不扩散到整个窗口——
    // 这样滚动既不挡窗口其余区域，也保持 region 裁走的地方「点击穿透」的现有行为
    // （本窗口 WindowStyle=None 无系统标题栏按钮，但命中收紧到绳带同样安全）。

    /// <summary>当前相邻槽位间距（DIP），供拖绳换算跟手步长。</summary>
    internal double SlotSpacing => _lastSlotSpacing;

    /// <summary>拖绳进行中：1:1 实时跟手位移（含到边界时的橡皮筋阻尼）。</summary>
    internal void SetDragPreviewOffset(double px)
    {
        if (_closed) return;
        _ropeDragging = true;
        // 如果已到边界继续往外拽，套橡皮筋压缩，手感跟 iOS 一致。
        var maxOffset = Math.Max(0, _viewport.Length - _viewport.VisibleCount);
        var atStart = _viewport.Offset <= 0 && px > 0;
        var atEnd = _viewport.Offset >= maxOffset && px < 0;
        if (atStart || atEnd)
        {
            var d = Math.Max(60, Stage.ActualWidth * 0.5);
            _dragPreviewOffset = RubberVisible(px, d);
        }
        else
        {
            _dragPreviewOffset = px;
        }
        ApplyScrollOffset(_dragPreviewOffset);
    }

    /// <summary>拖绳松手：把残余子格位移交给弹簧平滑回正到 0。</summary>
    internal void EndDragPreview()
    {
        if (!_ropeDragging) return;
        _ropeDragging = false;
        if (Math.Abs(_dragPreviewOffset) > 0.5)
        {
            _scrollSlide.JumpTo(_dragPreviewOffset);
            _scrollSlide.Target = 0;
            StartTicking();
        }
        _dragPreviewOffset = 0;
    }

    /// <summary>滚轮/拖绳/触摸板统一入口：偏移移 delta 步，动了才重建视口。</summary>
    public void ScrollBy(int delta)
    {
        if (_closed) return;
        var before = _viewport.Offset;
        _viewport.ScrollBy(delta);

        if (_viewport.Offset == before)
        {
            // 到边界了：位置不动，但"推不动"这件事要有视觉反馈（v1.2.6）。
            PlayRubberBand(delta);
            return;
        }

        // 记录翻页前可见的条目，用来给新进边缘的卡片做轻淡入与缩放浮现。
        var prevPegs = new HashSet<Guid>(_pegById.Keys);
        var prevStacks = new HashSet<Guid>(_stackById.Keys);

        var stepDelta = _viewport.Offset - before;

        // 先重建视口（离场卡片转为幽灵挂载，留存卡片的布局位置向左/右挪了 -stepDelta * spacing），
        // 再立刻把相同大小、反方向的补偿位移加到 _scrollSlide，保持画面零跳变连续滑入新槽位。
        RebuildPegs(scrollStepDelta: stepDelta);

        TrackScrollSpeed();
        SuppressSwayDuringScroll();

        // 连续滑移补偿：留存卡片在新槽位上叠加 +stepDelta * spacing，恰好落在翻页前的原屏坐标，
        // 然后由临界阻尼弹簧平滑滑向 0（不再出现旧版"反向跳一下再弹回"的僵硬抽搐）。
        var shift = stepDelta * _lastSlotSpacing;
        if (_ropeDragging)
        {
            // 拖绳跨过格线时直接保持跟手连续，不重置弹簧。
            ApplyScrollOffset(_dragPreviewOffset);
        }
        else
        {
            _scrollSlide.ShiftBy(shift, maxAbs: _lastSlotSpacing * 2.2);
            _scrollSlide.Target = 0;
            // 当帧立刻写一次偏移，避免 RebuildPegs 后到下一帧之间闪现一帧终点位置。
            ApplyScrollOffset(_scrollSlide.Value);
            StartTicking();
        }

        // 新进视口边缘的卡片自然淡入 + 轻缩放浮现（190ms），不再凭空硬闪。
        FadeInNewMounts(prevPegs, prevStacks);
    }

    private void StartExitMount(FrameworkElement view, double baseLeft)
    {
        view.IsHitTestVisible = false;
        Panel.SetZIndex(view, -100);

        var mount = new ExitingMount { View = view, BaseLeft = baseLeft };
        _exitingMounts.Add(mount);

        var dur = Sillshot.UI.Apple.Motion.Dur(170);
        var ease = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
        };

        // 独立相框同步轻微缩小（StackPeg 自身已有组合 RenderTransform，只做淡出避免冲突）。
        if (view is PegView)
        {
            var scale = new ScaleTransform(1.0, 1.0);
            view.RenderTransformOrigin = new Point(0.5, 0.25);
            view.RenderTransform = scale;
            var shrink = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.88, dur) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        }

        var fade = new System.Windows.Media.Animation.DoubleAnimation(view.Opacity, 0.0, dur)
        {
            EasingFunction = ease,
        };
        fade.Completed += (_, _) =>
        {
            _exitingMounts.Remove(mount);
            Stage.Children.Remove(view);
        };
        view.BeginAnimation(OpacityProperty, fade);
    }

    private void ClearExitingMounts()
    {
        if (_exitingMounts.Count == 0) return;
        foreach (var m in _exitingMounts)
        {
            m.View.BeginAnimation(OpacityProperty, null);
            Stage.Children.Remove(m.View);
        }
        _exitingMounts.Clear();
    }

    private void FadeInNewMounts(HashSet<Guid> prevPegs, HashSet<Guid> prevStacks)
    {
        var dur = Sillshot.UI.Apple.Motion.Dur(190);
        var ease = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
        };
        foreach (var kv in _pegById)
        {
            if (prevPegs.Contains(kv.Key)) continue;
            var peg = kv.Value;
            peg.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });

            var scale = new ScaleTransform(0.88, 0.88);
            peg.RenderTransformOrigin = new Point(0.5, 0.25);
            peg.RenderTransform = scale;
            var grow = new System.Windows.Media.Animation.DoubleAnimation(0.88, 1.0, dur) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        }
        foreach (var kv in _stackById)
        {
            if (prevStacks.Contains(kv.Key)) continue;
            kv.Value.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        }
    }

    /// <summary>
    /// 把这一次滚轮折进速度估计（步/秒）。两次间隔 &gt; 400 ms 直接判为停顿。
    /// 用"快升慢降"的不对称平滑：加速立刻反映，减速留一点余韵，
    /// 这样连滚三格和隔一秒滚三格的手感明显不同。
    /// </summary>
    private void TrackScrollSpeed()
    {
        var now = Environment.TickCount64;
        var gap = now - _lastScrollTick;
        _lastScrollTick = now;

        var instant = gap is > 0 and <= 400 ? 1000.0 / gap : 0;
        _scrollSpeed = instant > _scrollSpeed
            ? instant
            : _scrollSpeed * 0.65 + instant * 0.35;
    }

    /// <summary>
    /// 滚动倾角公式（度）：内容水平速度 v（DIP/s，正 = 向右）→ 倾角。
    /// 抽成 static 是为了让自检能直接验数值，不必造一个真实滚动。
    /// </summary>
    internal static double ScrollTiltFor(double v) => Math.Clamp(0.018 * v, -MaxScrollTilt, MaxScrollTilt);

    /// <summary>
    /// 橡皮筋可见位移：o = 累积过冲（DIP，带符号），d = 特征尺度（半舞台宽）。
    /// visible = o·d·0.55/(d+0.55|o|) —— 单调递增、有界于 d，越推越硬。
    /// </summary>
    internal static double RubberVisible(double o, double d) => o * d * 0.55 / (d + 0.55 * Math.Abs(o));

    /// <summary>按当前速度重算滚动倾角，并同步给普通相框与展开中的叠放成员。</summary>
    private void UpdateScrollTilt(int direction)
    {
        // 内容水平速度（DIP/s，正 = 向右滑动），与 ApplyScrollOffset 的方向一致。
        var v = -direction * Math.Max(_scrollSpeed, 1) * ScrollSlideDistance;
        _scrollTilt = ScrollTiltFor(v);

        foreach (var peg in _ordered) peg.ScrollTilt = _scrollTilt;
        foreach (var stack in _stackById.Values) stack.SetScrollTilt(_scrollTilt);
    }

    /// <summary>
    /// 橡皮筋：到边界继续滚轮时不再一帧瞬移（JumpTo），而是顺着内容应有的滑动方向（-dir）
    /// 给弹簧一个带余量阻尼的速度脉冲（Kick），让整排卡片柔顺推开一小段再自然回弹。
    /// </summary>
    private void PlayRubberBand(int delta)
    {
        if (_ropeDragging) return;
        // delta > 0 = 往右翻（内容应往左推，负方向）；delta < 0 = 往左翻（内容应往右推，正方向）。
        var pushSign = delta > 0 ? -1.0 : 1.0;

        // 越接近软墙（32 DIP），再推的增量越小，连续狂滚也不会越扯越远或生硬撞墙。
        const double softCap = 32.0;
        var displaced = Math.Max(0.0, _scrollSlide.Value * pushSign);
        var headroom = Math.Max(0.15, 1.0 - displaced / softCap);

        _scrollSlide.Target = 0;
        _scrollSlide.Kick(pushSign * 620.0 * headroom);

        SuppressSwayDuringScroll();
        StartTicking();
    }

    /// <summary>
    /// 把滚动过渡位移写到每个相框的 Canvas.Left 上（叠在 LayoutPegs 算出的基础位置之上）。
    /// 只碰相框，不碰 Stage，也不碰绳子 —— 这是"绳子不跟着滚"的关键。
    ///
    /// 这里**只有一条**位移通道（offset）。早先还叠了一个 peg.EnterOffset，
    /// 两条位移各自衰减、互相拉扯，是"频繁滚动动画打架"的根源，已移除。
    /// </summary>
    private void ApplyScrollOffset(double offset)
    {
        foreach (var peg in _ordered)
        {
            var bodyWidth = peg.FrameBounds.Width;
            var bodyLeft = peg.CenterX - bodyWidth / 2;
            var padLeft = (peg.Width - bodyWidth) / 2;
            Canvas.SetLeft(peg, bodyLeft - padLeft + offset);
        }

        // v1.2.5：叠放位走同一条位移通道——CenterX 已在 LayoutPegs 回填，
        // 否则横向一滚叠放位停在原地、普通相框滑走，整排就"错位"了。
        foreach (var stack in _stackById.Values)
        {
            if (!Stage.Children.Contains(stack)) continue;
            Canvas.SetLeft(stack, stack.MountCenterX - stack.Width / 2 + offset);
        }

        // 离场幽灵卡片同步跟着同一条位移滑出边缘，零脱节。
        foreach (var m in _exitingMounts)
        {
            Canvas.SetLeft(m.View, m.BaseLeft + offset);
        }
    }

    /// <summary>
    /// 滚动期抑制相框摆动（v0.3.6）。
    /// 连续快速滚动时 pendulum 的摆角会和横向位移叠加成抖动，滚动期间把它压住，
    /// 停手约 120ms 后自动恢复。和滚动过渡弹簧是两个独立通道，互不干扰。
    /// </summary>
    private void SuppressSwayDuringScroll()
    {
        if (!_swaySuppressed)
        {
            _swaySuppressed = true;
            foreach (var peg in _ordered) peg.SuppressSway = true;
            // 展开中的叠放成员也一起进抑制：它们就挂在绳带上，
            // 只压普通相框会让展开的那摞单独抖，两种节奏很明显。
            foreach (var stack in _stackById.Values) stack.SuppressMembersSway(true);
        }
        _swayRelease.Stop();
        _swayRelease.Start();
    }

    /// <summary>当前鼠标在窗口内的 DIP 坐标是否落在允许滚动的绳带 y 范围。</summary>
    private bool IsInRopeBand(Point p) => p.Y >= EffectiveRopeBandTop && p.Y <= EffectiveRopeBandBottom;

    /// <summary>
    /// 全局滚轮钩子用：给定**物理屏幕坐标**，判断这次滚轮是否该由本窗口消费。
    ///
    /// 条子是 WS_EX_NOACTIVATE 窗口，收不到 WM_MOUSEWHEEL（系统发给前台窗口），
    /// 所以只能靠 WheelHook 截获后按坐标判断归属。命中条件：
    /// 1) 条子可见且已展开（收起时不该吞滚轮）；
    /// 2) 光标落在本窗口所在显示器的水平范围内；
    /// 3) 光标落在绳带那一条 y 带内（含当前滑动位移），
    ///    **或**落在某个展开态叠放组的纵向成员区内（v1.2.5：展开态滚轮 = 纵向预览）。
    /// </summary>
    public bool HitTestWheel(int physicalX, int physicalY)
    {
        if (_closed || !IsVisible || !IsOpen) return false;

        var g = Geometry;
        var b = g.PhysicalBounds;
        if (physicalX < b.Left || physicalX >= b.Right) return false;

        // 物理 → 窗口内 DIP：先减去窗口原点，再除以缩放。
        var dipY = (physicalY - b.Top) / g.Scale - Slide.Y;
        var dipX = (physicalX - b.Left) / g.Scale;

        // v1.2.5：展开态叠放组命中 → 该组吃这次滚轮（纵向预览）。
        // 命中优先级高于绳带横向翻页（规划 4.6 路由总表）。
        if (_expandedStack is { IsExpanded: true } && _expandedStack.HitTestExpand(dipX, dipY))
            return true;

        // 绳带上下各留 2 DIP 容差，手感更宽容。
        return dipY >= EffectiveRopeBandTop - 2 && dipY <= EffectiveRopeBandBottom + 2;
    }

    /// <summary>全局滚轮钩子用：把一次滚轮转成本窗口的视口滚动。正增量=上滚=看更早的内容。</summary>
    public void TurnWheel(int delta)
    {
        // v1.2.5：光标若在展开态叠放组的纵向成员区内，滚轮驱动该组的纵向预览
        //（翻动 ExpandOffset），**不再**横向翻页；离开成员区后才恢复横向滚动。
        if (_expandedStack is { IsExpanded: true } stack &&
            HitTestExpandAtCursor(stack))
        {
            var moved = stack.TurnExpandWheel(delta);
            Log.Debug($"叠放纵向预览 offset={stack.ExpandOffset}/{stack.MemberCount} " +
                      $"hiddenBelow={stack.HiddenBelow}");
            if (moved) StartTicking();
            return;
        }

        ScrollBy(delta > 0 ? -1 : 1);
        Log.Debug($"滚轮滚动 viewOffset={_viewport.Offset}/{_store.Shots.Count}");
    }

    /// <summary>光标（物理坐标）当前是否落在展开组的纵向成员区内。</summary>
    private bool HitTestExpandAtCursor(StackPeg stack)
    {
        var cursor = NativeMethods.CursorPhysical();
        if (cursor is null) return false;
        var g = Geometry;
        var b = g.PhysicalBounds;
        if (cursor.Value.X < b.Left || cursor.Value.X >= b.Right) return false;
        var dipX = (cursor.Value.X - b.Left) / g.Scale;
        var dipY = (cursor.Value.Y - b.Top) / g.Scale - Slide.Y;
        return stack.HitTestExpand(dipX, dipY);
    }

    /// <summary>收起态或展开态公共夹子向外拖拽 → 统一批量导出整组全部图片（带最多 3 层叠放缩略图虚影）。</summary>
    private async void OnStackDragRequested(Guid groupId)
    {
        try
        {
            var shots = IsGroupInMultiSelection(groupId)
                ? ResolveSelectedUniqueShots()
                : _store.GetGroup(groupId);
            if (shots.Count == 0) return;

            NativeMethods.GetCursorPos(out var cur);
            var visual = Sillshot.Services.BatchExportService.BuildStackedGhostVisual(shots, out var gw, out var gh);
            var ghost = new DragGhostWindow(visual, gw, gh, gw * 0.5, gh * 0.5, cur.X, cur.Y);
            ghost.ShowGhost(cur.X, cur.Y);
            await Sillshot.Services.ShotDragService.DragShotsBatchAsync(this, shots, CanStageBatch, ShowTransientHint, ghost, cur.X, cur.Y);
        }
        catch (Exception ex)
        {
            Log.Error($"整组拖出失败 group={groupId}", ex);
        }
    }

    /// <summary>
    /// 展开态成员被拖出且落点接收了数据：把它从组里摘掉，剩余成员上移补齐；
    /// 摘到只剩 1 张时 store 侧自动解散整组，随后的 RebuildPegs 会把这个 StackPeg 撤掉。
    /// </summary>
    private void OnStackMemberDetached(Guid groupId, Guid shotId)
    {
        try
        {
            var alive = _store.DetachMember(groupId, shotId);
            Log.Info($"叠放组摘成员 group={groupId} shot={shotId} 组仍有效={alive}");
            RebuildPegs();
        }
        catch (Exception ex)
        {
            Log.Error($"摘成员失败 group={groupId} shot={shotId}", ex);
        }
    }

    /// <summary>叠放组的事件处理器引用：拆组时必须按同一委托退订，否则换组后事件还挂着旧对象。</summary>
    private readonly Dictionary<StackPeg, (Action Layout, Action Anim)> _stackHandlers = new();

    /// <summary>当前展开的叠放组（多组互斥）。未展开时为 null。</summary>
    private StackPeg? _expandedStack;

    /// <summary>
    /// 把一个 StackPeg 接进绳层：登记展开互斥、把动画请求转成 ticker。
    /// 由 RebuildPegs 构造 StackPeg 时调用。
    /// </summary>
    public void RegisterStackPeg(StackPeg stack)
    {
        if (_stackHandlers.ContainsKey(stack)) return;   // 防重复订阅

        Action anim = StartTicking;
        Action layout = () =>
        {
            // 展开态登记互斥（同屏最多一个展开组）；收起态解除登记。
            if (stack.IsExpanded)
            {
                if (!ReferenceEquals(_expandedStack, stack))
                {
                    if (_expandedStack is { IsExpanded: true } other) other.Collapse();
                    _expandedStack = stack;
                }
            }
            else if (ReferenceEquals(_expandedStack, stack))
            {
                _expandedStack = null;
            }
            if (_closed) return;
            LayoutPegs();
            StartTicking();
        };

        stack.AnimationNeeded += anim;
        stack.LayoutInvalidated += layout;
        _stackHandlers[stack] = (layout, anim);
        stack.AttachTo(this);
    }

    /// <summary>拆掉一个 StackPeg：按登记的委托精确退订，可选是否立刻从视觉树移除。</summary>
    private void DetachStackPeg(StackPeg stack, bool removeFromStage = true)
    {
        if (_stackHandlers.Remove(stack, out var h))
        {
            stack.AnimationNeeded -= h.Anim;
            stack.LayoutInvalidated -= h.Layout;
        }
        stack.StackDragRequested -= OnStackDragRequested;
        stack.GroupSelectionToggleRequested -= OnGroupSelectionToggleRequested;
        stack.AltGroupSelectionToggleRequested -= OnAltGroupSelectionToggleRequested;
        stack.MultiSelectContextMenuHandler = null;
        stack.TransientHintRequested = null;
        stack.MemberSelectionChanged = null;
        stack.MemberBatchMenu = null;
        stack.MoveClip = null;
        stack.AltMemberToggle = null;
        stack.CanStageBatch = null;
        stack.MemberDetached -= OnStackMemberDetached;
        stack.HoverStateChanged -= OnStackHoverChanged;
        stack.MemberHoverStateChanged -= OnPegHoverChanged;
        if (ReferenceEquals(_hoveredStack, stack)) _hoveredStack = null;
        if (removeFromStage) Stage.Children.Remove(stack);
        if (ReferenceEquals(_expandedStack, stack)) _expandedStack = null;
        UpdateSpaceHookState();
    }

    // ---------------- 统一空格快速预览与悬停 Ctrl+C ----------------

    private void OnPegHoverChanged(PegView peg, bool hovered)
    {
        if (hovered) _hoveredPeg = peg;
        else if (ReferenceEquals(_hoveredPeg, peg)) _hoveredPeg = null;
        UpdateSpaceHookState();
    }

    private void OnStackHoverChanged(StackPeg stack, bool hovered)
    {
        if (hovered) _hoveredStack = stack;
        else if (ReferenceEquals(_hoveredStack, stack)) _hoveredStack = null;
        UpdateSpaceHookState();
    }

    private void OnQuickPreviewStateChanged(bool open)
    {
        if (_closed) return;
        UpdateSpaceHookState();
    }

    private bool CanInterceptLineSpace()
    {
        if (_closed || !IsOpen || !IsVisible) return false;
        if (_altMergeSession || _ropeDragging || ShotDragService.IsDragging || IsUnifiedDragging || LineMenu.IsAnyOpen) return false;
        if (Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen ||
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsModalBusy) return false;
        if (_hoveredPeg is { IsDraggingOrPressed: true } || _hoveredStack is { IsDraggingOrPressed: true }) return false;
        return _hoveredPeg is not null || _hoveredStack is not null;
    }

    private void UpdateSpaceHookState()
    {
        _spaceHook.SetActive(CanInterceptLineSpace());
    }

    private void OnLineSpaceTriggered()
    {
        if (!CanInterceptLineSpace()) return;
        if (_hoveredStack is { } stack && !stack.IsExpanded)
        {
            if (stack.MemberIds.Count > 0)
                OpenLineQuickPreview(stack.MemberIds[0], explicitStack: stack);
            return;
        }
        if (_hoveredPeg is { } peg)
        {
            // 若悬停卡片是展开图集中的成员，优先在当前图集内导航
            StackPeg? owningStack = peg.Shot.GroupId is { } gid && _stackById.TryGetValue(gid, out var st) ? st : null;
            OpenLineQuickPreview(peg.Shot.Id, explicitStack: owningStack);
            return;
        }
        if (_hoveredStack is { } expanded && expanded.MemberIds.Count > 0)
        {
            var memberId = expanded.HoveredMember?.Shot.Id ?? expanded.MemberIds[0];
            OpenLineQuickPreview(memberId, explicitStack: expanded);
        }
    }

    private async void OnLineCtrlCTriggered()
    {
        if (!CanInterceptLineSpace()) return;
        var multiShots = ResolveSelectedUniqueShots();
        if (multiShots.Count > 0)
        {
            var res = await Sillshot.Services.BatchExportService.CopyShotsToClipboardAsync(multiShots, CanStageBatch);
            if (res.Success)
            {
                ShowTransientHint(res.SkippedCount > 0
                    ? $"已复制 {res.CopiedCount} 张图片（跳过 {res.SkippedCount} 项不可用）"
                    : $"已复制 {res.CopiedCount} 张图片");
            }
            else ShowTransientHint(res.Error ?? "复制失败");
            return;
        }
        if (_hoveredPeg is { } peg)
        {
            peg.CopyCurrentToClipboard();
            return;
        }
        if (_hoveredStack is { } stack)
        {
            if (stack.IsExpanded && stack.HoveredMember is { } member)
                member.CopyCurrentToClipboard();
            else
                stack.CopyTopPublic();
        }
    }

    private void OpenLineQuickPreview(
        Guid? explicitShotId,
        StackPeg? explicitStack,
        Sillshot.Core.QuickPreview.PreviewInitialMode initialMode = Sillshot.Core.QuickPreview.PreviewInitialMode.Preview, bool toggle = true)
    {
        if (_closed || Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsModalBusy) return;

        var visualShots = BuildVisualOrderShots();
        if (visualShots.Count == 0) return;

        Sillshot.Core.QuickPreview.PreviewNavigationContext? context = null;
        var hoveredId = explicitShotId ?? _hoveredPeg?.Shot.Id ?? (_hoveredStack?.MemberIds.FirstOrDefault());

        // 1. 若属于图集（折叠图集封面或展开图集成员）且不在跨卡片多选子集内：优先图集内部导航，不强行展开原图集
        if (explicitStack is not null && explicitStack.MemberIds.Count > 0 &&
            (_selection.Count < 2 || hoveredId is null || !_selection.Contains(hoveredId.Value)))
        {
            var groupItems = explicitStack.MemberIds
                .Select(id => _store.FindById(id))
                .Where(s => s is not null)
                .Cast<Shot>()
                .Select(s => BuildLinePreviewItem(s))
                .ToList();
            if (groupItems.Count > 0)
            {
                var startId = explicitShotId is { } eid && groupItems.Any(x => x.Id == eid) ? eid : groupItems[0].Id;
                var stackGid = explicitStack.GroupId;
                context = new Sillshot.Core.QuickPreview.PreviewNavigationContext(
                    groupItems,
                    startId,
                    Sillshot.Core.QuickPreview.PreviewSourceKind.LineStack,
                    stackGroupId: stackGid,
                    isMultiSelectionScope: false,
                    preservedSelection: _selection)
                {
                    CopyStackAsync = stackGid is { } copyGid
                        ? async () =>
                        {
                            var members = _store.GetGroup(copyGid);
                            var res = await Sillshot.Services.BatchExportService.CopyShotsToClipboardAsync(members, CanStageBatch);
                            return (res.CopiedCount, res.SkippedCount, res.Error);
                        }
                        : null,
                };
            }
        }

        // 2. 多选或普通晾衣绳视觉顺序导航
        if (context is null)
        {
            var (targetId, restrictToSelection) = Sillshot.Core.QuickPreview.QuickPreviewTriggerPolicy.ResolveTarget(
                hoveredId,
                focusedId: null,
                selectedIds: _selection);
            if (targetId is null) return;

            IEnumerable<Shot> sourceShots = restrictToSelection
                ? visualShots.Where(s => _selection.Contains(s.Id))
                : visualShots;

            var items = sourceShots.Select(BuildLinePreviewItem).ToList();
            if (items.Count == 0) return;

            context = new Sillshot.Core.QuickPreview.PreviewNavigationContext(
                items,
                targetId.Value,
                Sillshot.Core.QuickPreview.PreviewSourceKind.Line,
                stackGroupId: null,
                isMultiSelectionScope: restrictToSelection,
                preservedSelection: _selection);
        }

        // 暂停对应卡片的摇晃与滑动预览，关闭后平滑恢复并保持原多选/展开状态与滚动位置
        var pausedPeg = _hoveredPeg;
        var pausedStack = explicitStack ?? _hoveredStack;
        var savedExpandedGroupId = _expandedStack is { IsExpanded: true } expNow ? expNow.GroupId : null;
        var savedExpandedOffset = _expandedStack is { IsExpanded: true } expOff ? expOff.ExpandOffset : 0;
        pausedPeg?.SetPreviewPaused(true);
        pausedStack?.SetPreviewPaused(true);

        var bounds = Geometry.PhysicalBounds;
        var (workAreaPx, scale) = Sillshot.UI.ScreenWorkArea.GetPhysicalWorkAreaAtPoint(
            bounds.Left + bounds.Width / 2,
            bounds.Top + bounds.Height / 2);

        _spaceHook.SetActive(false);
        void RestoreLine()
        {
            if (_closed) return;
            if (savedExpandedGroupId is { } egid && _stackById.TryGetValue(egid, out var st))
            {
                if (!st.IsExpanded) st.Expand();
                st.RestoreExpandOffset(savedExpandedOffset);
                _expandedStack = st;
            }
            RefreshSelectionBadges();
            UpdateSpaceHookState();
        }
        bool opened = toggle && initialMode == Sillshot.Core.QuickPreview.PreviewInitialMode.Preview
            ? Sillshot.UI.QuickPreview.QuickPreviewService.Shared.ToggleOrOpen(context, workAreaPx, scale, onClosedRestore: RestoreLine)
            : Sillshot.UI.QuickPreview.QuickPreviewService.Shared.Open(context, workAreaPx, scale, initialMode, onClosedRestore: RestoreLine);
        if (!opened) RestoreLine();
    }

    private List<Shot> BuildVisualOrderShots()
    {
        var list = new List<Shot>(_store.Shots.Count);
        foreach (var slot in _store.GetOrderedSlots())
            list.AddRange(slot.Members);
        return list;
    }

    private Sillshot.Core.QuickPreview.PreviewItem BuildLinePreviewItem(Shot shot)
    {
        var shotId = shot.Id;
        if (shot.Kind == ShotKind.Text)
        {
            return Sillshot.Core.QuickPreview.PreviewItem.FromShot(
                shot,
                editAction: null,
                saveNoteAsync: newText =>
                {
                    var current = _store.Shots.FirstOrDefault(s => s.Id == shotId && s.Kind == ShotKind.Text);
                    if (current is null)
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("当前便笺已不在晾衣绳上"));

                    if (!_store.ReplaceText(shotId, newText))
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("保存便笺失败"));

                    // 仅按显式关联 ID 同步更新主页对应历史记录，绝不靠文本内容模糊匹配
                    if (current.LinkedHistoryId is { } hid)
                        PegView.LinkedHistoryTextUpdater?.Invoke(hid, newText);

                    Log.Info($"便笺已在统一预览中原地保存 shot={shotId} len={newText.Length}");
                    return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(BuildLinePreviewItem(current)));
                });
        }

        return Sillshot.Core.QuickPreview.PreviewItem.FromShot(
            shot,
            editAction: null,
            saveImageAsync: baked =>
            {
                var current = _store.Shots.FirstOrDefault(s => s.Id == shotId && s.Kind == ShotKind.Image);
                var sourceAssetId = current?.Asset?.Id ?? shot.Asset?.Id;

                // 记录到主页「已编辑照片」（保留历史原图不覆盖共享资产）
                PegView.NotifyEditedAsset(baked, null, sourceAssetId);

                if (current is null)
                {
                    Log.Info($"编辑保存完成但原图已不在架上，已写入已编辑照片 shot={shotId}");
                    return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(
                        Sillshot.Core.QuickPreview.PreviewItem.FromShot(shot)
                            .WithUpdatedImage(null, baked, baked.PixelWidth, baked.PixelHeight, isEdited: true)));
                }

                if (PegView.OverwriteOnEdit)
                {
                    if (!_store.ReplaceImage(current.Id, baked))
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("保存图片修改失败"));
                    Log.Info($"图片已在统一预览中原地保存（覆盖原图并保留位置/图集/钉住）shot={shotId} {baked.PixelWidth}x{baked.PixelHeight}");
                    return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(BuildLinePreviewItem(current)));
                }

                var added = _store.Add(baked);
                Log.Info($"图片已在统一预览中保存（另起一格）shot={shotId} -> {added.Id} {baked.PixelWidth}x{baked.PixelHeight}");
                return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(
                    BuildLinePreviewItem(current).WithUpdatedImage(added.Asset, baked, baked.PixelWidth, baked.PixelHeight, isEdited: true)));
            });
    }

    /// <summary>收起当前展开的叠放组（绳收起/截图 Hide 用）。</summary>
    public void CollapseExpandedStack(bool instant = false) =>
        _expandedStack?.Collapse(instant);

    private void OnShelfMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_expandedStack is { IsExpanded: true } stack && HitTestExpandAtCursor(stack))
        {
            if (stack.TurnExpandWheel(e.Delta)) StartTicking();
            e.Handled = true;
            return;
        }
        _shelf.OnMouseWheel(e);
        Log.Debug($"滚轮滚动 viewOffset={_viewport.Offset}/{_store.Shots.Count}");
    }

    private void OnShelfPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 只在绳带命中时启动拖绳；点在相框/叠放组上交给它自己的手势。
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (IsInsidePeg(e.OriginalSource)) return;
        // v1.2.5：叠放组自己吃左键（展开/整组拖出）。不拦的话，牌面正好压在绳带上，
        // 拖绳会先把点击抢走，组永远收不到 MouseUp（"点了没反应"的第二个来源）。
        if (IsInsideStack(e.OriginalSource)) return;
        if (_expandedStack is { IsExpanded: true } exp &&
            !exp.HasMemberSelection && !IsUnifiedDragging && !LineMenu.IsAnyOpen)
        {
            exp.Collapse();
        }
        if ((_selection.Count > 0 || _selectedGroups.Count > 0 || _expandedStack?.HasMemberSelection == true) && !_altMergeSession)
        {
            ClearSelection();
        }
        var p = e.GetPosition(Root);
        if (!IsInRopeBand(p)) return;
        _shelf.OnDragStart(p);
    }

    /// <summary>事件源是否落在某个 PegView 的子树里。</summary>
    private static bool IsInsidePeg(object? source)
    {
        var d = source as DependencyObject;
        while (d is not null)
        {
            if (d is PegView) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    /// <summary>事件源是否落在某个 StackPeg 的子树里。</summary>
    private static bool IsInsideStack(object? source)
    {
        var d = source as DependencyObject;
        while (d is not null)
        {
            if (d is StackPeg) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void OnShelfPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (IsInsidePeg(e.OriginalSource) || IsInsideStack(e.OriginalSource)) return;
        var p = e.GetPosition(Root);
        if (p.Y < EffectiveRopeBandTop || p.Y > EffectiveRopeBandBottom) { _shelf.OnDragEnd(); return; }
        _shelf.OnDragMove(p);
    }

    private void OnShelfPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Released) return;
        _shelf.OnDragEnd();
    }

    private void OnShelfManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        // 触摸板两指平移只认横向。命中判定放 Delta 里按触点坐标做，starting 只定容器/模式。
        e.ManipulationContainer = Root;
        e.Mode = ManipulationModes.TranslateX;
        e.Handled = true;
    }

    private void OnShelfManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        // 仅在绳带命中时才滚（触点落根窗口内绳带 y 范围）。
        var origin = e.ManipulationOrigin;
        if (origin.Y < EffectiveRopeBandTop || origin.Y > EffectiveRopeBandBottom)
        {
            e.Handled = false;
            return;
        }
        _shelf.OnManipulationDelta(e.DeltaManipulation.Translation.X, e);
    }

    private void OnShelfManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
    {
        _shelf.OnManipulationEnd();
    }

    // 点相框只做任务 9 的手势，绝不让条子抢前台/键盘焦点。
    private IntPtr NoActivateHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Layered-window shadows still contain alpha. Pass empty pixels through
        // without stealing clicks from the rope, neighbouring cards or buttons.
        if (msg == 0x0084 && _stackSlots.Count > 0 && Mouse.Captured == null && Root.IsLoaded)
        {
            long packed = lParam.ToInt64();
            var p = Root.PointFromScreen(new Point(unchecked((short)packed),unchecked((short)(packed >> 16))));
            if (!IsInRopeBand(p) && Root.InputHitTest(p) == null)
            {
                handled = true;
                return new IntPtr(-1); // HTTRANSPARENT
            }
        }
        if (msg != NativeMethods.WM_MOUSEACTIVATE) return IntPtr.Zero;

        handled = true;
        return new IntPtr(NativeMethods.MA_NOACTIVATE);
    }
}
