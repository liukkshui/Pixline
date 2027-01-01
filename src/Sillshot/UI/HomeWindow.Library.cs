using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Sillshot.Core;
using Sillshot.Line;
using Sillshot.Services;
using Sillshot.UI.Apple;

namespace Sillshot.UI;

public partial class HomeWindow
{
    internal Action? QuickCapture;
    internal Action<Action>? QuickScrollCapture;
    internal Func<BitmapSource?, string?, bool>? Rehang;
    internal Func<Sillshot.Core.Storage.ImageAssetHandle?, BitmapSource?, string?, bool>? RehangAsset;

    private readonly HashSet<Guid> _picked = new();
    private Guid? _singleSelectedId;
    private bool _batchSelectMode;
    private Guid? _anchor;
    private Guid? _hoveredAssetId;
    private Guid? _focusedAssetId;
    private List<Asset> _currentHistoryRows = new();
    private List<Asset> _visibleHistoryRows = new(); // 仅含未折叠分组内的可见记录，防止误删/误导折叠项
    private bool _homeDragging;
    private bool _homeContextMenuOpen;

    // 第 10 项状态管理：独立撤销栈、四分类滚动锚点、日期分组折叠态、新增浮现追踪与防抖调度
    private readonly DispatcherTimer _undoExpiry = new() { Interval = TimeSpan.FromSeconds(1) };
    private static readonly TimeSpan UndoLifetime = TimeSpan.FromSeconds(30);
    private void TrimUndo()
    {
        _undoStack.PurgeExpired(DateTime.UtcNow, UndoLifetime);
        if (!_undoStack.CanUndo) { _undoExpiry.Stop(); HideUndoToast(); }
    }
    private int _renderGeneration;
    private bool _restoringScroll;
    private Guid? _completedHomeClick;
    private readonly HistoryUndoStack _undoStack = new();
    private readonly HistoryDateGroupState _dateGroupState = new();
    private readonly HistoryScrollAnchorMap _scrollAnchors = new();
    private readonly HashSet<Guid> _knownRenderedIds = new();
    private readonly Dictionary<Guid, Border> _activeSlotsById = new();
    private readonly List<IDisposable> _activePanControllers = new();
    private readonly SemaphoreSlim _thumbConcurrency = new(3, 3);

    private HistoryTabCategory _currentTabCategory = HistoryTabCategory.All;
    private DateTime _lastGroupedDay = DateTime.Today;
    private int _pendingNewCount;
    private bool _batchBarVisible;
    private bool _pendingRefreshFlip;
    private bool _pendingRefreshRestoreAnchor;
    private readonly DispatcherTimer _undoToastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _refreshDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    private readonly DispatcherTimer _resizeDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private double _lastViewportWidth;

    private sealed record Asset(
        Guid Id,
        DateTime Time,
        Sillshot.Core.Storage.ImageAssetHandle? ImageAsset,
        BitmapSource? FallbackImage,
        int PixelWidth,
        int PixelHeight,
        HistoryEntry? Entry,
        Guid? Original)
    {
        public bool IsImage => ImageAsset is not null || FallbackImage is not null;
        public string? Text => Entry?.Text;
        public string Summary => !IsImage ? $"{NoteTextPolicy.CountCharacters(Text):N0} 字" : $"{PixelWidth}×{PixelHeight}";
        public string Filename => $"轻幕-{Time:yyyyMMdd-HHmmss}.{(!IsImage ? "txt" : "png")}";
        public BitmapSource? GetFullImage() => ImageAsset is not null ? ImageAsset.GetFullImage() : FallbackImage;
    }

    internal void OpenLibrary(bool edited)
    {
        NavHistory.IsChecked = true;
        (edited ? FilterEdited : FilterAll).IsChecked = true;
        RefreshHistory(animateFlip: false, restoreAnchor: true);
    }

    private HistoryTabCategory ResolveTabCategoryFromButtons()
    {
        if (FilterEdited.IsChecked == true) return HistoryTabCategory.Edited;
        if (FilterImages.IsChecked == true) return HistoryTabCategory.Images;
        if (FilterText.IsChecked == true) return HistoryTabCategory.Text;
        return HistoryTabCategory.All;
    }

