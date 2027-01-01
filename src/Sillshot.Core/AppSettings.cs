namespace Sillshot.Core;

using System.Text.Json.Serialization;
using Sillshot.Core.Storage;

/// <summary>运行时设置；存成 JSON，TokenStore 从 %APPDATA%\Sillshot\settings.json 读取。</summary>
public sealed class AppSettings
{
    public string HotkeyCapture { get; set; } = "Alt+Z";
    public string HotkeyToggleLine { get; set; } = "Ctrl+Alt+T";

    /// <summary>长截图浮窗：auto 自动识别，standard 标准，stream 虚拟屏兼容。</summary>
    public string ScrollDisplayMode { get; set; } = "auto";
    public string ColorCopyKey { get; set; } = "V";
    public string HotkeyScrollCapture { get; set; } = "Alt+C";
    public int MaxShots { get; set; } = 100;    // 上限（兼容旧名，语义=上限）
    [JsonIgnore]  // 别名；持久化走底层 MaxShots，避免序列化时 setter 反把值 clamp 回 50
    public int MaxItems { get => MaxShots; set => MaxShots = Math.Clamp(value, 50, 500); }
    public int VisibleCount { get; set; } = 5;

    /// <summary>历史记录网格的缩略图档位：0 小、1 标准、2 大。旧配置默认使用标准。</summary>
    private int _historyThumbnailSize = 1;
    public int HistoryThumbnailSize
    {
        get => _historyThumbnailSize;
        set => _historyThumbnailSize = value is >= 0 and <= 2 ? value : 1;
    }

    public bool HistoryOldestFirst { get; set; }

    /// <summary>首页窗口记忆宽度（DIP）；0 表示尚未手动调整，启动时按屏幕自动适配。</summary>
    public double HomeWindowWidth { get; set; }

    /// <summary>首页窗口记忆高度（DIP）；0 表示尚未手动调整，启动时按屏幕自动适配。</summary>
    public double HomeWindowHeight { get; set; }

    /// <summary>首页窗口关闭/隐藏前是否处于最大化状态。</summary>
    public bool HomeWindowMaximized { get; set; }

    public int ClearHours { get; set; } = 12;
    public int TtlMinutes { get; set; } = 30;
    public bool WriteTempFiles { get; set; } = true;
    public bool LaunchAtLogin { get; set; }
    public string Language { get; set; } = "zh-CN";

    // --- v3.0 ---

    /// <summary>截图落库后是否自动让晾衣绳弹出。</summary>
    public bool AutoShowOnScreenshot { get; set; } = true;

    /// <summary>复制文本落库后是否自动让晾衣绳弹出（与截图开关分开）。</summary>
    public bool AutoShowOnCopy { get; set; } = true;

    /// <summary>相框最大高度占条子总高（<see cref="PegLayout.LineHeight"/>）的百分比；20~90 由 UI 约束。</summary>
    public int HeightLimitPercent { get; set; } = 40;

    /// <summary>便笺字体族；实际使用时经 <see cref="Animation.PickFontFamily"/> 校验回退。</summary>
    public string NoteFontFamily { get; set; } = "Microsoft YaHei UI";

    /// <summary>便笺字号；读取后经 <see cref="PegLayout.NoteFontSize"/> 夹到 9~16。</summary>
    public int NoteFontSize { get; set; } = 11;

    public bool NoteBold { get; set; }

    public bool NoteItalic { get; set; }

    /// <summary>
    /// 绳子/夹子配色：<c>auto</c>=按桌面亮度自动切；<c>light</c>=固定亮色；
    /// <c>dark</c>=固定暗色；<c>grey</c>=固定中性灰（双色描边，深浅背景都看得清）。
    /// </summary>
    public string LineColorMode { get; set; } = LineColorModeValue.Auto;

    /// <summary>
    /// 绳子粗细档位：<c>thin</c>=细（0.8×）；<c>normal</c>=标准（1.0×，默认）；<c>thick</c>=粗（1.2×）。
    /// 旧配置文件缺少此字段时自动回退为标准。
    /// </summary>
    public string RopeThickness { get; set; } = RopeThicknessValue.Normal;

    // --- v0.3.1 ---

    /// <summary>
    /// 晾衣绳弹出后的「停留时间」（秒）：这段时间内即使光标不在绳上也不会收起，
    /// 留出看见刚截的图/刚复制文本的时间。读取后经 <see cref="DwellTime.ClampSeconds"/> 夹紧。
    /// 旧 settings.json 缺这一项时读成默认 1.5 秒。
    /// </summary>
    public double LineDwellSeconds { get; set; } = DwellTime.DefaultSeconds;

