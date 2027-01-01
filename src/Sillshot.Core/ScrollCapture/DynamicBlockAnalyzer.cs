using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sillshot.Core.ScrollCapture;

/// <summary>分块区域语义分类。</summary>
public enum BlockRegionKind
{
    LowInfo,
    Stable,
    Dynamic,
    Fixed,
}

/// <summary>多区域位移共识分析结果（不修改任何原始像素）。</summary>
public readonly record struct BlockConsensusResult(
    bool Matched,
    bool IsLocalDynamicOnly,
    int Dy,
    int OverlapStart,
    int OverlapEnd,
    int Seam,
    double Confidence,
    double ReliableStaticRatio,
    int SupportBlocks,
    int TotalTexturedBlocks);

/// <summary>
/// 动静混合页面分块动态识别与多区域位移共识引擎。
///
/// 核心流程：
/// 1. 按选区尺寸自适应 24/32/48px 分块，提取局部纹理丰富度与低信息掩码；
/// 2. 分层匹配：先验证先验与历史成功位移（含 ±1/±2 奇数位移）并经自周期防伪护栏校验，
///    未可靠命中时再进入空间均匀代表块的逐像素完整搜索（不遗漏任何奇数位移）；
/// 3. 按纹理质量、唯一性（剔除周期重复图案）与历史稳定度加权投票，筛选多块一致的位移共识；
/// 4. 按共识位移对齐前后帧后计算局部残差：将无法由统一位移解释的局部变化降权标记为动态块，
///    使用衰减计数允许动态区域消失后恢复为静态；
/// 5. 仅在可靠静态区域提供足够且分散的独立证据时确认提交，并在静态缝隙优先选接缝，
///    尽量避免接缝切穿视频/GIF/动态表情/文字笔画；绝不改动或涂抹原始像素。
/// </summary>
public sealed class DynamicBlockAnalyzer
{
    private const int MaxVotingRepresentativeBlocks = 96;
    private readonly int _w;
    private readonly int _h;
    private readonly int _blockSize;
    private readonly int _cols;
    private readonly int _rows;
    private readonly int _blockCount;

    // 复用内部缓冲区，避免每帧分配大量数组。
    private readonly byte[] _dynamicHeat;
    private readonly byte[] _fixedHeat;
    private readonly BlockRegionKind[] _kinds;
    private readonly int[] _voteWeights;
    private readonly int[] _voteCounts;
    private readonly int[] _voteColMasks;
    private readonly int[] _voteRowMasks;
    private readonly int[] _alignedResidual;
    private readonly bool[] _blockHasTexture;
    private readonly int[] _blockTextureScore;
    private readonly int[] _blockZeroSad;
    private readonly int[] _blockBestDy;
    private readonly int[] _blockBestSad;
    private readonly int[] _blockSecondSad;
    private readonly int[] _movingIndices;
    private readonly int[] _votingIndices;
    private int _lastGoodDy;
    private int _activeHeatBlocks;

    public int BlockSize => _blockSize;
    public int GridCols => _cols;
    public int GridRows => _rows;
    public ReadOnlySpan<BlockRegionKind> LastBlockKinds => _kinds;
    internal bool HasActiveHeat => _activeHeatBlocks > 0;

    public DynamicBlockAnalyzer(int width, int height)
    {
        if (width < 8 || height < 16)
            throw new ArgumentOutOfRangeException(nameof(width));

        _w = width;
        _h = height;
        int minDim = Math.Min(width, height);
        _blockSize = minDim >= 640 ? 48 : minDim >= 220 ? 32 : 24;
        _cols = Math.Max(1, width / _blockSize);
        _rows = Math.Max(1, height / _blockSize);
        _blockCount = _cols * _rows;

        _dynamicHeat = new byte[_blockCount];
        _fixedHeat = new byte[_blockCount];
        _kinds = new BlockRegionKind[_blockCount];
        _voteWeights = new int[2 * height + 1];
        _voteCounts = new int[2 * height + 1];
        _voteColMasks = new int[2 * height + 1];
        _voteRowMasks = new int[2 * height + 1];
        _alignedResidual = new int[_blockCount];
        _blockHasTexture = new bool[_blockCount];
        _blockTextureScore = new int[_blockCount];
        _blockZeroSad = new int[_blockCount];
        _blockBestDy = new int[_blockCount];
        _blockBestSad = new int[_blockCount];
        _blockSecondSad = new int[_blockCount];
        _movingIndices = new int[_blockCount];
        _votingIndices = new int[_blockCount];
    }

    /// <summary>记录外部快速路径确认的滚动位移，用于后续帧分层预测。</summary>
    internal void RecordCommittedDy(int dy)
    {
        if (dy != 0) _lastGoodDy = dy;
    }

