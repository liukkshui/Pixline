using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Core.QuickPreview;
using Sillshot.Diagnostics;
using Sillshot.Editor;
using Sillshot.Interop;
using Sillshot.Services;
using Sillshot.UI.Apple;

namespace Sillshot.UI.QuickPreview;

/// <summary>
/// 轻幕 Pixline 统一预览与编辑中心（单窗口承载图片预览、原地图片标注编辑、便笺预览与原地编辑、
/// 多项切换与统一未保存保护机制）。
/// </summary>
public partial class QuickPreviewWindow : Window
{
    private const double OuterShadowMarginDip = 20.0;

    private PreviewNavigationContext _context;
    private PixelRect _monitorWorkAreaPx;
    private double _dpiScale;
    private PreviewInitialMode _pendingInitialMode;

    private readonly UnifiedEditSession _session = new();
    private EditorSurface? _editorSurface;

    private CancellationTokenSource? _loadCts;
    private IDisposable? _activeAssetLease;
    private BitmapSource? _loadedFullImage;
    private long _loadGeneration;

    private double _zoom = 1.0;
    private double _defaultZoom = 1.0;
    private bool _userZoomed;
    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartH;
    private double _panStartV;

    private bool _suppressNoteTextChanged;
    private bool _isImeComposing;
    private bool _isModalFileDialogOpen;
    private bool _closingAnimated;
    private bool _isClosing;
    private bool _allowImmediateClose;
    private TaskCompletionSource<DiscardConfirmChoice>? _pendingConfirmTcs;
    private DispatcherTimer? _toastTimer;

    public event Action? ClosedCleanup;

    public PreviewNavigationContext NavigationContext => _context;
    internal Guid? CurrentItemId => _context?.CurrentItem?.Id;
    public UnifiedEditSession Session => _session;
    public bool HasUnsavedChanges => _session.HasUnsavedChanges || HasPendingAnnotation;
    private bool HasPendingAnnotation => _session.Mode == PreviewSessionMode.ImageEditing &&
        _editorSurface?.HasInlineEditor == true;
    internal bool CanAutoDismiss => !_session.IsInEditOrDirtyState && !HasPendingAnnotation;
    private bool _leavePending;
    public bool IsEditorInitialized => _editorSurface is not null;

