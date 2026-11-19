using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// 双向滚动的**画布管理**验收（v0.5.4 · 任务 3）。
///
/// 与 <c>ReverseScrollStitchTests</c> 的分工：那边验证「方向能识别」，
/// 这里验证「识别对了之后画布长得对不对」——像素级连续、内容一条不丢、上限守得住。
/// 方向识别对了但贴错位置，成品就是一张错位长图，比判不出来更糟糕。
/// </summary>
public class StitcherReverseCanvasTests
{
    private const int W = 160;
    private const int H = 120;

    /// <summary>内容行号 → 像素。每一行都有横向结构，避免退化成整行均值（会撞哈希）。</summary>
    private static void PaintRow(byte[] buf, int y, int contentRow)
    {
        for (var x = 0; x < W; x++)
        {
            var i = (y * W + x) * 4;
            var tone = (byte)(Syndrome(contentRow) ^ (byte)((x * 37 + contentRow * 11) % 251));
            buf[i] = tone;
            buf[i + 1] = tone;
            buf[i + 2] = tone;
            buf[i + 3] = 255;
        }
    }

    private static byte Syndrome(int row)
    {
        unchecked
        {
            var u = (uint)row * 2654435761u;
            u ^= u >> 15;
            u *= 2246822519u;
            u ^= u >> 13;
            return (byte)(u >> 24);
        }
    }

    /// <summary>该内容行第 x 列应有的灰度，用来反查拼接结果落在哪一行。</summary>
    private static byte Expected(int contentRow, int x)
        => (byte)(Syndrome(contentRow) ^ (byte)((x * 37 + contentRow * 11) % 251));

    /// <summary>造一帧：视口顶部看到的是内容第 <paramref name="contentTop"/> 行。</summary>
    private static byte[] Frame(int contentTop)
    {
        var buf = new byte[W * H * 4];
        for (var y = 0; y < H; y++) PaintRow(buf, y, contentTop + y);
        return buf;
    }

    /// <summary>取出成品图指定行的像素，用来核对它到底是哪一段内容。</summary>
    private static byte[] RenderRows(Stitcher s)
    {
        var bmp = s.ToBitmap();
        var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
        bmp.CopyPixels(px, bmp.PixelWidth * 4, 0);
        return px;
    }

    /// <summary>断言第 canvasRow 行渲染出来的就是内容第 contentRow 行。</summary>
    private static void AssertRowEquals(byte[] px, int canvasRow, int contentRow)
    {
        Assert.Equal(Expected(contentRow, 0), px[canvasRow * W * 4]);
        Assert.Equal(Expected(contentRow, W / 2), px[(canvasRow * W + W / 2) * 4]);
        Assert.Equal(Expected(contentRow, W - 1), px[(canvasRow * W + W - 1) * 4]);
    }

    // ───────────────────── 上翻：画布顶部插入 ─────────────────────

    [Fact]
    public void UpwardScrollPrependsContentAboveCanvas()
    {
        // 首帧看到内容 100..219；随后往上翻一屏，新帧看到 60..179。
        // 重叠段是 100..179（80 行），所以画布应当变成 60..219，高 160。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(100));

        var up = s.Append(Frame(60));

        Assert.Equal(StitchStatus.Ok, up.Status);
        Assert.Equal(-40, up.Dy);
        Assert.Equal(H + 40, s.ContentHeight);

        var px = RenderRows(s);

        // 顶部 40 行必须是**新插入**的内容 60..99 —— 这是「插到顶上」的直接证据。
        AssertRowEquals(px, 0, 60);
        AssertRowEquals(px, 39, 99);

        // 第 40 行起是原有画布（100..219），一行都不能丢、也不能错位。
        AssertRowEquals(px, 40, 100);
        AssertRowEquals(px, 80, 140);
        AssertRowEquals(px, H + 39, 219);
    }

