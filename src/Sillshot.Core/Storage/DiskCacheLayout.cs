using System.IO;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.Storage;

/// <summary>
/// 统一磁盘缓存目录布局与原子写入工具。
/// 默认根目录：%LOCALAPPDATA%\Pixline\cache\
/// </summary>
public sealed class DiskCacheLayout : IDisposable
{
    public const long MinFreeDiskBytes = 256L * 1024L * 1024L;

    private FileStream? _lockStream;
    private bool _disposed;

    public string RootDir { get; }
    public string SessionId { get; }
    public string SessionsRoot { get; }
    public string SessionDir { get; }
    public string OriginalsDir { get; }
    public string EditedDir { get; }
    public string ThumbnailsDir { get; }
    public string PreviewsDir { get; }
    public string DragDir { get; }
    public string StagingDir { get; }

    public static string DefaultRootDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pixline", "cache");

    public static string ResolveRoot(string? path) => string.IsNullOrWhiteSpace(path)
        ? DefaultRootDir : Path.Combine(Path.GetFullPath(path), "PixlineCache.v2");

    public DiskCacheLayout(string? rootDir = null, string? sessionId = null)
    {
        RootDir = ResolveRoot(rootDir);
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;

        if (!Guid.TryParseExact(SessionId, "N", out _)) throw new ArgumentException(nameof(sessionId));
        SessionsRoot = Path.Combine(RootDir, "sessions");
        SessionDir = Path.Combine(SessionsRoot, SessionId);
        OriginalsDir = Path.Combine(SessionDir, "originals");
        EditedDir = Path.Combine(SessionDir, "edited");
        ThumbnailsDir = Path.Combine(SessionDir, "thumbnails");
        PreviewsDir = Path.Combine(SessionDir, "previews");
        DragDir = Path.Combine(SessionDir, "drag");
        StagingDir = Path.Combine(SessionDir, "staging");
    }

    public void EnsureDirectoriesAndLock()
    {
        if (_lockStream != null) return;
        foreach (var dir in new[]{RootDir, SessionsRoot})
        {
            Directory.CreateDirectory(dir);
            CheckPath(dir);
        }
        if (Directory.Exists(SessionDir)) throw new IOException("缓存会话目录已存在");
        Directory.CreateDirectory(SessionDir);
        CheckPath(SessionDir);
        _lockStream = new FileStream(Path.Combine(SessionDir, "session.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            File.WriteAllText(Path.Combine(SessionDir, ".pixline-session"), SessionId);
            foreach (var dir in new[]{OriginalsDir,EditedDir,ThumbnailsDir,PreviewsDir,DragDir,StagingDir})
                CheckPath(Directory.CreateDirectory(dir).FullName);
        }
        catch { CleanupCurrentSession(); throw; }
    }

    private static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("拒绝访问重定向的缓存路径");
    }

    public string GetAssetPath(Guid id, MediaKind kind) =>
        kind == MediaKind.EditedImage
            ? Path.Combine(EditedDir, $"{id:N}.png")
            : Path.Combine(OriginalsDir, $"{id:N}.png");

    public string GetDragFilePath(Guid id) =>
        Path.Combine(DragDir, $"{SessionPrefix}_{id:N}.png");

    public string GetThumbnailFilePath(Guid id, int bucketWidth) =>
        Path.Combine(ThumbnailsDir, $"{SessionPrefix}_{id:N}_{bucketWidth}.png");

    public string GetPreviewFilePath(Guid id, string tag) =>
        Path.Combine(PreviewsDir, $"{SessionPrefix}_{id:N}_{tag}.png");

    private string SessionPrefix => SessionId.Length >= 8 ? SessionId[..8] : SessionId;

