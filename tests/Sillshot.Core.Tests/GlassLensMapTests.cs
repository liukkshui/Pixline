using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class GlassLensMapTests
{
    [Theory]
    [InlineData(1.0, 10000, 156, 116)]
    [InlineData(1.25, 12500, 195, 145)]
    [InlineData(1.5, 15000, 234, 174)]
    [InlineData(1.75, 17500, 273, 203)]
    [InlineData(2.0, 20000, 312, 232)]
    [InlineData(2.5, 25000, 390, 290)]
    [InlineData(3.0, 30000, 468, 348)]
    [InlineData(1.10, 11000, 172, 128)]
    [InlineData(1.37, 13700, 214, 159)]
    public void Key_NormalizesCommonAndCustomDpiScales(double scale, int expectedBp, int expectedW, int expectedH)
    {
        var key = GlassLensMapKey.Create(scale);
        Assert.Equal(expectedBp, key.ScaleBasisPoints);
        Assert.Equal(expectedW, key.WidthPx);
        Assert.Equal(expectedH, key.HeightPx);
        Assert.Equal(expectedBp / 10000.0, key.NormalizedScale);
    }

    [Fact]
    public void Key_NormalizesFloatingPointNoise_ToPreventUnboundedCacheGrowth()
    {
        var exact = GlassLensMapKey.Create(1.25);
        var noisyUp = GlassLensMapKey.Create(1.25 + 1e-7);
        var noisyDown = GlassLensMapKey.Create(1.25 - 1e-7);

        Assert.Equal(exact, noisyUp);
        Assert.Equal(exact, noisyDown);
        Assert.Equal(exact.GetHashCode(), noisyUp.GetHashCode());
    }

    [Fact]
    public void Key_CoversAllOpticalParameters()
    {
        var baseline = GlassLensMapKey.Create(1.5);
        Assert.NotEqual(baseline, GlassLensMapKey.Create(1.5, widthDip: 160));
        Assert.NotEqual(baseline, GlassLensMapKey.Create(1.5, heightDip: 120));
        Assert.NotEqual(baseline, GlassLensMapKey.Create(1.5, magnification: 3.0));
        Assert.NotEqual(baseline, GlassLensMapKey.Create(1.5, cornerRadiusDip: 16));
        Assert.NotEqual(baseline, GlassLensMapKey.Create(1.5, bevelWidthDip: 12));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Key_RejectsInvalidScale(double badScale)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GlassLensMapKey.Create(badScale));
    }

    [Fact]
    public void Cache_ReusesMapForSameScale_AndDoesNotPrewarm()
    {
        var cache = new GlassLensMapCache();
        Assert.Equal(0, cache.GetStats().EntryCount);
        Assert.Equal(0, cache.GetStats().BuildCount);

        var m1 = cache.GetOrCreate(1.25);
        var m2 = cache.GetOrCreate(1.25);
        var m3 = cache.GetOrCreate(1.25 + 1e-8);

        Assert.Same(m1, m2);
        Assert.Same(m1, m3);

        var stats = cache.GetStats();
        Assert.Equal(1, stats.EntryCount);
        Assert.Equal(1, stats.BuildCount);
        Assert.Equal(1, stats.MissCount);
        Assert.Equal(2, stats.HitCount);
        Assert.Equal(m1.EstimatedBytes, stats.TotalBytes);
    }

    [Fact]
    public void Cache_EvictsLeastRecentlyUsed_WhenExceedingEntryLimit()
    {
        var cache = new GlassLensMapCache(maxEntries: 2, maxTotalBytes: 32L * 1024 * 1024);

        var m100 = cache.GetOrCreate(1.0);
        var m125 = cache.GetOrCreate(1.25);
        // 重新访问 100%，使其成为 MRU，125% 变为 LRU
        Assert.Same(m100, cache.GetOrCreate(1.0));

        // 加入 150%，应淘汰 125% 而保留 100% 与 150%
        _ = cache.GetOrCreate(1.5);

        Assert.True(cache.TryGetCached(GlassLensMapKey.Create(1.0), out _));
        Assert.False(cache.TryGetCached(GlassLensMapKey.Create(1.25), out _));
        Assert.True(cache.TryGetCached(GlassLensMapKey.Create(1.5), out _));
        Assert.Equal(2, cache.GetStats().EntryCount);
        Assert.Equal(1, cache.GetStats().EvictionCount);
        Assert.NotNull(m125);
    }

    [Fact]
    public void Cache_EnforcesByteBudget_AndBypassesOversizedSingleMap()
    {
        var m100 = GlassLensMap.Build(GlassLensMapKey.Create(1.0));
        var m200 = GlassLensMap.Build(GlassLensMapKey.Create(2.0));
        Assert.True(m200.EstimatedBytes > m100.EstimatedBytes);

        // 预算刚好容纳 100%，但不足以容纳单条 200%
        var cache = new GlassLensMapCache(maxEntries: 4, maxTotalBytes: m100.EstimatedBytes + 1024);

        var first = cache.GetOrCreate(1.0);
        Assert.Equal(1, cache.GetStats().EntryCount);

        // 200% 单条超出预算：应成功返回给当前会话，但绕过常驻缓存且不驱逐已有的 100%
        var oversized = cache.GetOrCreate(2.0);
        Assert.Equal(m200.WidthPx, oversized.WidthPx);
        Assert.True(cache.TryGetCached(GlassLensMapKey.Create(1.0), out var stillCached));
        Assert.Same(first, stillCached);
        Assert.False(cache.TryGetCached(GlassLensMapKey.Create(2.0), out _));

        var stats = cache.GetStats();
        Assert.Equal(1, stats.BypassCount);
        Assert.True(stats.TotalBytes <= cache.MaxTotalBytes);
    }

    [Fact]
    public void Cache_TrimAndClear_ReleaseRebuildableEntries()
    {
        var cache = new GlassLensMapCache(maxEntries: 4, maxTotalBytes: 16L * 1024 * 1024);
        _ = cache.GetOrCreate(1.0);
        _ = cache.GetOrCreate(1.25);
        _ = cache.GetOrCreate(1.5);

        long before = cache.GetStats().TotalBytes;
        Assert.True(before > 0);

        cache.Trim(before / 2);
        var mid = cache.GetStats();
        Assert.True(mid.TotalBytes <= before / 2);
        Assert.True(mid.EntryCount < 3);

        cache.Clear();
        var after = cache.GetStats();
        Assert.Equal(0, after.EntryCount);
        Assert.Equal(0, after.TotalBytes);

        // 清空后仍可正常重建
        var rebuilt = cache.GetOrCreate(1.5);
        Assert.Equal(234, rebuilt.WidthPx);
        Assert.Equal(1, cache.GetStats().EntryCount);
    }

    [Fact]
    public async Task Cache_ConcurrentRequestsForSameKey_BuildOnlyOnce()
    {
        var cache = new GlassLensMapCache();
        const int threadCount = 16;
        using var gate = new ManualResetEventSlim(false);
        var results = new GlassLensMap[threadCount];

        var tasks = Enumerable.Range(0, threadCount).Select(idx => Task.Run(() =>
        {
            gate.Wait();
            results[idx] = cache.GetOrCreate(1.75);
        })).ToArray();

        gate.Set();
        await Task.WhenAll(tasks);

        for (int i = 1; i < threadCount; i++)
            Assert.Same(results[0], results[i]);

        var stats = cache.GetStats();
        Assert.Equal(1, stats.BuildCount);
        Assert.Equal(1, stats.EntryCount);
    }

    [Fact]
    public void Cache_LongRunningMultiDpiAlternation_StaysStrictlyWithinBounds()
    {
        var cache = new GlassLensMapCache(); // 默认 4 条 / 16 MiB
        double[] dpis = [1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 1.15, 1.35, 2.25];
        for (int round = 0; round < 50; round++)
        {
            double scale = dpis[round % dpis.Length];
            var map = cache.GetOrCreate(scale);
            Assert.Equal(GlassLensMapKey.Create(scale), map.Key);

            var stats = cache.GetStats();
            Assert.InRange(stats.EntryCount, 1, cache.MaxEntries);
            Assert.InRange(stats.TotalBytes, 1, cache.MaxTotalBytes);
        }
    }

    [Theory]
    [InlineData(15, 0, 0, 8, 8)]
    [InlineData(15, 7, 0, 8, 10)]
    [InlineData(15, 0, 6, 10, 9)]
    [InlineData(15, 5, 5, 6, 6)]
    [InlineData(15, 7, 7, 1, 1)]
    public void ClampPatchBorders_MatchesNaiveClampPixelForPixel(int side, int dx, int dy, int w, int h)
    {
        int[] fast = new int[side * side];
        int[] naive = new int[side * side];

        for (int j = dy; j < dy + h; j++)
        for (int i = dx; i < dx + w; i++)
        {
            int val = (j << 16) | (i << 8) | ((i + j) & 0xFF);
            fast[j * side + i] = val;
            naive[j * side + i] = val;
        }

        GlassLensMap.ClampPatchBorders(fast, side, dx, dy, w, h);

        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            naive[j * side + i] = naive[Math.Clamp(j, dy, dy + h - 1) * side + Math.Clamp(i, dx, dx + w - 1)];
        }

        Assert.Equal(naive, fast);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Render_StridedAndCompactPaths_ProduceBitExactIdenticalOutput(double scale)
    {
        var map = GlassLensMap.Build(GlassLensMapKey.Create(scale));
        int[] patch = new int[map.Side * map.Side];
        for (int i = 0; i < patch.Length; i++)
            patch[i] = ((i * 73) & 0xFF) << 16 | ((i * 151) & 0xFF) << 8 | ((i * 29) & 0xFF);

        int[] compact = new int[map.WidthPx * map.HeightPx];
        bool darkCompact = true;
        map.Render(patch, compact, map.WidthPx, ref darkCompact);

        int paddedStride = map.WidthPx + 7;
        int[] strided = new int[paddedStride * map.HeightPx];
        bool darkStrided = true;
        map.Render(patch, strided, paddedStride, ref darkStrided);

        Assert.Equal(darkCompact, darkStrided);
        for (int row = 0; row < map.HeightPx; row++)
        for (int col = 0; col < map.WidthPx; col++)
        {
            Assert.Equal(compact[row * map.WidthPx + col], strided[row * paddedStride + col]);
        }
    }

    [Fact]
    public void Render_DarkCaption_RespondsToWhiteAndBlackPatches()
    {
        var map = GlassLensMap.Build(GlassLensMapKey.Create(1.5));
        int[] patch = new int[map.Side * map.Side];
        int[] dst = new int[map.WidthPx * map.HeightPx];

        Array.Fill(patch, 0xFFFFFF);
        bool dark = false;
        map.Render(patch, dst, map.WidthPx, ref dark);
        Assert.True(dark);

        Array.Fill(patch, 0x000000);
        dark = true;
        map.Render(patch, dst, map.WidthPx, ref dark);
        Assert.False(dark);
    }

    [Fact]
    public void PortraitAndSmallMaps_KeepAllSamplesWithinPatch()
    {
        foreach (var key in new[] {
            GlassLensMapKey.Create(1.25, widthDip: 90, heightDip: 160),
            GlassLensMapKey.Create(1, widthDip: 24, heightDip: 24, cornerRadiusDip: 0) })
        {
            var map = GlassLensMap.Build(key);
            int size = map.Side * map.Side;
            foreach (int index in map.Focus) Assert.True((uint)index < (uint)size);
            foreach (var rim in map.Rims)
                foreach (var ray in new[] { rim.R1, rim.R2, rim.G1, rim.G2, rim.B1, rim.B2 })
                    Assert.True(ray.Index >= 0 && ray.Index + map.Side + 1 < size);
        }
    }

    [Fact]
    public void Key_PreservesWindowsDpiFraction()
    {
        const double scale = 128.0 / 96;
        var key = GlassLensMapKey.Create(scale);
        Assert.Equal(scale, key.NormalizedScale);
        Assert.Equal(key, GlassLensMapKey.Create(scale + 1e-7));
        Assert.NotEqual(key, GlassLensMapKey.Create(1.3333));
    }
}
