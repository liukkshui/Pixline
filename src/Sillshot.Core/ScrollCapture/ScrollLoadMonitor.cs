namespace Sillshot.Core.ScrollCapture;

/// <summary>轻薄本/低功耗设备自适应负载档位。</summary>
public enum ScrollLoadLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3,
}

/// <summary>单次性能采样指标。</summary>
public readonly record struct ScrollLoadSample(
    double MatchMs,
    double GrabMs,
    double PreviewMs,
    int QueueDepth,
    long CanvasBytes);

/// <summary>负载调度器输出的轻量级运行策略（不降低截图画质，不修改系统电源或优先级）。</summary>
public readonly record struct ScrollLoadPolicy(
    ScrollLoadLevel Level,
    int PreviewIntervalMs,
    int MaxPendingQueue,
    int ExtraInterStepDelayMs,
    bool ShouldPauseAuto);

/// <summary>
/// 长截图自适应性能调度器（纯逻辑，可单测）。
/// 通过滑动窗口监测最近匹配/抓帧/预览耗时、队列深度与画布内存占用，
/// 使用升降级迟滞平滑切换负载档位，优先保障拼接准确性与 UI 流畅度。
/// </summary>
public sealed class ScrollLoadMonitor
{
    private const int WindowSize = 6;
    private const long MediumCanvasBytes = 120L * 1024 * 1024;
    private const long HighCanvasBytes = 220L * 1024 * 1024;
    private const long CriticalCanvasBytes = 340L * 1024 * 1024;

    private readonly double[] _matchWindow = new double[WindowSize];
    private readonly double[] _grabWindow = new double[WindowSize];
    private readonly double[] _previewWindow = new double[WindowSize];
    private int _matchIdx, _matchCount;
    private int _grabIdx, _grabCount;
    private int _previewIdx, _previewCount;
    private int _lastQueueDepth;
    private long _lastCanvasBytes;

    private ScrollLoadLevel _level = ScrollLoadLevel.Low;
    private int _upStreak;
    private int _downStreak;

    public ScrollLoadLevel CurrentLevel => _level;
    public double AverageMatchMs => Average(_matchWindow, _matchCount);
    public double AverageGrabMs => Average(_grabWindow, _grabCount);
    public double AveragePreviewMs => Average(_previewWindow, _previewCount);

    public ScrollLoadPolicy CurrentPolicy => PolicyFor(_level);

    public void Reset()
    {
        Array.Clear(_matchWindow);
        Array.Clear(_grabWindow);
        Array.Clear(_previewWindow);
        _matchIdx = _matchCount = 0;
        _grabIdx = _grabCount = 0;
        _previewIdx = _previewCount = 0;
        _lastQueueDepth = 0;
        _lastCanvasBytes = 0;
        _level = ScrollLoadLevel.Low;
        _upStreak = 0;
        _downStreak = 0;
    }

    // 由用户明确重新启动时允许一次保守试跑，避免旧的耗时样本造成永久暂停。
    // 实际画布仍超预算时不放行。
    public void PrepareAutoRestart()
    {
        if (_level != ScrollLoadLevel.Critical || _lastCanvasBytes >= CriticalCanvasBytes) return;
        _matchIdx = _matchCount = 0;
        _lastQueueDepth = 0;
        _level = ScrollLoadLevel.High;
        _upStreak = _downStreak = 0;
    }

    public ScrollLoadPolicy RecordMatch(double matchMs, int queueDepth, long canvasBytes)
    {
        Push(_matchWindow, ref _matchIdx, ref _matchCount, Math.Max(0, matchMs));
        _lastQueueDepth = Math.Max(0, queueDepth);
        _lastCanvasBytes = Math.Max(0, canvasBytes);
        return Evaluate();
    }

    public ScrollLoadPolicy RecordGrab(double grabMs, int queueDepth, long canvasBytes)
    {
        Push(_grabWindow, ref _grabIdx, ref _grabCount, Math.Max(0, grabMs));
        _lastQueueDepth = Math.Max(0, queueDepth);
        _lastCanvasBytes = Math.Max(0, canvasBytes);
        return Evaluate();
    }