    [Fact]
    public void ScrollingBackIntoExistingContentReleasesNothing()
    {
        // 连续下翻建出 0..239 的画布后往回看到 80..199：
        // 这段内容**已经在画布里**了，正确行为是只移动视图（回滚），
        // 既不能长高，也不能在顶部插一段重复内容。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(0));
        s.Append(Frame(60));       // 画布 0..179
        s.Append(Frame(120));      // 画布 0..239
        var tall = s.ContentHeight;
        Assert.Equal(H + 120, tall);

        var back = s.Append(Frame(80));

        Assert.Equal(StitchStatus.Ok, back.Status);
        Assert.True(back.Dy < 0, $"往回看应给出负位移，实际 {back.Dy}");
        Assert.Equal(tall, s.ContentHeight);   // 一行都不许多出来
        Assert.Equal(80, s.Offset);

        // 内容一条都没丢：原来最后一行（239）仍应在最后。
        var px = RenderRows(s);
        AssertRowEquals(px, s.ContentHeight - 1, 239);
        AssertRowEquals(px, 0, 0);
    }

    [Fact]
    public void UpwardScrollRespectsMaxCanvasHeight()
    {
        // 上限只够放下一帧多一点：上翻要新增 40 行，超过上限就必须整轮拒贴。
        var opts = new ScrollCaptureOptions { MaxCanvasHeight = H + 20 };
        var s = new Stitcher(W, opts);
        s.Append(Frame(100));
        var before = s.ContentHeight;

        var up = s.Append(Frame(60));

        Assert.Equal(StitchStatus.HeightLimit, up.Status);
        Assert.Equal(0, up.Dy);
        // 拒贴时画布必须一动不动 —— 不能为了腾空间把已拼内容截掉。
        Assert.Equal(before, s.ContentHeight);
        Assert.Equal(0, s.Offset);
    }

    [Fact]
    public void JumpingFarAboveCanvasIsRejectedInsteadOfLeavingAHole()
    {
        // 用户一口气跳过好几屏（新帧整幅都在画布上方、与画布完全不接壤）。
        // 这时不能在顶上硬插（会读出界或留空洞），只能明确报对不上。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(1000));
        var before = s.ContentHeight;

        var far = s.Append(Frame(0));

        Assert.Equal(StitchStatus.NoOverlap, far.Status);
        Assert.Equal(before, s.ContentHeight);
    }

    // ───────────────────── 上下交替 ─────────────────────

    [Fact]
    public void AlternatingScrollKeepsContentContiguous()
    {
        // 真实用户就是这样：翻上去看一眼前文，再翻下来继续。
        // 第一步上翻会插入新内容（画布顶在 0）；后两步都在已收录范围内，只能移动视图。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(100));              // 画布 100..219
        Assert.Equal(H, s.ContentHeight);

        // ① 上翻一屏：顶部插入 60..99，画布 60..219。
        var up = s.Append(Frame(60));
        Assert.Equal(StitchStatus.Ok, up.Status);
        Assert.Equal(-40, up.Dy);
        Assert.Equal(H + 40, s.ContentHeight);

        // ② 再翻下来：100..219 已在画布内，只移动视图，高度不变。
        var down = s.Append(Frame(100));
        Assert.Equal(StitchStatus.Ok, down.Status);
        Assert.Equal(H + 40, s.ContentHeight);
        Assert.Equal(40, s.Offset);

        // ③ 再翻上去：又回到画布内，高度仍然不变 —— 上下交替绝不重复贴。
        var up2 = s.Append(Frame(60));
        Assert.Equal(StitchStatus.Ok, up2.Status);
        Assert.Equal(H + 40, s.ContentHeight);
        Assert.Equal(0, s.Offset);

        // 全程像素连续：60..219 首尾相接，下一帧内容在第 160 行。
        var px = RenderRows(s);
        AssertRowEquals(px, 0, 60);
        AssertRowEquals(px, 40, 100);
        AssertRowEquals(px, H + 39, 219);
    }

    [Fact]
    public void ReturningToAnAlreadyStitchedPositionDoesNotDuplicateRows()
    {
        // 上翻之后再翻回原来的视口：那段内容已经在画布里了，
        // 只能移动视图（回滚），绝不能再插一遍。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(100));
        s.Append(Frame(60));                     // 上翻，画布 60..219
        var tall = s.ContentHeight;

        var back = s.Append(Frame(100));         // 翻回 100..219，完全落在画布内

        Assert.Equal(StitchStatus.Ok, back.Status);
        Assert.Equal(tall, s.ContentHeight);     // 高度一点不长
    }

    // ───────────────────── 固定区域排除的边界 ─────────────────────

