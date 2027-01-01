using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.Storage;

/// <summary>图片资产句柄：被 ShotStore / HistoryStore / EditedStore 共享并独立计数引用。</summary>
public sealed partial class ImageAssetHandle : IMediaAsset
{
    private readonly MediaAssetManager _manager;

    public Guid Id { get; }
    public MediaKind Kind { get; }
    public DateTime CreatedAt { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public long ApproxFullBytes { get; }
    public string? DiskPath => _manager.GetDiskPath(Id);
    public bool IsSmartCacheManaged => _manager.StorageMode == StorageMode.SmartCache;

    internal ImageAssetHandle(
        MediaAssetManager manager,
        Guid id,
        MediaKind kind,
        DateTime createdAt,
        int pixelWidth,
        int pixelHeight,
        long approxFullBytes)
    {
        _manager = manager;
        Id = id;
        Kind = kind;
        CreatedAt = createdAt;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        ApproxFullBytes = approxFullBytes;
    }

    public BitmapSource? GetFullImage() => _manager.GetFullImage(Id);

    public BitmapSource? GetThumbnail(
        int maxPixelWidth,
        int maxPixelHeight,
        PegCrop cropHint = PegCrop.None,
        string category = "thumb") =>
        _manager.GetThumbnail(Id, maxPixelWidth, maxPixelHeight, cropHint, category);

    /// <summary>纯内存 O(1) 同步尝试命中已缓存缩略图（绝不触发磁盘 I/O 或同步解码，供 UI 避免首帧空白闪烁）。</summary>
    public BitmapSource? TryGetCachedThumbnail(
        int maxPixelWidth,
        int maxPixelHeight,
        PegCrop cropHint = PegCrop.None,
        string category = "thumb") =>
        _manager.TryGetCachedThumbnail(Id, maxPixelWidth, maxPixelHeight, cropHint, category);

    public BitmapSource? GetPanPreview(PegCrop crop) => _manager.GetPanPreview(Id, crop);

    public string? GetOrCreateDragFile(bool allowTempFile) =>
        _manager.GetOrCreateDragFile(Id, allowTempFile);

    public IDisposable AcquireUsageLock() => _manager.AcquireUsageLock(Id);

    internal void Retain() => _manager.Retain(Id);
    internal void Release() => _manager.Release(Id);
}

/// <summary>
/// 统一媒体与图片缓存管理器（v1.2.8.2）：
/// 原图异步原子落盘 + 内存分级缩略图缓存 + LRU 热点原图缓存 + 引用计数与异常降级。
/// </summary>
public sealed partial class MediaAssetManager : IDisposable
{
    private readonly record struct ThumbKey(Guid AssetId, string Variant, int BucketWidth, int Height = 0, PegCrop Crop = PegCrop.None, string Category = "pan");

    private sealed class AssetRecord
    {
        public required Guid Id { get; init; }
        public required MediaKind Kind { get; init; }
        public required DateTime CreatedAt { get; init; }
        public required int PixelWidth { get; init; }
        public required int PixelHeight { get; init; }
        public required long ApproxFullBytes { get; init; }
        public string? DiskPath { get; set; }
        public long DiskBytes { get; set; }
        public string? DragPath { get; set; }
        public int RefCount { get; set; }
        public int UsageLocks { get; set; }
        public bool PinnedForMemoryOnly { get; set; }
        public bool PinnedForPersist { get; set; }
        public bool Failed { get; set; }
        public bool PendingDelete { get; set; }
        public bool Disposed { get; set; }
    }

    private sealed class UsageLease : IDisposable
    {
        private MediaAssetManager? _owner;
        private readonly Guid _id;

        public UsageLease(MediaAssetManager owner, Guid id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseUsageLock(_id);
        }
    }

    private static readonly int[] ThumbnailBuckets = { 240, 360, 540, 720 };
    private const int PanLongWidth = 360;
    private const int PanWideHeight = 200;
    private const int PanMaxLongSide = 4096;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, AssetRecord> _records = new();
    private readonly LruBitmapCache<Guid> _fullCache;
    private readonly LruBitmapCache<ThumbKey> _thumbCache;
    private readonly Channel<bool> _persistQueue = Channel.CreateBounded<bool>(1);
    private readonly PriorityQueue<(Guid Id,long Bytes),(long Size,long Sequence)> _jobs = new();
    private readonly object _io = new();
    private long _pendingBytes, _diskUsed;
    private readonly PriorityQueue<AssetRecord,long> _deferred = new();
    private long WriteBudget => Math.Max(64L << 20, _fullCache.BudgetBytes * 2);
    public (long Count,long Bytes,long Budget,int Retry,long FullBudget,long ThumbBudget) Health
    {
        get
        {
            lock (_gate) return (_enqueuedWrites - _completedWrites, _pendingBytes, WriteBudget,
                _storageMode == StorageMode.SmartCache ? _records.Values.Count(r => r.PinnedForMemoryOnly) : 0,
                _fullCache.BudgetBytes, _thumbCache.BudgetBytes);
        }
    }
    private readonly Task _persistWorker;
    private readonly CancellationTokenSource _cts = new();

