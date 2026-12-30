using System.IO;

namespace Sillshot.Core;

/// <summary>
/// 从资源管理器拖进来的文件是不是一张能挂上绳子的图。
/// 放在 Core 里是为了让扩展名判断有一份可测的单一实现：窗口侧的 <c>IsImagePath</c>
/// 只是把它接到 UI 上，不再各写一套字符串比较。
/// </summary>
public static class ImageFileFilter
{
    public static readonly IReadOnlyList<string> SupportedExtensions = new[]
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"
    };

    public static bool IsSupported(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var extension = Path.GetExtension(path);
        if (extension.Length == 0) return false;

        foreach (var supported in SupportedExtensions)
        {
            if (string.Equals(extension, supported, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>一次拖多个文件时取第一个能挂的；都不行返回 null。</summary>
    public static string? FirstSupported(IEnumerable<string>? paths)
    {
        if (paths is null) return null;
        foreach (var path in paths)
        {
            if (IsSupported(path)) return path;
        }

        return null;
    }

    /// <summary>
    /// 从剪贴板 FileDrop 列表中筛选纯图片复制。
    /// 若列表为空，或包含任何非受支持图片的文件/文件夹，返回空列表（绝不干扰日常文件复制）。
    /// 全为受支持图片时按原顺序去重并最多返回 <paramref name="maxCount"/> 项。
    /// </summary>
    public static IReadOnlyList<string> SelectClipboardImageFiles(IReadOnlyList<string>? paths, int maxCount = 6)
    {
        if (paths is null || paths.Count == 0 || maxCount <= 0) return Array.Empty<string>();

        var result = new List<string>(Math.Min(paths.Count, maxCount));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in paths)
        {
            if (!IsSupported(path)) return Array.Empty<string>();
            if (seen.Add(path) && result.Count < maxCount)
            {
                result.Add(path);
            }
        }

        return result;
    }
}