    private void OnQuickCapture(object sender, RoutedEventArgs e)
    {
        if (sender == ScrollCaptureNow)
        {
            if (QuickScrollCapture is not { } start) return;
            Hide();
            Dispatcher.InvokeAsync(() =>
            {
                if (!_forceQuit) start(() => { if (!_forceQuit && !IsVisible) Show(); });
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
        if (QuickCapture is null) return;
        Hide();
        Dispatcher.InvokeAsync(() =>
        {
            try { QuickCapture(); }
            finally { if (!_forceQuit) Show(); }
        }, DispatcherPriority.ApplicationIdle);
    }

    private static readonly int[] ThumbnailWidths = { 160, 205, 300 };
    private RadioButton[] _sizeOptions = [];

    private void InitializeLibraryOptions()
    {
        _undoExpiry.Tick += (_, _) => TrimUndo();
        _undoToastTimer.Tick += (_, _) => HideUndoToast();
        _refreshDebounceTimer.Tick += (_, _) =>
        {
            _refreshDebounceTimer.Stop();
            var flip = _pendingRefreshFlip;
            var restore = _pendingRefreshRestoreAnchor;
            _pendingRefreshFlip = false;
            _pendingRefreshRestoreAnchor = false;
            RefreshHistory(animateFlip: flip, restoreAnchor: restore);
        };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            if (!IsVisible || _currentPage != "history") return;
            UpdateViewport();
        };

        HistoryScroll.ScrollChanged += (_, e) =>
        {
            UpdateViewport();
            if (Math.Abs(e.VerticalChange) > 0.5)
            {
                SaveScrollAnchorForCurrentTab();
                CheckAutoDismissNewRecordsPill();
            }
        };
        HistoryScroll.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - _lastViewportWidth) > 2.0)
            {
                _lastViewportWidth = e.NewSize.Width;
                _resizeDebounceTimer.Stop();
                _resizeDebounceTimer.Start();
            }
            else
            {
                UpdateViewport();
            }
        };
        // 点击历史内容区空白位置取消普通单选
        HistoryScroll.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && !IsInsideHistoryCardOrControl(d))
            {
                if (_singleSelectedId is not null && !_batchSelectMode)
                {
                    _singleSelectedId = null;
                    SyncCardSelectionVisuals();
                }
            }
        };

        _sizeOptions = [SizeSmall, SizeStandard, SizeLarge];
        for (int i = 0; i < _sizeOptions.Length; i++)
        {
            int index = i;
            _sizeOptions[i].Click += (_, _) => SetThumbnailSize(index);
        }
        NewestFirst.Click += (_, _) => SetSort(false);
        OldestFirst.Click += (_, _) => SetSort(true);
        SyncLibraryOptions();
        PreviewMouseDown += (_, _) =>
        {
            if (!LibraryOptions.IsMouseOver && !MoreLibrary.IsMouseOver) CloseLibraryOptions();
        };
        PreviewKeyDown += OnHistoryPreviewKeyDown;
        Deactivated += (_, _) => CloseLibraryOptions();
        PageHistory.IsVisibleChanged += (_, _) => { if (!PageHistory.IsVisible) CloseLibraryOptions(); };
    }

    private static bool IsInsideHistoryCardOrControl(DependencyObject source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is Button or CheckBox or TextBox) return true;
            if (cur is Border b && b.Tag is Guid) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnHistoryPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && LibraryOptions.Visibility == Visibility.Visible)
        {
            CloseLibraryOptions();
            MoreLibrary.Focus();
            e.Handled = true;
            return;
        }

        if (_currentPage != "history") return;

        if (e.Key == Key.Space)
        {
            TryHandleHomeSpacePreview(e);
            return;
        }

        if (IsTextInputFocused()) return;

        if (e.Key == Key.Escape)
        {
            if (_batchSelectMode || _picked.Count > 0 || _singleSelectedId is not null)
            {
                ClearHomeSelectionState();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_visibleHistoryRows.Count > 0)
            {
                _batchSelectMode = true;
                _singleSelectedId = null;
                _picked.Clear();
                foreach (var r in _visibleHistoryRows) _picked.Add(r.Id);
                SyncCardSelectionVisuals();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_undoStack.CanUndo)
            {
                PerformHistoryUndo();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            var targets = GetEffectiveRemovalTargets();
            if (targets.Length > 0)
            {
                RemoveWithUndo(targets);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            TryCopyCurrentHomeAsset(e);
        }
    }

    private Asset[] GetEffectiveRemovalTargets()
    {
        if (_batchSelectMode && _picked.Count > 0)
            return _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).ToArray();
        if (_singleSelectedId is { } sid)
            return _visibleHistoryRows.Where(r => r.Id == sid).ToArray();
        return Array.Empty<Asset>();
    }

    private void SyncLibraryOptions()
    {
        _sizeOptions[_settings.HistoryThumbnailSize].IsChecked = true;
        (_settings.HistoryOldestFirst ? OldestFirst : NewestFirst).IsChecked = true;
    }

    private void ShowLibraryMenu(object sender, RoutedEventArgs e)
    {
        if (LibraryOptions.Visibility == Visibility.Visible) { CloseLibraryOptions(); return; }
        LibraryOptions.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
            LibraryOptions.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        _sizeOptions[_settings.HistoryThumbnailSize].Focus();
    }

    private void CloseLibraryOptions() => LibraryOptions.Visibility = Visibility.Collapsed;

    private bool SaveLibraryOption(Action<AppSettings> change)
    {
        var next = SettingsStore.CloneWith(_settings, change);
        try { _onSettingsSaved?.Invoke(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SyncLibraryOptions();
            Notify("无法保存视图设置，已保留原设置");
            return false;
        }
        _settings = next;
        SyncLibraryOptions();
        return true;
    }

    private void SetSort(bool oldestFirst)
    {
        if (_settings.HistoryOldestFirst == oldestFirst || !SaveLibraryOption(s => s.HistoryOldestFirst = oldestFirst)) return;
        _pendingNewCount = 0;
        HideNewRecordsPill();
        _scrollAnchors.Clear(_currentTabCategory);
        HistoryScroll.ScrollToTop();
        RefreshHistory(animateFlip: false, restoreAnchor: false);
    }

    private void ShowAllHistory(object sender, RoutedEventArgs e) => FilterAll.IsChecked = true;

    private void OnHistoryWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Delta == 0) return;
        e.Handled = true;
        SetThumbnailSize(_settings.HistoryThumbnailSize + Math.Sign(e.Delta));
    }

    private void SetThumbnailSize(int index)
    {
        if (index < 0 || index >= ThumbnailWidths.Length || index == _settings.HistoryThumbnailSize) return;
        if (!SaveLibraryOption(s => s.HistoryThumbnailSize = index)) return;
        SaveScrollAnchorForCurrentTab();
        foreach (var group in HistoryPanel.Children.OfType<MasonryPanel>())
            group.MinColumnWidth = ThumbnailWidths[index];
        RefreshHistory(animateFlip: true, restoreAnchor: true);
    }

    private static readonly LinearGradientBrush LongCardFadeMask = CreateLongCardFadeMask();

    private static LinearGradientBrush CreateLongCardFadeMask()
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Colors.Black, 0.0),
                new(Colors.Black, 0.72),
                new(Color.FromArgb(0xB0, 0, 0, 0), 0.87),
                new(Color.FromArgb(0x18, 0, 0, 0), 1.0),
            }
        };
        b.Freeze();
        return b;
    }

    private sealed class ImageCard(double ratio) : Border
    {
        protected override Size MeasureOverride(Size constraint)
        {
            double width = Math.Max(0, constraint.Width - BorderThickness.Left - BorderThickness.Right);
            double height = Math.Clamp(Math.Round(width * ratio), 88, 320) + BorderThickness.Top + BorderThickness.Bottom;
            var measured = base.MeasureOverride(new Size(constraint.Width, height));
            return new Size(measured.Width, height);
        }
    }

    private static double EstimateTextCardHeight(string? text) =>
        NoteTextPolicy.EstimateHomeCardHeight(text);

    private Button ActionButton(string label, Action action, string? tip = null)
    {
        var b = new Button
        {
            Content = label,
            Style = (Style)FindResource("AppleGhostButton"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Padding = new Thickness(6, 0, 6, 0),
            Height = 28,
            ToolTip = tip ?? label
        };
        b.Click += (_, _) => action();
        return b;
    }

    private readonly DispatcherTimer _notice = new() { Interval = TimeSpan.FromSeconds(2) };
    private void Notify(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        _notice.Stop();
        _notice.Tick -= DismissNotice;
        _notice.Tick += DismissNotice;
        _notice.Start();
    }
    private void DismissNotice(object? sender, EventArgs e) { _notice.Stop(); Notice.Visibility = Visibility.Collapsed; }

    private void OnLibraryChanged(object? sender, EventArgs args)
    {
        if (_batch || !IsVisible || _currentPage != "history") return;
        // 合并短时间内连续到达的刷新请求（如批量截图/连续复制），避免重复重建。
        _pendingRefreshFlip = true;
        _pendingRefreshRestoreAnchor = true;
        _refreshDebounceTimer.Stop();
        _refreshDebounceTimer.Start();
    }

    private sealed record CardSlot(Asset Item, int Size, string? Text, string? Color, Border Slot, Action<bool> Show);
    private readonly Dictionary<Guid, CardSlot> _cardSlots = new();

    private void UpdateViewport()
    {
        if (!HistoryScroll.IsVisible || HistoryScroll.ActualHeight <= 0) return;
        foreach (var entry in _cardSlots.Values)
        {
            var slot = entry.Slot;
            if (!slot.IsLoaded || !slot.IsArrangeValid) continue;
            var top = slot.TranslatePoint(new Point(), HistoryScroll).Y;
            entry.Show(top < HistoryScroll.ActualHeight + 280 && top + slot.ActualHeight > -280);
        }
    }

    private void DropViewport()
    {
        foreach (var item in _cardSlots.Values) item.Show(false);
        _cardSlots.Clear();
        foreach (var pan in _activePanControllers) pan.Dispose();
        _activePanControllers.Clear();
        _activeSlotsById.Clear();
    }

    private void ReleaseHistoryCards()
    {
        _refreshDebounceTimer.Stop();
        _resizeDebounceTimer.Stop();
        _hoveredAssetId = _focusedAssetId = _completedHomeClick = null;
        ++_renderGeneration;
        _restoringScroll = false;
        DropViewport();
        _currentHistoryRows.Clear();
        _visibleHistoryRows.Clear();
        _liveCardControls.Clear();
        HistoryActions.Children.Clear();
        HistoryPanel.Children.Clear();
        _assets?.OnHomeHidden();
    }

    // ---------------- 独立分类滚动锚点 ----------------

    private bool IsUserAtNewestEdge()
    {
        if (HistoryScroll.ScrollableHeight <= 16) return true;
        return _settings.HistoryOldestFirst
            ? HistoryScroll.VerticalOffset >= HistoryScroll.ScrollableHeight - 36
            : HistoryScroll.VerticalOffset <= 36;
    }

    private void SaveScrollAnchorForCurrentTab()
    {
        if (_restoringScroll || !HistoryScroll.IsVisible || _activeSlotsById.Count == 0) return;

        Guid? bestId = null;
        double bestTop = double.MaxValue;
        int bestRowIdx = -1;

        for (var i = 0; i < _visibleHistoryRows.Count; i++)
        {
            var id = _visibleHistoryRows[i].Id;
            if (!_activeSlotsById.TryGetValue(id, out var slot) || !slot.IsLoaded || !slot.IsArrangeValid) continue;
            var y = slot.TranslatePoint(new Point(), HistoryScroll).Y;
            if (y + slot.ActualHeight >= 4 && y < bestTop)
            {
                bestTop = y;
                bestId = id;
                bestRowIdx = i;
            }
        }

        if (bestId is not { } anchorId) return;

        // 收集前后最多 6 条相邻记录 ID，目标被删除时自动回退最近有效邻居
        var neighbors = new List<Guid>(6);
        for (var step = 1; step <= 3; step++)
        {
            if (bestRowIdx + step < _visibleHistoryRows.Count) neighbors.Add(_visibleHistoryRows[bestRowIdx + step].Id);
            if (bestRowIdx - step >= 0) neighbors.Add(_visibleHistoryRows[bestRowIdx - step].Id);
        }

        _scrollAnchors.Save(_currentTabCategory, anchorId, bestTop, HistoryScroll.VerticalOffset, neighbors);
    }

    private void RestoreScrollAnchorForTab(HistoryTabCategory tab)
    {
        if (!HistoryScroll.IsVisible) return;
        if (!_scrollAnchors.TryGet(tab, out var anchor))
        {
            HistoryScroll.ScrollToTop();
            return;
        }

        var available = new HashSet<Guid>(_activeSlotsById.Keys);
        var resolvedId = _scrollAnchors.ResolveTargetAnchorId(tab, available);
        if (resolvedId is { } targetId && _activeSlotsById.TryGetValue(targetId, out var slot) && slot.IsLoaded)
        {
            var currentRelY = slot.TranslatePoint(new Point(), HistoryScroll).Y;
            var delta = currentRelY - anchor.RelativeOffsetDip;
            var nextOffset = Math.Clamp(HistoryScroll.VerticalOffset + delta, 0, HistoryScroll.ScrollableHeight);
            HistoryScroll.ScrollToVerticalOffset(nextOffset);
        }
        else
        {
            HistoryScroll.ScrollToVerticalOffset(Math.Clamp(anchor.FallbackScrollOffsetDip, 0, HistoryScroll.ScrollableHeight));
        }
    }

    // ---------------- 新记录顶部提示胶囊 ----------------

    private void ShowNewRecordsPill(int addedCount)
    {
        _pendingNewCount += addedCount;
        var arrow = _settings.HistoryOldestFirst ? "↓" : "↑";
        NewRecordsPill.Content = $"{arrow} {_pendingNewCount} 条新记录";
        NewRecordsPill.Visibility = Visibility.Visible;
    }

    private void HideNewRecordsPill()
    {
        _pendingNewCount = 0;
        NewRecordsPill.Visibility = Visibility.Collapsed;
    }

    private void CheckAutoDismissNewRecordsPill()
    {
        if (_pendingNewCount > 0 && IsUserAtNewestEdge())
            HideNewRecordsPill();
    }

    private void OnJumpToNewRecordsClick(object sender, RoutedEventArgs e)
    {
        HideNewRecordsPill();
        if (_settings.HistoryOldestFirst)
            HistoryScroll.ScrollToBottom();
        else
            HistoryScroll.ScrollToTop();
        SaveScrollAnchorForCurrentTab();
    }

    // ---------------- 底部悬浮批量操作栏 & 撤销胶囊 ----------------

    private void SetBatchBarVisible(bool visible)
    {
        if (_batchBarVisible == visible) return;
        _batchBarVisible = visible;
        UpdateUndoToastPosition();

        if (visible)
        {
            BatchActionBar.Visibility = Visibility.Visible;
            if (Motion.Reduced)
            {
                BatchActionBar.Opacity = 1;
                BatchBarOffset.Y = 0;
                return;
            }
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = Motion.Dur(180);
            BatchActionBar.BeginAnimation(OpacityProperty, new DoubleAnimation(BatchActionBar.Opacity, 1, dur) { EasingFunction = ease });
            BatchBarOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, dur) { EasingFunction = ease });
        }
        else
        {
            if (Motion.Reduced)
            {
                BatchActionBar.Opacity = 0;
                BatchBarOffset.Y = 10;
                BatchActionBar.Visibility = Visibility.Collapsed;
                return;
            }
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = Motion.Dur(140);
            var fade = new DoubleAnimation(BatchActionBar.Opacity, 0, dur) { EasingFunction = ease };
            fade.Completed += (_, _) => { if (!_batchBarVisible) BatchActionBar.Visibility = Visibility.Collapsed; };
            BatchActionBar.BeginAnimation(OpacityProperty, fade);
            BatchBarOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(BatchBarOffset.Y, 6, dur) { EasingFunction = ease });
        }
    }

    private void UpdateUndoToastPosition()
    {
        UndoToast.Margin = new Thickness(0, 0, 0, _batchBarVisible ? 68 : 18);
    }

    private void ShowUndoToast(int removedCount)
    {
        UndoToastText.Text = $"已移除 {removedCount} 项";
        UpdateUndoToastPosition();
        UndoToast.Visibility = Visibility.Visible;
        if (Motion.Reduced)
        {
            UndoToast.Opacity = 1;
        }
        else
        {
            UndoToast.BeginAnimation(OpacityProperty, new DoubleAnimation(UndoToast.Opacity, 1, Motion.Dur(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        _undoToastTimer.Stop();
        _undoToastTimer.Start();
    }

    private void HideUndoToast()
    {
        _undoToastTimer.Stop();
        if (UndoToast.Visibility != Visibility.Visible) return;
        if (Motion.Reduced)
        {
            UndoToast.Opacity = 0;
            UndoToast.Visibility = Visibility.Collapsed;
            return;
        }
        var anim = new DoubleAnimation(UndoToast.Opacity, 0, Motion.Dur(140));
        anim.Completed += (_, _) =>
        {
            if (!_undoToastTimer.IsEnabled) UndoToast.Visibility = Visibility.Collapsed;
        };
        UndoToast.BeginAnimation(OpacityProperty, anim);
    }

    private void OnUndoHistoryRemoveClick(object sender, RoutedEventArgs e) => PerformHistoryUndo();

    private void PerformHistoryUndo()
    {
        TrimUndo();
        var batch = _undoStack.PopLatest();
        if (batch is null) { HideUndoToast(); return; }

        _batch = true;
        try
        {
            if (batch.HistoryItems.Count > 0) _history.RestoreBatch(batch.HistoryItems);
            if (batch.EditedItems.Count > 0) _editedStore.RestoreBatch(batch.EditedItems);
        }
        finally
        {
            _batch = false;
        }

        if (_undoStack.CanUndo && _undoStack.PeekLatest is { } prev)
            ShowUndoToast(prev.TotalCount);
        else
            HideUndoToast();

        RefreshHistory(animateFlip: true, restoreAnchor: true);
    }

    private void ClearHomeSelectionState()
    {
        _picked.Clear();
        _singleSelectedId = null;
        _batchSelectMode = false;
        _anchor = null;
        SetBatchBarVisible(false);
        SyncCardSelectionVisuals();
    }

    private void OnBatchCancelClick(object sender, RoutedEventArgs e) => ClearHomeSelectionState();

    private void OnBatchHangClick(object sender, RoutedEventArgs e)
    {
        var chosen = _visibleHistoryRows.Where(x => _picked.Contains(x.Id)).ToArray();
        if (chosen.Length == 0) return;

        var okCount = 0;
        foreach (var x in chosen)
        {
            var ok = RehangAsset is not null
                ? RehangAsset(x.ImageAsset, x.FallbackImage, x.Text)
                : Rehang?.Invoke(x.GetFullImage(), x.Text) == true;
            if (ok) okCount++;
        }
        ClearHomeSelectionState();
        Notify(okCount > 0 ? $"已将 {okCount} 项挂到晾衣绳" : "未能挂到晾衣绳，请检查容量");
    }

    private void OnBatchSaveClick(object sender, RoutedEventArgs e)
    {
        var chosen = _visibleHistoryRows.Where(x => _picked.Contains(x.Id)).ToArray();
        if (chosen.Length > 0) ExportMany(chosen);
    }

    private void OnBatchRemoveClick(object sender, RoutedEventArgs e)
    {
        var chosen = _visibleHistoryRows.Where(x => _picked.Contains(x.Id)).ToArray();
        if (chosen.Length > 0) RemoveWithUndo(chosen);
    }

    // ---------------- 核心历史记录刷新与渲染 ----------------

    private bool _batch;
    private readonly List<(Guid Id, CheckBox Box, Border Card, Action RefreshPills)> _liveCardControls = new();

    private void SyncCardSelectionVisuals()
    {
        var inBatch = _batchSelectMode && _picked.Count > 0;
        if (!inBatch && _picked.Count == 0) _batchSelectMode = false;

        foreach (var (id, box, card, refreshPills) in _liveCardControls)
        {
            var isPicked = _picked.Contains(id);
            var isSingle = !inBatch && _singleSelectedId == id;
            box.IsChecked = isPicked;
            if (isPicked || isSingle)
                card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            else
                card.ClearValue(Border.BorderBrushProperty);
            refreshPills();
        }

        var visibleChosenCount = _visibleHistoryRows.Count(x => _picked.Contains(x.Id));
        HistoryCountText.Text = $"本次会话 · {_currentHistoryRows.Count} 条记录" +
                                (visibleChosenCount > 0 ? $" · 已选 {visibleChosenCount} 项" : "");

        // 顶部仅保留简洁「全选 / 取消全选」入口，批量操作统一收口至底部悬浮操作栏
        HistoryActions.Children.Clear();
        if (_visibleHistoryRows.Count > 0)
        {
            var allPicked = visibleChosenCount == _visibleHistoryRows.Count && visibleChosenCount > 0;
            HistoryActions.Children.Add(ActionButton(allPicked ? "取消全选" : "全选", () =>
            {
                if (allPicked)
                {
                    ClearHomeSelectionState();
                }
                else
                {
                    _batchSelectMode = true;
                    _singleSelectedId = null;
                    foreach (var r in _visibleHistoryRows) _picked.Add(r.Id);
                    SyncCardSelectionVisuals();
                }
            }));
        }

        BatchCountText.Text = $"已选 {visibleChosenCount} 项";
        SetBatchBarVisible(_batchSelectMode && visibleChosenCount > 0);
    }

    private void RefreshHistory() => RefreshHistory(animateFlip: false, restoreAnchor: true);

    private void RefreshHistory(bool animateFlip, bool restoreAnchor = true)
    {
        if (_batch || !IsVisible || _currentPage != "history") return;

        var today = DateTime.Today;
        if (_lastGroupedDay != today) _lastGroupedDay = today;

        // 捕获现有卡片位置用于 FLIP 动画与视口锚点保持
        var prevByDate = new Dictionary<DateTime, Dictionary<Guid, Point>>();
        var wasAtNewest = IsUserAtNewestEdge();
        var switching = _currentTabCategory != ResolveTabCategoryFromButtons();
        if (switching) { HideNewRecordsPill(); _completedHomeClick = null; }
        if (restoreAnchor && _activeSlotsById.Count > 0) SaveScrollAnchorForCurrentTab();
        var generation = ++_renderGeneration;
        _restoringScroll = true;

        if (animateFlip)
        {
            DateTime? curDate = null;
            foreach (var child in HistoryPanel.Children)
            {
                if (child is FrameworkElement fe && fe.Tag is DateTime dt) curDate = dt;
                else if (child is MasonryPanel mp && curDate is { } key)
                    prevByDate[key] = mp.CapturePositions();
            }
        }

        _currentTabCategory = ResolveTabCategoryFromButtons();
        var edited = FilterEdited.IsChecked == true;
        var filter = CurrentFilter();
        IEnumerable<Asset> all = edited
            ? Enumerable.Empty<Asset>()
            : _history.Query(filter).Select(x => new Asset(
                x.Id, x.CreatedAt,
                x.Asset, x.Asset is null ? x.GetFullImage() : null,
                x.PixelWidth, x.PixelHeight, x, x.Id));
        if (filter != HistoryFilter.TextOnly)
            all = all.Concat(_editedStore.QueryNewestFirst().Select(x => new Asset(
                x.Id, x.EditedAt,
                x.Asset, x.Asset is null ? x.GetFullImage() : null,
                x.PixelWidth, x.PixelHeight, null, x.SourceHistoryId)));
        all = _settings.HistoryOldestFirst ? all.OrderBy(x => x.Time) : all.OrderByDescending(x => x.Time);
        var rows = all.ToList();

        // 计算本次真正新增的条目（只给新条目播浮现动画，不重播全部卡片）
        var newlyAddedIds = new HashSet<Guid>();
        if (!switching && _knownRenderedIds.Count > 0)
        {
            foreach (var r in rows)
            {
                if (!_knownRenderedIds.Contains(r.Id))
                    newlyAddedIds.Add(r.Id);
            }
        }
        _knownRenderedIds.Clear();
        foreach (var r in rows) _knownRenderedIds.Add(r.Id);

        if (newlyAddedIds.Count > 0 && !wasAtNewest && HistoryScroll.ScrollableHeight > 40)
            ShowNewRecordsPill(newlyAddedIds.Count);

        _currentHistoryRows = rows;
        var visibleRows = new List<Asset>(rows.Count);
        foreach (var r in rows)
        {
            if (!_dateGroupState.IsCollapsed(_currentTabCategory, r.Time.Date))
                visibleRows.Add(r);
        }
        _visibleHistoryRows = visibleRows;

        var visibleSet = new HashSet<Guid>(visibleRows.Select(r => r.Id));
        _picked.IntersectWith(visibleSet);
        if (_picked.Count == 0) _batchSelectMode = false;
        if (_singleSelectedId is { } sId && !visibleSet.Contains(sId)) _singleSelectedId = null;
        if (_hoveredAssetId is { } hid && !visibleSet.Contains(hid)) _hoveredAssetId = null;
        if (_focusedAssetId is { } fid && !visibleSet.Contains(fid)) _focusedAssetId = null;

        HistoryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0)
        {
            bool hasRecords = _history.Count + _editedStore.Count > 0;
            ShowAllRecords.Visibility = hasRecords ? Visibility.Visible : Visibility.Collapsed;
            (EmptyTitle.Text, EmptyHint.Text) = (edited, filter) switch
            {
                (true, _) => ("还没有编辑过的照片", "完成标注后，成品会出现在这里"),
                (_, HistoryFilter.TextOnly) => ("暂无文字记录", "从其他应用复制文字后，可在这里查看"),
                (_, HistoryFilter.ImagesOnly) => ("暂无图片记录", $"按 {_settings.HotkeyCapture} 截图，或从其他应用复制图片"),
                _ => ("还没有任何记录", $"按 {_settings.HotkeyCapture} 截图，或从其他应用复制内容")
            };
        }

        // Keep unchanged controls, preview controllers and outstanding thumbnail work.
        // 一次性解除旧瀑布流父子关系，避免对每个卡片查找并搬移后续元素。
        foreach (var panel in HistoryPanel.Children.OfType<MasonryPanel>()) panel.Children.Clear();
        foreach (var old in _cardSlots.Values.ToArray())
        {
            if (!visibleSet.Contains(old.Item.Id))
            {
                old.Show(false);
                _cardSlots.Remove(old.Item.Id);
            }
        }
        _activeSlotsById.Clear();
        HistoryPanel.Children.Clear();

        var createdGroups = new List<(DateTime Date, MasonryPanel Panel)>();
        var groupedByDate = rows.GroupBy(r => r.Time.Date).ToList();

        foreach (var dateGroup in groupedByDate)
        {
            var groupDate = dateGroup.Key;
            var groupAssets = dateGroup.ToList();
            var isCollapsed = _dateGroupState.IsCollapsed(_currentTabCategory, groupDate);

            // 日期分组标题栏：今天 / 昨天 / 具体日期  ·  N 项  ·  悬停显示组内全选 + 平滑旋转折叠箭头
            var header = BuildDateGroupHeader(groupDate, groupAssets, isCollapsed);
            HistoryPanel.Children.Add(header);

            if (isCollapsed) continue;

            var mp = new MasonryPanel
            {
                MinColumnWidth = ThumbnailWidths[_settings.HistoryThumbnailSize],
                Spacing = MasonryLayout.DefaultSpacing
            };
            HistoryPanel.Children.Add(mp);
            createdGroups.Add((groupDate, mp));

            foreach (var x in groupAssets)
            {
                if (!_cardSlots.TryGetValue(x.Id, out var cached) || cached.Item != x ||
                    cached.Size != _settings.HistoryThumbnailSize || cached.Text != x.Text || cached.Color != x.Entry?.NoteColorKey)
                {
                    cached?.Show(false);
                    _cardSlots[x.Id] = cached = CreateCardSlot(x, newlyAddedIds.Contains(x.Id));
                }
                mp.Children.Add(cached.Slot);
                _activeSlotsById[x.Id] = cached.Slot;
            }
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (generation != _renderGeneration) return;
            _restoringScroll = false;
            if (restoreAnchor && !switching && wasAtNewest && newlyAddedIds.Count > 0)
            {
                if (_settings.HistoryOldestFirst) HistoryScroll.ScrollToBottom();
                else HistoryScroll.ScrollToTop();
            }
            else if (restoreAnchor) RestoreScrollAnchorForTab(_currentTabCategory);

            UpdateViewport();
            if (animateFlip && prevByDate.Count > 0)
            {
                var vh = HistoryScroll.ActualHeight > 0 ? HistoryScroll.ActualHeight : 800;
                foreach (var (dateKey, mp) in createdGroups)
                {
                    if (!prevByDate.TryGetValue(dateKey, out var oldMap) || oldMap.Count == 0) continue;
                    var groupTop = mp.TranslatePoint(new Point(), HistoryScroll).Y;
                    mp.AnimateFlip(oldMap, -groupTop, vh - groupTop, allowAnimation: true);
                }
            }
        }, DispatcherPriority.Loaded);

        SyncCardSelectionVisuals();
    }

    private void SelectBatch(Asset x, bool on)
        {
            _batchSelectMode = true;
            _singleSelectedId = null;
            var start = _visibleHistoryRows.FindIndex(r => r.Id == _anchor);
            var end = _visibleHistoryRows.FindIndex(r => r.Id == x.Id);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && start >= 0 && end >= 0)
            {
                for (int i = Math.Min(start, end); i <= Math.Max(start, end); i++)
                    _picked.Add(_visibleHistoryRows[i].Id);
            }
            else if (on) _picked.Add(x.Id);
            else _picked.Remove(x.Id);

            if (_picked.Count == 0) _batchSelectMode = false;
            _anchor = x.Id;
            SyncCardSelectionVisuals();
        }

    private CardSlot CreateCardSlot(Asset x, bool isNew)
    {
        var slot = new Border { Tag = x.Id };


        CancellationTokenSource? work = null;
        IDisposable? cardPan = null;
        bool playedEntrance = false;

        void Show(bool visible)
        {
            if (visible == (work != null)) return;
            if (!visible)
            {
                work!.Cancel();
                work.Dispose();
                work = null;
                if (cardPan is not null)
                {
                    cardPan.Dispose();
                    _activePanControllers.Remove(cardPan);
                    cardPan = null;
                }
                if (slot.Child is Border old)
                    _liveCardControls.RemoveAll(c => ReferenceEquals(c.Card, old));
                slot.Child = Placeholder();
                return;
            }
            work = new CancellationTokenSource();
            Realize(work.Token);
        }

        Border Placeholder()
        {
            Border empty = x.IsImage && x.PixelWidth > 0
                ? new ImageCard((double)x.PixelHeight / x.PixelWidth)
                : new Border { MinHeight = 88, Height = EstimateTextCardHeight(x.Text) };
            empty.Style = (Style)FindResource("Card");
            return empty;
        }

        slot.Child = Placeholder();
        return new CardSlot(x, _settings.HistoryThumbnailSize, x.Text, x.Entry?.NoteColorKey, slot, Show);

        void Realize(CancellationToken token)
        {
            Border card = x.IsImage && x.PixelWidth > 0
                ? new ImageCard((double)x.PixelHeight / x.PixelWidth)
                : new Border { MinHeight = 88, MaxHeight = 220 };
            card.Style = (Style)FindResource("Card");
            var surface = (Grid)((DataTemplate)FindResource("HistoryCardContent")).LoadContent();
            card.Child = surface;
            var host = (Border)surface.FindName("PreviewSurface");
            var check = (CheckBox)surface.FindName("PickRecord");

            var refreshPills = ConfigureCard(
                surface, card, host, check, x,
                ThumbnailWidths[_settings.HistoryThumbnailSize],
                token,
                pan =>
                {
                    cardPan = pan;
                    _activePanControllers.Add(pan);
                });

            check.Click += (_, _) => SelectBatch(x, check.IsChecked == true);
            _liveCardControls.Add((x.Id, check, card, refreshPills));

            void Preview() => OpenHomeQuickPreview(x.Id);
            Task<BitmapSource?> ReadAsync() => x.ImageAsset?.GetFullImageAsync() ?? Task.FromResult(x.FallbackImage);
            async void Copy()
            {
                using var lease = x.ImageAsset?.AcquireUsageLock();
                Notify(AssetViewer.Copy(await ReadAsync(), x.Text) ? "已复制到剪贴板" : "复制失败，请稍后重试");
            }
            void Hang()
            {
                var ok = RehangAsset is not null
                    ? RehangAsset(x.ImageAsset, x.FallbackImage, x.Text)
                    : Rehang?.Invoke(x.GetFullImage(), x.Text) == true;
                Notify(ok ? "已挂到晾衣绳" : "未能挂到晾衣绳，请检查容量");
            }
            void Edit()
            {
                var mode = x.IsImage
                    ? Sillshot.Core.QuickPreview.PreviewInitialMode.ImageEdit
                    : Sillshot.Core.QuickPreview.PreviewInitialMode.NoteEdit;
                OpenHomeQuickPreview(x.Id, mode);
            }
            async void Save()
            {
                using var lease = x.ImageAsset?.AcquireUsageLock();
                AssetViewer.Save(this, await ReadAsync(), x.Text, x.Filename);
            }

            var menu = new ContextMenu();
            card.ContextMenu = menu;
            menu.Opened += (_, _) => { _homeContextMenuOpen = true; SetCardPanPaused(cardPan, true); };
            menu.Closed += (_, _) => { _homeContextMenuOpen = false; SetCardPanPaused(cardPan, false); };
            card.ContextMenuOpening += (_, _) =>
            {
                menu.Items.Clear();
                void Item(string title, Action action) { var m = new MenuItem { Header = title }; m.Click += (_, _) => action(); menu.Items.Add(m); }

                if (_batchSelectMode && _picked.Count >= 2 && _picked.Contains(x.Id))
                {
                    var chosen = _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).ToArray();
                    Item($"挂到晾衣绳（{chosen.Length} 项）", () => OnBatchHangClick(this, new RoutedEventArgs()));
                    Item($"批量保存…（{chosen.Length} 项）", () => ExportMany(chosen));
                    menu.Items.Add(new Separator());
                    Item($"移除所选（{chosen.Length} 项）", () => RemoveWithUndo(chosen));
                    Item("取消选择", ClearHomeSelectionState);
                    return;
                }

                Item("双击或按空格预览", Preview);
                Item("复制 (Ctrl+C)", Copy);
                Item("编辑", Edit);
                Item("另存为…", Save);
                Item("挂到晾衣绳", Hang);
                menu.Items.Add(new Separator());
                Item("移除", () => RemoveWithUndo(new[] { x }));
            };

            ((Button)surface.FindName("CopyRecord")).Click += (_, _) => Copy();
            ((Button)surface.FindName("EditRecord")).Click += (_, _) => Edit();
            ((Button)surface.FindName("SaveRecord")).Click += (_, _) => Save();

            card.MouseEnter += (_, _) => _hoveredAssetId = x.Id;
            card.MouseLeave += (_, _) => { if (_hoveredAssetId == x.Id) _hoveredAssetId = null; };
            card.GotKeyboardFocus += (_, _) => _focusedAssetId = x.Id;

            Point? down = null;
            bool dragStartedOnThisPress = false;
            host.MouseLeftButtonDown += (_, e) =>
            {
                _focusedAssetId = x.Id;
                var sameCard = _completedHomeClick == x.Id;
                _completedHomeClick = null;
                var mods = Keyboard.Modifiers;
                bool hasSelMods = (mods & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
                bool hasAnyMods = (mods & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)) != 0;

                if (hasSelMods)
                {
                    SelectBatch(x, !_picked.Contains(x.Id));
                    e.Handled = true;
                    return;
                }

                // 系统原生双击判定：无修饰键、非拖拽、同一张卡片 → 统一打开 QuickPreview
                if (e.ClickCount == 2 && sameCard && !hasAnyMods && !_batchSelectMode)
                {
                    down = null;
                    dragStartedOnThisPress = false;
                    if (host.IsMouseCaptured) host.ReleaseMouseCapture();
                    Preview();
                    e.Handled = true;
                    return;
                }

                down = e.GetPosition(host);
                dragStartedOnThisPress = false;
                host.CaptureMouse();
                e.Handled = true;
            };
            host.LostMouseCapture += (_, _) => down = null;
            host.MouseLeftButtonUp += (_, e) =>
            {
                if (down == null) return;
                down = null;
                host.ReleaseMouseCapture();
                _focusedAssetId = x.Id;
                host.Focus();

                if (dragStartedOnThisPress) return;

                if (_batchSelectMode)
                {
                    // 批量模式下普通单击切换勾选状态
                    SelectBatch(x, !_picked.Contains(x.Id));
                }
                else
                {
                    // 普通单击：仅设轻量蓝色单选描边，绝不弹出底部批量操作栏、绝不复制
                    _completedHomeClick = Keyboard.Modifiers == ModifierKeys.None ? x.Id : null;
                    _singleSelectedId = x.Id;
                    _anchor = x.Id;
                    SyncCardSelectionVisuals();
                }
            };
            host.MouseMove += (_, e) =>
            {
                if (down is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(host) - start;
                if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;

                down = null;
                dragStartedOnThisPress = true;
                host.ReleaseMouseCapture();
                StartHomeDragExport(host, x, cardPan);
            };

            check.IsChecked = _picked.Contains(x.Id);
            if (check.IsChecked == true || (!_batchSelectMode && _singleSelectedId == x.Id))
                card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

            slot.Child = card;

            // 仅对本次新增记录播放轻微浮现动画（Scale 0.96→1, Opacity 0→1, Y 8→0, 210ms）
            if (!playedEntrance && isNew && !Motion.Reduced)
            {
                playedEntrance = true;
                PlayNewCardEntranceAnimation(card);
            }
        }
    }

    private static void PlayNewCardEntranceAnimation(Border card)
    {
        var scale = new ScaleTransform(0.96, 0.96);
        var translate = new TranslateTransform(0, 8);
        card.RenderTransformOrigin = new Point(0.5, 0.5);
        card.RenderTransform = new TransformGroup { Children = { scale, translate } };
        card.Opacity = 0;

        var dur = Motion.Dur(210);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0, 1, dur) { EasingFunction = ease };
        var grow = new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = ease };
        var slide = new DoubleAnimation(8, 0, dur) { EasingFunction = ease };
        slide.Completed += (_, _) =>
        {
            card.BeginAnimation(OpacityProperty, null);
            card.Opacity = 1;
            card.RenderTransform = Transform.Identity;
        };

        card.BeginAnimation(OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private FrameworkElement BuildDateGroupHeader(DateTime groupDate, List<Asset> groupAssets, bool isCollapsed)
    {
        var header = new Grid
        {
            Tag = groupDate,
            Margin = new Thickness(0, 12, 0, 10),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var arrowRotate = new RotateTransform(isCollapsed ? -90 : 0);
        var arrow = new System.Windows.Shapes.Path
        {
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse("M 1,3 L 5,7 L 9,3"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 8, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = arrowRotate,
        };
        Grid.SetColumn(arrow, 0);
        header.Children.Add(arrow);

        var title = new TextBlock
        {
            Text = HistoryDateGroupState.FormatDateHeader(groupDate, DateTime.Today),
            FontWeight = FontWeights.SemiBold,
            FontSize = 15,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var countText = new TextBlock
        {
            Text = $"{groupAssets.Count} 项",
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 1, 0, 0),
        };
        Grid.SetColumn(countText, 2);
        header.Children.Add(countText);

        var groupSelectAll = new Button
        {
            Content = "全选",
            Style = (Style)FindResource("AppleGhostButton"),
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            FontSize = 12,
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            Opacity = 0,
            IsHitTestVisible = false,
            Visibility = isCollapsed ? Visibility.Collapsed : Visibility.Visible,
            ToolTip = "全选该日期分组",
        };
        groupSelectAll.Click += (_, e) =>
        {
            e.Handled = true;
            _batchSelectMode = true;
            _singleSelectedId = null;
            var allIn = groupAssets.All(a => _picked.Contains(a.Id));
            foreach (var a in groupAssets)
            {
                if (allIn) _picked.Remove(a.Id);
                else _picked.Add(a.Id);
            }
            if (_picked.Count == 0) _batchSelectMode = false;
            SyncCardSelectionVisuals();
        };
        Grid.SetColumn(groupSelectAll, 3);
        header.Children.Add(groupSelectAll);

        var toggleHint = new TextBlock
        {
            Text = isCollapsed ? "展开" : "收起",
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 2, 0),
            Opacity = 0.65,
        };
        Grid.SetColumn(toggleHint, 4);
        header.Children.Add(toggleHint);

        header.MouseEnter += (_, _) =>
        {
            if (!isCollapsed)
            {
                groupSelectAll.Opacity = 1;
                groupSelectAll.IsHitTestVisible = true;
            }
        };
        header.MouseLeave += (_, _) =>
        {
            groupSelectAll.Opacity = 0;
            groupSelectAll.IsHitTestVisible = false;
        };
        header.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInsideButton(d)) return;
            var nextCollapsed = _dateGroupState.Toggle(_currentTabCategory, groupDate);
            if (!Motion.Reduced)
            {
                arrowRotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(nextCollapsed ? -90 : 0, Motion.Dur(150))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            RefreshHistory(animateFlip: false, restoreAnchor: true);
            e.Handled = true;
        };

        return header;
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static void SetCardPanPaused(IDisposable? pan, bool paused)
    {
        if (pan is HomeImagePanController ip) ip.SetPaused(paused);
        else if (pan is HomeNotePanController np) np.SetPaused(paused);
    }

    // ---------------- 单张与批量拖拽导出（含叠层数量虚影） ----------------

    private void StartHomeDragExport(Border host, Asset primary, IDisposable? cardPan)
    {
        var isBatchDrag = _batchSelectMode && _picked.Count >= 2 && _picked.Contains(primary.Id);
        var items = isBatchDrag
            ? _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).ToArray()
            : new[] { primary };

        if (items.Length > 1 && !_settings.WriteTempFiles)
        {
            Notify("批量拖出需要允许临时文件，也可使用批量保存");
            return;
        }
        bool accepted = false;
        _homeDragging = true;
        SetCardPanPaused(cardPan, true);

        DragGhostWindow? ghost = null;
        var leases = new List<IDisposable>();
        try
        {
            foreach (var it in items)
            {
                if (it.ImageAsset?.AcquireUsageLock() is { } lease)
                    leases.Add(lease);
            }

            var data = BuildDragDataBatch(items);

            // 批量拖拽时显示叠层缩略图 + 右上角数量徽章虚影，跟随鼠标
            if (items.Length >= 2)
            {
                var visual = BuildMultiDragGhostVisual(items, out var gw, out var gh);
                var cur = Interop.NativeMethods.CursorPhysical() ?? new Point(0, 0);
                ghost = new DragGhostWindow(visual, gw, gh, gw * 0.5, gh * 0.5, (int)Math.Round(cur.X), (int)Math.Round(cur.Y));
                ghost.ShowGhost((int)Math.Round(cur.X), (int)Math.Round(cur.Y));
            }

            void OnGiveFeedback(object s, GiveFeedbackEventArgs ev)
            {
                if (ghost is not null && Interop.NativeMethods.CursorPhysical() is { } pt)
                    ghost.UpdateAtCursor((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
                ev.UseDefaultCursors = true;
                ev.Handled = true;
            }
            void OnQueryContinue(object s, QueryContinueDragEventArgs ev)
            {
                if (ghost is not null && Interop.NativeMethods.CursorPhysical() is { } pt)
                    ghost.UpdateAtCursor((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
            }

            host.GiveFeedback += OnGiveFeedback;
            host.QueryContinueDrag += OnQueryContinue;
            try
            {
                accepted = DragDrop.DoDragDrop(host, data, DragDropEffects.Copy) != DragDropEffects.None;
            }
            finally
            {
                host.GiveFeedback -= OnGiveFeedback;
                host.QueryContinueDrag -= OnQueryContinue;
            }
        }
        catch (Exception ex)
        {
            Notify("拖出失败：" + ex.Message);
        }
        finally
        {
            ghost?.FinishAndClose(accepted);
            foreach (var l in leases) l.Dispose();
            _homeDragging = false;
            SetCardPanPaused(cardPan, false);
        }
    }

    private UIElement BuildMultiDragGhostVisual(Asset[] items, out double widthDip, out double heightDip)
    {
        widthDip = 148;
        heightDip = 104;
        var root = new Grid { Width = widthDip + 16, Height = heightDip + 16 };

        // 底层轻微叠放两层作为数量提示
        for (var layer = 2; layer >= 1; layer--)
        {
            var back = new Border
            {
                Width = widthDip,
                Height = heightDip,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(0xDC, 0xF2, 0xF4, 0xF8)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(layer * 5, layer * 4, 0, 0),
            };
            root.Children.Add(back);
        }

        // 第一张卡片缩略图封面
        var first = items[0];
        var front = new Border
        {
            Width = widthDip,
            Height = heightDip,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        if (first.IsImage)
        {
            var thumb = first.ImageAsset is { } media ? media.GetThumbnail(320, 320, PegCrop.None, "home") : first.FallbackImage;
            if (thumb is not null)
            {
                front.Child = new Image
                {
                    Source = thumb,
                    Stretch = Stretch.UniformToFill,
                    Width = widthDip,
                    Height = heightDip,
                };
            }
        }
        else
        {
            front.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xD6));
            front.Child = new TextBlock
            {
                Text = NoteTextPolicy.BuildCardPreviewText(first.Text),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(10),
                Foreground = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
            };
        }
        root.Children.Add(front);

        // 右上角数量徽章
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 2, 0),
            Child = new TextBlock
            {
                Text = items.Length.ToString(),
                Foreground = Brushes.White,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
            }
        };
        root.Children.Add(badge);

        widthDip += 16;
        heightDip += 16;
        return root;
    }

    private DataObject BuildDragDataBatch(Asset[] items)
    {
        var data = new DataObject();
        if (items.Length == 1)
        {
            var single = items[0];
            var fullImage = single.IsImage ? single.GetFullImage() : null;
            if (fullImage is not null) data.SetImage(fullImage);
            else data.SetText(single.Text ?? "");
        }

        if (!_settings.WriteTempFiles) return data;

        try
        {
            var paths = new System.Collections.Specialized.StringCollection();
            foreach (var asset in items)
            {
                var path = asset.IsImage
                    ? (asset.ImageAsset?.GetOrCreateDragFile(true) ?? (asset.GetFullImage() is { } img ? ShotDragService.WriteTemp(img) : null))
                    : ShotDragService.WriteTextTemp(asset.Text ?? "");
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
            }
            if (items.Length > 1 && paths.Count != items.Length) throw new IOException("有项目无法导出，已取消本次批量拖出");
            if (paths.Count > 0) data.SetFileDropList(paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (items.Length > 1) throw;
            Notify("无法生成临时文件，仍可拖到接收图片或文字的应用");
        }
        return data;
    }

    // ---------------- 卡片配置（长图/宽图/便笺 300ms 延迟悬停浏览 + 并发受控异步加载） ----------------

    private Action ConfigureCard(
        Grid surface,
        Border card,
        Border host,
        CheckBox check,
        Asset asset,
        int cardWidthDip,
        CancellationToken token,
        Action<IDisposable> registerPan)
    {
        var selection = (Border)surface.FindName("SelectionPill");
        var actions = (Border)surface.FindName("ActionPill");
        var label = $"{asset.Time:HH:mm:ss}  ·  {asset.Summary}";
        var infoLabel = (TextBlock)surface.FindName("InfoLabel");
        infoLabel.Text = label;
        var compactLabel = $"{asset.Time:HH:mm} · {asset.Summary}";
        surface.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) infoLabel.Text = e.NewSize.Width < 195 ? compactLabel : label;
        };
        var isEdited = asset.Entry is null;
        ((FrameworkElement)surface.FindName("EditedMark")).Visibility = isEdited ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(check, $"选择{(isEdited ? "已编辑图片" : "")} {label}");
        System.Windows.Automation.AutomationProperties.SetName(host, label);

        if (!asset.IsImage)
        {
            card.VerticalAlignment = VerticalAlignment.Top;
            surface.MinHeight = 88;
            // 保留便笺配色与字体设置，安全裁剪预览正文，溢出时底部柔和渐隐并支持 300ms 延迟悬停浏览。
            var colorKey = NotePalette.NormalizeKey(asset.Entry?.NoteColorKey);
            var scheme = NotePalette.Get(colorKey);
            host.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(scheme.BaseHex));

            var previewText = NoteTextPolicy.BuildCardPreviewText(asset.Text);
            var tb = new TextBlock
            {
                Text = previewText,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily(Sillshot.Core.Animation.PickFontFamily(
                    FontCatalog.Installed(), _settings.NoteFontFamily)),
                FontSize = Math.Clamp(_settings.NoteFontSize + 1.5, 11.5, 16),
                FontWeight = _settings.NoteBold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = _settings.NoteItalic ? FontStyles.Italic : FontStyles.Normal,
                LineHeight = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
                Margin = new Thickness(13, 37, 13, 12),
                VerticalAlignment = VerticalAlignment.Top,
            };
            var clipGrid = new Grid { ClipToBounds = true, MaxHeight = 216 };
            clipGrid.Children.Add(tb);
            host.Child = clipGrid;

            HomeNotePanController? notePan = null;
            tb.SizeChanged += (_, _) =>
            {
                if (token.IsCancellationRequested) return;
                var overflow = Math.Max(0, tb.ActualHeight - 164);
                if (overflow > 6)
                {
                    clipGrid.OpacityMask = LongCardFadeMask;
                    if (notePan is null)
                    {
                        notePan = new HomeNotePanController(tb, overflow);
                        registerPan(notePan);
                    }
                    else notePan.SetOverflow(overflow);
                }
                else
                {
                    clipGrid.OpacityMask = null;
                }
            };
            host.MouseMove += (_, e) =>
            {
                if (notePan is null || _batchSelectMode || _homeDragging || _homeContextMenuOpen) return;
                var h = Math.Max(1, host.ActualHeight);
                notePan.Move(e.GetPosition(host).Y / h);
            };
            host.MouseLeave += (_, _) => notePan?.Leave();
        }

        static void Reveal(Border pill, bool visible)
        {
            pill.Opacity = visible ? 1 : 0;
            pill.IsHitTestVisible = visible;
        }
        bool hovering = false;
        void UpdatePills()
        {
            bool showHover = hovering || (card.IsKeyboardFocusWithin && InputManager.Current.MostRecentInputDevice is KeyboardDevice);
            // 进入多选模式后隐藏卡片悬浮操作栏避免误触，同时保持复选框可见
            Reveal(actions, showHover && !_batchSelectMode);
            Reveal(selection, showHover || _batchSelectMode || check.IsChecked == true);
        }
        card.MouseEnter += (_, _) => { hovering = true; UpdatePills(); };
        card.MouseLeave += (_, _) => { hovering = false; UpdatePills(); };
        card.IsKeyboardFocusWithinChanged += (_, _) => UpdatePills();
        card.PreviewKeyDown += (_, _) => UpdatePills();
        check.Checked += (_, _) => UpdatePills();
        check.Unchecked += (_, _) => UpdatePills();
        UpdatePills();

        if (asset.IsImage)
        {
            LoadCardThumbnailAsync(host, asset, cardWidthDip, token, registerPan);
        }

        return UpdatePills;
    }

    private async void LoadCardThumbnailAsync(
        Border host,
        Asset asset,
        int cardWidthDip,
        CancellationToken token,
        Action<IDisposable> registerPan)
    {
        var maxPx = Math.Max(240, cardWidthDip * 2);
        var cropHint = asset.PixelHeight > 2L * Math.Max(1, asset.PixelWidth)
            ? PegCrop.Tall
            : asset.PixelWidth > 3L * Math.Max(1, asset.PixelHeight)
                ? PegCrop.Wide
                : PegCrop.None;

        BitmapSource? thumb = asset.ImageAsset?.TryGetCachedThumbnail(maxPx, maxPx, cropHint, "home") ?? asset.FallbackImage;
        if (thumb is null && asset.ImageAsset is not null)
        {
            bool entered = false;
            try
            {
                await _thumbConcurrency.WaitAsync(token);
                entered = true;
                thumb = await asset.ImageAsset.GetThumbnailAsync(maxPx, maxPx, cropHint, "home", token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Sillshot.Diagnostics.Log.Error($"缩略图加载失败 id={asset.Id}", ex); return; }
            finally { if (entered) _thumbConcurrency.Release(); }
        }

        if (token.IsCancellationRequested || thumb is null) return;

        var ratio = asset.PixelHeight / (double)Math.Max(1, asset.PixelWidth);
        var isTall = ratio > 1.85;
        var isWide = asset.PixelWidth > 2.6 * Math.Max(1, asset.PixelHeight);

        if (isTall || isWide)
        {
            // 保留主页瀑布流卡片自身比例，复用 PegThumbnail 缩短光标行程算法实现 300ms 延迟悬停浏览
            var cardW = host.ActualWidth > 20 ? host.ActualWidth : cardWidthDip;
            var cardH = Math.Clamp(Math.Round(cardW * ratio), 88, 320);
            var layout = new PegThumbnail(
                isTall ? PegCrop.Tall : PegCrop.Wide,
                cardW,
                cardH,
                isTall
                    ? Math.Clamp((cardH / Math.Max(1, cardW)) / Math.Max(0.1, ratio), 0.08, 0.92)
                    : Math.Clamp((cardW / Math.Max(1, cardH)) / Math.Max(0.1, asset.PixelWidth / (double)Math.Max(1, asset.PixelHeight)), 0.08, 0.92));

            var pan = new HomeImagePanController(host, thumb, layout, asset.ImageAsset);
            registerPan(pan);
            host.MouseMove += (_, e) =>
            {
                if (_batchSelectMode || _homeDragging || _homeContextMenuOpen) return;
                pan.Move(e.GetPosition(host));
            };
            host.MouseLeave += (_, _) => pan.Leave();
            return;
        }

        var brush = new ImageBrush(thumb)
        {
            Stretch = Stretch.Uniform,
            AlignmentY = AlignmentY.Center,
        };
        if (thumb.IsFrozen) brush.Freeze();
        host.Background = brush;
        host.OpacityMask = null;
        RenderOptions.SetBitmapScalingMode(host, BitmapScalingMode.HighQuality);
    }

    private static bool IsTextInputFocused()
    {
        var focused = Keyboard.FocusedElement as DependencyObject;
        return focused is System.Windows.Controls.Primitives.TextBoxBase
            or PasswordBox
            or ComboBox
            or ComboBoxItem;
    }

    private void TryHandleHomeSpacePreview(KeyEventArgs e)
    {
        if (_currentPage != "history" || LibraryOptions.Visibility == Visibility.Visible) return;

        var selectedOrdered = _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).Select(r => r.Id).ToList();
        var focusOrSingle = _singleSelectedId ?? _focusedAssetId;
        var (targetId, _) = Sillshot.Core.QuickPreview.QuickPreviewTriggerPolicy.ResolveTarget(
            _hoveredAssetId, focusOrSingle, selectedOrdered, _anchor);

        var ctx = new Sillshot.Core.QuickPreview.QuickPreviewTriggerContext(
            IsRepeat: e.IsRepeat,
            HasModifiers: Keyboard.Modifiers != ModifierKeys.None,
            IsTextInputFocused: IsTextInputFocused(),
            IsEditingNote: false,
            IsEditorTextToolActive: false,
            IsHotkeyRecording: false,
            IsCaptureOverlayActive: false,
            IsScrollCaptureActive: false,
            IsDragging: _homeDragging,
            IsContextMenuOpen: _homeContextMenuOpen,
            HasValidTarget: targetId is not null,
            IsPreviewOpen: Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsOpen);

        var action = Sillshot.Core.QuickPreview.QuickPreviewTriggerPolicy.EvaluateSpace(ctx);
        if (action == Sillshot.Core.QuickPreview.SpacePreviewAction.Ignore) return;

        e.Handled = true;
        if (action == Sillshot.Core.QuickPreview.SpacePreviewAction.Close)
        {
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.Close();
            return;
        }

        if (targetId is { } tid)
            OpenHomeQuickPreview(tid);
    }

    private async void TryCopyCurrentHomeAsset(KeyEventArgs e)
    {
        var selectedOrdered = _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).Select(r => r.Id).ToList();
        var focusOrSingle = _singleSelectedId ?? _focusedAssetId;
        var (targetId, _) = Sillshot.Core.QuickPreview.QuickPreviewTriggerPolicy.ResolveTarget(
            _hoveredAssetId, focusOrSingle, selectedOrdered, _anchor);
        if (targetId is not { } tid) return;
        var asset = _visibleHistoryRows.FirstOrDefault(r => r.Id == tid);
        if (asset is null) return;

        e.Handled = true;
        using var lease = asset.ImageAsset?.AcquireUsageLock();
        var full = asset.ImageAsset is not null ? await asset.ImageAsset.GetFullImageAsync() : asset.FallbackImage;
        Notify(AssetViewer.Copy(full, asset.Text) ? "已复制到剪贴板" : "复制失败，请稍后重试");
    }

    private void OpenHomeQuickPreview(
        Guid initialId,
        Sillshot.Core.QuickPreview.PreviewInitialMode initialMode = Sillshot.Core.QuickPreview.PreviewInitialMode.Preview)
    {
        if (_visibleHistoryRows.Count == 0 || Sillshot.UI.QuickPreview.QuickPreviewService.Shared.IsModalBusy)
            return;

        SaveScrollAnchorForCurrentTab();
        var selectedOrdered = _visibleHistoryRows.Where(r => _picked.Contains(r.Id)).Select(r => r.Id).ToList();
        bool restrictToSelection = _batchSelectMode && selectedOrdered.Count >= 2 && _picked.Contains(initialId);

        IEnumerable<Asset> source = restrictToSelection
            ? _visibleHistoryRows.Where(r => _picked.Contains(r.Id))
            : _visibleHistoryRows;

        var items = source.Select(BuildHomePreviewItem).ToList();
        if (items.Count == 0) return;

        var nav = new Sillshot.Core.QuickPreview.PreviewNavigationContext(
            items,
            initialId,
            Sillshot.Core.QuickPreview.PreviewSourceKind.HomeLibrary,
            stackGroupId: null,
            isMultiSelectionScope: restrictToSelection,
            preservedSelection: selectedOrdered);

        var (workPx, scale) = ScreenWorkArea.GetPhysicalWorkArea(this);
        if (initialMode == Sillshot.Core.QuickPreview.PreviewInitialMode.Preview)
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.Open(nav, workPx, scale, Sillshot.Core.QuickPreview.PreviewInitialMode.Preview);
        else
            Sillshot.UI.QuickPreview.QuickPreviewService.Shared.Open(nav, workPx, scale, initialMode);
    }

    private Sillshot.Core.QuickPreview.PreviewItem BuildHomePreviewItem(Asset x)
    {
        if (!x.IsImage)
        {
            var entryId = x.Id;
            return new Sillshot.Core.QuickPreview.PreviewItem
            {
                Id = entryId,
                Kind = Sillshot.Core.QuickPreview.PreviewContentKind.Note,
                CreatedAt = x.Time,
                Text = x.Text ?? string.Empty,
                NoteColorKey = x.Entry?.NoteColorKey,
                SaveNoteAsync = newText =>
                {
                    var current = _history.Entries.FirstOrDefault(e => e.Id == entryId && e.Kind == HistoryKind.Text);
                    if (current is null)
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("当前文字记录已不存在"));

                    if (!_history.UpdateText(entryId, newText))
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("保存文字失败"));

                    if (current.LinkedShotId is { } sid)
                        SyncLinkedShotText?.Invoke(sid, newText);

                    var updatedAsset = new Asset(current.Id, current.CreatedAt, null, null, 0, 0, current, null);
                    return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(BuildHomePreviewItem(updatedAsset)));
                },
            };
        }

        var isEditedRecord = x.Entry is null;
        var itemId = x.Id;
        var origHistoryId = x.Original;
        var origAsset = isEditedRecord
            ? _history.Entries.FirstOrDefault(h => h.Id == x.Original)?.Asset
            : x.ImageAsset;

        return new Sillshot.Core.QuickPreview.PreviewItem
        {
            Id = itemId,
            Kind = Sillshot.Core.QuickPreview.PreviewItem.ClassifyImageKind(x.PixelWidth, x.PixelHeight),
            CreatedAt = x.Time,
            PixelWidth = x.PixelWidth,
            PixelHeight = x.PixelHeight,
            ImageAsset = x.ImageAsset,
            FallbackImage = x.FallbackImage,
            OriginalAsset = origAsset,
            IsEdited = isEditedRecord,
            SaveImageAsync = baked =>
            {
                if (isEditedRecord)
                {
                    if (!_editedStore.ReplaceImage(itemId, baked))
                        return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Fail("原已编辑记录已不存在"));

                    var refreshed = _editedStore.Entries.FirstOrDefault(e => e.Id == itemId);
                    _assets?.OnEditorClosed();
                    var updated = refreshed is not null
                        ? BuildHomePreviewItem(new Asset(refreshed.Id, refreshed.EditedAt, refreshed.Asset, refreshed.Asset is null ? refreshed.GetFullImage() : null, refreshed.PixelWidth, refreshed.PixelHeight, null, refreshed.SourceHistoryId))
                        : new Sillshot.Core.QuickPreview.PreviewItem
                        {
                            Id = itemId,
                            Kind = Sillshot.Core.QuickPreview.PreviewItem.ClassifyImageKind(baked.PixelWidth, baked.PixelHeight),
                            CreatedAt = x.Time,
                            PixelWidth = baked.PixelWidth,
                            PixelHeight = baked.PixelHeight,
                            FallbackImage = baked,
                            OriginalAsset = origAsset,
                            IsEdited = true,
                        };
                    return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(updated));
                }

                var created = _editedStore.Add(baked, origHistoryId);
                _assets?.OnEditorClosed();
                Notify("已保存到「已编辑」");
                var createdAsset = new Asset(created.Id, created.EditedAt, created.Asset, created.Asset is null ? created.GetFullImage() : null, created.PixelWidth, created.PixelHeight, null, created.SourceHistoryId);
                var updatedFromHistory = BuildHomePreviewItem(createdAsset);
                return Task.FromResult(Sillshot.Core.QuickPreview.PreviewSaveResult.Ok(
                    new Sillshot.Core.QuickPreview.PreviewItem
                    {
                        Id = itemId,
                        Kind = updatedFromHistory.Kind,
                        CreatedAt = x.Time,
                        PixelWidth = baked.PixelWidth,
                        PixelHeight = baked.PixelHeight,
                        ImageAsset = created.Asset,
                        FallbackImage = created.Asset is null ? baked : null,
                        OriginalAsset = origAsset,
                        IsEdited = true,
                        SaveImageAsync = updatedFromHistory.SaveImageAsync,
                    }));
            },
        };
    }

    private void RemoveWithUndo(Asset[] items)
    {
        if (items.Length == 0) return;

        SaveScrollAnchorForCurrentTab();
        var histIds = items.Where(x => x.Entry is not null).Select(x => x.Id).ToList();
        var editIds = items.Where(x => x.Entry is null).Select(x => x.Id).ToList();

        _batch = true;
        HistoryUndoBatch? batch = null;
        try
        {
            var removedHist = _history.RemoveBatchForUndo(histIds);
            var removedEdit = _editedStore.RemoveBatchForUndo(editIds);
            if (removedHist.Count + removedEdit.Count > 0)
            {
                batch = new HistoryUndoBatch(removedHist, removedEdit, DateTime.UtcNow);
                _undoStack.Push(batch);
                _undoExpiry.Start();
            }
            foreach (var x in items)
                Sillshot.UI.QuickPreview.QuickPreviewService.Shared.NotifyItemRemoved(x.Id);
        }
        finally
        {
            _batch = false;
            ClearHomeSelectionState();
            RefreshHistory(animateFlip: true, restoreAnchor: true);
        }

        if (batch is not null)
            ShowUndoToast(batch.TotalCount);
    }

    private async void ExportMany(Asset[] items)
    {
        var dialog = new OpenFolderDialog { Title = "选择保存位置" };
        if (dialog.ShowDialog(this) != true) return;
        int n = 0;
        try
        {
            foreach (var x in items)
            {
                using var lease = x.ImageAsset?.AcquireUsageLock();
                var baseName = System.IO.Path.GetFileNameWithoutExtension(x.Filename);
                var ext = System.IO.Path.GetExtension(x.Filename);
                var path = StackExpandLayout.BuildUniqueFilePath(dialog.FolderName, baseName, ext, File.Exists);
                var image = x.ImageAsset == null ? x.FallbackImage : await x.ImageAsset.GetFullImageAsync();
                if (x.IsImage && image == null) throw new IOException("原图无法读取");
                await Task.Run(() => AssetViewer.Write(path, image, x.Text, false));
                n++;
            }
            Notify($"已保存 {n} 条内容");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"已保存 {n}/{items.Length} 条。未覆盖已有文件。\n{ex.Message}", "保存中止");
        }
    }
}
