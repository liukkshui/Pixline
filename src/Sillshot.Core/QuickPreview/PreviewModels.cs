using System.Windows.Media.Imaging;
using Sillshot.Core.Storage;

namespace Sillshot.Core.QuickPreview;

/// <summary>快速预览内容类型。</summary>
public enum PreviewContentKind
{
    Image,
    LongImage,
    WideImage,
    Note,
}

/// <summary>快速预览触发来源。</summary>
public enum PreviewSourceKind
{
    Line,
    LineStack,
    HomeLibrary,
}

/// <summary>
/// 统一快速预览项目模型：封装晾衣绳、图集与首页历史记录中的图片、长截图、宽图与便笺。
/// 绝不在构造时强制解码原图，图片按需通过 <see cref="ImageAsset"/> 或 <see cref="LoadImageAsync"/> 异步读取。
/// </summary>
public sealed class PreviewItem
{
    public required Guid Id { get; init; }
    public required PreviewContentKind Kind { get; init; }
    public DateTime CreatedAt { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }

    /// <summary>便笺完整原始文字（未截断）。</summary>
    public string? Text { get; init; }

    /// <summary>便笺配色键（butter/mist/mint/lavender/sakura/cloud）。</summary>
    public string? NoteColorKey { get; init; }

    /// <summary>托管图片资产句柄（优先按需加载并持有 UsageLock）。</summary>
    public ImageAssetHandle? ImageAsset { get; init; }

    /// <summary>无资产句柄时的回退位图引用。</summary>
    public BitmapSource? FallbackImage { get; init; }

    /// <summary>已编辑图片关联的原始资产句柄（可选）。</summary>
    public ImageAssetHandle? OriginalAsset { get; init; }

    public bool IsEdited { get; init; }
    public Guid? GroupId { get; init; }

    /// <summary>自定义异步加载器（用于测试替身或非标准资产来源）。</summary>
    public Func<CancellationToken, Task<BitmapSource?>>? CustomLoader { get; init; }

    /// <summary>兼容旧版测试的便笺编辑回调（新版本已统一在预览窗原地编辑，优先使用 <see cref="SaveNoteAsync"/>）。</summary>
    public Action? EditAction { get; init; }

    /// <summary>原地保存便笺正文的异步回调（严禁对输入文本做 Trim）。</summary>
    public Func<string, Task<PreviewSaveResult>>? SaveNoteAsync { get; init; }

    /// <summary>原地保存图片标注烘焙结果的异步回调（输入为原始分辨率冻结 BitmapSource）。</summary>
    public Func<BitmapSource, Task<PreviewSaveResult>>? SaveImageAsync { get; init; }

    public bool IsNote => Kind == PreviewContentKind.Note;
    public bool CanEditImage => !IsNote && SaveImageAsync is not null;
    public bool CanEditNote => IsNote && SaveNoteAsync is not null;

    /// <summary>生成文本已原地更新的新快照（保留 Id、时间、配色、图集与保存回调）。</summary>
    public PreviewItem WithUpdatedText(string newText) => new()
    {
        Id = Id,
        Kind = PreviewContentKind.Note,
        CreatedAt = CreatedAt,
        Text = newText,
        NoteColorKey = NoteColorKey,
        GroupId = GroupId,
        EditAction = EditAction,
        SaveNoteAsync = SaveNoteAsync,
    };

    /// <summary>生成图片已原地更新的新快照（保留 Id、时间、图集与保存回调）。</summary>
    public PreviewItem WithUpdatedImage(ImageAssetHandle? newAsset, BitmapSource? fallbackImage, int pixelWidth, int pixelHeight, bool isEdited = true) => new()
    {
        Id = Id,
        Kind = ClassifyImageKind(pixelWidth, pixelHeight),
        CreatedAt = CreatedAt,
        PixelWidth = pixelWidth,
        PixelHeight = pixelHeight,
        ImageAsset = newAsset,
        FallbackImage = newAsset is null ? fallbackImage : null,
        OriginalAsset = OriginalAsset ?? ImageAsset,
        IsEdited = isEdited,
        GroupId = GroupId,
        CustomLoader = newAsset is null && fallbackImage is null ? CustomLoader : null,
        SaveImageAsync = SaveImageAsync,
    };

    public string TypeLabel => Kind switch
    {
        PreviewContentKind.LongImage => "长截图",
        PreviewContentKind.WideImage => "宽图",
        PreviewContentKind.Note => "便笺",
        _ => IsEdited ? "已编辑图片" : "图片",
    };

    public string FooterMetaText => IsNote
        ? $"{NoteTextPolicy.CountCharacters(Text):N0} 字  ·  {CreatedAt:HH:mm:ss}"
        : $"{PixelWidth} × {PixelHeight}  ·  {CreatedAt:HH:mm:ss}";

    public string SuggestedFileName => IsNote
        ? $"轻幕-便笺-{CreatedAt:yyyyMMdd-HHmmss}.txt"
        : $"轻幕-{CreatedAt:yyyyMMdd-HHmmss}.png";

    /// <summary>按原始像素尺寸分类普通图片、长截图、超宽图（与晾衣绳分类口径一致）。</summary>
    public static PreviewContentKind ClassifyImageKind(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return PreviewContentKind.Image;
        if (pixelHeight > 2L * pixelWidth) return PreviewContentKind.LongImage;
        if (pixelWidth > 3L * pixelHeight) return PreviewContentKind.WideImage;
        return PreviewContentKind.Image;
    }

    public static PreviewItem FromShot(
        Shot shot,
        Action? editAction = null,
        Func<string, Task<PreviewSaveResult>>? saveNoteAsync = null,
        Func<BitmapSource, Task<PreviewSaveResult>>? saveImageAsync = null)
    {
        ArgumentNullException.ThrowIfNull(shot);
        if (shot.Kind == ShotKind.Text)
        {
            return new PreviewItem
            {
                Id = shot.Id,
                Kind = PreviewContentKind.Note,
                CreatedAt = shot.CreatedAt,
                Text = shot.Text ?? string.Empty,
                NoteColorKey = shot.NoteColorKey,
                GroupId = shot.GroupId,
                EditAction = editAction,
                SaveNoteAsync = saveNoteAsync,
            };
        }

        return new PreviewItem
        {
            Id = shot.Id,
            Kind = ClassifyImageKind(shot.PixelWidth, shot.PixelHeight),
            CreatedAt = shot.CreatedAt,
            PixelWidth = shot.PixelWidth,
            PixelHeight = shot.PixelHeight,
            ImageAsset = shot.Asset,
            FallbackImage = shot.Asset is null ? shot.GetFullImage() : null,
            IsEdited = shot.IsEdited,
            GroupId = shot.GroupId,
            EditAction = editAction,
            SaveImageAsync = saveImageAsync,
        };
    }

    /// <summary>按需异步解析完整原始图片，支持取消。</summary>
    public Task<BitmapSource?> LoadFullImageAsync(CancellationToken token)
    {
        if (IsNote) return Task.FromResult<BitmapSource?>(null);
        if (token.IsCancellationRequested) return Task.FromCanceled<BitmapSource?>(token);
        if (CustomLoader is not null) return CustomLoader(token);
        if (ImageAsset is not null) return ImageAsset.GetFullImageAsync(token);
        return Task.FromResult(FallbackImage);
    }
}
