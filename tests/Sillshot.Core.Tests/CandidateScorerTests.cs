using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// 候选打分器与相似度图（v0.5.5，对齐 Snow Shot 的 score_candidate）。
///
/// 核心保护：重复行内容上的「假匹配」必须被这三项打分筛掉——
/// 这是长截图在等高表格 / 图标墙 / 重复代码块上不拼错的根本。
/// </summary>
public class CandidateScorerTests
{
    /// <summary>造一批观测：全部落在同一位移上。</summary>
    private static MatchObservation[] Consistent(int offset, int count, int tileCount, float weight = 1.0f)
    {
        var list = new MatchObservation[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = new MatchObservation(offset, weight, i % tileCount);
        }
        return list;
    }

    // ---------- 位移 0（没滚动）----------

    [Fact]
    public void 零位移的残差改善为零()
    {
        var obs = Consistent(0, 20, 12);

        var r = CandidateScorer.Score(0, obs, 12, zeroError: 0.5f, candidateError: 0.5f);

        Assert.Equal(0, r.ResidualGain);
        // 只靠 inlierShare 与 coverage 得分，不会拿满分
        Assert.True(r.Score < 0.8f);
    }

    [Fact]
    public void 零位移一定不被采纳()
    {
        var obs = Consistent(0, 50, 12);

        var r = CandidateScorer.Score(0, obs, 12, 0.5f, 0.5f);
        var conf = CandidateScorer.Confidence(r, margin: 0.9f);

        // residualGain = 0 < MinResidualGain(0.15)，必须被拒
        Assert.False(CandidateScorer.IsAccepted(r, conf));
    }

    // ---------- 真位移 ----------

    [Fact]
    public void 分散且改善明显的位移得高分并被采纳()
    {
        // 24 个观测散布在 12 个块上，位移一致
        var obs = Consistent(30, 24, 12);

        // 该位移下误差明显小于零位移（0.5 → 0.1）
        var r = CandidateScorer.Score(30, obs, 12, zeroError: 0.5f, candidateError: 0.1f);
        var conf = CandidateScorer.Confidence(r, margin: 0.8f);

        Assert.Equal(30, r.Offset);
        Assert.Equal(24, r.RawInliers);
        Assert.Equal(12, r.InlierTiles);
        Assert.InRange(r.ResidualGain, 0.79f, 0.81f);   // (0.5-0.1)/0.5 = 0.8
        Assert.Equal(1.0f, r.SpatialCoverage);           // 12/12 封顶
        Assert.True(r.Score > 0.6f, $"分数应较高，实际 {r.Score}");
        Assert.True(CandidateScorer.IsAccepted(r, conf));
    }

    [Fact]
    public void 证据集中在少量块时被拒()
    {
        // 24 个观测但都只落在 2 个块上
        var list = new MatchObservation[24];
        for (var i = 0; i < 24; i++)
            list[i] = new MatchObservation(30, 1.0f, i % 2);

        var r = CandidateScorer.Score(30, list, 12, 0.5f, 0.1f);
        var conf = CandidateScorer.Confidence(r, 0.8f);

        Assert.Equal(2, r.InlierTiles);
        // 2/12 = 0.167，低于 MinInlierTiles(4)
        Assert.False(CandidateScorer.IsAccepted(r, conf));
    }

    [Fact]
    public void 内点太少时被拒()
    {
        var obs = Consistent(30, 5, 12);   // 只有 5 个，低于 MinInlierMatches(8)

        var r = CandidateScorer.Score(30, obs, 12, 0.5f, 0.1f);
        var conf = CandidateScorer.Confidence(r, 0.9f);

        Assert.Equal(5, r.RawInliers);
        Assert.False(CandidateScorer.IsAccepted(r, conf));
    }

    [Fact]
    public void 位移没有改善时被拒()
    {
        var obs = Consistent(30, 24, 12);

        // 该位移下误差与零位移相同 —— 说明位移 30 没解释任何东西
        var r = CandidateScorer.Score(30, obs, 12, zeroError: 0.5f, candidateError: 0.5f);
        var conf = CandidateScorer.Confidence(r, 0.9f);

        Assert.Equal(0, r.ResidualGain);
        Assert.False(CandidateScorer.IsAccepted(r, conf));
    }

    // ---------- 重复行内容的关键场景 ----------

    [Fact]
    public void 两个位移都能匹配时_改善更大的胜出()
    {
        // 模拟「滚 30 行」与「滚 60 行」都能对上（等高行的经典场景）
        var obs30 = Consistent(30, 24, 12);
        var obs60 = Consistent(60, 24, 12);

        // 真实位移是 30：它在 30 处误差小，60 处误差大
        var r30 = CandidateScorer.Score(30, obs30, 12, zeroError: 0.6f, candidateError: 0.1f);
        var r60 = CandidateScorer.Score(60, obs60, 12, zeroError: 0.6f, candidateError: 0.45f);

        Assert.True(r30.Score > r60.Score,
            $"真实位移应得分更高：30→{r30.Score:F3} vs 60→{r60.Score:F3}");
    }

    [Fact]
    public void 容差内的观测算内点_容差外不算()
    {
        // 位移 30 的候选，观测分别是 30、31、32（都在容差 2 内）和 33（超）
        var list = new[]
        {
            new MatchObservation(30, 1f, 0), new MatchObservation(31, 1f, 1),
            new MatchObservation(32, 1f, 2), new MatchObservation(33, 1f, 3),
            new MatchObservation(30, 1f, 4), new MatchObservation(30, 1f, 5),
            new MatchObservation(30, 1f, 6), new MatchObservation(30, 1f, 7),
            new MatchObservation(30, 1f, 8), new MatchObservation(30, 1f, 9),
        };

        var r = CandidateScorer.Score(30, list, 12, 0.5f, 0.1f);

        // 9 个在容差内（30/31/32 共 9 个），33 那个超出
        Assert.Equal(9, r.RawInliers);
    }

