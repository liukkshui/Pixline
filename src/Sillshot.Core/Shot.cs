using System.Windows.Media.Imaging;
using Sillshot.Core.Storage;

namespace Sillshot.Core;

public enum ShotKind { Image, Text }

public sealed class Shot
{
    public Guid Id { get; init; } = Guid.NewGuid();

    private BitmapSource _image = null!;

    /// <summary>统一媒体资产句柄（启用 MediaAssetManager 时非空）。</summary>
    public ImageAssetHandle? Asset { get; private set; }

    /// <summary>位图版本号：每次就地换图递增，供 UI 零解码判断是否需要重画缩略图。</summary>
    public int ImageRevision { get; private set; }

    /// <summary>像素宽度（不触发原图解码）。</summary>
    public int PixelWidth => Asset?.PixelWidth ?? _image?.PixelWidth ?? 0;

    /// <summary>像素高度（不触发原图解码）。</summary>
    public int PixelHeight => Asset?.PixelHeight ?? _image?.PixelHeight ?? 0;

    /// <summary>位图。文本条目为 null（构造时用 null! 绕过 required）；托管资产时按需取原图。</summary>
    public required BitmapSource Image
    {
        get => Asset is not null ? Asset.GetFullImage()! : _image;
        init => _image = value;
    }

    /// <summary>按需获取完整原图；UI 列表/缩略图请优先走 <see cref="Asset"/>.GetThumbnail。</summary>
    public BitmapSource? GetFullImage() => Asset is not null ? Asset.GetFullImage() : _image;

    /// <summary>
    /// 就地换掉这张图的位图（v0.3.5「编辑标注」用）。
    /// 只允许 <see cref="ShotStore"/> 调用：它负责同步修正内存记账与通知观察者。
    /// </summary>
    internal void SwapImageInternal(BitmapSource image)
    {
        Asset = null;
        _image = image;
        // 位图已换，旧临时拖拽 PNG 已过时，下次拖出需按新图重新落盘。
        TempPath = null;
        ImageRevision++;
    }

    /// <summary>就地换掉这张图的媒体资产句柄。</summary>
    internal void SwapAssetInternal(ImageAssetHandle asset)
    {
        Asset = asset;
        _image = null!;
        TempPath = null;
        ImageRevision++;
    }

    public DateTime CreatedAt { get; init; }
    public bool Pinned { get; set; }

    // 条目种类：Image 为截图，Text 为文本卡片。
    public ShotKind Kind { get; init; } = ShotKind.Image;
    public string? Text { get; internal set; }

    /// <summary>便笺独立配色标识（仅新增或用户手动更改时确定，不会随刷新随机变动）。</summary>
    public string? NoteColorKey { get; set; }

    /// <summary>是否为手动指定的便笺颜色（手动优先高于自动配色）。</summary>
    public bool NoteColorManual { get; set; }

    internal void SwapTextInternal(string text) => Text = text;

    // 智能缓存模式下原图内存由 MediaAssetManager 统一管理，此处归零避免 ShotStore 旧预算提前误删。
    public long ApproxBytes => Kind != ShotKind.Image
        ? 0
        : Asset is { IsSmartCacheManaged: true }
            ? 0
            : Asset is not null
                ? Asset.ApproxFullBytes
                : _image is not null
                    ? (long)_image.PixelWidth * _image.PixelHeight * ((_image.Format.BitsPerPixel + 7) / 8)
                    : 0;

    public string? TempPath { get; set; }

    // 最近使用时间，用于 LRU 淘汰（当前 Trim 按队龄，保留该字段供后续 LRU 策略用）。
    public DateTime LastUsed { get; set; }

    // 入队序号，仅用于撤销时按 (CreatedAt, Seq) 稳定恢复队龄；时钟精度不足时靠它区分先后。
    internal long Seq { get; init; }

    // ---- v1.2.5 批量叠放 ----

    /// <summary>
    /// 所属叠放组（v1.2.5）。null = 独立条目；非 null = 该条目已与组内成员折叠成一个
    /// 扑克牌叠位。组关系只改这个字段，条目本体仍在队列原位（时间序/撤销序不乱）。
    /// </summary>
    public Guid? GroupId { get; set; }

    /// <summary>组内顺序（0 = 组顶）。与 GroupId 配套，展开时按它纵向排布。</summary>
    public int GroupOrder { get; set; }

    /// <summary>显式关联的历史记录条目 ID（用于原地编辑便笺或图片时精确同步，绝不按内容模糊匹配）。</summary>
    public Guid? LinkedHistoryId { get; set; }

    /// <summary>当前条目是否经过标注编辑。</summary>
    public bool IsEdited { get; set; }

    /// <summary>
    /// 手动排序权重（同钉住分区内按升序排列）。
    /// 新增条目默认获得递增的 SortOrder，保持“新在后”的原有默认规则，
    /// 用户拖拽换位后仅重排分区内 SortOrder，新增截图、刷新、编辑或切换 DPI 均不会冲掉手动顺序。
    /// </summary>
    public double SortOrder { get; internal set; }
}
