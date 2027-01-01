using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;

namespace Sillshot.Capture;

/// <summary>
/// 冻结帧覆盖层：把抓下来的整块虚拟屏铺满每个显示器，让用户拖一个矩形，返回裁好的位图。
///
/// 坐标约定：<c>_frozen</c> 是**物理像素**，窗口 Left/Top/Width/Height 与鼠标事件是 **DIP**。
/// 因此 <c>_selection</c>/<c>_startPx</c> 一律存物理像素（CroppedBitmap 要的就是像素），
/// 只在两个边界换算：鼠标事件 DIP→px（乘 scale）、绘制与窗口几何 px→DIP（除 scale）。
/// 不这么做的话 125% 缩放下覆盖层会大 1.25 倍、选区整体错位。
///
/// 单屏缩放假设：整个虚拟屏共用一个 scale。混合 DPI 的多屏没法用单个覆盖层同时对齐两套
/// 比例，Task 11 的按屏覆盖层会取代这里。
/// </summary>
public partial class CaptureOverlay : Window
{
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_SYSCHAR = 0x0106;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_KEYMENU = 0xF100;
    private const int VK_MENU = 0x12;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_F10 = 0x79;

    // 预冻结的轻量视觉反馈画刷（零每帧分配）。
    private static readonly SolidColorBrush s_moveStrokeBrush = CreateFrozenBrush(0xFF, 0x0A, 0x84, 0xFF);
    private static readonly SolidColorBrush s_moveTagBorderBrush = CreateFrozenBrush(0x99, 0x0A, 0x84, 0xFF);
    private static readonly SolidColorBrush s_defaultTagBorderBrush = CreateFrozenBrush(0x40, 0xFF, 0xFF, 0xFF);

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>嗅探探测的节流间隔（毫秒）。Probe 是 UIA 调用，很贵，不能每个 MouseMove 都跑。</summary>
    private const int ProbeIntervalMs = 50;

    /// <summary>判定「单击」的位移阈值（物理像素）：小于它才算单击，否则算拖框。</summary>
    private const int ClickSlopPx = 4;

    /// <summary>单次探测的耗时上限（毫秒）：超过就视为「这次探测没用」，当没命中。</summary>
    private const int ProbeBudgetMs = 12;

    /// <summary>连续多少次超预算就彻底停用嗅探（本次覆盖层生命周期内）。</summary>
    private const int ProbeSlowLimit = 5;

    private readonly BitmapSource _frozen;
    private readonly CaptureSelectionSession _session;
    private readonly LoupePlacementEngine _loupePlacement = new();
    private double _scale;
    private double _sniffScale;
    private readonly int _originX;
    private readonly int _originY;
    private bool _completed;
    private bool _visualMoveMode;

    // 尺寸标签与嗅探标签的轻量测量/位置缓存，避免每帧重复 Measure 或冗余 Canvas.SetLeft/Top。
    private int _tagWidthPx = -1, _tagHeightPx = -1;
    private bool _cachedSizeMoveIcon;
    private double _cachedSizeTagMaxWidth = double.NaN;
    private Size _cachedSizeTagSize;
    private double _lastSizeTagLeft = double.NaN, _lastSizeTagTop = double.NaN;
    private Rect _lastSniffTagRect = Rect.Empty;

    /// <summary>按下时的位置（物理像素），用于在抬起时区分「单击」与「拖框」。</summary>
    private Point _downPx;

    /// <summary>嗅探到的区域（物理像素，相对冻结帧左上角）。null = 当前没命中。</summary>
    private Int32Rect? _sniffed;

    /// <summary>
    /// 按下左键**瞬间**的嗅探框（按下会清掉高亮，但单击采纳要用按下前看到的那个）。
    /// 只为「按下→抬起位移小于 ClickSlopPx」这条单击路径服务。
    /// </summary>
    private Int32Rect? _downSniffed;

    /// <summary>上次探测的时间戳（毫秒），用于 50ms 节流。</summary>
    private long _lastProbeTick;

    /// <summary>连续超预算的探测次数；一次正常就清零。</summary>
    private int _probeSlowCount;

    /// <summary>嗅探是否已在本次覆盖层里停用（宿主太慢时退回纯手拖，见 ProbeSlowLimit）。</summary>
    private bool _probeDisabled;

    /// <summary>本模式只返回选区矩形（物理像素，绝对屏幕坐标），不返回裁剪位图。</summary>
    private bool _selectionOnly;
    private BitmapSource? _result;

    /// <summary>完成（提交选区）或取消（Esc/右键/关闭）时触发，仅触发一次。</summary>
    public event Action<CaptureOverlay, BitmapSource?>? Completed;

    /// <summary>光标移入本屏覆盖层时触发，供多屏协调器切换焦点与清理其余屏悬停框。</summary>
    public event Action<CaptureOverlay>? PointerEntered;

    /// <summary>当前是否正在拖动选区（含自由框选与按住 Alt 整体移动）。</summary>
    public bool IsDragging => _session.IsDragging;

    /// <summary>已选区域对应的屏幕绝对物理像素矩形。</summary>
    public Int32Rect SelectedScreenRectPx => _session.SelectedScreenRectPx;

    /// <summary>清理非拖动状态下的悬停嗅探框与放大镜（光标切去另一块屏时调用）。</summary>
    public void ClearTransientVisuals()
    {
        if (!_session.IsDragging)
        {
            SetSniffed(null);
            HideLens();
        }
    }

    /// <param name="frozen">冻结后的物理像素位图（BGRA32，@96 DPI 元数据）。</param>
    /// <param name="originX">覆盖层左上角的物理像素 X（多屏时可能为负）。</param>
    /// <param name="originY">覆盖层左上角的物理像素 Y。</param>
    /// <param name="scale">显示器的 dpi/96；覆盖层用它把物理像素换成 DIP。</param>
    /// <param name="selectionOnly">是否仅用于选择矩形区域（如长截图）。</param>
    public CaptureOverlay(BitmapSource frozen, int originX, int originY, double scale, bool selectionOnly = false)
    {
        if (!(scale > 0) || double.IsInfinity(scale))
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "缩放比例必须是正数");