    [Fact]
    public void 单块贡献有上限_避免密集区独占()
    {
        // 一个块里堆 100 个观测，其余块各 1 个
        var list = new System.Collections.Generic.List<MatchObservation>();
        for (var i = 0; i < 100; i++) list.Add(new MatchObservation(30, 1f, 0));
        for (var t = 1; t < 5; t++) list.Add(new MatchObservation(30, 1f, t));

        var r = CandidateScorer.Score(30, list, 12, 0.5f, 0.1f);

        // 块 0 贡献被夹到 1.0，不会因为 100 个观测就把 weightedSupport 顶到 100
        Assert.True(r.Score <= 1.0f);
        Assert.Equal(5, r.InlierTiles);
    }

    // ---------- 边界 ----------

    [Fact]
    public void 空观测返回零分()
    {
        var r = CandidateScorer.Score(30, System.Array.Empty<MatchObservation>(), 12, 0.5f, 0.1f);

        Assert.Equal(0, r.Score);
        Assert.False(CandidateScorer.IsAccepted(r, 1.0f));
    }

    [Fact]
    public void 块数为零时安全返回()
    {
        var obs = Consistent(30, 10, 12);

        var r = CandidateScorer.Score(30, obs, 0, 0.5f, 0.1f);

        Assert.Equal(0, r.Score);
    }

    [Fact]
    public void 置信度受margin影响()
    {
        var obs = Consistent(30, 24, 12);
        var r = CandidateScorer.Score(30, obs, 12, 0.5f, 0.1f);

        var low = CandidateScorer.Confidence(r, margin: 0.0f);
        var high = CandidateScorer.Confidence(r, margin: 1.0f);

        Assert.True(high > low, $"margin 越大置信度应越高：{low} vs {high}");
    }

    // ---------- 相似度图 ----------

    [Fact]
    public void 相同帧的相似度为1()
    {
        var w = 64;
        var h = 64;
        var frame = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            frame[i * 4] = 100; frame[i * 4 + 1] = 100; frame[i * 4 + 2] = 100; frame[i * 4 + 3] = 255;
        }

        var map = SimilarityMap.Between(frame, frame, w, h, tileSize: 16, offset: 0, ignoreRightPixels: 0);

        var mean = SimilarityMap.Mean(map);
        Assert.Equal(1.0f, mean, 3);
    }

    [Fact]
    public void 完全不同帧的相似度低()
    {
        var w = 64;
        var h = 64;
        var a = new byte[w * h * 4];
        var b = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            a[i * 4] = 0; a[i * 4 + 1] = 0; a[i * 4 + 2] = 0; a[i * 4 + 3] = 255;
            b[i * 4] = 200; b[i * 4 + 1] = 200; b[i * 4 + 2] = 200; b[i * 4 + 3] = 255;
        }

        var map = SimilarityMap.Between(a, b, w, h, 16, 0, 0);

        Assert.True(SimilarityMap.Mean(map) < 0.1f);
    }

    [Fact]
    public void 越界的块不参与均值统计()
    {
        var w = 32;
        var h = 32;
        var frame = new byte[w * h * 4];

        // 位移 16 会让第 0 行的块越界（sourceY < 0）
        var map = SimilarityMap.Between(frame, frame, w, h, 16, offset: 16, ignoreRightPixels: 0);

        // 参与统计的块都应该有值（越界的那些是 null）
        var mean = SimilarityMap.Mean(map);
        Assert.InRange(mean, 0f, 1f);
    }

    [Fact]
    public void 布局切块覆盖整幅()
    {
        var layout = TileLayout.Create(width: 100, height: 90, tileSize: 32, ignoreRightPixels: 0);

        Assert.Equal(4, layout.Columns);   // ceil(100/32) = 4
        Assert.Equal(3, layout.Rows);      // ceil(90/32) = 3
        Assert.Equal(12, layout.Count);

        var (x, y, w, h) = layout.Tile(0);
        Assert.Equal((0, 0, 32, 32), (x, y, w, h));

        // 最后一块不满
        var last = layout.Tile(11);
        Assert.Equal(4, last.W);           // 100 - 3*32 = 4
        Assert.Equal(26, last.H);          // 90 - 2*32 = 26
    }

    [Fact]
    public void 布局排除右侧滚动条()
    {
        // 宽 100，右侧排 20 → 有效宽 80，80/32 = 2.5 → 3 列
        var layout = TileLayout.Create(100, 64, tileSize: 32, ignoreRightPixels: 20);

        Assert.Equal(3, layout.Columns);
    }

    [Fact]
    public void 相似度图退化输入不崩()
    {
        // null 输入时布局仍会建块，但每块都是 null（无法比较）
        var fromNull = SimilarityMap.Between(null!, null!, 10, 10, 8, 0, 0);
        Assert.All(fromNull, v => Assert.Null(v));

        // 尺寸非法时没有任何块
        Assert.Empty(SimilarityMap.Between(new byte[4], new byte[4], 0, 0, 8, 0, 0));

        // 均值对 null / 空集合都安全返回 0
        Assert.Equal(0, SimilarityMap.Mean(null!));
        Assert.Equal(0, SimilarityMap.Mean(System.Array.Empty<float?>()));
        Assert.Equal(0, SimilarityMap.Mean(fromNull));
    }
}
