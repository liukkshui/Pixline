namespace Sillshot.Core;

/// <summary>
/// <see cref="ClipboardWatcher"/> 的纯判定逻辑，抽出来便于单元测试（真实剪贴板/序列号
/// 不适合单测）：自产抑制、同文/同图去重、空白过滤、超长截断与小图标过滤都在这。
/// </summary>
public sealed class ClipboardPolicy
{
    /// <summary>便笺正文上限：超长文本只保留前这么多字，与 brief 的 2000 一致。</summary>
    public const int MaxTextLength = 2000;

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
    public string? Evaluate(string? rawText, DateTime suppressTextUntilUtc)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        var now = _clock.Now;
        if (now < suppressTextUntilUtc) return null;   // 本程序刚自产，忽略本轮
        if (rawText == _lastRawText && now - _lastRawAt < DedupeWindow) return null;

        _lastRawText = rawText;
        _lastRawAt = now;

        return rawText.Length > MaxTextLength ? rawText[..MaxTextLength] : rawText;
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
