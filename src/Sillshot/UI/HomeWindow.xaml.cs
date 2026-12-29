using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Services;

namespace Sillshot.UI;

/// <summary>
/// 首页（v1.0）：程序的主界面。
///
/// 左侧导航：历史记录 / 使用指南 / 设置。
/// 历史记录合并展示本次会话的原始记录和编辑成品，支持分类筛选。
///
/// 关闭行为由设置决定（<see cref="AppSettings.CloseAction"/>）：
/// ask = 每次弹窗问，可勾「下次不再提示」；否则直接按配置执行。
/// </summary>
public partial class HomeWindow : Window
{
    private AppSettings _settings;
    private readonly SettingsPanel _settingsPanel;
    private readonly HistoryStore _history;
    private readonly EditedStore _editedStore;
    private readonly Sillshot.Core.Storage.MediaAssetManager? _assets;

    /// <summary>保存设置后由宿主回调：落盘 + 应用新配置（重绑热键、改队列上限等）。</summary>
    private readonly Action<AppSettings>? _onSettingsSaved;

    /// <summary>关闭时是否需要走「询问/执行动作」流程（避免程序退出时重复弹窗）。</summary>
    private bool _forceQuit;

    /// <summary>当前选中的导航页（用于「切回时刷新」）。</summary>
    private string _currentPage = "history";

    // ---------------- 窗口尺寸自适应与记忆 ----------------

    private bool _isApplyingAdaptiveBounds;
    private bool _hasUserResized;
    private bool _pendingRestoreMaximized;
    private double _lastNormalWidth;
    private double _lastNormalHeight;
    private System.Windows.Threading.DispatcherTimer? _windowSizeSaveTimer;

    public HomeWindow(
        AppSettings settings,
        HistoryStore history,
        EditedStore editedStore,
        Func<AppSettings, bool> applyHotkeys,
        Func<string, bool>? probeAvailable = null,
        Func<Action>? suspendHotkeys = null,
        Action<AppSettings>? onSettingsSaved = null,
        Sillshot.Core.Storage.MediaAssetManager? assets = null,
        Action? onClearHistory = null)
    {
        InitializeComponent();

        _settings = settings;
        InitializeLibraryOptions();
        _history = history;
        _editedStore = editedStore;
        _assets = assets;
        _onSettingsSaved = onSettingsSaved;

        // 设置面板复用原窗口的全部校验与回滚逻辑
        _settingsPanel = new SettingsPanel(settings, applyHotkeys, probeAvailable, suspendHotkeys, assets, onClearHistory);
        _settingsPanel.SaveRequested += OnSettingsSaved;
        // v1.2.3：自动保存——面板任何设置项改动即触发保存（替代已移除的「保存设置」按钮）。
        _settingsPanel.SettingChanged += OnSettingAutoSave;
        SettingsHost.Children.Add(_settingsPanel);
        UpdateSessionHint(settings);

        // 版本号放底部居中（用户要求）。取程序集版本，避免手写不一致。
        VersionText.Text = BuildVersionText();

        // 热键提示按当前设置填，改设置后重开首页才会更新——够用，且避免监听复杂度
        GuideHotkeys.Text =
            $"截图：{settings.HotkeyCapture}　　显示/隐藏绳子：{settings.HotkeyToggleLine}　　" +
            $"长截图：{settings.HotkeyScrollCapture}";

        _history.Changed += OnLibraryChanged;
        _editedStore.Changed += OnLibraryChanged;
        IsVisibleChanged += (_,_) =>
        {
            if (!IsVisible)
            {
                _savedHistoryOffset = HistoryScroll.VerticalOffset;
                ReleaseHistoryCards();
            }
            else if (_currentPage == "history")
            {
                RefreshHistory();
                if (_savedHistoryOffset > 0) HistoryScroll.ScrollToVerticalOffset(_savedHistoryOffset);
            }
        };
        Closed += (_,_) =>
        {
            _history.Changed -= OnLibraryChanged;
            _editedStore.Changed -= OnLibraryChanged;
            _notice.Stop();
            CancelCopy();
        };

        // 初始选中项必须在**所有控件就绪之后**设置。
        //
        // 不能在 XAML 里写 IsChecked="True"：那会在 InitializeComponent 期间
        // 就触发 Checked 事件，此时后面的控件（HistoryPanel 等）还没构造出来，
        // RefreshHistory 会直接 NullReferenceException。
        FilterAll.IsChecked = true;
        NavHistory.IsChecked = true;

        // 显式切到历史页：RadioButton 分组在程序化设置时不一定按预期落定，
        // 这里直接调一次，保证打开首页看到的就是历史记录。
        ShowPage("history");
        CaptureNow.ToolTip = settings.HotkeyCapture;
        ScrollCaptureNow.ToolTip = settings.HotkeyScrollCapture;

        ApplyInitialWindowBounds();
        SizeChanged += OnHomeWindowSizeChanged;
        Loaded += OnHomeWindowLoaded;

        // 关闭前先问（或在配置为直接退出时直接走）
        Closing += OnClosing;
    }