    /// <summary>重置所有历史分块统计（新会话启动或页面发生整体重排时调用）。</summary>
    public void Reset()
    {
        Array.Clear(_dynamicHeat);
        Array.Clear(_fixedHeat);
        Array.Clear(_kinds);
        _lastGoodDy = 0;
        _activeHeatBlocks = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetDynamicHeat(int idx, byte newValue)
    {
        bool had = _dynamicHeat[idx] > 0 || _fixedHeat[idx] > 0;
        _dynamicHeat[idx] = newValue;
        bool has = _dynamicHeat[idx] > 0 || _fixedHeat[idx] > 0;
        if (had != has) _activeHeatBlocks += has ? 1 : -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetFixedHeat(int idx, byte newValue)
    {
        bool had = _dynamicHeat[idx] > 0 || _fixedHeat[idx] > 0;
        _fixedHeat[idx] = newValue;
        bool has = _dynamicHeat[idx] > 0 || _fixedHeat[idx] > 0;
        if (had != has) _activeHeatBlocks += has ? 1 : -1;
    }

    /// <summary>
    /// 同一滚动位置（已确认无整体位移）的两帧采样，用于提前识别局部动态块（GIF/视频/刷新数字/闪烁光标）。
    /// 动态热度会随静止逐渐衰减，动态内容消失后自动恢复为静态。
    /// </summary>
    public void ObserveStationaryPair(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != _w * _h * 4 || b.Length != a.Length) return;

        for (int br = 0; br < _rows; br++)
        for (int bc = 0; bc < _cols; bc++)
        {
            int idx = br * _cols + bc;
            GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
            int sad = ComputeBlockSad(a, b, x0, y0, x1, y1, dy: 0);
            if (sad > 10)
            {
                SetDynamicHeat(idx, (byte)Math.Min(6, _dynamicHeat[idx] + 2));
                _kinds[idx] = BlockRegionKind.Dynamic;
            }
            else if (_dynamicHeat[idx] > 0)
            {
                SetDynamicHeat(idx, (byte)(_dynamicHeat[idx] - 1));
                if (_dynamicHeat[idx] == 0 && _kinds[idx] == BlockRegionKind.Dynamic)
                    _kinds[idx] = BlockRegionKind.Stable;
            }
        }
    }

    /// <summary>
    /// 在已知真实滚动位移 dy（如来自快速静态路径）后更新分块动态掩码：
    /// 仅对齐后残差仍高且具备动态变化特征的分块升温，已恢复静止的分块自动降温恢复。
    /// </summary>
    public void UpdateAfterCommit(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int dy)
    {
        if (previous.Length != _w * _h * 4 || current.Length != previous.Length) return;
        if (dy != 0) _lastGoodDy = dy;

        for (int br = 0; br < _rows; br++)
        for (int bc = 0; bc < _cols; bc++)
        {
            int idx = br * _cols + bc;
            GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);

            // 检查是否屏幕固定区（在 dy != 0 时同位置仍完全静止）
            if (dy != 0)
            {
                int zeroSad = ComputeBlockSad(previous, current, x0, y0, x1, y1, 0);
                if (zeroSad <= 3)
                {
                    int tex = ComputeBlockTexture(current, x0, y0, x1, y1);
                    if (tex >= 12)
                    {
                        SetFixedHeat(idx, (byte)Math.Min(4, _fixedHeat[idx] + 1));
                        _kinds[idx] = BlockRegionKind.Fixed;
                        continue;
                    }
                }
                if (_fixedHeat[idx] > 0) SetFixedHeat(idx, (byte)(_fixedHeat[idx] - 1));
            }

            if (y0 + dy < 0 || y1 + dy > _h) continue;
            int alignedSad = ComputeBlockSad(previous, current, x0, y0, x1, y1, dy);
            if (alignedSad > 14)
            {
                SetDynamicHeat(idx, (byte)Math.Min(6, _dynamicHeat[idx] + 2));
                _kinds[idx] = BlockRegionKind.Dynamic;
            }
            else if (_dynamicHeat[idx] > 0)
            {
                SetDynamicHeat(idx, (byte)(_dynamicHeat[idx] - 1));
                if (_dynamicHeat[idx] == 0)
                    _kinds[idx] = BlockRegionKind.Stable;
            }
        }
    }

    /// <summary>
    /// 使用分块多区域位移共识在两帧之间搜索可信垂直位移、区分局部刷新与真实滚动、
    /// 并避开动态分块优选最佳拼接接缝。
    /// </summary>
    public BlockConsensusResult Analyze(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int preferredDirection = 0,
        int? hintDy = null) =>
        AnalyzeCore(previous, current, preferredDirection, hintDy, forceFullSearch: false);

    /// <summary>供回归测试验证「分层预测路径与完整搜索路径结果一致」的内部入口。</summary>
    internal BlockConsensusResult AnalyzeFullSearch(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int preferredDirection = 0,
        int? hintDy = null) =>
        AnalyzeCore(previous, current, preferredDirection, hintDy, forceFullSearch: true);

