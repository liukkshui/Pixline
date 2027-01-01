using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.ScrollCapture;

/// <summary>单次拼接的扩展诊断信息（供自适应滚动控制器与恢复策略决策）。</summary>
public readonly record struct ScrollStitchDiagnostics(
    double Confidence,
    double ReliableStaticRatio,
    bool IsRevisit,
    bool IsLocalDynamicOnly,
    bool UsedBlockConsensus);

/// <summary>Single-writer stitch session. Snapshots are frozen copies; no export-time row deletion.</summary>
public sealed class ScrollEngine : IDisposable
{
    private const int MaxPreviewRows = 1200;
    private const long MaxUndoBudgetBytes = 64L * 1024 * 1024;

    private readonly int _w, _h, _stride, _limit, _sample, _previewWidth;
    private readonly ScrollCanvas _canvas;
    private readonly DynamicBlockAnalyzer _blocks;
    private readonly ScrollAlignmentWorkspace _alignWorkspace;
    private byte[] _preview = [];
    private BitmapSource? _previewCached;
    private int _previewStepY;
    private int _previewValidRows;
    private int _previewDirtyStart;
    private int _previewDirtyEnd;
    private bool _previewDirty = true;
    private byte[]? _last;
    private int[] _features = [];
    private int _offset;
    private int _staticFramesSinceBlockAudit;
    private bool _disposed;
    private bool _exportStarted;

