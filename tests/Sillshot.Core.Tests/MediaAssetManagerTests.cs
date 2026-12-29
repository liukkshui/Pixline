using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Core.Storage;
using Xunit;
using Xunit.Abstractions;

public sealed class MediaAssetManagerTests
{
    private readonly ITestOutputHelper _output;

    public MediaAssetManagerTests(ITestOutputHelper output) => _output = output;

    private static BitmapSource MakeSolid(int w, int h, byte r, byte g, byte b)
    {
        var stride = w * 4;
        var pixels = new byte[stride * h];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static (byte B, byte G, byte R, byte A) SamplePixel(BitmapSource bmp, int x, int y)
    {
        var buf = new byte[4];
        bmp.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), buf, 4, 0);
        return (buf[0], buf[1], buf[2], buf[3]);
    }

    private static string NewTempCacheDir() =>
        Path.Combine(Path.GetTempPath(), $"sillshot-cache-test-{Guid.NewGuid():N}");

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class FakeClock : IClock
    {
        public DateTime Now { get; set; } = new DateTime(2026, 12, 29, 20, 0, 0);
    }

    [Fact]
    public async Task AsyncAtomicPersistAndLosslessReadback()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir);
            var bmp = MakeSolid(128, 96, 12, 34, 56);
            var handle = mgr.RegisterImage(bmp);
            mgr.Retain(handle.Id);

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            Assert.NotNull(handle.DiskPath);
            Assert.True(File.Exists(handle.DiskPath));

            var stagingDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(handle.DiskPath!)!)!, "staging");
            Assert.True(!Directory.Exists(stagingDir) || !Directory.EnumerateFiles(stagingDir).Any());

            mgr.OnMemoryPressure();
            Assert.Equal(0, mgr.GetUsageSnapshot().FullCacheBytes);

            var back = handle.GetFullImage();
            Assert.NotNull(back);
            Assert.Equal(128, back!.PixelWidth);
            Assert.Equal(96, back.PixelHeight);
            var px = SamplePixel(back, 10, 10);
            Assert.Equal((56, 34, 12, 255), px);

            mgr.Release(handle.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task Hundred1080pImagesStayWithinBalancedBudgetAndReadBack()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 2048L * 1024 * 1024, dir);
            var handles = new List<ImageAssetHandle>(100);
            for (var i = 0; i < 100; i++)
            {
                var bmp = MakeSolid(1920, 1080, (byte)(i * 2), (byte)(255 - i * 2), 99);
                var h = mgr.RegisterImage(bmp);
                mgr.Retain(h.Id);
                handles.Add(h);
            }

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(30)));
            var snap = mgr.GetUsageSnapshot();
            var budget = MemoryProfileValue.GetBudget(MemoryProfile.Balanced).FullImageBytes;

            _output.WriteLine($"[基准 100×1080p] 逻辑总像素≈{100 * 1920L * 1080 * 4 / (1024 * 1024)} MB | " +
                              $"热点原图缓存={snap.FullCacheBytes / (1024.0 * 1024.0):0.0} MB（上限 {budget / (1024 * 1024)} MB）| " +
                              $"磁盘原图={snap.OriginalsBytes / (1024.0 * 1024.0):0.0} MB");

            Assert.True(snap.FullCacheBytes <= budget, $"FullCacheBytes={snap.FullCacheBytes} > budget={budget}");

            foreach (var idx in new[] { 0, 49, 99 })
            {
                var h = handles[idx];
                var back = h.GetFullImage();
                Assert.True(back is not null, $"idx={idx} null! fallback={mgr.DiskFallbackActive}:{mgr.DiskFallbackReason} path={h.DiskPath} exists={(h.DiskPath != null && File.Exists(h.DiskPath))}");
                Assert.Equal(1920, back!.PixelWidth);
                Assert.Equal(1080, back.PixelHeight);
                var px = SamplePixel(back, 100, 100);
                Assert.Equal((99, (byte)(255 - idx * 2), (byte)(idx * 2), 255), px);
            }

            foreach (var h in handles) mgr.Release(h.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task LongScreenshotUsesSmallCoverAndReclaimablePanPreview()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 2048L * 1024 * 1024, dir);
            var longBmp = MakeSolid(1920, 12000, 80, 120, 200);
            var handle = mgr.RegisterImage(longBmp);
            mgr.Retain(handle.Id);
            Assert.Equal(MediaKind.LongScreenshot, handle.Kind);

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(20)));
            Assert.False(mgr.DiskFallbackActive, $"fallback: {mgr.DiskFallbackReason}");
            Assert.NotNull(handle.DiskPath);
            Assert.True(File.Exists(handle.DiskPath));
            mgr.OnMemoryPressure();

            var cover = handle.GetThumbnail(360, 240, PegCrop.Tall, "peg");
            Assert.True(cover is not null, $"cover null! path={handle.DiskPath} exists={File.Exists(handle.DiskPath)} len={new FileInfo(handle.DiskPath!).Length}");
            var coverBytes = MediaAssetManager.EstimateBitmapBytes(cover);
            Assert.True(coverBytes < 1024 * 1024, $"封面过大：{coverBytes} bytes");

            var pan = handle.GetPanPreview(PegCrop.Tall);
            Assert.NotNull(pan);
            var panBytes = MediaAssetManager.EstimateBitmapBytes(pan);
            Assert.True(panBytes < 10L * 1024 * 1024, $"滑动预览过大：{panBytes} bytes");

            _output.WriteLine($"[基准 1920×12000] 原图≈{longBmp.PixelWidth * (long)longBmp.PixelHeight * 4 / (1024.0 * 1024.0):0.0} MB | " +
                              $"封面={coverBytes / 1024.0:0.0} KB ({cover!.PixelWidth}×{cover.PixelHeight}) | " +
                              $"滑动预览={panBytes / (1024.0 * 1024.0):0.00} MB ({pan!.PixelWidth}×{pan.PixelHeight})");

            mgr.OnLineRetracted();
            var after = mgr.GetUsageSnapshot();
            Assert.True(after.ThumbCacheBytes <= coverBytes, "收起后滑动预览未被回收");
            Assert.Equal(0, after.FullCacheBytes);

            mgr.Release(handle.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task PinnedShotCanEvictFromMemoryWithoutDeletingShot()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Eco, 512L * 1024 * 1024, dir);
            var store = new ShotStore(maxShots: 30, clock: new FakeClock(), assetManager: mgr);
            var shot = store.Add(MakeSolid(1920, 1080, 10, 20, 30));
            store.SetPinned(shot.Id, true);

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            mgr.OnMemoryPressure();

            Assert.Equal(0, mgr.GetUsageSnapshot().FullCacheBytes);
            Assert.Contains(shot, store.Shots);
            Assert.NotNull(shot.GetFullImage());
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task RefCountProtectsUndoAndDeletesAfterFullRelease()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir);
            var store = new ShotStore(maxShots: 10, clock: new FakeClock(), assetManager: mgr);
            var history = new HistoryStore(assetManager: mgr);

            var handle = mgr.RegisterImage(MakeSolid(100, 100, 1, 2, 3));
            var entry = history.AddAsset(handle);
            var shot = store.AddAsset(handle);

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            var diskPath = handle.DiskPath!;
            Assert.True(File.Exists(diskPath));

            Assert.True(store.Remove(shot.Id));
            Assert.True(File.Exists(diskPath));
            Assert.True(store.Undo());
            Assert.True(File.Exists(diskPath));

            Assert.True(history.Remove(entry.Id));
            Assert.True(File.Exists(diskPath));

            store.RemoveAll();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (File.Exists(diskPath) && sw.ElapsedMilliseconds < 2000)
                await Task.Delay(20);
            Assert.False(File.Exists(diskPath));
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public void MemoryOnlyModeWritesZeroDiskFiles()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.MemoryOnly, MemoryProfile.Eco, 512L * 1024 * 1024, dir);
            var handle = mgr.RegisterImage(MakeSolid(64, 64, 5, 6, 7));
            mgr.Retain(handle.Id);

            Assert.Null(handle.DiskPath);
            Assert.False(Directory.Exists(dir));
            Assert.NotNull(handle.GetFullImage());
            mgr.Release(handle.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task ClearRebuildableCacheKeepsHistoryOriginalsIntact()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir);
            var handle = mgr.RegisterImage(MakeSolid(200, 200, 44, 55, 66));
            mgr.Retain(handle.Id);

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            _ = handle.GetThumbnail(120, 120, PegCrop.None, "home");

            mgr.ClearRebuildableCache();
            var snap = mgr.GetUsageSnapshot();
            Assert.Equal(0, snap.ThumbnailsBytes);
            Assert.Equal(0, snap.DragBytes);
            Assert.True(File.Exists(handle.DiskPath));
            Assert.NotNull(handle.GetFullImage());

            mgr.Release(handle.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public void StartupCleansOrphanSessionsAndStagingFiles()
    {
        var dir = NewTempCacheDir();
        try
        {
            var orphanSession = Path.Combine(dir, "sessions", "deadbeef0000");
            var stagingDir = Path.Combine(dir, "staging");
            Directory.CreateDirectory(orphanSession);
            Directory.CreateDirectory(stagingDir);
            File.WriteAllText(Path.Combine(orphanSession, "stale.png"), "old");
            File.WriteAllText(Path.Combine(stagingDir, "partial.tmp"), "half");

            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir);
            Assert.True(File.Exists(Path.Combine(orphanSession, "stale.png")));
            Assert.True(File.Exists(Path.Combine(stagingDir, "partial.tmp")));
            using var owned = new DiskCacheLayout(dir);
            owned.EnsureDirectoriesAndLock();
            using var peer = new DiskCacheLayout(dir);
            peer.EnsureDirectoriesAndLock();
            peer.CleanOrphanSessionsAndStaging();
            Assert.True(Directory.Exists(owned.SessionDir));
            owned.ReleaseLock();
            peer.CleanOrphanSessionsAndStaging();
            Assert.False(Directory.Exists(owned.SessionDir));
            Assert.True(Directory.Exists(Path.Combine(dir, "sessions")));
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task SwitchingProfileAndStorageModePreservesImages()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir);
            var handles = new List<ImageAssetHandle>();
            for (var i = 0; i < 6; i++)
            {
                var h = mgr.RegisterImage(MakeSolid(1920, 1080, (byte)i, 10, 20));
                mgr.Retain(h.Id);
                handles.Add(h);
            }

            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(15)));

            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco, 512L * 1024 * 1024, dir, out _));
            Assert.True(mgr.GetUsageSnapshot().FullCacheBytes <= MemoryProfileValue.GetBudget(MemoryProfile.Eco).FullImageBytes);

            Assert.True(mgr.UpdateConfiguration(StorageMode.MemoryOnly, MemoryProfile.Eco, 512L * 1024 * 1024, dir, out _));
            foreach (var h in handles)
            {
                Assert.NotNull(h.GetFullImage());
            }

            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Balanced, 512L * 1024 * 1024, dir, out _));
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(15)));

            foreach (var h in handles) mgr.Release(h.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task ExceedingDiskLimitFallsBackToMemoryWithoutDroppingImage()
    {
        var dir = NewTempCacheDir();
        try
        {
            // 磁盘限额设为 1 字节：第 1 张落盘后已超限，第 2 张必须触发降级保护且保留在内存
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Eco, 1, dir);
            var first = mgr.RegisterImage(MakeSolid(128, 128, 10, 20, 30));
            mgr.Retain(first.Id);
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));

            var handle = mgr.RegisterImage(MakeSolid(128, 128, 99, 88, 77));
            mgr.Retain(handle.Id);
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));

            Assert.True(mgr.DiskFallbackActive);
            Assert.Null(handle.DiskPath);
            Assert.NotNull(handle.GetFullImage());
            var px = SamplePixel(handle.GetFullImage()!, 5, 5);
            Assert.Equal((77, 88, 99, 255), px);

            mgr.Release(first.Id);
            mgr.Release(handle.Id);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task OversizeTransferRetryAndMigrationRollback()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.MemoryOnly, MemoryProfile.Eco, 1, dir);
            var h = mgr.RegisterImage(MakeSolid(1920,6000,10,20,30));
            mgr.Retain(h.Id);
            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco, 1, dir, out _));
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(20)));
            mgr.OnMemoryPressure();
            Assert.NotNull(h.GetFullImage());
            Assert.True(mgr.DiskFallbackActive);
            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco, 512L << 20, dir, out _));
            mgr.RetryPending();
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(20)));
            var path = h.DiskPath!;
            Assert.True(File.Exists(path));
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco, 512L << 20, Path.Combine(dir,"new"),out _));
                Assert.Equal(path,h.DiskPath);
            }
            mgr.OnMemoryPressure();
            Assert.Equal(6000,(await h.GetFullImageAsync())!.PixelHeight);
            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco, 512L << 20, Path.Combine(dir,"new"),out _));
            Assert.True(File.Exists(h.DiskPath));
            Assert.False(File.Exists(path));
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task VariantsAndSegmentsSurviveColdDecode()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(customCacheDir:dir);
            var h = mgr.RegisterImage(MakeSolid(400,10000,1,2,3));
            mgr.Retain(h.Id);
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(15)));
            mgr.OnMemoryPressure();
            var a = await h.GetThumbnailAsync(360,80,PegCrop.Tall,"home");
            var b = await h.GetThumbnailAsync(360,240,PegCrop.Vertical,"peg");
            Assert.True(a!.PixelHeight < b!.PixelHeight);
            var tile = await h.GetSegmentAsync(true,2,5,default);
            Assert.Equal(360,tile!.PixelWidth);
            Assert.Equal(3600,tile.PixelHeight);
            mgr.OnLineRetracted();
            mgr.OnHomeHidden();
            Assert.Equal(1,mgr.GetUsageSnapshot().ThumbCacheCount);
            Assert.Equal(0,mgr.GetUsageSnapshot().FullCacheCount);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public void EvictionRespectsRecencyAndMultiplePins()
    {
        var cache = new LruBitmapCache<int>(8);
        var image = MakeSolid(1,1,1,2,3);
        cache.Put(1,image,4);
        cache.Put(2,image,4);
        Assert.True(cache.TryGet(1,out _));
        cache.Put(3,image,4);
        Assert.False(cache.TryGet(2,out _));
        cache.Pin(3);
        cache.Pin(3);
        cache.BudgetBytes = 0;
        cache.Unpin(3);
        Assert.True(cache.IsPinned(3));
        cache.Unpin(3);
        Assert.Equal(0,cache.CurrentBytes);
        cache.Put(4,image,4);
        Assert.Equal(0,cache.Count);
    }

    [Fact]
    public async Task SaturatedQueueAndCanceledDecodeKeepOriginals()
    {
        var dir = NewTempCacheDir();
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.MemoryOnly,MemoryProfile.Eco,512L<<20,dir);
            var images = Enumerable.Range(0,12).Select(i => mgr.RegisterImage(MakeSolid(1920,1080,(byte)i,2,3))).ToList();
            foreach (var h in images) mgr.Retain(h.Id);
            Assert.True(mgr.UpdateConfiguration(StorageMode.SmartCache, MemoryProfile.Eco,512L<<20,dir,out _));
            var state = mgr.Health;
            Assert.True(state.Bytes <= state.Budget);
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0,mgr.Health.Bytes);
            Assert.Equal(0,mgr.Health.Retry);
            mgr.OnMemoryPressure();
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var canceled = images[0].GetFullImageAsync(cancel.Token);
            Assert.True(canceled.IsCanceled);
            foreach (var item in images) Assert.NotNull(await item.GetFullImageAsync());
            Assert.True(mgr.GetUsageSnapshot().FullCacheBytes <= mgr.Health.FullBudget);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public async Task ManualRetryAfterUnavailableRootAndWideSegment()
    {
        var dir = NewTempCacheDir();
        Directory.CreateDirectory(dir);
        try
        {
            string blocked = Path.Combine(dir,"blocked");
            File.WriteAllText(blocked,"keep");
            using var mgr = new MediaAssetManager(customCacheDir:blocked);
            var h = mgr.RegisterImage(MakeSolid(12000,300,3,4,5));
            mgr.Retain(h.Id);
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            Assert.True(mgr.DiskFallbackActive);
            Assert.Equal("keep", File.ReadAllText(blocked));
            File.Delete(blocked);
            mgr.RetryPending();
            Assert.True(await mgr.FlushPendingWritesAsync(TimeSpan.FromSeconds(10)));
            Assert.False(mgr.DiskFallbackActive);
            Assert.True(File.Exists(h.DiskPath));
            mgr.OnMemoryPressure();
            var tile = await h.GetSegmentAsync(false,7,8,default);
            Assert.Equal(200,tile!.PixelHeight);
            Assert.Equal(1500,tile.PixelWidth);
        }
        finally { TryDeleteDir(dir); }
    }
}