    private BlockConsensusResult AnalyzeCore(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int preferredDirection,
        int? hintDy,
        bool forceFullSearch)
    {
        int expectedBytes = _w * _h * 4;
        if (previous.Length != expectedBytes || current.Length != expectedBytes)
            return default;

        int maxDy = Math.Min((int)(_h * 0.72), _h - _blockSize - 2);
        if (maxDy < 8) return default;

        // 限制极宽选区右侧滚动条影响
        int usableRight = _w - Math.Min(14, _w / 24);
        int texturedBlocks = 0;
        int stationaryBlocks = 0;
        int stationaryWeight = 0;
        int totalTextureWeight = 0;
        int movingCount = 0;

        // 第 1 阶段（轻量扫描）：逐块评估纹理质量与零位移稳定性，尽早跳过纯色/低信息与静止块
        for (int br = 0; br < _rows; br++)
        for (int bc = 0; bc < _cols; bc++)
        {
            int idx = br * _cols + bc;
            GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
            if (x0 >= usableRight)
            {
                _blockHasTexture[idx] = false;
                _kinds[idx] = BlockRegionKind.LowInfo;
                continue;
            }
            x1 = Math.Min(x1, usableRight);

            int curTex = ComputeBlockTexture(current, x0, y0, x1, y1);
            _blockTextureScore[idx] = curTex;
            if (curTex < 10)
            {
                _blockHasTexture[idx] = false;
                _kinds[idx] = BlockRegionKind.LowInfo;
                continue;
            }

            _blockHasTexture[idx] = true;
            texturedBlocks++;
            int texWeight = Math.Min(64, curTex);
            totalTextureWeight += texWeight;

            int zeroSad = ComputeBlockSad(previous, current, x0, y0, x1, y1, 0);
            _blockZeroSad[idx] = zeroSad;

            if (zeroSad <= 6)
            {
                stationaryBlocks++;
                stationaryWeight += texWeight;
                _blockBestDy[idx] = 0;
                _blockBestSad[idx] = zeroSad;
                _blockSecondSad[idx] = int.MaxValue;
                continue;
            }

            _movingIndices[movingCount++] = idx;
        }

        if (texturedBlocks == 0)
            return default;

        // 第 2 层（候选位移预测 + 自周期防伪护栏）：优先验证先验位移与历史成功位移及其 ±1/±2 奇数邻域
        if (!forceFullSearch && movingCount >= 2 &&
            TryPredictedCandidates(previous, current, preferredDirection, hintDy, maxDy, texturedBlocks, movingCount, usableRight, out var predictedResult))
        {
            _lastGoodDy = predictedResult.Dy;
            return predictedResult;
        }

        // 第 3/4 层（空间均匀代表块调度 + 逐像素完整搜索，100% 保留奇数位移）
        Array.Clear(_voteWeights);
        Array.Clear(_voteCounts);
        Array.Clear(_voteColMasks);
        Array.Clear(_voteRowMasks);

        int votingCount = SelectVotingBlocks(movingCount);
        int ambiguousPeriodicBlocks = 0;

        for (int v = 0; v < votingCount; v++)
        {
            int idx = _votingIndices[v];
            int br = idx / _cols;
            int bc = idx - br * _cols;
            GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
            x1 = Math.Min(x1, usableRight);

            int curTex = _blockTextureScore[idx];
            int texWeight = Math.Min(64, curTex);
            int zeroSad = _blockZeroSad[idx];

            // 独立在当前块正上方/正下方逐像素搜索最佳匹配位移（不跳过奇数位移）
            int loDy = Math.Max(-maxDy, -y0);
            int hiDy = Math.Min(maxDy, _h - y1);
            if (preferredDirection > 0) loDy = Math.Max(loDy, 4);
            else if (preferredDirection < 0) hiDy = Math.Min(hiDy, -4);

            int bestDy = 0;
            int bestSad = int.MaxValue;
            int secondSad = int.MaxValue;

            // 先检查外部/惯性先验位移附近，加速确立主峰
            if (hintDy is int hdy && hdy != 0)
            {
                int hLo = Math.Max(loDy, hdy - 4);
                int hHi = Math.Min(hiDy, hdy + 4);
                for (int dy = hLo; dy <= hHi; dy++)
                {
                    if (Math.Abs(dy) < 4) continue;
                    int sad = ComputeBlockSad(previous, current, x0, y0, x1, y1, dy, candidate: true);
                    if (sad < bestSad) { bestSad = sad; bestDy = dy; }
                }
            }

            // 逐行搜索主峰与非邻近次峰，对明显不匹配的块安全提前退出
            for (int dy = loDy; dy <= hiDy; dy++)
            {
                if (Math.Abs(dy) < 4) continue;
                int sad = ComputeBlockSad(previous, current, x0, y0, x1, y1, dy, candidate: true);
                if (sad < bestSad)
                {
                    if (Math.Abs(dy - bestDy) >= 6) secondSad = Math.Min(secondSad, bestSad);
                    bestSad = sad;
                    bestDy = dy;
                }
                else if (Math.Abs(dy - bestDy) >= 6 && sad < secondSad)
                {
                    secondSad = sad;
                }
            }

            _blockBestDy[idx] = bestDy;
            _blockBestSad[idx] = bestSad;
            _blockSecondSad[idx] = secondSad;

            // 唯一性与置信度门槛：排除周期重复图案、弱匹配与几乎静止块
            bool unique = secondSad >= bestSad + Math.Max(8, bestSad / 2);
            bool clearlyBetterThanZero = zeroSad >= bestSad + 8;
            if (bestDy != 0 && bestSad <= 12 && !unique && secondSad <= 14)
                ambiguousPeriodicBlocks++;
            if (bestDy != 0 && bestSad <= 14 && unique && clearlyBetterThanZero)
            {
                // 历史动态块降权（保留微弱权重以便动态块消失后可参与恢复）
                int stabilityFactor = _dynamicHeat[idx] >= 3 ? 2 : _dynamicHeat[idx] > 0 ? 5 : 10;
                int qualityFactor = Math.Max(1, 18 - bestSad);
                int weight = texWeight * qualityFactor * stabilityFactor;

                int bucket = _h + bestDy;
                _voteWeights[bucket] += weight;
                _voteCounts[bucket]++;
                _voteColMasks[bucket] |= 1 << (bc % 31);
                _voteRowMasks[bucket] |= 1 << (br % 31);
            }
        }

        // 加权投票聚合并排除离群点与周期歧义
        int bestPeakDy = 0;
        long bestPeakWeight = 0;
        int bestPeakBlocks = 0;
        int bestColMask = 0;
        int bestRowMask = 0;

        int searchLo = preferredDirection > 0 ? 4 : -maxDy;
        int searchHi = preferredDirection < 0 ? -4 : maxDy;

        for (int dy = searchLo; dy <= searchHi; dy++)
        {
            if (Math.Abs(dy) < 4) continue;
            int c = _h + dy;
            if (_voteWeights[c] == 0) continue;

            // ±1px 邻域聚合，精确中心取主峰
            long wSum = _voteWeights[c];
            int cnt = _voteCounts[c];
            int cm = _voteColMasks[c];
            int rm = _voteRowMasks[c];
            if (dy - 1 >= searchLo && Math.Abs(dy - 1) >= 4)
            {
                wSum += _voteWeights[c - 1] / 2;
                cnt += _voteCounts[c - 1];
                cm |= _voteColMasks[c - 1];
                rm |= _voteRowMasks[c - 1];
            }
            if (dy + 1 <= searchHi && Math.Abs(dy + 1) >= 4)
            {
                wSum += _voteWeights[c + 1] / 2;
                cnt += _voteCounts[c + 1];
                cm |= _voteColMasks[c + 1];
                rm |= _voteRowMasks[c + 1];
            }

            if (wSum > bestPeakWeight)
            {
                bestPeakWeight = wSum;
                bestPeakDy = dy;
                bestPeakBlocks = cnt;
                bestColMask = cm;
                bestRowMask = rm;
            }
        }

        // 查找次高非邻近峰（间隔 >= 6px），用于拒绝重复卡片/周期行歧义
        long secondPeakWeight = 0;
        for (int dy = searchLo; dy <= searchHi; dy++)
        {
            if (Math.Abs(dy) < 4 || Math.Abs(dy - bestPeakDy) < 6) continue;
            int c = _h + dy;
            long wSum = _voteWeights[c];
            if (wSum > secondPeakWeight) secondPeakWeight = wSum;
        }

        // 判定非零位移共识是否具备足够独立且分布合理的证据
        int effectiveEvaluated = Math.Max(votingCount + stationaryBlocks, 1);
        int minSupport = Math.Max(2, Math.Min(4, effectiveEvaluated / 5));
        int spreadCols = BitOperations.PopCount((uint)bestColMask);
        int spreadRows = BitOperations.PopCount((uint)bestRowMask);
        // 周期重复页面保护：若大量高纹理块都同时匹配到多个周期位移，
        // 绝不能仅靠贴近底边/顶边因视野截断而“伪唯一”的少数边缘块提交假位移。
        bool dominatedByPeriodicity = ambiguousPeriodicBlocks >= bestPeakBlocks && ambiguousPeriodicBlocks * 4 >= effectiveEvaluated;
        bool hasDistribution = (spreadCols >= 2 || spreadRows >= 2) && bestPeakBlocks >= minSupport;
        bool unambiguous = secondPeakWeight * 100 <= bestPeakWeight * 55 && !dominatedByPeriodicity;

        if (bestPeakDy != 0 && bestPeakWeight > 0 && hasDistribution && unambiguous)
        {
            var verified = VerifyConsensusAndSelectSeam(previous, current, bestPeakDy, texturedBlocks, usableRight);
            if (verified.Matched)
            {
                _lastGoodDy = verified.Dy;
                return verified;
            }
        }

        // 无可靠非零滚动共识 → 检查是否为「局部动态刷新但实际未滚动」
        double stationaryRatio = totalTextureWeight > 0 ? (double)stationaryWeight / totalTextureWeight : 0.0;
        if (stationaryBlocks >= Math.Min(3, texturedBlocks) && stationaryRatio >= 0.24)
        {
            ObserveStationaryPair(previous, current);
            return new BlockConsensusResult(
                Matched: true,
                IsLocalDynamicOnly: true,
                Dy: 0,
                OverlapStart: 0,
                OverlapEnd: _h,
                Seam: _h / 2,
                Confidence: Math.Clamp(stationaryRatio, 0.5, 1.0),
                ReliableStaticRatio: stationaryRatio,
                SupportBlocks: stationaryBlocks,
                TotalTexturedBlocks: texturedBlocks);
        }

        // 全动态或结构严重重排且缺乏可靠参照：保守返回未匹配，绝不强行错拼。
        return new BlockConsensusResult(
            Matched: false,
            IsLocalDynamicOnly: false,
            Dy: 0,
            OverlapStart: 0,
            OverlapEnd: 0,
            Seam: -1,
            Confidence: 0,
            ReliableStaticRatio: stationaryRatio,
            SupportBlocks: bestPeakBlocks,
            TotalTexturedBlocks: texturedBlocks);
    }

