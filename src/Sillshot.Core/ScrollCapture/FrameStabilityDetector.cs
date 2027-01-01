namespace Sillshot.Core.ScrollCapture;

/// <summary>画面稳定检测单步观察结果。</summary>
public enum StabilitySampleState
{
    /// <summary>刚发完滚动指令，尚在等待目标程序开始响应运动。</summary>
    WaitingForMotion,
    /// <summary>确认画面正在整体滚动中。</summary>
    Moving,
    /// <summary>整体运动已趋于静止，正等待连续稳定确认（或平滑滚动尾段收束）。</summary>
    Settling,
    /// <summary>画面已进入可提交的稳定状态（允许局部光标/GIF/数字继续轻微变动）。</summary>
    Settled,
    /// <summary>等待超时（例如整屏持续播放全动态视频或卡顿）。</summary>
    TimedOut,
}

/// <summary>单次分块稳定性评估输出。</summary>
public readonly record struct StabilityObservation(
    StabilitySampleState State,
    bool MotionDetected,
    double ChangedBlockRatio,
    double ChangedTexturedRatio,
    int MotionStartMs,
    int ElapsedMs);

/// <summary>
/// 轻量级分区采样画面稳定检测器。
///
/// 特点：
/// 1. 仅复用每块 2 个整型特征（均值亮度 + 边缘强度），绝不复制完整位图；
/// 2. 区分「整体滚动（大量分块同步变化）」与「局部动态（光标闪烁、GIF、数字刷新等少数分块变化）」；
/// 3. 发送滚动指令后遵循「等运动开始 → 追踪运动中 → 检测收束稳定」流程，
///    避免目标程序延迟响应时误把尚未开始的画面当成已稳定到底；
/// 4. 不要求整张图逐像素 100% 静止，允许携带局部动态内容的页面迅速稳定并提交。
/// </summary>
public sealed class FrameStabilityDetector
{
    private readonly int _w;
    private readonly int _h;
    private readonly int _cols;
    private readonly int _rows;
    private readonly int _blockCount;

    // 复用轻量分块签名缓冲区（典型 8x6 = 48 块 → 仅 ~576 字节，零大内存分配）。
    private readonly int[] _prevLuma;
    private readonly int[] _prevEdge;
    private readonly int[] _currLuma;
    private readonly int[] _currEdge;
    private readonly int[] _refLuma;
    private readonly int[] _refEdge;
    private readonly byte[] _localDynamicHeat;

    private bool _hasBaseline;
    private bool _motionStarted;
    private int _motionStartMs;
    private int _quietStreak;
    private int _localDynamicStreak;
    private int _motionStartWaitMs = 175;
    private int _settleFloorMs = 55;
    private int _settleTimeoutMs = 900;
    private int _requiredQuietStreak = 2;

    public bool MotionDetected => _motionStarted;
    public int MotionStartElapsedMs => _motionStartMs;

    public FrameStabilityDetector(int width, int height)
    {
        if (width < 8 || height < 16)
            throw new ArgumentOutOfRangeException(nameof(width));

        _w = width;
        _h = height;
        _cols = Math.Clamp(width / 64, 4, 10);
        _rows = Math.Clamp(height / 64, 4, 8);
        _blockCount = _cols * _rows;

        _prevLuma = new int[_blockCount];
        _prevEdge = new int[_blockCount];
        _currLuma = new int[_blockCount];
        _currEdge = new int[_blockCount];
        _refLuma = new int[_blockCount];
        _refEdge = new int[_blockCount];
        _localDynamicHeat = new byte[_blockCount];
    }

    /// <summary>开始新一轮滚动后的稳定监测，注入本轮动态等待预算与滚动前参考帧。</summary>
    public void BeginRound(
        ReadOnlySpan<byte> baselineFrame,
        int motionStartWaitMs,
        int settleFloorMs,
        int settleTimeoutMs,
        int requiredQuietStreak = 2)
    {
        _motionStartWaitMs = Math.Max(40, motionStartWaitMs);
        _settleFloorMs = Math.Max(20, settleFloorMs);
        _settleTimeoutMs = Math.Max(_motionStartWaitMs + 80, settleTimeoutMs);
        _requiredQuietStreak = Math.Clamp(requiredQuietStreak, 1, 5);
        _motionStarted = false;
        _motionStartMs = 0;
        _quietStreak = 0;
        _localDynamicStreak = 0;

        ExtractSignature(baselineFrame, _refLuma, _refEdge);
        Array.Copy(_refLuma, _prevLuma, _blockCount);
        Array.Copy(_refEdge, _prevEdge, _blockCount);
        _hasBaseline = true;
    }