        InitializeComponent();
        var configured = (Application.Current as App)?.ColorCopyKey?.ToUpperInvariant();
        _copyKey = configured is { Length: 1 } && configured[0] is >= 'A' and <= 'Z'
            ? (Key)((int)Key.A + (configured[0]-'A')) : Key.V;
        _frozen = frozen;
        _session = new CaptureSelectionSession(frozen.PixelWidth, frozen.PixelHeight, originX, originY);
        _scale = scale;
        _originX = originX;
        _originY = originY;
        _selectionOnly = selectionOnly;
        Frozen.Source = frozen;

        // 物理像素 → DIP。真实外框会在 SourceInitialized/Loaded 用 SetWindowPos 按物理像素钉死。
        Left = originX / scale;
        Top = originY / scale;
        Width = frozen.PixelWidth / scale;
        Height = frozen.PixelHeight / scale;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // 一进来就整屏压暗：冻结帧本身不动，只是告诉用户覆盖层已经接管了输入。
        ResetSelection();

        _lensTimer.Tick += LensTick;
        _cursorWatchTimer.Tick += CursorWatchTick;
        MouseLeave += (_, _) => HideLens();
        Loaded += OnLoaded;
        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Closed += (_, _) =>
        {
            HideLens();
            _lensTimer.Tick -= LensTick;
            _cursorWatchTimer.Stop();
            _cursorWatchTimer.Tick -= CursorWatchTick;
            Deactivated -= OnWindowDeactivated;
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            _lens?.Dispose();
            _lens = null;
            _lensSource = null;
            _lastLayout = null;
            _loupePlacement.Reset();
            if (_captionSampleBuf is not null)
            {
                Array.Clear(_captionSampleBuf);
                _captionSampleBuf = null;
            }
            LensImage.Source = null;
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (!_completed)
            {
                _completed = true;
                Completed?.Invoke(this, null);
            }
        };
    }

    /// <summary>
    /// 模态显示覆盖层；用户框选返回裁剪结果，Esc/右键取消返回 null。
    /// 小于 4px 的空拖会被忽略，覆盖层留在原地等下一次拖。
    /// </summary>
    public BitmapSource? ShowDialogAndCapture()
    {
        _result = null;
        ShowDialog();
        return _result;
    }

    /// <summary>
    /// 只做框选、返回选中的**屏幕绝对物理像素矩形**（v0.4.0 长截图用它定位抓帧区域）。
    /// 取消返回 null。
    /// </summary>
    public Int32Rect? ShowDialogAndSelect()
    {
        _result = null;
        _selectionOnly = true;
        ShowDialog();
        _selectionOnly = false;
        if (_result is null) return null;

        // _session.Selection 是相对冻结帧（虚拟屏左上角）的坐标，必须加上原点才是屏幕绝对坐标。
        return _session.SelectedScreenRectPx;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 只加 WS_EX_TOOLWINDOW（不列进 Alt+Tab / 任务切换器），刻意不加 WS_EX_NOACTIVATE：
        // 覆盖层要靠键盘焦点收 Esc，不能激活就没法取消。
        // Alt+Tab 的登记发生在窗口显示之前，所以这个标志必须在 Show/ShowDialog 之前设好。
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(
            hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex | NativeMethods.WS_EX_TOOLWINDOW));

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        PlaceOnMonitor();
    }

    /// <summary>
    /// 1. 拦截 SC_KEYMENU 与 WM_SYSCHAR，彻底避免 Alt 触发 Win32 隐形菜单栏、系统提示音或卡死放大镜；
    /// 2. 直接捕获左/右 Alt 的按下（WM_SYSKEYDOWN）与松开（WM_SYSKEYUP/WM_KEYUP），
    ///    在按住左键且已形成有效选区时平滑切换「整体移动选区」模式，同时绝不干扰 Alt+Tab 与 Alt+F4。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_KEYMENU)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_SYSCHAR)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_SYSKEYDOWN)
        {
            int vk = wParam.ToInt32();
            if (vk is VK_MENU or VK_LMENU or VK_RMENU)
            {
                bool isRightAlt = vk == VK_RMENU || (vk == VK_MENU && (lParam.ToInt64() & (1L << 24)) != 0);
                bool isRepeat = (lParam.ToInt64() & (1L << 30)) != 0;
                var (cx, cy) = CurrentPointerPhysicalPx();
                if (_session.OnAltKeyDown(isRightAlt, isRepeat, cx, cy))
                    ApplySelectionModeVisuals();
                handled = true;
                return IntPtr.Zero;
            }
            if (vk == VK_F10)
            {
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg is WM_SYSKEYUP or WM_KEYUP)
        {
            int vk = wParam.ToInt32();
            if (vk is VK_MENU or VK_LMENU or VK_RMENU)
            {
                bool isRightAlt = vk == VK_RMENU || (vk == VK_MENU && (lParam.ToInt64() & (1L << 24)) != 0);
                var (cx, cy) = CurrentPointerPhysicalPx();
                if (_session.OnAltKeyUp(isRightAlt, cx, cy))
                    ApplySelectionModeVisuals();
                if (msg == WM_SYSKEYUP)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
            }
            else if (msg == WM_SYSKEYUP && vk == VK_F10)
            {
                handled = true;
                return IntPtr.Zero;
            }
        }
        return IntPtr.Zero;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_completed) return;
        var (cx, cy) = CurrentPointerPhysicalPx();
        if (_session.OnWindowDeactivated(cx, cy))
            ApplySelectionModeVisuals();
        // Alt+Tab 切走窗口且左键未按下时彻底清理半成品拖动状态，防止回来后状态卡死。
        if (_session.IsDragging && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            _downSniffed = null;
            ResetSelection();
        }
    }

    private void PlaceOnMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            _originX, _originY, _frozen.PixelWidth, _frozen.PixelHeight,
            NativeMethods.SWP_NOACTIVATE);
    }

    private void SyncScaleFromDpi(DpiScale dpi)
    {
        if (dpi.DpiScaleX <= 0 || double.IsInfinity(dpi.DpiScaleX)) return;
        if (Math.Abs(dpi.DpiScaleX - _scale) <= 0.001) return;

        _scale = dpi.DpiScaleX;
        Width = _frozen.PixelWidth / _scale;
        Height = _frozen.PixelHeight / _scale;
        _lastLayout = null;
        _lastLoupeLeft = double.NaN;
        _lastLoupeTop = double.NaN;
        _lastSizeTagLeft = double.NaN;
        _lastSizeTagTop = double.NaN;
        _cachedSizeTagMaxWidth = double.NaN;
        _lensX = -1;
        if (SelectionMath.IsUsable(_session.Selection))
            RenderSelection();
        else
            RenderDim();
        if (Loupe.Visibility == Visibility.Visible && NativeMethods.GetCursorPos(out var cursor))
            QueueLens(new Point((cursor.X - _originX) / _scale, (cursor.Y - _originY) / _scale));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        SyncScaleFromDpi(newDpi);
        PlaceOnMonitor();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        PointerEntered?.Invoke(this);
        QueueLens(e.GetPosition(Root));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlaceOnMonitor();
        SyncScaleFromDpi(VisualTreeHelper.GetDpi(this));
        // 记录启动截图瞬间左右 Alt 物理状态：若由 Alt+Z / Alt+C 触发且 Alt 尚未松开，
        // 标记忽略该残留 Alt 直至其完整释放，绝不误入移动模式。
        _session.InitializeAltState(NativeMethods.IsLeftAltPressed(), NativeMethods.IsRightAltPressed());
        if (NativeMethods.GetCursorPos(out var cursor))
        {
            _lastPolledCursorX = cursor.X;
            _lastPolledCursorY = cursor.Y;
            QueueLens(new Point((cursor.X - _originX) / _scale, (cursor.Y - _originY) / _scale));
        }
        if (!_completed)
            _cursorWatchTimer.Start();

        var dpi = VisualTreeHelper.GetDpi(this);
        Log.Debug($"覆盖层 {_frozen.PixelWidth}x{_frozen.PixelHeight}px @({_originX},{_originY}) " +
                  $"scale={_scale:F3} dpi={dpi.DpiScaleX:F3} 窗口={Width:F1}x{Height:F1}dip");
    }

    private HwndSource? _hwndSource;
    private readonly System.Windows.Threading.DispatcherTimer _lensTimer =
        new(System.Windows.Threading.DispatcherPriority.Render);
    // 兜底光标同步：仅在截图窗口存活期间运行（关闭立即停止），静止时 0 渲染 0 分配，
    // 仅当系统焦点锁/外部菜单短暂吞掉 WM_MOUSEMOVE 且物理光标确实移动时接管刷新，防止放大镜卡死。
    private readonly System.Windows.Threading.DispatcherTimer _cursorWatchTimer =
        new(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly Key _copyKey;
    private GlassLens? _lens;
    private BitmapSource? _lensSource;
    private Point _lensPoint;
    private long _lastLensFrame;
    private long _lastMouseMoveTick;
    private int _lastPolledCursorX = int.MinValue, _lastPolledCursorY = int.MinValue;
    private int _lensX = -1, _lensY = -1;
    private double _lastLoupeLeft = double.NaN, _lastLoupeTop = double.NaN;
    private bool? _lastDarkCaption;
    private bool _placementDirty;
    private LoupeLayoutInput? _lastLayout;
    private bool _captionDark = true;
    private int[]? _captionSampleBuf;

    private void CursorWatchTick(object? sender, EventArgs e)
    {
        if (_completed || !IsVisible)
        {
            _cursorWatchTimer.Stop();
            return;
        }
        if (!NativeMethods.GetCursorPos(out var cursor)) return;
        if (Environment.TickCount64 - _lastMouseMoveTick <= 40) return;
        if (cursor.X == _lastPolledCursorX && cursor.Y == _lastPolledCursorY) return;
        _lastPolledCursorX = cursor.X;
        _lastPolledCursorY = cursor.Y;

        // 正常 OnMouseMove 活跃时不介入；仅当 MouseMove 未送达时兜底同步放大镜。

        bool insideMonitor = cursor.X >= _originX && cursor.X < _originX + _frozen.PixelWidth &&
                             cursor.Y >= _originY && cursor.Y < _originY + _frozen.PixelHeight;
        if (!insideMonitor)
        {
            if (!_session.IsDragging && Loupe.Visibility == Visibility.Visible)
                HideLens();
            return;
        }
        QueueLens(new Point((cursor.X - _originX) / _scale, (cursor.Y - _originY) / _scale));
    }

    private void HideLens()
    {
        _lensTimer.Stop();
        if (Loupe.Visibility != Visibility.Collapsed)
            Loupe.Visibility = Visibility.Collapsed;
        _lastLayout = null;
        _lastLoupeLeft = double.NaN;
        _lastLoupeTop = double.NaN;
    }

    private void QueueLens(Point point)
    {
        _lensPoint = point;
        long delay = 16 - (Environment.TickCount64 - _lastLensFrame);
        if (delay <= 0 || Loupe.Visibility != Visibility.Visible)
            LensTick(null, EventArgs.Empty);
        else if (!_lensTimer.IsEnabled)
        {
            _lensTimer.Interval = TimeSpan.FromMilliseconds(delay);
            _lensTimer.Start();
        }
    }

    private void LensTick(object? sender, EventArgs e)
    {
        _lensTimer.Stop();
        if (_completed || !IsVisible) return;
        ShowLens(_lensPoint);
    }

    private void ShowLens(Point point)
    {
        double width = _frozen.PixelWidth / _scale, height = _frozen.PixelHeight / _scale;
        // 仅当光标已离开当前显示器（跨到另一块显示器）时才隐藏本屏放大镜；
        // 光标在本屏内时放大镜始终保持显示，绝不通过隐藏规避遮挡。
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height)
        {
            HideLens();
            return;
        }
        // DIP conversion can return 119.999999 for physical pixel 120.
        int x = Math.Min(_frozen.PixelWidth - 1, (int)(point.X * _scale + 1e-6));
        int y = Math.Min(_frozen.PixelHeight - 1, (int)(point.Y * _scale + 1e-6));
        var desiredKey = GlassLensMapKey.Create(_scale);
        if (_lens == null || _lens.MapKey != desiredKey)
        {
            _lens?.Dispose();
            _lens = new GlassLens(_scale);
            LensImage.Source = _lens.Surface;
            _lensX = -1;
            _lastDarkCaption = null;
        }

        // 在单次协同计算中同时确定放大镜方位与尺寸标签避让位置（零堆分配、零循环跳动）。
        var (loupeLeft, loupeTop, posChanged) = ApplyFloatingPlacements(point, width, height);

        bool pixelChanged = _lensX != x || _lensY != y;
        if (pixelChanged || posChanged)
        {
            _lensSource ??= _frozen.Format == PixelFormats.Bgr32 || _frozen.Format == PixelFormats.Bgra32
                || _frozen.Format == PixelFormats.Pbgra32 ? _frozen
                : new FormatConvertedBitmap(_frozen, PixelFormats.Bgr32, null, 0);
            if (pixelChanged)
            {
                _lens.Update(_lensSource, x, y);
                _lensX = x;
                _lensY = y;
                int rgb = _lens.CenterRgb;
                LensCoords.Text = $"({x},{y}) #{rgb:X6}";
            }
            bool darkCaption = SampleCaptionBackgroundIsLight(_lensSource, loupeLeft, loupeTop);
            if (_lastDarkCaption != darkCaption)
            {
                _lastDarkCaption = darkCaption;
                LensCoords.Foreground = darkCaption ? Brushes.Black : Brushes.White;
                CoordHalo.Color = darkCaption ? Colors.White : Colors.Black;
            }
        }
        _placementDirty = false;
        _lastLensFrame = Environment.TickCount64;
        if (Loupe.Visibility != Visibility.Visible)
            Loupe.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 统一在单次布局计算中确定放大镜与尺寸标签的协同位置（当前显示器本地 DIP 空间），
    /// 位置未变时不重复写 Canvas 属性，避免双向反馈循环跳动与冗余布局开销。
    /// </summary>
    private (double LoupeLeft, double LoupeTop, bool LoupeMoved) ApplyFloatingPlacements(
        Point cursorDip, double screenWidthDip, double screenHeightDip)
    {
        var currentSelPx = _session.Selection;
        bool hasSelection = _session.IsDragging && SizeTag.Visibility == Visibility.Visible;
        Rect selectionDip = hasSelection ? ToDip(currentSelPx) : Rect.Empty;
        bool hasSizeTag = hasSelection;

        bool hasOtherTag = !hasSelection && SniffTag.Visibility == Visibility.Visible &&
                           _lastSniffTagRect.Width > 0 && _lastSniffTagRect.Height > 0;

        var input = new LoupeLayoutInput(
            CursorX: cursorDip.X,
            CursorY: cursorDip.Y,
            ScreenWidth: screenWidthDip,
            ScreenHeight: screenHeightDip,
            LoupeWidth: Loupe.Width,
            LoupeHeight: Loupe.Height,
            IsDragging: _session.IsDragging,
            IsMovingSelection: _session.IsMoving,
            HasSelection: hasSelection,
            SelectionRect: selectionDip,
            AnchorX: _session.AnchorX / _scale,
            AnchorY: _session.AnchorY / _scale,
            ActiveX: _session.ActiveX / _scale,
            ActiveY: _session.ActiveY / _scale,
            HasSizeTag: hasSizeTag,
            SizeTagWidth: hasSizeTag ? _cachedSizeTagSize.Width : 0,
            SizeTagHeight: hasSizeTag ? _cachedSizeTagSize.Height : 0,
            HasOtherTag: hasOtherTag,
            OtherTagRect: hasOtherTag ? _lastSniffTagRect : Rect.Empty);

        // 拖动绘制与放大镜采样可能共用同一帧，避免重复评分。
        if (_lastLayout is { } last && last.Equals(input))
            return (_lastLoupeLeft, _lastLoupeTop, _placementDirty);
        _lastLayout = input;
        var result = _loupePlacement.Compute(in input);

        bool loupeMoved = false;
        if (result.LoupeRect.X != _lastLoupeLeft)
        {
            Canvas.SetLeft(Loupe, result.LoupeRect.X);
            _lastLoupeLeft = result.LoupeRect.X;
            loupeMoved = true;
        }
        if (result.LoupeRect.Y != _lastLoupeTop)
        {
            Canvas.SetTop(Loupe, result.LoupeRect.Y);
            _lastLoupeTop = result.LoupeRect.Y;
            loupeMoved = true;
        }

        if (result.HasSizeTag)
        {
            if (result.SizeTagRect.X != _lastSizeTagLeft)
            {
                Canvas.SetLeft(SizeTag, result.SizeTagRect.X);
                _lastSizeTagLeft = result.SizeTagRect.X;
            }
            if (result.SizeTagRect.Y != _lastSizeTagTop)
            {
                Canvas.SetTop(SizeTag, result.SizeTagRect.Y);
                _lastSizeTagTop = result.SizeTagRect.Y;
            }
        }

        _placementDirty |= loupeMoved;
        return (result.LoupeRect.X, result.LoupeRect.Y, _placementDirty);
    }

    /// <summary>
    /// 采样放大框下方坐标文字背后的实际桌面背景亮度（叠加暗幕 #24000000 权重与滞回阈值），
    /// 保证无边框文字在浅色/深色桌面上均清晰可读且不闪烁。
    /// </summary>
    private unsafe bool SampleCaptionBackgroundIsLight(BitmapSource source, double loupeLeftDip, double loupeTopDip)
    {
        int rx = Math.Clamp((int)Math.Round((loupeLeftDip + 18) * _scale), 0, source.PixelWidth - 1);
        int rw = Math.Clamp((int)Math.Round(120 * _scale), 1, source.PixelWidth - rx);
        int ry = Math.Clamp((int)Math.Round((loupeTopDip + 127) * _scale), 0, source.PixelHeight - 1);

        if (_captionSampleBuf is null || _captionSampleBuf.Length < rw)
            _captionSampleBuf = new int[rw];

        fixed (int* bufPtr = _captionSampleBuf)
        {
            source.CopyPixels(new Int32Rect(rx, ry, rw, 1), (IntPtr)bufPtr, rw * sizeof(int), rw * sizeof(int));
        }

        long sum = 0;
        int count = 0;
        int step = Math.Max(1, (int)Math.Round(2 * _scale));
        for (int i = 0; i < rw; i += step)
        {
            int rgb = _captionSampleBuf[i];
            sum += 54 * ((rgb >> 16) & 255) + 183 * ((rgb >> 8) & 255) + 19 * (rgb & 255);
            count++;
        }
        if (count == 0) return _captionDark;

        // 暗幕 #24000000 透明度约 36/255，背景亮度约衰减至 219/255 ≈ 0.859。
        long dimmedSum = sum * 219 / 255;
        _captionDark = dimmedSum >= (_captionDark ? 115L : 145L) * 256 * count;
        return _captionDark;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_session.IsDragging) return;
        var dip = e.GetPosition(Root);
        var (cx, cy) = ToPxInt(dip);
        // 同步物理 Alt 键态（避免启动热键 Alt 早已释放但窗口未收到 KeyUp 导致残留锁未解）。
        _session.ReconcileAltState(NativeMethods.IsLeftAltPressed(), NativeMethods.IsRightAltPressed(), cx, cy);
        // 记下按下点：抬起时靠它判断「单击」还是「拖框」。不能用选区尺寸判断——
        // 用户可能点在嗅探框里只挪了 2px，那时选区几乎为零，会把单击误判成空拖。
        _downPx = new Point(cx, cy);
        // 记下按下前看到的嗅探框：紧接着的 SetSniffed(null) 会把 _sniffed 清掉，
        // 而单击采纳要用的正是用户按下时看到的那个框。
        _downSniffed = _sniffed;
        // 进入拖动前清掉嗅探高亮，否则拖框时候选框还挂着。
        SetSniffed(null);
        // 新的一次拖选从空白开始，不沿用上一次留下的框（包括空拖之后残留的）。
        ResetSelection();
        _session.BeginSelection(cx, cy);
        ApplySelectionModeVisuals();
        CaptureMouse();
        QueueLens(dip);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _lastMouseMoveTick = Environment.TickCount64;
        _lastPolledCursorX = int.MinValue; // Reconcile once after the final mouse event.
        var dip = e.GetPosition(Root);
        _lensPoint = dip;
        // 左键还必须真的按着：鼠标捕获可能已经丢了（Alt+Tab、别的窗口 SetCapture、UAC 弹窗），
        // 只信 IsDragging 的话选区会跟着不按键的光标跑，下一次零星的松开还会提交出一个假矩形。
        if (!_session.IsDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            // 不在拖动中才探测：拖动时探测会跟着鼠标乱闪，而且拖框要的精度比嗅探高。
            // 走这个分支却还挂着拖动状态，说明左键已经松了（鼠标捕获丢了），
            // 这次拖作废——顺手清掉按下时记下的嗅探框与半成品选区。
            if (_session.IsDragging)
            {
                _downSniffed = null;
                ResetSelection();
            }
            ProbeUnderCursor(dip);
        }
        else
        {
            UpdateSelection(dip);
        }
        // 先更新本次指针对应的选区与标签，再采样，避免旧选区干扰方向迟滞。
        QueueLens(dip);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_session.IsDragging) return;
        // 拖到一半被打断：丢掉半成品选区并退出移动模式，等用户重新拖。
        _downSniffed = null;
        ResetSelection();
        QueueLens(Mouse.GetPosition(Root));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_session.IsDragging) return;
        var dip = e.GetPosition(Root);
        var (cx, cy) = ToPxInt(dip);
        QueueLens(dip);
        var adopt = !_session.IsMoving && IsClick(dip) ? _downSniffed : null;
        _downSniffed = null;
        // 收尾更新：若正在按住 Alt 移动，直接按移动状态提交当前选区，绝不重算为普通拖动。
        var finalRect = _session.CompleteSelection(cx, cy);
        ApplySelectionModeVisuals();
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!SelectionMath.IsUsable(finalRect))
        {
            // 空拖：如果刚才是「单击」（位移小于 ClickSlopPx）且按下时有嗅探框，就采纳它，
            // 一次点击直接截图，不必再拖边框。
            if (adopt is not null)
            {
                _session.AdoptSelection(adopt.Value);
                Commit();
                return;
            }

            // 真的是空拖/误点：只有 Esc 和右键能取消整个截图，这里留在覆盖层里等下一次拖。
            ResetSelection();
            return;
        }
        RenderSelection();
        Commit();
    }

    /// <summary>抬起点距按下点是否小于 <see cref="ClickSlopPx"/>（物理像素），即「单击」而非拖框。</summary>
    private bool IsClick(Point dip)
    {
        var (px, py) = ToPxInt(dip);
        var dx = px - _downPx.X;
        var dy = py - _downPx.Y;
        return dx * dx + dy * dy < ClickSlopPx * ClickSlopPx;
    }

    /// <summary>右键取消（brief Step 7）。</summary>
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        e.Handled = true;
        Cancel();
    }

    private void UpdateSelection(Point dip)
    {
        var (cx, cy) = ToPxInt(dip);
        // 一旦拖出点击范围，折回起点也不应误采纳整个候选窗口。
        if (_downSniffed is not null && !IsClick(dip))
            _downSniffed = null;
        // 在现有鼠标事件中轻量同步物理 Alt 键态作为键盘事件丢失兜底（无额外轮询与内存分配）。
        if (_session.ReconcileAltState(NativeMethods.IsLeftAltPressed(), NativeMethods.IsRightAltPressed(), cx, cy))
            ApplySelectionModeVisuals();
        if (_session.UpdatePointer(cx, cy))
            RenderSelection();
    }

    /// <summary>切换「自由框选」与「按住 Alt 整体移动选区」的轻量视觉反馈（仅状态变化时更新）。</summary>
    private void ApplySelectionModeVisuals()
    {
        bool moving = _session.IsMoving;
        if (_visualMoveMode == moving) return;
        _visualMoveMode = moving;

        Cursor = moving ? Cursors.SizeAll : Cursors.Cross;
        Sel.Stroke = moving ? s_moveStrokeBrush : Brushes.White;
        MoveIcon.Visibility = moving ? Visibility.Visible : Visibility.Collapsed;
        SizeTag.BorderBrush = moving ? s_moveTagBorderBrush : s_defaultTagBorderBrush;

        if (moving) _downSniffed = null;
        if (_session.IsDragging && SelectionMath.IsUsable(_session.Selection))
            RenderSelection();
    }

    /// <summary>获取当前鼠标相对冻结帧左上角的物理像素坐标（优先使用 Win32 实时物理坐标）。</summary>
    private (int X, int Y) CurrentPointerPhysicalPx()
    {
        if (NativeMethods.GetCursorPos(out var pt))
            return (pt.X - _originX, pt.Y - _originY);
        return ToPxInt(Mouse.GetPosition(Root));
    }

    /// <summary>DIP → 物理像素整数。鼠标位置从这个边界进入像素世界。</summary>
    private (int X, int Y) ToPxInt(Point dip) =>
        CaptureSelectionSession.DipToPhysicalPixel(dip.X, dip.Y, _scale);

    /// <summary>DIP → 物理像素。鼠标位置从这个边界进入像素世界。</summary>
    private Point ToPx(Point dip) => new(dip.X * _scale, dip.Y * _scale);

    /// <summary>物理像素 → DIP。画布上的元素与几何都活在 DIP 里。</summary>
    private Rect ToDip(Int32Rect px) => new(
        px.X / _scale, px.Y / _scale, px.Width / _scale, px.Height / _scale);

    /// <summary>
    /// 重画暗幕：优先给手拖选区挖洞，其次给嗅探框挖洞，都没有就整屏压暗。
    ///
    /// 为什么要给嗅探框也挖洞：有了洞，框内那块的冻结帧保持原样亮着，用户才能看清
    /// 「要截的这块内容长什么样」再决定点不点。只靠 Canvas 里元素的前后顺序做不到这件事
    /// —— 暗幕盖不盖由 <c>Dim.Data</c> 的几何决定，与谁先谁后无关。
    ///
    /// 拖动中 <c>_sniffed</c> 恒为 null（按下即清空、拖动中不探测），所以拖框路径与 v0.4.0 完全一致。
    /// </summary>
    private readonly RectangleGeometry _dimOuter = new();
    private readonly RectangleGeometry _dimHole = new();

    private void RenderDim()
    {
        if (Dim.Data is not GeometryGroup)
        {
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(_dimOuter);
            group.Children.Add(_dimHole);
            Dim.Data = group;
        }
        var bounds = new Rect(0,0,_frozen.PixelWidth/_scale,_frozen.PixelHeight/_scale);
        if (_dimOuter.Rect != bounds) _dimOuter.Rect = bounds;
        var hole = SelectionMath.IsUsable(_session.Selection) ? _session.Selection : _sniffed;
        var inner = hole is null ? Rect.Empty : ToDip(hole.Value);
        if (_dimHole.Rect != inner) _dimHole.Rect = inner;
    }

    /// <summary>
    /// 光标处的控件探测（节流 50ms）。命中则把相对覆盖层的物理像素矩形存进 _sniffed。
    ///
    /// 坐标链路：鼠标给的是**相对窗口的 DIP**，<c>ToPx</c> 换成相对冻结帧的物理像素，
    /// 再加上 <c>_originX/_originY</c> 才是 <see cref="WindowSniffer.Probe"/> 要的
    /// **屏幕绝对物理像素**。这里没有第三条换算路径——只是复用既有的 <c>ToPx</c> 与原点。
    /// </summary>
    private void ProbeUnderCursor(Point dip)
    {
        // 长截图选区模式（ShowDialogAndSelect）的语义是「用户自己框」，自动嗅探会误导用户
        // 去采纳一块他没确认的区域，所以这种模式下直接跳过探测。
        if (_selectionOnly) return;

        // 已在这个覆盖层里停用：别再拿 UIA 去打慢宿主。
        if (_probeDisabled) return;

        // 节流必须在 Probe 之前：UIA 调用很贵，不能每来一个 MouseMove 都跑。
        var now = Environment.TickCount64;
        if (now - _lastProbeTick < ProbeIntervalMs) return;
        _lastProbeTick = now;

        var px = ToPx(dip);
        var screenX = (int)Math.Round(px.X + _originX);
        var screenY = (int)Math.Round(px.Y + _originY);

        // Probe 是**跨进程同步调用**，50ms 节流只限频率、不改单次耗时：宿主卡死时
        // FromPoint 可能阻塞数百毫秒，表现为「一移光标就卡」。这里给单次探测记时，
        // 超预算就丢弃结果（不能改成异步/后台线程：UIA 客户端对象是 apartment-bound 的）。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hit = WindowSniffer.Probe(screenX, screenY, Environment.ProcessId);
        sw.Stop();

        if (sw.ElapsedMilliseconds > ProbeBudgetMs)
        {
            // 慢探测的结果可能是「很久以前的坐标对应的控件」，采信它会让候选框乱跳，直接当没命中。
            // 注意：这里**不**每次超预算都 SetSniffed(null)——那本身又是一次全屏暗幕重绘，
            // 慢宿主下等于每次移动都重建一次几何。只在真正停用时清一次。
            if (++_probeSlowCount >= ProbeSlowLimit)
            {
                _probeDisabled = true;
                Log.Debug($"嗅探连续 {ProbeSlowLimit} 次超 {ProbeBudgetMs}ms，已停用本次覆盖层的自动嗅探");
                SetSniffed(null);
            }
            return;
        }
        _probeSlowCount = 0;   // 这次正常，清零

        if (hit is null)
        {
            // v0.5.1 诊断：嗅探没命中时把原因记下来（节流后频率很低，不会刷日志）。
            // 没有这行就只能靠猜——"候选框不出现"可能是没找到窗口、也可能是被过滤了。
            if (WindowSniffer.LastRejectReason is { } reason)
            {
                Log.Debug($"嗅探未命中 @{screenX},{screenY}: {reason}");
            }
            SetSniffed(null);
            return;
        }

        // 屏幕绝对坐标 → 相对冻结帧。再夹进冻结帧范围：控件可能跨出冻结帧（比屏幕大、
        // 或者在另一块屏上），不夹的话 CroppedBitmap 会越界。
        var rel = new Int32Rect(
            hit.Value.X - _originX,
            hit.Value.Y - _originY,
            hit.Value.Width,
            hit.Value.Height);
        rel = SelectionMath.Clamp(rel, _frozen.PixelWidth, _frozen.PixelHeight);
        if (!SelectionMath.IsUsable(rel))
        {
            // 被夹成 0 宽/0 高（完全在冻结帧外），当没命中。
            SetSniffed(null);
            return;
        }

        // v1.2：不做面积拒绝。旧代码在这里挡掉 >80% 的区域，理由是 v0.4.1 的 UIA 会
        // 给某些宿主窗口返回几乎整屏的 Group 矩形。现在嗅探来源换成了 WindowFromPoint
        // 的顶层窗口 + DWM 可见边界，那个异常矩形根本不存在了；而 80% 的副作用是
        // **窗口一最大化（1920x1020 ≈ 94%）就框选失效**。真·整屏窗口（F11 全屏、
        // UWP 全屏）也该能框，所以不设上限。
        SetSniffed(rel, SniffLabelOf(hit.Value));
    }

    /// <summary>嗅探标签里的名字：控件 Name 优先；没有名字就退回控件类型名（去掉 <c>ControlType.</c> 前缀）。</summary>
    private static string SniffLabelOf(SniffedRegion hit)
    {
        if (!string.IsNullOrWhiteSpace(hit.Label)) return hit.Label.Trim();

        var type = hit.ControlTypeName;
        const string prefix = "ControlType.";
        if (type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) type = type[prefix.Length..];
        return type;
    }

    /// <summary>
    /// 采纳（或清空）嗅探高亮：存值 → 显示/隐藏 <c>SniffBox</c> 与 <c>SniffTag</c> →
    /// 按 <c>_scale</c> 换算成 DIP 摆放。这是 px→DIP 的既有边界，不引入新的换算路径。
    /// 单击采纳与 Enter 提交都读 <c>_sniffed</c>，所以这里是嗅探状态的唯一出口。
    /// </summary>
    /// <param name="region">相对冻结帧的物理像素矩形；null = 清空。</param>
    /// <param name="label">标签里的名字，空串时只写尺寸。</param>
    private void SetSniffed(Int32Rect? region, string label = "")
    {
        // 已经是「没有嗅探框」的状态时直接返回：否则每次鼠标移动都会重建整屏
        // RectangleGeometry 并赋给 Dim.Data，等于以 ~20Hz 的频率做全屏暗幕重绘（实测悬停桌面时白烧 CPU）。
        // 注意早退条件必须是「两个都 null」——_sniffed 有值而新 region 为 null 时仍要走完整路径把框清掉。
        if (region is null && _sniffed is null) return;

        if (region is { } next && _sniffed is { } last && next.Equals(last)
            && _sniffScale == _scale && SniffText.Text == label) return;
        _sniffScale = _scale;
        _sniffed = region;

        if (region is null)
        {
            SniffBox.Visibility = Visibility.Collapsed;
            SniffTag.Visibility = Visibility.Collapsed;
            _lastSniffTagRect = Rect.Empty;
            // 没嗅探框了，暗幕相应恢复成「要么挖手拖选区、要么整屏压暗」。
            RenderDim();
            return;
        }

        var px = region.Value;
        var dip = ToDip(px);

        SniffBox.Visibility = Visibility.Visible;
        SniffBox.Width = dip.Width;
        SniffBox.Height = dip.Height;
        Canvas.SetLeft(SniffBox, dip.X);
        Canvas.SetTop(SniffBox, dip.Y);

        SniffText.Text = label;
        SniffSize.Margin = new Thickness(label.Length == 0 ? 0 : 8, 0, 0, 0);
        SniffSize.Text = $"{px.Width} × {px.Height}";
        _lastSniffTagRect = PositionTag(SniffTag, dip);

        // 暗幕给嗅探框挖洞：框内保持原样亮着，才能判断要不要截这块。
        RenderDim();
    }

    private void RenderSelection()
    {
        var current = _session.Selection;
        // 物理像素 → DIP。画布上的所有元素都活在 DIP 里。
        var sel = ToDip(current);

        Sel.Visibility = Visibility.Visible;
        Sel.Width = sel.Width;
        Sel.Height = sel.Height;
        Canvas.SetLeft(Sel, sel.X);
        Canvas.SetTop(Sel, sel.Y);

        // 暗幕用 EvenOdd 在整屏矩形里挖掉选区：洞里的冻结帧保持原样，洞外压暗。
        RenderDim();


        if (SizeTag.Visibility != Visibility.Visible)
            SizeTag.Visibility = Visibility.Visible;

        EnsureSizeTagMeasured(current);
        double width = _frozen.PixelWidth / _scale, height = _frozen.PixelHeight / _scale;
        ApplyFloatingPlacements(_lensPoint, width, height);
    }

    /// <summary>仅当尺寸标签文案、移动图标或最大宽度变化时才重新 Measure，Alt 整体移动期间 0 次 Measure。</summary>
    private void EnsureSizeTagMeasured(Int32Rect current)
    {
        const double gap = 4;
        double width = _frozen.PixelWidth / _scale;
        double maxWidth = Math.Clamp(width - 2 * gap, 0, 320);
        bool moveIconVisible = MoveIcon.Visibility == Visibility.Visible;

        bool textChanged = _tagWidthPx != current.Width || _tagHeightPx != current.Height;
        if (textChanged)
        {
            SizeText.Text = $"{current.Width} × {current.Height}";
            _tagWidthPx = current.Width;
            _tagHeightPx = current.Height;
        }

        if (!textChanged &&
            _cachedSizeTagSize.Width > 0 &&
            _cachedSizeMoveIcon == moveIconVisible &&
            _cachedSizeTagMaxWidth == maxWidth)
        {
            return;
        }

        _cachedSizeMoveIcon = moveIconVisible;
        _cachedSizeTagMaxWidth = maxWidth;
        SizeTag.MaxWidth = maxWidth;
        SizeTag.Child.InvalidateMeasure();
        SizeTag.InvalidateMeasure();
        SizeTag.Measure(new Size(maxWidth, double.PositiveInfinity));
        _cachedSizeTagSize = SizeTag.DesiredSize;
    }

    private Rect PositionTag(Border tag, Rect selection)
    {
        const double gap = 4;
        double width = _frozen.PixelWidth / _scale, height = _frozen.PixelHeight / _scale;
        tag.MaxWidth = Math.Clamp(width - 2 * gap, 0, 320);
        tag.Visibility = Visibility.Visible;
        // 标签文字可能刚刚变化；同步测量前主动使父级布局失效，避免沿用上一帧宽度。
        tag.Child.InvalidateMeasure();
        tag.InvalidateMeasure();
        tag.Measure(new Size(tag.MaxWidth, double.PositiveInfinity));
        var size = tag.DesiredSize;
        double y = selection.Top - gap - size.Height;
        if (y < gap)
            y = selection.Height < size.Height + 2 * gap
                ? selection.Bottom + gap : selection.Top + gap;
        double x = Math.Clamp(selection.Left, gap, Math.Max(gap, width - size.Width - gap));
        y = Math.Clamp(y, gap, Math.Max(gap, height - size.Height - gap));
        Canvas.SetLeft(tag, x);
        Canvas.SetTop(tag, y);
        return new Rect(x, y, size.Width, size.Height);
    }

    /// <summary>丢弃当前选区，回到「整屏压暗、没有洞」的初始画面。</summary>
    private void ResetSelection()
    {
        _session.Reset();
        ApplySelectionModeVisuals();
        Sel.Visibility = Visibility.Collapsed;
        SizeTag.Visibility = Visibility.Collapsed;
        _lastLayout = null;
        _lastSizeTagLeft = double.NaN;
        _lastSizeTagTop = double.NaN;
        // 只清选区：_sniffed 不动（Alt+Tab 回来后用户还想用那个候选框）。
        RenderDim();
    }

    private void Commit()
    {
        if (_completed) return;
        var rect = _session.Selection;
        // A stored CroppedBitmap would keep its entire monitor alive. Selection-only
        // results are temporary; a full-screen shot already owns exactly its pixels.
        if (_selectionOnly)
        {
            _result = new CroppedBitmap(_frozen, rect);
            _result.Freeze();
        }
        else if (_frozen.IsFrozen && rect.Width == _frozen.PixelWidth &&
                 rect.Height == _frozen.PixelHeight)
            _result = _frozen;
        else
            _result = BitmapRegion.Copy(_frozen, rect);

        // 长截图模式只把 _result 当作「用户已确认」的信号，真正的返回值是 ShowDialogAndSelect
        // 换算出的屏幕绝对矩形；这里除了日志分支外与普通截图路径完全一致。
        if (_selectionOnly)
            Log.Debug($"长截图选区 {rect.X + _originX},{rect.Y + _originY} {rect.Width}x{rect.Height}px");
        else
            Log.Debug($"选区 {rect.X + _originX},{rect.Y + _originY} {rect.Width}x{rect.Height}px");

        _completed = true;
        Completed?.Invoke(this, _result);
        Close();
    }

    private void Cancel()
    {
        _result = null;
        if (_completed) return;
        _downSniffed = null;
        ResetSelection();
        if (IsMouseCaptured) ReleaseMouseCapture();
        _completed = true;
        Completed?.Invoke(this, null);
        Close();
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt or Key.F10)
        {
            if (e.SystemKey is Key.LeftAlt or Key.RightAlt)
            {
                var (cx, cy) = CurrentPointerPhysicalPx();
                if (_session.OnAltKeyUp(e.SystemKey == Key.RightAlt, cx, cy))
                    ApplySelectionModeVisuals();
            }
            e.Handled = true;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt or Key.F10)
        {
            if (e.SystemKey is Key.LeftAlt or Key.RightAlt)
            {
                var (cx, cy) = CurrentPointerPhysicalPx();
                if (_session.OnAltKeyDown(e.SystemKey == Key.RightAlt, e.IsRepeat, cx, cy))
                    ApplySelectionModeVisuals();
            }
            e.Handled = true;
            return;
        }
        if (e.Key == _copyKey && Keyboard.Modifiers == ModifierKeys.None && !NativeMethods.IsAltPressed() && !_completed)
        {
            e.Handled = true;
            if (e.IsRepeat || !NativeMethods.GetCursorPos(out var cursor)) return;
            // Flush a pending throttled pointer move before copying.
            _lensTimer.Stop();
            ShowLens(new Point((cursor.X-_originX)/_scale,(cursor.Y-_originY)/_scale));
            if (_lens == null || Loupe.Visibility != Visibility.Visible) return;
            if (Services.ClipboardService.TrySetText($"#{_lens.CenterRgb:X6}", out _))
                Cancel();
            else
                LensCoords.Text = "复制失败，请重试";
            return;
        }
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
        else if (e.Key == Key.Enter)
        {
            // 有手拖的选区优先（用户明确框过的比悬停命中的更可信）；
            // 没有就采纳嗅探框，这样「悬停 → 直接 Enter」也能截，不用先点一下。
            if (SelectionMath.IsUsable(_session.Selection))
            {
                e.Handled = true;
                Commit();
            }
            else if (_sniffed is not null)
            {
                e.Handled = true;
                _session.AdoptSelection(_sniffed.Value);
                Commit();
            }
        }
    }
}
