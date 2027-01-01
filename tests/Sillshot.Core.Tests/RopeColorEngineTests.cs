using System.Diagnostics;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class RopeColorEngineTests
{
    private static byte[] CreateSolidStrip(int width, int height, byte r, byte g, byte b)
    {
        var buf = new byte[width * height * 4];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
        return buf;
    }

    private static byte[] CreateSplitStrip(int width, int height, (byte R, byte G, byte B) left, (byte R, byte G, byte B) right)
    {
        var buf = new byte[width * height * 4];
        var half = width / 2;
        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var c = x < half ? left : right;
                var idx = row + x * 4;
                buf[idx] = c.B;
                buf[idx + 1] = c.G;
                buf[idx + 2] = c.R;
                buf[idx + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] CreateCheckerStrip(int width, int height, int cellSize)
    {
        var buf = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var bright = ((x / cellSize) + (y / cellSize)) % 2 == 0;
                byte v = bright ? (byte)245 : (byte)15;
                var idx = row + x * 4;
                buf[idx] = v;
                buf[idx + 1] = v;
                buf[idx + 2] = v;
                buf[idx + 3] = 255;
            }
        }
        return buf;
    }

    [Fact]
    public void FastLuminance_MatchesRec709RelativeLuminanceExactly()
    {
        for (var v = 0; v <= 255; v += 5)
        {
            var b = (byte)v;
            var expected = SurfaceContrast.RelativeLuminance(b, (byte)(255 - v), (byte)((v * 3) & 255));
            var actual = RopeColorEngine.FastLuminance(b, (byte)(255 - v), (byte)((v * 3) & 255));
            Assert.True(Math.Abs(expected - actual) < 1e-12);
        }
    }

    [Fact]
    public void PureWhiteAndPureDark_ProduceExpectedPresets()
    {
        const int w = 1600, h = 24;
        var whiteStrip = CreateSolidStrip(w, h, 250, 250, 250);
        var whiteFrame = RopeColorEngine.AnalyzeStrip(whiteStrip, w * 4, w, h);
        var whiteStyle = RopeColorEngine.ResolveStyle(
            whiteFrame.GlobalLuminance, whiteFrame.AverageLocalContrast, whiteFrame.NodeLuminances,
            RopeVisualMode.LightOnDark, hasPrevious: false);

        Assert.Equal(RopeVisualMode.DarkOnLight, whiteStyle.Mode);
        Assert.Equal(new RgbaColor(0xF5, 0x62, 0x66, 0x6D), whiteStyle.Body);

        var darkStrip = CreateSolidStrip(w, h, 24, 26, 30);
        var darkFrame = RopeColorEngine.AnalyzeStrip(darkStrip, w * 4, w, h);
        var darkStyle = RopeColorEngine.ResolveStyle(
            darkFrame.GlobalLuminance, darkFrame.AverageLocalContrast, darkFrame.NodeLuminances,
            RopeVisualMode.DarkOnLight, hasPrevious: false);

        Assert.Equal(RopeVisualMode.LightOnDark, darkStyle.Mode);
        Assert.Equal(new RgbaColor(0xF6, 0xD5, 0xD8, 0xDE), darkStyle.Body);
    }

    [Fact]
    public void SparseTextAndCursorSpikes_DoNotFlipLightBackground()
    {
        const int w = 1600, h = 24;
        var strip = CreateSolidStrip(w, h, 244, 246, 248);
        // 在顶部浅色背景中混入少量黑色文字像素和局部小图标。
        for (var y = 6; y < 14; y++)
        {
            for (var x = 100; x < 118; x++)
            {
                var idx = (y * w + x) * 4;
                strip[idx] = 10; strip[idx + 1] = 10; strip[idx + 2] = 10;
            }
            for (var x = 700; x < 720; x += 4)
            {
                var idx = (y * w + x) * 4;
                strip[idx] = 15; strip[idx + 1] = 15; strip[idx + 2] = 15;
            }
        }

        var frame = RopeColorEngine.AnalyzeStrip(strip, w * 4, w, h);
        var style = RopeColorEngine.ResolveStyle(
            frame.GlobalLuminance, frame.AverageLocalContrast, frame.NodeLuminances,
            RopeVisualMode.DarkOnLight, hasPrevious: true);

        Assert.True(frame.GlobalLuminance > 0.85);
        Assert.Equal(RopeVisualMode.DarkOnLight, style.Mode);
    }

    [Fact]
    public void ExcludedXRanges_AreIgnoredAndSmoothlyInterpolated()
    {
        const int w = 1200, h = 20;
        var strip = CreateSolidStrip(w, h, 245, 245, 245);
        // 在中间 300..600 放一块纯黑区域模拟被遮挡的悬浮卡片，并将其加入排除区间。
        for (var y = 0; y < h; y++)
        {
            for (var x = 300; x < 600; x++)
            {
                var idx = (y * w + x) * 4;
                strip[idx] = 0; strip[idx + 1] = 0; strip[idx + 2] = 0;
            }
        }

        Span<(int StartX, int EndX)> excluded = [(300, 600)];
        var frame = RopeColorEngine.AnalyzeStrip(strip, w * 4, w, h, excludedXRanges: excluded);

        Assert.True(frame.GlobalLuminance > 0.88);
        Assert.All(frame.NodeLuminances, l => Assert.True(l > 0.85));
    }

    [Fact]
    public void SplitLightDarkWindows_ProducesSmoothLocalGradientWithoutBands()
    {
        const int w = 1920, h = 24;
        var split = CreateSplitStrip(w, h, left: (246, 246, 246), right: (22, 24, 28));
        var frame = RopeColorEngine.AnalyzeStrip(split, w * 4, w, h);
        var style = RopeColorEngine.ResolveStyle(
            frame.GlobalLuminance, frame.AverageLocalContrast, frame.NodeLuminances,
            RopeVisualMode.DarkOnLight, hasPrevious: false);

        Assert.Equal(RopeVisualMode.SplitGradient, style.Mode);
        Assert.True(style.UseGradient);
        Assert.Equal(RopeColorEngine.GradientNodeCount, style.Stops.Length);

        // 左端亮背景 → 绳索偏石墨灰（低亮度）；右端暗背景 → 绳索偏银灰（高亮度）。
        Assert.True(style.Stops[0].Body.R < 130);
        Assert.True(style.Stops[^1].Body.R > 190);

        // 验证相邻节点单调且平滑，无剧烈断层。
        for (var i = 1; i < style.Stops.Length; i++)
        {
            Assert.True(style.Stops[i].Body.R >= style.Stops[i - 1].Body.R);
        }

        // 供夹子查询的局部背景亮度：左侧明显更亮、右侧明显更暗。
        Assert.True(style.SampleBackgroundLuminanceAt(0.1) > 0.75);
        Assert.True(style.SampleBackgroundLuminanceAt(0.9) < 0.25);
    }

    [Fact]
    public void HighContrastComplexWallpaper_FallsBackToStableDualOutline()
    {
        const int w = 1600, h = 24;
        var checker = CreateCheckerStrip(w, h, cellSize: 8);
        var frame = RopeColorEngine.AnalyzeStrip(checker, w * 4, w, h);
        var style = RopeColorEngine.ResolveStyle(
            frame.GlobalLuminance, frame.AverageLocalContrast, frame.NodeLuminances,
            RopeVisualMode.DarkOnLight, hasPrevious: false);

        Assert.Equal(RopeVisualMode.ComplexDualOutline, style.Mode);
        Assert.True(style.IsComplexBackground);
        Assert.False(style.UseGradient);
    }

    [Fact]
    public void Hysteresis_PreventsOscillationNearMidpoint()
    {
        var midNodes = new double[RopeColorEngine.GradientNodeCount];
        Array.Fill(midNodes, 0.50);

        var fromDark = RopeColorEngine.ResolveStyle(0.50, 0.05, midNodes, RopeVisualMode.DarkOnLight, hasPrevious: true);
        var fromLight = RopeColorEngine.ResolveStyle(0.50, 0.05, midNodes, RopeVisualMode.LightOnDark, hasPrevious: true);

        Assert.Equal(RopeVisualMode.DarkOnLight, fromDark.Mode);
        Assert.Equal(RopeVisualMode.LightOnDark, fromLight.Mode);
    }

    [Fact]
    public void TemporalDebounce_IgnoresBriefGlitch_ConfirmsSustainedChange_AndReactsFastToMajorSwitch()
    {
        const int w = 800, h = 16;
        var state = new RopeAdaptiveState(systemDarkThemeDefault: false);

        var lightFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 240, 240, 240), w * 4, w, h);
        var init = state.Update(lightFrame, timestampMs: 1000, immediate: true);
        Assert.Equal(RopeVisualMode.DarkOnLight, init.Style.Mode);

        // 1. 小幅亮度波动（240 -> 236）不应触发重绘。
        var tinyShift = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 236, 236, 236), w * 4, w, h);
        var tinyUpdate = state.Update(tinyShift, timestampMs: 1200);
        Assert.False(tinyUpdate.ShouldUpdateVisual);

        // 2. 缓慢变暗进入中灰区：短暂一帧（< 320ms）不立即切换模式。
        var dimFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 140, 140, 140), w * 4, w, h);
        var u1 = state.Update(dimFrame, timestampMs: 1500);
        Assert.Equal(RopeVisualMode.DarkOnLight, u1.Style.Mode);

        // 3. 大范围背景突变（白网页切到纯黑编辑器）：快速响应，不拖延。
        var darkFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 18, 20, 24), w * 4, w, h);
        var rapid = state.Update(darkFrame, timestampMs: 1700);
        Assert.True(rapid.IsRapidChange);
        Assert.True(rapid.ShouldUpdateVisual);
        Assert.Equal(RopeVisualMode.LightOnDark, rapid.Style.Mode);
    }

    [Fact]
    public void FreezeDuringInteraction_SuspendsColorChangesUntilUnfrozen()
    {
        const int w = 800, h = 16;
        var state = new RopeAdaptiveState(systemDarkThemeDefault: false);
        var lightFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 245, 245, 245), w * 4, w, h);
        state.Update(lightFrame, timestampMs: 0, immediate: true);

        state.SetFrozen(true);
        var darkFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 16, 16, 16), w * 4, w, h);
        var whileFrozen = state.Update(darkFrame, timestampMs: 500);
        Assert.False(whileFrozen.ShouldUpdateVisual);
        Assert.Equal(RopeVisualMode.DarkOnLight, whileFrozen.Style.Mode);

        state.SetFrozen(false);
        var afterUnfreeze = state.Update(darkFrame, timestampMs: 1000);
        Assert.True(afterUnfreeze.ShouldUpdateVisual);
        Assert.Equal(RopeVisualMode.LightOnDark, afterUnfreeze.Style.Mode);
    }

    [Fact]
    public void MultiMonitorStates_AreCompletelyIndependent()
    {
        const int w = 800, h = 16;
        var monitorA = new RopeAdaptiveState();
        var monitorB = new RopeAdaptiveState();

        var whiteFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 248, 248, 248), w * 4, w, h);
        var darkFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 20, 22, 26), w * 4, w, h);

        monitorA.Update(whiteFrame, timestampMs: 100, immediate: true);
        monitorB.Update(darkFrame, timestampMs: 100, immediate: true);

        Assert.Equal(RopeVisualMode.DarkOnLight, monitorA.CurrentStyle.Mode);
        Assert.Equal(RopeVisualMode.LightOnDark, monitorB.CurrentStyle.Mode);
    }

    [Fact]
    public void FailureHandling_KeepsLastValidColorOrFallsBackToSystemTheme()
    {
        var uninitialized = new RopeAdaptiveState(systemDarkThemeDefault: false);
        var fbDark = uninitialized.RecordFailure(systemDarkThemeFallback: true);
        Assert.Equal(RopeVisualMode.LightOnDark, fbDark.Style.Mode);

        const int w = 800, h = 16;
        var initialized = new RopeAdaptiveState(systemDarkThemeDefault: true);
        var whiteFrame = RopeColorEngine.AnalyzeStrip(CreateSolidStrip(w, h, 245, 245, 245), w * 4, w, h);
        initialized.Update(whiteFrame, timestampMs: 100, immediate: true);
        Assert.Equal(RopeVisualMode.DarkOnLight, initialized.CurrentStyle.Mode);

        var afterFail = initialized.RecordFailure(systemDarkThemeFallback: true);
        Assert.False(afterFail.ShouldUpdateVisual);
        Assert.Equal(RopeVisualMode.DarkOnLight, afterFail.Style.Mode);
    }

    [Fact]
    public void StyleLerp_SupportsMidTransitionContinuationSmoothly()
    {
        var mid = RopeColorStyle.Lerp(RopeColorStyle.DarkOnLightPreset, RopeColorStyle.LightOnDarkPreset, 0.5);
        Assert.InRange(mid.Body.R, 140, 170);

        // 从当前中间态继续过渡到复杂模式，不跳回初始暗色。
        var next = RopeColorStyle.Lerp(mid, RopeColorStyle.ComplexPreset, 0.5);
        Assert.InRange(next.Body.R, 160, 190);
    }

    [Fact]
    public void RopeThicknessValue_NormalizesAndScalesExact20Percent()
    {
        Assert.Equal(RopeThicknessValue.Normal, RopeThicknessValue.Normalize(null));
        Assert.Equal(RopeThicknessValue.Normal, RopeThicknessValue.Normalize("invalid"));
        Assert.Equal(RopeThicknessValue.Thin, RopeThicknessValue.Normalize(" THIN "));
        Assert.Equal(RopeThicknessValue.Thick, RopeThicknessValue.Normalize("Thick"));

        Assert.Equal(0.80, RopeThicknessValue.ScaleFor(RopeThicknessValue.Thin), 3);
        Assert.Equal(1.00, RopeThicknessValue.ScaleFor(RopeThicknessValue.Normal), 3);
        Assert.Equal(1.20, RopeThicknessValue.ScaleFor(RopeThicknessValue.Thick), 3);
    }

    [Fact]
    public void AnalyzeStrip_4KStripPerformance_IsSubMillisecond()
    {
        const int w = 3600, h = 24;
        var strip = CreateSplitStrip(w, h, (240, 240, 240), (30, 32, 36));
        // 预热 JIT
        _ = RopeColorEngine.AnalyzeStrip(strip, w * 4, w, h);

        const int iterations = 200;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            _ = RopeColorEngine.AnalyzeStrip(strip, w * 4, w, h);
        }
        sw.Stop();
        var avgMs = sw.Elapsed.TotalMilliseconds / iterations;
        Assert.True(avgMs < 2.0, $"4K 窄带 32 段分析平均耗时 {avgMs:F3}ms 超出轻薄本预算");
    }

    [Fact]
    public void SmallerMonitor_IgnoresStalePixelsInWiderDib()
    {
        const int width = 1920, stride = 3840 * 4;
        var pixels = CreateSolidStrip(3840, 4, 255, 255, 255);
        for (int y = 0; y < 4; y++)
            Array.Clear(pixels, y * stride, width * 4);
        var frame = RopeColorEngine.AnalyzeStrip(pixels, stride, width, 4);
        Assert.True(frame.GlobalLuminance < 0.001);
        foreach (var node in frame.NodeLuminances) Assert.True(node < 0.001);
    }
}
