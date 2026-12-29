using System.Windows.Media.Imaging;

namespace Sillshot.Core.Storage;

/// <summary>
/// 线程安全的 LRU 位图缓存。
/// 支持按 PinCount 保护在用条目（如正在落盘/编辑/预览/仅内存模式），
/// 以及按空闲时长、分类或内存压力定向淘汰未锁定条目。
/// </summary>
public sealed class LruBitmapCache<TKey> where TKey : notnull
{
    private sealed class Entry
    {
        public required TKey Key { get; init; }
        public required BitmapSource Bitmap { get; set; }
        public long Bytes { get; set; }
        public DateTime LastUsedUtc { get; set; }
        public LinkedListNode<Entry>? Node;
        public int PinCount { get; set; }
        public string? Category { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = new();
    private readonly LinkedList<Entry> _cold = new();
    private void Touch(Entry item)
    {
        item.Node ??= new LinkedListNode<Entry>(item);
        if (item.Node.List != null) _cold.Remove(item.Node);
        if (item.PinCount == 0) _cold.AddLast(item.Node);
    }
    private void Forget(Entry item)
    {
        if (item.Node?.List != null) _cold.Remove(item.Node);
        _currentBytes -= item.Bytes;
    }
    private long _budgetBytes;
    private long _currentBytes;

    public LruBitmapCache(long budgetBytes)
    {
        _budgetBytes = Math.Max(0, budgetBytes);
    }

    public long BudgetBytes
    {
        get { lock (_gate) return _budgetBytes; }
        set
        {
            lock (_gate)
            {
                _budgetBytes = Math.Max(0, value);
                TrimLocked();
            }
        }
    }

    public long CurrentBytes
    {
        get { lock (_gate) return _currentBytes; }
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public int PinnedCount
    {
        get
        {
            lock (_gate)
            {
                var n = 0;
                foreach (var entry in _entries.Values)
                {
                    if (entry.PinCount > 0) n++;
                }
                return n;
            }
        }
    }

    public bool TryGet(TKey key, out BitmapSource? bitmap, DateTime? utcNow = null)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                entry.LastUsedUtc = utcNow ?? DateTime.UtcNow;
                Touch(entry);
                bitmap = entry.Bitmap;
                return true;
            }
            bitmap = null;
            return false;
        }
    }

    public void Put(TKey key, BitmapSource bitmap, long bytes, string? category = null, DateTime? utcNow = null, bool pin = false)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var safeBytes = Math.Max(0, bytes);
        var now = utcNow ?? DateTime.UtcNow;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Bytes;
                existing.Bitmap = bitmap;
                existing.Bytes = safeBytes;
                existing.LastUsedUtc = now;
                if (category is not null) existing.Category = category;
                if (pin) existing.PinCount++;
                _currentBytes += safeBytes;
            }
            else
            {
                _entries[key] = new Entry
                {
                    Key = key,
                    Bitmap = bitmap,
                    Bytes = safeBytes,
                    LastUsedUtc = now,
                    Category = category,
                    PinCount = pin ? 1 : 0,
                };
                _currentBytes += safeBytes;
            }
            Touch(_entries[key]);
            TrimLocked();
        }
    }

    public void Pin(TKey key)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
                { entry.PinCount++; Touch(entry); }
        }
    }

    public void Unpin(TKey key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            if (entry.PinCount > 0) entry.PinCount--;
            if (entry.PinCount == 0) { Touch(entry); TrimLocked(); }
        }
    }

    public bool IsPinned(TKey key)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out var entry) && entry.PinCount > 0;
        }
    }

    public bool Remove(TKey key)
    {
        lock (_gate)
        {
            if (!_entries.Remove(key, out var entry)) return false;
            Forget(entry);
            return true;
        }
    }

    public int RemoveWhere(Func<TKey, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        lock (_gate)
        {
            var keys = new List<TKey>();
            foreach (var key in _entries.Keys)
            {
                if (predicate(key)) keys.Add(key);
            }
            foreach (var key in keys)
            {
                if (_entries.Remove(key, out var entry))
                    Forget(entry);
            }
            return keys.Count;
        }
    }

    public int TrimToBudget()
    {
        lock (_gate) return TrimLocked();
    }

    public int EvictIdleOlderThan(TimeSpan age, DateTime? utcNow = null)
    {
        var cutoff = (utcNow ?? DateTime.UtcNow) - age;
        lock (_gate)
        {
            var toRemove = new List<TKey>();
            foreach (var entry in _entries.Values)
            {
                if (entry.PinCount == 0 && entry.LastUsedUtc <= cutoff)
                    toRemove.Add(entry.Key);
            }
            foreach (var key in toRemove)
            {
                if (_entries.Remove(key, out var entry))
                    Forget(entry);
            }
            return toRemove.Count;
        }
    }

    public int EvictByCategory(string category)
    {
        lock (_gate)
        {
            var toRemove = new List<TKey>();
            foreach (var entry in _entries.Values)
            {
                if (entry.PinCount == 0 && string.Equals(entry.Category, category, StringComparison.Ordinal))
                    toRemove.Add(entry.Key);
            }
            foreach (var key in toRemove)
            {
                if (_entries.Remove(key, out var entry))
                    Forget(entry);
            }
            return toRemove.Count;
        }
    }

    public int EvictAllUnpinned()
    {
        lock (_gate)
        {
            var toRemove = new List<TKey>();
            foreach (var entry in _entries.Values)
            {
                if (entry.PinCount == 0)
                    toRemove.Add(entry.Key);
            }
            foreach (var key in toRemove)
            {
                if (_entries.Remove(key, out var entry))
                    Forget(entry);
            }
            return toRemove.Count;
        }
    }

    public List<TKey> SnapshotKeys()
    {
        lock (_gate) return new List<TKey>(_entries.Keys);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear(); _cold.Clear();
            _currentBytes = 0;
        }
    }

    private int TrimLocked()
    {
        int removed = 0;
        while (_currentBytes > _budgetBytes && _cold.First is { } node)
        {
            _entries.Remove(node.Value.Key);
            Forget(node.Value);
            removed++;
        }
        return removed;
    }
}