    public int Height { get; private set; }
    public int LastSeam { get; private set; } = -1;
    public ScrollStitchDiagnostics LastDiagnostics { get; private set; } = new(1.0, 1.0, false, false, false);
    public int Width => _w;
    public int ViewportHeight => _h;
    public int CurrentOffset => _offset;
    public long EstimatedCanvasBytes => _canvas.EstimatedBytes;
    public long EstimatedUndoBytes
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < _undo.Count; i++) sum += _undo[i].Bytes;
            return sum;
        }
    }

    private sealed record Checkpoint(int Height, int Offset, int Prepend, int Start, ReadOnlyMemory<byte> Patch, byte[] Frame, int Seam, bool Shared)
    {
        public long Bytes => (long)Frame.Length + (Shared ? 0 : Patch.Length);
    }
    private readonly List<Checkpoint> _undo = new();
    public bool CanUndo => _undo.Count != 0;

    public ScrollEngine(int width, int height, int limit = ScrollGeometry.MaxHardHeight)
    {
        _limit = ScrollGeometry.MaxCanvasHeight(width, limit);
        if (width < 8 || height < 16 || height > _limit) throw new ArgumentOutOfRangeException(nameof(height));
        _w = width; _h = height; _stride = checked(width * 4);
        _canvas = new ScrollCanvas(_stride);
        _blocks = new DynamicBlockAnalyzer(width, height);
        _alignWorkspace = new ScrollAlignmentWorkspace(width, height);
        _sample = Math.Max(1, (width + 239) / 240);
        _previewWidth = (width + _sample - 1) / _sample;
        _previewStepY = _sample;
    }

    /// <summary>释放画布分块、撤销栈与预览缓存，降低会话结束后的内存驻留。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _undo.Clear();
        _canvas.Clear();
        _preview = [];
        _previewCached = null;
        _previewValidRows = 0;
        _last = null;
        _features = [];
        _blocks.Reset();
        Height = 0;
    }

    // Permit a blinking caret, but never advance the anchor on a near-duplicate.
    public static bool IsStill(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length || a.Length % 4 != 0) return false;
        int budget = Math.Min(96, a.Length / 8000);
        // Compare unchanged blocks with the runtime's vectorized path. A caret
        // near the bottom should not force a scalar scan of millions of pixels.
        for (int start = 0; start < a.Length; start += 8192)
        {
            int end = Math.Min(a.Length, start + 8192);
            if (a[start..end].SequenceEqual(b[start..end])) continue;
            for (int i = start; i < end; i += 4)
                if ((a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2]) && --budget < 0) return false;
        }
        return true;
    }

    // Used by the automatic capture loop only when exact settling times out.
    // A moving pane must still be checked for displacement by Append.
    public bool HasStableAnchors(byte[] a, byte[] b)
    {
        if (_disposed || a.Length != _stride * _h || b.Length != a.Length) return false;
        var oldKeys = _alignWorkspace.GetProbeFeaturesA();
        var newKeys = _alignWorkspace.GetProbeFeaturesB();
        ScrollAlignment.DescribeInto(a, _w, _h, oldKeys);
        ScrollAlignment.DescribeInto(b, _w, _h, newKeys);
        // A fixed sidebar alone is not proof that the document stopped moving.
        if (ScrollAlignment.Find(a, b, oldKeys, newKeys, _w, _h, _alignWorkspace) != null) return false;
        if (ScrollAlignment.Stationary(oldKeys, newKeys, _h))
        {
            _blocks.ObserveStationaryPair(a, b);
            return true;
        }
        if (ScrollMotion.Layout(a, b, _w, _h) == 0 || ScrollMotion.Estimate(a, b, _w, _h, _alignWorkspace) == 0 ||
            ScrollAlignment.GridGap(a, b, _w, _h, 0) != null)
        {
            _blocks.ObserveStationaryPair(a, b);
            return true;
        }
        // 动静混合页面（如 30% 静态正文 + 70% 视频/GIF）：通过分块共识确认可靠稳定区无位移。
        var consensus = _blocks.Analyze(a, b);
        return consensus.Matched && consensus.IsLocalDynamicOnly;
    }

    /// <summary>在静止采样阶段向分块分析器喂入同位置帧对，用于提前标记局部动态区域。</summary>
    public void ObserveStationary(byte[] a, byte[] b)
    {
        if (!_disposed) _blocks.ObserveStationaryPair(a, b);
    }

    // Small transient regions (hover controls, scrollbar fading, typing caret) do
    // not invalidate an accepted offset. Only consulted after alignment failed.
    private bool LocalRepaint(byte[] a, byte[] b)
    {
        int count = 0, minY = _h, maxY = -1;
        for (int y = 0; y < _h; y += 2)
        for (int x = 0; x < _w; x += 2)
        {
            int i = (y * _w + x) * 4;
            if (Math.Abs(a[i] - b[i]) <= 8 && Math.Abs(a[i + 1] - b[i + 1]) <= 8 && Math.Abs(a[i + 2] - b[i + 2]) <= 8) continue;
            if (x >= _w - Math.Min(14, _w / 40)) continue;
            minY = Math.Min(minY, y); maxY = y;
            if (++count > _w * _h / 200 || maxY - minY > _h / 6) return false;
        }
        return true;
    }

    public StitchResult Append(byte[] frame, int direction = 0, int? estimatedDy = null) =>
        AppendCore(frame, direction, estimatedDy, false);

    // The capture runner never mutates submitted buffers. Public Append still
    // isolates callers that reuse their input array.
    public StitchResult AppendOwned(byte[] frame, int direction = 0, int? estimatedDy = null) =>
        AppendCore(frame, direction, estimatedDy, true);

    /// <summary>
    /// 恢复策略第二级专用：直接调用分块多区域位移共识交叉重评（不降低匹配阈值，不污染画布）。
    /// </summary>
    public StitchResult ReevaluateOwned(byte[] frame, int direction = 0, int? estimatedDy = null)
    {
        if (_disposed || _exportStarted) throw new ObjectDisposedException(nameof(ScrollEngine));
        if (_last == null || frame.Length != _stride * _h)
            return AppendCore(frame, direction, estimatedDy, true);

        if (IsStill(frame, _last))
        {
            LastDiagnostics = new(1.0, 1.0, false, false, false);
            return new(StitchStatus.Ok, 0, _h, Height);
        }

        var consensus = _blocks.Analyze(_last, frame, direction, estimatedDy);
        // 重评不能绕过正常提交时的位移一致性校验。
        if (consensus.Matched && ConflictsWithEstimate(consensus, estimatedDy))
        {
            LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
            return new(StitchStatus.NoOverlap, 0, 0, Height);
        }
        if (consensus.Matched && consensus.IsLocalDynamicOnly)
        {
            LastDiagnostics = new(consensus.Confidence, consensus.ReliableStaticRatio, false, true, true);
            return new(StitchStatus.Ok, 0, _h, Height);
        }
        if (consensus.Matched && consensus.Dy != 0)
        {
            if (direction != 0 && Math.Sign(consensus.Dy) != direction)
            {
                LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
                return new(StitchStatus.NoOverlap, 0, 0, Height);
            }
            var keys = _alignWorkspace.NextFeaturesBuffer(_features);
            ScrollAlignment.DescribeInto(frame, _w, _h, keys);
            var m = new ScrollAlignment.Match(
                consensus.Dy, consensus.OverlapStart, consensus.OverlapEnd, consensus.Seam, consensus.Confidence);
            return Commit(frame, keys, m, owned: true, consensus.Confidence, consensus.ReliableStaticRatio, usedBlockConsensus: true);
        }

        return AppendCore(frame, direction, estimatedDy, true);
    }

    private bool ConflictsWithEstimate(BlockConsensusResult match, int? estimate) =>
        estimate is int dy && dy != 0 && (match.IsLocalDynamicOnly
            ? Math.Abs((long)dy) > Math.Max(12, _h / 10)
            : Math.Abs((long)match.Dy - dy) > Math.Max(8, Math.Abs(match.Dy) / 8));

    private StitchResult AppendCore(byte[] frame, int direction, int? estimatedDy, bool owned)
    {
        if (_disposed || _exportStarted) throw new ObjectDisposedException(nameof(ScrollEngine));
        if (frame.Length != _stride * _h) throw new ArgumentException("帧尺寸不一致", nameof(frame));
        if (_last != null && IsStill(frame, _last))
        {
            LastDiagnostics = new(1.0, 1.0, false, false, false);
            return new(StitchStatus.Ok, 0, _h, Height);
        }
        var keys = _alignWorkspace.NextFeaturesBuffer(_features);
        ScrollAlignment.DescribeInto(frame, _w, _h, keys);
        if (_last == null)
        {
            _canvas.Extend(0, _h);
            _canvas.Write(0, frame);
            _last = owned ? frame : frame.ToArray();
            _features = keys;
            Height = _h;
            MarkPreviewDirty(0, _h);
            LastDiagnostics = new(1.0, 1.0, false, false, false);
            return new(StitchStatus.FirstFrame, 0, _h, Height);
        }
        var match = ScrollAlignment.Find(_last, frame, _features, keys, _w, _h, _alignWorkspace);
        // A stale provider can disagree with a valid visual match. Require a
        // second visual cue before overriding a nonzero native displacement.
        if (match is { } visual && estimatedDy is int native && native != 0 &&
            Math.Abs((long)visual.Dy - native) > Math.Max(5, Math.Abs(visual.Dy) / 10) &&
            ScrollMotion.Layout(_last, frame, _w, _h) != visual.Dy &&
            ScrollMotion.Estimate(_last, frame, _w, _h, _alignWorkspace) != visual.Dy)
        {
            LastDiagnostics = new(0, 0, false, false, false);
            return new(StitchStatus.NoOverlap, 0, 0, Height);
        }
        if (match == null)
        {
            int? layout = ScrollMotion.Layout(_last, frame, _w, _h);
            int? motion = ScrollMotion.Estimate(_last, frame, _w, _h, _alignWorkspace);
            int? candidate = estimatedDy ?? layout ?? motion;
            if (candidate == null && ScrollAlignment.GridGap(_last, frame, _w, _h, 0) != null)
            {
                LastDiagnostics = new(0.85, 0.85, false, true, false);
                return new(StitchStatus.Ok, 0, _h, Height);
            }
            if (candidate is int dy)
            {
                if (layout.HasValue && motion.HasValue && layout != motion)
                {
                    LastDiagnostics = new(0, 0, false, false, false);
                    return new(StitchStatus.NoOverlap, 0, 0, Height);
                }
                match = ScrollAlignment.GridGap(_last, frame, _w, _h, dy);
                if (match == null && motion is int md && md != 0 && Math.Abs((long)md - dy) <= 3)
                    match = ScrollMotion.Seam(_last, frame, _w, _h, md);
                if (match is { } gap && ((layout.HasValue && gap.Dy != layout) ||
                    (motion.HasValue && gap.Dy != motion))) match = null;
                if (match is { Dy: 0 } || (dy == 0 && motion == 0))
                {
                    _blocks.ObserveStationaryPair(_last, frame);
                    LastDiagnostics = new(0.85, 0.85, false, true, false);
                    return new(StitchStatus.Ok, 0, _h, Height);
                }
            }
        }
        if (match is not { } m)
        {
            // 动静混合页面增强通道：2D 分块动态识别 + 多区域加权位移共识 + 动态避让接缝。
            var consensus = _blocks.Analyze(_last, frame, direction, estimatedDy);
            if (consensus.Matched)
            {
                if (consensus.IsLocalDynamicOnly)
                {
                    if (ConflictsWithEstimate(consensus, estimatedDy))
                    {
                        LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
                        return new(StitchStatus.NoOverlap, 0, 0, Height);
                    }
                    LastDiagnostics = new(consensus.Confidence, consensus.ReliableStaticRatio, false, true, true);
                    return new(StitchStatus.Ok, 0, _h, Height);
                }

                if (consensus.Dy != 0)
                {
                    if (direction != 0 && Math.Sign(consensus.Dy) != direction)
                    {
                        LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
                        return new(StitchStatus.NoOverlap, 0, 0, Height);
                    }
                    if (ConflictsWithEstimate(consensus, estimatedDy))
                    {
                        LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
                        return new(StitchStatus.NoOverlap, 0, 0, Height);
                    }
                    var blockMatch = new ScrollAlignment.Match(
                        consensus.Dy, consensus.OverlapStart, consensus.OverlapEnd, consensus.Seam, consensus.Confidence);
                    return Commit(frame, keys, blockMatch, owned, consensus.Confidence, consensus.ReliableStaticRatio, usedBlockConsensus: true);
                }
            }

            if (LocalRepaint(frame, _last) || ScrollAlignment.Stationary(_features, keys, _h))
            {
                _blocks.ObserveStationaryPair(_last, frame);
                LastDiagnostics = new(0.85, 0.85, false, true, false);
                return new(StitchStatus.Ok, 0, _h, Height);
            }
            LastDiagnostics = new(0, consensus.ReliableStaticRatio, false, false, true);
            return new(StitchStatus.NoOverlap, 0, 0, Height);
        }
        if (direction != 0 && Math.Sign(m.Dy) != direction)
        {
            LastDiagnostics = new(0, 0, false, false, false);
            return new(StitchStatus.NoOverlap, 0, 0, Height);
        }
        double fastConf = Math.Clamp(m.Score, 0.5, 1.0);
        return Commit(frame, keys, m, owned, fastConf, 1.0, usedBlockConsensus: false);
    }

    public byte[] ReferenceFrame() => _last?.ToArray() ?? throw new InvalidOperationException();

    public StitchResult AppendConfirmed(byte[] frame, int dy)
    {
        if (_disposed || _exportStarted) throw new ObjectDisposedException(nameof(ScrollEngine));
        if (_last == null || frame.Length != _stride * _h || dy == 0 || dy <= -_h || dy >= _h)
            throw new ArgumentException("手动对齐需要有效的重叠区域");
        int lo = Math.Max(0, -dy), hi = Math.Min(_h, _h - dy);
        var keys = _alignWorkspace.NextFeaturesBuffer(_features);
        ScrollAlignment.DescribeInto(frame, _w, _h, keys);
        return Commit(frame, keys, new ScrollAlignment.Match(dy, lo, hi, (lo + hi) / 2, 1));
    }

    private StitchResult Commit(
        byte[] frame,
        int[] keys,
        ScrollAlignment.Match m,
        bool owned = false,
        double confidence = 1.0,
        double reliableStaticRatio = 1.0,
        bool usedBlockConsensus = false)
    {
        int top = _offset + m.Dy, prepend = Math.Max(0, -top);
        int newHeight = checked(Math.Max(Height, top + _h) + prepend);
        if (newHeight > _limit) return new(StitchStatus.HeightLimit, 0, 0, Height);
        bool grew = newHeight > Height;
        if (grew)
        {
            // Replace the old fading edge, not just the newly exposed rows.
            int cut = top + m.Seam;
            int start = prepend > 0 ? 0 : cut, end = prepend > 0 ? cut : Height;
            var reference = _last!;
            int source = start - _offset, rows = end - start;
            bool shared = source >= 0 && source + rows <= _h &&
                _canvas.Matches(start, reference.AsSpan(source * _stride, rows * _stride));
            ReadOnlyMemory<byte> patch = shared
                ? reference.AsMemory(source * _stride, rows * _stride)
                : _canvas.Save(start, rows);
            _canvas.Extend(prepend, newHeight);
            _undo.Add(new(Height, _offset, prepend, start, patch, reference, LastSeam, shared));
            while (_undo.Count > 1 && (_undo.Count > 6 || EstimatedUndoBytes > MaxUndoBudgetBytes))
                _undo.RemoveAt(0);
            if (prepend > 0) _canvas.Write(0, frame.AsSpan(0, m.Seam * _stride));
            else _canvas.Write(cut, frame.AsSpan(m.Seam * _stride));

            Height = newHeight;
            LastSeam = cut + prepend;
            NotifyPreviewChanged(prepend, start, prepend > 0 ? Math.Min(newHeight, prepend + m.Seam + _previewStepY) : newHeight);
        }
        if (!usedBlockConsensus && _last != null)
        {
            _blocks.RecordCommittedDy(m.Dy);
            // 纯静态高置信度页面跳过大部分冗余全屏分块更新；有动态/固定热度或置信度偏低时保持每帧更新。
            if (_blocks.HasActiveHeat || confidence < 0.97 || ++_staticFramesSinceBlockAudit >= 4)
            {
                _staticFramesSinceBlockAudit = 0;
                _blocks.UpdateAfterCommit(_last, frame, m.Dy);
            }
        }
        _offset = top + prepend; _features = keys; _last = owned ? frame : frame.ToArray();
        LastDiagnostics = new(confidence, reliableStaticRatio, IsRevisit: !grew && m.Dy != 0, IsLocalDynamicOnly: false, usedBlockConsensus);
        return new(StitchStatus.Ok, m.Dy, m.End - m.Start, Height, false);
    }

    public bool Undo()
    {
        if (_disposed || !CanUndo) return false;
        var c = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        _canvas.Restore(c.Prepend, c.Height);
        _canvas.Write(c.Start, c.Patch.Span);
        _offset = c.Offset; Height = c.Height; LastSeam = c.Seam;
        _last = c.Frame;
        _features = _alignWorkspace.NextFeaturesBuffer(_features);
        ScrollAlignment.DescribeInto(_last, _w, _h, _features);
        if (c.Prepend > 0)
        {
            _previewValidRows = 0;
            MarkPreviewDirty(0, Height);
        }
        else
        {
            int newRows = (Height + _previewStepY - 1) / _previewStepY;
            _previewValidRows = Math.Min(_previewValidRows, newRows);
            MarkPreviewDirty(c.Start, Height);
        }
        return true;
    }

    private void MarkPreviewDirty(int startY, int endY)
    {
        if (!_previewDirty)
        {
            _previewDirtyStart = startY;
            _previewDirtyEnd = endY;
            _previewDirty = true;
        }
        else
        {
            _previewDirtyStart = Math.Min(_previewDirtyStart, startY);
            _previewDirtyEnd = Math.Max(_previewDirtyEnd, endY);
        }
        _previewCached = null;
    }

    private void NotifyPreviewChanged(int prepend, int startY, int endY)
    {
        if (prepend > 0)
        {
            // 若 prepend 是当前纵向预览步长的整数倍，平移已有缩略行并仅增量写入顶部区域
            if (_previewValidRows > 0 && prepend % _previewStepY == 0)
            {
                int prepRows = prepend / _previewStepY;
                int totalRows = _previewValidRows + prepRows;
                int rowBytes = _previewWidth * 4;
                if (totalRows <= MaxPreviewRows && _preview.Length >= totalRows * rowBytes)
                {
                    Buffer.BlockCopy(_preview, 0, _preview, prepRows * rowBytes, _previewValidRows * rowBytes);
                    _previewValidRows = totalRows;
                    // 多次向上拼接可能共用一次预览刷新，尚未重采样的范围也随旧内容下移。
                    if (_previewDirty)
                        _previewDirtyEnd = Math.Min(Height, _previewDirtyEnd + prepend);
                    MarkPreviewDirty(0, endY);
                    return;
                }
            }
            // 相位变更或超界：重算有界缩略层（恒定 <= MaxPreviewRows 行）
            _previewValidRows = 0;
            MarkPreviewDirty(0, Height);
            return;
        }

        MarkPreviewDirty(startY, endY);
    }

    /// <summary>无副作用生成完整图或增量有界实时预览图（不会修改画布内容）。</summary>
    public BitmapSource Snapshot(bool preview = false)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScrollEngine));
        if (Height == 0) throw new InvalidOperationException("尚未采集");
        if (!preview) return _canvas.Snapshot(Height);

        if (!_previewDirty && _previewCached != null)
            return _previewCached;

        int width = _previewWidth;
        int rowBytes = width * 4;

        // 超长图时自动将已有缩略层就地 2:1 降采样，绝不重读完整分辨率画布，使预览耗时恒定有界
        while ((Height + _previewStepY - 1) / _previewStepY > MaxPreviewRows)
        {
            int compactedRows = (_previewValidRows + 1) / 2;
            for (int dst = 1; dst < compactedRows; dst++)
            {
                int src = dst * 2;
                Buffer.BlockCopy(_preview, src * rowBytes, _preview, dst * rowBytes, rowBytes);
            }
            _previewValidRows = compactedRows;
            _previewStepY *= 2;
        }

        int previewHeight = (Height + _previewStepY - 1) / _previewStepY;
        int requiredBytes = checked(previewHeight * rowBytes);
        if (_preview.Length < requiredBytes)
        {
            int allocBytes = Math.Max(requiredBytes, Math.Min(MaxPreviewRows * rowBytes, Math.Max(requiredBytes, _preview.Length * 2)));
            Array.Resize(ref _preview, allocBytes);
        }

        int dirtyRowStart = Math.Clamp(_previewDirtyStart / _previewStepY, 0, previewHeight);
        if (_previewValidRows < dirtyRowStart)
            dirtyRowStart = _previewValidRows;
        int dirtyRowEnd = Math.Clamp((_previewDirtyEnd + _previewStepY - 1) / _previewStepY, dirtyRowStart, previewHeight);
        if (previewHeight > _previewValidRows)
            dirtyRowEnd = previewHeight;

        var dstPixels = MemoryMarshal.Cast<byte, uint>(_preview.AsSpan());
        for (int py = dirtyRowStart; py < dirtyRowEnd; py++)
        {
            int srcY = Math.Min(Height - 1, py * _previewStepY);
            var srcPixels = MemoryMarshal.Cast<byte, uint>(_canvas.Row(srcY));
            int dstRowBase = py * width;
            int sx = 0;
            for (int x = 0; x < width; x++, sx += _sample)
                dstPixels[dstRowBase + x] = srcPixels[sx];
        }

        _previewValidRows = previewHeight;
        _previewDirty = false;
        _previewDirtyStart = Height;
        _previewDirtyEnd = Height;

        // 精确比例补偿 dpiY，使 WPF Image(Stretch=Uniform) 始终严格保持原图纵横比
        double dpiY = 96.0 * _sample / _previewStepY;
        var bitmap = BitmapSource.Create(width, previewHeight, 96, dpiY, PixelFormats.Bgr32, null, _preview, rowBytes);
        bitmap.Freeze();
        _previewCached = bitmap;
        return bitmap;
    }

    /// <summary>
    /// 最终导出削峰：导出前立即释放撤销栈、预览缓冲与参考帧，，位图冻结成功后释放画布。
    /// 调用后引擎进入已释放状态。
    /// </summary>
    public BitmapSource ExportAndRelease()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScrollEngine));
        if (Height == 0) throw new InvalidOperationException("尚未采集");

        _exportStarted = true;
        int exportHeight = Height;
        _undo.Clear();
        _preview = [];
        _previewCached = null;
        _previewValidRows = 0;
        _last = null;
        _features = [];
        _blocks.Reset();

        // 失败后保留完整画布供再次导出，不再接受新的拼接。
        var result = _canvas.ExportAndRelease(exportHeight);
        Dispose();
        return result;
    }
}