    private PhysicalWindowPlacement? _initialPlacement;
    private bool _initialPlacementApplied;

    private void ApplyInitialWindowBounds()
    {
        var (workPx, scale) = ScreenWorkArea.GetPhysicalWorkArea(null);
        var dipBounds = WindowSizing.ComputeHomeWindow(
            0, 0, workPx.Width / scale, workPx.Height / scale,
            _settings.HomeWindowWidth, _settings.HomeWindowHeight);
        var placement = WindowSizing.ToPhysicalCentered(workPx, scale, dipBounds);
        _initialPlacement = placement;

        _isApplyingAdaptiveBounds = true;
        try
        {
            MinWidth = placement.MinWidthDip;
            MinHeight = placement.MinHeightDip;
            Width = placement.DipWidth;
            Height = placement.DipHeight;
            Left = placement.X / scale;
            Top = placement.Y / scale;
            _lastNormalWidth = placement.DipWidth;
            _lastNormalHeight = placement.DipHeight;
            UpdateSidebarForWidth(placement.DipWidth);
            _pendingRestoreMaximized = _settings.HomeWindowMaximized;
        }
        finally
        {
            _isApplyingAdaptiveBounds = false;
        }

        SourceInitialized += (_, _) => ApplyPendingPhysicalPlacement();
    }

    private void ApplyPendingPhysicalPlacement()
    {
        if (_initialPlacementApplied || _initialPlacement is not { } p) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _initialPlacementApplied = true;
        _isApplyingAdaptiveBounds = true;
        try
        {
            Interop.NativeMethods.SetWindowPos(
                hwnd, IntPtr.Zero,
                p.X, p.Y, p.WidthPx, p.HeightPx,
                Interop.NativeMethods.SWP_NOZORDER | Interop.NativeMethods.SWP_NOACTIVATE);
            _lastNormalWidth = p.DipWidth;
            _lastNormalHeight = p.DipHeight;
            UpdateSidebarForWidth(p.DipWidth);
        }
        finally
        {
            _isApplyingAdaptiveBounds = false;
        }
    }

    private void OnHomeWindowLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPendingPhysicalPlacement();
        if (!_pendingRestoreMaximized) return;
        _pendingRestoreMaximized = false;