    private DiskCacheLayout _layout;
    private StorageMode _storageMode;
    private MemoryProfile _memoryProfile;
    private long _diskLimitBytes;
    private bool _diskFallbackActive;
    private string? _diskFallbackReason;
    private long _enqueuedWrites;
    private long _completedWrites;
    private long _lastAccessUtcTicks = DateTime.UtcNow.Ticks;
    private bool _disposed;

    public event Action<string>? DiskFallbackOccurred;

    public StorageMode StorageMode
    {
        get { lock (_gate) return _storageMode; }
    }

    public MemoryProfile MemoryProfile
    {
        get { lock (_gate) return _memoryProfile; }
    }

    public long DiskLimitBytes
    {
        get { lock (_gate) return _diskLimitBytes; }
    }

    public string CacheRootDir
    {
        get { lock (_gate) return _layout.RootDir; }
    }

    public bool DiskFallbackActive
    {
        get { lock (_gate) return _diskFallbackActive; }
    }

    public string? DiskFallbackReason
    {
        get { lock (_gate) return _diskFallbackReason; }
    }

    public MediaAssetManager(
        StorageMode storageMode = StorageMode.SmartCache,
        MemoryProfile memoryProfile = MemoryProfile.Balanced,
        long diskLimitBytes = 2048L * 1024L * 1024L,
        string? customCacheDir = null,
        bool cleanOrphansOnStart = true)
    {
        _storageMode = storageMode;
        _memoryProfile = memoryProfile;
        _diskLimitBytes = Math.Max(0, diskLimitBytes);

        var budget = MemoryProfileValue.GetBudget(memoryProfile);
        _fullCache = new LruBitmapCache<Guid>(budget.FullImageBytes);
        _thumbCache = new LruBitmapCache<ThumbKey>(budget.ThumbnailBytes);
        _layout = new DiskCacheLayout(customCacheDir);

        if (_storageMode == StorageMode.SmartCache)
        {
            TryPrepareLayout(_layout, cleanOrphansOnStart);
        }

        _persistWorker = Task.Run(PersistLoopAsync);
    }

    private bool TryPrepareLayout(DiskCacheLayout layout, bool cleanOrphans)
    {
        try
        {
            layout.EnsureDirectoriesAndLock();
            if (cleanOrphans) layout.CleanOrphanSessionsAndStaging();
            return true;
        }
        catch (Exception ex)
        {
            SetDiskFallback($"缓存目录不可用：{ex.Message}");
            return false;
        }
    }

    public ImageAssetHandle RegisterImage(BitmapSource image, MediaKind kind = MediaKind.Screenshot)
    {
        ArgumentNullException.ThrowIfNull(image);

        var frozen = EnsureFrozen(image);
        var actualKind = kind == MediaKind.Screenshot && frozen.PixelHeight > 2L * frozen.PixelWidth
            ? MediaKind.LongScreenshot
            : kind;
        var bytes = EstimateBitmapBytes(frozen);
        var id = Guid.NewGuid();
        var now = DateTime.Now;

        var record = new AssetRecord
        {
            Id = id,
            Kind = actualKind,
            CreatedAt = now,
            PixelWidth = frozen.PixelWidth,
            PixelHeight = frozen.PixelHeight,
            ApproxFullBytes = bytes,
        };

        lock (_gate)
        {
            // A single oversize image may run alone. Never discard a pending original.
            while (!_disposed && _storageMode == StorageMode.SmartCache && _pendingBytes > 0 &&
                   _pendingBytes + bytes > WriteBudget) Monitor.Wait(_gate);
            ObjectDisposedException.ThrowIf(_disposed, this);
            TouchLocked();
            _records[id] = record;
            _fullCache.Put(id, frozen, bytes, "full", pin: true);
            record.PinnedForMemoryOnly = true;
            if (_storageMode == StorageMode.SmartCache)
                _deferred.Enqueue(record, -bytes);
            ScheduleLocked();
        }

        return new ImageAssetHandle(this, id, actualKind, now, frozen.PixelWidth, frozen.PixelHeight, bytes);
    }