    /// <summary>清空局部动态热度（新会话时调用）。</summary>
    public void ResetHistory()
    {
        Array.Clear(_localDynamicHeat);
        _hasBaseline = false;
    }

    /// <summary>喂入一帧新采样并评估当前稳定状态（不复制原始位图）。</summary>
    public StabilityObservation Observe(ReadOnlySpan<byte> frame, int elapsedMs)
    {
        if (!_hasBaseline)
        {
            BeginRound(frame, _motionStartWaitMs, _settleFloorMs, _settleTimeoutMs, _requiredQuietStreak);
            return new StabilityObservation(StabilitySampleState.WaitingForMotion, false, 0, 0, 0, elapsedMs);
        }

        ExtractSignature(frame, _currLuma, _currEdge);

        // 1. 计算相对上一采样帧的分块变化（判断当前是否还在动）
        int changedStepBlocks = 0;
        int changedStepNonDynamic = 0;
        int nonDynamicTotal = 0;
        int changedVsRefBlocks = 0;

        for (int i = 0; i < _blockCount; i++)
        {
            int dLumaStep = Math.Abs(_currLuma[i] - _prevLuma[i]);
            int dEdgeStep = Math.Abs(_currEdge[i] - _prevEdge[i]);
            bool stepChanged = dLumaStep > 3 || dEdgeStep > 4;

            int dLumaRef = Math.Abs(_currLuma[i] - _refLuma[i]);
            int dEdgeRef = Math.Abs(_currEdge[i] - _refEdge[i]);
            bool refChanged = dLumaRef > 4 || dEdgeRef > 5;

            if (stepChanged) changedStepBlocks++;
            if (refChanged) changedVsRefBlocks++;

            if (_localDynamicHeat[i] < 3)
            {
                nonDynamicTotal++;
                if (stepChanged) changedStepNonDynamic++;
            }
        }

        double changedRatio = (double)changedStepBlocks / _blockCount;
        double nonDynChangedRatio = nonDynamicTotal > 0 ? (double)changedStepNonDynamic / nonDynamicTotal : changedRatio;
        double vsRefRatio = (double)changedVsRefBlocks / _blockCount;

        // 2. 更新「是否已经开始整体滚动」判定
        // 若超过 22% 分块相对滚动前参考帧发生变化，视为页面确实开始滚动（排除单块闪烁光标/局部头像动画）。
        if (!_motionStarted && vsRefRatio >= 0.22)
        {
            _motionStarted = true;
            _motionStartMs = elapsedMs;
        }

        // 3. 区分「整体滚动中」vs「仅局部动态变化」vs「已稳定」
        bool frameQuiet = changedStepBlocks == 0;
        bool onlyLocalDynamic = !frameQuiet && nonDynChangedRatio <= 0.14 && changedRatio <= 0.35;

        if (frameQuiet)
        {
            _quietStreak++;
            _localDynamicStreak = 0;
            // 静止帧缓慢衰减局部动态热度
            for (int i = 0; i < _blockCount; i++)
                if (_localDynamicHeat[i] > 0) _localDynamicHeat[i]--;
        }
        else if (onlyLocalDynamic)
        {
            // 少数局部块在动（例如 GIF、时间数字、闪烁光标），绝大多数块已稳住：
            // 提升这几个变动块的局部动态热度，允许按稍高连续确认次数认定稳定。
            _localDynamicStreak++;
            _quietStreak = 0;
            for (int i = 0; i < _blockCount; i++)
            {
                int dL = Math.Abs(_currLuma[i] - _prevLuma[i]);
                int dE = Math.Abs(_currEdge[i] - _prevEdge[i]);
                if (dL > 3 || dE > 4)
                    _localDynamicHeat[i] = (byte)Math.Min(5, _localDynamicHeat[i] + 1);
                else if (_localDynamicHeat[i] > 0)
                    _localDynamicHeat[i]--;
            }
        }
        else
        {
            // 大面积整体滚动进行中：重置静止计数
            _quietStreak = 0;
            _localDynamicStreak = 0;
            if (!_motionStarted)
            {
                _motionStarted = true;
                _motionStartMs = elapsedMs;
            }
        }

        // 滚动更新 prev 签名缓冲（零分配拷贝）
        Array.Copy(_currLuma, _prevLuma, _blockCount);
        Array.Copy(_currEdge, _prevEdge, _blockCount);

        // 4. 决策当前状态
        if (!_motionStarted)
        {
            // 尚未观察到整体运动：等待足够启动时间，防止目标程序刚准备响应就被误判已到底。
            if (elapsedMs >= _motionStartWaitMs && (_quietStreak >= _requiredQuietStreak || _localDynamicStreak >= _requiredQuietStreak + 1))
                return new StabilityObservation(StabilitySampleState.Settled, false, changedRatio, nonDynChangedRatio, 0, elapsedMs);

            if (elapsedMs >= _settleTimeoutMs)
                return new StabilityObservation(StabilitySampleState.TimedOut, false, changedRatio, nonDynChangedRatio, 0, elapsedMs);

            return new StabilityObservation(StabilitySampleState.WaitingForMotion, false, changedRatio, nonDynChangedRatio, 0, elapsedMs);
        }

        // 已确认发生过滚动：检测是否完成收尾
        int sinceMotionStart = elapsedMs - _motionStartMs;
        if (_quietStreak >= _requiredQuietStreak && sinceMotionStart >= _settleFloorMs)
            return new StabilityObservation(StabilitySampleState.Settled, true, changedRatio, nonDynChangedRatio, _motionStartMs, elapsedMs);

        if (_localDynamicStreak >= _requiredQuietStreak + 1 && sinceMotionStart >= Math.Max(_settleFloorMs, 90))
            return new StabilityObservation(StabilitySampleState.Settled, true, changedRatio, nonDynChangedRatio, _motionStartMs, elapsedMs);

        if (elapsedMs >= _settleTimeoutMs)
            return new StabilityObservation(StabilitySampleState.TimedOut, true, changedRatio, nonDynChangedRatio, _motionStartMs, elapsedMs);

        var state = (_quietStreak > 0 || _localDynamicStreak > 0)
            ? StabilitySampleState.Settling
            : StabilitySampleState.Moving;
        return new StabilityObservation(state, true, changedRatio, nonDynChangedRatio, _motionStartMs, elapsedMs);
    }

