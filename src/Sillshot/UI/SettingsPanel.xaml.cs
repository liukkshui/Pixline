using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Core.Storage;
using Sillshot.Diagnostics;
using Sillshot.Services;
using Sillshot.Startup;
using Sillshot.UI.Apple;

namespace Sillshot.UI;

/// <summary>
/// 设置面板（v1.0）：从原 <see cref="SettingsWindow"/> 抽出的纯内容控件。
///
/// 抽出的原因：v1.0 新增首页后，设置变成首页里的一页，不再是独立窗口。
/// 但设置项本身逻辑很密——热键嗅探要临时挂起全局热键、开机自启要写注册表并回读校验、
/// 任一环节失败要整体回滚。重写一遍必然漏掉这些校验，所以整体搬过来复用。
///
/// 宿主（<see cref="HomeWindow"/> 或旧窗口壳）通过 <see cref="SaveRequested"/> 拿到新设置，
/// 由宿主负责落盘与后续动作——面板自己不碰文件，避免两处保存逻辑分叉。
/// </summary>
public partial class SettingsPanel : UserControl
{
    // 下拉项的索引 ↔ 模式字符串。顺序与 XAML 里的 ComboBoxItem 一致。
    private static readonly string[] Modes =
    {
        LineColorModeValue.Auto,
        LineColorModeValue.Grey,
        LineColorModeValue.Light,
        LineColorModeValue.Dark,
    };

    private static readonly string[] Hints =
    {
        "每次展开前采样桌面亮度，深色桌面用白绳、浅色桌面用黑绳。",
        "双色描边（深灰轮廓 + 浅灰内芯），任何背景下都能看清，最省心。",
        "始终用白绳白夹子，适合深色壁纸。",
        "始终用近黑绳，适合浅色壁纸。",
    };

    // 关闭行为下拉的顺序，与 XAML 一致。
    private static readonly string[] CloseActions =
    {
        CloseActionValue.Ask,
        CloseActionValue.MinimizeToTray,
        CloseActionValue.Exit,
    };

    /// <summary>高度上限的合法区间。上限 70 是实测出来的：再往上相框会压到绳带。</summary>
    private const int HeightLimitMin = 20;
    private const int HeightLimitMax = 70;

    // 6 组离散下拉选项（替代旧滑块）
    private static readonly double[] DwellOptions = { 0.5, 1.0, 1.5, 2.0, 3.0, 5.0, 8.0, 10.0 };
    private static readonly int[] HeightLimitOptions = { 20, 30, 40, 50, 60, 70 };
    private static readonly int[] NoteFontSizeOptions = { 9, 10, 11, 12, 13, 14, 15, 16 };
    private static readonly int[] MaxShotsOptions = { 5, 10, 15, 20, 25, 30 };
    private static readonly int[] VisibleCountOptions = { 4, 5, 6, 8, 10, 12, 16, 20 };
    private static readonly int[] StackExpandOptions = { 2, 3, 4, 5, 6 };
    private static readonly string[] StorageModeKeys = { StorageModeValue.Smart, StorageModeValue.Memory };
    private static readonly int[] DiskLimitMbOptions = { 512, 1024, 2048, 4096, 8192 };
    private static readonly string[] MemoryProfileKeys =
    {
        MemoryProfileValue.Eco,
        MemoryProfileValue.Balanced,
        MemoryProfileValue.Performance,
    };

    private AppSettings _settings;
    private readonly Func<AppSettings, bool> _applyHotkeys;
    private readonly Sillshot.Core.Storage.MediaAssetManager? _assets;
    private readonly Action? _onClearHistory;
    private bool _storageModeExplicit;
    private string _customCacheDir = string.Empty;

    /// <summary>页内提示条的自动收起计时器；重复提示时重置，避免旧计时器提前收掉新提示。</summary>
    private DispatcherTimer? _warnTimer;

    /// <summary>嗅探时的可用性探测（组合键文本 → 是否没被别的程序占用）；null 表示不探测。</summary>
    private readonly Func<string, bool>? _probeAvailable;

    /// <summary>嗅探期间挂起本进程全局热键；返回的委托负责恢复它们。</summary>
    private readonly Func<Action>? _suspendHotkeys;

    // ---- v1.1：苹果开关 ----
    // 每个 CheckBox 换成自绘的 GlassToggle。控件本身在 XAML 里只有 ContentControl 占位，
    // 这里构造后塞进去——因为这些控件的视觉依赖主题与动画，写在 XAML 里反而更难维护。
    private readonly GlassToggle _launchAtLogin = new();
    private readonly GlassToggle _autoShowShot = new();
    private readonly GlassToggle _autoShowCopy = new();
    private readonly GlassToggle _textToLine = new();
    private readonly GlassToggle _imageToLine = new();
    private readonly GlassToggle _copyAfterCapture = new();
    private readonly GlassToggle _overwriteOnEdit = new();
    private readonly GlassToggle _pauseInFullscreenGame = new();
    private readonly GlassToggle _noteBold = new();
    private readonly GlassToggle _noteItalic = new();
    private readonly GlassToggle _dynamicEffects = new();
    private bool _previewDarkBg;
    private string _fixedNoteColor = NotePalette.Butter;
    private readonly Dictionary<string, Border> _swatchBorders = new();
    private Sillshot.Line.RopeVisual? _previewRope;
    private Sillshot.Line.StickyNoteCard? _previewNoteCard;
    private Sillshot.Line.MetalClipControl[] _previewClips = [];
    private FrameworkElement? _previewPhotoCard;
    private FrameworkElement? _previewStackCard;
    private static readonly string[] NoteColorModeKeys = { NoteColorModeValue.Auto, NoteColorModeValue.Fixed };

    /// <summary>
    /// 保存请求：宿主收到后自行落盘并执行后续动作（重绑热键、应用队列上限等）。
    /// 参数是校验通过、且外部副作用（热键/注册表）已经生效的新设置。
    /// 校验失败时本事件**不会**触发，面板自己弹提示并回滚。
    /// </summary>
    public event Action<AppSettings>? SaveRequested;