    /// <summary>
    /// 为高分辨率（1080p/2K/4K）完整搜索筛选空间均匀的代表块：
    /// 优先保留历史静态高纹理块（不永久屏蔽动态块，仅在非动态块充足时跳过高动态块的暴力搜索），
    /// 并保持每个被选中代表块的完整逐像素搜索。
    /// </summary>
    private int SelectVotingBlocks(int movingCount)
    {
        int calmCount = 0;
        for (int i = 0; i < movingCount; i++)
        {
            if (_dynamicHeat[_movingIndices[i]] < 4)
                calmCount++;
        }

        bool preferCalm = calmCount >= 24;
        int poolCount = 0;
        for (int i = 0; i < movingCount; i++)
        {
            int idx = _movingIndices[i];
            if (preferCalm && _dynamicHeat[idx] >= 4) continue;
            _votingIndices[poolCount++] = idx;
        }

        if (poolCount <= MaxVotingRepresentativeBlocks)
            return poolCount;

        // 确定性空间均匀跨步抽取，覆盖全部行列
        int outCount = 0;
        for (int k = 0; k < MaxVotingRepresentativeBlocks; k++)
        {
            int src = (int)((long)k * poolCount / MaxVotingRepresentativeBlocks);
            _votingIndices[outCount++] = _votingIndices[src];
        }
        return outCount;
    }

