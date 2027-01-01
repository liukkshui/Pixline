namespace Sillshot.Core;

/// <summary>剪贴板文本评估详细结果。</summary>
public readonly record struct ClipboardTextEvaluation(
    string? Text,
    bool WasTruncated,
    int OriginalLength);

/// <summary>
/// <see cref="ClipboardWatcher"/> 的纯判定逻辑，抽出来便于单元测试（真实剪贴板/序列号
/// 不适合单测）：自产抑制、同文/同图去重、空白过滤、大容量安全保护与小图标过滤都在这。
/// </summary>
public sealed class ClipboardPolicy
{
    /// <summary>
    /// 便笺正文安全容量上限：取消旧版 2000 字截断，支持 100,000+ 字正常长便笺完整保存，
    /// 仅在超过 500,000 字极端体量时触发安全容量保护并提示用户。
    /// </summary>
    public const int MaxTextLength = NoteTextPolicy.SafetyMaxTextLength;

    /// <summary>短于这个边长的图片视为图标或追踪像素，不上绳。</summary>
    public const int MinImageSidePx = 16;

    private static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(5);

    private readonly IClock _clock;
    private string? _lastRawText;
    private DateTime _lastRawAt = DateTime.MinValue;
    private ulong _lastImageSignature;
    private bool _hasLastImage;
    private DateTime _lastImageAt = DateTime.MinValue;

    public ClipboardPolicy(IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    /// <summary>
    /// 判定一段剪贴板文本是否应上绳。<paramref name="suppressTextUntilUtc"/> 为自产抑制
    /// 截止时刻。返回可写入的文本或 null。
    /// </summary>
    public string? Evaluate(string? rawText, DateTime suppressTextUntilUtc) =>
        EvaluateDetailed(rawText, suppressTextUntilUtc).Text;

    /// <summary>
    /// 判定剪贴板文本是否应入库，并明确告知是否因触发极端容量保护而被安全截断。
    /// </summary>
    public ClipboardTextEvaluation EvaluateDetailed(string? rawText, DateTime suppressTextUntilUtc)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return default;

        var now = _clock.Now;
        if (now < suppressTextUntilUtc) return default;   // 本程序刚自产，忽略本轮
        if (rawText == _lastRawText && now - _lastRawAt < DedupeWindow) return default;

        _lastRawText = rawText;
        _lastRawAt = now;

        var fit = NoteTextPolicy.TruncateSafely(rawText, MaxTextLength, out var truncated);
        return new ClipboardTextEvaluation(fit, truncated, rawText.Length);
    }

    /// <summary>
    /// 判定一张剪贴板图片是否应上绳/入库：
    /// 1. 过滤小于 <see cref="MinImageSidePx"/> 的图标/装饰图；
    /// 2. 自产精准抑制：仅在抑制窗口内且（无自产指纹记录或与自产指纹一致）时跳过，
    ///    允许用户在刚截图后立刻去外部复制另一张新图；
    /// 3. 外部同图防抖：5 秒内且上一张仍在绳上时跳过；超出 5 秒或已被移除后允许再次复制上绳。
    /// </summary>
    public bool EvaluateImage(
        ulong signature,
        int pixelWidth,
        int pixelHeight,
        DateTime suppressImageUntil,
        ulong lastSelfImageSignature,
        bool previousStillOnLine)
    {
        if (pixelWidth < MinImageSidePx || pixelHeight < MinImageSidePx) return false;

        var now = _clock.Now;
        if (now < suppressImageUntil && (lastSelfImageSignature == 0 || signature == lastSelfImageSignature))
        {
            return false;
        }

        if (_hasLastImage && signature == _lastImageSignature && previousStillOnLine && (now - _lastImageAt) < DedupeWindow)
        {
            return false;
        }

        _hasLastImage = true;
        _lastImageSignature = signature;
        _lastImageAt = now;
        return true;
    }
}
