using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// 双向滚动拼接（v0.5.4）：向上翻页也能正确识别，上下交替时不拼错。
///
/// 构造的测试帧：每行用「内容行号」着色，位移 dy 后行号整体偏移。
/// 这样从像素就能反推真实位移，便于断言。
/// </summary>
public class ReverseScrollStitchTests
{
    private const int W = 120;
    private const int H = 100;

    /// <summary>
    /// 造一帧：内容从 contentTop 行开始，画面高 H。
    /// 行颜色由「内容行号」决定，所以不同 contentTop 的帧不会混淆。
    /// </summary>
    private static byte[] MakeFrame(int contentTop, int? fixedTopRows = null, int? fixedBottomRows = null)
    {
        var top = fixedTopRows ?? 0;
        var bottom = fixedBottomRows ?? 0;
        var buf = new byte[W * H * 4];

        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var i = (y * W + x) * 4;

                // 固定区：两帧一致（纯色），不随 contentTop 变
                if (y < top || y >= H - bottom)
                {
                    buf[i] = 30; buf[i + 1] = 30; buf[i + 2] = 30; buf[i + 3] = 255;
                    continue;
                }

                var contentRow = contentTop + y;
                buf[i] = (byte)(contentRow % 251);
                buf[i + 1] = (byte)((contentRow * 7 + 13) % 251);
                buf[i + 2] = (byte)((contentRow * 23 + 71) % 251);
                buf[i + 3] = 255;
            }
        }

        return buf;
    }

    // ---------- 正向基线（必须与既有行为一致）----------

    [Fact]
    public void 正向滚动仍然能拼()
    {
        var s = new Stitcher(W, new ScrollCaptureOptions());

        var first = s.Append(MakeFrame(0));
        Assert.Equal(StitchStatus.FirstFrame, first.Status);

        // 内容向上滚 30 行（contentTop 从 0 变 30）
        var second = s.Append(MakeFrame(30));

        Assert.Equal(StitchStatus.Ok, second.Status);
        Assert.Equal(30, second.Dy);
        // 拼完后总高 = 首帧 100 + 新增 30
        Assert.Equal(H + 30, s.ContentHeight);
    }

    // ---------- 反向滚动 ----------

    [Fact]
    public void 反向滚动能识别出负位移()
    {
        var opts = new ScrollCaptureOptions { EnableReverseScroll = true };
        var s = new Stitcher(W, opts);

        // 先建立画布：从 contentTop=100 开始（相当于已经往下滚过）
        s.Append(MakeFrame(100));

        // 现在向上翻一页：contentTop 变小到 60
        var up = s.Append(MakeFrame(60));

        // 关键断言：能识别，且 dy 是负的（内容上移 = 画布要在顶部插入）
        Assert.Equal(StitchStatus.Ok, up.Status);
        Assert.True(up.Dy < 0, $"向上翻应返回负 dy，实际 {up.Dy}");
    }

    [Fact]
    public void 反向滚动后总高增加而不是缩短()
    {
        var opts = new ScrollCaptureOptions { EnableReverseScroll = true };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(100));
        var heightBefore = s.ContentHeight;

        s.Append(MakeFrame(60));

        // 不变量：拼上去只会变长，绝不缩短（否则已拼内容会被吃掉）
        Assert.True(s.ContentHeight >= heightBefore,
            $"向上翻后高度不应缩短：{heightBefore} → {s.ContentHeight}");
    }

    [Fact]
    public void 关闭反向开关时退回原行为()
    {
        var opts = new ScrollCaptureOptions { EnableReverseScroll = false };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(100));
        var up = s.Append(MakeFrame(60));

        // 关掉开关就该和 v0.5.3 一样：判不出重叠
        Assert.Equal(StitchStatus.NoOverlap, up.Status);
    }

    [Fact]
    public void 上下交替滚动不拼错()
    {
        var opts = new ScrollCaptureOptions { EnableReverseScroll = true };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(100));          // 起点
        var down1 = s.Append(MakeFrame(130));   // 向下（contentTop 增大）
        Assert.Equal(StitchStatus.Ok, down1.Status);

        var up1 = s.Append(MakeFrame(100));     // 向上翻回去
        Assert.Equal(StitchStatus.Ok, up1.Status);

        var down2 = s.Append(MakeFrame(130));   // 再向下
        Assert.Equal(StitchStatus.Ok, down2.Status);

        // 全程只增不减
        Assert.True(s.ContentHeight >= H);
    }

    // ---------- 固定区域排除 ----------

    [Fact]
    public void 顶栏底栏固定时仍能正确拼接()
    {
        var opts = new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.10,      // 顶 10 行
            IgnoreBottomRatio = 0.15,   // 底 15 行
            EnableReverseScroll = true,
        };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(0, fixedTopRows: 10, fixedBottomRows: 15));
        var second = s.Append(MakeFrame(25, fixedTopRows: 10, fixedBottomRows: 15));

        Assert.Equal(StitchStatus.Ok, second.Status);
        Assert.Equal(25, second.Dy);
    }

    [Fact]
    public void 底栏参与匹配会导致误判_排除后正常()
    {
        // 底栏是固定内容（两帧一致）。如果它参与匹配，
        // 「上一帧底栏 == 新帧底栏」这种恒成立的巧合会制造假候选。
        var opts = new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.0,
            IgnoreBottomRatio = 0.30,   // 底 30 行是固定输入框
        };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(0, fixedTopRows: 0, fixedBottomRows: 30));
        var r = s.Append(MakeFrame(40, fixedTopRows: 0, fixedBottomRows: 30));

        Assert.Equal(StitchStatus.Ok, r.Status);
        // 真实位移是 40，不该被固定底栏带偏
        Assert.Equal(40, r.Dy);
    }

    // ---------- 边界条件 ----------

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.6, 0.6)]      // 加起来超过 1.0
    [InlineData(-0.5, -0.5)]    // 负值
    public void 异常的跳边比例不会让拼接崩掉(double top, double bottom)
    {
        var opts = new ScrollCaptureOptions
        {
            IgnoreTopRatio = top,
            IgnoreBottomRatio = bottom,
        };
        var s = new Stitcher(W, opts);

        s.Append(MakeFrame(0));
        var r = s.Append(MakeFrame(30));

        // 不管跳边比例多离谱，都不能抛异常；能拼就拼、不能拼就 NoOverlap
        Assert.True(r.Status is StitchStatus.Ok or StitchStatus.NoOverlap);
    }

    [Fact]
    public void 完全相同的两帧不拼重复内容()
    {
        var opts = new ScrollCaptureOptions { EnableReverseScroll = true };
        var s = new Stitcher(W, opts);

        var frame = MakeFrame(50);
        s.Append(frame);
        var same = s.Append((byte[])frame.Clone());

        // 没滚动就重复贴，会产生一张无限长的重复图 —— 必须判 NoOverlap
        Assert.Equal(StitchStatus.NoOverlap, same.Status);
    }
}