    public ScrollLoadPolicy RecordPreview(double previewMs, long canvasBytes)
    {
        Push(_previewWindow, ref _previewIdx, ref _previewCount, Math.Max(0, previewMs));
        _lastCanvasBytes = Math.Max(0, canvasBytes);
        return Evaluate();
    }

    public ScrollLoadPolicy RecordSample(ScrollLoadSample sample)
    {
        if (sample.MatchMs >= 0) Push(_matchWindow, ref _matchIdx, ref _matchCount, sample.MatchMs);
        if (sample.GrabMs >= 0) Push(_grabWindow, ref _grabIdx, ref _grabCount, sample.GrabMs);
        if (sample.PreviewMs >= 0) Push(_previewWindow, ref _previewIdx, ref _previewCount, sample.PreviewMs);
        _lastQueueDepth = Math.Max(0, sample.QueueDepth);
        _lastCanvasBytes = Math.Max(0, sample.CanvasBytes);
        return Evaluate();
    }

    private ScrollLoadPolicy Evaluate()
    {
        double avgMatch = AverageMatchMs;
        double avgGrab = AverageGrabMs;
        double avgPreview = AveragePreviewMs;

        ScrollLoadLevel raw = ScrollLoadLevel.Low;
        if (_lastCanvasBytes >= CriticalCanvasBytes ||
            (avgMatch >= 180 && _lastQueueDepth >= 2) ||
            avgMatch >= 260)
        {
            raw = ScrollLoadLevel.Critical;
        }
        else if (_lastCanvasBytes >= HighCanvasBytes ||
                 avgMatch >= 90 ||
                 avgGrab >= 75 ||
                 avgPreview >= 45 ||
                 _lastQueueDepth >= 3)
        {
            raw = ScrollLoadLevel.High;
        }
        else if (_lastCanvasBytes >= MediumCanvasBytes ||
                 avgMatch >= 40 ||
                 avgGrab >= 35 ||
                 avgPreview >= 18 ||
                 _lastQueueDepth >= 2)
        {
            raw = ScrollLoadLevel.Medium;
        }

        // 平滑升降级迟滞：升级需连续 2 次（内存临界硬阈值立即升一档），降级需连续 3 次
        if (_lastCanvasBytes >= CriticalCanvasBytes)
        {
            _level = ScrollLoadLevel.Critical;
            _upStreak = _downStreak = 0;
            return PolicyFor(_level);
        }
        if (raw > _level)
        {
            _downStreak = 0;
            if (++_upStreak >= 2)
            {
                _level = (ScrollLoadLevel)((int)_level + 1);
                _upStreak = 0;
            }
        }
        else if (raw < _level)
        {
            _upStreak = 0;
            if (++_downStreak >= 3)
            {
                _level = (ScrollLoadLevel)((int)_level - 1);
                _downStreak = 0;
            }
        }
        else
        {
            _upStreak = 0;
            _downStreak = 0;
        }

        return PolicyFor(_level);
    }

    private static ScrollLoadPolicy PolicyFor(ScrollLoadLevel level) => level switch
    {
        ScrollLoadLevel.Low => new(ScrollLoadLevel.Low, PreviewIntervalMs: 65, MaxPendingQueue: 2, ExtraInterStepDelayMs: 0, ShouldPauseAuto: false),
        ScrollLoadLevel.Medium => new(ScrollLoadLevel.Medium, PreviewIntervalMs: 110, MaxPendingQueue: 2, ExtraInterStepDelayMs: 15, ShouldPauseAuto: false),
        ScrollLoadLevel.High => new(ScrollLoadLevel.High, PreviewIntervalMs: 180, MaxPendingQueue: 1, ExtraInterStepDelayMs: 45, ShouldPauseAuto: false),
        _ => new(ScrollLoadLevel.Critical, PreviewIntervalMs: 260, MaxPendingQueue: 1, ExtraInterStepDelayMs: 90, ShouldPauseAuto: true),
    };

    private static void Push(double[] ring, ref int index, ref int count, double value)
    {
        ring[index] = value;
        index = (index + 1) % ring.Length;
        if (count < ring.Length) count++;
    }

    private static double Average(double[] ring, int count)
    {
        if (count == 0) return 0;
        double sum = 0;
        for (int i = 0; i < count; i++) sum += ring[i];
        return sum / count;
    }
}
