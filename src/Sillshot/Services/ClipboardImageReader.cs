using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 多格式剪贴板图片读取与统一指纹工具。
/// 兼容网页/设计工具写入的 PNG/image/png/JFIF/GIF 内存流（无损保留透明通道）、
/// 资源管理器/桌面/微信文件框复制的纯图片文件列表（FileDrop），
/// 以及 WPF Bitmap 和带 BITMAPV5HEADER 等格式的 CF_DIB 补头解码。
/// </summary>
internal static class ClipboardImageReader
{
    private const long MaxImageFileBytes = 80L * 1024 * 1024;
    private const int MaxBatchFiles = 6;

    private static readonly string[] StreamFormats =
    [
        "PNG",
        "image/png",
        "JFIF",
        "image/jpeg",
        "GIF",
    ];

    /// <summary>
    /// 快速指纹：宽高 + 居中 64×64 采样的 FNV-1a 64。
    /// 供 <see cref="ClipboardService"/> 与 <see cref="ClipboardWatcher"/> 共用，确保自产指纹严格匹配。
    /// </summary>
    public static ulong ComputeFingerprint(BitmapSource image)
    {
        const int sample = 64;
        try
        {
            var converted = image.Format == PixelFormats.Bgra32
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

            var w = Math.Min(sample, converted.PixelWidth);
            var h = Math.Min(sample, converted.PixelHeight);
            var x = Math.Max(0, (converted.PixelWidth - w) / 2);
            var y = Math.Max(0, (converted.PixelHeight - h) / 2);

            var stride = w * 4;
            var buffer = new byte[stride * h];
            converted.CopyPixels(new Int32Rect(x, y, w, h), buffer, stride, 0);

            var hash = 14695981039346656037UL;
            foreach (var b in buffer)
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }

            hash ^= (ulong)image.PixelWidth << 32;
            hash ^= (ulong)image.PixelHeight;
            return hash;
        }
        catch (Exception ex)
        {
            Log.Info($"图片指纹计算失败，退化为尺寸指纹：{ex.GetType().Name}");
            return ((ulong)image.PixelWidth << 32) ^ (ulong)image.PixelHeight;
        }
    }

    public static bool HasCandidateImage(IDataObject? data)
    {
        if (data is null) return false;

        foreach (var fmt in StreamFormats)
        {
            if (SafeGetDataPresent(data, fmt)) return true;
        }

        if (SafeGetDataPresent(data, DataFormats.FileDrop))
        {
            try
            {
                if (data.GetData(DataFormats.FileDrop) is string[] files &&
                    ImageFileFilter.SelectClipboardImageFiles(files, MaxBatchFiles).Count > 0)
                {
                    return true;
                }
            }
            catch
            {
                // 剪贴板占用时交由后续读取阶段重试。
            }
        }

        return SafeGetDataPresent(data, DataFormats.Bitmap) ||
               SafeGetDataPresent(data, DataFormats.Dib);
    }

    public static List<BitmapSource> ReadImages(IDataObject data, out bool transientError)
    {
        transientError = false;
        var results = new List<BitmapSource>();

        // 1. 优先读取无损内存流（Chrome/Edge/Figma/聊天工具右键复制图片，保留 Alpha 透明通道）。
        foreach (var fmt in StreamFormats)
        {
            if (!SafeGetDataPresent(data, fmt)) continue;
            try
            {
                var raw = data.GetData(fmt);
                var decoded = DecodeFromObject(raw);
                if (decoded is not null)
                {
                    results.Add(decoded);
                    return results;
                }
            }
            catch (Exception ex)
            {
                Log.Info($"剪贴板流格式 {fmt} 读取失败：{ex.GetType().Name}");
                transientError = true;
            }
        }

        // 2. 其次读取纯图片文件列表（资源管理器/桌面/微信文件框 Ctrl+C 复制图片文件）。
        if (SafeGetDataPresent(data, DataFormats.FileDrop))
        {
            try
            {
                if (data.GetData(DataFormats.FileDrop) is string[] files)
                {
                    var selected = ImageFileFilter.SelectClipboardImageFiles(files, MaxBatchFiles);
                    foreach (var path in selected)
                    {
                        var decoded = DecodeFromFile(path);
                        if (decoded is not null) results.Add(decoded);
                    }
                    if (results.Count > 0)
                    {
                        transientError = false;
                        return results;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Info($"剪贴板 FileDrop 图片读取失败：{ex.GetType().Name}");
                transientError = true;
            }
        }

        // 3. 再次尝试 WPF 原生 Clipboard.GetImage()。
        try
        {
            var img = Clipboard.GetImage();
            if (img is not null)
            {
                if (img.CanFreeze) img.Freeze();
                results.Add(img);
                transientError = false;
                return results;
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Clipboard.GetImage 读取失败（尝试 DIB 兜底）：{ex.GetType().Name}");
            transientError = true;
        }

        // 4. 最后尝试 CF_DIB 手动补 14 字节 BITMAPFILEHEADER 解码（兼容 BITMAPV5HEADER 等特殊头）。
        if (SafeGetDataPresent(data, DataFormats.Dib))
        {
            try
            {
                if (data.GetData(DataFormats.Dib) is Stream dibStream)
                {
                    var decoded = DecodeFromDibStream(dibStream);
                    if (decoded is not null)
                    {
                        results.Add(decoded);
                        transientError = false;
                        return results;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Info($"CF_DIB 补头解码失败：{ex.GetType().Name}");
                transientError = true;
            }
        }

        return results;
    }

    private static bool SafeGetDataPresent(IDataObject data, string format)
    {
        try { return data.GetDataPresent(format, false); }
        catch { return false; }
    }

    private static BitmapSource? DecodeFromObject(object? raw)
    {
        MemoryStream? ms = raw switch
        {
            MemoryStream m => m,
            Stream s => CopyToMemoryStream(s),
            byte[] bytes => new MemoryStream(bytes, writable: false),
            _ => null,
        };
        if (ms is null || ms.Length == 0) return null;

        try
        {
            if (ms.CanSeek) ms.Position = 0;
            var decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            Log.Info($"剪贴板流解码失败：{ex.GetType().Name}");
            return null;
        }
        finally
        {
            if (!ReferenceEquals(raw, ms)) ms.Dispose();
        }
    }

    private static BitmapSource? DecodeFromFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxImageFileBytes) return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(
                fs,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            if (frame.CanFreeze) frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            Log.Info($"剪贴板图片文件解码失败 path={path} err={ex.GetType().Name}");
            return null;
        }
    }

    private static BitmapSource? DecodeFromDibStream(Stream dibStream)
    {
        using var copy = CopyToMemoryStream(dibStream);
        var dib = copy.ToArray();
        if (dib.Length < 40) return null;

        var headerSize = BitConverter.ToInt32(dib, 0);
        if (headerSize < 40 || headerSize > dib.Length) return null;

        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var colorsUsed = BitConverter.ToInt32(dib, 32);

        var paletteEntries = colorsUsed > 0
            ? colorsUsed
            : (bitCount <= 8 ? (1 << bitCount) : 0);

        var masksBytes = 0;
        // BI_BITFIELDS (3) / BI_ALPHABITFIELDS (6) 在 40 字节基础头后附带 3/4 个 uint 掩码。
        if (headerSize == 40)
        {
            if (compression == 3) masksBytes = 12;
            else if (compression == 6) masksBytes = 16;
        }

        const int fileHeaderSize = 14;
        var pixelOffset = fileHeaderSize + headerSize + masksBytes + paletteEntries * 4;
        var totalSize = fileHeaderSize + dib.Length;

        var bmp = new byte[totalSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(totalSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, fileHeaderSize, dib.Length);

        using var ms = new MemoryStream(bmp, writable: false);
        var decoder = BitmapDecoder.Create(
            ms,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return null;
        var frame = decoder.Frames[0];
        if (frame.CanFreeze) frame.Freeze();
        return frame;
    }

    private static MemoryStream CopyToMemoryStream(Stream source)
    {
        if (source.CanSeek) source.Position = 0;
        var ms = new MemoryStream();
        source.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }
}
