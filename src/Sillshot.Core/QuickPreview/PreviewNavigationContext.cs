namespace Sillshot.Core.QuickPreview;

/// <summary>
/// 快速预览导航上下文：封装当前列表（晾衣绳视觉顺序 / 折叠或展开图集内部 / 首页当前筛选列表 / 多选子集）、
/// 当前索引、非循环左右切换、以及预览期间当前项被移除时的安全降级切换。
/// </summary>
public sealed class PreviewNavigationContext
{
    private readonly List<PreviewItem> _items;
    private int _currentIndex;

    public PreviewSourceKind Source { get; }
    public Guid? StackGroupId { get; }
    public bool IsMultiSelectionScope { get; }
    /// <summary>图集预览专属：一次性通过 CF_HDROP 复制所属图集全部成员，返回 (已复制数, 跳过数, 错误)。</summary>
    public Func<Task<(int Copied, int Skipped, string? Error)>>? CopyStackAsync { get; init; }
    public IReadOnlyList<Guid> PreservedSelection { get; }

    public IReadOnlyList<PreviewItem> Items => _items;
    public int Count => _items.Count;
    public int CurrentIndex => _currentIndex;
    public PreviewItem? CurrentItem => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;
    public bool CanMovePrevious => _currentIndex > 0;
    public bool CanMoveNext => _currentIndex >= 0 && _currentIndex < _items.Count - 1;
    public string PositionText => _items.Count == 0 ? "0 / 0" : $"{_currentIndex + 1} / {_items.Count}";

    public PreviewNavigationContext(
        IEnumerable<PreviewItem> items,
        Guid initialItemId,
        PreviewSourceKind source,
        Guid? stackGroupId = null,
        bool isMultiSelectionScope = false,
        IEnumerable<Guid>? preservedSelection = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = items.ToList();
        Source = source;
        StackGroupId = stackGroupId;
        IsMultiSelectionScope = isMultiSelectionScope;
        PreservedSelection = preservedSelection?.ToArray() ?? [];

        if (_items.Count == 0)
        {
            _currentIndex = -1;
            return;
        }

        int idx = _items.FindIndex(x => x.Id == initialItemId);
        _currentIndex = idx >= 0 ? idx : 0;
    }

    /// <summary>切到上一项；到达首项时停止，不自动循环。</summary>
    public bool MovePrevious()
    {
        if (!CanMovePrevious) return false;
        _currentIndex--;
        return true;
    }

    /// <summary>切到下一项；到达末项时停止，不自动循环。</summary>
    public bool MoveNext()
    {
        if (!CanMoveNext) return false;
        _currentIndex++;
        return true;
    }

    /// <summary>
    /// 预览期间某个项目被删除时的安全同步：
    /// - 删除非当前项：保持当前项目不变并修正索引；
    /// - 删除当前项：优先切到同位置下一项，若原为末项则前移一项；
    /// - 无剩余项目：返回 false，调用方应关闭预览窗口。
    /// </summary>
    public bool RemoveItem(Guid id, out bool currentChanged)
    {
        currentChanged = false;
        int idx = _items.FindIndex(x => x.Id == id);
        if (idx < 0) return _items.Count > 0;

        _items.RemoveAt(idx);
        if (_items.Count == 0)
        {
            _currentIndex = -1;
            currentChanged = true;
            return false;
        }

        if (idx < _currentIndex)
        {
            _currentIndex--;
        }
        else if (idx == _currentIndex)
        {
            if (_currentIndex >= _items.Count)
                _currentIndex = _items.Count - 1;
            currentChanged = true;
        }

        return true;
    }

    /// <summary>原地刷新项目内容（例如便笺编辑后刷新文本或配色）。</summary>
    public bool UpdateItem(PreviewItem updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        int idx = _items.FindIndex(x => x.Id == updated.Id);
        if (idx < 0) return false;
        _items[idx] = updated;
        return true;
    }
}
