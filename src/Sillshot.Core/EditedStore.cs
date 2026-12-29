namespace Sillshot.Core;

using System.Windows.Media.Imaging;
using Sillshot.Core.Storage;

/// <summary>
/// 一条「已编辑照片」记录（v1.0）。
///
/// 只保存**编辑后的成品**。按用户要求，原图留在 <see cref="HistoryStore"/> 里，
/// 两者是分开的两份清单，互不替代。
///
/// 额外记住来源：编辑前那张原图在历史记录里的 id（若可知）。
/// 用途是界面可以标一行小字「来自 12:34 的截图」，
/// 且将来若要做「对比原图」也有线索。取不到时为 null——
/// 例如从剪贴板粘进来再编辑的图，本来就没什么原图可追。
/// </summary>
public sealed class EditedEntry
{
    private BitmapSource _image = null!;

    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>统一媒体资产句柄（启用 MediaAssetManager 时非空）。</summary>
    public ImageAssetHandle? Asset { get; init; }

    /// <summary>像素宽度（不触发原图解码）。</summary>
    public int PixelWidth => Asset?.PixelWidth ?? _image?.PixelWidth ?? 0;

    /// <summary>像素高度（不触发原图解码）。</summary>
    public int PixelHeight => Asset?.PixelHeight ?? _image?.PixelHeight ?? 0;

    /// <summary>编辑后的成品位图；托管资产时按需取原图。</summary>
    public required BitmapSource Image
    {
        get => Asset is not null ? Asset.GetFullImage()! : _image;
        init => _image = value;
    }

    /// <summary>按需获取完整原图。</summary>
    public BitmapSource? GetFullImage() => Asset is not null ? Asset.GetFullImage() : _image;

    /// <summary>编辑完成的时间。</summary>
    public DateTime EditedAt { get; init; } = DateTime.Now;

    /// <summary>
    /// 原图在历史记录里的 id（可空）。
    /// 目前不参与逻辑，只作显示与将来对比用。
    /// </summary>
    public Guid? SourceHistoryId { get; init; }

    /// <summary>按实际像素格式估算内存占用。</summary>
    public long ApproxBytes => Asset is not null
        ? Asset.ApproxFullBytes
        : _image is null
            ? 0
            : (long)_image.PixelWidth * _image.PixelHeight * ((_image.Format.BitsPerPixel + 7) / 8);

    /// <summary>界面显示用的摘要（不触发原图解码）。</summary>
    public string Describe() => PixelWidth <= 0 || PixelHeight <= 0 ? "(空)" : $"{PixelWidth} × {PixelHeight}";
}

/// <summary>
/// 已编辑照片容器（v1.0）：**纯内存，不落盘**。
///
/// 与 <see cref="HistoryStore"/> 同一约定：关机重启后清空。
/// 用户要的是「这次工作期间的编辑成果回头能翻到」，不是永久图库。
///
/// 容量默认 200：编辑是重操作，一次会话很难产出更多；
/// 真到了上限就丢最早的（同历史记录的理由：按时间回看比按频次重要）。
/// </summary>
public sealed class EditedStore
{
    /// <summary>默认容量。</summary>
    public const int DefaultCapacity = 200;

    private readonly List<EditedEntry> _entries = new();
    private readonly int _capacity;
    private readonly MediaAssetManager? _assetManager;

    public EditedStore(int capacity = DefaultCapacity, MediaAssetManager? assetManager = null)
    {
        _capacity = Math.Max(1, capacity);
        _assetManager = assetManager;
    }

    /// <summary>条目变动时触发。</summary>
    public event EventHandler? Changed;

    /// <summary>按加入顺序（最旧在前）的快照。</summary>
    public IReadOnlyList<EditedEntry> Entries => _entries;

    public int Count => _entries.Count;

    /// <summary>
    /// 记一张编辑成品。
    /// </summary>
    /// <param name="image">编辑后的图。</param>
    /// <param name="sourceHistoryId">原图在历史记录里的 id，未知传 null。</param>
    public EditedEntry Add(BitmapSource image, Guid? sourceHistoryId = null)
    {
        ArgumentNullException.ThrowIfNull(image);

        if (_assetManager is not null)
        {
            var asset = _assetManager.RegisterImage(image, MediaKind.EditedImage);
            return Add(asset, sourceHistoryId);
        }

        var entry = new EditedEntry
        {
            Image = image,
            EditedAt = DateTime.Now,
            SourceHistoryId = sourceHistoryId,
        };

        Append(entry);
        return entry;
    }

    /// <summary>直接加入已编辑图片的媒体资产句柄。</summary>
    public EditedEntry Add(ImageAssetHandle asset, Guid? sourceHistoryId = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        asset.Retain();

        var entry = new EditedEntry
        {
            Image = null!,
            Asset = asset,
            EditedAt = DateTime.Now,
            SourceHistoryId = sourceHistoryId,
        };

        Append(entry);
        return entry;
    }

    private void Append(EditedEntry entry)
    {
        _entries.Add(entry);
        while (_entries.Count > _capacity)
        {
            var removed = _entries[0];
            _entries.RemoveAt(0);
            removed.Asset?.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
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

    /// <summary>清空全部（关机/重启时调用）。</summary>
    public void Clear()
    {
        if (_entries.Count == 0) return;

        foreach (var entry in _entries) entry.Asset?.Release();
        _entries.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>最新的在前（界面按时间倒序显示）。</summary>
    public IReadOnlyList<EditedEntry> QueryNewestFirst() =>
        _entries.AsEnumerable().Reverse().ToList();
}
