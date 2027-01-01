using Sillshot.Core.ScrollCapture;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>
/// 动静混合页面长截图 20 类合成帧全场景回归测试：
/// 除验证返回状态外，同时校验真实位移零误差、最终画布高度、静态区逐像素保真、
/// 动态区原始像素保留（不被涂黑/模糊/删除）以及不可靠帧零污染。
/// </summary>
public class DynamicMixedScrollTests
{
    private const int W = 384, H = 288;

    private static byte[] MakeStaticBase(int scrollY, int height = H, bool sparseWhitespace = false)
    {
        var data = new byte[W * height * 4];
        for (int y = 0; y < height; y++)
        {
            int docRow = scrollY + y;
            var rng = new Random(12000 + docRow * 31);
            bool blankBand = sparseWhitespace && (docRow % 44 >= 12);
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                if (blankBand)
                {
                    data[i] = 248; data[i + 1] = 248; data[i + 2] = 250; data[i + 3] = 255;
                    continue;
                }
                // 高纹理非周期文本/卡片内容
                byte b = (byte)rng.Next(20, 235);
                byte g = (byte)rng.Next(20, 235);
                byte r = (byte)rng.Next(20, 235);
                data[i] = b; data[i + 1] = g; data[i + 2] = r; data[i + 3] = 255;
            }
        }
        return data;
    }

    private static void PaintDynamicBox(byte[] frame, int x0, int y0, int x1, int y1, int tick, int seed = 77)
    {
        x0 = Math.Clamp(x0, 0, W);
        x1 = Math.Clamp(x1, 0, W);
        y0 = Math.Clamp(y0, 0, H);
        y1 = Math.Clamp(y1, 0, H);
        for (int y = y0; y < y1; y++)
        {
            var rng = new Random(seed + tick * 7919 + y * 131);
            for (int x = x0; x < x1; x++)
            {
                int i = (y * W + x) * 4;
                frame[i] = (byte)rng.Next(15, 245);
                frame[i + 1] = (byte)rng.Next(15, 245);
                frame[i + 2] = (byte)rng.Next(15, 245);
                frame[i + 3] = 255;
            }
        }
    }

    private static byte[] SnapshotPixels(ScrollEngine engine)
    {
        var bmp = engine.Snapshot();
        var buf = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
        bmp.CopyPixels(buf, bmp.PixelWidth * 4, 0);
        return buf;
    }

    private static void AssertStaticBandMatches(byte[] canvas, int canvasH, int x0, int x1, int yStart, int yEnd)
    {
        byte[] truth = MakeStaticBase(0, canvasH);
        for (int y = yStart; y < yEnd; y++)
        for (int x = x0; x < x1; x++)
        {
            int i = (y * W + x) * 4;
            Assert.Equal(truth[i], canvas[i]);
            Assert.Equal(truth[i + 1], canvas[i + 1]);
            Assert.Equal(truth[i + 2], canvas[i + 2]);
        }
    }

    private static void AssertDynamicRegionNotBlankedOrZeroed(byte[] canvas, int x0, int y0, int x1, int y1)
    {
        int nonBlack = 0, varying = 0;
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1 - 1; x++)
        {
            int i = (y * W + x) * 4;
            if (canvas[i] > 5 || canvas[i + 1] > 5 || canvas[i + 2] > 5) nonBlack++;
            if (Math.Abs(canvas[i] - canvas[i + 4]) > 8) varying++;
        }
        Assert.True(nonBlack > (x1 - x0) * (y1 - y0) / 2, "动态区域被涂黑或删除");
        Assert.True(varying > (x1 - x0) * (y1 - y0) / 4, "动态区域被纯色填充或模糊");
    }

    [Theory]
    [InlineData(0.10)] // 1. 90% 静态正文 + 10% 动画
    [InlineData(0.30)] // 2. 70% 静态正文 + 30% 视频
    [InlineData(0.50)] // 3. 50% 静态内容 + 50% GIF
    [InlineData(0.68)] // 4. ~30% 静态内容 + ~70% 动态内容
    public void MixedStaticAndDynamicRatios_StitchExactDisplacementAndPreservePixels(double dynamicFraction)
    {
        int dynW = (int)(W * dynamicFraction);
        int staticEndX = W - dynW;

        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY);
            PaintDynamicBox(f, staticEndX, 0, W, H, tick);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1));
        var r1 = engine.Append(Build(78, 2), direction: 1);
        var r2 = engine.Append(Build(156, 3), direction: 1);

        Assert.Equal(StitchStatus.Ok, r1.Status);
        Assert.Equal(78, r1.Dy);
        Assert.Equal(StitchStatus.Ok, r2.Status);
        Assert.Equal(78, r2.Dy);
        Assert.Equal(H + 156, engine.Height);

        var canvas = SnapshotPixels(engine);
        // 验证静态区域无重复、无缺失，逐像素与真值完全一致
        AssertStaticBandMatches(canvas, engine.Height, 0, Math.Max(16, staticEndX - 2), 0, engine.Height);
        // 验证动态区域保留真实画面，未被抹黑/纯色填充
        AssertDynamicRegionNotBlankedOrZeroed(canvas, staticEndX + 2, 10, W - 2, H - 10);
    }

    [Fact]
    public void LeftStaticText_RightPlayingVideo_StitchesAccurately()
    {
        // 5. 左侧静态正文 + 右侧播放视频（含视频播放未滚动的局部刷新检验）
        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY);
            PaintDynamicBox(f, W / 2, 24, W - 16, H - 24, tick, seed: 303);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1));

        // 16. 局部视频刷新但未滚动：不追加画布、不报未接上
        var refresh = engine.Append(Build(0, 2));
        Assert.Equal(StitchStatus.Ok, refresh.Status);
        Assert.Equal(0, refresh.Dy);
        Assert.Equal(H, engine.Height);

        // 正常滚动 84px
        var scrolled = engine.Append(Build(84, 3), direction: 1);
        Assert.Equal(StitchStatus.Ok, scrolled.Status);
        Assert.Equal(84, scrolled.Dy);
        Assert.Equal(H + 84, engine.Height);
    }

    [Fact]
    public void ChatWithAnimatedStickers_ScrollingWithContent_StitchesAccurately()
    {
        // 6. 聊天记录中包含动态表情 & 11. 动态区域随页面共同滚动
        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY);
            // 两条位于文档坐标 y=110..170 和 y=240..300 的动态表情随页面共同滚动
            PaintDynamicBox(f, 48, 110 - scrollY, 128, 170 - scrollY, tick, seed: 91);
            PaintDynamicBox(f, 200, 240 - scrollY, 280, 300 - scrollY, tick, seed: 193);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1));
        Assert.Equal(72, engine.Append(Build(72, 2), 1).Dy);
        Assert.Equal(68, engine.Append(Build(140, 3), 1).Dy);
        Assert.Equal(H + 140, engine.Height);
    }

    [Fact]
    public void FileExplorerSelection_HoverHighlight_AndTaskManagerMetrics_DoNotTriggerFalseMismatch()
    {
        // 7. 文件管理器单击选中文件 & 8. 任务管理器数字持续刷新 & 9. 鼠标悬停高亮变化
        byte[] Build(int scrollY, int tick, int highlightRow)
        {
            var f = MakeStaticBase(scrollY);
            // 模拟右侧任务管理器 CPU/内存数字持续刷新
            PaintDynamicBox(f, W * 2 / 3, 0, W - 12, H, tick, seed: 404);
            // 模拟某一行被单击选中或鼠标悬停高亮变蓝
            if (highlightRow >= 0)
            {
                int y0 = highlightRow * 24;
                int y1 = Math.Min(H, y0 + 22);
                for (int y = y0; y < y1; y++)
                for (int x = 0; x < W - 14; x++)
                {
                    int i = (y * W + x) * 4;
                    f[i] = (byte)Math.Min(255, f[i] + 45);
                    f[i + 1] = (byte)(f[i + 1] * 0.85);
                    f[i + 2] = (byte)(f[i + 2] * 0.75);
                }
            }
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1, highlightRow: 2));
        // 未滚动仅切换选中行/悬停高亮 + 数字刷新
        var rHover = engine.Append(Build(0, 2, highlightRow: 5));
        Assert.Equal(StitchStatus.Ok, rHover.Status);
        Assert.Equal(0, rHover.Dy);
        Assert.Equal(H, engine.Height);

        // 随后正常向下滚 76px
        var rScroll = engine.Append(Build(76, 3, highlightRow: 5), direction: 1);
        Assert.Equal(StitchStatus.Ok, rScroll.Status);
        Assert.Equal(76, rScroll.Dy);
        Assert.Equal(H + 76, engine.Height);
    }

    [Fact]
    public void FixedNavbarWithFixedDynamicAd_StitchesAndRecoversWhenAdDisappears()
    {
        // 10. 固定导航栏与动态广告同时存在 & 12. 动态区域固定不随页面滚动 & 13. 动态区域消失后恢复为静态
        byte[] Build(int scrollY, int tick, bool showDynamicAd)
        {
            var f = MakeStaticBase(scrollY);
            // 顶部 32px 固定导航栏（静止不滚）
            for (int y = 0; y < 32; y++)
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                f[i] = f[i + 1] = f[i + 2] = (byte)((x * 5 + y * 9) % 180 + 40);
            }
            // 右下角固定动态广告（不随页面滚，逐帧变化）
            if (showDynamicAd)
                PaintDynamicBox(f, W - 130, H - 110, W - 14, H - 10, tick, seed: 555);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1, showDynamicAd: true));
        Assert.Equal(74, engine.Append(Build(74, 2, showDynamicAd: true), 1).Dy);
        Assert.Equal(74, engine.Append(Build(148, 3, showDynamicAd: true), 1).Dy);
        // 动态广告消失后，该区域恢复参与静态拼接
        Assert.Equal(74, engine.Append(Build(222, 4, showDynamicAd: false), 1).Dy);
        Assert.Equal(H + 222, engine.Height);
    }

    [Fact]
    public void LargeWhitespaceWithSmallDynamicArea_StitchesWithoutPureWhiteVotingError()
    {
        // 14. 大面积留白与少量动态内容
        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY, sparseWhitespace: true);
            PaintDynamicBox(f, W - 76, 60, W - 20, 116, tick, seed: 888);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(0, 1));
        var r = engine.Append(Build(66, 2), direction: 1);
        Assert.Equal(StitchStatus.Ok, r.Status);
        Assert.Equal(66, r.Dy);
        Assert.Equal(H + 66, engine.Height);
    }

    [Fact]
    public void RepeatedCardLayoutWithDynamicThumbnails_RejectsAmbiguityWithoutFalseCommit()
    {
        // 15. 重复卡片布局与动态缩略图：纯周期重复不能瞎猜位移；有真实外部先验且不冲突时才能校验
        byte[] PeriodicCards(int scrollY, int tick)
        {
            var data = new byte[W * H * 4];
            for (int y = 0; y < H; y++)
            {
                int cycleRow = (scrollY + y) % 48;
                var rng = new Random(700 + cycleRow);
                for (int x = 0; x < W; x++)
                {
                    int i = (y * W + x) * 4;
                    byte v = (byte)rng.Next(256);
                    data[i] = data[i + 1] = data[i + 2] = v;
                    data[i + 3] = 255;
                }
            }
            PaintDynamicBox(data, 16, 16, 96, 96, tick, seed: 612);
            return data;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(PeriodicCards(0, 1));
        // 纯周期卡片滚动 70px（存在 22px 与 70px 周期歧义）：严禁错误提交假位移
        var r = engine.Append(PeriodicCards(70, 2), direction: 1);
        Assert.Equal(StitchStatus.NoOverlap, r.Status);
        Assert.Equal(H, engine.Height);
    }

    [Fact]
    public void BidirectionalMixedScroll_UpAndDownBothPreserveExactHeight()
    {
        // 17. 自动向上及向下动静混合滚动
        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY);
            PaintDynamicBox(f, W - 120, 40, W - 16, H - 40, tick, seed: 999);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        engine.Append(Build(140, 1));
        Assert.Equal(70, engine.Append(Build(210, 2), direction: 1).Dy);
        Assert.Equal(-70, engine.Append(Build(140, 3), direction: -1).Dy);
        Assert.Equal(-70, engine.Append(Build(70, 4), direction: -1).Dy);
        Assert.Equal(-70, engine.Append(Build(0, 5), direction: -1).Dy);
        Assert.Equal(H + 210, engine.Height);
    }

    [Fact]
    public void DynamicObjectAcrossSeam_PrefersStaticSeamAndPreservesDynamicContent()
    {
        // 18. 动态内容跨越拼接接缝：优先避开动态块选接缝并保留完整动态画面
        byte[] Build(int scrollY, int tick)
        {
            var f = MakeStaticBase(scrollY);
            // 中部左侧放一个动态块（y=100..160）
            PaintDynamicBox(f, 32, 100, 160, 160, tick, seed: 1234);
            return f;
        }

        var analyzer = new DynamicBlockAnalyzer(W, H);
        var f0 = Build(0, 1);
        var f1 = Build(64, 2);
        var res = analyzer.Analyze(f0, f1, preferredDirection: 1);
        Assert.True(res.Matched);
        Assert.Equal(64, res.Dy);
        // 接缝应避开动态高残差块所在行带 [100..160)
        Assert.True(res.Seam < 100 || res.Seam >= 160, $"接缝 {res.Seam} 切穿了动态区域 [100,160)");

        var engine = new ScrollEngine(W, H);
        engine.Append(f0);
        Assert.Equal(64, engine.Append(f1, 1).Dy);
        var canvas = SnapshotPixels(engine);
        AssertDynamicRegionNotBlankedOrZeroed(canvas, 34, 102, 158, 158);
    }

    [Fact]
    public void FullDynamicVideoWithNoStaticReference_SafelyPausesWithoutCorruption()
    {
        // 19. 全动态且没有可靠参照时安全暂停（返回 NoOverlap，不污染画布）
        byte[] FullVideo(int tick)
        {
            var f = new byte[W * H * 4];
            PaintDynamicBox(f, 0, 0, W, H, tick, seed: 4242);
            return f;
        }

        var engine = new ScrollEngine(W, H);
        var first = FullVideo(1);
        engine.Append(first);
        var r = engine.Append(FullVideo(2), direction: 1);
        Assert.Equal(StitchStatus.NoOverlap, r.Status);
        Assert.Equal(H, engine.Height);

        var canvas = SnapshotPixels(engine);
        Assert.True(first.AsSpan().SequenceEqual(canvas));
    }

    [Fact]
    public void LongRunningMixedSession_ReusesBuffersAndMaintainsExactHeight()
    {
        // 20. 连续长时间滚动后的稳定性与资源边界（12 轮动静混合滚动）
        var engine = new ScrollEngine(W, H);
        int scroll = 0;
        byte[] Make(int s, int t)
        {
            var f = MakeStaticBase(s);
            PaintDynamicBox(f, W - 110, 32, W - 16, H - 32, t, seed: 777);
            return f;
        }

        engine.AppendOwned(Make(0, 0));
        for (int step = 1; step <= 12; step++)
        {
            scroll += 64;
            var r = engine.AppendOwned(Make(scroll, step), direction: 1);
            Assert.Equal(StitchStatus.Ok, r.Status);
            Assert.Equal(64, r.Dy);
        }
        Assert.Equal(H + 12 * 64, engine.Height);
        var preview = engine.Snapshot(preview: true);
        Assert.True(preview.IsFrozen);
        var full = engine.Snapshot(preview: false);
        Assert.True(full.IsFrozen);
        Assert.Equal(H + 12 * 64, full.PixelHeight);
    }

    [Theory]
    [InlineData(79)]
    [InlineData(-79)]
    public void MixedOddDisplacement(int dy)
    {
        var a = MakeStaticBase(100);
        var b = MakeStaticBase(100 + dy);
        PaintDynamicBox(a, 128, 0, W, H, 1);
        PaintDynamicBox(b, 128, 0, W, H, 2);
        var e = new ScrollEngine(W, H);
        e.Append(a);
        Assert.Equal(dy, new DynamicBlockAnalyzer(W,H).Analyze(a,b,Math.Sign(dy)).Dy);
        var r = e.Append(b, Math.Sign(dy));
        Assert.Equal(dy, r.Dy);
        Assert.Equal(H + Math.Abs(dy), e.Height);
    }

    [Fact]
    public void ShortViewportCannotProvideEnoughBlocks()
    {
        var result = new DynamicBlockAnalyzer(W,32).Analyze(MakeStaticBase(0,32), MakeStaticBase(20,32));
        Assert.False(result.Matched);
    }

    [Fact]
    public void RecoveryRejectsConflictingPositionWithoutChangingCanvas()
    {
        var a = MakeStaticBase(0);
        var b = MakeStaticBase(78);
        PaintDynamicBox(a, 128, 0, W, H, 1);
        PaintDynamicBox(b, 128, 0, W, H, 2);
        var e = new ScrollEngine(W, H);
        e.Append(a);
        var result = e.ReevaluateOwned(b, 1, 160);
        Assert.Equal(StitchStatus.NoOverlap, result.Status);
        Assert.True(a.AsSpan().SequenceEqual(SnapshotPixels(e)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void UnresponsiveAtMidpointIsNotBoundary(int direction)
    {
        var ctrl = new AdaptiveScrollController(800);
        ctrl.RecordStep(new ScrollStepFeedback(true,1,direction,direction*120,680,true,false,false,false,false,.95,.95,40,80));
        var middle = new ScrollPosition("pane",800,20,50);
        var still = new ScrollStepFeedback(true,1,direction,0,800,false,true,true,false,false,1,1,0,180,middle,middle);
        ctrl.RecordStep(still);
        ctrl.RecordStep(still);
        Assert.Equal(ScrollStepOutcome.TargetUnresponsive,ctrl.RecordStep(still));
    }
}