    // --- v1.0 首页与行为开关 ---

    /// <summary>
    /// 复制文本时是否也挂到绳子上（v1.0，默认开）。
    ///
    /// 关掉后复制文字只进首页的历史记录，不再自动占一格绳子位——
    /// 有人只拿绳子放截图，文字卡片对他纯属干扰。
    /// 默认开是为了不改变升级前的既有行为。
    /// </summary>
    public bool TextToLine { get; set; } = true;

    /// <summary>
    /// 复制照片时是否挂到绳子上（v1.2.6，默认开）。
    ///
    /// 覆盖「在别的程序里复制的图」：浏览器右键复制图片、文件管理器 Ctrl+C、
    /// 微信/QQ 复制图片，落到剪贴板后都会被 <see cref="Services.ClipboardWatcher"/>
    /// 捡起来挂到绳子最左边。默认开是因为复制一张图就是想用它，
    /// 不该再要求用户回绳子手动粘一次。
    ///
    /// 与本程序自己复制出去的图无关：那些图由
    /// <see cref="Services.ClipboardService.SuppressImageUntil"/> 抑制，不会一图两挂。
    /// </summary>
    public bool ImageToLine { get; set; } = true;

    /// <summary>
    /// 编辑标注完成后，是否用编辑结果**覆盖**绳子上那张原图（v1.0，默认开）。
    ///
    /// 开着 = 老行为：原地换图，绳子上仍是同一格。
    /// 关掉 = 原图留在绳子原位不动，编辑结果作为**新的一格**上绳，
    ///        两版可以并排对比。
    /// 无论开关如何，编辑成品都会进首页的「已编辑照片」，
    /// 而原图始终留在「历史记录」里（v1.0 的分层约定）。
    /// </summary>
    public bool OverwriteOnEdit { get; set; } = true;

    /// <summary>
    /// 截图落库后是否自动把图放进剪贴板（v1.0，默认开）。
    ///
    /// 默认开是沿用截图工具的惯例：截完就能直接 Ctrl+V 粘贴。
    /// 关掉后需要手动右键「复制」。
    /// </summary>
    public bool CopyAfterCapture { get; set; } = true;

    /// <summary>
    /// 单击晾衣绳上的图片时是否自动复制原图到剪贴板（v1.3.1，默认关闭）。
    /// 旧配置文件缺少此字段时默认 false，避免单击误触覆盖剪贴板。
    /// </summary>
    public bool CopyImageOnSingleClick { get; set; } = false;

    /// <summary>
    /// 点击首页关闭按钮时的行为（v1.0）。
    /// 取值见 <see cref="CloseActionValue"/>；默认 <c>ask</c>（每次弹窗问）。
    /// 用户在弹窗里勾了「下次不再提示」后，这里会被写成具体动作。
    /// </summary>
    public string CloseAction { get; set; } = CloseActionValue.Ask;

    /// <summary>
    /// 绳子上的图文最大张数。
    ///
    /// v1.0 起 UI 滑块上限从 500 收到 30（用户要求）。这里同时把默认值降到 30，
    /// 因为「最大张数」在 v1.0 的语义是**绳子同时挂多少**，
    /// 而历史记录另有自己的容量（不进绳子）。
    /// 读取时仍夹到 [1,30]，旧配置里的 100 会被拉到 30。
    /// </summary>
    public int LineCapacity { get; set; } = 30;

    /// <summary>
    /// 叠放组纵向展开时的同时可见上限（v1.2.5）。
    /// 默认 4 张，可选 2–6 张；超出部分展开后用滚轮纵向预览（ExpandViewport 翻页）。
    /// </summary>
    public int StackExpandVisibleMax { get; set; } = StackExpandLimit.Default;

    // --- v1.2.8.2 轻量化存储与缓存 ---

    /// <summary>图片存储模式：smart（智能缓存，推荐）/ memory（仅内存模式）。</summary>
    public string StorageMode { get; set; } = StorageModeValue.Smart;

    /// <summary>用户是否显式选择过存储模式；为 false 且 WriteTempFiles 为 false 时按仅内存模式兼容处理。</summary>
    public bool StorageModeExplicit { get; set; }

    /// <summary>内存使用策略：eco / balanced / performance。</summary>
    public string MemoryProfile { get; set; } = MemoryProfileValue.Balanced;

    /// <summary>磁盘缓存上限（MB），默认 2048 MB（2 GB）。</summary>
    public int DiskCacheLimitMb { get; set; } = 2048;

    /// <summary>自定义缓存根目录；为空时使用 %LOCALAPPDATA%\Sillshot\cache。</summary>
    public string CustomCacheDirectory { get; set; } = string.Empty;