    public QuickPreviewWindow(
        PreviewNavigationContext context,
        PixelRect monitorWorkAreaPx,
        double dpiScale,
        PreviewInitialMode initialMode = PreviewInitialMode.Preview)
    {
        InitializeComponent();
        _context = context;
        _monitorWorkAreaPx = monitorWorkAreaPx;
        _dpiScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        _pendingInitialMode = initialMode;

        NoteReaderBox.Language = System.Windows.Markup.XmlLanguage.GetLanguage("zh-CN");
        NoteReaderBox.FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        ApplyWindowPlacement(_context.CurrentItem, isFirstShow: true);

        DpiChanged += (_, _) =>
        {
            if (!IsLoaded) return;
            var (work, scale) = ScreenWorkArea.GetPhysicalWorkArea(this);
            RefreshMonitor(work, scale);
        };
        Loaded += OnLoaded;
        Deactivated += OnDeactivated;
        Closing += OnWindowClosing;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
        ImageScroll.SizeChanged += OnImageViewportSizeChanged;

        // 监听中文输入法（IME）组合态，避免选词期间空格/回车/Esc/方向键被窗口误截获
        TextCompositionManager.AddPreviewTextInputStartHandler(this, OnImeStart);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, OnImeUpdate);
        TextCompositionManager.AddPreviewTextInputHandler(this, OnImeComplete);
    }

    private void OnImeStart(object sender, TextCompositionEventArgs e) => _isImeComposing = true;

    private void OnImeUpdate(object sender, TextCompositionEventArgs e) =>
        _isImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText);

    private void OnImeComplete(object sender, TextCompositionEventArgs e) => _isImeComposing = false;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        FocusHostShell();

        PlayOpenAnimation();
        var mode = _pendingInitialMode;
        _pendingInitialMode = PreviewInitialMode.Preview;
        _ = DisplayCurrentItemAsync(animateSwitch: false, initialMode: mode);
    }

    private void PlayOpenAnimation()
    {
        if (Motion.Reduced || !SystemParameters.ClientAreaAnimation)
        {
            RootHost.Opacity = 1;
            RootScale.ScaleX = 1;
            RootScale.ScaleY = 1;
            return;
        }

        var dur = Motion.Dur(140);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = ease });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = ease });
    }

    private void FocusHostShell()
    {
        try
        {
            Keyboard.Focus(WindowShell);
            WindowShell.Focus();
        }
        catch { }
    }

    /// <summary>
    /// 在当前同一预览窗口中原地切换为新的导航上下文（绝不销毁重开窗口）。
    /// 若当前存在未保存修改，先经由统一离开守卫确认。
    /// </summary>
    public async Task<bool> ReplaceContextAsync(
        PreviewNavigationContext nextContext,
        PixelRect monitorWorkAreaPx,
        double dpiScale,
        PreviewInitialMode initialMode = PreviewInitialMode.Preview)
    {
        if (_isClosing || _leavePending || _session.IsSaving || nextContext.Count == 0 || nextContext.CurrentItem is null)
            return false;

        // 若目标正是当前项且仅请求进入编辑态，直接原地切换模式而不重载项目
        if (_context.CurrentItem?.Id == nextContext.CurrentItem.Id &&
            nextContext.Source == _context.Source &&
            initialMode != PreviewInitialMode.Preview)
        {
            Activate();
            if (initialMode == PreviewInitialMode.ImageEdit && !_session.IsNote)
                EnterImageEditMode();
            else if (initialMode == PreviewInitialMode.NoteEdit && _session.IsNote)
                FocusNoteEditorAtEnd();
            return true;
        }

        if (!await RequestLeaveAsync(LeaveReason.SwitchItem))
            return false;

        ExitImageEditModeVisual(discardChanges: true, animate: false);

        _context = nextContext;
        _monitorWorkAreaPx = monitorWorkAreaPx;
        _dpiScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;

        Activate();
        await DisplayCurrentItemAsync(animateSwitch: true, initialMode: initialMode);
        return true;
    }

    // ==================== 统一未保存保护机制 ====================

    /// <summary>
    /// 所有可能离开当前编辑内容（关闭、切换、取消编辑、外部删除、程序退出）的唯一保护入口。
    /// 返回 true 表示可以继续执行离开/切换动作；返回 false 表示用户取消或保存失败，应留在当前状态。
    /// </summary>
    public async Task<bool> RequestLeaveAsync(LeaveReason reason)
    {
        if (_isClosing || _leavePending || _session.IsSaving) return false;
        _leavePending = true;
        try { return await ResolveLeaveAsync(reason); }
        finally { _leavePending = false; }
    }

    private async Task<bool> ResolveLeaveAsync(LeaveReason reason)
    {

        // 提交图片画布上尚未落定的内联文本框，确保不漏检未保存文字标注
        if (_session.Mode == PreviewSessionMode.ImageEditing && _editorSurface is not null && _editorSurface.IsTextInputActive)
            _editorSurface.CommitActiveInlineTextBoxes();

        if (!_session.HasUnsavedChanges)
            return true;

        bool restoreNote = NoteReaderBox.IsKeyboardFocusWithin;
        var choice = await ShowConfirmDiscardOverlayAsync();
        if (_isClosing) return false;
        if (choice == DiscardConfirmChoice.Cancel && restoreNote)
            NoteReaderBox.Focus();
        switch (choice)
        {
            case DiscardConfirmChoice.Save:
                return await SaveCurrentAsync(returnToPreviewForImage: reason == LeaveReason.CancelEdit);

            case DiscardConfirmChoice.Discard:
                DiscardCurrentUnsavedChanges();
                return true;

            default:
                return false;
        }
    }

    /// <summary>经由统一离开保护执行窗口关闭（供所有外部/内部关闭入口复用）。</summary>
    public async Task<bool> RequestCloseAsync(LeaveReason reason)
    {
        if (_isClosing) return true;
        if (!await RequestLeaveAsync(reason))
            return false;

        CloseWithAnimationImmediate();
        return true;
    }

    private Task<DiscardConfirmChoice> ShowConfirmDiscardOverlayAsync()
    {
        // 防重入：确认弹窗已打开时绝不重复弹出第二个
        if (_pendingConfirmTcs is not null)
            return _pendingConfirmTcs.Task;

        _session.BeginConfirmingDiscard();
        _pendingConfirmTcs = new TaskCompletionSource<DiscardConfirmChoice>(TaskCreationOptions.RunContinuationsAsynchronously);

        ConfirmDiscardOverlay.Visibility = Visibility.Visible;
        if (Motion.Reduced || !SystemParameters.ClientAreaAnimation)
        {
            ConfirmDiscardOverlay.Opacity = 1;
            ConfirmCardScale.ScaleX = 1;
            ConfirmCardScale.ScaleY = 1;
        }
        else
        {
            var dur = Motion.Dur(140);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ConfirmDiscardOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            ConfirmCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = ease });
            ConfirmCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = ease });
        }

        Activate();
        ConfirmSaveBtn.Focus();
        return _pendingConfirmTcs.Task;
    }

    private void ResolveConfirmDialog(DiscardConfirmChoice choice)
    {
        var tcs = _pendingConfirmTcs;
        if (tcs is null) return;
        _pendingConfirmTcs = null;

        ConfirmDiscardOverlay.BeginAnimation(OpacityProperty, null);
        ConfirmDiscardOverlay.Visibility = Visibility.Collapsed;
        ConfirmDiscardOverlay.Opacity = 0;

        if (choice == DiscardConfirmChoice.Cancel)
            _session.CancelConfirmingDiscard();

        tcs.TrySetResult(choice);
    }

    private void OnConfirmSaveClicked(object sender, RoutedEventArgs e) => ResolveConfirmDialog(DiscardConfirmChoice.Save);
    private void OnConfirmDiscardClicked(object sender, RoutedEventArgs e) => ResolveConfirmDialog(DiscardConfirmChoice.Discard);
    private void OnConfirmCancelClicked(object sender, RoutedEventArgs e) => ResolveConfirmDialog(DiscardConfirmChoice.Cancel);

    private void DiscardCurrentUnsavedChanges()
    {
        if (_session.IsNote)
        {
            _session.DiscardUnsavedChanges();
            _suppressNoteTextChanged = true;
            try
            {
                NoteReaderBox.Text = _session.OriginalContent;
            }
            finally
            {
                _suppressNoteTextChanged = false;
            }
            UpdateEditStateIndicators();
            UpdateNoteMetaText();
        }
        else
        {
            _session.DiscardUnsavedChanges();
            _editorSurface?.DisposeSession();
            UpdateEditStateIndicators();
        }
    }

    /// <summary>执行优雅收起动画并关闭窗口（仅在通过未保存检查后或程序强制清理时调用）。</summary>
    public void CloseWithAnimation()
    {
        _ = RequestCloseAsync(LeaveReason.ServiceClose);
    }

    internal void CloseWithAnimationImmediate()
    {
        if (_isClosing) return;
        _isClosing = true;
        _allowImmediateClose = true;
        _session.MarkClosing();

        if (_closingAnimated || Motion.Reduced || !SystemParameters.ClientAreaAnimation || !IsVisible)
        {
            SafeCloseNow();
            return;
        }

        _closingAnimated = true;
        var dur = Motion.Dur(100);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(RootHost.Opacity, 0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) => SafeCloseNow();
        RootHost.BeginAnimation(OpacityProperty, fade);
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(RootScale.ScaleX, 0.98, dur) { EasingFunction = ease });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(RootScale.ScaleY, 0.98, dur) { EasingFunction = ease });
    }

    private void SafeCloseNow()
    {
        try { Close(); }
        catch { /* 忽略窗口已关闭 */ }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowImmediateClose) return;

        // WPF Closing 不能直接 async void 等待确认：先取消关闭，走统一异步离开保护通过后再重新发起关闭。
        if (HasUnsavedChanges || _session.IsSaving || _leavePending || _pendingConfirmTcs is not null)
        {
            e.Cancel = true;
            if (!_leavePending && !_session.IsSaving)
                Dispatcher.InvokeAsync(() => { _ = RequestCloseAsync(LeaveReason.AltF4); });
            return;
        }

        _allowImmediateClose = true;
        _isClosing = true;
        _session.MarkClosing();
    }

    // ==================== 外部数据变动通知 ====================

    /// <summary>外部通知当前导航列表某条目被移除，自动切到相邻项或安全关闭。</summary>
    public void NotifyItemRemoved(Guid id)
    {
        if (_isClosing) return;

        if (_context.CurrentItem?.Id == id && (HasUnsavedChanges || _session.IsSaving || _leavePending))
        {
            _ = HandleCurrentItemRemovedWhileDirtyAsync(id);
            return;
        }

        ApplyItemRemoved(id);
    }

    private async Task HandleCurrentItemRemovedWhileDirtyAsync(Guid id)
    {
        // 当前条目在编辑期间被外部移除：先保护用户修改，允许取消保留窗口（可另存为/复制）
        if (!await RequestLeaveAsync(LeaveReason.ItemRemoved))
            return;
        ApplyItemRemoved(id);
    }

    private void ApplyItemRemoved(Guid id)
    {
        if (_isClosing) return;
        bool hasRemaining = _context.RemoveItem(id, out bool currentChanged);
        if (!hasRemaining)
        {
            CloseWithAnimationImmediate();
            return;
        }

        UpdateHeaderAndNav();
        if (currentChanged)
        {
            ExitImageEditModeVisual(discardChanges: true, animate: false);
            _ = DisplayCurrentItemAsync(animateSwitch: true);
        }
    }

    /// <summary>外部通知某条目内容更新（若用户正在编辑该项且已有未保存修改，则不强行冲掉用户输入）。</summary>
    public void NotifyItemUpdated(PreviewItem updated)
    {
        if (_isClosing) return;
        if (!_context.UpdateItem(updated)) return;

        if (_context.CurrentItem?.Id != updated.Id) return;
        if (!CanAutoDismiss || _leavePending) return;

        _ = DisplayCurrentItemAsync(animateSwitch: false);
    }

    // ==================== 窗口定位与条目加载 ====================

    internal void RefreshMonitor(PixelRect work, double scale)
    {
        _monitorWorkAreaPx = work;
        if (double.IsFinite(scale) && scale > 0) _dpiScale = scale;
    }

    private void ApplyWindowPlacement(PreviewItem? item, bool isFirstShow)
    {
        var kind = item?.Kind ?? PreviewContentKind.Image;
        int pw = item?.PixelWidth ?? 0;
        int ph = item?.PixelHeight ?? 0;

        double? prevW = isFirstShow ? null : Math.Max(0, ActualWidth - OuterShadowMarginDip * 2);
        double? prevH = isFirstShow ? null : Math.Max(0, ActualHeight - OuterShadowMarginDip * 2);

        var inner = QuickPreviewLayout.ComputeWindowPlacement(
            _monitorWorkAreaPx, _dpiScale, kind, pw, ph, prevW, prevH);

        int marginPx = (int)Math.Round(OuterShadowMarginDip * _dpiScale);
        var fullPlacement = new PhysicalWindowPlacement(
            inner.X - marginPx,
            inner.Y - marginPx,
            inner.WidthPx + marginPx * 2,
            inner.HeightPx + marginPx * 2,
            inner.DipWidth + OuterShadowMarginDip * 2,
            inner.DipHeight + OuterShadowMarginDip * 2,
            inner.MinWidthDip + OuterShadowMarginDip * 2,
            inner.MinHeightDip + OuterShadowMarginDip * 2);

        if (isFirstShow)
        {
            ScreenWorkArea.AttachPhysicalPlacement(this, fullPlacement, topmost: true, noActivate: false);
        }
        else
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOPMOST,
                    fullPlacement.X, fullPlacement.Y,
                    fullPlacement.WidthPx, fullPlacement.HeightPx,
                    NativeMethods.SWP_NOACTIVATE);
            }
            else
            {
                Width = fullPlacement.DipWidth;
                Height = fullPlacement.DipHeight;
            }
        }
    }

    private void UpdateHeaderAndNav()
    {
        var item = _context.CurrentItem;
        bool inImageEdit = _session.Mode == PreviewSessionMode.ImageEditing;
        TypeLabelText.Text = inImageEdit
            ? $"{item?.TypeLabel ?? "图片"} · 标注编辑"
            : item?.TypeLabel ?? "预览";

        if (item?.IsNote == true)
            UpdateNoteMetaText();
        else
            MetaText.Text = item?.FooterMetaText ?? string.Empty;

        // 仅在图集预览或多选范围预览时显示轻量级序号（例如 3 / 12），不影响普通单张预览。
        var showCounter = _context.Count > 1 &&
                          (_context.Source == PreviewSourceKind.LineStack || _context.IsMultiSelectionScope);
        PositionText.Text = showCounter ? _context.PositionText : string.Empty;

        var showCopyStack = _context.Source == PreviewSourceKind.LineStack &&
                            _context.CopyStackAsync is not null &&
                            _context.Count >= 2;
        CopyStackButton.Visibility = showCopyStack ? Visibility.Visible : Visibility.Collapsed;
        if (showCopyStack)
            CopyStackButton.ToolTip = $"复制此图集（{_context.Count} 张）";
        PrevButton.Visibility = !inImageEdit && _context.CanMovePrevious ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = !inImageEdit && _context.CanMoveNext ? Visibility.Visible : Visibility.Collapsed;
        NoteContainer.Margin = _context.Count > 1 ? new Thickness(48, 0, 48, 0) : new Thickness(0);

        UpdateEditStateIndicators();
    }

    private void UpdateNoteMetaText()
    {
        var item = _context.CurrentItem;
        if (item is null || !item.IsNote) return;
        int count = NoteTextPolicy.CountCharacters(_session.CurrentContent);
        MetaText.Text = $"{count:N0} 字  ·  {item.CreatedAt:HH:mm:ss}";
    }

    private void UpdateEditStateIndicators()
    {
        DirtyBadge.Visibility = _session.HasUnsavedChanges ? Visibility.Visible : Visibility.Collapsed;

        if (_session.IsNote)
        {
            SaveNoteButton.IsEnabled = _session.CanSave && _context.CurrentItem?.CanEditNote == true;
            SaveNoteButton.Content = _session.IsSaving ? "保存中…" : "保存";
        }
        else if (_editorSurface is not null && _session.Mode is PreviewSessionMode.ImageEditing or PreviewSessionMode.Saving)
        {
            _editorSurface.SetSaveButtonState(_session.CanSave, _session.IsSaving);
        }
    }

    private async Task DisplayCurrentItemAsync(bool animateSwitch, PreviewInitialMode initialMode = PreviewInitialMode.Preview)
    {
        var item = _context.CurrentItem;
        if (item is null)
        {
            CloseWithAnimationImmediate();
            return;
        }

        CancelPendingLoad();
        ReleaseActiveImage();
        ExitImageEditModeVisual(discardChanges: true, animate: false);

        _session.ResetForItem(item.Id, item.IsNote, item.Text);

        long gen = ++_loadGeneration;
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        if (animateSwitch)
            ApplyWindowPlacement(item, isFirstShow: false);

        UpdateHeaderAndNav();
        HideToast();

        if (animateSwitch && !Motion.Reduced && SystemParameters.ClientAreaAnimation)
        {
            ContentStage.BeginAnimation(OpacityProperty, null);
            ContentStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, Motion.Dur(100))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            ContentStage.BeginAnimation(OpacityProperty, null);
            ContentStage.Opacity = 1.0;
        }

        if (item.IsNote)
        {
            ShowNoteItem(item, focusEditor: initialMode == PreviewInitialMode.NoteEdit);
            return;
        }

        // 图片预览 UI
        NoteContainer.Visibility = Visibility.Collapsed;
        _suppressNoteTextChanged = true;
        try { NoteReaderBox.Text = string.Empty; }
        finally { _suppressNoteTextChanged = false; }

        ImageContainer.Visibility = Visibility.Visible;
        ImageZoomTools.Visibility = Visibility.Visible;
        EditImageButton.Visibility = item.CanEditImage ? Visibility.Visible : Visibility.Collapsed;
        SaveAsImageButton.Visibility = Visibility.Visible;
        SaveNoteButton.Visibility = Visibility.Collapsed;
        PreviewFooter.Visibility = Visibility.Visible;
        FooterRow.Height = new GridLength(52);
        Grid.SetRowSpan(ContentStage, 1);

        _userZoomed = false;
        _zoom = 1.0;
        _defaultZoom = 1.0;
        ImageScroll.ScrollToHorizontalOffset(0);
        ImageScroll.ScrollToVerticalOffset(0);

        ImageStatusText.Text = "正在加载原图…";
        ImageStatusOverlay.Visibility = Visibility.Visible;

        IDisposable? lease = null;
        try
        {
            lease = item.ImageAsset?.AcquireUsageLock();
            var bmp = await item.LoadFullImageAsync(cts.Token);

            if (cts.IsCancellationRequested || gen != _loadGeneration || _isClosing)
            {
                lease?.Dispose();
                return;
            }

            if (bmp is null)
            {
                lease?.Dispose();
                ImageStatusText.Text = "图片缓存已失效或原图不可用";
                ImageStatusOverlay.Visibility = Visibility.Visible;
                UpdateZoomDisplay();
                return;
            }

            _activeAssetLease = lease;
            _loadedFullImage = bmp;
            PreviewImage.Source = bmp;
            ImageStatusOverlay.Visibility = Visibility.Collapsed;

            ApplyInitialImageZoom(item, bmp);

            if (initialMode == PreviewInitialMode.ImageEdit && item.CanEditImage)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (!_isClosing && gen == _loadGeneration)
                        EnterImageEditMode();
                });
            }
        }
        catch (OperationCanceledException)
        {
            lease?.Dispose();
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            if (gen == _loadGeneration && !_isClosing)
            {
                Log.Error($"快速预览加载图片失败 id={item.Id}", ex);
                ImageStatusText.Text = "图片解码失败，原文件可能已损坏或被清理";
                ImageStatusOverlay.Visibility = Visibility.Visible;
            }
        }
    }

    // ==================== 便笺原地预览与编辑 ====================

    private void ShowNoteItem(PreviewItem item, bool focusEditor)
    {
        ImageContainer.Visibility = Visibility.Collapsed;
        ImageEditorHost.Visibility = Visibility.Collapsed;
        ImageZoomTools.Visibility = Visibility.Collapsed;
        EditImageButton.Visibility = Visibility.Collapsed;
        SaveAsImageButton.Visibility = Visibility.Collapsed;
        SaveNoteButton.Visibility = item.CanEditNote ? Visibility.Visible : Visibility.Collapsed;
        PreviewFooter.Visibility = Visibility.Visible;
        FooterRow.Height = new GridLength(52);
        Grid.SetRowSpan(ContentStage, 1);
        NoteContainer.Visibility = Visibility.Visible;

        var scheme = NotePalette.Get(item.NoteColorKey);
        var topColor = (Color)ColorConverter.ConvertFromString(scheme.TopHex);
        var botColor = (Color)ColorConverter.ConvertFromString(scheme.BottomHex);
        var crease = (Color)ColorConverter.ConvertFromString(scheme.CreaseHex);
        var ink = (Color)ColorConverter.ConvertFromString(scheme.InkHex);

        var bg = new LinearGradientBrush(topColor, botColor, 75);
        bg.Freeze();
        NoteContainer.Background = bg;
        var border = new SolidColorBrush(Color.FromArgb(0x45, crease.R, crease.G, crease.B));
        border.Freeze();
        NoteContainer.BorderBrush = border;
        var inkBrush = new SolidColorBrush(ink);
        inkBrush.Freeze();
        NoteReaderBox.Foreground = inkBrush;
        NoteReaderBox.CaretBrush = inkBrush;
        NoteReaderBox.IsReadOnly = !item.CanEditNote;

        _suppressNoteTextChanged = true;
        try
        {
            NoteReaderBox.Text = item.Text ?? string.Empty;
            NoteReaderBox.SelectionLength = 0;
            NoteReaderBox.ScrollToHome();
        }
        finally
        {
            _suppressNoteTextChanged = false;
        }

        UpdateHeaderAndNav();

        if (focusEditor && item.CanEditNote)
            FocusNoteEditorAtEnd();
        else
            FocusHostShell(); // 空格打开时绝不自动聚焦正文、不自动全选、不自动弹输入法
    }

    private void FocusNoteEditorAtEnd()
    {
        if (!_session.IsNote || NoteReaderBox.IsReadOnly) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isClosing || !_session.IsNote) return;
            NoteReaderBox.Focus();
            NoteReaderBox.CaretIndex = NoteReaderBox.Text.Length;
            _session.EnterNoteEditing();
        });
    }

    private void OnNoteBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_session.IsNote && !NoteReaderBox.IsReadOnly)
            _session.EnterNoteEditing();
    }

    private void OnNoteBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_session.IsNote && _session.Mode == PreviewSessionMode.NoteEditing)
            _session.ExitNoteEditingFocus();
    }

    private void OnNoteBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNoteTextChanged || !_session.IsNote) return;
        _session.UpdateNoteContent(NoteReaderBox.Text);
        UpdateNoteMetaText();
        UpdateEditStateIndicators();
    }

    private void OnShellPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 点击便笺正文之外的空白区域：温和退出正文输入焦点，恢复窗口级快捷键，保留输入内容与脏状态
        if (!_session.IsNote || !NoteReaderBox.IsKeyboardFocusWithin) return;
        if (e.OriginalSource is DependencyObject src && IsDescendantOf(src, NoteReaderBox)) return;
        if (e.OriginalSource is DependencyObject btnSrc && FindAncestor<Button>(btnSrc) is not null) return;

        FocusHostShell();
        _session.ExitNoteEditingFocus();
    }

    // ==================== 图片原地标注编辑 ====================

    private void OnEditImageClicked(object sender, RoutedEventArgs e) => EnterImageEditMode();

    /// <summary>在当前窗口内部延迟初始化并平滑切入图片标注编辑模式（不建新窗、保持位置与缩放）。</summary>
    public void EnterImageEditMode()
    {
        var item = _context.CurrentItem;
        if (_leavePending || _session.IsSaving || item is null || item.IsNote || !item.CanEditImage || _loadedFullImage is null) return;
        if (_session.Mode == PreviewSessionMode.ImageEditing) return;

        // 延迟初始化：只有真正点击「编辑」时才创建 EditorSurface，普通预览零开销
        if (_editorSurface is null)
        {
            _editorSurface = new EditorSurface();
            _editorSurface.AnnotationsChanged += OnEditorAnnotationsChanged;
            _editorSurface.SaveRequested += () => _ = SaveCurrentAsync(returnToPreviewForImage: true);
            _editorSurface.CancelRequested += () => _ = CancelImageEditAsync();
            _editorSurface.FeedbackToast += ShowToast;
            ImageEditorHost.Children.Add(_editorSurface);
        }

        // 计算预览态视角并无缝传给编辑画布，避免突然放大/缩小或偏移跳动
        double zoomPx = _zoom / _dpiScale;
        double imgDipW = _loadedFullImage.PixelWidth * zoomPx;
        double imgDipH = _loadedFullImage.PixelHeight * zoomPx;
        double vpW = ImageScroll.ViewportWidth > 0 ? ImageScroll.ViewportWidth : ImageContainer.ActualWidth;
        double vpH = ImageScroll.ViewportHeight > 0 ? ImageScroll.ViewportHeight : ImageContainer.ActualHeight;
        double offsetX = imgDipW > vpW ? -ImageScroll.HorizontalOffset : (vpW - imgDipW) / 2.0;
        double offsetY = imgDipH > vpH ? -ImageScroll.VerticalOffset : (vpH - imgDipH) / 2.0;

        _editorSurface.LoadSession(_loadedFullImage, zoomPx, new Point(offsetX, offsetY), item.SuggestedFileName);
        _session.EnterImageEdit(_editorSurface.GetAnnotationsSnapshotObjects());

        // 原地切换容器：编辑画布占满中间+底部行，避免编辑工具栏遮挡图片边缘
        ImageContainer.Visibility = Visibility.Collapsed;
        PreviewFooter.Visibility = Visibility.Collapsed;
        FooterRow.Height = new GridLength(0);
        Grid.SetRowSpan(ContentStage, 2);
        ImageEditorHost.Visibility = Visibility.Visible;

        if (Motion.Reduced || !SystemParameters.ClientAreaAnimation)
        {
            ImageEditorHost.Opacity = 1;
            ImageEditorTranslate.Y = 0;
        }
        else
        {
            var dur = Motion.Dur(180);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ImageEditorHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            ImageEditorTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, dur) { EasingFunction = ease });
        }

        UpdateHeaderAndNav();
        _editorSurface.Focus();
    }

    private void OnEditorAnnotationsChanged(IReadOnlyList<object> snapshot)
    {
        if (_session.IsNote) return;
        _session.UpdateImageAnnotations(snapshot);
        UpdateEditStateIndicators();
    }

    private async Task CancelImageEditAsync()
    {
        if (_session.Mode != PreviewSessionMode.ImageEditing) return;
        if (!await RequestLeaveAsync(LeaveReason.CancelEdit)) return;
        ExitImageEditModeVisual(discardChanges: true, animate: true);
    }

    private void ExitImageEditModeVisual(bool discardChanges, bool animate)
    {
        if (ImageEditorHost.Visibility != Visibility.Visible && _session.Mode != PreviewSessionMode.ImageEditing)
            return;

        if (!_session.IsNote)
            _session.ExitImageEditToPreview(discardChanges);

        _editorSurface?.DisposeSession();
        ImageEditorHost.BeginAnimation(OpacityProperty, null);
        ImageEditorTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ImageEditorHost.Visibility = Visibility.Collapsed;
        ImageEditorHost.Opacity = 0;
        ImageEditorTranslate.Y = 8;

        Grid.SetRowSpan(ContentStage, 1);
        FooterRow.Height = new GridLength(52);
        PreviewFooter.Visibility = Visibility.Visible;

        if (!_session.IsNote)
        {
            ImageContainer.Visibility = Visibility.Visible;
            if (animate && !Motion.Reduced && SystemParameters.ClientAreaAnimation)
            {
                var dur = Motion.Dur(160);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                ImageContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.7, 1, dur) { EasingFunction = ease });
            }
            else
            {
                ImageContainer.BeginAnimation(OpacityProperty, null);
                ImageContainer.Opacity = 1;
            }
        }

        UpdateHeaderAndNav();
        FocusHostShell();
    }

    // ==================== 统一保存执行（图片 + 便笺） ====================

    private void OnSaveNoteClicked(object sender, RoutedEventArgs e) =>
        _ = SaveCurrentAsync(returnToPreviewForImage: false);

    public async Task<bool> SaveCurrentAsync(bool returnToPreviewForImage = true)
    {
        var item = _context.CurrentItem;
        if (item is null || _isClosing || _session.IsSaving || _pendingConfirmTcs is not null) return false;
        // Ctrl+S may be the first operation while an inline text box still owns focus.
        if (HasPendingAnnotation) _editorSurface!.CommitActiveInlineTextBoxes();
        if (!_session.HasUnsavedChanges)
        {
            if (!item.IsNote && returnToPreviewForImage && _session.Mode == PreviewSessionMode.ImageEditing)
                ExitImageEditModeVisual(discardChanges: true, animate: true);
            return true;
        }

        if (!_session.BeginSaving()) return false;
        bool restoreNoteFocus = NoteReaderBox.IsKeyboardFocusWithin;
        ContentStage.IsEnabled = false;
        PreviewFooter.IsEnabled = false;
        UpdateEditStateIndicators();

        try
        {
            if (item.IsNote)
                return await SaveNoteCoreAsync(item);
            return await SaveImageCoreAsync(item, returnToPreviewForImage);
        }
        finally
        {
            ContentStage.IsEnabled = true;
            PreviewFooter.IsEnabled = true;
            if (restoreNoteFocus && IsActive && !_isClosing) NoteReaderBox.Focus();
            UpdateEditStateIndicators();
        }
    }

    private async Task<bool> SaveNoteCoreAsync(PreviewItem item)
    {
        if (item.SaveNoteAsync is null)
        {
            _session.CompleteSavingFailure();
            ShowToast("当前便笺不支持原地保存");
            return false;
        }

        // 严格禁止 Trim()：完整保留首尾空格、缩进、空白行、换行与 Emoji
        var content = NoteReaderBox.Text ?? string.Empty;
        if (content.Length > NoteTextPolicy.SafetyMaxTextLength)
        {
            _session.CompleteSavingFailure();
            ShowToast($"超出最大保护上限（{NoteTextPolicy.SafetyMaxTextLength:N0} 字），请精简后重试");
            return false;
        }

        try
        {
            var result = await item.SaveNoteAsync(content);
            if (!result.Success)
            {
                _session.CompleteSavingFailure();
                ShowToast(string.IsNullOrWhiteSpace(result.ErrorMessage) ? "保存失败，请重试" : result.ErrorMessage);
                return false;
            }

            var updated = result.UpdatedItem ?? item.WithUpdatedText(content);
            _context.UpdateItem(updated);
            _session.CompleteSavingSuccess(savedNoteContent: content);
            UpdateHeaderAndNav();
            ShowToast("已保存");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"原地保存便笺失败 id={item.Id}", ex);
            _session.CompleteSavingFailure();
            ShowToast("保存失败：" + ex.Message);
            return false;
        }
    }

    private async Task<bool> SaveImageCoreAsync(PreviewItem item, bool returnToPreview)
    {
        if (item.SaveImageAsync is null || _editorSurface is null)
        {
            _session.CompleteSavingFailure();
            ShowToast("当前图片不支持原地保存");
            return false;
        }

        try
        {
            var baked = _editorSurface.RenderOriginalResolution();
            var result = await item.SaveImageAsync(baked);
            if (!result.Success)
            {
                _session.CompleteSavingFailure();
                ShowToast(string.IsNullOrWhiteSpace(result.ErrorMessage) ? "保存失败，请重试" : result.ErrorMessage);
                return false;
            }

            var updated = result.UpdatedItem ?? item.WithUpdatedImage(null, baked, baked.PixelWidth, baked.PixelHeight, isEdited: true);
            _context.UpdateItem(updated);

            // 刷新预览缓存与强引用（保留在当前预览窗，绝不关闭窗口）
            _activeAssetLease?.Dispose();
            _activeAssetLease = updated.ImageAsset?.AcquireUsageLock();
            _loadedFullImage = baked;
            PreviewImage.Source = baked;

            _session.CompleteSavingSuccess(returnToPreviewForImage: returnToPreview);
            if (returnToPreview)
            {
                ExitImageEditModeVisual(discardChanges: false, animate: true);
                // A baked annotation does not change the canvas dimensions.
                if (item.PixelWidth != baked.PixelWidth || item.PixelHeight != baked.PixelHeight)
                    ApplyInitialImageZoom(updated, baked);
            }
            UpdateHeaderAndNav();
            ShowToast("已保存修改");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"原地保存标注图片失败 id={item.Id}", ex);
            _session.CompleteSavingFailure();
            ShowToast("保存失败：" + ex.Message);
            return false;
        }
    }

    // ==================== 图片缩放、平移与视口 ====================

    private void ApplyInitialImageZoom(PreviewItem item, BitmapSource bmp)
    {
        double vw = ImageScroll.ViewportWidth > 20 ? ImageScroll.ViewportWidth : Math.Max(300, ActualWidth - OuterShadowMarginDip * 2 - QuickPreviewLayout.ChromeWidthDip);
        double vh = ImageScroll.ViewportHeight > 20 ? ImageScroll.ViewportHeight : Math.Max(200, ActualHeight - OuterShadowMarginDip * 2 - QuickPreviewLayout.ChromeHeightDip);

        _defaultZoom = QuickPreviewLayout.ComputeInitialZoom(item.Kind, bmp.PixelWidth, bmp.PixelHeight, vw, vh, _dpiScale);
        _zoom = _defaultZoom;
        _userZoomed = false;
        ApplyImageSizeForZoom();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_isClosing) return;
            ImageScroll.ScrollToHorizontalOffset(0);
            ImageScroll.ScrollToVerticalOffset(0);
            UpdatePanCursor();
        });
    }

    private void ApplyImageSizeForZoom()
    {
        if (_loadedFullImage is null)
        {
            PreviewImage.Width = 0;
            PreviewImage.Height = 0;
            UpdateZoomDisplay();
            return;
        }

        double naturalW = _loadedFullImage.PixelWidth / _dpiScale;
        double naturalH = _loadedFullImage.PixelHeight / _dpiScale;
        PreviewImage.Width = Math.Max(1.0, Math.Round(naturalW * _zoom));
        PreviewImage.Height = Math.Max(1.0, Math.Round(naturalH * _zoom));
        UpdateZoomDisplay();
        UpdatePanCursor();
    }

    private void UpdateZoomDisplay() => ZoomPercentText.Text = $"{Math.Round(_zoom * 100):0}%";

    private void UpdatePanCursor()
    {
        if (_loadedFullImage is null)
        {
            ImageScroll.Cursor = Cursors.Arrow;
            return;
        }
        bool canScroll = PreviewImage.Width > ImageScroll.ViewportWidth + 1 ||
                         PreviewImage.Height > ImageScroll.ViewportHeight + 1;
        ImageScroll.Cursor = _isPanning ? Cursors.SizeAll : (canScroll ? Cursors.Hand : Cursors.Arrow);
    }

    private void OnImageViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loadedFullImage is null || _userZoomed || _session.Mode == PreviewSessionMode.ImageEditing || _context.CurrentItem is not { IsNote: false } item)
            return;
        ApplyInitialImageZoom(item, _loadedFullImage);
    }

    private void ZoomTo(double targetZoom, Point? anchorInViewport = null)
    {
        if (_loadedFullImage is null) return;
        double clamped = Math.Clamp(targetZoom, QuickPreviewLayout.MinZoom, QuickPreviewLayout.MaxZoom);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        double oldZoom = _zoom;
        double oldH = ImageScroll.HorizontalOffset;
        double oldV = ImageScroll.VerticalOffset;
        double vw = Math.Max(1, ImageScroll.ViewportWidth);
        double vh = Math.Max(1, ImageScroll.ViewportHeight);
        var anchor = anchorInViewport ?? new Point(vw / 2.0, vh / 2.0);

        _zoom = clamped;
        _userZoomed = Math.Abs(_zoom - _defaultZoom) > 0.005;
        ApplyImageSizeForZoom();
        ImageScroll.UpdateLayout();

        double newH = QuickPreviewLayout.ComputeAnchoredScrollOffset(oldH, anchor.X, oldZoom, _zoom, PreviewImage.Width, vw);
        double newV = QuickPreviewLayout.ComputeAnchoredScrollOffset(oldV, anchor.Y, oldZoom, _zoom, PreviewImage.Height, vh);
        ImageScroll.ScrollToHorizontalOffset(newH);
        ImageScroll.ScrollToVerticalOffset(newV);
    }

    private void OnImagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_loadedFullImage is null) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ZoomTo(QuickPreviewLayout.ComputeNextZoom(_zoom, e.Delta), e.GetPosition(ImageScroll));
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            ImageScroll.ScrollToHorizontalOffset(ImageScroll.HorizontalOffset - e.Delta * 0.75);
            e.Handled = true;
            return;
        }

        bool hasVerticalOverflow = ImageScroll.ScrollableHeight > 1.0;
        bool hasHorizontalOverflow = ImageScroll.ScrollableWidth > 1.0;
        if (!hasVerticalOverflow && hasHorizontalOverflow)
        {
            ImageScroll.ScrollToHorizontalOffset(ImageScroll.HorizontalOffset - e.Delta * 0.75);
            e.Handled = true;
        }
    }

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_loadedFullImage is null) return;
        bool canPan = ImageScroll.ScrollableWidth > 1 || ImageScroll.ScrollableHeight > 1;
        if (!canPan) return;

        _isPanning = true;
        _panStartScreen = e.GetPosition(ImageScroll);
        _panStartH = ImageScroll.HorizontalOffset;
        _panStartV = ImageScroll.VerticalOffset;
        ImageScroll.CaptureMouse();
        UpdatePanCursor();
        e.Handled = true;
    }

    private void OnImageMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPan(); return; }
        var now = e.GetPosition(ImageScroll);
        ImageScroll.ScrollToHorizontalOffset(_panStartH - (now.X - _panStartScreen.X));
        ImageScroll.ScrollToVerticalOffset(_panStartV - (now.Y - _panStartScreen.Y));
    }

    private void OnImageMouseUp(object sender, MouseButtonEventArgs e) => EndPan();
    private void OnImageLostCapture(object sender, MouseEventArgs e) => EndPan();

    private void EndPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        if (ImageScroll.IsMouseCaptured) ImageScroll.ReleaseMouseCapture();
        UpdatePanCursor();
    }

    // ==================== 统一键盘与输入法冲突仲裁 ====================

    private PreviewKeyContext BuildKeyContext(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        bool ime = _isImeComposing || e.Key == Key.ImeProcessed;
        return new PreviewKeyContext(
            Mode: _session.Mode,
            IsNote: _session.IsNote,
            IsNoteTextFocused: _session.IsNote && NoteReaderBox.IsKeyboardFocusWithin,
            IsImageTextBoxFocused: _session.Mode == PreviewSessionMode.ImageEditing && (_editorSurface?.IsTextInputActive ?? false),
            IsImeComposing: ime,
            IsConfirmDialogOpen: _pendingConfirmTcs is not null,
            IsRepeat: e.IsRepeat,
            HasCtrl: (mods & ModifierKeys.Control) != 0,
            HasAlt: (mods & ModifierKeys.Alt) != 0,
            HasShift: (mods & ModifierKeys.Shift) != 0);
    }

    private void OnNoteBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isImeComposing || e.Key == Key.ImeProcessed) return;

        // 便笺正文输入中：Ctrl+C 若无选区则复制全文，有选区走原生复制
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && NoteReaderBox.SelectionLength == 0)
        {
            CopyCurrentItem();
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_session.IsSaving) { e.Handled = true; return; }
        var ctx = BuildKeyContext(e);

        // 1. 中文输入法正在组合/选词时，所有按键优先交给输入法
        if (ctx.IsImeComposing) return;

        // 2. 确认弹窗显示期间：仅响应 Esc 取消与 Enter 保存，禁止透传底层任何快捷键
        if (ctx.IsConfirmDialogOpen)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ResolveConfirmDialog(DiscardConfirmChoice.Cancel);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ResolveConfirmDialog(ConfirmCancelBtn.IsKeyboardFocused ? DiscardConfirmChoice.Cancel :
                    ConfirmDiscardBtn.IsKeyboardFocused ? DiscardConfirmChoice.Discard : DiscardConfirmChoice.Save);
            }
            else if (e.Key is Key.Space or Key.Left or Key.Right)
            {
                e.Handled = true;
            }
            return;
        }

        // 3. Space：依据焦点与编辑态仲裁
        if (e.Key == Key.Space)
        {
            var cmd = PreviewShortcutPolicy.EvaluateSpace(ctx);
            if (cmd == PreviewKeyCommand.ConsumeNoOp)
            {
                e.Handled = true;
            }
            else if (cmd == PreviewKeyCommand.RequestClose)
            {
                e.Handled = true;
                _ = RequestCloseAsync(LeaveReason.SpaceKey);
            }
            return;
        }

        // 4. Ctrl+S：图片及便笺编辑状态保存当前修改
        if (e.Key == Key.S && ctx.HasCtrl && !ctx.HasAlt && !ctx.HasShift)
        {
            if (PreviewShortcutPolicy.EvaluateCtrlS(ctx) == PreviewKeyCommand.Save)
            {
                e.Handled = true;
                _ = SaveCurrentAsync(returnToPreviewForImage: true);
                return;
            }
        }

        // 5. Escape：先交图片编辑清除选区，否则图片编辑态请求退出编辑，其余态请求关闭预览
        if (e.Key == Key.Escape)
        {
            var cmd = PreviewShortcutPolicy.EvaluateEscape(ctx);
            if (cmd != PreviewKeyCommand.RequestEscape) return;

            if (_session.Mode == PreviewSessionMode.ImageEditing && _editorSurface is not null)
            {
                if (_editorSurface.HandleHostPreviewKeyDown(e)) return;
                e.Handled = true;
                _ = CancelImageEditAsync();
                return;
            }

            e.Handled = true;
            _ = RequestCloseAsync(LeaveReason.EscapeKey);
            return;
        }

        // 6. 图片编辑模式：其余编辑快捷键（工具单键、撤销/重做、Del、方向键微调、Ctrl+C）统一交由 EditorSurface
        if (_session.Mode == PreviewSessionMode.ImageEditing && _editorSurface is not null)
        {
            if (_editorSurface.HandleHostPreviewKeyDown(e))
                return;
        }

        // 7. 左右方向键导航（文本输入中与图片编辑态不抢占）
        if (e.Key is Key.Left or Key.Right)
        {
            var cmd = PreviewShortcutPolicy.EvaluateNavigationArrow(ctx, isLeft: e.Key == Key.Left);
            if (cmd == PreviewKeyCommand.NavigatePrevious && _context.CanMovePrevious)
            {
                e.Handled = true;
                _ = NavigateRelativeAsync(-1);
            }
            else if (cmd == PreviewKeyCommand.NavigateNext && _context.CanMoveNext)
            {
                e.Handled = true;
                _ = NavigateRelativeAsync(1);
            }
            return;
        }

        // 8. 预览态 Ctrl 快捷操作
        if (ctx.HasCtrl && !ctx.HasAlt && !ctx.HasShift)
        {
            if (e.Key == Key.C && !ctx.IsNoteTextFocused)
            {
                CopyCurrentItem();
                e.Handled = true;
                return;
            }
            if (!_session.IsNote && _session.Mode == PreviewSessionMode.Preview)
            {
                if (e.Key is Key.D0 or Key.NumPad0) { ZoomTo(_defaultZoom); e.Handled = true; return; }
                if (e.Key is Key.D1 or Key.NumPad1) { ZoomTo(1.0); e.Handled = true; return; }
                if (e.Key is Key.OemPlus or Key.Add) { ZoomTo(QuickPreviewLayout.ComputeNextZoom(_zoom, 120)); e.Handled = true; return; }
                if (e.Key is Key.OemMinus or Key.Subtract) { ZoomTo(QuickPreviewLayout.ComputeNextZoom(_zoom, -120)); e.Handled = true; }
            }
        }
    }

    private async Task NavigateRelativeAsync(int delta)
    {
        if (delta < 0 && !_context.CanMovePrevious) return;
        if (delta > 0 && !_context.CanMoveNext) return;

        var reason = delta < 0 ? LeaveReason.NavigatePrevious : LeaveReason.NavigateNext;
        if (!await RequestLeaveAsync(reason)) return;

        bool moved = delta < 0 ? _context.MovePrevious() : _context.MoveNext();
        if (moved)
            await DisplayCurrentItemAsync(animateSwitch: true);
    }

    // ==================== 工具栏操作 ====================

    private void OnTopBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); }
            catch { }
        }
    }

    private async void OnCopyStackClicked(object sender, RoutedEventArgs e)
    {
        if (_context.CopyStackAsync is not { } copyStack) return;
        CopyStackButton.IsEnabled = false;
        try
        {
            var (copied, skipped, error) = await copyStack();
            if (copied > 0 && string.IsNullOrEmpty(error))
            {
                var msg = skipped > 0
                    ? $"已复制 {copied} 张图片（跳过 {skipped} 项不可用）"
                    : $"已复制 {copied} 张图片";
                ShowToast(msg);
            }
            else
            {
                ShowToast(error ?? "复制图集失败");
            }
        }
        finally
        {
            CopyStackButton.IsEnabled = true;
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) =>
        _ = RequestCloseAsync(LeaveReason.CloseButton);

    private void OnPrevClicked(object sender, RoutedEventArgs e) => _ = NavigateRelativeAsync(-1);
    private void OnNextClicked(object sender, RoutedEventArgs e) => _ = NavigateRelativeAsync(1);
    private void OnZoomOutClicked(object sender, RoutedEventArgs e) => ZoomTo(QuickPreviewLayout.ComputeNextZoom(_zoom, -120));
    private void OnZoomInClicked(object sender, RoutedEventArgs e) => ZoomTo(QuickPreviewLayout.ComputeNextZoom(_zoom, 120));
    private void OnZoomResetClicked(object sender, RoutedEventArgs e) => ZoomTo(_defaultZoom);
    private void OnCopyClicked(object sender, RoutedEventArgs e) => CopyCurrentItem();

    private void CopyCurrentItem()
    {
        var item = _context.CurrentItem;
        if (item is null) return;

        if (item.IsNote)
        {
            var selected = NoteReaderBox.SelectedText;
            var toCopy = !string.IsNullOrEmpty(selected) ? selected : (NoteReaderBox.Text ?? string.Empty);
            var ok = ClipboardService.TrySetText(toCopy, out _);
            ShowToast(ok ? (!string.IsNullOrEmpty(selected) ? "已复制选中文字" : "已复制完整内容") : "剪贴板暂不可用");
            return;
        }

        if (_loadedFullImage is null)
        {
            ShowToast("原图尚未就绪");
            return;
        }
        var copied = ClipboardService.TrySetImage(_loadedFullImage, out _);
        ShowToast(copied ? "已复制原图" : "剪贴板暂不可用");
    }

    private void OnSaveAsImageClicked(object sender, RoutedEventArgs e)
    {
        var item = _context.CurrentItem;
        if (item is null || item.IsNote) return;
        if (_loadedFullImage is null)
        {
            ShowToast("原图尚未就绪");
            return;
        }

        _isModalFileDialogOpen = true;
        try
        {
            if (AssetViewer.Save(this, _loadedFullImage, null, item.SuggestedFileName))
                ShowToast("已另存为原图");
        }
        finally
        {
            _isModalFileDialogOpen = false;
        }
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastText.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.0) };
        _toastTimer.Stop();
        _toastTimer.Tick -= OnToastTick;
        _toastTimer.Tick += OnToastTick;
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e) => HideToast();

    private void HideToast()
    {
        _toastTimer?.Stop();
        ToastText.Visibility = Visibility.Collapsed;
    }

    // ==================== 失焦保护与资源释放 ====================

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_isClosing) return;

        Dispatcher.InvokeAsync(() =>
        {
            if (IsActive || _isClosing) return;

            bool editorMenuOpen = _editorSurface?.IsContextMenuOpen ?? false;
            bool editorDialogOpen = _editorSurface?.IsFileDialogOpen ?? false;
            bool allowClose = PreviewShortcutPolicy.ShouldCloseOnDeactivate(
                _session.Mode,
                _session.HasUnsavedChanges,
                isConfirmDialogOpen: _pendingConfirmTcs is not null,
                isModalFileDialogOpen: _isModalFileDialogOpen || editorDialogOpen,
                isContextMenuOpen: editorMenuOpen);

            if (allowClose)
                CloseWithAnimationImmediate();
        });
    }

    private void CancelPendingLoad()
    {
        var cts = _loadCts;
        _loadCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void ReleaseActiveImage()
    {
        PreviewImage.Source = null;
        _loadedFullImage = null;
        _activeAssetLease?.Dispose();
        _activeAssetLease = null;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        _allowImmediateClose = true;
        _session.MarkClosing();

        _pendingConfirmTcs?.TrySetResult(DiscardConfirmChoice.Cancel);
        _pendingConfirmTcs = null;

        _toastTimer?.Stop();
        _toastTimer = null;
        Loaded -= OnLoaded;
        Deactivated -= OnDeactivated;
        Closing -= OnWindowClosing;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Closed -= OnWindowClosed;
        ImageScroll.SizeChanged -= OnImageViewportSizeChanged;

        TextCompositionManager.RemovePreviewTextInputStartHandler(this, OnImeStart);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(this, OnImeUpdate);
        TextCompositionManager.RemovePreviewTextInputHandler(this, OnImeComplete);

        if (_editorSurface is not null)
        {
            _editorSurface.AnnotationsChanged -= OnEditorAnnotationsChanged;
            _editorSurface.DisposeSession();
            ImageEditorHost.Children.Clear();
            _editorSurface = null;
        }

        CancelPendingLoad();
        ReleaseActiveImage();
        _suppressNoteTextChanged = true;
        try { NoteReaderBox.Text = string.Empty; }
        finally { _suppressNoteTextChanged = false; }

        ClosedCleanup?.Invoke();
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T hit) return hit;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}
