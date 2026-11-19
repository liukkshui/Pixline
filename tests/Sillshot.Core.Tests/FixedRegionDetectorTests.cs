using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// 固定区域自动检测（v0.5.4）：顶栏/底栏保持不动，只拼中间滚动区。
///
/// 重点保护：
/// 1. 两帧没滚动时判无效（不能把静态画面当固定区域）
/// 2. 固定区域占满大半帧时判无效（可疑结果宁可不用）
/// 3. 顶部与底部不能重叠
/// </summary>
public class FixedRegionDetectorTests
{
    /// <summary>
    /// 造一对帧：顶部 topRows 与底部 bottomRows 保持原样（固定），
    /// 中间区域整体上移 dy 行（模拟向下滚动）。
    /// </summary>
    private static (byte[] Prev, byte[] Cur, int W, int H) MakePair(
        int w, int h, int topRows, int bottomRows, int dy)
    {
        var prev = new byte[w * h * 4];
        var cur = new byte[w * h * 4];

        // 中间区每行给一个可区分的图案（行号做灰度），这样位移后差分明显
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                // 固定区：纯色（两帧一致）
                if (y < topRows || y >= h - bottomRows)
                {
                    prev[i] = 40; prev[i + 1] = 40; prev[i + 2] = 40; prev[i + 3] = 255;
                    cur[i] = 40; cur[i + 1] = 40; cur[i + 2] = 40; cur[i + 3] = 255;
                    continue;
                }

                // 滚动区：按"内容行号"上色。cur 的内容行号比 prev 大 dy（内容上移 = 向下翻）
                var contentRowPrev = y;
                var contentRowCur = y + dy;

                prev[i] = (byte)(contentRowPrev % 256);
                prev[i + 1] = (byte)((contentRowPrev * 7) % 256);
                prev[i + 2] = (byte)((contentRowPrev * 13) % 256);
                prev[i + 3] = 255;

                cur[i] = (byte)(contentRowCur % 256);
                cur[i + 1] = (byte)((contentRowCur * 7) % 256);
                cur[i + 2] = (byte)((contentRowCur * 13) % 256);
                cur[i + 3] = 255;
            }
        }

        return (prev, cur, w, h);
    }

    [Fact]
    public void 检测出顶部与底部固定区()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 10, bottomRows: 15, dy: 5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 5);

        Assert.True(r.Valid);
        // 容差 ±2：边界行的差分可能刚好在阈值附近
        Assert.InRange(r.TopRows, 8, 12);
        Assert.InRange(r.BottomRows, 13, 17);
    }

    [Fact]
    public void 无固定区时两者都接近零()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 0, bottomRows: 0, dy: 5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 5);

        Assert.True(r.Valid);
        Assert.InRange(r.TopRows, 0, 2);
        Assert.InRange(r.BottomRows, 0, 2);
    }

    [Fact]
    public void 只有顶栏时底部为零()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 20, bottomRows: 0, dy: 5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 5);

        Assert.True(r.Valid);
        Assert.InRange(r.TopRows, 18, 22);
        Assert.InRange(r.BottomRows, 0, 2);
    }

    [Fact]
    public void 只有底栏时顶部为零()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 0, bottomRows: 25, dy: 5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 5);

        Assert.True(r.Valid);
        Assert.InRange(r.TopRows, 0, 2);
        Assert.InRange(r.BottomRows, 23, 27);
    }

    [Fact]
    public void 两帧没滚动时判无效()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 10, bottomRows: 10, dy: 0);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 0);

        Assert.False(r.Valid);
    }

    [Fact]
    public void 固定区占满整帧时判无效()
    {
        // 整帧完全一样（模拟"完全没动"被误传 dy != 0）
        var w = 100;
        var h = 50;
        var buf = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            buf[i * 4] = 99; buf[i * 4 + 1] = 99; buf[i * 4 + 2] = 99; buf[i * 4 + 3] = 255;
        }
        var cur = (byte[])buf.Clone();

        var r = FixedRegionDetector.Detect(buf, cur, w, h, dy: 5);

        Assert.False(r.Valid);
    }

    [Fact]
    public void 固定区超过四分之三时判无效()
    {
        // 顶 40 + 底 40 = 80，帧高 100，超过 3/4
        var (prev, cur, w, h) = MakePair(100, 100, topRows: 40, bottomRows: 40, dy: 3);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 3);

        // 滚动区只有 20 行，占比太小 → 不可信
        Assert.False(r.Valid);
    }

    [Fact]
    public void 反向滚动同样能检测()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 10, bottomRows: 15, dy: -5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: -5);

        Assert.True(r.Valid);
        Assert.InRange(r.TopRows, 8, 12);
        Assert.InRange(r.BottomRows, 13, 17);
    }

    [Fact]
    public void 退化输入不崩()
    {
        Assert.False(FixedRegionDetector.Detect(null!, null!, 10, 10, 1).Valid);
        Assert.False(FixedRegionDetector.Detect(Array.Empty<byte>(), Array.Empty<byte>(), 10, 10, 1).Valid);
        Assert.False(FixedRegionDetector.Detect(new byte[4], new byte[4], 0, 0, 1).Valid);
        Assert.False(FixedRegionDetector.Detect(new byte[4], new byte[4], -1, -1, 1).Valid);
        // 缓冲区不够
        Assert.False(FixedRegionDetector.Detect(new byte[16], new byte[16], 100, 100, 1).Valid);
    }

    [Fact]
    public void 跳过左右像素后仍能检测()
    {
        var (prev, cur, w, h) = MakePair(200, 100, topRows: 10, bottomRows: 10, dy: 5);

        var r = FixedRegionDetector.Detect(prev, cur, w, h, dy: 5, leftPixels: 10, rightPixels: 17);

        Assert.True(r.Valid);
        Assert.InRange(r.TopRows, 8, 12);
    }

    // ---------- 转比例 ----------

    [Fact]
    public void 转比例正确换算()
    {
        var r = new FixedRegionDetector.Result(TopRows: 10, BottomRows: 20, Valid: true);

        var (top, bottom) = FixedRegionDetector.ToRatios(r, height: 100);

        Assert.Equal(0.10, top, 6);
        Assert.Equal(0.20, bottom, 6);
    }

    [Fact]
    public void 转比例夹到半屏()
    {
        var r = new FixedRegionDetector.Result(TopRows: 90, BottomRows: 5, Valid: true);

        var (top, bottom) = FixedRegionDetector.ToRatios(r, height: 100);

        Assert.Equal(0.50, top, 6);   // 0.9 被夹到 0.5
        Assert.Equal(0.05, bottom, 6);
    }

    [Fact]
    public void 无效结果转比例为零()
    {
        var r = new FixedRegionDetector.Result(10, 10, Valid: false);

        var (top, bottom) = FixedRegionDetector.ToRatios(r, height: 100);

        Assert.Equal(0, top);
        Assert.Equal(0, bottom);
    }

    [Fact]
    public void 高度为零转比例为零()
    {
        var r = new FixedRegionDetector.Result(10, 10, Valid: true);

        var (top, bottom) = FixedRegionDetector.ToRatios(r, height: 0);

        Assert.Equal(0, top);
        Assert.Equal(0, bottom);
    }
}
