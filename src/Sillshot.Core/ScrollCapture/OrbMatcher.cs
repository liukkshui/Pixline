namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// ORB 双向互匹配 + 运动估计（v0.5.5，移植自 Snow Shot 的 <c>estimator.rs</c>）。
///
/// 完整链路：
/// <code>
/// 两帧 → ORB 特征点 → 双向互匹配 → 位移投票 → 候选排序 → 打分验收
/// </code>
///
/// **双向互匹配**是精度的关键：单向匹配时 A 的最佳是 B，但 B 的最佳可能是 C，
/// 这种「一厢情愿」的匹配会引入大量错误观测。要求「互相都是对方最佳」能把误匹配砍掉一大半。
///
/// **Lowe's ratio test**（照抄 Snow Shot 的 0.8）：
/// 最佳匹配的距离必须明显小于次佳匹配的距离（< 0.8 倍），
/// 否则说明这个特征有多个相似候选，匹配不可信。
///
/// 纯逻辑，可单测。
/// </summary>
public static class OrbMatcher
{
    /// <summary>
    /// Lowe's ratio：最佳匹配距离必须小于次佳的这个比例。
    /// 照抄 Snow Shot 的 0.8。
    /// </summary>
    public const float LowesRatio = 0.8f;

    /// <summary>
    /// 汉明距离上限（256 位描述子，超过 64 位不同就认为不可能是同一个点）。
    /// 照抄 Snow Shot。
    /// </summary>
    public const int MaxHammingDistance = 64;

    /// <summary>交叉轴（垂直于滚动方向）的最大偏差容忍。</summary>
    public const int MaxCrossAxisDelta = 4;

    /// <summary>
    /// 一次匹配观测。
    /// </summary>
    /// <param name="Offset">垂直位移（新帧 Y - 参考帧 Y）。</param>
    /// <param name="CrossDelta">水平偏差。</param>
    /// <param name="Weight">匹配可信度（0~1，来自汉明距离）。</param>
    /// <param name="TileIndex">参考特征所在的块。</param>
    public readonly record struct Observation(int Offset, int CrossDelta, float Weight, int TileIndex);

    /// <summary>
    /// 双向互匹配，产出位移观测。
    /// </summary>
    /// <param name="reference">参考帧特征。</param>
    /// <param name="incoming">新帧特征。</param>
    /// <param name="layout">分块布局（用于标注每条观测属于哪个块）。</param>
    public static IReadOnlyList<Observation> Match(
        IReadOnlyList<OrbFeatures.Feature> reference,
        IReadOnlyList<OrbFeatures.Feature> incoming,
        TileLayout layout)
    {
        if (reference is null || incoming is null) return Array.Empty<Observation>();
        if (reference.Count == 0 || incoming.Count == 0) return Array.Empty<Observation>();
        if (layout is null || layout.Count == 0) return Array.Empty<Observation>();

        // 正向：每个参考特征找新帧里的最佳 + 次佳
        var forward = MatchOneWay(reference, incoming);

        // 反向：每个新帧特征找参考帧里的最佳。
        // 只做最佳（不需要次佳），用于验证互惠性。
        var reverse = MatchOneWay(incoming, reference);

        var observations = new List<Observation>(forward.Length);

        for (var i = 0; i < forward.Length; i++)
        {
            var fwd = forward[i];
            if (fwd.Index < 0) continue;   // 没通过 ratio test

            // 互惠性检查：新帧的 fwd.Index 那个特征，最佳匹配必须正是参考帧的 i
            var rev = reverse[fwd.Index];
            if (rev.Index != i) continue;

            var refFeature = reference[i];
            var incFeature = incoming[fwd.Index];

            var dy = incFeature.Y - refFeature.Y;
            var dx = incFeature.X - refFeature.X;

            // 滚动是垂直的，水平偏差超过容忍说明匹配错了
            if (Math.Abs(dx) > MaxCrossAxisDelta) continue;

            // 权重：汉明距离越小越可信
            var weight = Math.Clamp(
                1.0f - fwd.Distance / (float)MaxHammingDistance, 0.05f, 1.0f);

            // 标注这条观测属于哪个块（用于空间分散度统计）
            var tile = TileIndexAt(layout, refFeature.X, refFeature.Y);

            observations.Add(new Observation(dy, dx, weight, tile));
        }

        return observations;
    }

    /// <summary>单向匹配结果。</summary>
    private readonly record struct OneWayMatch(int Index, int Distance);