    public void Retain(Guid id)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out var record) && !record.PendingDelete)
                record.RefCount++;
        }
    }

    public void Release(Guid id)
    {
        string? diskToDelete = null;
        string? dragToDelete = null;
        bool shouldDelete;

        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record)) return;
            if (record.RefCount > 0) record.RefCount--;
            if (record.RefCount > 0) return;

            record.PendingDelete = true;
            if (record.UsageLocks > 0) return;

            shouldDelete = FinalizeDeleteLocked(record, out diskToDelete, out dragToDelete);
        }

        if (shouldDelete)
            DeleteFilesAsync(diskToDelete, dragToDelete);
    }

    public IDisposable AcquireUsageLock(Guid id)
    {
        lock (_gate)
        {
            TouchLocked();
            if (_records.TryGetValue(id, out var record))
            {
                record.UsageLocks++;
                _fullCache.Pin(id);
            }
        }
        return new UsageLease(this, id);
    }

    private void ReleaseUsageLock(Guid id)
    {
        string? diskToDelete = null;
        string? dragToDelete = null;
        bool shouldDelete = false;

        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record)) return;
            if (record.UsageLocks > 0) record.UsageLocks--;
            _fullCache.Unpin(id);

            if (record.PendingDelete && record.UsageLocks == 0)
                shouldDelete = FinalizeDeleteLocked(record, out diskToDelete, out dragToDelete);
        }

        if (shouldDelete)
            DeleteFilesAsync(diskToDelete, dragToDelete);
    }

    private bool FinalizeDeleteLocked(AssetRecord record, out string? diskToDelete, out string? dragToDelete)
    {
        if (record.Disposed)
        {
            diskToDelete = null;
            dragToDelete = null;
            return false;
        }
        record.Disposed = true;
        _records.Remove(record.Id);
        if (record.Failed && !_records.Values.Any(r => r.Failed))
        {
            _diskFallbackActive = false;
            _diskFallbackReason = null;
        }
        _diskUsed = Math.Max(0, _diskUsed - record.DiskBytes);
        _fullCache.Remove(record.Id);
        _thumbCache.RemoveWhere(k => k.AssetId == record.Id);
        diskToDelete = record.DiskPath;
        dragToDelete = record.DragPath;
        record.DiskPath = null;
        record.DragPath = null;
        return diskToDelete is not null || dragToDelete is not null;
    }

    private static void DeleteFilesAsync(string? diskPath, string? dragPath)
    {
        _ = Task.Run(() =>
        {
            DiskCacheLayout.TryDeleteFile(diskPath);
            DiskCacheLayout.TryDeleteFile(dragPath);
        });
    }

    public string? GetDiskPath(Guid id)
    {
        lock (_gate)
        {
            return _records.TryGetValue(id, out var record) ? record.DiskPath : null;
        }
    }

    public BitmapSource? GetFullImage(Guid id)
    {
        Touch();
        if (_fullCache.TryGet(id, out var cached) && cached is not null)
            return cached;

        string? diskPath;

        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed) return null;
            diskPath = record.DiskPath;
            if (_fullCache.TryGet(id, out cached)) return cached;
        }

        if (string.IsNullOrEmpty(diskPath))
            return null;

        var decoded = LoadFullFromDisk(diskPath);
        if (decoded == null)
        {
            if (_fullCache.TryGet(id, out var updated)) return updated;
            if (GetDiskPath(id) is { } changed && changed != diskPath) decoded = LoadFullFromDisk(changed);
        }
        if (decoded is null) return null;

        var bytes = EstimateBitmapBytes(decoded);
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var current)) return null;
            if (_fullCache.TryGet(id, out cached)) return cached;
            _fullCache.Put(id, decoded, bytes, "full", pin: current.UsageLocks > 0);
            for (var i = 1; i < current.UsageLocks; i++) _fullCache.Pin(id);
        }
        return decoded;
    }

    /// <summary>
    /// 纯内存 O(1) 同步查缩略图缓存（零磁盘 I/O、零解码）。
    /// 优先命中指定 category；若未命中，自动复用同尺寸同裁剪桶的 "home"/"line"/"thumb" 共享冻结缩略图，
    /// 避免同一张图片在晾衣绳、主页和拖拽虚影之间重复解码。
    /// </summary>
    public BitmapSource? TryGetCachedThumbnail(
        Guid id,
        int maxPixelWidth,
        int maxPixelHeight,
        PegCrop cropHint = PegCrop.None,
        string category = "thumb")
    {
        var bucketW = PickBucketWidth(Math.Max(64, maxPixelWidth));
        var h = Math.Max(64, maxPixelHeight);
        var variant = cropHint switch
        {
            PegCrop.Tall or PegCrop.Vertical => "cover-v",
            PegCrop.Wide or PegCrop.Horizontal => "cover-h",
            _ => "fit",
        };

        var key = new ThumbKey(id, variant, bucketW, h, cropHint, ThumbnailFamily(category));
        return _thumbCache.TryGet(key, out var cached) ? cached : null;
    }

    // 共享像素键，但保留创建者的淘汰类别，避免改变主页隐藏时的回收策略。
    private static string ThumbnailFamily(string category) =>
        category is "thumb" or "home" or "line" or "peg" ? "thumb" : category;

    internal static object ThumbnailRequestKey(Guid id, int width, int height, PegCrop crop, string category) =>
        (id, "thumb", PickBucketWidth(Math.Max(64, width)), Math.Max(64, height), crop, ThumbnailFamily(category));

    public BitmapSource? GetThumbnail(
        Guid id,
        int maxPixelWidth,
        int maxPixelHeight,
        PegCrop cropHint = PegCrop.None,
        string category = "thumb")
    {
        Touch();
        var bucketW = PickBucketWidth(Math.Max(64, maxPixelWidth));
        var variant = cropHint switch
        {
            PegCrop.Tall or PegCrop.Vertical => "cover-v",
            PegCrop.Wide or PegCrop.Horizontal => "cover-h",
            _ => "fit",
        };
        var key = new ThumbKey(id, variant, bucketW, Math.Max(64, maxPixelHeight), cropHint, ThumbnailFamily(category));

        if (_thumbCache.TryGet(key, out var cached) && cached is not null)
            return cached;

        string? diskPath;
        int srcW, srcH;
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed) return null;
            diskPath = record.DiskPath;
            srcW = record.PixelWidth;
            srcH = record.PixelHeight;
        }

        BitmapSource? thumb = null;
        if (_fullCache.TryGet(id, out var inMemory) && inMemory is not null)
        {
            thumb = CreateThumbnailFromSource(inMemory, bucketW, Math.Max(64, maxPixelHeight), cropHint);
        }
        else if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
        {
            thumb = CreateThumbnailFromDisk(diskPath, srcW, srcH, bucketW, Math.Max(64, maxPixelHeight), cropHint);
        }

        if (thumb is null) return null;

        var bytes = EstimateBitmapBytes(thumb);
        lock (_gate) if (_records.ContainsKey(id)) _thumbCache.Put(key, thumb, bytes, category);
        return thumb;
    }

    public BitmapSource? GetPanPreview(Guid id, PegCrop crop)
    {
        Touch();
        var vertical = crop is PegCrop.Tall or PegCrop.Vertical;
        var variant = vertical ? "pan-v" : "pan-h";
        var key = new ThumbKey(id, variant, vertical ? PanLongWidth : PanWideHeight);

        if (_thumbCache.TryGet(key, out var cached) && cached is not null)
            return cached;

        string? diskPath;
        int srcW, srcH;
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed) return null;
            diskPath = record.DiskPath;
            srcW = record.PixelWidth;
            srcH = record.PixelHeight;
        }

        if (srcW <= 0 || srcH <= 0) return null;

        var (targetW, targetH) = ComputePanPreviewSize(srcW, srcH, vertical);

        BitmapSource? preview = null;
        if (_fullCache.TryGet(id, out var inMemory) && inMemory is not null)
        {
            preview = CopyScaledFrozen(inMemory, targetW, targetH);
        }
        else if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
        {
            preview = LoadScaledFromDisk(diskPath, targetW, targetH, srcW, srcH);
        }

        if (preview is null) return null;

        var bytes = EstimateBitmapBytes(preview);
        lock (_gate) if (_records.ContainsKey(id)) _thumbCache.Put(key, preview, bytes, "pan");
        return preview;
    }

    public string? GetOrCreateDragFile(Guid id, bool allowTempFile)
    {
        if (!allowTempFile || StorageMode != StorageMode.SmartCache) return null;
        lock (_io) return CreateDragFileLocked(id);
    }

    private string? CreateDragFileLocked(Guid id)
    {
        if (_disposed || StorageMode != StorageMode.SmartCache) return null;
        Touch();

        string? diskPath;
        string? dragPath;
        DiskCacheLayout layout;
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed) return null;
            diskPath = record.DiskPath;
            dragPath = record.DragPath;
            layout = _layout;
        }

        if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
            return diskPath;

        if (!string.IsNullOrEmpty(dragPath) && File.Exists(dragPath))
            return dragPath;

        var full = GetFullImage(id);
        if (full is null) return null;

        var target = layout.GetDragFilePath(id);
        long remaining;
        lock (_gate) remaining = _diskLimitBytes <= 0 ? long.MaxValue : _diskLimitBytes - _diskUsed;
        if (remaining <= 0 || !layout.WritePngAtomic(full, target, out var dragSize, out _, remaining))
            return null;

        lock (_gate)
        {
            if (_records.TryGetValue(id, out var record) && !record.Disposed)
            {
                record.DragPath = target;
                _diskUsed += dragSize;
            }
        }
        return target;
    }

    public void OnIdleCleanup(TimeSpan idleThreshold, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var lastAccess = new DateTime(Interlocked.Read(ref _lastAccessUtcTicks), DateTimeKind.Utc);
        if (now - lastAccess >= idleThreshold)
            _fullCache.EvictIdleOlderThan(idleThreshold, now);
    }

    public void OnLineRetracted() => _thumbCache.EvictByCategory("pan");

    public void OnHomeHidden() => _thumbCache.EvictByCategory("home");

    public void OnEditorClosed()
    {
        _fullCache.TrimToBudget();
        _thumbCache.TrimToBudget();
    }

    public void OnMemoryPressure()
    {
        _thumbCache.EvictAllUnpinned();
        _fullCache.EvictAllUnpinned();
    }

    public void OnPeriodicMaintenance()
    {
        lock (_io)
        {
            if (_disposed || StorageMode != StorageMode.SmartCache) return;
            _layout.CleanExpiredDragFiles(TimeSpan.FromHours(24));
            var (orig, edit, thumbs, drag) = _layout.ComputeDiskUsage();
            lock (_gate) _diskUsed = orig + edit + thumbs + drag;
            if (_diskFallbackActive) RetryPending();
        }
    }

    public void ClearRebuildableCache()
    {
        DiskCacheLayout layout;
        lock (_gate) layout = _layout;

        _thumbCache.EvictAllUnpinned();
        _fullCache.EvictAllUnpinned();
        layout.ClearRebuildableFiles();
    }

    /// <summary>清空全部当前会话资产与磁盘文件。</summary>
    public void ClearAllSessionAssets()
    {
        List<string?> files = new();
        DiskCacheLayout layout;
        lock (_gate)
        {
            foreach (var record in _records.Values)
            {
                record.Disposed = true;
                files.Add(record.DiskPath);
                files.Add(record.DragPath);
            }
            _records.Clear();
            _diskUsed = 0;
            _deferred.Clear();
            layout = _layout;
        }

        _fullCache.Clear();
        _thumbCache.Clear();
        foreach (var f in files) DiskCacheLayout.TryDeleteFile(f);
        layout.ClearRebuildableFiles();
    }

    public async Task<bool> FlushPendingWritesAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Interlocked.Read(ref _completedWrites) >= Interlocked.Read(ref _enqueuedWrites))
                return true;
            await Task.Delay(15).ConfigureAwait(false);
        }
        return Interlocked.Read(ref _completedWrites) >= Interlocked.Read(ref _enqueuedWrites);
    }

    public StorageUsageSnapshot GetUsageSnapshot()
    {
        DiskCacheLayout layout;
        long limit;
        int assetCount;
        bool fallback;
        string? reason;
        lock (_gate)
        {
            layout = _layout;
            limit = _diskLimitBytes;
            assetCount = _records.Count;
            fallback = _diskFallbackActive;
            reason = _diskFallbackReason;
        }

        var (orig, edit, thumbs, drag) = layout.ComputeDiskUsage();
        return new StorageUsageSnapshot(
            OriginalsBytes: orig,
            EditedBytes: edit,
            ThumbnailsBytes: thumbs,
            DragBytes: drag,
            TotalBytes: orig + edit + thumbs + drag,
            LimitBytes: limit,
            AssetCount: assetCount,
            FullCacheBytes: _fullCache.CurrentBytes,
            ThumbCacheBytes: _thumbCache.CurrentBytes,
            FullCacheCount: _fullCache.Count,
            ThumbCacheCount: _thumbCache.Count,
            DiskFallbackActive: fallback,
            DiskFallbackReason: reason);
    }

    public bool UpdateConfiguration(
        StorageMode mode,
        MemoryProfile profile,
        long diskLimitBytes,
        string? customCacheDir,
        out string? error)
    {
        error = null;
        // Unrelated settings changes must not wait behind a large PNG encode.
        try
        {
            var requested = DiskCacheLayout.ResolveRoot(customCacheDir);
            lock (_gate)
                if (!_disposed && mode == _storageMode && profile == _memoryProfile &&
                    diskLimitBytes == _diskLimitBytes && StringComparer.OrdinalIgnoreCase.Equals(_layout.RootDir, requested))
                    return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        lock (_io)
        lock (_gate)
        {
            DiskCacheLayout? next = null;
            var originals = new Dictionary<Guid, BitmapSource>();
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var root = DiskCacheLayout.ResolveRoot(customCacheDir);
                var replace = mode != _storageMode || !StringComparer.OrdinalIgnoreCase.Equals(root, _layout.RootDir);
                if (!replace && profile == _memoryProfile && diskLimitBytes == _diskLimitBytes) return true;
                if (replace)
                {
                    next = new DiskCacheLayout(customCacheDir);
                    if (mode == StorageMode.SmartCache) next.EnsureDirectoriesAndLock();
                    foreach (var r in _records.Values)
                    {
                        if (mode == StorageMode.MemoryOnly)
                        {
                            if (!_fullCache.TryGet(r.Id, out var image) && r.DiskPath != null)
                                image = LoadFullFromDisk(r.DiskPath);
                            originals.Add(r.Id, image ?? throw new IOException("原图无法读取，未切换存储模式"));
                        }
                        else if (r.DiskPath is { } source)
                        {
                            if (!next.HasSufficientFreeSpace(out var free) || free - r.DiskBytes < DiskCacheLayout.MinFreeDiskBytes)
                                throw new IOException("目标磁盘空间不足");
                            var target = next.GetAssetPath(r.Id, r.Kind);
                            using var input = File.OpenRead(source);
                            using var output = File.Open(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                            input.CopyTo(output);
                            output.Flush(true);
                            input.Position = output.Position = 0;
                            if (output.Length != r.DiskBytes ||
                                !System.Security.Cryptography.SHA256.HashData(input).SequenceEqual(System.Security.Cryptography.SHA256.HashData(output)))
                                throw new IOException("迁移校验失败");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                next?.Dispose();
                error = ex.Message;
                return false;
            }

            // Commit only after every original has a verified destination.
            if (next != null)
            {
                var previous = _layout;
                _layout = next;
                _diskUsed = 0;
                foreach (var r in _records.Values)
                {
                    r.DragPath = null;
                    if (mode == StorageMode.MemoryOnly)
                    {
                        if (!r.PinnedForMemoryOnly && !r.PinnedForPersist)
                        {
                            bool resident = _fullCache.TryGet(r.Id, out _);
                            _fullCache.Put(r.Id, originals[r.Id], r.ApproxFullBytes, "full", pin:true);
                            if (!resident) for (int i = 0; i < r.UsageLocks; i++) _fullCache.Pin(r.Id);
                        }
                        r.PinnedForMemoryOnly = true;
                        r.PinnedForPersist = false;
                        r.DiskPath = null;
                        r.DiskBytes = 0;
                    }
                    else if (r.DiskPath != null)
                    {
                        r.DiskPath = next.GetAssetPath(r.Id,r.Kind);
                        _diskUsed += r.DiskBytes;
                    }
                }
                previous.Dispose();
            }
            if (mode == StorageMode.MemoryOnly)
            {
                Interlocked.Add(ref _completedWrites, _jobs.Count);
                _jobs.Clear();
                _pendingBytes = 0;
            }
            _storageMode = mode;
            _memoryProfile = profile;
            _diskLimitBytes = Math.Max(0, diskLimitBytes);
            var budget = MemoryProfileValue.GetBudget(profile);
            _fullCache.BudgetBytes = budget.FullImageBytes;
            _thumbCache.BudgetBytes = budget.ThumbnailBytes;
            if (mode == StorageMode.MemoryOnly || next != null || _diskFallbackActive)
            {
                _diskFallbackActive = false;
                _diskFallbackReason = null;
                foreach (var r in _records.Values) r.Failed = false;
            }
            RebuildDeferredLocked();
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    public void RetryPending()
    {
        lock (_io)
        {
            if (_disposed || StorageMode != StorageMode.SmartCache || !TryPrepareLayout(_layout, false)) return;
            lock (_gate)
            {
                foreach (var r in _records.Values) r.Failed = false;
                _diskFallbackActive = false;
                _diskFallbackReason = null;
                RebuildDeferredLocked();
            }
        }
    }

    private void RebuildDeferredLocked()
    {
        _deferred.Clear();
        if (_storageMode != StorageMode.SmartCache) return;
        foreach (var r in _records.Values)
            if (r.PinnedForMemoryOnly && !r.Failed) _deferred.Enqueue(r, -r.ApproxFullBytes);
        ScheduleLocked();
    }

    private void ScheduleLocked()
    {
        if (_disposed || _storageMode != StorageMode.SmartCache) return;
        while (_deferred.TryPeek(out var r, out _))
        {
            if (r.Disposed || !r.PinnedForMemoryOnly || r.Failed || r.PendingDelete)
            {
                _deferred.Dequeue();
                continue;
            }
            long size = r.ApproxFullBytes;
            if (_pendingBytes > 0 && _pendingBytes + size > WriteBudget) break;
            _deferred.Dequeue();
            // Transfer ownership of the same pin. Unpinning first can evict the only copy.
            r.PinnedForMemoryOnly = false;
            r.PinnedForPersist = true;
            _pendingBytes += size;
            _jobs.Enqueue((r.Id,size),(-size,Interlocked.Increment(ref _enqueuedWrites)));
            _persistQueue.Writer.TryWrite(true);
        }
    }

    private async Task PersistLoopAsync()
    {
        try
        {
            await foreach (var signal in _persistQueue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                while (!_cts.IsCancellationRequested)
                {
                    lock (_io)
                    {
                        (Guid Id,long Bytes) job;
                        lock (_gate) if (!_jobs.TryDequeue(out job, out _)) break;
                        try { PersistOne(job.Id); }
                        catch (Exception ex) { HandlePersistFailure(job.Id, ex.Message); }
                        finally
                        {
                            lock (_gate)
                            {
                                _pendingBytes -= job.Bytes;
                                ScheduleLocked();
                                Interlocked.Increment(ref _completedWrites);
                                Monitor.PulseAll(_gate);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void PersistOne(Guid id)
    {
        DiskCacheLayout layout;
        MediaKind kind;
        long limit;
        StorageMode mode;
        long remaining;

        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed)
            {
                UnpinPersistLocked(id);
                return;
            }
            mode = _storageMode;
            layout = _layout;
            kind = record.Kind;
            limit = _diskLimitBytes;
            if (!record.PinnedForPersist) return;
            remaining = limit <= 0 ? long.MaxValue : limit - _diskUsed;
        }

        if (mode != StorageMode.SmartCache)
        {
            lock (_gate) UnpinPersistLocked(id);
            return;
        }

        if (!_fullCache.TryGet(id, out var bitmap) || bitmap is null)
        {
            HandlePersistFailure(id, "待写入的原图不可用");
            return;
        }

        if (remaining <= 0)
        {
            HandlePersistFailure(id, "已达到磁盘缓存上限");
            return;
        }
        var targetPath = layout.GetAssetPath(id, kind);
        if (!layout.WritePngAtomic(bitmap, targetPath, out var writtenBytes, out var err, remaining))
        {
            HandlePersistFailure(id, err ?? "写入缓存失败");
            return;
        }

        bool shouldDeleteAfterWrite = false;
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var record) || record.Disposed)
            {
                UnpinPersistLocked(id);
                shouldDeleteAfterWrite = true;
            }
            else
            {
                record.DiskPath = targetPath;
                record.DiskBytes = writtenBytes;
                _diskUsed += writtenBytes;
                UnpinPersistLocked(id);
            }
        }

        if (shouldDeleteAfterWrite)
            DiskCacheLayout.TryDeleteFile(targetPath);
    }

    private void UnpinPersistLocked(Guid id)
    {
        if (_records.TryGetValue(id, out var record) && record.PinnedForPersist)
        {
            record.PinnedForPersist = false;
            _fullCache.Unpin(id);
        }
    }

    private void HandlePersistFailure(Guid id, string reason)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out var record) && !record.Disposed)
            {
                // 写盘失败时保留在内存，绝不静默丢图。
                record.Failed = true;
                if (!record.PinnedForMemoryOnly)
                {
                    record.PinnedForMemoryOnly = true;
                    _fullCache.Pin(id);
                }
                UnpinPersistLocked(id);
            }
        }
        SetDiskFallback(reason);
    }

    private void SetDiskFallback(string reason)
    {
        bool fire = false;
        lock (_gate)
        {
            if (!_diskFallbackActive || !string.Equals(_diskFallbackReason, reason, StringComparison.Ordinal))
            {
                _diskFallbackActive = true;
                _diskFallbackReason = reason;
                fire = true;
            }
        }
        if (fire)
        {
            try { DiskFallbackOccurred?.Invoke(reason); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastAccessUtcTicks, DateTime.UtcNow.Ticks);
    private void TouchLocked() => Interlocked.Exchange(ref _lastAccessUtcTicks, DateTime.UtcNow.Ticks);

    private static int PickBucketWidth(int desiredWidth)
    {
        foreach (var bucket in ThumbnailBuckets)
        {
            if (desiredWidth <= bucket) return bucket;
        }
        return ThumbnailBuckets[^1];
    }

    private static (int Width, int Height) ComputePanPreviewSize(int srcW, int srcH, bool vertical)
    {
        if (vertical)
        {
            var w = Math.Min(PanLongWidth, srcW);
            var h = (int)Math.Round(srcH * (w / (double)srcW));
            if (h > PanMaxLongSide)
            {
                h = PanMaxLongSide;
                w = Math.Max(1, (int)Math.Round(srcW * (h / (double)srcH)));
            }
            return (Math.Max(1, w), Math.Max(1, h));
        }
        else
        {
            var h = Math.Min(PanWideHeight, srcH);
            var w = (int)Math.Round(srcW * (h / (double)srcH));
            if (w > PanMaxLongSide)
            {
                w = PanMaxLongSide;
                h = Math.Max(1, (int)Math.Round(srcH * (w / (double)srcW)));
            }
            return (Math.Max(1, w), Math.Max(1, h));
        }
    }

    private static BitmapSource? LoadFullFromDisk(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? LoadScaledFromDisk(string path, int targetW, int targetH, int srcW, int srcH)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            if (srcH >= srcW)
            {
                if (targetH < srcH && targetW >= Math.Round(srcW * (targetH / (double)srcH)))
                    bmp.DecodePixelHeight = targetH;
                else
                    bmp.DecodePixelWidth = targetW;
            }
            else
            {
                if (targetW < srcW && targetH >= Math.Round(srcH * (targetW / (double)srcW)))
                    bmp.DecodePixelWidth = targetW;
                else
                    bmp.DecodePixelHeight = targetH;
            }
            bmp.EndInit();
            bmp.Freeze();
            return CopyIndependentFrozen(bmp);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? CreateThumbnailFromDisk(
        string path, int srcW, int srcH, int maxW, int maxH, PegCrop cropHint)
    {
        try
        {
            if (cropHint == PegCrop.None)
            {
                var scale = Math.Min(1.0, Math.Min(maxW / (double)srcW, maxH / (double)srcH));
                var tw = Math.Max(1, (int)Math.Round(srcW * scale));
                var th = Math.Max(1, (int)Math.Round(srcH * scale));
                return LoadScaledFromDisk(path, tw, th, srcW, srcH);
            }

            // 长图/宽图：先在解码阶段压到目标短边尺寸，再裁剪顶部/左侧可见封面并拷贝为独立小图。
            // Crop before scaling so an extreme aspect ratio cannot shrink a cover to a sliver.
            using var stream = File.OpenRead(path);
            var source = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnDemand);
            return CropCoverFrozen(source, cropHint, maxW, maxH);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? CreateThumbnailFromSource(
        BitmapSource source, int maxW, int maxH, PegCrop cropHint)
    {
        try
        {
            if (cropHint == PegCrop.None)
            {
                var scale = Math.Min(1.0, Math.Min(maxW / (double)source.PixelWidth, maxH / (double)source.PixelHeight));
                var tw = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
                var th = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));
                return CopyScaledFrozen(source, tw, th);
            }

            return CropCoverFrozen(source, cropHint, maxW, maxH);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource CropCoverFrozen(BitmapSource source, PegCrop cropHint, int maxW, int maxH)
    {
        var w = source.PixelWidth;
        var h = source.PixelHeight;
        Int32Rect cropRect;
        if (cropHint is PegCrop.Tall or PegCrop.Vertical)
        {
            var cropH = Math.Clamp((int)Math.Round(w * 9.0 / 16.0), 1, h);
            var top = cropHint == PegCrop.Vertical ? Math.Max(0, (h - cropH) / 2) : 0;
            cropRect = new Int32Rect(0, top, w, cropH);
        }
        else
        {
            var cropW = Math.Clamp((int)Math.Round(h * 16.0 / 9.0), 1, w);
            var left = cropHint == PegCrop.Horizontal ? Math.Max(0, (w - cropW) / 2) : 0;
            cropRect = new Int32Rect(left, 0, cropW, h);
        }

        var cropped = new CroppedBitmap(source, cropRect);
        var scale = Math.Min(1.0, Math.Min(maxW / (double)cropped.PixelWidth, maxH / (double)cropped.PixelHeight));
        if (scale < 0.999)
        {
            var tb = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
            return CopyIndependentFrozen(tb);
        }
        return CopyIndependentFrozen(cropped);
    }

    private static BitmapSource CopyScaledFrozen(BitmapSource source, int targetW, int targetH)
    {
        var sx = targetW / (double)Math.Max(1, source.PixelWidth);
        var sy = targetH / (double)Math.Max(1, source.PixelHeight);
        if (sx >= 0.999 && sy >= 0.999) return EnsureFrozen(source);
        var tb = new TransformedBitmap(source, new ScaleTransform(sx, sy));
        return CopyIndependentFrozen(tb);
    }

    /// <summary>拷贝像素到独立紧凑 BitmapSource 并 Freeze，彻底切断对原图/解码流的大对象引用链。</summary>
    private static BitmapSource CopyIndependentFrozen(BitmapSource src)
    {
        var w = Math.Max(1, src.PixelWidth);
        var h = Math.Max(1, src.PixelHeight);
        var fmt = src.Format.BitsPerPixel is 24 or 32 ? src.Format : PixelFormats.Bgra32;
        BitmapSource normalized = src.Format == fmt ? src : new FormatConvertedBitmap(src, fmt, null, 0);
        var bpp = (fmt.BitsPerPixel + 7) / 8;
        var stride = w * bpp;
        var pixels = new byte[stride * h];
        normalized.CopyPixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        var copy = BitmapSource.Create(w, h, 96, 96, fmt, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    private static BitmapSource EnsureFrozen(BitmapSource image)
    {
        if (image.IsFrozen) return image;
        if (image.CanFreeze)
        {
            image.Freeze();
            return image;
        }
        return CopyIndependentFrozen(image);
    }

    public static long EstimateBitmapBytes(BitmapSource? bitmap)
    {
        if (bitmap is null) return 0;
        return (long)bitmap.PixelWidth * bitmap.PixelHeight * ((bitmap.Format.BitsPerPixel + 7) / 8);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.PulseAll(_gate);
        }

        _persistQueue.Writer.TryComplete();
        _cts.Cancel();
        try { _persistWorker.GetAwaiter().GetResult(); } catch { }
        _cts.Dispose();

        _fullCache.Clear();
        _thumbCache.Clear();
        lock (_gate)
        {
            _records.Clear();
            _diskUsed = 0;
            _layout.Dispose();
        }
    }
}