        _isApplyingAdaptiveBounds = true;
        try
        {
            WindowState = WindowState.Maximized;
        }
        finally
        {
            _isApplyingAdaptiveBounds = false;
        }
    }

    private void OnHomeWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSidebarForWidth(ActualWidth > 0 ? ActualWidth : Width);

        if (_isApplyingAdaptiveBounds || !IsLoaded || WindowState != WindowState.Normal) return;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        if (Math.Abs(ActualWidth - _lastNormalWidth) <= 1.5 &&
            Math.Abs(ActualHeight - _lastNormalHeight) <= 1.5)
        {
            return;
        }

        _lastNormalWidth = ActualWidth;
        _lastNormalHeight = ActualHeight;
        _hasUserResized = true;
        ScheduleWindowSizeSave();
    }

    private void UpdateSidebarForWidth(double width)
    {
        if (SidebarColumn is null) return;
        SidebarColumn.Width = new GridLength(width < 900 ? 184 : 216);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(EnsureWithinCurrentWorkArea);
    }

    /// <summary>确保正常态窗口完整位于当前屏幕工作区内（拔掉外接大屏或跨 DPI 切屏时兜底）。</summary>
    public void EnsureWithinCurrentWorkArea()
    {
        if (WindowState != WindowState.Normal) return;

        var work = ScreenWorkArea.GetForWindow(this);
        var currentW = ActualWidth > 0 ? ActualWidth : Width;
        var currentH = ActualHeight > 0 ? ActualHeight : Height;
        var clamped = WindowSizing.ClampToWorkArea(
            Left, Top, currentW, currentH,
            work.Left, work.Top, work.Width, work.Height);

        _isApplyingAdaptiveBounds = true;
        try
        {
            MinWidth = clamped.MinWidth;
            MinHeight = clamped.MinHeight;
            if (Math.Abs(currentW - clamped.Width) > 0.5) Width = clamped.Width;
            if (Math.Abs(currentH - clamped.Height) > 0.5) Height = clamped.Height;
            if (Math.Abs(Left - clamped.Left) > 0.5) Left = clamped.Left;
            if (Math.Abs(Top - clamped.Top) > 0.5) Top = clamped.Top;
            _lastNormalWidth = Width;
            _lastNormalHeight = Height;
            UpdateSidebarForWidth(Width);
        }
        finally
        {
            _isApplyingAdaptiveBounds = false;
        }
    }

    private void ScheduleWindowSizeSave()
    {
        _windowSizeSaveTimer ??= CreateWindowSizeSaveTimer();
        _windowSizeSaveTimer.Stop();
        _windowSizeSaveTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateWindowSizeSaveTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            PersistWindowSize();
        };
        return t;
    }

    private void FlushWindowSizeSave()
    {
        if (_windowSizeSaveTimer is not { IsEnabled: true }) return;
        _windowSizeSaveTimer.Stop();
        PersistWindowSize();
    }

    private void PersistWindowSize()
    {
        try
        {
            var isMaximized = WindowState == WindowState.Maximized;
            var shouldSaveSize = _hasUserResized && _lastNormalWidth > 0 && _lastNormalHeight > 0;
            if (!shouldSaveSize && isMaximized == _settings.HomeWindowMaximized)
                return;

            var targetW = shouldSaveSize ? Math.Round(_lastNormalWidth) : _settings.HomeWindowWidth;
            var targetH = shouldSaveSize ? Math.Round(_lastNormalHeight) : _settings.HomeWindowHeight;
            if (Math.Abs(targetW - _settings.HomeWindowWidth) < 0.5 &&
                Math.Abs(targetH - _settings.HomeWindowHeight) < 0.5 &&
                isMaximized == _settings.HomeWindowMaximized)
            {
                return;
            }

            var next = SettingsStore.CloneWith(_settings, s =>
            {
                s.HomeWindowWidth = targetW;
                s.HomeWindowHeight = targetH;
                s.HomeWindowMaximized = isMaximized;
            });
            _settings = next;
            _onSettingsSaved?.Invoke(next);
        }
        catch (Exception ex)
        {
            Log.Error("保存首页窗口尺寸失败", ex);
        }
    }

    /// <summary>从程序集读版本号。取不到时显示 unknown，而不是假装 0.0.0。</summary>
    private static string BuildVersionText()
    {
        try
        {
            var asm = typeof(HomeWindow).Assembly;
            var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyFileVersionAttribute), false);
            if (info.Length > 0 && info[0] is System.Reflection.AssemblyFileVersionAttribute fv
                && !string.IsNullOrWhiteSpace(fv.Version))
            {
                var version = Version.TryParse(fv.Version, out var parsed) && parsed.Revision == 0
                    ? parsed.ToString(3) : fv.Version;
                return $"窗拍 v{version}";
            }

            var v = asm.GetName().Version;
            return v is null ? "窗拍" : $"窗拍 v{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return "窗拍";
        }
    }

    // ---------------- 顶部一体化顶栏窗口控制 ----------------

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnResizeGripMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (WindowState != WindowState.Normal) return;
        if (sender is not FrameworkElement { Tag: string tagText } || !int.TryParse(tagText, out var htCode))
            return;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        e.Handled = true;
        var lParam = Interop.NativeMethods.GetCursorPos(out var pt)
            ? (IntPtr)(((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF))
            : IntPtr.Zero;

        Interop.NativeMethods.ReleaseCapture();
        Interop.NativeMethods.SendMessage(hwnd, Interop.NativeMethods.WM_NCLBUTTONDOWN, (IntPtr)htCode, lParam);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Maximized)
        {
            OuterFrame.CornerRadius = new CornerRadius(0);
            OuterFrame.Margin = new Thickness(7);
            OuterFrame.BorderThickness = new Thickness(0);
            OuterFrame.Effect = null;
            if (ResizeOverlay is not null) ResizeOverlay.Visibility = Visibility.Collapsed;
        }
        else
        {
            OuterFrame.CornerRadius = new CornerRadius(26);
            OuterFrame.Margin = new Thickness(14);
            OuterFrame.BorderThickness = new Thickness(1);
            OuterFrame.Effect = OuterShadow;
            if (ResizeOverlay is not null) ResizeOverlay.Visibility = Visibility.Visible;
        }

        if (!_isApplyingAdaptiveBounds && IsLoaded && WindowState != WindowState.Minimized)
            ScheduleWindowSizeSave();
    }

    // ---------------- 导航 ----------------

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string page) return;

        // 显式互斥：WPF 的 GroupName 在程序化赋值与容器嵌套下并不总是可靠，
        // 实测出现过两个导航项同时显示为选中态。这里手动保证只有一项被勾中。
        SyncNavSelection(rb);

        ShowPage(page);
    }

    /// <summary>把导航项里除了 <paramref name="active"/> 之外的都取消选中。</summary>
    private void SyncNavSelection(RadioButton active)
    {
        foreach (var nav in new[] { NavHistory, NavGuide, NavSettings })
        {
            if (nav is null || ReferenceEquals(nav, active)) continue;
            if (nav.IsChecked == true) nav.IsChecked = false;
        }
    }

    /// <summary>
    /// 设置页的滚轮只滚页面，不改控件值。
    /// 下拉框默认会被滚轮改选项并立刻落盘（实测把「每次询问」滚成了「最小化到托盘」还要弹提示），
    /// 所以在滚动容器这一层先拦下来：源在未展开的下拉框里就把滚轮换算成滚动距离。
    /// </summary>
    private void OnSettingsPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer) return;
        if (FindAncestor<ComboBox>(e.OriginalSource as DependencyObject) is not { IsDropDownOpen: false }) return;

        e.Handled = true;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta);
    }

    /// <summary>设置页上下边缘滚动渐入渐出遮罩：按距顶/距底距离动态过渡不透明度。</summary>
    private void OnSettingsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer viewer) return;
        const double fadeRange = 28.0;

        var topOpacity = Math.Clamp(viewer.VerticalOffset / fadeRange, 0.0, 1.0);
        var remaining = Math.Max(0.0, viewer.ScrollableHeight - viewer.VerticalOffset);
        var bottomOpacity = Math.Clamp(remaining / fadeRange, 0.0, 1.0);

        if (SettingsTopFade is not null) SettingsTopFade.Opacity = topOpacity;
        if (SettingsBottomFade is not null) SettingsBottomFade.Opacity = bottomOpacity;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T hit) return hit;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>
    /// 切换显示的页（v1.0）。从导航按钮事件和构造末尾各调一次。
    ///
    /// 单独抽出来的理由：构造时控件还没全部就绪，不能靠 RadioButton 的
    /// Checked 事件驱动首次显示——那道时序坑已经踩过一次（NullReferenceException）。
    /// </summary>
    private void ShowPage(string page)
    {
        // 只有真的换页才播淡入：同页刷新（历史/编辑成品）时重播会闪一下。
        var changed = !string.Equals(_currentPage, page, StringComparison.Ordinal);
        if (changed && _currentPage == "history") ReleaseHistoryCards();
        _currentPage = page;

        PageHistory.Visibility = page == "history" ? Visibility.Visible : Visibility.Collapsed;
        PageGuide.Visibility = page == "guide" ? Visibility.Visible : Visibility.Collapsed;

        PageSettings.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        // 切页回到顶部：滚动位置是上一页的浏览状态，留着会让新页一进来就停在中段
        // （设置页尤其明显——进去先看到半截滑块）。
        HistoryScroll?.ScrollToTop();
        PageGuide?.ScrollToTop();

        SettingsScroll?.ScrollToTop();

        // 记住选择：窗口隐藏再显示时（收起到托盘后回来）要回到原来那页
        if (page == "history") HistoryPageSeen = true;

        // 切回列表页时刷新：数据可能在别的页面期间变过（比如刚编辑完一张图）
        if (page == "history")
        {
            if (changed)
            {
                _picked.Clear();
                _anchor = null;
            }
            // 切换筛选会通过 Checked 刷新列表，避免重复生成卡片。
            if (changed && FilterAll.IsChecked != true) FilterAll.IsChecked = true;
            else RefreshHistory();
        }

        if (page == "settings") _settingsPanel.RefreshStorageUsageAsync();
        if (changed) PlayPageFadeIn(PageElement(page));
    }

    /// <summary>页名 → 页面根元素（淡入的目标）。</summary>
    private UIElement? PageElement(string page) => page switch
    {
        "guide" => PageGuide,
        "settings" => PageSettings,
        _ => PageHistory,
    };

    /// <summary>
    /// 切页淡入：只驱动 Opacity，不碰布局与尺寸，所以不会引起抖动或重排。
    /// 180ms + CubicEase(EaseOut) —— 起步快、收尾缓，是 Apple 页面切换的通用节奏；
    /// 比 120ms 更容易被看见，又短到不会让人觉得在等动画。
    ///
    /// 每次先 BeginAnimation(null) 清掉上一轮的 HoldEnd，再从头播：
    /// 否则连续切页时第二次会被上一次的动画钉在 1 上，看不出淡入。
    /// </summary>
    private static void PlayPageFadeIn(UIElement? target)
    {
        if (target is null) return;

        target.BeginAnimation(UIElement.OpacityProperty, null);
        if (!SystemParameters.ClientAreaAnimation) { target.Opacity = 1; return; }
        target.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        target.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>
    /// 自检专用入口：直接对指定页面播一次淡入。
    /// UiDiag 需要在动画未结束时采样，所以必须能单独触发，不依赖切页导航。
    /// </summary>
    public void BeginPageFadeInForDiag(UIElement page) => PlayPageFadeIn(page);

    /// <summary>是否已经打开过历史页（构造期标记，用于判断首次显示）。</summary>
    private bool HistoryPageSeen { get; set; }

    /// <summary>
    /// 从外部打开「设置」页（v1.1）。托盘右键的「设置…」走这条路，
    /// 不再弹独立的设置小窗——设置界面只有首页这一份实现。
    ///
    /// 必须先 ShowPage 再勾 NavSettings：勾选会触发 OnNavChanged，
    /// 而 OnNavChanged 里会再走一遍 ShowPage；直接设 IsChecked 能保证
    /// 左侧导航高亮与实际显示的页一致，不会出现"导航停在历史记录、
    /// 内容却是设置"的错位。
    /// </summary>
    public void ShowSettingsPage()
    {
        ShowPage("settings");
        NavSettings.IsChecked = true;
        SyncNavSelection(NavSettings);
    }

    // ---------------- 历史记录 ----------------

    private void OnTrackVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (FilterTrack.IsVisible) OnFilterLayout(sender, new RoutedEventArgs());
    }

    private void OnFilterLayout(object sender, RoutedEventArgs e)
    {
        foreach (var item in new[] { FilterAll, FilterImages, FilterText, FilterEdited })
            if (item?.IsChecked == true) MoveFilterThumb(item, false);
    }

    private void MoveFilterThumb(RadioButton target, bool animate)
    {
        if (target.ActualWidth <= 0 || !FilterTrack.IsVisible) return;
        double x = target.TranslatePoint(new Point(), FilterTrack).X;
        double width = target.ActualWidth;
        // Sample the displayed values, not the last destination, on rapid reversals.
        double fromX = ThumbOffset.X, fromWidth = FilterThumb.Width;
        ThumbOffset.BeginAnimation(TranslateTransform.XProperty, null);
        FilterThumb.BeginAnimation(WidthProperty, null);
        ThumbOffset.X = x;
        FilterThumb.Width = width;
        if (!animate || !SystemParameters.ClientAreaAnimation || !double.IsFinite(fromWidth)) return;
        DoubleAnimation Slide(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        ThumbOffset.BeginAnimation(TranslateTransform.XProperty, Slide(fromX, x));
        FilterThumb.BeginAnimation(WidthProperty, Slide(fromWidth, width));
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (HistoryScroll == null || sender is not RadioButton rb) return;

        MoveFilterThumb(rb, true);
        // 同导航项：显式互斥，避免两个筛选按钮同时高亮
        foreach (var f in new[] { FilterAll, FilterImages, FilterText, FilterEdited })
        {
            if (f is null || ReferenceEquals(f, rb)) continue;
            if (f.IsChecked == true) f.IsChecked = false;
        }

        _picked.Clear(); _anchor = null;
        HistoryScroll.ScrollToTop();
        RefreshHistory();
    }

    private HistoryFilter CurrentFilter()
    {
        if (FilterImages.IsChecked == true) return HistoryFilter.ImagesOnly;
        if (FilterText.IsChecked == true) return HistoryFilter.TextOnly;
        return HistoryFilter.All;
    }

    // ---------------- 文字编辑 ----------------

    /// <summary>
    /// 双击历史记录里的文字 → 弹输入框改内容（v1.0，用户要求）。
    ///
    /// HistoryEntry 的 Text 是 init-only（不可变），所以这里采取
    /// 「移除旧的 + 追加新的」：新条目会出现在列表最前面，
    /// 这符合「刚改过的东西应该最容易被找到」的直觉。
    /// </summary>
    private bool _editingHistoryText;

    private void EditHistoryText(HistoryEntry entry)
    {
        if (_editingHistoryText || entry.Kind != HistoryKind.Text) return;
        _editingHistoryText = true;
        try
        {
            EditHistoryTextCore(entry);
        }
        finally
        {
            _editingHistoryText = false;
        }
    }

    private void EditHistoryTextCore(HistoryEntry entry)
    {
        var dialog = new Window
        {
            Title = "编辑文字",
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Left,
            Top = Top,
            Width = ActualWidth > 0 ? ActualWidth : Width,
            Height = ActualHeight > 0 ? ActualHeight : Height,
        };

        var cardScale = new ScaleTransform(0.96, 0.96);
        var card = new Border
        {
            Width = 480,
            Height = 340,
            Background = (Brush)Application.Current.FindResource("GlassPopoverSolidBrush"),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(26, 22, 26, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = cardScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("WindowShadow"),
            Opacity = 0,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题
        root.Children.Add(new TextBlock
        {
            Text = "编辑文字",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = Tokens.TextPrimary,
        });

        // 副标题说明
        var hint = new TextBlock
        {
            Text = "修改后保存会同步更新到历史记录顶部（Ctrl+Enter 快速保存）",
            FontSize = 12.5,
            Foreground = Tokens.TextSecondary,
            Margin = new Thickness(0, 6, 0, 14),
        };
        Grid.SetRow(hint, 1);
        root.Children.Add(hint);

        // 圆角浅灰输入容器（取代默认直角蓝框）
        var box = new TextBox
        {
            Text = entry.Text ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 13.5,
            Foreground = Tokens.TextPrimary,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2),
            VerticalContentAlignment = VerticalAlignment.Top,
        };

        var inputShell = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 10, 10),
            Child = box,
        };
        Grid.SetRow(inputShell, 2);
        root.Children.Add(inputShell);

        // 底部：左侧字数统计 + 右侧保存/取消按钮
        var footer = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var countText = new TextBlock
        {
            Text = $"共 {box.Text.Length} 字",
            FontSize = 12,
            Foreground = Tokens.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        box.TextChanged += (_, _) => countText.Text = $"共 {box.Text.Length} 字";
        footer.Children.Add(countText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = new Button
        {
            Content = "保存", Width = 88, Height = 32,
            Style = Tokens.PrimaryButtonStyle,
        };
        var cancel = new Button
        {
            Content = "取消", Width = 88, Height = 32,
            Margin = new Thickness(10, 0, 0, 0), IsCancel = true,
            Style = Tokens.SecondaryButtonStyle,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        card.Child = root;

        // 暗色遮罩严格贴合主窗口圆角外框（不溢出阴影透明边距）
        var scrim = new Border
        {
            Margin = OuterFrame.Margin,
            CornerRadius = OuterFrame.CornerRadius,
            Background = (Brush)Application.Current.FindResource("ScrimBrush"),
            Child = card,
        };
        dialog.Content = scrim;

        // 弹簧入场动效（与关闭窗拍同一套手感）
        Sillshot.UI.Apple.AppleSpring? enterSpring = null;
        dialog.Loaded += (_, _) =>
        {
            var spring = Sillshot.UI.Apple.Springs.Make(0.78, 0.28);
            enterSpring = spring;
            spring.Retarget(1);
            Sillshot.UI.Apple.SpringLoop.Drive(spring, v =>
            {
                var scale = 0.96 + (0.04 * v);
                cardScale.ScaleX = scale;
                cardScale.ScaleY = scale;
                card.Opacity = Math.Clamp(v, 0, 1);
            });
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        dialog.Closed += (_, _) =>
        {
            if (enterSpring is not null)
            {
                Sillshot.UI.Apple.SpringLoop.Stop(enterSpring);
                enterSpring = null;
            }
        };

        void SaveAndClose()
        {
            var text = box.Text.Trim();
            if (text.Length > 0)
            {
                _history.Remove(entry.Id);
                _history.AddText(text);
            }
            dialog.DialogResult = true;
        }

        ok.Click += (_, _) => SaveAndClose();
        cancel.Click += (_, _) => dialog.DialogResult = false;
        dialog.PreviewKeyDown += (_, ev) =>
        {
            if (ev.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                ev.Handled = true;
                SaveAndClose();
            }
            else if (ev.Key == Key.Escape)
            {
                ev.Handled = true;
                dialog.DialogResult = false;
            }
        };

        dialog.ShowDialog();
    }

    // ---------------- 设置保存 ----------------

    private void OnSettingsSaved(AppSettings next)
    {
        // 缩略图与窗口尺寸由首页管理，不要让设置面板重建配置时覆盖它们。
        next.HistoryOldestFirst = _settings.HistoryOldestFirst;
        next.HistoryThumbnailSize = _settings.HistoryThumbnailSize;
        next.HomeWindowWidth = _settings.HomeWindowWidth;
        next.HomeWindowHeight = _settings.HomeWindowHeight;
        next.HomeWindowMaximized = _settings.HomeWindowMaximized;
        _settings = next;
        // 面板只负责校验与外部副作用；落盘与应用交给宿主（App）
        _onSettingsSaved?.Invoke(next);

        CaptureNow.ToolTip = next.HotkeyCapture;
        ScrollCaptureNow.ToolTip = next.HotkeyScrollCapture;
        UpdateSessionHint(next);
        _settingsPanel.RefreshStorageUsageAsync();
        // 同步首页自己的提示文案（热键可能改了）
        GuideHotkeys.Text =
            $"截图：{next.HotkeyCapture}　　显示/隐藏绳子：{next.HotkeyToggleLine}　　" +
            $"长截图：{next.HotkeyScrollCapture}";
    }

    internal void UpdateSessionHint(AppSettings settings)
    {
        SessionHint.Text = settings.ResolveEffectiveStorageMode() == Sillshot.Core.Storage.StorageMode.SmartCache
            ? "本次会话图片临时缓存于本地，退出后自动清理"
            : "本次会话的内容仅保存在内存中，退出后自动清空";
    }

    // ---------------- 设置自动保存（v1.2.3） ----------------

    /// <summary>防抖计时器：控件连续改动（滑块拖动、文本逐键）只在停顿 600ms 后保存一次。</summary>
    private System.Windows.Threading.DispatcherTimer? _autoSaveTimer;

    /// <summary>
    /// 任何设置项改动（开关拨动、下拉选择、滑块停顿、文本框停顿）后触发。
    /// 600ms 防抖：滑块一次拖动会连发几十个 ValueChanged，逐次落盘毫无意义。
    /// 保存失败（热键被占等）时面板自己弹提示并回滚，这里不必处理。
    /// </summary>
    private void OnSettingAutoSave()
    {
        _autoSaveTimer ??= CreateAutoSaveTimer();
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateAutoSaveTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600),
        };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _settingsPanel.TrySave();
        };
        return t;
    }

    /// <summary>把防抖窗口里还没落盘的改动立刻保存（关窗前调用，避免丢最后一下修改）。</summary>
    private void FlushAutoSave()
    {
        if (_autoSaveTimer is not { IsEnabled: true }) return;
        _autoSaveTimer.Stop();
        _settingsPanel.TrySave();
    }

    // ---------------- 关闭行为 ----------------

    /// <summary>程序退出流程触发时调用，跳过「关闭询问」（否则退出会被弹窗再问一次）。</summary>
    public void ForceQuit()
    {
        FlushWindowSizeSave();
        _forceQuit = true;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceQuit) return;

        // v1.2.3：用户改完设置 600ms 内就关窗时，防抖计时器还没到点——
        // 关窗这一下就是最后机会，先把待保存改动落盘再走关闭流程。
        FlushAutoSave();
        FlushWindowSizeSave();

        var action = CloseActionValue.Normalize(_settings.CloseAction);

        // 已经选过「不再提示」：直接按配置执行，不弹窗
        if (action != CloseActionValue.Ask)
        {
            ApplyCloseAction(action, e);
            return;
        }

        // ask：弹窗让用户当场决定
        var choice = CloseConfirmDialog.Ask(this, out var remember, _history.Count, _editedStore.Count);

        switch (choice)
        {
            case CloseChoice.Cancel:
                e.Cancel = true;
                return;

            case CloseChoice.MinimizeToTray:
                if (remember) PersistCloseAction(CloseActionValue.MinimizeToTray);
                e.Cancel = true;          // 不关窗，只是隐藏
                Hide();
                Log.Info("首页关闭：收起到托盘（窗口隐藏，程序继续运行）");
                return;

            case CloseChoice.Exit:
                if (remember) PersistCloseAction(CloseActionValue.Exit);
                Log.Info("首页关闭：退出程序");
                // 让 App 走完整退出流程（释放托盘、热键等）；异步投递避免 OnClosing 内同步 Shutdown 抛异常。
                _forceQuit = true;
                e.Cancel = true;
                Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
                return;
        }
    }

    private void ApplyCloseAction(string action, System.ComponentModel.CancelEventArgs e)
    {
        if (action == CloseActionValue.Exit)
        {
            Log.Info("首页关闭：按设置直接退出程序");
            _forceQuit = true;
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
            return;
        }

        // 收起到托盘
        Log.Info("首页关闭：按设置收起到托盘");
        e.Cancel = true;
        Hide();
    }

    /// <summary>
    /// 把「下次不再提示」写进设置并落盘。
    ///
    /// 只改 CloseAction 一项，其余字段原样保留——
    /// 不能构造 new AppSettings()，那会把用户的其它配置全冲掉。
    /// </summary>
    private void PersistCloseAction(string action)
    {
        var next = SettingsStore.CloneWith(_settings, s => s.CloseAction = action);
        _settings = next;
        _onSettingsSaved?.Invoke(next);
        Log.Info($"关闭行为已记住：{CloseActionValue.Describe(action)}");
    }
}
