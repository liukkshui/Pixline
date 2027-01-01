namespace Sillshot.Core;

using System.Windows.Media.Imaging;
using Sillshot.Core.Storage;

/// <summary>历史记录条目的种类。与 <see cref="ShotKind"/> 同构，但独立定义以解耦。</summary>
public enum HistoryKind
{
    /// <summary>截图。</summary>
    Image,

    /// <summary>复制的文字。</summary>
    Text,
}

/// <summary>
/// 一条历史记录（v1.0）。
///
/// **只保存「原始的」内容**：截图就是刚截下来的那张，文字就是刚复制的那段。
/// 编辑后的成品不进这里，进 <see cref="EditedStore"/> —— 这是 v1.0 的分层约定，
/// 用户的原话是「原图放在历史记录，编辑了的照片放在已编辑照片里」。
/// </summary>
public sealed class HistoryEntry
{
    private BitmapSource? _image;

    public Guid Id { get; init; } = Guid.NewGuid();

    public HistoryKind Kind { get; init; } = HistoryKind.Image;

    /// <summary>统一媒体资产句柄（启用 MediaAssetManager 时非空）。</summary>
    public ImageAssetHandle? Asset { get; init; }

    /// <summary>像素宽度（不触发原图解码）。</summary>
    public int PixelWidth => Asset?.PixelWidth ?? _image?.PixelWidth ?? 0;

    /// <summary>像素高度（不触发原图解码）。</summary>
    public int PixelHeight => Asset?.PixelHeight ?? _image?.PixelHeight ?? 0;

    /// <summary>截图位图；文字条目为 null；托管资产时按需取原图。</summary>
    public BitmapSource? Image
    {
        get => Asset is not null ? Asset.GetFullImage() : _image;
        init => _image = value;
    }

    /// <summary>按需获取完整原图。</summary>
    public BitmapSource? GetFullImage() => Asset is not null ? Asset.GetFullImage() : _image;

    /// <summary>文字内容；图片条目为 null。</summary>
    public string? Text { get; internal set; }

    /// <summary>便笺配色键（文字记录可选）。</summary>
    public string? NoteColorKey { get; set; }

    /// <summary>显式关联的晾衣绳条目 ID（用于在统一预览中原地保存便笺时精确同步）。</summary>
    public Guid? LinkedShotId { get; set; }

    internal void SwapTextInternal(string newText) => Text = newText;

    public DateTime CreatedAt { get; init; } = DateTime.Now;

    /// <summary>按实际像素格式估算内存占用；文字条目按字符数粗略估算（约 2 字节/字符）。</summary>
    public long ApproxBytes => Kind == HistoryKind.Image
        ? Asset is not null
            ? Asset.ApproxFullBytes
            : _image is not null
                ? (long)_image.PixelWidth * _image.PixelHeight * ((_image.Format.BitsPerPixel + 7) / 8)
                : 0
        : (Text?.Length ?? 0) * 2L;

    /// <summary>界面显示用的摘要（文字截断、图片给尺寸，不触发原图解码）。</summary>
    public string Describe() => Kind == HistoryKind.Text
        ? (Text ?? "").Replace('\n', ' ')
        : PixelWidth <= 0 || PixelHeight <= 0 ? "(空)" : $"{PixelWidth} × {PixelHeight}";
}

/// <summary>
/// 历史记录的筛选条件（v1.0）。
///
/// 抽成独立枚举而不是布尔对，是因为「只看图 + 只看文字」这种组合没有意义，
/// 三态互斥最简单，也方便界面直接绑三个单选。
/// </summary>
public enum HistoryFilter
{
    /// <summary>全部（图片 + 文字）。</summary>
    All,

    /// <summary>只看截图。</summary>
    ImagesOnly,

    /// <summary>只看文字。</summary>
    TextOnly,
}

/// <summary>
/// 历史记录容器（v1.0）：**纯内存，不落盘**。
///
/// 「什么都不保存」是用户的明确要求：关掉程序（或关机重启）后历史清空。
/// 所以这里没有任何序列化代码——这不是遗漏，是设计。
///
/// 容量上限存在，避免长时间运行把内存吃光：默认 500 条，
/// 超出时按**入队顺序**丢最旧的（与绳子的 LRU 淘汰不同，
/// 历史记录追求「按时间回看」，顺序比使用频次重要）。
/// </summary>
public sealed class HistoryStore
{
    /// <summary>默认容量。历史只在内存里，给一个足够回看的量级即可。</summary>
    public const int DefaultCapacity = 500;

    private readonly List<HistoryEntry> _entries = new();
    private readonly int _capacity;
    private readonly MediaAssetManager? _assetManager;

    public HistoryStore(int capacity = DefaultCapacity, MediaAssetManager? assetManager = null)
    {
        _capacity = Math.Max(1, capacity);
        _assetManager = assetManager;
    }

    /// <summary>条目变动时触发（新增/清空/移除）。</summary>
    public event EventHandler? Changed;

    /// <summary>按加入顺序（最旧在前）的快照。</summary>
    public IReadOnlyList<HistoryEntry> Entries => _entries;

