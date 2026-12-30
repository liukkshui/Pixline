using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Sillshot.Core;
using Sillshot.Services;

namespace Sillshot.UI;

public partial class HomeWindow
{
    internal Action? QuickCapture;
    internal Action<Action>? QuickScrollCapture;
    internal Func<BitmapSource?, string?, bool>? Rehang;
    internal Func<Sillshot.Core.Storage.ImageAssetHandle?, BitmapSource?, string?, bool>? RehangAsset;
    private readonly HashSet<Guid> _picked = new();
    private Guid? _anchor;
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
        public string Summary => !IsImage ? $"{Text?.Length} 字" : $"{PixelWidth}×{PixelHeight}";
        public string Filename => $"轻幕-{Time:yyyyMMdd-HHmmss}.{(!IsImage ? "txt" : "png")}";
        public BitmapSource? GetFullImage() => ImageAsset is not null ? ImageAsset.GetFullImage() : FallbackImage;
    }
    internal void OpenLibrary(bool edited)
    {
        NavHistory.IsChecked = true;
        (edited ? FilterEdited : FilterAll).IsChecked = true;
        HistoryScroll.ScrollToTop();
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
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            return;
        }
        if (QuickCapture is null) return;
        Hide();
        Dispatcher.InvokeAsync(() => { try { QuickCapture(); } finally { if (!_forceQuit) Show(); } }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
    private static readonly int[] ThumbnailWidths = { 160, 205, 300 };
    private RadioButton[] _sizeOptions = [];

    private void InitializeLibraryOptions()
    {
        HistoryScroll.ScrollChanged += (_, _) => UpdateViewport();
        HistoryScroll.SizeChanged += (_, _) => UpdateViewport();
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
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || LibraryOptions.Visibility != Visibility.Visible) return;
            CloseLibraryOptions();
            MoreLibrary.Focus();
            e.Handled = true;
        };
        Deactivated += (_, _) => CloseLibraryOptions();
        PageHistory.IsVisibleChanged += (_, _) => { if (!PageHistory.IsVisible) CloseLibraryOptions(); };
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
            LibraryOptions.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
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
        HistoryScroll.ScrollToTop();
        RefreshHistory();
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
        foreach (var group in HistoryPanel.Children.OfType<MasonryPanel>())
            group.MinColumnWidth = ThumbnailWidths[index];
        RefreshHistory(animateFlip: true);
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

    private static double EstimateTextCardHeight(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 96;
        var lines = text.Split('\n').Sum(line => Math.Max(1, (int)Math.Ceiling(line.Length / 18.0)));
        return Math.Clamp(44 + lines * 20, 88, 220);
    }

    private Button ActionButton(string label, Action action, string? tip = null)
    {
        var b = new Button { Content = label, Style = (Style)FindResource("AppleGhostButton"), Foreground = (Brush)FindResource("TextPrimaryBrush"), Padding = new Thickness(6,0,6,0), Height = 28, ToolTip = tip ?? label };
        b.Click += (_, _) => action();
        return b;
    }
    private readonly System.Windows.Threading.DispatcherTimer _notice = new() { Interval = TimeSpan.FromSeconds(2) };
    private void Notify(string text)
    {
        NoticeText.Text = text; Notice.Visibility = Visibility.Visible;
        _notice.Stop(); _notice.Tick -= DismissNotice; _notice.Tick += DismissNotice; _notice.Start();
    }
    private void DismissNotice(object? sender, EventArgs e) { _notice.Stop(); Notice.Visibility = Visibility.Collapsed; }
    private double _savedHistoryOffset;
    private void OnLibraryChanged(object? sender,EventArgs args) => RefreshHistory();

    private readonly List<(Border Slot, Action<bool> Show)> _viewport = new();

    private void UpdateViewport()
    {
        if (!HistoryScroll.IsVisible || HistoryScroll.ActualHeight <= 0) return;
        foreach (var (slot, show) in _viewport)
        {
            if (!slot.IsLoaded || !slot.IsArrangeValid) continue;
            var top = slot.TranslatePoint(new Point(), HistoryScroll).Y;
            show(top < HistoryScroll.ActualHeight + 260 && top + slot.ActualHeight > -260);
        }
    }

    private void DropViewport()
    {
        foreach (var item in _viewport) item.Show(false);
        _viewport.Clear();
    }

    private void ReleaseHistoryCards()
    {
        CancelCopy();
        // Both card and batch-action handlers close over the list of assets.
        DropViewport();
        HistoryActions.Children.Clear();
        HistoryPanel.Children.Clear();
        _assets?.OnHomeHidden();
    }

    private bool _batch;
    private void RefreshHistory() => RefreshHistory(animateFlip: false);

    private void RefreshHistory(bool animateFlip)
    {
        if (_batch || !IsVisible || _currentPage != "history") return;
        var panel = HistoryPanel;
        var savedOffset = HistoryScroll.VerticalOffset;
        var prevPositions = new Dictionary<Guid, Point>();
        var groupIndexCapture = 0;
        var prevByGroup = new Dictionary<bool, Dictionary<Guid, Point>>();
        if (animateFlip)
        {
            // 按组记录旧位置，便于 FLIP 动画只滑移同组内发生位移的卡片。
            bool? curGroup = null;
            foreach (var child in panel.Children)
            {
                if (child is TextBlock tb) curGroup = tb.Text == "今天";
                else if (child is MasonryPanel mp && curGroup is { } key)
                {
                    var captured = mp.CapturePositions();
                    prevByGroup[key] = captured;
                    foreach (var kv in captured) prevPositions[kv.Key] = kv.Value;
                    groupIndexCapture++;
                }
            }
        }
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
        all = _settings.HistoryOldestFirst ? all.OrderBy(x=>x.Time) : all.OrderByDescending(x=>x.Time);
        var rows = all.ToList();
        _picked.IntersectWith(rows.Select(x=>x.Id));
        var empty = HistoryEmpty;
        empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        DropViewport();
        var actions = HistoryActions;
        panel.Children.Clear();
        var controls = new List<(Guid id, CheckBox box, Border card)>();
        bool updating = false;
        void Update()
        {
            updating = true;
            foreach (var (id,box,card) in controls)
            {
                box.IsChecked = _picked.Contains(id);
                if (box.IsChecked == true) card.SetResourceReference(Border.BorderBrushProperty,"AccentBrush");
                else card.ClearValue(Border.BorderBrushProperty);
            }
            var chosen = rows.Where(x=>_picked.Contains(x.Id)).ToArray();
            HistoryCountText.Text = $"本次会话 · {rows.Count} 条记录" + (chosen.Length > 0 ? $" · 已选 {chosen.Length} 条" : "");
            actions.Children.Clear();
            if (rows.Count > 0) actions.Children.Add(ActionButton(chosen.Length == rows.Count ? "取消全选" : "全选", () => {
                foreach(var x in rows) { if(chosen.Length == rows.Count) _picked.Remove(x.Id); else _picked.Add(x.Id); } Update(); }));
            if (chosen.Length > 0)
            {
                actions.Children.Add(ActionButton("批量保存",()=>ExportMany(chosen)));
                actions.Children.Add(ActionButton("移除所选",()=>Remove(chosen)));
            }
            updating = false;
        }
        void Select(Asset x, bool on)
        {
            if (updating) return;
            var start = rows.FindIndex(r=>r.Id==_anchor); var end = rows.IndexOf(x);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && start >= 0)
                for(int i=Math.Min(start,end); i<=Math.Max(start,end); i++) _picked.Add(rows[i].Id);
            else if(on) _picked.Add(x.Id); else _picked.Remove(x.Id);
            _anchor=x.Id; Update();
        }
        MasonryPanel? group = null;
        var createdGroups = new List<(bool IsToday, MasonryPanel Panel)>();
        bool? todayGroup = null;
        var today = DateTime.Today;
        foreach (var x in rows)
        {
            bool isToday = x.Time.Date == today;
            if (todayGroup != isToday)
            {
                todayGroup = isToday;
                panel.Children.Add(new TextBlock { Text = isToday ? "今天" : "更早", FontWeight=FontWeights.SemiBold, FontSize=15, Margin=new Thickness(0,10,0,10) });
                group = new MasonryPanel { MinColumnWidth = ThumbnailWidths[_settings.HistoryThumbnailSize], Spacing = MasonryLayout.DefaultSpacing };
                panel.Children.Add(group);
                createdGroups.Add((isToday, group));
            }
            // Keep only a measured slot outside the viewport. Realized cards own their handlers.
            var slot = new Border { Tag = x.Id };
            group!.Children.Add(slot);
            CancellationTokenSource? work = null;
            void Show(bool visible)
            {
                if (visible == (work != null)) return;
                if (!visible)
                {
                    work!.Cancel();
                    work.Dispose();
                    work = null;
                    if (slot.Child is Border old) controls.RemoveAll(c => ReferenceEquals(c.card, old));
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
            _viewport.Add((slot, Show));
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
                ConfigureCard(surface, card, host, check, x, ThumbnailWidths[_settings.HistoryThumbnailSize], token);
                check.Click += (_, _) => Select(x, check.IsChecked == true);
                controls.Add((x.Id, check, card));
                void Preview()
                {
                    if (x.ImageAsset is not null)
                    {
                        var origAsset = x.Entry is null
                            ? _history.Entries.FirstOrDefault(h => h.Id == x.Original)?.Asset
                            : null;
                        AssetViewer.Open(x.ImageAsset, x.Text, origAsset, this);
                    }
                    else
                    {
                        var origImg = x.Entry is null
                            ? _history.Entries.FirstOrDefault(h => h.Id == x.Original)?.GetFullImage()
                            : null;
                        AssetViewer.Open(x.GetFullImage(), x.Text, origImg, this);
                    }
                }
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
                async void Edit()
                {
                    if (!x.IsImage) { EditHistoryText(x.Entry!); return; }
                    var lease = x.ImageAsset?.AcquireUsageLock();
                    var full = await ReadAsync();
                    if (full is null) { lease?.Dispose(); Notify("原图不可用"); return; }
                    try
                    {
                        new Editor.EditorOverlay(full).ShowNonModal(result =>
                        {
                            try
                            {
                                if (result is null) return;
                                _editedStore.Add(result, x.Original);
                                OpenLibrary(true);
                                Notify("已保存到「已编辑」");
                            }
                            finally
                            {
                                lease?.Dispose();
                                _assets?.OnEditorClosed();
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        lease?.Dispose();
                        Notify("无法打开编辑器：" + ex.Message);
                    }
                }
                async void Save()
                {
                    using var lease = x.ImageAsset?.AcquireUsageLock();
                    AssetViewer.Save(this, await ReadAsync(), x.Text, x.Filename);
                }
                var menu = new ContextMenu();
                card.ContextMenu = menu;
                card.ContextMenuOpening += (_,_) =>
                {
                    if (menu.Items.Count != 0) return;
                    void Item(string title, Action action) { var m=new MenuItem{Header=title}; m.Click+=(_,_)=>action();menu.Items.Add(m); }
                    Item("预览",Preview); Item("复制",Copy); Item("编辑",Edit); Item("另存为…",Save); Item("重新挂绳",Hang);
                    menu.Items.Add(new Separator()); Item("移除",()=>Remove(new[]{x}));
                };
                ((Button)surface.FindName("CopyRecord")).Click += (_, _) => Copy();
                ((Button)surface.FindName("EditRecord")).Click += (_, _) => Edit();
                ((Button)surface.FindName("SaveRecord")).Click += (_, _) => Save();
                Point? down=null;
                host.MouseLeftButtonDown+=(_,e)=>{
                    if((Keyboard.Modifiers & (ModifierKeys.Control|ModifierKeys.Shift))!=0) { CancelCopy(); Select(x,!_picked.Contains(x.Id)); }
                    else if(e.ClickCount==2) { CancelCopy(); if(!x.IsImage) Edit(); else Preview(); }
                    else { down=e.GetPosition(host);host.CaptureMouse(); } e.Handled=true;
                };
                host.LostMouseCapture+=(_,_)=>down=null;
                host.MouseLeftButtonUp+=(_,e)=>{ if(down==null)return; down=null;host.ReleaseMouseCapture(); if(host.IsMouseOver) QueueCopy(Copy); };
                host.MouseMove+=(_,e)=>{
                    if(down is not Point start || e.LeftButton!=MouseButtonState.Pressed)return;
                    var d=e.GetPosition(host)-start;
                    if(Math.Abs(d.X)<SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y)<SystemParameters.MinimumVerticalDragDistance)return;
                    down=null;host.ReleaseMouseCapture();CancelCopy();
                    using var lease = x.ImageAsset?.AcquireUsageLock();
                    try { DragDrop.DoDragDrop(host, BuildDragData(x), DragDropEffects.Copy); }
                    catch (Exception ex) { Notify("拖出失败：" + ex.Message); }
                };
                check.IsChecked = _picked.Contains(x.Id);
                if (check.IsChecked == true) card.SetResourceReference(Border.BorderBrushProperty,"AccentBrush");
                slot.Child = card;
            }
        }
        Dispatcher.InvokeAsync(() =>
        {
            if (savedOffset > 20 && HistoryScroll.IsVisible)
            {
                HistoryScroll.ScrollToVerticalOffset(Math.Min(savedOffset, HistoryScroll.ScrollableHeight));
            }
            UpdateViewport();
            if (animateFlip && prevPositions.Count > 0)
            {
                var vh = HistoryScroll.ActualHeight > 0 ? HistoryScroll.ActualHeight : 800;
                foreach (var (isToday, mp) in createdGroups)
                {
                    if (!prevByGroup.TryGetValue(isToday, out var oldMap) || oldMap.Count == 0) continue;
                    var groupTop = mp.TranslatePoint(new Point(), HistoryScroll).Y;
                    mp.AnimateFlip(oldMap, -groupTop, vh - groupTop, allowAnimation: true);
                }
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        Update();
    }

    private DataObject BuildDragData(Asset asset)
    {
        var data = new DataObject();
        var fullImage = asset.IsImage ? asset.GetFullImage() : null;
        if (fullImage is not null) data.SetImage(fullImage);
        else data.SetText(asset.Text ?? "");
        if (!_settings.WriteTempFiles) return data;

        try
        {
            var path = asset.IsImage
                ? (asset.ImageAsset?.GetOrCreateDragFile(true) ?? (fullImage is not null ? ShotDragService.WriteTemp(fullImage) : null))
                : ShotDragService.WriteTextTemp(asset.Text ?? "");
            if (!string.IsNullOrEmpty(path))
                data.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify("无法生成临时文件，仍可拖到接收图片或文字的应用");
        }
        return data;
    }

    private static async void ConfigureCard(Grid surface, Border card, Border host, CheckBox check, Asset asset, int cardWidthDip, CancellationToken token)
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
            host.Child = new TextBlock
            {
                Text = asset.Text, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 13, LineHeight = 20, MaxHeight = 172, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(13, 37, 13, 12)
            };
        }

        if (!asset.IsImage)
        {
            card.VerticalAlignment = VerticalAlignment.Top;
            surface.MinHeight = 88;
        }
        // Keep controls in the tab order, but never intercept clicks while invisible.
        static void Reveal(Border pill, bool visible)
        {
            pill.Opacity = visible ? 1 : 0;
            pill.IsHitTestVisible = visible;
        }
        bool hovering = false;
        void UpdatePills()
        {
            bool show = hovering || (card.IsKeyboardFocusWithin && InputManager.Current.MostRecentInputDevice is KeyboardDevice);
            Reveal(actions, show);
            Reveal(selection, show || check.IsChecked == true);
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
            var maxPx = Math.Max(240, cardWidthDip * 2);
            var cropHint = asset.PixelHeight > 2L * Math.Max(1, asset.PixelWidth)
                ? PegCrop.Tall
                : asset.PixelWidth > 3L * Math.Max(1, asset.PixelHeight)
                    ? PegCrop.Wide
                    : PegCrop.None;
            BitmapSource? thumb;
            try { thumb = asset.ImageAsset is not null
                ? await asset.ImageAsset.GetThumbnailAsync(maxPx, maxPx, cropHint, "home", token)
                : asset.FallbackImage; }
            catch (OperationCanceledException) { return; }
            if (token.IsCancellationRequested) return;
            if (thumb is not null)
            {
                var ratio = asset.PixelHeight / (double)Math.Max(1, asset.PixelWidth);
                var isTall = ratio > 1.85;
                var brush = new ImageBrush(thumb)
                {
                    Stretch = cropHint == PegCrop.None && !isTall ? Stretch.Uniform : Stretch.UniformToFill,
                    AlignmentY = isTall ? AlignmentY.Top : AlignmentY.Center,
                };
                if (thumb.IsFrozen) brush.Freeze();
                host.Background = brush;
                host.OpacityMask = isTall ? LongCardFadeMask : null;
                RenderOptions.SetBitmapScalingMode(host, BitmapScalingMode.HighQuality);
            }
        }
    }

    private System.Windows.Threading.DispatcherTimer? _copyDelay;
    private void CancelCopy() { _copyDelay?.Stop(); _copyDelay=null; }
    private void QueueCopy(Action copy)
    {
        CancelCopy(); _copyDelay=new() { Interval=TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime) };
        _copyDelay.Tick+=(_,_)=>{CancelCopy(); if(IsVisible && IsActive) copy();}; _copyDelay.Start();
    }
    private void Remove(Asset[] items)
    {
        if(MessageBox.Show(this,$"从本次会话永久移除 {items.Length} 条内容？此操作无法撤销。","移除内容",MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel)!=MessageBoxResult.OK)return;
        _batch=true;
        try { foreach(var x in items) { if(x.Entry is null)_editedStore.Remove(x.Id);else _history.Remove(x.Id); } }
        finally { _batch=false; RefreshHistory(animateFlip: true); }
    }
    private async void ExportMany(Asset[] items)
    {
        var dialog = new OpenFolderDialog { Title="选择保存位置" };
        if(dialog.ShowDialog(this)!=true)return;
        int n=0;
        try
        {
            foreach (var x in items)
            {
                using var lease = x.ImageAsset?.AcquireUsageLock();
                var path = Path.Combine(dialog.FolderName, $"{x.Id:N}-{x.Filename}");
                var image = x.ImageAsset == null ? x.FallbackImage : await x.ImageAsset.GetFullImageAsync();
                if (x.IsImage && image == null) throw new IOException("原图无法读取");
                await Task.Run(() => AssetViewer.Write(path, image, x.Text, false));
                n++;
            }
            Notify($"已保存 {n} 条内容");
        }
        catch(Exception ex){MessageBox.Show(this,$"已保存 {n}/{items.Length} 条。未覆盖已有文件。\n{ex.Message}","保存中止");}
    }
}