    /// <summary>
    /// 第 2 层：验证先验位移（hintDy、历史 _lastGoodDy 及 ±1/±2 奇数邻域）。
    /// 仅在多块高置信度一致且通过自周期防伪检验时提前提交，避免对重复卡片误判。
    /// </summary>
    private bool TryPredictedCandidates(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int preferredDirection,
        int? hintDy,
        int maxDy,
        int texturedBlocks,
        int movingCount,
        int usableRight,
        out BlockConsensusResult result)
    {
        result = default;
        Span<int> candidates = stackalloc int[12];
        int candCount = 0;

        static void PushCandidate(Span<int> list, ref int count, int dy, int preferredDir, int maxDy)
        {
            if (count >= list.Length || Math.Abs(dy) < 4 || Math.Abs(dy) > maxDy) return;
            if (preferredDir != 0 && Math.Sign(dy) != preferredDir) return;
            for (int i = 0; i < count; i++)
                if (list[i] == dy) return;
            list[count++] = dy;
        }

        if (hintDy is int hdy && hdy != 0)
        {
            PushCandidate(candidates, ref candCount, hdy, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, hdy - 1, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, hdy + 1, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, hdy - 2, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, hdy + 2, preferredDirection, maxDy);
        }
        if (_lastGoodDy != 0)
        {
            PushCandidate(candidates, ref candCount, _lastGoodDy, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, _lastGoodDy - 1, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, _lastGoodDy + 1, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, _lastGoodDy - 2, preferredDirection, maxDy);
            PushCandidate(candidates, ref candCount, _lastGoodDy + 2, preferredDirection, maxDy);
        }

        if (candCount == 0) return false;

        int probeBudget = Math.Min(movingCount, 32);
        int bestCandDy = 0;
        int bestHits = 0;
        int bestSadSum = int.MaxValue;
        Span<int> matchedProbeBlocks = stackalloc int[12];
        Span<int> curMatched = stackalloc int[12];
        int matchedProbeCount = 0;

        for (int c = 0; c < candCount; c++)
        {
            int dy = candidates[c];
            int hits = 0;
            int checkedInOverlap = 0;
            int colMask = 0, rowMask = 0;
            int sadSum = 0;
            int curMatchedCount = 0;

            for (int k = 0; k < probeBudget; k++)
            {
                int idx = _movingIndices[(int)((long)k * movingCount / probeBudget)];
                int br = idx / _cols;
                int bc = idx - br * _cols;
                GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
                if (y0 + dy < 0 || y1 + dy > _h) continue;
                x1 = Math.Min(x1, usableRight);
                checkedInOverlap++;

                int sad = ComputeBlockSad(previous, current, x0, y0, x1, y1, dy, candidate: true);
                if (sad <= 10 && _blockZeroSad[idx] >= sad + 8)
                {
                    hits++;
                    sadSum += sad;
                    colMask |= 1 << (bc % 31);
                    rowMask |= 1 << (br % 31);
                    if (curMatchedCount < curMatched.Length)
                        curMatched[curMatchedCount++] = idx;
                }
            }

            if (checkedInOverlap < 3) continue;
            int spreadCols = BitOperations.PopCount((uint)colMask);
            int spreadRows = BitOperations.PopCount((uint)rowMask);
            if (hits >= Math.Max(3, checkedInOverlap / 4) && (spreadCols >= 2 || spreadRows >= 2))
            {
                if (hits > bestHits || (hits == bestHits && sadSum < bestSadSum))
                {
                    bestHits = hits;
                    bestSadSum = sadSum;
                    bestCandDy = dy;
                    matchedProbeCount = curMatchedCount;
                    curMatched[..curMatchedCount].CopyTo(matchedProbeBlocks);
                }
            }
        }

        if (bestCandDy == 0 || matchedProbeCount < 3)
            return false;

        // 自周期防伪检验：如果命中的支持块在当前帧垂直方向上大量自重复（如重复卡片/重复列表行），
        // 放弃预测通道，转入第 4 层完整搜索以便通过 secondSad 与周期歧义检测严格裁决。
        int periodicProbeBlocks = 0;
        int selfCheckCount = Math.Min(matchedProbeCount, 8);
        for (int i = 0; i < selfCheckCount; i++)
        {
            int idx = matchedProbeBlocks[i];
            int br = idx / _cols;
            int bc = idx - br * _cols;
            GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
            x1 = Math.Min(x1, usableRight);
            if (HasSelfVerticalRepeat(current, x0, y0, x1, y1, maxDy))
                periodicProbeBlocks++;
        }
        if (periodicProbeBlocks * 3 >= selfCheckCount)
            return false;

        var verified = VerifyConsensusAndSelectSeam(previous, current, bestCandDy, texturedBlocks, usableRight);
        if (!verified.Matched)
            return false;

        result = verified;
        return true;
    }

    private bool HasSelfVerticalRepeat(ReadOnlySpan<byte> frame, int x0, int y0, int x1, int y1, int maxDy)
    {
        int lo = Math.Max(-maxDy, -y0);
        int hi = Math.Min(maxDy, _h - y1);
        for (int dy = lo; dy <= hi; dy++)
        {
            if (Math.Abs(dy) < 12) continue;
            int sad = ComputeBlockSad(frame, frame, x0, y0, x1, y1, dy, candidate: true);
            if (sad <= 12) return true;
        }
        return false;
    }

