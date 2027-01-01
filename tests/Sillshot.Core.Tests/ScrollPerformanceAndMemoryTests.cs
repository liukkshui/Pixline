using System.Windows.Media.Imaging;
using Sillshot.Core.ScrollCapture;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>
/// 第 05 项优化（长截图性能及峰值内存专项优化）18 类功能与内存回归测试。
/// </summary>
public class ScrollPerformanceAndMemoryTests
{
    private static byte[] MakeSyntheticFrame(
        int width,
        int height,
        int scrollY,
        int tick = 0,
        double dynamicRightFraction = 0.0,
        bool periodic = false)
    {
        var data = new byte[width * height * 4];
        int dynStartX = dynamicRightFraction <= 0 ? width : (int)(width * (1.0 - dynamicRightFraction));
        for (int y = 0; y < height; y++)
        {
            int docRow = scrollY + y;
            int effectiveRow = periodic ? ((docRow % 40) + 40) % 40 : docRow;
            uint state = (uint)(effectiveRow * 747796405 + 2891336453);
            int rowBase = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = rowBase + x * 4;
                if (x >= dynStartX)
                {
                    uint d = (uint)((x * 374761393 + y * 668265263 + tick * 1442695041) ^ 0x5bd1e995);
                    d ^= d >> 13;
                    d *= 1274126177;
                    data[i] = (byte)(d & 0xFF);
                    data[i + 1] = (byte)((d >> 8) & 0xFF);
                    data[i + 2] = (byte)((d >> 16) & 0xFF);
                    data[i + 3] = 255;
                }
                else
                {
                    state = state * 1664525 + 1013904223;
                    byte v = (byte)(20 + (state >> 24) % 215);
                    data[i] = v;
                    data[i + 1] = (byte)(v ^ 0x15);
                    data[i + 2] = (byte)(255 - v);
                    data[i + 3] = 255;
                }
            }
        }
        return data;
    }

    private static byte[] ExtractPixels(BitmapSource bmp)
    {
        int stride = bmp.PixelWidth * 4;
        var buf = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(buf, stride, 0);
        return buf;
    }

    [Fact]
    public void T01_OddAndEvenDisplacements_MatchedAccurately()
    {
        const int w = 420, h = 360;
        int[] dys = [79, 80, 81, 136, 137];
        using var engine = new ScrollEngine(w, h);
        int y = 0;
        engine.AppendOwned(MakeSyntheticFrame(w, h, y, 0, 0.35));

        for (int i = 0; i < dys.Length; i++)
        {
            y += dys[i];
            var res = engine.AppendOwned(MakeSyntheticFrame(w, h, y, i + 1, 0.35), direction: 1);
            Assert.Equal(StitchStatus.Ok, res.Status);
            Assert.Equal(dys[i], res.Dy);
        }

        Assert.Equal(h + dys.Sum(), engine.Height);
    }

    [Fact]
    public void T02_DynamicRegionMatching_AccurateAndRecoversWhenStaticReturns()
    {
        const int w = 480, h = 384;
        var analyzer = new DynamicBlockAnalyzer(w, h);

        // 65% 右侧高动态 + 35% 左侧静态，使用奇数位移 81px
        var f0 = MakeSyntheticFrame(w, h, 0, tick: 1, dynamicRightFraction: 0.65);
        var f1 = MakeSyntheticFrame(w, h, 81, tick: 2, dynamicRightFraction: 0.65);
        var r1 = analyzer.Analyze(f0, f1, preferredDirection: 1);
        Assert.True(r1.Matched);
        Assert.False(r1.IsLocalDynamicOnly);
        Assert.Equal(81, r1.Dy);
        Assert.Contains(BlockRegionKind.Dynamic, analyzer.LastBlockKinds.ToArray());

        // 动态内容停止后连续静止观测，动态块热度应衰减并恢复为静态
        var staticFrame = MakeSyntheticFrame(w, h, 81, tick: 99, dynamicRightFraction: 0.0);
        for (int i = 0; i < 8; i++)
            analyzer.ObserveStationaryPair(staticFrame, staticFrame);

        Assert.DoesNotContain(BlockRegionKind.Dynamic, analyzer.LastBlockKinds.ToArray());
    }

    [Fact]
    public void T03_LongCanvasDownwardAppend_MaintainsHeightAndBoundedPreview()
    {
        const int w = 640, h = 360;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));

        int scroll = 0;
        while (engine.Height < 10500)
        {
            scroll += 240;
            var res = engine.AppendConfirmed(MakeSyntheticFrame(w, h, scroll), 240);
            Assert.Equal(StitchStatus.Ok, res.Status);
        }

        Assert.True(engine.Height >= 10500);
        var preview = engine.Snapshot(preview: true);
        Assert.True(preview.IsFrozen);
        Assert.True(preview.PixelHeight <= 1200, $"有界预览高度应 <= 1200，实际={preview.PixelHeight}");

        // 确认 dpiY 比例补偿保持了与原图一致的显示纵横比
        double expectedAspect = engine.Height / (double)engine.Width;
        double previewDisplayW = preview.PixelWidth * (96.0 / preview.DpiX);
        double previewDisplayH = preview.PixelHeight * (96.0 / preview.DpiY);
        double actualAspect = previewDisplayH / previewDisplayW;
        Assert.InRange(Math.Abs(actualAspect - expectedAspect) / expectedAspect, 0, 0.05);
    }

    [Fact]
    public void T04_LongCanvasUpwardPrepend_PreservesTopAndBottomPixels()
    {
        const int w = 320, h = 240;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 1000));

        // 连续向上扩展 8 次（跨越多个 1MiB tile 边界，同时验证对齐与奇数 prepend 预览）
        int[] upSteps = [-80, -79, -96, -81, -80, -80, -80, -80];
        int scroll = 1000;
        foreach (int dy in upSteps)
        {
            scroll += dy;
            var res = engine.AppendConfirmed(MakeSyntheticFrame(w, h, scroll), dy);
            Assert.Equal(StitchStatus.Ok, res.Status);
            var p = engine.Snapshot(preview: true);
            Assert.True(p.IsFrozen);
        }

        Assert.Equal(h + upSteps.Sum(Math.Abs), engine.Height);
        var full = ExtractPixels(engine.Snapshot(preview: false));
        var topExpected = MakeSyntheticFrame(w, h, scroll);
        var bottomExpected = MakeSyntheticFrame(w, h, 1000);

        // 校验最顶部 20 行与最底部 20 行完全一致
        Assert.Equal(topExpected.AsSpan(0, w * 4 * 20).ToArray(), full.AsSpan(0, w * 4 * 20).ToArray());
        int bottomStart = (engine.Height - 20) * w * 4;
        int srcBottomStart = (h - 20) * w * 4;
        Assert.Equal(bottomExpected.AsSpan(srcBottomStart, w * 4 * 20).ToArray(), full.AsSpan(bottomStart, w * 4 * 20).ToArray());
    }

    [Fact]
    public void T05_BidirectionalRevisitAndResume_NoDuplicateGrowth()
    {
        const int w = 360, h = 280;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 500));

        var d1 = engine.AppendOwned(MakeSyntheticFrame(w, h, 600), direction: 1);
        Assert.Equal(StitchStatus.Ok, d1.Status);
        int heightAfterDown = engine.Height;

        // 向上回滚到已有画布范围内（550）：不应报错也不应重复增高
        var revisit = engine.AppendOwned(MakeSyntheticFrame(w, h, 550), direction: 0);
        Assert.Equal(StitchStatus.Ok, revisit.Status);
        Assert.Equal(heightAfterDown, engine.Height);
        Assert.True(engine.LastDiagnostics.IsRevisit);

        // 继续向上超越顶部（430）：应正常向上扩展
        var upGrow = engine.AppendOwned(MakeSyntheticFrame(w, h, 430), direction: -1);
        Assert.Equal(StitchStatus.Ok, upGrow.Status);
        Assert.True(engine.Height > heightAfterDown);
    }

    [Fact]
    public void T06_CanvasTileBoundary_PixelsExactMatch()
    {
        // w=512 -> stride=2048 -> ScrollCanvas _rows = 128；写入跨越第 128/256 行分块边界验证逐像素一致
        const int w = 512, h = 200;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        engine.AppendConfirmed(MakeSyntheticFrame(w, h, 100), 100);
        engine.AppendConfirmed(MakeSyntheticFrame(w, h, 200), 100);

        Assert.Equal(400, engine.Height);
        var actual = ExtractPixels(engine.Snapshot(preview: false));
        var expected = MakeSyntheticFrame(w, 400, 0);

        // 重点核对跨 tile 边界附近 [120..136] 与 [248..264] 以及整张图逐像素相等
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void T07_LivePreview_DoesNotMutateFinalCanvasAndCachesUnchangedFrames()
    {
        const int w = 480, h = 300;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        engine.AppendConfirmed(MakeSyntheticFrame(w, h, 120), 120);
        engine.AppendConfirmed(MakeSyntheticFrame(w, h, 240), 120);

        var beforePixels = ExtractPixels(engine.Snapshot(preview: false));

        var p1 = engine.Snapshot(preview: true);
        var p2 = engine.Snapshot(preview: true);
        // 画布未变时复用同一冻结预览对象（零分配）
        Assert.Same(p1, p2);

        var afterPixels = ExtractPixels(engine.Snapshot(preview: false));
        Assert.Equal(beforePixels, afterPixels);
    }

    [Fact]
    public void T08_FramePool_ReuseDeduplicationAndNoCrossSessionLeak()
    {
        const int frameBytes = 320 * 240 * 4;
        using var pool = new ScrollFramePool(frameBytes, maxRetained: 2);

        var a = pool.Rent();
        var b = pool.Rent();
        var c = pool.Rent();
        Assert.Equal(3, pool.RentMisses);
        Assert.Equal(0, pool.RentHits);

        Assert.True(pool.Return(a));
        // 同一数组重复归还必须被忽略
        Assert.False(pool.Return(a));
        Assert.Equal(1, pool.DuplicateReturnsIgnored);

        Assert.True(pool.Return(b));
        // 超出 maxRetained=2 时直接丢弃，不无限增长
        Assert.False(pool.Return(c));
        Assert.Equal(2, pool.RetainedCount);

        // 尺寸不符的数组绝不入池
        Assert.False(pool.Return(new byte[16]));

        var reused = pool.Rent();
        Assert.True(ReferenceEquals(reused, a) || ReferenceEquals(reused, b));
        Assert.Equal(1, pool.RentHits);

        pool.Dispose();
        Assert.Equal(0, pool.RetainedCount);
        Assert.False(pool.Return(reused));
    }

    [Fact]
    public void T09_FailedRecoveryAndNoOverlap_DoNotCorruptCanvas()
    {
        const int w = 360, h = 280;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        engine.AppendOwned(MakeSyntheticFrame(w, h, 90), direction: 1);

        var cleanPixels = ExtractPixels(engine.Snapshot(preview: false));
        int cleanHeight = engine.Height;

        // 注入完全不相关的噪声帧，验证正常通道与 ReevaluateOwned 均拒绝且不污染画布
        var noise = MakeSyntheticFrame(w, h, 0, tick: 777, dynamicRightFraction: 1.0);
        var r1 = engine.AppendOwned(noise, direction: 1);
        var r2 = engine.ReevaluateOwned(noise, direction: 1);
        Assert.Equal(StitchStatus.NoOverlap, r1.Status);
        Assert.Equal(StitchStatus.NoOverlap, r2.Status);
        Assert.Equal(cleanHeight, engine.Height);
        Assert.Equal(cleanPixels, ExtractPixels(engine.Snapshot(preview: false)));
    }

    [Fact]
    public void T10_DisposedEngine_RejectsFurtherWritesAndReleasesMemory()
    {
        const int w = 320, h = 240;
        var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        Assert.True(engine.EstimatedCanvasBytes > 0);

        engine.Dispose();
        Assert.Equal(0, engine.Height);
        Assert.Equal(0, engine.EstimatedCanvasBytes);
        Assert.Equal(0, engine.EstimatedUndoBytes);

        Assert.Throws<ObjectDisposedException>(() => engine.AppendOwned(MakeSyntheticFrame(w, h, 50)));
        Assert.Throws<ObjectDisposedException>(() => engine.Snapshot(preview: false));
        Assert.Throws<ObjectDisposedException>(() => engine.ExportAndRelease());
    }

    [Fact]
    public void T11_RepeatedStartAndCancel_50Iterations_NoStateLeak()
    {
        const int w = 240, h = 200;
        for (int i = 0; i < 50; i++)
        {
            using var pool = new ScrollFramePool(w * h * 4, maxRetained: 4);
            using var engine = new ScrollEngine(w, h);
            var f0 = MakeSyntheticFrame(w, h, i * 10);
            var f1 = MakeSyntheticFrame(w, h, i * 10 + 79);
            Assert.Equal(StitchStatus.FirstFrame, engine.AppendOwned(f0).Status);
            Assert.Equal(StitchStatus.Ok, engine.AppendOwned(f1, direction: 1).Status);
            _ = engine.Snapshot(preview: true);
            var tmp = pool.Rent();
            pool.Return(tmp);
        }
    }

    [Fact]
    public void T12_RepeatedCompleteSessions_AllProduceValidFrozenBitmaps()
    {
        const int w = 320, h = 240;
        for (int s = 0; s < 8; s++)
        {
            using var engine = new ScrollEngine(w, h);
            engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
            engine.AppendOwned(MakeSyntheticFrame(w, h, 81), direction: 1);
            engine.AppendOwned(MakeSyntheticFrame(w, h, 162), direction: 1);

            var bmp = engine.ExportAndRelease();
            Assert.True(bmp.IsFrozen);
            Assert.Equal(w, bmp.PixelWidth);
            Assert.Equal(h + 162, bmp.PixelHeight);
            Assert.Equal(0, engine.EstimatedCanvasBytes);
        }
    }

    [Theory]
    [InlineData(600, 450)]   // 125% DPI 典型物理选区
    [InlineData(720, 540)]   // 150% DPI 典型物理选区
    [InlineData(840, 525)]   // 175% DPI 典型物理选区
    [InlineData(960, 600)]   // 200% DPI 典型物理选区
    public void T13_MixedDpiPhysicalViewportSizes_StitchAndExportCleanly(int w, int h)
    {
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        var r = engine.AppendOwned(MakeSyntheticFrame(w, h, 137), direction: 1);
        Assert.Equal(StitchStatus.Ok, r.Status);
        Assert.Equal(137, r.Dy);

        var bmp = engine.ExportAndRelease();
        Assert.Equal(w, bmp.PixelWidth);
        Assert.Equal(h + 137, bmp.PixelHeight);
    }

    [Fact]
    public void T14_CanvasCapacityLimit_TriggersHeightLimitWithoutCorruption()
    {
        const int w = 320, h = 200, limit = 500;
        using var engine = new ScrollEngine(w, h, limit);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        Assert.Equal(StitchStatus.Ok, engine.AppendConfirmed(MakeSyntheticFrame(w, h, 150), 150).Status);
        Assert.Equal(350, engine.Height);

        var over = engine.AppendConfirmed(MakeSyntheticFrame(w, h, 310), 160);
        Assert.Equal(StitchStatus.HeightLimit, over.Status);
        Assert.Equal(350, engine.Height);

        var bmp = engine.ExportAndRelease();
        Assert.Equal(350, bmp.PixelHeight);
    }

    [Fact]
    public async Task T15_TaskCancellationAndExceptionCleanup_ReleasesResourcesSafely()
    {
        const int w = 320, h = 240;
        using var cts = new CancellationTokenSource();
        using var engine = new ScrollEngine(w, h);
        using var pool = new ScrollFramePool(w * h * 4, maxRetained: 2);

        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();
                engine.AppendOwned(MakeSyntheticFrame(w, h, 80));
            }, cts.Token);
        });

        Assert.Equal(h, engine.Height);
        pool.Dispose();
        engine.Dispose();
        Assert.Equal(0, engine.EstimatedCanvasBytes);
        Assert.Equal(0, pool.RetainedCount);
    }

    [Fact]
    public void T16_ExportAndRelease_PixelIdenticalToSnapshot()
    {
        const int w = 400, h = 260;
        using var engine = new ScrollEngine(w, h);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 0));
        engine.AppendOwned(MakeSyntheticFrame(w, h, 79), direction: 1);
        engine.AppendOwned(MakeSyntheticFrame(w, h, 160), direction: 1);
        engine.AppendConfirmed(MakeSyntheticFrame(w, h, -64), -64);

        var snapPixels = ExtractPixels(engine.Snapshot(preview: false));
        var exportBmp = engine.ExportAndRelease();
        var exportPixels = ExtractPixels(exportBmp);

        Assert.Equal(snapPixels, exportPixels);
        Assert.Equal(0, engine.EstimatedCanvasBytes);
        Assert.Equal(0, engine.EstimatedUndoBytes);
    }

    [Fact]
    public void T17_SimdVsScalarSad_AndPredictedVsFullSearch_ExactMatch()
    {
        const int w = 512, h = 384;
        var f0 = MakeSyntheticFrame(w, h, 0, tick: 1, dynamicRightFraction: 0.45);
        var f1 = MakeSyntheticFrame(w, h, 137, tick: 2, dynamicRightFraction: 0.45);

        // 1) 验证 SIMD 与标量 SAD 在 step=1/2/3、candidate=true/false、多种位移下逐位一致
        int[] steps = [1, 2, 3];
        int[] testDys = [0, 79, 137, -45];
        foreach (int step in steps)
        foreach (int dy in testDys)
        foreach (bool candidate in new[] { false, true })
        {
            int simd = DynamicBlockAnalyzer.ComputeBlockSadSimd(f0, f1, w, h, 48, 96, 96, 144, dy, step, candidate);
            int scalar = DynamicBlockAnalyzer.ComputeBlockSadScalar(f0, f1, w, h, 48, 96, 96, 144, dy, step, candidate);
            Assert.Equal(scalar, simd);
        }

        // 2) 验证分层预测路径与完整搜索路径在奇数位移 137px 上结果一致
        var aFast = new DynamicBlockAnalyzer(w, h);
        var aFull = new DynamicBlockAnalyzer(w, h);
        var rFast = aFast.Analyze(f0, f1, preferredDirection: 1, hintDy: 136);
        var rFull = aFull.AnalyzeFullSearch(f0, f1, preferredDirection: 1, hintDy: 136);

        Assert.True(rFast.Matched);
        Assert.True(rFull.Matched);
        Assert.Equal(137, rFast.Dy);
        Assert.Equal(rFull.Dy, rFast.Dy);

        // 3) 验证周期性重复页面不会绕过预测防伪护栏误提交
        var p0 = MakeSyntheticFrame(w, h, 0, periodic: true);
        var p1 = MakeSyntheticFrame(w, h, 40, periodic: true);
        var aPer = new DynamicBlockAnalyzer(w, h);
        var rPer = aPer.Analyze(p0, p1, preferredDirection: 1, hintDy: 40);
        Assert.False(rPer.Matched && rPer.Dy != 0);
    }

    [Fact]
    public void T18_OversizedDimensions_IntegerOverflowProtected()
    {
        // 极端宽/高不能发生整数溢出回绕成负数
        Assert.Equal(0, ScrollGeometry.MaxCanvasHeight(0, 10000));
        Assert.Equal(0, ScrollGeometry.MaxCanvasHeight(-100, 10000));
        int maxFor4K = ScrollGeometry.MaxCanvasHeight(3840, int.MaxValue);
        Assert.InRange(maxFor4K, 1, ScrollGeometry.MaxHardHeight);
        Assert.True((long)3840 * maxFor4K <= ScrollGeometry.MaxCanvasPixels);

        int maxForUltraWide = ScrollGeometry.MaxCanvasHeight(100_000, int.MaxValue);
        Assert.True((long)100_000 * maxForUltraWide <= ScrollGeometry.MaxCanvasPixels);
    }

    [Fact]
    public void LoadMonitor_HysteresisSmoothlyScalesUpAndDown()
    {
        var mon = new ScrollLoadMonitor();
        Assert.Equal(ScrollLoadLevel.Low, mon.CurrentLevel);

        // 单次抖动不立即升档
        mon.RecordMatch(110, queueDepth: 1, canvasBytes: 20L * 1024 * 1024);
        Assert.Equal(ScrollLoadLevel.Low, mon.CurrentLevel);

        // 连续 2 次高耗时才平滑升档（Low -> Medium）
        mon.RecordMatch(110, queueDepth: 1, canvasBytes: 20L * 1024 * 1024);
        Assert.Equal(ScrollLoadLevel.Medium, mon.CurrentLevel);
        Assert.True(mon.CurrentPolicy.PreviewIntervalMs > 65);

        // 连续高负载进一步升到 High
        mon.RecordMatch(120, queueDepth: 2, canvasBytes: 230L * 1024 * 1024);
        mon.RecordMatch(120, queueDepth: 2, canvasBytes: 230L * 1024 * 1024);
        Assert.Equal(ScrollLoadLevel.High, mon.CurrentLevel);
        Assert.Equal(1, mon.CurrentPolicy.MaxPendingQueue);

        // 降级需要连续 3 次低负载，避免频繁横跳
        for (int i = 0; i < 6; i++)
            mon.RecordMatch(10, queueDepth: 0, canvasBytes: 10L * 1024 * 1024);
        Assert.True(mon.CurrentLevel < ScrollLoadLevel.High);

        // 画布接近极限内存时安全进入 Critical 建议暂停自动滚动
        mon.Reset();
        for (int i = 0; i < 3; i++)
            mon.RecordMatch(50, queueDepth: 0, canvasBytes: 350L * 1024 * 1024);
        Assert.Equal(ScrollLoadLevel.Critical, mon.CurrentLevel);
        Assert.True(mon.CurrentPolicy.ShouldPauseAuto);
    }

    [Fact]
    public void PredictedPathRejectsOddPeriodRepeatedRows()
    {
        const int w = 384, h = 288, period = 105;
        var band = MakeSyntheticFrame(w, period, 0);
        byte[] Repeat(int offset)
        {
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(band, (offset + y) % period * w * 4, pixels, y * w * 4, w * 4);
            return pixels;
        }
        var a = Repeat(0);
        var b = Repeat(39);
        var full = new DynamicBlockAnalyzer(w,h).AnalyzeFullSearch(a,b,1,39);
        var fast = new DynamicBlockAnalyzer(w,h).Analyze(a,b,1,39);
        Assert.False(full.Matched && full.Dy != 0);
        Assert.Equal(full.Dy,fast.Dy);
    }

    [Fact]
    public void PreviewRetainsPendingChangesWhenPrependingBeforeRefresh()
    {
        const int w=320, h=256;
        using var engine = new ScrollEngine(w,h);
        engine.Append(MakeSyntheticFrame(w,h,600));
        engine.Snapshot(true);
        engine.AppendConfirmed(MakeSyntheticFrame(w,h,536),-64);
        engine.Snapshot(true);
        var changed=MakeSyntheticFrame(w,h,472,1,0.5);
        engine.AppendConfirmed(changed,-64);
        engine.AppendConfirmed(MakeSyntheticFrame(w,h,408,2,0.5),-64);
        engine.AppendConfirmed(MakeSyntheticFrame(w,h,344,3,0.5),-64);
        var p=engine.Snapshot(true);
        var actual=ExtractPixels(p);
        var canvas=ExtractPixels(engine.Snapshot());
        for(int y=0; y<p.PixelHeight; y++)
        for(int x=0; x<p.PixelWidth; x++)
            Assert.Equal(canvas[(y*2*w+x*2)*4],actual[(y*p.PixelWidth+x)*4]);
    }

    [Fact]
    public void ExplicitRestartClearsTransientOverloadButNotMemoryGuard()
    {
        var load = new ScrollLoadMonitor();
        for (int i = 0; i < 8; i++) load.RecordMatch(400, 0, 0);
        Assert.True(load.CurrentPolicy.ShouldPauseAuto);
        load.PrepareAutoRestart();
        Assert.Equal(ScrollLoadLevel.High, load.CurrentLevel);
        load.Reset();
        load.RecordMatch(1, 0, 350L * 1024 * 1024);
        load.PrepareAutoRestart();
        Assert.True(load.CurrentPolicy.ShouldPauseAuto);
    }

    [Fact]
    public void FailedExportKeepsAllTilesForRetry()
    {
        const int width = 128, height = 256;
        var canvas = new ScrollCanvas(width * 4);
        var source = MakeSyntheticFrame(width, height, 0);
        canvas.Extend(0,height);
        canvas.Write(0,source);
        // 请求不存在的下一块，模拟已写出部分像素后导出中断。
        Assert.Throws<ArgumentOutOfRangeException>(() => canvas.ExportAndRelease(height+1));
        Assert.True(source.AsSpan().SequenceEqual(ExtractPixels(canvas.ExportAndRelease(height))));
        Assert.Equal(0,canvas.EstimatedBytes);
    }
}
