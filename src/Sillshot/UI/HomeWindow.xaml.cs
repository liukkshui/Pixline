using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Services;

namespace Sillshot.UI;

/// <summary>
/// 首页（v1.0）：程序的主界面。
///
/// 设计目标（来自用户需求）：
/// - 左侧四个导航：历史记录 / 使用指南 / 已编辑照片 / 设置
/// - 历史记录带筛选（全部 / 只看图片 / 只看文字），**只放原图**，不含编辑成品
/// - 已编辑照片只放编辑成品，与历史记录是两份独立清单
/// - 两者都只在内存里，关机重启清空
/// - 设置页底部居中显示版本号
///
/// 关闭行为由设置决定（<see cref="AppSettings.CloseAction"/>）：
/// ask = 每次弹窗问，可勾「下次不再提示」；否则直接按配置执行。
/// </summary>
public partial class HomeWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsPanel _settingsPanel;
    private readonly HistoryStore _history;
    private readonly EditedStore _editedStore;

    /// <summary>保存设置后由宿主回调：落盘 + 应用新配置（重绑热键、改队列上限等）。</summary>
    private readonly Action<AppSettings>? _onSettingsSaved;

    /// <summary>关闭时是否需要走「询问/执行动作」流程（避免程序退出时重复弹窗）。</summary>
    private bool _forceQuit;

    /// <summary>当前选中的导航页（用于「切回时刷新」）。</summary>
    private string _currentPage = "history";

    public HomeWindow(
        AppSettings settings,
        HistoryStore history,
        EditedStore editedStore,
        Func<AppSettings, bool> applyHotkeys,
        Func<string, bool>? probeAvailable = null,
        Func<Action>? suspendHotkeys = null,
        Action<AppSettings>? onSettingsSaved = null)
    {
        InitializeComponent();

        _settings = settings;
        _history = history;
        _editedStore = editedStore;
        _onSettingsSaved = onSettingsSaved;

        // 设置面板复用原窗口的全部校验与回滚逻辑
        _settingsPanel = new SettingsPanel(settings, applyHotkeys, probeAvailable, suspendHotkeys);
        _settingsPanel.SaveRequested += OnSettingsSaved;
        // v1.2.3：自动保存——面板任何设置项改动即触发保存（替代已移除的「保存设置」按钮）。
        _settingsPanel.SettingChanged += OnSettingAutoSave;
        SettingsHost.Children.Add(_settingsPanel);

        // 版本号放底部居中（用户要求）。取程序集版本，避免手写不一致。
        VersionText.Text = BuildVersionText();

        // 热键提示按当前设置填，改设置后重开首页才会更新——够用，且避免监听复杂度
        GuideHotkeys.Text =
            $"截图：{settings.HotkeyCapture}　　显示/隐藏绳子：{settings.HotkeyToggleLine}　　" +
            $"长截图：{settings.HotkeyScrollCapture}";

        _history.Changed += (_, _) => RefreshHistory();
        _editedStore.Changed += (_, _) => RefreshEdited();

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

        RefreshHistory();
        RefreshEdited();

        // 关闭前先问（或在配置为直接退出时直接走）
        Closing += OnClosing;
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
                return $"窗拍 v{fv.Version}";
            }

            var v = asm.GetName().Version;
            return v is null ? "窗拍" : $"窗拍 v{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return "窗拍";
        }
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

    /// <summary>把四个导航项里除了 <paramref name="active"/> 之外的都取消选中。</summary>
    private void SyncNavSelection(RadioButton active)
    {
        foreach (var nav in new[] { NavHistory, NavGuide, NavEdited, NavSettings })
        {
            if (nav is null || ReferenceEquals(nav, active)) continue;
            if (nav.IsChecked == true) nav.IsChecked = false;
        }
    }

    /// <summary>
    /// 切换显示的页（v1.0）。从导航按钮事件和构造末尾各调一次。
    ///
    /// 单独抽出来的理由：构造时控件还没全部就绪，不能靠 RadioButton 的
    /// Checked 事件驱动首次显示——那道时序坑已经踩过一次（NullReferenceException）。
    /// </summary>
    private void ShowPage(string page)
    {
        _currentPage = page;

        PageHistory.Visibility = page == "history" ? Visibility.Visible : Visibility.Collapsed;
        PageGuide.Visibility = page == "guide" ? Visibility.Visible : Visibility.Collapsed;
        PageEdited.Visibility = page == "edited" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        // 记住选择：窗口隐藏再显示时（收起到托盘后回来）要回到原来那页
        if (page == "history") HistoryPageSeen = true;

        // 切回列表页时刷新：数据可能在别的页面期间变过（比如刚编辑完一张图）
        if (page == "history") RefreshHistory();
        else if (page == "edited") RefreshEdited();
    }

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

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;

        // 同导航项：显式互斥，避免两个筛选按钮同时高亮
        foreach (var f in new[] { FilterAll, FilterImages, FilterText })
        {
            if (f is null || ReferenceEquals(f, rb)) continue;
            if (f.IsChecked == true) f.IsChecked = false;
        }

        RefreshHistory();
    }

    private HistoryFilter CurrentFilter()
    {
        if (FilterImages.IsChecked == true) return HistoryFilter.ImagesOnly;
        if (FilterText.IsChecked == true) return HistoryFilter.TextOnly;
        return HistoryFilter.All;
    }

    private void RefreshHistory()
    {
        var filter = CurrentFilter();
        var items = _history.Query(filter);

        HistoryPanel.Children.Clear();

        foreach (var entry in items)
        {
            HistoryPanel.Children.Add(BuildHistoryCard(entry));
        }

        HistoryEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryCountText.Text = items.Count == 0 ? "暂无内容" : $"共 {items.Count} 条（本次会话内有效）";
    }

    private void RefreshEdited()
    {
        var items = _editedStore.QueryNewestFirst();

        EditedPanel.Children.Clear();
        foreach (var entry in items)
        {
            EditedPanel.Children.Add(BuildEditedCard(entry));
        }

        EditedEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EditedCountText.Text = items.Count == 0 ? "暂无内容" : $"共 {items.Count} 张（本次会话内有效）";
    }

    // ---------------- 卡片构建 ----------------

    /// <summary>一个历史记录卡片：图片显示缩略图，文字显示前几行。</summary>
    private Border BuildHistoryCard(HistoryEntry entry)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Width = 220,
            ToolTip = entry.Kind == HistoryKind.Text
                ? "双击编辑文字"
                : $"{entry.Describe()}　{entry.CreatedAt:HH:mm:ss}",
        };

        var stack = new StackPanel();

        if (entry.Kind == HistoryKind.Image && entry.Image is not null)
        {
            // 缩略图固定占满卡片宽度、按比例缩到 140 高以内。
            // 用 Uniform 而不是 UniformToFill：截图多为宽扁比例，
            // Fill 会把它裁得看不出内容。
            var host = new Border
            {
                Height = 140,
                Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF6)),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 0, 6),
                ClipToBounds = true,
            };
            host.Child = new Image
            {
                Source = entry.Image,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(2),
            };
            stack.Children.Add(host);
        }
        else
        {
            var tb = new TextBlock
            {
                Text = entry.Text ?? "",
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 140,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x44)),
                Margin = new Thickness(2, 2, 2, 6),
            };
            // 文字卡片可双击编辑（用户要求：历史记录里的文字双击编辑）
            tb.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount == 2) EditHistoryText(entry);
            };
            card.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount == 2 && entry.Kind == HistoryKind.Text) EditHistoryText(entry);
            };
            stack.Children.Add(tb);
        }

        // 底部一行：时间 + 删除
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var time = new TextBlock
        {
            Text = entry.CreatedAt.ToString("HH:mm:ss"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xAA)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        footer.Children.Add(time);

        var del = new Button
        {
            Content = "移除",
            FontSize = 11,
            Padding = new Thickness(6, 2, 6, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xAA)),
            Cursor = Cursors.Hand,
        };
        Grid.SetColumn(del, 1);
        del.Click += (_, _) => _history.Remove(entry.Id);
        footer.Children.Add(del);

        stack.Children.Add(footer);
        card.Child = stack;
        return card;
    }

    private Border BuildEditedCard(EditedEntry entry)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Width = 220,
            ToolTip = $"{entry.Describe()}　编辑于 {entry.EditedAt:HH:mm:ss}",
        };

        var stack = new StackPanel();

        var host = new Border
        {
            Height = 140,
            Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF6)),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 6),
            ClipToBounds = true,
            Child = new Image
            {
                Source = entry.Image,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(2),
            },
        };
        stack.Children.Add(host);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        footer.Children.Add(new TextBlock
        {
            Text = entry.EditedAt.ToString("HH:mm:ss"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xAA)),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var del = new Button
        {
            Content = "移除",
            FontSize = 11,
            Padding = new Thickness(6, 2, 6, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xAA)),
            Cursor = Cursors.Hand,
        };
        Grid.SetColumn(del, 1);
        del.Click += (_, _) => _editedStore.Remove(entry.Id);
        footer.Children.Add(del);

        stack.Children.Add(footer);
        card.Child = stack;
        return card;
    }

    // ---------------- 文字编辑 ----------------

    /// <summary>
    /// 双击历史记录里的文字 → 弹输入框改内容（v1.0，用户要求）。
    ///
    /// HistoryEntry 的 Text 是 init-only（不可变），所以这里采取
    /// 「移除旧的 + 追加新的」：新条目会出现在列表最前面，
    /// 这符合「刚改过的东西应该最容易被找到」的直觉。
    /// </summary>
    private void EditHistoryText(HistoryEntry entry)
    {
        if (entry.Kind != HistoryKind.Text) return;

        var dialog = new Window
        {
            Title = "编辑文字",
            Width = 460,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.CanResize,
        };

        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var box = new TextBox
        {
            Text = entry.Text ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 14,
            Padding = new Thickness(8),
        };
        grid.Children.Add(box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var ok = new Button { Content = "保存", Width = 88, Height = 30, IsDefault = true };
        var cancel = new Button
        {
            Content = "取消", Width = 88, Height = 30,
            Margin = new Thickness(8, 0, 0, 0), IsCancel = true,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 1);
        grid.Children.Add(buttons);

        dialog.Content = grid;
        box.Focus();
        box.SelectAll();

        ok.Click += (_, _) =>
        {
            var text = box.Text.Trim();
            if (text.Length > 0)
            {
                _history.Remove(entry.Id);
                _history.AddText(text);
            }
            dialog.DialogResult = true;
        };

        dialog.ShowDialog();
    }

    // ---------------- 设置保存 ----------------

    private void OnSettingsSaved(AppSettings next)
    {
        // 面板只负责校验与外部副作用；落盘与应用交给宿主（App）
        _onSettingsSaved?.Invoke(next);

        // 同步首页自己的提示文案（热键可能改了）
        GuideHotkeys.Text =
            $"截图：{next.HotkeyCapture}　　显示/隐藏绳子：{next.HotkeyToggleLine}　　" +
            $"长截图：{next.HotkeyScrollCapture}";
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
    public void ForceQuit() => _forceQuit = true;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceQuit) return;

        // v1.2.3：用户改完设置 600ms 内就关窗时，防抖计时器还没到点——
        // 关窗这一下就是最后机会，先把待保存改动落盘再走关闭流程。
        FlushAutoSave();

        var action = CloseActionValue.Normalize(_settings.CloseAction);

        // 已经选过「不再提示」：直接按配置执行，不弹窗
        if (action != CloseActionValue.Ask)
        {
            ApplyCloseAction(action, e);
            return;
        }

        // ask：弹窗让用户当场决定
        var choice = CloseConfirmDialog.Ask(this, out var remember);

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
                // 让 App 走完整退出流程（释放托盘、热键等）
                Application.Current.Shutdown();
                e.Cancel = true;
                return;
        }
    }

    private void ApplyCloseAction(string action, System.ComponentModel.CancelEventArgs e)
    {
        if (action == CloseActionValue.Exit)
        {
            Log.Info("首页关闭：按设置直接退出程序");
            Application.Current.Shutdown();
            e.Cancel = true;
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
        _onSettingsSaved?.Invoke(next);
        Log.Info($"关闭行为已记住：{CloseActionValue.Describe(action)}");
    }
}