    private BlockConsensusResult VerifyConsensusAndSelectSeam(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int dy,
        int totalTexturedBlocks,
        int usableRight)
    {
        int lo = Math.Max(0, -dy);
        int hi = Math.Min(_h, _h - dy);
        int overlapSpan = hi - lo;
        if (overlapSpan < Math.Max(16, _h / 8))
            return default;

        int alignedReliableBlocks = 0;
        int overlapTexturedBlocks = 0;
        int dynamicOverlapBlocks = 0;
        int fixedOverlapBlocks = 0;
        int reliableColMask = 0;
        int reliableRowMask = 0;
        int firstGoodY = hi;
        int lastGoodY = lo;

        // 用于检测“中间全宽被纯白/纯色截断”的断裂异常（非局部动态，而是内容缺失）
        int suspiciousBlankOutRows = 0;

        for (int br = 0; br < _rows; br++)
        {
            GetBlockBounds(0, br, out _, out int rowY0, out _, out int rowY1);
            bool rowInOverlap = rowY0 >= lo && rowY1 <= hi;
            int rowAlignedOk = 0;
            int rowBlankedOut = 0;
            int rowChecked = 0;

            for (int bc = 0; bc < _cols; bc++)
            {
                int idx = br * _cols + bc;
                GetBlockBounds(bc, br, out int x0, out int y0, out int x1, out int y1);
                if (x0 >= usableRight) continue;
                x1 = Math.Min(x1, usableRight);

                if (!rowInOverlap)
                {
                    _alignedResidual[idx] = -1;
                    continue;
                }

                int alignedSad = ComputeBlockSad(previous, current, x0, y0, x1, y1, dy);
                _alignedResidual[idx] = alignedSad;

                int prevTex = ComputeBlockTexture(previous, x0, y0 + dy, x1, y1 + dy);
                int curTex = _blockTextureScore[idx];
                int zeroSad = _blockZeroSad[idx];

                // 固定悬浮区域（导航栏/顶底栏/侧边栏）：同位置静止、对齐位移反而差
                if (curTex >= 10 && zeroSad <= 4 && alignedSad > 14)
                {
                    SetFixedHeat(idx, (byte)Math.Min(4, _fixedHeat[idx] + 1));
                    _kinds[idx] = BlockRegionKind.Fixed;
                    fixedOverlapBlocks++;
                    continue;
                }

                if (curTex < 10 && prevTex < 10)
                {
                    _kinds[idx] = BlockRegionKind.LowInfo;
                    continue;
                }

                rowChecked++;
                overlapTexturedBlocks++;

                // 必须真实发生了画面位移（或具备明确对齐证据）才算可靠静态对齐块
                if (alignedSad <= 12 && (zeroSad > 6 || curTex >= 14))
                {
                    alignedReliableBlocks++;
                    rowAlignedOk++;
                    reliableColMask |= 1 << (bc % 31);
                    reliableRowMask |= 1 << (br % 31);
                    firstGoodY = Math.Min(firstGoodY, y0);
                    lastGoodY = Math.Max(lastGoodY, y1);
                    if (_dynamicHeat[idx] > 0) SetDynamicHeat(idx, (byte)(_dynamicHeat[idx] - 1));
                    _kinds[idx] = BlockRegionKind.Stable;
                }
                else
                {
                    // 检查是否为“原帧有文字、新帧凭空变纯色空白”的内容断裂（区别于有纹理的 GIF/视频动态）
                    if (prevTex >= 14 && curTex < 5)
                        rowBlankedOut++;

                    dynamicOverlapBlocks++;
                    SetDynamicHeat(idx, (byte)Math.Min(6, _dynamicHeat[idx] + 2));
                    _kinds[idx] = BlockRegionKind.Dynamic;
                }
            }

            // 仅在重叠中部（非顶底边缘 chrome）检测全宽空白断裂
            if (rowInOverlap && rowChecked >= Math.Max(2, _cols - 1) &&
                rowAlignedOk == 0 && rowBlankedOut >= rowChecked * 3 / 4 &&
                rowY0 > lo + overlapSpan / 5 && rowY1 < hi - overlapSpan / 5)
            {
                suspiciousBlankOutRows++;
            }
        }

        if (suspiciousBlankOutRows > 0)
            return default;

        if (overlapTexturedBlocks == 0)
            return default;

        double reliableRatio = (double)alignedReliableBlocks / overlapTexturedBlocks;
        int spreadCols = BitOperations.PopCount((uint)reliableColMask);
        int spreadRows = BitOperations.PopCount((uint)reliableRowMask);

        // 允许高达 70% 动态内容（即 ≥25% 可靠静态块），但要求至少 3 块且空间分散，防止单块误判。
        int minReliable = Math.Max(2, Math.Min(3, overlapTexturedBlocks));
        if (alignedReliableBlocks < minReliable || reliableRatio < 0.22 || (spreadCols < 2 && spreadRows < 2))
            return default;

        // 二次行级防全宽纯白断裂检验（针对高度小于一个分块的横条断裂，如 18px 空白带）
        int interiorLo = Math.Max(lo, firstGoodY) + Math.Max(8, (lastGoodY - firstGoodY) / 6);
        int interiorHi = Math.Min(hi, lastGoodY) - Math.Max(8, (lastGoodY - firstGoodY) / 6);
        if (interiorHi > interiorLo && HasFullWidthBlankBreak(previous, current, dy, interiorLo, interiorHi, usableRight))
            return default;

        // 在可靠重叠范围内优选避开动态分块与文字笔画的最佳接缝
        int seamLo = Math.Max(lo + 4, firstGoodY);
        int seamHi = Math.Min(hi - 4, lastGoodY);
        if (seamHi <= seamLo) { seamLo = lo; seamHi = hi; }

        int seam = SelectBestSeam(previous, current, dy, seamLo, seamHi, usableRight);
        double confidence = Math.Clamp(0.45 + 0.50 * reliableRatio + 0.05 * Math.Min(1.0, alignedReliableBlocks / 12.0), 0.0, 0.99);

        return new BlockConsensusResult(
            Matched: true,
            IsLocalDynamicOnly: false,
            Dy: dy,
            OverlapStart: seamLo,
            OverlapEnd: seamHi,
            Seam: seam,
            Confidence: confidence,
            ReliableStaticRatio: reliableRatio,
            SupportBlocks: alignedReliableBlocks,
            TotalTexturedBlocks: totalTexturedBlocks);
    }