    public static bool TryProbeWritable(string dir, out string? error)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                error = "缓存目录不能为空";
                return false;
            }
            var full = Path.GetFullPath(dir);
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, $".probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>启动时清理异常退出遗留的旧会话目录、半截 staging 文件以及过期可重建缓存。</summary>
    public int CleanOrphanSessionsAndStaging()
    {
        int count = 0;
        try
        {
            CheckPath(RootDir);
            CheckPath(SessionsRoot);
            foreach (var dir in Directory.EnumerateDirectories(SessionsRoot))
                if (dir != SessionDir && RemoveOwnedSession(dir)) count++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return count;
    }

    private static bool RemoveOwnedSession(string dir)
    {
        try
        {
            var id = Path.GetFileName(dir);
            if (!Guid.TryParseExact(id, "N", out _)) return false;
            var marker = Path.Combine(dir, ".pixline-session");
            if (!File.Exists(marker)) marker = Path.Combine(dir, ".sillshot-session");
            var path = Path.Combine(dir, "session.lock");
            CheckPath(dir);
            CheckPath(marker);
            CheckPath(path);
            using (var claim = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (new FileInfo(marker).Length != 32 || File.ReadAllText(marker) != id) return false;
                foreach (var name in new[]{"originals","edited","drag","previews","thumbnails","staging"})
                {
                    var folder = Path.Combine(dir,name);
                    if (!Directory.Exists(folder)) continue;
                    CheckPath(folder);
                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        CheckPath(file);
                        var stem = Path.GetFileNameWithoutExtension(file);
                        if (Path.GetExtension(file) != (name == "staging" ? ".tmp" : ".png")) continue;
                        if (name is not ("originals" or "edited"))
                        {
                            if (!stem.StartsWith(id[..8]+"_", StringComparison.Ordinal)) continue;
                            stem = stem.Split('_')[1];
                        }
                        if (Guid.TryParseExact(stem,"N",out _)) File.Delete(file);
                    }
                    Directory.Delete(folder, false);
                }
                File.Delete(marker);
            }
            File.Delete(path);
            Directory.Delete(dir, false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool HasSufficientFreeSpace(out long freeBytes)
    {
        freeBytes = long.MaxValue;
        try
        {
            var root = Path.GetPathRoot(RootDir);
            if (string.IsNullOrEmpty(root)) return true;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return true;
            freeBytes = drive.AvailableFreeSpace;
            return freeBytes >= MinFreeDiskBytes;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>先写 staging 临时文件再原子 Move 到目标路径，避免崩溃产生半截坏图。</summary>
    public bool WritePngAtomic(BitmapSource image, string targetPath, out long writtenBytes, out string? error, long maxBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(image);
        writtenBytes = 0;

        if (!HasSufficientFreeSpace(out var freeBytes))
        {
            error = $"磁盘剩余空间不足（约 {freeBytes / (1024 * 1024)} MB）";
            return false;
        }

        string? tmpPath = null;
        try
        {
            CheckPath(RootDir); CheckPath(SessionsRoot); CheckPath(SessionDir); CheckPath(StagingDir); CheckPath(Path.GetDirectoryName(targetPath)!);
            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            tmpPath = Path.Combine(StagingDir, $"{SessionPrefix}_{Guid.NewGuid():N}.tmp");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
                fs.Flush(true);
                if (fs.Length > maxBytes) throw new IOException("磁盘缓存容量不足");
            }

            using (var input = File.OpenRead(tmpPath))
            {
                var frame = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                if (frame.PixelWidth != image.PixelWidth || frame.PixelHeight != image.PixelHeight)
                    throw new IOException("图片尺寸校验失败");
            }
            File.Move(tmpPath, targetPath, overwrite: true);
            var info = new FileInfo(targetPath);
            if (!info.Exists || info.Length <= 0)
            {
                error = "写入后的图片文件为空";
                return false;
            }
            writtenBytes = info.Length;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    public int ClearRebuildableFiles()
    {
        if (_lockStream == null) return 0;
        var deleted = 0;
        deleted += ClearFilesWithPrefix(ThumbnailsDir, SessionPrefix);
        deleted += ClearFilesWithPrefix(PreviewsDir, SessionPrefix);

        return deleted;
    }

    public int CleanExpiredDragFiles(TimeSpan maxAge)
    {
        var deleted = 0;
        try
        {
            if (_lockStream == null || !Directory.Exists(DragDir)) return 0;
            CheckPath(RootDir); CheckPath(SessionsRoot); CheckPath(SessionDir); CheckPath(DragDir);
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var file in Directory.EnumerateFiles(DragDir, $"{SessionPrefix}_*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch { }
            }
        }
        catch { }
        return deleted;
    }

    public (long Originals, long Edited, long ThumbnailsAndPreviews, long Drag) ComputeDiskUsage()
    {
        var originals = SumDirectory(OriginalsDir);
        var edited = SumDirectory(EditedDir);
        var thumbs = SumDirectoryWithPrefix(ThumbnailsDir, SessionPrefix) + SumDirectoryWithPrefix(PreviewsDir, SessionPrefix);
        var drag = SumDirectoryWithPrefix(DragDir, SessionPrefix);
        return (originals, edited, thumbs, drag);
    }

    public void CleanupCurrentSession()
    {
        if (_lockStream == null) return;
        ReleaseLock();
        try { CheckPath(RootDir); CheckPath(SessionsRoot); RemoveOwnedSession(SessionDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ReleaseLock()
    {
        try
        {
            _lockStream?.Dispose();
        }
        catch { }
        _lockStream = null;
    }

    private static long SumDirectory(string dir)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static long SumDirectoryWithPrefix(string dir, string prefix)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            CheckPath(dir);
            foreach (var file in Directory.EnumerateFiles(dir, $"{prefix}_*"))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private int ClearFilesWithPrefix(string dir, string prefix)
    {
        var deleted = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            CheckPath(RootDir); CheckPath(SessionsRoot); CheckPath(SessionDir); CheckPath(dir);
            foreach (var file in Directory.EnumerateFiles(dir, $"{prefix}_*"))
            {
                if (Path.GetExtension(file) != ".png" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file).Split('_')[1],"N",out _)) continue;
                try { File.Delete(file); deleted++; } catch { }
            }
        }
        catch { }
        return deleted;
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupCurrentSession();
    }
}
