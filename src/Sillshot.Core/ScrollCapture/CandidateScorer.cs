namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 候选位移的打分器（v0.5.5，对齐 Snow Shot 的 <c>score_candidate</c>）。
///
/// 这是 Snow Shot 能区分「真滚动」和「重复行巧合」的核心。原来的实现只看
/// 「匹配了多少行」，遇到等高表格、图标墙、重复代码块这类内容时，
/// 「滚了 60 行」和「滚了 120 行」都能完美匹配，只能靠猜。
///
/// Snow Shot 用三项加权打分（公式与权重照抄源码）：
/// <code>
/// score = 0.60 × weighted_inlier_share   // 加权内点占比：多少证据支持这个位移
///       + 0.25 × residual_gain           // 相对零位移的改善：这个位移真的解释了变化吗
///       + 0.15 × spatial_coverage        // 空间分散：证据是不是只挤在某一处
/// </code>
///
/// 这三项分别对应三种失败模式：
/// - inlier_share 低 → 没有足够特征支持
/// - residual_gain 低 → 位移 0 也能解释，说明画面根本没动
/// - spatial_coverage 低 → 证据集中在局部，可能是重复图案撞上的
///
/// 纯逻辑，可单测。
/// </summary>
public static class CandidateScorer
{
    /// <summary>候选位移打分结果。</summary>
    /// <param name="Offset">该候选的行位移。</param>
    /// <param name="RawInliers">落在该位移容差内的观测数。</param>
    /// <param name="InlierTiles">有多少个块贡献了内点（空间分散度）。</param>
    /// <param name="WeightedInlierShare">加权内点占比（0~1）。</param>
    /// <param name="SpatialCoverage">空间分散度（0~1）。</param>
    /// <param name="ResidualGain">相对零位移的改善量（0~1）。</param>
    /// <param name="Score">最终综合分（0~1）。</param>
    public readonly record struct Result(
        int Offset,
        int RawInliers,
        int InlierTiles,
        float WeightedInlierShare,
        float SpatialCoverage,
        float ResidualGain,
        float Score);

    /// <summary>
    /// 权重与阈值，全部照抄 Snow Shot 的常量。
    /// </summary>
    /// <remarks>
    /// 改这些值前先想清楚：它们不是随便调的，是配套的。
    /// 比如把 WeightShare 调高会让「特征多但位移错」的候选更容易胜出。
    /// </remarks>
    public static class Weights
    {
        /// <summary>加权内点占比的权重。</summary>
        public const float InlierShare = 0.60f;

        /// <summary>残差改善的权重。</summary>
        public const float ResidualGain = 0.25f;

        /// <summary>空间分散度的权重。</summary>
        public const float SpatialCoverage = 0.15f;

        /// <summary>内点容差（行）。</summary>
        public const int InlierTolerance = 2;

        /// <summary>最少内点数。</summary>
        public const int MinInlierMatches = 8;

        /// <summary>最少内点块数。</summary>
        public const int MinInlierTiles = 4;

        /// <summary>最少残差改善。</summary>
        public const float MinResidualGain = 0.15f;

        /// <summary>空间分散度的归一化基准（Snow Shot 用 12）。</summary>
        public const int CoverageDenominator = 12;
    }