    private bool HasFullWidthBlankBreak(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int dy,
        int yStart,
        int yEnd,
        int usableRight)
    {
        int step = Math.Max(1, usableRight / 96);
        int run = 0;
        int limit = Math.Max(6, _h / 20);
        int rowStrideBytes = _w * 4;
        int dyBytes = dy * rowStrideBytes;
        ref byte curRef = ref MemoryMarshal.GetReference(current);
        ref byte prevRef = ref MemoryMarshal.GetReference(previous);

        for (int y = yStart; y < yEnd; y++)
        {
            int curEdges = 0, prevEdges = 0, highDiff = 0, samples = 0;
            int rowBase = y * rowStrideBytes;
            for (int x = 2; x < usableRight - 2; x += step)
            {
                int i = rowBase + x * 4;
                int j = i + dyBytes;
                int ce = Math.Abs(Unsafe.Add(ref curRef, i + 4) - Unsafe.Add(ref curRef, i - 4))
                       + Math.Abs(Unsafe.Add(ref curRef, i + 5) - Unsafe.Add(ref curRef, i - 3))
                       + Math.Abs(Unsafe.Add(ref curRef, i + 6) - Unsafe.Add(ref curRef, i - 2));
                int pe = Math.Abs(Unsafe.Add(ref prevRef, j + 4) - Unsafe.Add(ref prevRef, j - 4))
                       + Math.Abs(Unsafe.Add(ref prevRef, j + 5) - Unsafe.Add(ref prevRef, j - 3))
                       + Math.Abs(Unsafe.Add(ref prevRef, j + 6) - Unsafe.Add(ref prevRef, j - 2));
                int diff = Math.Abs(Unsafe.Add(ref curRef, i) - Unsafe.Add(ref prevRef, j))
                         + Math.Abs(Unsafe.Add(ref curRef, i + 1) - Unsafe.Add(ref prevRef, j + 1))
                         + Math.Abs(Unsafe.Add(ref curRef, i + 2) - Unsafe.Add(ref prevRef, j + 2));
                if (ce > 30) curEdges++;
                if (pe > 30) prevEdges++;
                if (diff > 45) highDiff++;
                samples++;
            }

            // 原帧整行都有清晰文字边缘，新帧整行全宽完全变成无边缘空白且高残差
            if (samples > 0 && curEdges == 0 && prevEdges * 4 >= samples && highDiff * 3 >= samples)
            {
                if (++run >= limit) return true;
            }
            else
            {
                run = 0;
            }
        }
        return false;
    }