    private void ExtractSignature(ReadOnlySpan<byte> frame, int[] lumaOut, int[] edgeOut)
    {
        if (frame.Length < _w * _h * 4) return;
        int usableW = _w - Math.Min(14, _w / 24);
        int cellW = Math.Max(4, usableW / _cols);
        int cellH = Math.Max(4, _h / _rows);
        int stepX = Math.Max(2, cellW / 8);
        int stepY = Math.Max(2, cellH / 8);

        for (int r = 0; r < _rows; r++)
        {
            int y0 = r * cellH;
            int y1 = r == _rows - 1 ? _h - 1 : Math.Min(_h - 1, y0 + cellH);
            for (int c = 0; c < _cols; c++)
            {
                int x0 = c * cellW;
                int x1 = c == _cols - 1 ? usableW - 1 : Math.Min(usableW - 1, x0 + cellW);
                long lumaSum = 0;
                long edgeSum = 0;
                int samples = 0;

                for (int y = y0; y < y1; y += stepY)
                {
                    int rowBase = y * _w;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        int i = (rowBase + x) * 4;
                        int lum = (frame[i] + (frame[i + 1] << 1) + frame[i + 2]) >> 2;
                        lumaSum += lum;

                        int j = i + 4;
                        int lumR = (frame[j] + (frame[j + 1] << 1) + frame[j + 2]) >> 2;
                        edgeSum += Math.Abs(lumR - lum);
                        samples++;
                    }
                }

                int idx = r * _cols + c;
                lumaOut[idx] = samples > 0 ? (int)(lumaSum / samples) : 0;
                edgeOut[idx] = samples > 0 ? (int)(edgeSum / samples) : 0;
            }
        }
    }
}