    /// <summary>
    /// 任何设置项发生改动（v1.2.3 自动保存）：宿主据此启动防抖保存。
    /// **构造期初始化不会触发**——只挂用户交互路径（开关 IsOn 变化、
    /// 下拉 SelectionChanged、滑块 ValueChanged 的用户分支、文本框 TextChanged）。
    /// </summary>
    public event Action? SettingChanged;

    /// <summary>子类内部发"有改动"信号（构造期初始化不调用）。</summary>
    private void NotifyChanged()
    {
        UpdateAppearancePreview();
        SettingChanged?.Invoke();
    }

    private void JumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && FindName(id) is FrameworkElement title)
            title.BringIntoView(new Rect(0,-36, title.ActualWidth, 290));
    }

    private const string NotePreviewText = "今日待办\n整理截图\n测试折角便笺";

    private void OnPreviewBgLight(object sender, RoutedEventArgs e)
    {
        _previewDarkBg = false;
        UpdateAppearancePreview();
    }

    private void OnPreviewBgDark(object sender, RoutedEventArgs e)
    {
        _previewDarkBg = true;
        UpdateAppearancePreview();
    }

    private void BuildNoteColorSwatches()
    {
        NoteColorSwatches.Children.Clear();
        _swatchBorders.Clear();
        foreach (var scheme in NotePalette.All)
        {
            var swatch = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(scheme.BaseHex)),
                Margin = new Thickness(0, 0, 7, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = scheme.DisplayName,
            };
            var key = scheme.Key;
            swatch.MouseLeftButtonUp += (_, e) =>
            {
                _fixedNoteColor = key;
                RefreshNoteSwatchSelection();
                NotifyChanged();
                e.Handled = true;
            };
            _swatchBorders[key] = swatch;
            NoteColorSwatches.Children.Add(swatch);
        }
        RefreshNoteSwatchSelection();
    }

    private void RefreshNoteSwatchSelection()
    {
        var active = NotePalette.NormalizeKey(_fixedNoteColor);
        var scheme = NotePalette.Get(active);
        var isFixed = NoteColorModeSelect.SelectedIndex == 1;
        NoteColorHint.Text = isFixed
            ? $"{scheme.DisplayName} · 新增便笺将固定使用此颜色"
            : $"当前预览：{scheme.DisplayName} · 自动模式会轮换避重";

        foreach (var (key, border) in _swatchBorders)
        {
            var selected = string.Equals(key, active, StringComparison.Ordinal);
            border.BorderBrush = selected
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0A, 0x84, 0xFF))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0x00, 0x00, 0x00));
            border.BorderThickness = new Thickness(selected ? 2 : 1);
        }
    }

    private void EnsurePreviewScene()
    {
        if (_previewRope is not null) return;
        _previewRope = new Sillshot.Line.RopeVisual { IsHitTestVisible = false };
        _previewNoteCard = new Sillshot.Line.StickyNoteCard { Width = 128, Height = 92 };
        _previewPhotoCard = BuildMiniPhotoCard();
        _previewStackCard = BuildMiniStackCard();

        _previewClips =
        [
            new Sillshot.Line.MetalClipControl { Tone = Sillshot.Line.MetalClipTone.NormalSilver },
            new Sillshot.Line.MetalClipControl { Tone = Sillshot.Line.MetalClipTone.PinnedGold },
            new Sillshot.Line.MetalClipControl { Tone = Sillshot.Line.MetalClipTone.StackedGraphite, StackCount = 3 },
        ];

        // 严格层级：绳子 → 卡片 → 单层对称金属夹。
        PreviewStage.Children.Add(_previewRope);
        PreviewStage.Children.Add(_previewPhotoCard);
        PreviewStage.Children.Add(_previewNoteCard);
        PreviewStage.Children.Add(_previewStackCard);
        foreach (var c in _previewClips) PreviewStage.Children.Add(c);

        PreviewStage.SizeChanged += (_, _) => LayoutAppearancePreview();
    }

    private static FrameworkElement BuildMiniPhotoCard()
    {
        var sky = new System.Windows.Media.LinearGradientBrush(
            System.Windows.Media.Color.FromRgb(0x6D, 0xA8, 0xE6),
            System.Windows.Media.Color.FromRgb(0xD8, 0xEA, 0xF9), 90);
        sky.Freeze();
        var mt = new System.Windows.Media.PathGeometry();
        var pf = new System.Windows.Media.PathFigure(new Point(0, 72), [
            new System.Windows.Media.LineSegment(new Point(32, 36), true),
            new System.Windows.Media.LineSegment(new Point(58, 52), true),
            new System.Windows.Media.LineSegment(new Point(94, 24), true),
            new System.Windows.Media.LineSegment(new Point(136, 56), true),
            new System.Windows.Media.LineSegment(new Point(136, 76), true),
            new System.Windows.Media.LineSegment(new Point(0, 76), true),
        ], true);
        mt.Figures.Add(pf);
        mt.Freeze();

        var canvas = new Canvas { Width = 136, Height = 76, Background = sky };
        canvas.Children.Add(new System.Windows.Shapes.Path { Data = mt, Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x62, 0x8A)) });
        var water = new Border { Width = 136, Height = 18, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x28, 0x4D, 0x70)) };
        Canvas.SetTop(water, 58);
        canvas.Children.Add(water);
        var pill = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xB8, 0x10, 0x14, 0x1A)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            Child = new TextBlock { Text = "1920×1080", FontSize = 9, Foreground = System.Windows.Media.Brushes.White }
        };
        Canvas.SetRight(pill, 6);
        Canvas.SetBottom(pill, 5);
        canvas.Children.Add(pill);

        return new Border
        {
            Width = 136,
            Height = 76,
            CornerRadius = new CornerRadius(8),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0, 0, 0)),
            BorderThickness = new Thickness(0.75),
            ClipToBounds = true,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 4, Opacity = 0.24, Direction = 270 },
            Child = canvas,
        };
    }

    private static FrameworkElement BuildMiniStackCard()
    {
        var grid = new Grid { Width = 142, Height = 82 };
        grid.Children.Add(new Border
        {
            Width = 128, Height = 72, CornerRadius = new CornerRadius(8),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC, 0xF1, 0xF7)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0, 0, 0)),
            BorderThickness = new Thickness(0.75),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 9, 0, 0),
        });
        grid.Children.Add(new Border
        {
            Width = 128, Height = 72, CornerRadius = new CornerRadius(8),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xF8, 0xFC)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0, 0, 0)),
            BorderThickness = new Thickness(0.75),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 5, 0, 0),
        });
        var topContent = new Grid { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFA, 0xFC, 0xFF)) };
        topContent.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 14, 0, 0), Width = 46, Height = 6, CornerRadius = new CornerRadius(3),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC5, 0xD2, 0xE2))
        });
        topContent.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 26, 0, 0), Width = 86, Height = 5, CornerRadius = new CornerRadius(2.5),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD8, 0xE1, 0xEC))
        });
        topContent.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 5), CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 1, 6, 1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD8, 0x2B, 0x31, 0x3A)),
            Child = new TextBlock { Text = "↕ 长图", FontSize = 9, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.SemiBold }
        });
        grid.Children.Add(new Border
        {
            Width = 128, Height = 72, CornerRadius = new CornerRadius(8),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x32, 0, 0, 0)),
            BorderThickness = new Thickness(0.75),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            ClipToBounds = true,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.22, Direction = 270 },
            Child = topContent,
        });
        return grid;
    }

    private void UpdateAppearancePreview()
    {
        EnsurePreviewScene();

        var bg = _previewDarkBg
            ? new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0x0E, 0x22, 0x3B),
                System.Windows.Media.Color.FromRgb(0x16, 0x35, 0x58), 90)
            : new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0xDA, 0xEB, 0xFB),
                System.Windows.Media.Color.FromRgb(0xF0, 0xF6, 0xFC), 90);
        bg.Freeze();
        PreviewSurface.Background = bg;

        var selectedMode = Modes[Math.Clamp(LineColor.SelectedIndex, 0, Modes.Length - 1)];
        var effectiveTone = selectedMode switch
        {
            LineColorModeValue.Light => Sillshot.Line.LineTone.Light,
            LineColorModeValue.Dark => Sillshot.Line.LineTone.Dark,
            LineColorModeValue.Grey => Sillshot.Line.LineTone.Grey,
            _ => _previewDarkBg ? Sillshot.Line.LineTone.Light : Sillshot.Line.LineTone.Dark,
        };
        _previewRope!.Tone = effectiveTone;
        foreach (var c in _previewClips) c.RopeTone = effectiveTone;

        _previewNoteCard!.SetColor(_fixedNoteColor);
        var previewSize = NoteFontSizeOptions[Math.Max(0, NoteFontSizeSelect.SelectedIndex)] * 96.0 / 72;
        _previewNoteCard.SetContent(
            NotePreviewText,
            NoteFont.SelectedItem as string ?? "Microsoft YaHei UI",
            Math.Min(15, previewSize),
            _noteBold.IsOn ? FontWeights.Bold : FontWeights.Normal,
            _noteItalic.IsOn ? FontStyles.Italic : FontStyles.Normal);

        var hScale = Math.Clamp(HeightLimitOptions[Math.Max(0, HeightLimitSelect.SelectedIndex)] / 40.0, 0.72, 1.15);
        _previewPhotoCard!.Height = Math.Round(70 * hScale);

        LayoutAppearancePreview();
        BtnPreviewLight.FontWeight = _previewDarkBg ? FontWeights.Normal : FontWeights.SemiBold;
        BtnPreviewDark.FontWeight = _previewDarkBg ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void LayoutAppearancePreview()
    {
        if (_previewRope is null || _previewPhotoCard is null || _previewNoteCard is null || _previewStackCard is null) return;
        var w = PreviewStage.ActualWidth > 0 ? PreviewStage.ActualWidth : 640;
        var gap = Math.Clamp(w / 4.0, 145, 220);
        var cx1 = w / 2.0 - gap;
        var cx2 = w / 2.0;
        var cx3 = w / 2.0 + gap;
        var sags = new[] { 4.2, 6.2, 4.2 };

        _previewRope.Layout(w, new[] { cx1, cx2, cx3 }, sags);

        double[] xs = [cx1, cx2, cx3];
        FrameworkElement[] cards = [_previewPhotoCard, _previewNoteCard, _previewStackCard];
        double[] cardWidths = [136, 128, 128];

        for (var i = 0; i < 3; i++)
        {
            var anchorY = Sillshot.Line.RopeVisual.AnchorY + sags[i];
            Canvas.SetLeft(cards[i], xs[i] - cardWidths[i] / 2.0);
            Canvas.SetTop(cards[i], anchorY + 7.0);

            var clip = _previewClips[i];
            Canvas.SetLeft(clip, xs[i] - clip.Width / 2.0);
            Canvas.SetTop(clip, anchorY - Sillshot.Line.MetalClipControl.PivotY);
        }
    }

    public SettingsPanel(
        AppSettings settings,
        Func<AppSettings, bool> applyHotkeys,
        Func<string, bool>? probeAvailable = null,
        Func<Action>? suspendHotkeys = null,
        Sillshot.Core.Storage.MediaAssetManager? assets = null,
        Action? onClearHistory = null)
    {
        InitializeComponent();
        _settings = settings;
        _applyHotkeys = applyHotkeys;
        _probeAvailable = probeAvailable;
        _suspendHotkeys = suspendHotkeys;
        _assets = assets;
        _onClearHistory = onClearHistory;

        WarnClose.Click += (_, _) => HideWarn();

        // ---- v1.1：把苹果开关装进各自的占位宿主 ----
        MountToggles();

        // ---- v1.2.7 修复：三个下拉补回项目源 ----
        // v1.2.4 令牌化时把 XAML 里的 ComboBoxItem 静态项删了，却没在代码里补 ItemsSource，
        // 结果下拉框是个空白灰块：SelectedIndex 设得进、界面上什么都看不见。
        // 标签顺序必须与 CloseActions / Modes 数组严格一致，索引就是它们的下标。
        CloseAction.ItemsSource = new[] { "每次询问", "最小化到托盘", "直接退出" };
        LineColor.ItemsSource = new[] { "跟随桌面亮度", "灰白双色", "始终白色", "始终黑色" };

        // ---- 热键 ----
        CaptureKey.Text = settings.HotkeyCapture;
        ToggleKey.Text = settings.HotkeyToggleLine;
        ScrollKey.Text = settings.HotkeyScrollCapture;
        ScrollDisplayChoice.ItemsSource = new[] { "自动识别", "标准模式", "虚拟屏兼容" };
        ScrollDisplayChoice.SelectedIndex = settings.ScrollDisplayMode switch { "standard" => 1, "stream" => 2, _ => 0 };

        // ---- 启动与关闭 ----
        // SetInitial 而不是 IsOn：构造期要把开关瞬时拨到配置值，
        // 走 IsOn 会播动画，用户一进设置页会看到一排开关集体滑动。
        _launchAtLogin.SetInitial(settings.LaunchAtLogin);
        CloseAction.SelectedIndex = Math.Max(0,
            Array.IndexOf(CloseActions, CloseActionValue.Normalize(settings.CloseAction)));

        // ---- 行为 ----
        _autoShowShot.SetInitial(settings.AutoShowOnScreenshot);
        _autoShowCopy.SetInitial(settings.AutoShowOnCopy);
        _textToLine.SetInitial(settings.TextToLine);
        _imageToLine.SetInitial(settings.ImageToLine);
        _copyAfterCapture.SetInitial(settings.CopyAfterCapture);
        _overwriteOnEdit.SetInitial(settings.OverwriteOnEdit);
        _pauseInFullscreenGame.SetInitial(settings.PauseInFullscreenGame);

        DwellSelect.ItemsSource = DwellOptions.Select(s =>
            Math.Abs(s - DwellTime.DefaultSeconds) < 0.01 ? $"{s:0.0} 秒（默认）" : $"{s:0.0} 秒").ToArray();
        DwellSelect.SelectedIndex = NearestIndex(DwellOptions, DwellTime.ClampSeconds(settings.LineDwellSeconds));

        // ---- 队列 ----
        MaxShotsSelect.ItemsSource = MaxShotsOptions.Select(n =>
            n == 30 ? $"{n} 张（默认）" : $"{n} 张").ToArray();
        MaxShotsSelect.SelectedIndex = NearestIndex(MaxShotsOptions, CloseActionValue.ClampCapacity(settings.LineCapacity));

        VisibleCountSelect.ItemsSource = VisibleCountOptions.Select(n =>
            n == 6 ? $"{n} 张（默认）" : $"{n} 张").ToArray();
        VisibleCountSelect.SelectedIndex = NearestIndex(VisibleCountOptions, settings.VisibleCount);

        StackExpandSelect.ItemsSource = StackExpandOptions.Select(n =>
            n == StackExpandLimit.Default ? $"{n} 张（默认）" : $"{n} 张").ToArray();
        StackExpandSelect.SelectedIndex = NearestIndex(StackExpandOptions, StackExpandLimit.Clamp(settings.StackExpandVisibleMax));

        ClearHours.Text = settings.ClearHours.ToString();
        Ttl.Text = settings.TtlMinutes.ToString();

        // ---- 便笺字体/字号/加粗/倾斜 ----
        FillNoteFonts(settings.NoteFontFamily);
        NoteFontSizeSelect.ItemsSource = NoteFontSizeOptions.Select(n =>
            n == 11 ? $"{n} pt（默认）" : $"{n} pt").ToArray();
        NoteFontSizeSelect.SelectedIndex = NearestIndex(NoteFontSizeOptions, PegLayout.NoteFontSize(settings.NoteFontSize));
        _noteBold.SetInitial(settings.NoteBold);
        _noteItalic.SetInitial(settings.NoteItalic);

        // ---- 外观与便笺配色 ----
        NoteColorModeSelect.ItemsSource = new[] { "自动配色（推荐）", "固定颜色" };
        NoteColorModeSelect.SelectedIndex = NoteColorModeValue.Normalize(settings.NoteColorMode) == NoteColorModeValue.Fixed ? 1 : 0;
        _fixedNoteColor = NotePalette.NormalizeKey(settings.FixedNoteColor);
        BuildNoteColorSwatches();
        _dynamicEffects.SetInitial(settings.EnableDynamicEffects);

        LineColor.SelectedIndex = IndexOf(settings.LineColorMode);
        UpdateLineColorHint();
        LineColor.SelectionChanged += (_, _) => UpdateLineColorHint();

        HeightLimitSelect.ItemsSource = HeightLimitOptions.Select(p =>
            p == 40 ? $"{p}%（默认）" : $"{p}%（≈{PegLayout.MaxFrameHeight(p):0} DIP）").ToArray();
        HeightLimitSelect.SelectedIndex = NearestIndex(HeightLimitOptions, Math.Clamp(settings.HeightLimitPercent, HeightLimitMin, HeightLimitMax));

        // ---- v1.2.8.2 存储与缓存 ----
        _storageModeExplicit = settings.StorageModeExplicit;
        _customCacheDir = settings.CustomCacheDirectory ?? string.Empty;
        StorageModeSelect.ItemsSource = new[] { "智能缓存（推荐）", "仅内存模式" };
        StorageModeSelect.SelectedIndex = settings.ResolveEffectiveStorageMode() == Sillshot.Core.Storage.StorageMode.MemoryOnly ? 1 : 0;
        DiskLimitSelect.ItemsSource = new[] { "512 MB", "1 GB", "2 GB（默认）", "4 GB", "8 GB" };
        DiskLimitSelect.SelectedIndex = NearestIndex(DiskLimitMbOptions, AppSettings.ClampDiskCacheLimitMb(settings.DiskCacheLimitMb));
        MemoryProfileSelect.ItemsSource = MemoryProfileKeys.Select(MemoryProfileValue.Describe).ToArray();
        MemoryProfileSelect.SelectedIndex = Math.Max(0, Array.IndexOf(MemoryProfileKeys, MemoryProfileValue.Normalize(settings.MemoryProfile)));
        UpdateCacheDirDisplay();
        RefreshStorageUsageAsync();

        // v1.2.3 自动保存：全部控件布线（构造完成后，初始化赋值不再触发）。
        UpdateAppearancePreview();
        WireAutoSave();
    }

    private static int NearestIndex(int[] options, int value)
    {
        var best = 0;
        var bestDiff = int.MaxValue;
        for (var i = 0; i < options.Length; i++)
        {
            var diff = Math.Abs(options[i] - value);
            if (diff < bestDiff) { bestDiff = diff; best = i; }
        }
        return best;
    }

    private static int NearestIndex(double[] options, double value)
    {
        var best = 0;
        var bestDiff = double.MaxValue;
        for (var i = 0; i < options.Length; i++)
        {
            var diff = Math.Abs(options[i] - value);
            if (diff < bestDiff) { bestDiff = diff; best = i; }
        }
        return best;
    }

    // ---------------- 自动保存布线（v1.2.3） ----------------

    /// <summary>
    /// 给全部设置控件挂「有改动」信号。只在构造完成后调用一次；
    /// 构造期的 SetInitial / Text 赋值不经过这些处理器，所以不会误触发首保存。
    /// </summary>
    private void WireAutoSave()
    {
        // 9 个苹果开关：用户点击才走 CheckedChanged（SetInitial 不发事件）。
        _launchAtLogin.CheckedChanged += (_, _) => NotifyChanged();
        _autoShowShot.CheckedChanged += (_, _) => NotifyChanged();
        _autoShowCopy.CheckedChanged += (_, _) => NotifyChanged();
        _textToLine.CheckedChanged += (_, _) => NotifyChanged();
        _imageToLine.CheckedChanged += (_, _) => NotifyChanged();
        _copyAfterCapture.CheckedChanged += (_, _) => NotifyChanged();
        _overwriteOnEdit.CheckedChanged += (_, _) => NotifyChanged();
        _pauseInFullscreenGame.CheckedChanged += (_, _) => NotifyChanged();
        _noteBold.CheckedChanged += (_, _) => NotifyChanged();
        _noteItalic.CheckedChanged += (_, _) => NotifyChanged();
        _dynamicEffects.CheckedChanged += (_, _) => NotifyChanged();

        // 下拉框（全部选项类控件统一监听 SelectionChanged）
        CloseAction.SelectionChanged += (_, _) => NotifyChanged();
        LineColor.SelectionChanged += (_, _) => NotifyChanged();
        NoteColorModeSelect.SelectionChanged += (_, _) => { RefreshNoteSwatchSelection(); NotifyChanged(); };
        NoteFont.SelectionChanged += (_, _) => NotifyChanged();
        DwellSelect.SelectionChanged += (_, _) => NotifyChanged();
        HeightLimitSelect.SelectionChanged += (_, _) => NotifyChanged();
        NoteFontSizeSelect.SelectionChanged += (_, _) => NotifyChanged();
        MaxShotsSelect.SelectionChanged += (_, _) => NotifyChanged();
        VisibleCountSelect.SelectionChanged += (_, _) => NotifyChanged();
        StackExpandSelect.SelectionChanged += (_, _) => NotifyChanged();
        StorageModeSelect.SelectionChanged += (_, _) => { _storageModeExplicit = true; NotifyChanged(); };
        DiskLimitSelect.SelectionChanged += (_, _) => NotifyChanged();
        MemoryProfileSelect.SelectionChanged += (_, _) => NotifyChanged();

        // 文本框：热键三兄弟 + 数值两兄弟，停顿由宿主防抖处理
        CaptureKey.TextChanged += (_, _) => NotifyChanged();
        ToggleKey.TextChanged += (_, _) => NotifyChanged();
        ScrollDisplayChoice.SelectionChanged += (_, _) => NotifyChanged();
        ScrollKey.TextChanged += (_, _) => NotifyChanged();
        ClearHours.TextChanged += (_, _) => NotifyChanged();
        Ttl.TextChanged += (_, _) => NotifyChanged();
    }

    /// <summary>
    /// 把 8 个苹果开关填进 XAML 里的占位宿主（v1.1）。
    ///
    /// 每行是「左文字 + 右开关」，宿主宽度交给 Grid 的星号列撑开，
    /// 开关靠 HorizontalAlignment=Right 贴右边——这样文字长短变化时开关列始终对齐。
    /// </summary>
    private void MountToggles()
    {
        Mount(LaunchAtLoginHost, _launchAtLogin);
        Mount(AutoShowShotHost, _autoShowShot);
        Mount(AutoShowCopyHost, _autoShowCopy);
        Mount(TextToLineHost, _textToLine);
        Mount(ImageToLineHost, _imageToLine);
        Mount(CopyAfterCaptureHost, _copyAfterCapture);
        Mount(OverwriteOnEditHost, _overwriteOnEdit);
        Mount(PauseInFullscreenGameHost, _pauseInFullscreenGame);
        Mount(NoteBoldHost, _noteBold);
        Mount(NoteItalicHost, _noteItalic);
        Mount(DynamicEffectsHost, _dynamicEffects);

        static void Mount(ContentControl host, GlassToggle toggle)
        {
            host.Content = toggle;
            // 开关自己是 Focusable，宿主不该再抢焦点，否则 Tab 会停在空壳上。
            host.Focusable = false;
        }
    }

    private static int IndexOf(string mode)
    {
        var normalized = LineColorModeValue.Normalize(mode);
        var index = Array.IndexOf(Modes, normalized);
        return index >= 0 ? index : 0;
    }

    /// <summary>
    /// 便笺字体下拉：内容是本机已装字体族。设置里写的字体若本机已卸载，
    /// 仍然把它插到列表首位并选中——用户不主动改就别在保存时悄悄换掉他的配置；
    /// 真正渲染时 PegOptions 会按已装列表回退到微软雅黑。
    /// </summary>
    private void FillNoteFonts(string preferred)
    {
        var installed = FontCatalog.Installed().ToList();
        if (!string.IsNullOrWhiteSpace(preferred) &&
            !installed.Any(name => string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase)))
        {
            installed.Insert(0, preferred);
        }

        NoteFont.ItemsSource = installed;
        var match = installed.FirstOrDefault(name =>
            string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase));
        NoteFont.SelectedItem = match ?? installed.FirstOrDefault();
    }

    private void UpdateLineColorHint()
    {
        var index = Math.Clamp(LineColor.SelectedIndex, 0, Hints.Length - 1);
        LineColorHint.Text = Hints[index];
    }

    private void ResetKeys(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        CaptureKey.Text = defaults.HotkeyCapture;
        ScrollKey.Text = defaults.HotkeyScrollCapture;
        ToggleKey.Text = defaults.HotkeyToggleLine;
    }

    private void OnSniffCapture(object sender, RoutedEventArgs e) => SniffInto(CaptureKey);

    private void OnSniffToggle(object sender, RoutedEventArgs e) => SniffInto(ToggleKey);

    private void OnSniffScroll(object sender, RoutedEventArgs e) => SniffInto(ScrollKey);

    /// <summary>
    /// 弹嗅探浮窗，抓到的组合键写回目标输入框。取消（返回 null）时不动输入框。
    ///
    /// 嗅探期间要临时挂起本进程的全局热键，两个原因都绕不开：
    /// 1) 否则用户按到自己当前的热键，消息会被系统当成全局热键投给我们的 HWND，
    ///    浮窗根本收不到这次按键（更糟的是顺手触发了截图）；
    /// 2) 这样试注册探测才不会被自己的注册撞成假「已被占用」。
    /// 恢复必须放 finally：浮窗里出任何岔子都不能把用户的全局热键弄丢。
    /// </summary>
    private void SniffInto(TextBox target)
    {
        var resume = _suspendHotkeys?.Invoke();
        try
        {
            var picked = new HotkeySnifferWindow(_probeAvailable).Pick();
            if (picked is null) return;
            target.Text = picked;
        }
        finally
        {
            resume?.Invoke();
        }
    }

    /// <summary>
    /// 把本面板控件读成一套新设置。字段顺序与 AppSettings 一致，免得漏项。
    ///
    /// ⚠ 这里必须**逐项显式赋值**：<c>new()</c> 会把没写到的字段拉回默认值，
    /// 任何漏项都会在用户点保存时把该项悄悄重置。
    /// </summary>
    private AppSettings BuildNext()
    {
        var closed = CloseActions[Math.Clamp(CloseAction.SelectedIndex, 0, CloseActions.Length - 1)];

        return new AppSettings
        {
            HotkeyCapture = CaptureKey.Text.Trim(),
            HotkeyToggleLine = ToggleKey.Text.Trim(),
            HotkeyScrollCapture = ScrollKey.Text.Trim(),
            ScrollDisplayMode = ScrollDisplayChoice.SelectedIndex switch { 1 => "standard", 2 => "stream", _ => "auto" },

            LaunchAtLogin = _launchAtLogin.IsOn,
            CloseAction = closed,

            AutoShowOnScreenshot = _autoShowShot.IsOn,
            AutoShowOnCopy = _autoShowCopy.IsOn,
            TextToLine = _textToLine.IsOn,
            ImageToLine = _imageToLine.IsOn,
            CopyAfterCapture = _copyAfterCapture.IsOn,
            OverwriteOnEdit = _overwriteOnEdit.IsOn,
            PauseInFullscreenGame = _pauseInFullscreenGame.IsOn,

            LineCapacity = CloseActionValue.ClampCapacity(
                MaxShotsOptions[Math.Clamp(MaxShotsSelect.SelectedIndex, 0, MaxShotsOptions.Length - 1)]),
            // MaxShots 保留为 LineCapacity 的别名，两者写同一个值，避免旧代码读到默认 100
            MaxShots = CloseActionValue.ClampCapacity(
                MaxShotsOptions[Math.Clamp(MaxShotsSelect.SelectedIndex, 0, MaxShotsOptions.Length - 1)]),
            VisibleCount = VisibleCountOptions[Math.Clamp(VisibleCountSelect.SelectedIndex, 0, VisibleCountOptions.Length - 1)],
            HistoryOldestFirst = _settings.HistoryOldestFirst,
            HistoryThumbnailSize = _settings.HistoryThumbnailSize,
            HomeWindowWidth = _settings.HomeWindowWidth,
            HomeWindowHeight = _settings.HomeWindowHeight,
            HomeWindowMaximized = _settings.HomeWindowMaximized,
            // v1.2.5：叠放展开纵向上限（2–6，Clamp 兜底）
            StackExpandVisibleMax = StackExpandLimit.Clamp(
                StackExpandOptions[Math.Clamp(StackExpandSelect.SelectedIndex, 0, StackExpandOptions.Length - 1)]),
            ClearHours = int.TryParse(ClearHours.Text.Trim(), out var ch)
                ? Math.Clamp(ch, 0, 24 * 365) : _settings.ClearHours,
            TtlMinutes = int.TryParse(Ttl.Text.Trim(), out var t)
                ? Math.Clamp(t, 0, 1440) : _settings.TtlMinutes,
            WriteTempFiles = _settings.WriteTempFiles,
            Language = _settings.Language,

            HeightLimitPercent = Math.Clamp(
                HeightLimitOptions[Math.Clamp(HeightLimitSelect.SelectedIndex, 0, HeightLimitOptions.Length - 1)],
                HeightLimitMin, HeightLimitMax),
            NoteFontFamily = (NoteFont.SelectedItem as string) ?? _settings.NoteFontFamily,
            NoteFontSize = PegLayout.NoteFontSize(
                NoteFontSizeOptions[Math.Clamp(NoteFontSizeSelect.SelectedIndex, 0, NoteFontSizeOptions.Length - 1)]),
            NoteBold = _noteBold.IsOn,
            NoteItalic = _noteItalic.IsOn,
            LineColorMode = Modes[Math.Clamp(LineColor.SelectedIndex, 0, Modes.Length - 1)],
            LineDwellSeconds = DwellTime.ClampSeconds(
                DwellOptions[Math.Clamp(DwellSelect.SelectedIndex, 0, DwellOptions.Length - 1)]),

            StorageMode = StorageModeKeys[Math.Clamp(StorageModeSelect.SelectedIndex, 0, StorageModeKeys.Length - 1)],
            StorageModeExplicit = _storageModeExplicit,
            MemoryProfile = MemoryProfileKeys[Math.Clamp(MemoryProfileSelect.SelectedIndex, 0, MemoryProfileKeys.Length - 1)],
            DiskCacheLimitMb = DiskLimitMbOptions[Math.Clamp(DiskLimitSelect.SelectedIndex, 0, DiskLimitMbOptions.Length - 1)],
            CustomCacheDirectory = _customCacheDir,

            NoteColorMode = NoteColorModeKeys[Math.Clamp(NoteColorModeSelect.SelectedIndex, 0, NoteColorModeKeys.Length - 1)],
            FixedNoteColor = NotePalette.NormalizeKey(_fixedNoteColor),
            EnableDynamicEffects = _dynamicEffects.IsOn,
        };
    }

    private void UpdateCacheDirDisplay()
    {
        CacheDirText.Text = DiskCacheLayout.ResolveRoot(_customCacheDir);
    }

    private void OnChangeCacheDir(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择缓存目录",
            InitialDirectory = System.IO.Directory.Exists(CacheDirText.Text) ? CacheDirText.Text : string.Empty,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!Sillshot.Core.Storage.DiskCacheLayout.TryProbeWritable(dialog.FolderName, out var err))
        {
            Warn($"所选目录不可写：{err}");
            return;
        }
        _customCacheDir = dialog.FolderName;
        UpdateCacheDirDisplay();
        NotifyChanged();
    }

    private void OnOpenCacheDir(object sender, RoutedEventArgs e)
    {
        var dir = CacheDirText.Text;
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Warn($"无法打开缓存目录：{ex.Message}");
        }
    }

    private void OnReleaseMemory(object sender, RoutedEventArgs e)
    {
        _assets?.OnMemoryPressure();
        RefreshStorageUsageAsync();
    }

    private async void OnRetryStorage(object sender, RoutedEventArgs e)
    {
        if (_assets == null) return;
        RetryStorage.IsEnabled = false;
        try
        {
            await System.Threading.Tasks.Task.Run(_assets.RetryPending);
            await _assets.FlushPendingWritesAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            RetryStorage.IsEnabled = true;
            RefreshStorageUsageAsync();
        }
    }

    private void OnRefreshStorage(object sender, RoutedEventArgs e) => RefreshStorageUsageAsync();

    private void OnClearCache(object sender, RoutedEventArgs e)
    {
        if (_assets is null) return;
        _assets.ClearRebuildableCache();
        Warn("已清理可重建缓存，历史记录与原图不受影响。");
        RefreshStorageUsageAsync();
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        if (_onClearHistory is null) return;
        var res = MessageBox.Show(
            Window.GetWindow(this),
            "确定清空本次会话的全部历史记录与已编辑照片吗？此操作无法撤销。",
            "清空历史记录",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (res != MessageBoxResult.OK) return;
        _onClearHistory();
        RefreshStorageUsageAsync();
    }

    internal void RefreshStorageUsageAsync()
    {
        if (_assets is null)
        {
            StorageSummaryText.Text = "未启用统计";
            return;
        }

        var assets = _assets;
        System.Threading.Tasks.Task.Run(() => assets.GetUsageSnapshot()).ContinueWith(t =>
        {
            if (t.IsFaulted || !Dispatcher.CheckAccess())
            {
                if (!t.IsFaulted)
                    Dispatcher.InvokeAsync(() => ApplyStorageSnapshot(t.Result));
                return;
            }
            ApplyStorageSnapshot(t.Result);
        });
    }

    private void ApplyStorageSnapshot(Sillshot.Core.Storage.StorageUsageSnapshot s)
    {
        static string Fmt(long bytes)
        {
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
        }

        UsageOriginals.Text = Fmt(s.OriginalsBytes);
        UsageEdited.Text = Fmt(s.EditedBytes);
        UsageThumbs.Text = Fmt(s.ThumbnailsBytes);
        UsageDrag.Text = Fmt(s.DragBytes);
        if (_assets != null)
        {
            var health = _assets.Health;
            StorageHealth.Text = $"原图 / 缩略图预算：{Fmt(health.FullBudget)} / {Fmt(health.ThumbBudget)}\n" +
                $"写入中及排队：{health.Count} 项 · {Fmt(health.Bytes)} / {Fmt(health.Budget)}   待写入：{health.Retry} 项";
            RetryStorage.Visibility = s.DiskFallbackActive ? Visibility.Visible : Visibility.Collapsed;
        }
        UsageMemory.Text = $"{Fmt(s.FullCacheBytes)} / {Fmt(s.ThumbCacheBytes)}";

        var limitText = s.LimitBytes > 0 ? Fmt(s.LimitBytes) : "不限";
        StorageSummaryText.Text = $"已使用 {Fmt(s.TotalBytes)} / {limitText}（{s.AssetCount} 项）";

        if (s.DiskFallbackActive && !string.IsNullOrEmpty(s.DiskFallbackReason))
        {
            StorageFallbackHint.Text = $"当前已自动降级保留在内存：{s.DiskFallbackReason}";
            StorageFallbackHint.Visibility = Visibility.Visible;
        }
        else
        {
            StorageFallbackHint.Visibility = Visibility.Collapsed;
        }

        if (StorageBarFill.Parent is FrameworkElement host && host.ActualWidth > 0 && s.LimitBytes > 0)
        {
            var ratio = Math.Clamp(s.TotalBytes / (double)s.LimitBytes, 0, 1);
            StorageBarFill.Width = host.ActualWidth * ratio;
        }
        else if (s.LimitBytes > 0)
        {
            var ratio = Math.Clamp(s.TotalBytes / (double)s.LimitBytes, 0, 1);
            StorageBarFill.Width = Math.Round(400 * ratio);
        }
    }

    /// <summary>
    /// 由宿主调用：校验 → 应用外部副作用 → 成功后抛出 <see cref="SaveRequested"/>。
    ///
    /// 返回 true 表示校验与副作用都成功（宿主可以关窗/提示成功），
    /// false 表示失败（面板已经弹过提示并回滚，宿主什么也不用做）。
    ///
    /// 校验与回滚逻辑与原 <see cref="SettingsWindow"/> 完全一致：
    /// 四个失败分支共用一套回滚，因为热键和注册表都是**已经改过**的外部副作用，
    /// 任何一个环节失败都得原样退回，否则会出现「设置说 A、系统里是 B」的半截状态。
    /// </summary>
    public bool TrySave()
    {
        var next = BuildNext();

        if (!HotkeyGesture.TryParse(next.HotkeyCapture, out _, out _) ||
            !HotkeyGesture.TryParse(next.HotkeyToggleLine, out _, out _) ||
            !HotkeyGesture.TryParse(next.HotkeyScrollCapture, out _, out _))
        {
            Warn("热键格式不对，例如 Alt+Z。");
            Rollback();
            return false;
        }

        var gestures = new[] { next.HotkeyCapture, next.HotkeyToggleLine, next.HotkeyScrollCapture };
        if (gestures.Select(key => { HotkeyGesture.TryParse(key, out var mod, out var vk); return (mod,vk); }).Distinct().Count() != 3)
        {
            Warn("两个功能使用了同一个快捷键，请分别设置。");
            return false;
        }
        if (_settings.ClearHours == 0 && next.ClearHours > 0 &&
            MessageBox.Show("定时清空也会移除已钉住的内容。确定启用吗？", "定时清空晾衣绳", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            ClearHours.Text = "0";
            return false;
        }
        if (!_applyHotkeys(next))
        {
            Warn("设置未应用，请检查热键占用或缓存目录。");
            Rollback();
            return false;
        }

        // 注册表写失败要当成整次保存失败：既不能留下"设置说开机自启、注册表却没有"的
        // 不一致状态，也要把热键回滚回去。
        if (!AutoStart.SetEnabled(next.LaunchAtLogin) ||
            AutoStart.IsEnabled() != next.LaunchAtLogin)
        {
            Log.Error($"开机自启设置未生效（enabled={next.LaunchAtLogin}）");
            Warn("没能写入开机自启项，设置未保存。");
            Rollback();
            return false;
        }

        _settings = next;
        SaveRequested?.Invoke(next);
        return true;
    }

    /// <summary>
    /// 整次保存失败：把已经产生的副作用（热键、注册表、界面勾选）全部退回旧设置。
    /// 只做"退回"，不弹提示（提示由调用方按具体原因给）。
    /// </summary>
    private void Rollback()
    {
        // 热键是进程内状态，重绑旧组合不会失败；真失败也只记日志，不能再往用户脸上弹窗。
        _applyHotkeys(_settings);

        if (AutoStart.IsEnabled() != _settings.LaunchAtLogin &&
            !AutoStart.SetEnabled(_settings.LaunchAtLogin))
        {
            Log.Error($"回滚开机自启失败（enabled={_settings.LaunchAtLogin}）");
        }
        // 开关也要拨回去：用户看到的界面状态必须和实际落盘的配置一致，
        // 否则失败提示之后开关还亮着，用户会以为已经生效了。
        _launchAtLogin.SetInitial(_settings.LaunchAtLogin);
    }

    /// <summary>
    /// 保存失败的提示走页内横条，不再用 MessageBox。
    /// 横条不抢焦点、不阻塞，6 秒后自己收起，也可以点 ✕ 立刻关掉。
    /// </summary>
    private void Warn(string message)
    {
        WarnText.Text = message;
        WarnBar.Visibility = Visibility.Visible;

        _warnTimer?.Stop();
        _warnTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _warnTimer.Tick += (_, _) =>
        {
            _warnTimer?.Stop();
            WarnBar.Visibility = Visibility.Collapsed;
        };
        _warnTimer.Start();
    }

    private void HideWarn()
    {
        _warnTimer?.Stop();
        _warnTimer = null;
        WarnBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 未展开的下拉框不该被滚轮改值：设置页是整页可滚动的长列表，滚轮经过下拉框
    /// 会把选项滚掉并立刻落盘（实测把「每次询问」滚成了「最小化到托盘」，顺手触发了保存）。
    /// 这里吞掉这次滚轮，转交给外层滚动容器，保持「滚轮只滚页面」这一条直觉。
    /// </summary>
    private void OnComboBoxPreviewWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: true }) return;

        e.Handled = true;

        DependencyObject? node = sender as DependencyObject;
        while (node is not null)
        {
            if (node is ScrollViewer viewer)
            {
                // 一档滚轮（Delta=120）对应 120 DIP，和直接滚页面手感一致。
                viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta);
                return;
            }

            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
    }
}