    public int Count => _entries.Count;

    /// <summary>加一张截图。</summary>
    public HistoryEntry AddImage(BitmapSource image)
    {
        ArgumentNullException.ThrowIfNull(image);

        if (_assetManager is not null)
        {
            var asset = _assetManager.RegisterImage(image);
            return AddAsset(asset);
        }

        var entry = new HistoryEntry
        {
            Kind = HistoryKind.Image,
            Image = image,
            CreatedAt = DateTime.Now,
        };
        Append(entry);
        return entry;
    }

    /// <summary>直接加入统一媒体资产句柄（与 ShotStore 共享，零重复落盘）。</summary>
    public HistoryEntry AddAsset(ImageAssetHandle asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        asset.Retain();

        var entry = new HistoryEntry
        {
            Kind = HistoryKind.Image,
            Asset = asset,
            CreatedAt = DateTime.Now,
        };
        Append(entry);
        return entry;
    }

    /// <summary>加一段文字。空白文字不入库（复制了个换行不该占一行历史）。</summary>
    public HistoryEntry? AddText(string? text)
    {
        var body = text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body)) return null;

        var entry = new HistoryEntry
        {
            Kind = HistoryKind.Text,
            Text = body,
            CreatedAt = DateTime.Now,
        };
        Append(entry);
        return entry;
    }

    private void Append(HistoryEntry entry)
    {
        _entries.Add(entry);

        // 超容量就丢最旧的。用 while 而不是 if：
        // 万一将来允许批量导入，一次加很多条也能正确收敛。
        while (_entries.Count > _capacity)
        {
            var removed = _entries[0];
            _entries.RemoveAt(0);
            removed.Asset?.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 原地更新文字条目正文（保留原始 Id、创建时间、排列顺序与便笺颜色）。
    /// 禁止 Trim()：完整保留用户输入的换行、缩进、首尾空格、空白行与 Emoji。
    /// </summary>
    public bool UpdateText(Guid id, string newText)
    {
        var entry = _entries.FirstOrDefault(e => e.Id == id && e.Kind == HistoryKind.Text);
        if (entry is null) return false;

        entry.SwapTextInternal(newText ?? string.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>按 id 移除一条。</summary>
    public bool Remove(Guid id)
    {
        var idx = _entries.FindIndex(e => e.Id == id);
        if (idx < 0) return false;

        var removed = _entries[idx];
        _entries.RemoveAt(idx);
        removed.Asset?.Release();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// 批量移除并保留条目与图片资产引用供撤销栈接管（撤销栈淘汰或到期时负责 Release）。
    /// </summary>
    public IReadOnlyList<(HistoryEntry Entry, int OriginalIndex)> RemoveBatchForUndo(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return Array.Empty<(HistoryEntry, int)>();
        var idSet = new HashSet<Guid>(ids);
        var removed = new List<(HistoryEntry Entry, int OriginalIndex)>();
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (idSet.Contains(_entries[i].Id))
            {
                removed.Add((_entries[i], i));
                _entries.RemoveAt(i);
            }
        }
        if (removed.Count == 0) return removed;
        removed.Reverse(); // 恢复升序原下标
        Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    /// <summary>按原始下标、原始 ID、原始时间原地恢复一批被移除的历史记录（不复制位图）。</summary>
    public int RestoreBatch(IReadOnlyList<(HistoryEntry Entry, int OriginalIndex)> items)
    {
        if (items.Count == 0) return 0;
        var existingIds = new HashSet<Guid>(_entries.Select(e => e.Id));
        var restored = 0;
        foreach (var (entry, origIdx) in items.OrderBy(x => x.OriginalIndex))
        {
            if (existingIds.Contains(entry.Id)) continue;
            var insertAt = Math.Clamp(origIdx, 0, _entries.Count);
            _entries.Insert(insertAt, entry);
            existingIds.Add(entry.Id);
            restored++;
        }
        while (_entries.Count > _capacity)
        {
            var dropped = _entries[0];
            _entries.RemoveAt(0);
            dropped.Asset?.Release();
        }
        if (restored > 0) Changed?.Invoke(this, EventArgs.Empty);
        return restored;
    }

    /// <summary>清空全部（关机/重启时调用）。</summary>
    public void Clear()
    {
        if (_entries.Count == 0) return;

        foreach (var entry in _entries) entry.Asset?.Release();
        _entries.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 按筛选条件取出条目（v1.0）。
    ///
    /// 返回的是**新的列表**（最新的在前），因为界面要按时间倒序显示，
    /// 而内部存储是最旧在前的追加顺序。两者方向不同，不能直接把内部列表暴露出去。
    /// </summary>
    public IReadOnlyList<HistoryEntry> Query(HistoryFilter filter)
    {
        IEnumerable<HistoryEntry> seq = filter switch
        {
            HistoryFilter.ImagesOnly => _entries.Where(e => e.Kind == HistoryKind.Image),
            HistoryFilter.TextOnly => _entries.Where(e => e.Kind == HistoryKind.Text),
            _ => _entries,
        };

        // 最新的显示在最上面
        return seq.Reverse().ToList();
    }
}