    [Fact]
    public void OversizedSkipRatiosDoNotStarveTheMatcher()
    {
        // 顶 + 底加起来远超一帧时，若不做防呆，有效区间会被压成空集，每轮必然匹配失败。
        // 防呆的具体语义是「放弃底部排除，只留顶部，且顶部也不能把整帧吃光」。
        //
        // 可执行判据：把它与显式写好的「只跳顶部、且顶部同样被夹紧」那组对齐——
        // 两组结果必须完全一致。这比「不崩溃」严得多，也不会因为重叠区本来就
        // 被顶部吃到而误判成实现有问题。
        byte[] first = Frame(0);
        byte[] second = Frame(40);

        var oversized = new Stitcher(W, new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.6,
            IgnoreBottomRatio = 0.6,
        });
        oversized.Append(first);
        var actual = oversized.Append(second);

        var topOnly = new Stitcher(W, new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.6,
            IgnoreBottomRatio = 0.0,
        });
        topOnly.Append(first);
        var expected = topOnly.Append(second);

        // 底部 60% 必须被放弃：两组行为完全一致（若底部仍在排除，可匹配行数会少掉一大截）。
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Dy, actual.Dy);
        Assert.Equal(expected.OverlapRows, actual.OverlapRows);
        Assert.Equal(topOnly.ContentHeight, oversized.ContentHeight);
    }

    [Fact]
    public void BottomOnlyExclusionStillStitchesNormally()
    {
        // 只排底栏（不排顶栏）也必须能正常拼：这条守住「底栏排除不是靠砍掉顶部换来的」。
        var s = new Stitcher(W, new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.0,
            IgnoreBottomRatio = 0.25,
        });

        s.Append(Frame(0));
        var r = s.Append(Frame(40));

        Assert.Equal(StitchStatus.Ok, r.Status);
        Assert.Equal(40, r.Dy);
        Assert.Equal(H + 40, s.ContentHeight);
    }

    [Fact]
    public void ZeroIgnoreBottomRatioMatchesLegacyBehaviourExactly()
    {
        // 默认必须 0.0：显式给 0 与不给必须走出一模一样的结果，
        // 这是「不改变既有行为」的可执行判据。
        var withDefault = new Stitcher(W, new ScrollCaptureOptions { IgnoreTopRatio = 0.12 });
        var withExplicit = new Stitcher(W, new ScrollCaptureOptions
        {
            IgnoreTopRatio = 0.12,
            IgnoreBottomRatio = 0.0,
        });

        foreach (var top in new[] { 0, 40, 80, 120 })
        {
            withDefault.Append(Frame(top));
            withExplicit.Append(Frame(top));
        }

        Assert.Equal(withDefault.ContentHeight, withExplicit.ContentHeight);
        Assert.Equal(withDefault.Offset, withExplicit.Offset);
        Assert.Equal(withDefault.LastDy, withExplicit.LastDy);
    }

    [Fact]
    public void NegativeRatiosAreTreatedAsZero()
    {
        var s = new Stitcher(W, new ScrollCaptureOptions
        {
            IgnoreTopRatio = -0.5,
            IgnoreBottomRatio = -0.5,
        });
        s.Append(Frame(0));
        var r = s.Append(Frame(40));

        Assert.Equal(StitchStatus.Ok, r.Status);
        Assert.Equal(40, r.Dy);
    }

    [Fact]
    public void ReverseScrollCanBeDisabledToRestoreLegacyBehaviour()
    {
        // 逃生开关：关掉之后上翻必须退回 v0.5.3 的行为（判不出重叠）。
        var s = new Stitcher(W, new ScrollCaptureOptions { EnableReverseScroll = false });
        s.Append(Frame(100));
        var before = s.ContentHeight;

        var up = s.Append(Frame(60));

        Assert.Equal(StitchStatus.NoOverlap, up.Status);
        Assert.Equal(before, s.ContentHeight);
    }

    [Fact]
    public void IdenticalFrameIsNeverAppendedTwice()
    {
        // 画面没动却把同一段再贴一遍，成品会变成无限长的重复图。
        var s = new Stitcher(W, new ScrollCaptureOptions());
        s.Append(Frame(50));
        var before = s.ContentHeight;

        var same = s.Append(Frame(50));

        Assert.Equal(StitchStatus.NoOverlap, same.Status);
        Assert.Equal(before, s.ContentHeight);
    }
}
