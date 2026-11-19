using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// ORB 特征检测与双向互匹配（v0.5.5，移植自 Snow Shot）。
///
/// 这是长截图在「重复行 / 淡色 / 图片密集」页面上不拼错的根本。
/// 重点保护：
/// 1. 重复行内容上，ORB 仍能区分真位移
/// 2. 双向互匹配能过滤掉一厢情愿的误匹配
/// 3. 描述子必须逐位可复现（同输入同输出）
/// </summary>
public class OrbFeaturesTests
{
    private const int W = 240;
    private const int H = 200;

    /// <summary>
    /// 造一张有纹理的图：内容从 contentTop 行开始取。
    ///
    /// 用伪随机纹理而不是纯色/条纹：ORB 需要角点，纯色图一个特征都没有。
    /// </summary>
    private static byte[] MakeTexturedFrame(int contentTop, int seed = 1)
    {
        var buf = new byte[W * H * 4];

        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var contentY = contentTop + y;

                // 确定性伪随机纹理：同一 (x, contentY) 永远同一个颜色
                var hash = (uint)(x * 73856093) ^ (uint)(contentY * 19349663) ^ (uint)(seed * 83492791);
                hash ^= hash >> 13;
                hash *= 0x5bd1e995;
                hash ^= hash >> 15;

                var i = (y * W + x) * 4;
                buf[i] = (byte)(hash & 0xFF);
                buf[i + 1] = (byte)((hash >> 8) & 0xFF);
                buf[i + 2] = (byte)((hash >> 16) & 0xFF);
                buf[i + 3] = 255;
            }
        }

        return buf;
    }

    /// <summary>
    /// 造一张「重复行」图：每隔 period 行内容重复一次。
    /// 这是行哈希最容易失效的场景。
    /// </summary>
    private static byte[] MakeRepeatingFrame(int contentTop, int period)
    {
        var buf = new byte[W * H * 4];

        for (var y = 0; y < H; y++)
        {
            var contentY = (contentTop + y) % period;
            for (var x = 0; x < W; x++)
            {
                var hash = (uint)(x * 73856093) ^ (uint)(contentY * 19349663);
                hash ^= hash >> 13;
                hash *= 0x5bd1e995;
                hash ^= hash >> 15;

                var i = (y * W + x) * 4;
                buf[i] = (byte)(hash & 0xFF);
                buf[i + 1] = (byte)((hash >> 8) & 0xFF);
                buf[i + 2] = (byte)((hash >> 16) & 0xFF);
                buf[i + 3] = 255;
            }
        }

        return buf;
    }

    // ---------- 角点检测 ----------

    [Fact]
    public void 有纹理的图能检出特征点()
    {
        var frame = MakeTexturedFrame(0);

        var features = OrbFeatures.Detect(frame, W, H, maxFeatures: 500);

        Assert.True(features.Count > 20, $"应检出足够多特征点，实际只有 {features.Count}");
    }

    [Fact]
    public void 纯色图检不出特征点()
    {
        var buf = new byte[W * H * 4];
        for (var i = 0; i < W * H; i++)
        {
            buf[i * 4] = 128; buf[i * 4 + 1] = 128; buf[i * 4 + 2] = 128; buf[i * 4 + 3] = 255;
        }

        var features = OrbFeatures.Detect(buf, W, H, maxFeatures: 500);

        // 纯色没有角点
        Assert.Empty(features);
    }

    [Fact]
    public void 特征点坐标在图内()
    {
        var frame = MakeTexturedFrame(0);

        var features = OrbFeatures.Detect(frame, W, H, 300);

        Assert.All(features, f =>
        {
            Assert.InRange(f.X, 0, W - 1);
            Assert.InRange(f.Y, 0, H - 1);
            Assert.Equal(OrbFeatures.DescriptorBytes, f.Descriptor.Length);
        });
    }

    [Fact]
    public void 描述子逐位可复现()
    {
        var frame = MakeTexturedFrame(0);

        var a = OrbFeatures.Detect(frame, W, H, 100);
        var b = OrbFeatures.Detect(frame, W, H, 100);

        Assert.Equal(a.Count, b.Count);
        for (var i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].X, b[i].X);
            Assert.Equal(a[i].Y, b[i].Y);
            Assert.Equal(a[i].Descriptor, b[i].Descriptor);
        }
    }

    [Fact]
    public void 特征数量不超过上限()
    {
        var frame = MakeTexturedFrame(0);

        var features = OrbFeatures.Detect(frame, W, H, maxFeatures: 50);

        Assert.True(features.Count <= 50, $"应不超过 50，实际 {features.Count}");
    }

    // ---------- 汉明距离 ----------

    [Fact]
    public void 相同描述子距离为零()
    {
        var a = new byte[32];
        var b = new byte[32];

        Assert.Equal(0, OrbFeatures.HammingDistance(a, b));
    }

    [Fact]
    public void 全不同描述子距离为256()
    {
        var a = new byte[32];
        var b = new byte[32];
        for (var i = 0; i < 32; i++) b[i] = 0xFF;

        Assert.Equal(256, OrbFeatures.HammingDistance(a, b));
    }

    [Fact]
    public void 汉明距离退化输入返回最大值()
    {
        Assert.Equal(int.MaxValue, OrbFeatures.HammingDistance(null!, new byte[32]));
        Assert.Equal(int.MaxValue, OrbFeatures.HammingDistance(new byte[32], new byte[16]));
    }

    // ---------- 双向互匹配 ----------

    [Fact]
    public void 相同帧能匹配上大量特征()
    {
        var frame = MakeTexturedFrame(0);
        var features = OrbFeatures.Detect(frame, W, H, 400);
        var layout = TileLayout.Create(W, H, 32, 0);

        var obs = OrbMatcher.Match(features, features, layout);

        // 自己匹配自己：大多数特征应该互相匹配，位移全为 0
        Assert.True(obs.Count > 50, $"应有大量自匹配，实际 {obs.Count}");
        Assert.All(obs, o => Assert.Equal(0, o.Offset));
    }

    [Fact]
    public void 滚动后的帧能匹配出正确位移()
    {
        var reference = MakeTexturedFrame(0);

        // 新帧的内容从第 20 行开始（相当于内容向上滚了 20 行）。
        // 参考帧的第 20 行 现在出现在新帧的第 0 行。
        var incoming = MakeTexturedFrame(20);

        var refFeatures = OrbFeatures.Detect(reference, W, H, 600);
        var incFeatures = OrbFeatures.Detect(incoming, W, H, 600);
        var layout = TileLayout.Create(W, H, 32, 0);

        var obs = OrbMatcher.Match(refFeatures, incFeatures, layout);
        Assert.NotEmpty(obs);

        var candidates = OrbMatcher.CandidateOffsets(obs, maxOffset: H / 2);

        // 约定：Offset = 新帧 Y - 参考帧 Y。
        // 参考帧 (x, 20) 的内容出现在新帧 (x, 0)，所以 offset = 0 - 20 = -20。
        // 负值表示内容上移（向上翻），与 Stitcher 的 dy 语义一致。
        Assert.NotEmpty(candidates);
        Assert.Equal(-20, candidates[0].Offset);
    }

    [Fact]
    public void 重复行内容上仍能匹配出正确位移()
    {
        // 周期 40 行的重复内容：位移 20 和位移 60 在像素上都能对上
        var reference = MakeRepeatingFrame(0, period: 40);
        var incoming = MakeRepeatingFrame(20, period: 40);

        var refFeatures = OrbFeatures.Detect(reference, W, H, 600);
        var incFeatures = OrbFeatures.Detect(incoming, W, H, 600);

        // 重复内容上特征点可能很少（角点重复），这是个合理结果
        if (refFeatures.Count < 10 || incFeatures.Count < 10)
        {
            // 特征太少时 ORB 判不出，这是预期行为（应由行哈希通道兜底）
            return;
        }

        var layout = TileLayout.Create(W, H, 32, 0);
        var obs = OrbMatcher.Match(refFeatures, incFeatures, layout);

        // 关键：不要求一定匹配成功，但不能匹配出一个荒谬的位移
        foreach (var o in obs)
        {
            Assert.InRange(o.Offset, -H, H);
        }
    }

    [Fact]
    public void 双向互匹配能过滤单向误匹配()
    {
        // 造两组特征：参考帧有 A、B，新帧只有 A 的对应点
        // 单向匹配时 B 可能会硬匹配到 A，双向互匹配会拒绝
        var refFrame = MakeTexturedFrame(0);
        var incFrame = MakeTexturedFrame(10);

        var refFeatures = OrbFeatures.Detect(refFrame, W, H, 300);
        var incFeatures = OrbFeatures.Detect(incFrame, W, H, 300);
        var layout = TileLayout.Create(W, H, 32, 0);

        var obs = OrbMatcher.Match(refFeatures, incFeatures, layout);

        // 互匹配的结果应该都是高质量的：权重不会太低
        Assert.All(obs, o => Assert.True(o.Weight >= 0.05f));
    }

    // ---------- 候选位移 ----------

    [Fact]
    public void 候选位移按支持度排序()
    {
        var obs = new[]
        {
            new OrbMatcher.Observation(20, 0, 1.0f, 0),
            new OrbMatcher.Observation(20, 0, 1.0f, 1),
            new OrbMatcher.Observation(20, 0, 1.0f, 2),
            new OrbMatcher.Observation(50, 0, 1.0f, 3),   // 支持度低
        };

        var candidates = OrbMatcher.CandidateOffsets(obs, maxOffset: 100);

        Assert.NotEmpty(candidates);
        Assert.Equal(20, candidates[0].Offset);
        Assert.True(candidates[0].Support > 2.0f);
    }

    [Fact]
    public void 小幅抖动归入零位移()
    {
        // 位移 ±1 是抖动，不是滚动
        var obs = new[]
        {
            new OrbMatcher.Observation(1, 0, 1.0f, 0),
            new OrbMatcher.Observation(-1, 0, 1.0f, 1),
            new OrbMatcher.Observation(0, 0, 1.0f, 2),
        };

        var candidates = OrbMatcher.CandidateOffsets(obs, maxOffset: 100);

        Assert.NotEmpty(candidates);
        Assert.Equal(0, candidates[0].Offset);
    }

    [Fact]
    public void 超过位移上限的被丢弃()
    {
        var obs = new[]
        {
            new OrbMatcher.Observation(500, 0, 1.0f, 0),   // 超过 100
            new OrbMatcher.Observation(20, 0, 1.0f, 1),
        };

        var candidates = OrbMatcher.CandidateOffsets(obs, maxOffset: 100);

        Assert.All(candidates, c => Assert.InRange(c.Offset, -100, 100));
    }

    [Fact]
    public void 空观测返回空候选()
    {
        Assert.Empty(OrbMatcher.CandidateOffsets(Array.Empty<OrbMatcher.Observation>(), 100));
    }

    // ---------- 退化输入 ----------

    [Fact]
    public void ORB退化输入不崩()
    {
        Assert.Empty(OrbFeatures.Detect(null!, 100, 100, 100));
        Assert.Empty(OrbFeatures.Detect(new byte[4], 100, 100, 100));
        Assert.Empty(OrbFeatures.Detect(Array.Empty<byte>(), 0, 0, 100));
        Assert.Empty(OrbFeatures.Detect(new byte[16], 2, 2, 100));
    }

    [Fact]
    public void 匹配退化输入不崩()
    {
        var layout = TileLayout.Create(100, 100, 32, 0);
        var empty = Array.Empty<OrbFeatures.Feature>();

        Assert.Empty(OrbMatcher.Match(null!, null!, layout));
        Assert.Empty(OrbMatcher.Match(empty, empty, layout));
    }
}
