namespace Sillshot.Core.Storage;

/// <summary>统一媒体资产种类（为未来录屏预留 ScreenRecording，不引入任何视频依赖）。</summary>
public enum MediaKind
{
    Screenshot,
    LongScreenshot,
    EditedImage,
    TextNote,
    ScreenRecording,
}

/// <summary>图片存储模式。</summary>
public enum StorageMode
{
    /// <summary>智能缓存：原图异步落盘本地会话缓存，内存仅留缩略图与 LRU 热点原图。</summary>
    SmartCache,

    /// <summary>仅内存模式：不将图片写入本地磁盘，适合强隐私需求。</summary>
    MemoryOnly,
}

/// <summary>存储模式字符串归一化与展示（进 settings.json）。</summary>
public static class StorageModeValue
{
    public const string Smart = "smart";
    public const string Memory = "memory";

    public static StorageMode Parse(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v == Memory ? StorageMode.MemoryOnly : StorageMode.SmartCache;
    }

    public static string Normalize(string? value) =>
        Parse(value) == StorageMode.MemoryOnly ? Memory : Smart;

    public static string ToConfigString(StorageMode mode) =>
        mode == StorageMode.MemoryOnly ? Memory : Smart;

    public static string Describe(StorageMode mode) => mode switch
    {
        StorageMode.MemoryOnly => "仅内存模式",
        _ => "智能缓存（推荐）",
    };

    public static string Describe(string? value) => Describe(Parse(value));
}

/// <summary>内存缓存预算策略。</summary>
public enum MemoryProfile
{
    Eco,
    Balanced,
    Performance,
}

/// <summary>可回收图片缓存的内存预算（字节）。</summary>
public readonly record struct MemoryBudget(long FullImageBytes, long ThumbnailBytes);

/// <summary>内存策略字符串归一化与预算映射。</summary>
public static class MemoryProfileValue
{
    public const string Eco = "eco";
    public const string Balanced = "balanced";
    public const string Performance = "performance";

    private const long Mb = 1024L * 1024L;

    public static MemoryProfile Parse(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v switch
        {
            Eco => MemoryProfile.Eco,
            Performance => MemoryProfile.Performance,
            _ => MemoryProfile.Balanced,
        };
    }

    public static string Normalize(string? value) => Parse(value) switch
    {
        MemoryProfile.Eco => Eco,
        MemoryProfile.Performance => Performance,
        _ => Balanced,
    };

    public static string ToConfigString(MemoryProfile profile) => profile switch
    {
        MemoryProfile.Eco => Eco,
        MemoryProfile.Performance => Performance,
        _ => Balanced,
    };

    public static MemoryBudget GetBudget(MemoryProfile profile) => profile switch
    {
        MemoryProfile.Eco => new MemoryBudget(32 * Mb, 16 * Mb),
        MemoryProfile.Performance => new MemoryBudget(128 * Mb, 64 * Mb),
        _ => new MemoryBudget(64 * Mb, 32 * Mb),
    };

    public static MemoryBudget GetBudget(string? value) => GetBudget(Parse(value));

    public static string Describe(MemoryProfile profile) => profile switch
    {
        MemoryProfile.Eco => "节能（32 MB / 16 MB）",
        MemoryProfile.Performance => "高性能（128 MB / 64 MB）",
        _ => "均衡（64 MB / 32 MB，默认）",
    };

    public static string Describe(string? value) => Describe(Parse(value));
}

/// <summary>磁盘与内存缓存占用快照。</summary>
public readonly record struct StorageUsageSnapshot(
    long OriginalsBytes,
    long EditedBytes,
    long ThumbnailsBytes,
    long DragBytes,
    long TotalBytes,
    long LimitBytes,
    int AssetCount,
    long FullCacheBytes,
    long ThumbCacheBytes,
    int FullCacheCount,
    int ThumbCacheCount,
    bool DiskFallbackActive,
    string? DiskFallbackReason);

/// <summary>统一媒体资产抽象（未来可扩展录屏等非位图媒体）。</summary>
public interface IMediaAsset
{
    Guid Id { get; }
    MediaKind Kind { get; }
    DateTime CreatedAt { get; }
    int PixelWidth { get; }
    int PixelHeight { get; }
    long ApproxFullBytes { get; }
    string? DiskPath { get; }
}
