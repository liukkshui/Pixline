namespace Sillshot.Core;

/// <summary>单次历史记录删除批次（同时支持原始历史与已编辑照片，持有资产所有权直到恢复或淘汰释放）。</summary>
public sealed class HistoryUndoBatch
{
    public IReadOnlyList<(HistoryEntry Entry, int OriginalIndex)> HistoryItems { get; }
    public IReadOnlyList<(EditedEntry Entry, int OriginalIndex)> EditedItems { get; }
    public DateTime CreatedAtUtc { get; }
    public int TotalCount => HistoryItems.Count + EditedItems.Count;
    public long ApproxBytes { get; }

    public HistoryUndoBatch(
        IReadOnlyList<(HistoryEntry Entry, int OriginalIndex)> historyItems,
        IReadOnlyList<(EditedEntry Entry, int OriginalIndex)> editedItems,
        DateTime createdAtUtc)
    {
        HistoryItems = historyItems;
        EditedItems = editedItems;
        CreatedAtUtc = createdAtUtc;

        long bytes = 0;
        foreach (var (e, _) in historyItems) bytes += e.ApproxBytes;
        foreach (var (e, _) in editedItems) bytes += e.ApproxBytes;
        ApproxBytes = bytes;
    }

    public void ReleaseAssets()
    {
        foreach (var (e, _) in HistoryItems) e.Asset?.Release();
        foreach (var (e, _) in EditedItems) e.Asset?.Release();
    }
}

/// <summary>
/// 历史记录独立批次撤销栈（不影响晾衣绳自身撤销逻辑）。
/// 具备栈深度上限、内存预算上限与资源安全释放机制。
/// </summary>
public sealed class HistoryUndoStack : IDisposable
{
    public const int DefaultMaxDepth = 10;
    public const long DefaultMaxBytes = 256L * 1024 * 1024;

    private readonly List<HistoryUndoBatch> _batches = new();
    private readonly int _maxDepth;
    private readonly long _maxBytes;

    public HistoryUndoStack(int maxDepth = DefaultMaxDepth, long maxBytes = DefaultMaxBytes)
    {
        _maxDepth = Math.Max(1, maxDepth);
        _maxBytes = Math.Max(1024 * 1024, maxBytes);
    }

    public int BatchCount => _batches.Count;
    public bool CanUndo => _batches.Count > 0;
    public long TotalHeldBytes => _batches.Sum(b => b.ApproxBytes);
    public HistoryUndoBatch? PeekLatest => _batches.Count > 0 ? _batches[^1] : null;

    public void Push(HistoryUndoBatch batch)
    {
        if (batch.TotalCount == 0) return;
        _batches.Add(batch);
        EnforceBudget();
    }

    public HistoryUndoBatch? PopLatest()
    {
        if (_batches.Count == 0) return null;
        var last = _batches[^1];
        _batches.RemoveAt(_batches.Count - 1);
        return last;
    }

    /// <summary>淘汰超时失效的旧批次并释放其图片资产使用权。</summary>
    public int PurgeExpired(DateTime utcNow, TimeSpan maxAge)
    {
        var purged = 0;
        for (var i = _batches.Count - 1; i >= 0; i--)
        {
            if (utcNow - _batches[i].CreatedAtUtc > maxAge)
            {
                _batches[i].ReleaseAssets();
                _batches.RemoveAt(i);
                purged++;
            }
        }
        return purged;
    }

    public void ClearAndRelease()
    {
        foreach (var b in _batches) b.ReleaseAssets();
        _batches.Clear();
    }

    private void EnforceBudget()
    {
        while (_batches.Count > _maxDepth)
        {
            _batches[0].ReleaseAssets();
            _batches.RemoveAt(0);
        }

        // 保留至少最新 1 批，超预算时从最旧批次开始淘汰释放
        while (_batches.Count > 1 && TotalHeldBytes > _maxBytes)
        {
            _batches[0].ReleaseAssets();
            _batches.RemoveAt(0);
        }
    }