    // --- v1.2.8.3 便笺配色与动态效果 ---

    /// <summary>便笺配色模式：auto（自动避重配色）/ fixed（固定使用用户选定颜色）。</summary>
    public string NoteColorMode { get; set; } = NoteColorModeValue.Auto;

    /// <summary>固定模式下的便笺默认颜色键（butter / mist / mint / lavender / sakura / cloud）。</summary>
    public string FixedNoteColor { get; set; } = NotePalette.Butter;

    /// <summary>全局动态效果开关（开 / 关；关闭时与系统减少动画一致自动简化）。</summary>
    public bool EnableDynamicEffects { get; set; } = true;

    /// <summary>全屏应用或打游戏（含无边框全屏与锁鼠状态）时自动暂停顶边与复制自动弹出。</summary>
    public bool PauseInFullscreenGame { get; set; } = true;

    /// <summary>解析实际生效的存储模式（兼顾老版本关闭临时文件的隐私偏好）。</summary>
    public StorageMode ResolveEffectiveStorageMode()
    {
        if (!StorageModeExplicit && !WriteTempFiles)
            return Storage.StorageMode.MemoryOnly;
        return StorageModeValue.Parse(StorageMode);
    }

    public static int ClampDiskCacheLimitMb(int mb) => Math.Clamp(mb, 256, 16384);
}

/// <summary>关闭行为的取值与解析（字符串进 JSON，集中管避免魔法值散落）。</summary>
public static class CloseActionValue
{
    /// <summary>每次关闭都弹窗询问。</summary>
    public const string Ask = "ask";

    /// <summary>收起到托盘（程序继续在后台，热键仍可用）。</summary>
    public const string MinimizeToTray = "tray";

    /// <summary>直接退出程序。</summary>
    public const string Exit = "exit";

    /// <summary>合法上限：绳子同时挂多少张。</summary>
    public const int MaxLineCapacity = 30;

    /// <summary>解析用户填的字符串；无法识别时回退到 ask（最安全：不会让用户意外退出）。</summary>
    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            Exit => Exit,
            MinimizeToTray => MinimizeToTray,
            _ => Ask,
        };
    }

    /// <summary>给设置界面用的中文标签。</summary>
    public static string Describe(string value) => Normalize(value) switch
    {
        Exit => "直接退出程序",
        MinimizeToTray => "收起到托盘继续运行",
        _ => "每次询问我",
    };

    /// <summary>把用户输入的张数夹进合法区间 [1, <see cref="MaxLineCapacity"/>]。</summary>
    public static int ClampCapacity(int value) =>
        Math.Clamp(value, 1, MaxLineCapacity);
}

/// <summary>
/// 叠放展开纵向上限的取值域（v1.2.5）：默认 4 张、可选 2–6 张（硬性约束）。
/// </summary>
public static class StackExpandLimit
{
    public const int Default = 4;
    public const int Min = 2;
    public const int Max = 6;

    /// <summary>把任意输入夹进 [2,6]；旧配置里的非法值也走这里兜底。</summary>
    public static int Clamp(int value) => Math.Clamp(value, Min, Max);
}

/// <summary>配色模式的取值与解析（字符串进 JSON，这里集中管，免得各处散落魔法值）。</summary>
public static class LineColorModeValue
{
    public const string Auto = "auto";
    public const string Light = "light";
    public const string Dark = "dark";
    public const string Grey = "grey";

    /// <summary>解析用户填的字符串；无法识别时回退到 auto。</summary>
    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            Light => Light,
            Dark => Dark,
            Grey => Grey,
            _ => Auto,
        };
    }

    /// <summary>给设置界面用的中文标签。</summary>
    public static string Describe(string value) => Normalize(value) switch
    {
        Light => "固定亮色",
        Dark => "固定暗色",
        Grey => "中性灰（推荐，深浅背景都清楚）",
        _ => "自动识别桌面深浅",
    };
}

/// <summary>绳子粗细三档（细 -20% / 标准默认 / 粗 +20%）。</summary>
public static class RopeThicknessValue
{
    public const string Thin = "thin";
    public const string Normal = "normal";
    public const string Thick = "thick";

    public const double ThinScale = 0.80;
    public const double NormalScale = 1.00;
    public const double ThickScale = 1.20;

    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            Thin => Thin,
            Thick => Thick,
            _ => Normal,
        };
    }

    public static double ScaleFor(string? value) => Normalize(value) switch
    {
        Thin => ThinScale,
        Thick => ThickScale,
        _ => NormalScale,
    };
}
