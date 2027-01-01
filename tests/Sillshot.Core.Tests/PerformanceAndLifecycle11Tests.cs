using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Core.Storage;
using Xunit;

namespace Sillshot.Core.Tests;

public class PerformanceAndLifecycle11Tests
{
    private sealed class TestClock : IClock
    {
        public DateTime Now { get; set; } = new(2027, 1, 1, 16, 0, 0, DateTimeKind.Utc);
    }

    private static BitmapSource MakeBmp(int w, int h)
    {
        var stride = w * 4;
        var px = new byte[stride * h];
        px[0] = 90; px[1] = 150; px[2] = 210; px[3] = 255;
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        b.Freeze();
        return b;
    }

    [Fact]
    public void ShotStore_FindById_IsO1AndStaysConsistentAcrossAddRemoveUndo()
    {
        var store = new ShotStore(maxShots: 120, clock: new TestClock());
        var bmp = MakeBmp(120, 80);
        var ids = new List<Guid>(100);
        for (var i = 0; i < 100; i++) ids.Add(store.Add(bmp).Id);

        Assert.NotNull(store.FindById(ids[50]));
        Assert.Equal(ids[50], store.FindById(ids[50])!.Id);

        // 移除后索引立即失效，绝不返回已删除的陈旧对象
        Assert.True(store.Remove(ids[50]));
        Assert.Null(store.FindById(ids[50]));

        // 撤销恢复后索引重新命中
        Assert.True(store.Undo());
        Assert.NotNull(store.FindById(ids[50]));
    }

    [Fact]
    public void MediaAssetManager_TryGetCachedThumbnail_SharesAcrossCategoriesWithoutRedecoding()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pixline-test11-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var mgr = new MediaAssetManager(StorageMode.SmartCache, MemoryProfile.Balanced, 128L * 1024 * 1024, dir);
            var handle = mgr.RegisterImage(MakeBmp(1920, 1080));

            // 以 "home" 分类生成一次缩略图
            var created = handle.GetThumbnail(240, 240, PegCrop.None, "home");
            Assert.NotNull(created);

            // 以默认 "thumb" 或 "line" 查询应直接共享命中同一冻结实例，零重复解码
            var hitDefault = handle.TryGetCachedThumbnail(240, 240, PegCrop.None);
            var hitLine = handle.TryGetCachedThumbnail(240, 240, PegCrop.None, "line");
            Assert.Same(created, hitDefault);
            Assert.Same(created, hitLine);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void MediaAssetManager_EstimateBitmapBytes_UsesUncompressedPixelSize_NotCompressedFileSize()
    {
        var fourK = MakeBmp(3840, 2160);
        var bytes4K = MediaAssetManager.EstimateBitmapBytes(fourK);
        // 3840 * 2160 * 4 = 33,177,600 bytes (≈ 31.64 MiB)
        Assert.Equal(3840L * 2160L * 4L, bytes4K);

        var longShot = MakeBmp(1080, 10000);
        var bytesLong = MediaAssetManager.EstimateBitmapBytes(longShot);
        Assert.Equal(1080L * 10000L * 4L, bytesLong);
    }

    [Fact]
    public void ResolveUniqueShots_100Items_500Iterations_FastWithO1Index()
    {
        var store = new ShotStore(maxShots: 120, clock: new TestClock());
        var bmp = MakeBmp(120, 80);
        var sel = new List<LineSelectionItem>(100);
        for (var i = 0; i < 100; i++) sel.Add(LineSelectionItem.ForShot(store.Add(bmp).Id));

        _ = ShotBatchOperations.ResolveUniqueShots(store, sel); // warmup
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 500; i++)
        {
            var res = ShotBatchOperations.ResolveUniqueShots(store, sel);
            Assert.Equal(100, res.Count);
        }
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 40.0, $"O(1) 索引后 100x500 解析耗时 {sw.Elapsed.TotalMilliseconds:F2}ms");
    }

    [Fact]
    public async Task PegAndHome_ShareRequestsAndCachedPixels_ButNotDifferentHeights()
    {
        using var mgr = new MediaAssetManager(StorageMode.MemoryOnly, MemoryProfile.Balanced, 128L * 1024 * 1024);
        var h = mgr.RegisterImage(MakeBmp(1280, 720));
        var a = h.GetThumbnailAsync(240, 240, PegCrop.None, "peg");
        var b = h.GetThumbnailAsync(240, 240, PegCrop.None, "home");
        var first = await a;
        Assert.NotNull(first);
        Assert.Same(first, await b);
        Assert.Same(first, h.TryGetCachedThumbnail(240, 240, PegCrop.None, "home"));
        Assert.Same(first, h.GetThumbnail(240, 240, PegCrop.None, "home"));
        Assert.Null(h.TryGetCachedThumbnail(240, 120, PegCrop.None, "home"));
        Assert.Equal(1, mgr.GetUsageSnapshot().ThumbCacheCount);
    }
}