    /// <summary>
    /// 动态感知接缝优选：优先段落空白/静态背景/卡片空隙，强烈避开动态分块与固定悬浮栏。
    /// </summary>
    private int SelectBestSeam(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int dy,
        int seamLo,
        int seamHi,
        int usableRight)
    {
        int middle = (seamLo + seamHi) / 2;
        int step = Math.Max(1, usableRight / 160);
        int bestY = middle;
        long bestCost = long.MaxValue;
        int rowStrideBytes = _w * 4;
        int dyBytes = dy * rowStrideBytes;
        ref byte curRef = ref MemoryMarshal.GetReference(current);
        ref byte prevRef = ref MemoryMarshal.GetReference(previous);

        for (int y = seamLo; y < seamHi; y++)
        {
            int br = Math.Min(_rows - 1, y / _blockSize);
            long dynamicPenalty = 0;
            int brBase = br * _cols;
            for (int bc = 0; bc < _cols; bc++)
            {
                var kind = _kinds[brBase + bc];
                if (kind == BlockRegionKind.Dynamic)
                    dynamicPenalty += 4000;
                else if (kind == BlockRegionKind.Fixed)
                    dynamicPenalty += 2500;
            }

            long diffSum = 0;
            long edgeSum = 0;
            int rowBase = y * rowStrideBytes;
            for (int x = 2; x < usableRight - 2; x += step)
            {
                int i = rowBase + x * 4;
                int j = i + dyBytes;
                int d = Math.Abs(Unsafe.Add(ref curRef, i) - Unsafe.Add(ref prevRef, j))
                      + Math.Abs(Unsafe.Add(ref curRef, i + 1) - Unsafe.Add(ref prevRef, j + 1))
                      + Math.Abs(Unsafe.Add(ref curRef, i + 2) - Unsafe.Add(ref prevRef, j + 2));
                diffSum += Math.Min(d, 180);

                int hEdge = Math.Abs(Unsafe.Add(ref curRef, i + 4) - Unsafe.Add(ref curRef, i - 4))
                          + Math.Abs(Unsafe.Add(ref curRef, i + 5) - Unsafe.Add(ref curRef, i - 3))
                          + Math.Abs(Unsafe.Add(ref curRef, i + 6) - Unsafe.Add(ref curRef, i - 2));
                if (hEdge > 36) edgeSum++;
            }

            long cost = dynamicPenalty + diffSum * 4 + edgeSum * 18 + Math.Abs(y - middle) * 2;
            if (cost < bestCost)
            {
                bestCost = cost;
                bestY = y;
            }
        }

        return bestY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void GetBlockBounds(int bc, int br, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = bc * _blockSize;
        y0 = br * _blockSize;
        x1 = bc == _cols - 1 ? _w : x0 + _blockSize;
        y1 = br == _rows - 1 ? _h : y0 + _blockSize;
    }

    private int ComputeBlockTexture(ReadOnlySpan<byte> frame, int x0, int y0, int x1, int y1)
    {
        int step = _blockSize >= 48 ? 3 : 2;
        int edges = 0;
        int samples = 0;
        int maxY = Math.Min(_h - 2, y1 - 1);
        int maxX = Math.Min(_w - 2, x1 - 1);
        int startY = Math.Max(1, y0);
        int startX = Math.Max(1, x0);
        int rowStrideBytes = _w * 4;
        int stepBytes = step * 4;
        ref byte fRef = ref MemoryMarshal.GetReference(frame);

        for (int y = startY; y < maxY; y += step)
        {
            int rowBase = y * rowStrideBytes;
            int endOff = rowBase + maxX * 4;
            for (int i = rowBase + startX * 4; i < endOff; i += stepBytes)
            {
                byte f0 = Unsafe.Add(ref fRef, i);
                byte f1 = Unsafe.Add(ref fRef, i + 1);
                byte f2 = Unsafe.Add(ref fRef, i + 2);
                int rx = i + 4;
                int gx = Math.Abs(Unsafe.Add(ref fRef, rx) - f0)
                       + Math.Abs(Unsafe.Add(ref fRef, rx + 1) - f1)
                       + Math.Abs(Unsafe.Add(ref fRef, rx + 2) - f2);
                if (gx > 36)
                {
                    edges++;
                    samples++;
                    continue;
                }
                int by = i + rowStrideBytes;
                int gy = Math.Abs(Unsafe.Add(ref fRef, by) - f0)
                       + Math.Abs(Unsafe.Add(ref fRef, by + 1) - f1)
                       + Math.Abs(Unsafe.Add(ref fRef, by + 2) - f2);
                if (gy > 36) edges++;
                samples++;
            }
        }

        if (samples == 0) return 0;
        return edges * 100 / samples;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputeBlockSad(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int x0, int y0, int x1, int y1, int dy, bool candidate = false)
    {
        int step = _blockSize >= 48 ? 3 : 2;
        return Vector128.IsHardwareAccelerated
            ? ComputeBlockSadSimd(previous, current, _w, _h, x0, y0, x1, y1, dy, step, candidate)
            : ComputeBlockSadScalar(previous, current, _w, _h, x0, y0, x1, y1, dy, step, candidate);
    }

    /// <summary>SIMD 加速 SAD（支持任意 step=1/2/3 与提前退出，数学上与标量路径逐位完全一致）。</summary>
    internal static int ComputeBlockSadSimd(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int width,
        int height,
        int x0,
        int y0,
        int x1,
        int y1,
        int dy,
        int step,
        bool candidate)
    {
        long cutoff = candidate
            ? 22L * ((x1 - x0 + step - 1) / step) * ((y1 - y0 + step - 1) / step)
            : long.MaxValue;
        long sum = 0;
        int count = 0;

        int rowStrideBytes = width * 4;
        int stepBytes = step * 4;
        int stepBytes2 = stepBytes * 2;
        int stepBytes3 = stepBytes * 3;
        int stepBytes4 = stepBytes * 4;
        int xStartBytes = x0 * 4;
        int xEndBytes = x1 * 4;
        int xVecLimit = xEndBytes - stepBytes3;

        ref byte curRef = ref MemoryMarshal.GetReference(current);
        ref byte prevRef = ref MemoryMarshal.GetReference(previous);
        var bgrMask = Vector128.Create(0x00FFFFFFu);
        var lowByteMask = Vector128.Create(0x000000FFu);

        for (int y = y0; y < y1; y += step)
        {
            int py = y + dy;
            if ((uint)py >= (uint)height) continue;
            int curRowBase = y * rowStrideBytes;
            int prevRowBase = py * rowStrideBytes;

            int xOff = xStartBytes;
            for (; xOff < xVecLimit; xOff += stepBytes4)
            {
                int ci = curRowBase + xOff;
                int pi = prevRowBase + xOff;

                var vc = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref curRef, ci)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref curRef, ci + stepBytes)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref curRef, ci + stepBytes2)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref curRef, ci + stepBytes3))).AsByte();

                var vp = Vector128.Create(
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref prevRef, pi)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref prevRef, pi + stepBytes)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref prevRef, pi + stepBytes2)),
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref prevRef, pi + stepBytes3))).AsByte();

                var absDiff = Vector128.Subtract(Vector128.Max(vc, vp), Vector128.Min(vc, vp));
                var masked = Vector128.BitwiseAnd(absDiff.AsUInt32(), bgrMask).AsByte();
                var t1 = Vector128.Max(masked, Vector128.ShiftRightLogical(masked.AsUInt32(), 8).AsByte());
                var t2 = Vector128.Max(t1, Vector128.ShiftRightLogical(masked.AsUInt32(), 16).AsByte());
                var maxPerPixel = Vector128.BitwiseAnd(t2.AsUInt32(), lowByteMask);

                sum += Vector128.Sum(maxPerPixel);
                count += 4;
            }

            for (; xOff < xEndBytes; xOff += stepBytes)
            {
                int ci = curRowBase + xOff;
                int pi = prevRowBase + xOff;
                int d = Math.Max(
                    Math.Abs(Unsafe.Add(ref curRef, ci + 1) - Unsafe.Add(ref prevRef, pi + 1)),
                    Math.Max(
                        Math.Abs(Unsafe.Add(ref curRef, ci) - Unsafe.Add(ref prevRef, pi)),
                        Math.Abs(Unsafe.Add(ref curRef, ci + 2) - Unsafe.Add(ref prevRef, pi + 2))));
                sum += d;
                count++;
            }

            if (sum >= cutoff) return 22;
        }

        return count == 0 ? 255 : (int)(sum / count);
    }

    /// <summary>标量兼容 SAD 实现（硬件不支持 SIMD 时自动回退，并与 SIMD 结果逐位一致）。</summary>
    internal static int ComputeBlockSadScalar(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int width,
        int height,
        int x0,
        int y0,
        int x1,
        int y1,
        int dy,
        int step,
        bool candidate)
    {
        long cutoff = candidate
            ? 22L * ((x1 - x0 + step - 1) / step) * ((y1 - y0 + step - 1) / step)
            : long.MaxValue;
        long sum = 0;
        int count = 0;

        int rowStrideBytes = width * 4;
        int stepBytes = step * 4;
        int xStartBytes = x0 * 4;
        int xEndBytes = x1 * 4;
        ref byte curRef = ref MemoryMarshal.GetReference(current);
        ref byte prevRef = ref MemoryMarshal.GetReference(previous);

        for (int y = y0; y < y1; y += step)
        {
            int py = y + dy;
            if ((uint)py >= (uint)height) continue;
            int curRowBase = y * rowStrideBytes;
            int prevRowBase = py * rowStrideBytes;
            for (int xOff = xStartBytes; xOff < xEndBytes; xOff += stepBytes)
            {
                int ci = curRowBase + xOff;
                int pi = prevRowBase + xOff;
                int d = Math.Max(
                    Math.Abs(Unsafe.Add(ref curRef, ci + 1) - Unsafe.Add(ref prevRef, pi + 1)),
                    Math.Max(
                        Math.Abs(Unsafe.Add(ref curRef, ci) - Unsafe.Add(ref prevRef, pi)),
                        Math.Abs(Unsafe.Add(ref curRef, ci + 2) - Unsafe.Add(ref prevRef, pi + 2))));
                sum += d;
                count++;
            }
            if (sum >= cutoff) return 22;
        }

        return count == 0 ? 255 : (int)(sum / count);
    }
}
