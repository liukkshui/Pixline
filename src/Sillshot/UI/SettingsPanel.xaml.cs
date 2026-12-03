using System.Windows;
using System.Windows.Controls;
using Sillshot.Core;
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

    /// <summary>高度上限滑块的合法区间。上限 70 是实测出来的：再往上相框会压到绳带。</summary>
    private const int HeightLimitMin = 20;
    private const int HeightLimitMax = 70;

    private readonly AppSettings _settings;
    private readonly Func<AppSettings, bool> _applyHotkeys;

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
    private readonly GlassToggle _copyAfterCapture = new();
    private readonly GlassToggle _overwriteOnEdit = new();
    private readonly GlassToggle _noteBold = new();
    private readonly GlassToggle _noteItalic = new();
    private readonly GlassToggle _autoCopyAfterOcr = new();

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
    private void NotifyChanged() => SettingChanged?.Invoke();

    public SettingsPanel(
        AppSettings settings,
        Func<AppSettings, bool> applyHotkeys,
        Func<string, bool>? probeAvailable = null,
        Func<Action>? suspendHotkeys = null)
    {
        InitializeComponent();
        _settings = settings;
        _applyHotkeys = applyHotkeys;
        _probeAvailable = probeAvailable;
        _suspendHotkeys = suspendHotkeys;

        // ---- v1.1：把苹果开关装进各自的占位宿主 ----
        MountToggles();

        // ---- 热键 ----
        CaptureKey.Text = settings.HotkeyCapture;
        ToggleKey.Text = settings.HotkeyToggleLine;
        ScrollKey.Text = settings.HotkeyScrollCapture;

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
        _copyAfterCapture.SetInitial(settings.CopyAfterCapture);
        _overwriteOnEdit.SetInitial(settings.OverwriteOnEdit);
        _autoCopyAfterOcr.SetInitial(settings.AutoCopyAfterOcr);

        DwellSlider.Value = DwellTime.ClampSeconds(settings.LineDwellSeconds);
        DwellSlider.ValueChanged += (_, _) => UpdateDwellLabel();
        UpdateDwellLabel();

        // ---- 队列 ----
        // v1.0：滑块上限收到 30，越界的旧配置会被 Slider 自己夹回范围内。
        MaxShots.Value = CloseActionValue.ClampCapacity(settings.LineCapacity);
        VisibleCount.Value = settings.VisibleCount;
        ClearHours.Text = settings.ClearHours.ToString();
        Ttl.Text = settings.TtlMinutes.ToString();
        MaxShots.ValueChanged += (_, _) =>
            MaxShotsLabel.Text = $"绳上最多挂：{(int)MaxShots.Value} 张";
        MaxShotsLabel.Text = $"绳上最多挂：{CloseActionValue.ClampCapacity(settings.LineCapacity)} 张";
        VisibleCount.ValueChanged += (_, _) =>
            VisibleCountLabel.Text = $"绳上同时显示：{(int)VisibleCount.Value} 张";
        VisibleCountLabel.Text = $"绳上同时显示：{settings.VisibleCount} 张";

        // ---- 便笺字体/字号/加粗/倾斜 ----
        FillNoteFonts(settings.NoteFontFamily);
        NoteFontSize.Value = settings.NoteFontSize;
        NoteFontSize.ValueChanged += (_, _) => UpdateNoteFontSizeLabel();
        UpdateNoteFontSizeLabel();
        _noteBold.SetInitial(settings.NoteBold);
        _noteItalic.SetInitial(settings.NoteItalic);

        // ---- 外观 ----
        LineColor.SelectedIndex = IndexOf(settings.LineColorMode);
        UpdateLineColorHint();
        LineColor.SelectionChanged += (_, _) => UpdateLineColorHint();
        HeightLimit.Value = Math.Clamp(settings.HeightLimitPercent, HeightLimitMin, HeightLimitMax);
        HeightLimit.ValueChanged += (_, _) => UpdateHeightLimitLabel();
        UpdateHeightLimitLabel();

        // ---- 离线翻译模型（v1.2.2）----
        RefreshTranslateModelState();

        // v1.2.2 性能：翻译线程上限滑块（0 语义在 UI 层显示为"自动"，滑块从 1 起步）。
        var threadLimit = settings.TranslateThreadLimit > 0
            ? settings.TranslateThreadLimit
            : TranslationPerformance.RecommendedThreadLimit;
        TranslateThreads.Maximum = Math.Max(2, Environment.ProcessorCount);
        TranslateThreads.Value = Math.Clamp(threadLimit, 1, (int)TranslateThreads.Maximum);
        TranslateThreads.ValueChanged += (_, _) => UpdateTranslateThreadLabel();
        UpdateTranslateThreadLabel();

        // v1.2.3 自动保存：全部控件布线（构造完成后，初始化赋值不再触发）。
        WireAutoSave();
    }

    /// <summary>线程滑块标签：当前值 + 推荐值提示。</summary>
    private void UpdateTranslateThreadLabel()
    {
        var v = (int)TranslateThreads.Value;
        var rec = TranslationPerformance.RecommendedThreadLimit;
        TranslateThreadLabel.Text = $"翻译推理线程：{v} 核"
            + (v > rec ? $"（推荐 ≤ {rec}，太大翻译时可能卡顿）" : "");
    }

    /// <summary>把线程上限与开关的变更应用到运行时（保存成功后由宿主调 TrySave 链路触发）。</summary>
    private void ApplyTranslationPerformance()
    {
        TranslationPerformance.SetThreadLimit((int)TranslateThreads.Value);
        TranslationService.ReloadEngines();   // 会话级参数，重建后才生效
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
        _copyAfterCapture.CheckedChanged += (_, _) => NotifyChanged();
        _overwriteOnEdit.CheckedChanged += (_, _) => NotifyChanged();
        _noteBold.CheckedChanged += (_, _) => NotifyChanged();
        _noteItalic.CheckedChanged += (_, _) => NotifyChanged();
        _autoCopyAfterOcr.CheckedChanged += (_, _) => NotifyChanged();

        // 下拉框
        CloseAction.SelectionChanged += (_, _) => NotifyChanged();
        LineColor.SelectionChanged += (_, _) => NotifyChanged();
        NoteFont.SelectionChanged += (_, _) => NotifyChanged();

        // 滑块：交互分支才发（构造期赋值走 SetSilently）
        DwellSlider.ValueChanged += OnSliderChanged;
        MaxShots.ValueChanged += OnSliderChanged;
        VisibleCount.ValueChanged += OnSliderChanged;
        HeightLimit.ValueChanged += OnSliderChanged;
        NoteFontSize.ValueChanged += OnSliderChanged;
        TranslateThreads.ValueChanged += OnSliderChanged;

        // 文本框：热键三兄弟 + 数值两兄弟，停顿由宿主防抖处理
        CaptureKey.TextChanged += (_, _) => NotifyChanged();
        ToggleKey.TextChanged += (_, _) => NotifyChanged();
        ScrollKey.TextChanged += (_, _) => NotifyChanged();
        ClearHours.TextChanged += (_, _) => NotifyChanged();
        Ttl.TextChanged += (_, _) => NotifyChanged();
    }

    /// <summary>滑块改动统一入口。</summary>
    private void OnSliderChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
        => NotifyChanged();

    // ---------------- 离线翻译模型管理（v1.2.2） ----------------

    /// <summary>刷新模型状态行与按钮可用性。</summary>
    private void RefreshTranslateModelState()
    {
        var enzh = TranslationService.IsDirectionReady(true);
        var zhen = TranslationService.IsDirectionReady(false);
        TranslateModelStatus.Text = (enzh, zhen) switch
        {
            (true, true) => $"已就绪（中英双向，占用 {ModelDownloadService.UsedSpaceMb():F0} MB）",
            (true, false) => $"仅英→中（占用 {ModelDownloadService.UsedSpaceMb():F0} MB，可继续补齐中→英）",
            (false, true) => $"仅中→英（占用 {ModelDownloadService.UsedSpaceMb():F0} MB，可继续补齐英→中）",
            _ => "未下载（翻译按钮在编辑器中为灰）",
        };
        BtnDownloadModels.IsEnabled = !(enzh && zhen) && !_downloadingModels;
        BtnRemoveModels.IsEnabled = (enzh || zhen) && !_downloadingModels;
    }

    private bool _downloadingModels;

    /// <summary>下载两个方向的离线翻译模型（已就绪的方向自动跳过）。</summary>
    private async void OnDownloadModels(object sender, RoutedEventArgs e)
    {
        if (_downloadingModels) return;
        _downloadingModels = true;
        BtnDownloadModels.IsEnabled = false;
        BtnRemoveModels.IsEnabled = false;
        ModelProgress.Visibility = Visibility.Visible;
        ModelProgressText.Visibility = Visibility.Visible;

        try
        {
            var directions = new (bool ToChinese, string Name)[]
            {
                (true, "英→中"),
                (false, "中→英"),
            };

            var ready = directions.Count(d => TranslationService.IsDirectionReady(d.ToChinese));
            foreach (var (toChinese, name) in directions)
            {
                if (TranslationService.IsDirectionReady(toChinese)) continue;

                ModelProgressText.Text = $"正在下载 {name} 模型…";
                var before = ready / (double)directions.Length;
                var span = 1.0 / directions.Length;
                await ModelDownloadService.DownloadDirectionAsync(
                    toChinese,
                    p => Dispatcher.Invoke(() =>
                        ModelProgress.Value = before + p * span));
                ready++;
            }

            ModelProgress.Value = 1;
            ModelProgressText.Text = "下载完成，翻译已离线可用。";
        }
        catch (OperationCanceledException)
        {
            ModelProgressText.Text = "下载已取消。";
        }
        catch (Exception ex)
        {
            Log.Error("下载翻译模型失败", ex);
            ModelProgressText.Text = $"下载失败：{ex.Message}";
        }
        finally
        {
            _downloadingModels = false;
            RefreshTranslateModelState();
        }
    }

    /// <summary>删除已下载的模型，释放磁盘空间。</summary>
    private void OnRemoveModels(object sender, RoutedEventArgs e)
    {
        ModelDownloadService.RemoveDirection(true);
        ModelDownloadService.RemoveDirection(false);
        ModelProgressText.Text = "已删除全部离线翻译模型。";
        RefreshTranslateModelState();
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
        Mount(CopyAfterCaptureHost, _copyAfterCapture);
        Mount(OverwriteOnEditHost, _overwriteOnEdit);
        Mount(NoteBoldHost, _noteBold);
        Mount(NoteItalicHost, _noteItalic);
        Mount(AutoCopyAfterOcrHost, _autoCopyAfterOcr);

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

    private void UpdateNoteFontSizeLabel()
    {
        var size = (int)NoteFontSize.Value;
        NoteFontSizeLabel.Text = $"便笺字号：{size}（9~16，越大字越多但越挤）";
    }

    /// <summary>滑块标签：同时给出百分比和换算后的 DIP，用户不用自己算。</summary>
    private void UpdateHeightLimitLabel()
    {
        var percent = (int)HeightLimit.Value;
        // 换算规则只在 PegLayout 定义一份，标签必须用它，否则标签和实际尺寸会漂移。
        HeightLimitLabel.Text = $"图片最大高度：{percent}%（≈{PegLayout.MaxFrameHeight(percent):0} DIP）";
    }

    /// <summary>弹出停留时间的标签：秒 + 换算后的毫秒，与引擎实际用的值一致。</summary>
    private void UpdateDwellLabel()
    {
        var seconds = DwellTime.ClampSeconds(DwellSlider.Value);
        DwellLabel.Text = $"弹出停留时间：{seconds:0.0} 秒（{DwellTime.DwellMs(seconds)} ms）";
    }

    /// <summary>
    /// 一键恢复默认：只把滑块拨回默认值，**不自动保存**（保持"改完要点保存"的一致流程，
    /// 避免绕过保存时的热键/注册表校验与回滚）。
    /// </summary>
    private void OnResetDwell(object sender, RoutedEventArgs e) =>
        DwellSlider.Value = DwellTime.DefaultSeconds;

    private void UpdateLineColorHint()
    {
        var index = Math.Clamp(LineColor.SelectedIndex, 0, Hints.Length - 1);
        LineColorHint.Text = Hints[index];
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

            LaunchAtLogin = _launchAtLogin.IsOn,
            CloseAction = closed,

            AutoShowOnScreenshot = _autoShowShot.IsOn,
            AutoShowOnCopy = _autoShowCopy.IsOn,
            TextToLine = _textToLine.IsOn,
            CopyAfterCapture = _copyAfterCapture.IsOn,
            OverwriteOnEdit = _overwriteOnEdit.IsOn,

            LineCapacity = CloseActionValue.ClampCapacity((int)MaxShots.Value),
            // MaxShots 保留为 LineCapacity 的别名，两者写同一个值，避免旧代码读到默认 100
            MaxShots = CloseActionValue.ClampCapacity((int)MaxShots.Value),
            VisibleCount = (int)VisibleCount.Value,
            ClearHours = int.TryParse(ClearHours.Text.Trim(), out var ch)
                ? Math.Clamp(ch, 0, 24 * 365) : _settings.ClearHours,
            TtlMinutes = int.TryParse(Ttl.Text.Trim(), out var t)
                ? Math.Clamp(t, 0, 1440) : _settings.TtlMinutes,
            WriteTempFiles = _settings.WriteTempFiles,
            Language = _settings.Language,

            HeightLimitPercent = Math.Clamp((int)HeightLimit.Value, HeightLimitMin, HeightLimitMax),
            NoteFontFamily = (NoteFont.SelectedItem as string) ?? _settings.NoteFontFamily,
            NoteFontSize = PegLayout.NoteFontSize((int)NoteFontSize.Value),
            NoteBold = _noteBold.IsOn,
            NoteItalic = _noteItalic.IsOn,
            LineColorMode = Modes[Math.Clamp(LineColor.SelectedIndex, 0, Modes.Length - 1)],
            LineDwellSeconds = DwellTime.ClampSeconds(DwellSlider.Value),

            // v1.2.2
            AutoCopyAfterOcr = _autoCopyAfterOcr.IsOn,
            TranslateThreadLimit = (int)TranslateThreads.Value,
        };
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
            Warn("热键格式不对，例如 Ctrl+Alt+S。");
            Rollback();
            return false;
        }

        if (!_applyHotkeys(next))
        {
            Warn("热键被其他程序占用了，换一个试试。");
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

        // v1.2.2：翻译线程上限是会话级运行参数，保存成功即生效（重建推理会话）。
        ApplyTranslationPerformance();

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

    private static void Warn(string message) =>
        MessageBox.Show(message, "窗拍", MessageBoxButton.OK, MessageBoxImage.Warning);
}