    /// <summary>
    /// 给一个候选位移打分。
    /// </summary>
    /// <param name="offset">候选位移。</param>
    /// <param name="observations">匹配观测（每条的位移、权重、所属块）。</param>
    /// <param name="tileCount">块总数。</param>
    /// <param name="zeroError">零位移下的对齐误差（0~1，越小越好）。</param>
    /// <param name="candidateError">该位移下的对齐误差（0~1，越小越好）。</param>
    public static Result Score(
        int offset,
        IReadOnlyList<MatchObservation> observations,
        int tileCount,
        float zeroError,
        float candidateError)
    {
        if (observations is null || observations.Count == 0 || tileCount <= 0)
        {
            return new Result(offset, 0, 0, 0, 0, 0, 0);
        }

        var eligibleByTile = new float[tileCount];
        var inlierByTile = new float[tileCount];
        var rawInliers = 0;

        foreach (var o in observations)
        {
            var tile = o.TileIndex;
            if (tile < 0 || tile >= tileCount) continue;

            // 该观测对这个位移的贡献权重
            var weight = o.Weight;
            eligibleByTile[tile] += weight;

            if (Math.Abs(o.Offset - offset) <= Weights.InlierTolerance)
            {
                inlierByTile[tile] += weight;
                rawInliers++;
            }
        }

        // 每块贡献上限 1.0：避免某个块里特征特别多就把总分顶满
        var eligibleSupport = 0f;
        var weightedSupport = 0f;
        var inlierTiles = 0;

        for (var i = 0; i < tileCount; i++)
        {
            eligibleSupport += Math.Min(eligibleByTile[i], 1.0f);
            var inlier = Math.Min(inlierByTile[i], 1.0f);
            weightedSupport += inlier;
            if (inlierByTile[i] >= 0.05f) inlierTiles++;
        }

        var weightedInlierShare = eligibleSupport > 0
            ? Math.Clamp(weightedSupport / eligibleSupport, 0, 1)
            : 0f;

        var spatialCoverage = Math.Clamp(
            (float)inlierTiles / Weights.CoverageDenominator, 0, 1);

        // 残差改善：这个位移比「不动」好多少。
        // offset == 0 或零位移误差为 0 时无从比较，记 0。
        var residualGain = (offset == 0 || zeroError <= float.Epsilon)
            ? 0f
            : Math.Clamp((zeroError - candidateError) / zeroError, 0, 1);

        var score =
            Weights.InlierShare * weightedInlierShare +
            Weights.ResidualGain * residualGain +
            Weights.SpatialCoverage * spatialCoverage;

        return new Result(
            offset,
            rawInliers,
            inlierTiles,
            weightedInlierShare,
            spatialCoverage,
            residualGain,
            Math.Clamp(score, 0, 1));
    }

    /// <summary>
    /// 该候选是否**通过**验收门槛。
    ///
    /// 四条同时满足才算真滚动（全部照抄 Snow Shot）：
    /// 内点数够、分散到足够多的块、相对零位移确有改善、综合置信度达标。
    /// </summary>
    /// <param name="result">打分结果。</param>
    /// <param name="confidence">综合置信度（0~1）。</param>
    /// <param name="minConfidence">置信度阈值，默认 0.65（Snow Shot 默认值）。</param>
    public static bool IsAccepted(Result result, float confidence, float minConfidence = 0.65f)
    {
        return result.RawInliers >= Weights.MinInlierMatches
               && result.InlierTiles >= Weights.MinInlierTiles
               && result.ResidualGain >= Weights.MinResidualGain
               && confidence >= minConfidence;
    }

    /// <summary>
    /// 综合置信度（v0.5.5，照抄 Snow Shot 的加权公式）。
    ///
    /// 注意它和 <see cref="Result.Score"/> 不是一回事：
    /// Score 用于**候选之间排序**，Confidence 用于**决定是否采纳**。
    /// 两者权重不同（Confidence 多了 margin 项），这是有意的——
    /// 排序只关心谁更好，采纳还要关心「比第二名好多少」。
    /// </summary>
    /// <param name="result">最佳候选的打分。</param>
    /// <param name="margin">与第二名的相对差距（0~1）。</param>
    public static float Confidence(Result result, float margin)
    {
        return Math.Clamp(
            0.40f * result.WeightedInlierShare +
            0.25f * result.SpatialCoverage +
            0.20f * result.ResidualGain +
            0.15f * Math.Clamp(margin, 0, 1),
            0, 1);
    }
}

/// <summary>
/// 一条匹配观测（v0.5.5）。
///
/// 对应 Snow Shot 的 <c>MatchObservation</c>：一对互相匹配上的特征点，
/// 它们的位移（offset）和所属块（TileIndex）就是投票依据。
/// </summary>
/// <param name="Offset">这对特征的位移（主方向）。</param>
/// <param name="Weight">这对匹配的可信度（0~1，来自描述子距离）。</param>
/// <param name="TileIndex">参考特征所在的块索引。</param>
public readonly record struct MatchObservation(int Offset, float Weight, int TileIndex);