    public void Dispose() => ClearAndRelease();
}

/// <summary>主页历史记录的四个独立筛选分类。</summary>
public enum HistoryTabCategory
{
    All,
    Images,
    Text,
    Edited,
}

/// <summary>日期分组展示标题与按分类独立折叠状态管理。</summary>
public sealed class HistoryDateGroupState
{
    private readonly Dictionary<HistoryTabCategory, HashSet<DateTime>> _collapsedByTab = new();

    public static string FormatDateHeader(DateTime date, DateTime today)
    {
        var d = date.Date;
        var t = today.Date;
        if (d == t) return "今天";
        if (d == t.AddDays(-1)) return "昨天";
        return d.Year == t.Year
            ? $"{d.Month}月{d.Day}日"
            : $"{d.Year}年{d.Month}月{d.Day}日";
    }

    public bool IsCollapsed(HistoryTabCategory tab, DateTime date)
    {
        return _collapsedByTab.TryGetValue(tab, out var set) && set.Contains(date.Date);
    }

    public bool Toggle(HistoryTabCategory tab, DateTime date)
    {
        if (!_collapsedByTab.TryGetValue(tab, out var set))
        {
            set = new HashSet<DateTime>();
            _collapsedByTab[tab] = set;
        }
        var d = date.Date;
        if (!set.Add(d))
        {
            set.Remove(d);
            return false;
        }
        return true;
    }

    public void SetCollapsed(HistoryTabCategory tab, DateTime date, bool collapsed)
    {
        if (!_collapsedByTab.TryGetValue(tab, out var set))
        {
            if (!collapsed) return;
            set = new HashSet<DateTime>();
            _collapsedByTab[tab] = set;
        }
        if (collapsed) set.Add(date.Date);
        else set.Remove(date.Date);
    }
}

/// <summary>单个分类的锚点式浏览位置记忆（记录可见卡片 ID + 相对视口顶部偏移）。</summary>
public readonly record struct HistoryScrollAnchor(
    Guid AnchorId,
    double RelativeOffsetDip,
    double FallbackScrollOffsetDip,
    IReadOnlyList<Guid> NeighborIds);

/// <summary>
/// 四个筛选分类（全部 / 图片 / 文字 / 已编辑）的独立滚动锚点管理器。
/// 目标记录被删除时自动寻找最近的有效相邻记录作为替代锚点。
/// </summary>
public sealed class HistoryScrollAnchorMap
{
    private readonly Dictionary<HistoryTabCategory, HistoryScrollAnchor> _anchors = new();

    public void Save(
        HistoryTabCategory tab,
        Guid anchorId,
        double relativeOffsetDip,
        double fallbackScrollOffsetDip,
        IReadOnlyList<Guid> neighborIds)
    {
        _anchors[tab] = new HistoryScrollAnchor(anchorId, relativeOffsetDip, fallbackScrollOffsetDip, neighborIds);
    }

    public bool TryGet(HistoryTabCategory tab, out HistoryScrollAnchor anchor) =>
        _anchors.TryGetValue(tab, out anchor);

    /// <summary>
    /// 在当前可见记录集合中解析最有效的锚点 ID：优先命中原锚点，缺失时按距离依次回退最近相邻记录。
    /// </summary>
    public Guid? ResolveTargetAnchorId(HistoryTabCategory tab, IReadOnlySet<Guid> availableIds)
    {
        if (!_anchors.TryGetValue(tab, out var anchor)) return null;
        if (availableIds.Contains(anchor.AnchorId)) return anchor.AnchorId;
        if (anchor.NeighborIds is not null)
        {
            for (var i = 0; i < anchor.NeighborIds.Count; i++)
            {
                if (availableIds.Contains(anchor.NeighborIds[i]))
                    return anchor.NeighborIds[i];
            }
        }
        return null;
    }

    public void Clear(HistoryTabCategory tab) => _anchors.Remove(tab);
}