    /// <summary>
    /// 单向最近邻匹配 + Lowe's ratio test。
    /// 返回与 <paramref name="queries"/> 同长的数组，<c>Index = -1</c> 表示未通过。
    /// </summary>
    private static OneWayMatch[] MatchOneWay(
        IReadOnlyList<OrbFeatures.Feature> queries,
        IReadOnlyList<OrbFeatures.Feature> train)
    {
        var result = new OneWayMatch[queries.Count];

        for (var i = 0; i < queries.Count; i++)
        {
            var bestIndex = -1;
            var bestDistance = int.MaxValue;
            var secondDistance = int.MaxValue;

            var q = queries[i];

            for (var j = 0; j < train.Count; j++)
            {
                var distance = OrbFeatures.HammingDistance(q.Descriptor, train[j].Descriptor);

                if (distance < bestDistance)
                {
                    secondDistance = bestDistance;
                    bestDistance = distance;
                    bestIndex = j;
                }
                else if (distance < secondDistance)
                {
                    secondDistance = distance;
                }
            }

            // 三重过滤：必须有最佳、距离在合理范围、且通过 ratio test
            if (bestIndex < 0
                || bestDistance > MaxHammingDistance
                || secondDistance == int.MaxValue
                || bestDistance >= LowesRatio * secondDistance)
            {
                result[i] = new OneWayMatch(-1, int.MaxValue);
                continue;
            }

            result[i] = new OneWayMatch(bestIndex, bestDistance);
        }

        return result;
    }

    /// <summary>把一个坐标映射到块索引。</summary>
    private static int TileIndexAt(TileLayout layout, int x, int y)
    {
        for (var i = 0; i < layout.Count; i++)
        {
            var (tx, ty, tw, th) = layout.Tile(i);
            if (x >= tx && x < tx + tw && y >= ty && y < ty + th) return i;
        }
        return -1;
    }

    /// <summary>
    /// 从观测里提取候选位移（按支持度排序）。
    ///
    /// Snow Shot 的做法：把位移绝对一致的观测归成一个桶，累加权重；
    /// 然后对每个桶算「±容差范围内的总支持度」，按支持度排序。
    /// 位移绝对值小于 2 的归入 0（抖动，不是滚动）。
    /// </summary>
    /// <param name="observations">匹配观测。</param>
    /// <param name="maxOffset">位移上限（超过的丢弃）。</param>
    /// <param name="maxCandidates">最多返回几个候选。</param>
    public static IReadOnlyList<(int Offset, float Support)> CandidateOffsets(
        IReadOnlyList<Observation> observations, int maxOffset, int maxCandidates = 8)
    {
        if (observations is null || observations.Count == 0) return Array.Empty<(int, float)>();

        // 按位移精确值累加支持度
        var exact = new Dictionary<int, float>();

        foreach (var o in observations)
        {
            // 绝对位移 < 2 视为抖动，归入 0（不当作滚动）
            var offset = Math.Abs(o.Offset) < 2 ? 0 : o.Offset;
            if (Math.Abs(offset) > maxOffset) continue;

            exact.TryGetValue(offset, out var current);
            exact[offset] = current + Math.Max(o.Weight, 0.05f);
        }

        if (exact.Count == 0) return Array.Empty<(int, float)>();

        // 对每个候选算「±容差内的总支持度」
        var tolerance = CandidateScorer.Weights.InlierTolerance;
        var modes = new List<(int Offset, float Support)>(exact.Count);

        foreach (var candidate in exact.Keys)
        {
            var support = 0f;
            for (var d = -tolerance; d <= tolerance; d++)
            {
                if (exact.TryGetValue(candidate + d, out var s)) support += s;
            }
            modes.Add((candidate, support));
        }

        // 排序：支持度高的优先；支持度相同时位移小的优先（保守）
        modes.Sort((a, b) =>
        {
            var cmp = b.Support.CompareTo(a.Support);
            if (cmp != 0) return cmp;
            cmp = Math.Abs(a.Offset).CompareTo(Math.Abs(b.Offset));
            if (cmp != 0) return cmp;
            return a.Offset.CompareTo(b.Offset);
        });

        // 去重：彼此距离在容差内的只留最强的那个
        var selected = new List<(int Offset, float Support)>();
        foreach (var mode in modes)
        {
            if (selected.Count >= maxCandidates) break;

            var tooClose = false;
            foreach (var s in selected)
            {
                if (Math.Abs(s.Offset - mode.Offset) <= tolerance) { tooClose = true; break; }
            }
            if (!tooClose) selected.Add(mode);
        }

        return selected;
    }
}
