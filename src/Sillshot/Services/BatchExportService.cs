using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 第 10.5 项统一批量导出、CF_HDROP 批量剪贴板复制与叠层虚影构建服务。
/// 关键约束：
/// 1. 临时导出文件写入独立目录 %LOCALAPPDATA%\Pixline\batch-export\，绝不将唯一原始缓存文件
///    直接暴露给可能移动或删除源文件的外部程序；
/// 2. 逐张按需导出原分辨率图片（优先无损复制磁盘原图，不一次性将 100 张全解码进内存）；
/// 3. 剪贴板引用的文件不会在复制后立即删除（启动时清理 24h 前旧文件）；
/// 4. 部分文件不可用时如实上报 SkippedCount，绝不静默遗漏。
/// </summary>
public static class BatchExportService
{
    public static string BatchExportDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pixline", "batch-export");

    public readonly record struct BatchCopyResult(int CopiedCount, int SkippedCount, string? Error)
    {
        public bool Success => CopiedCount > 0 && string.IsNullOrEmpty(Error);
    }

    /// <summary>在后台线程按顺序逐张准备独立导出副本，避免阻塞 UI 线程与内存峰值飙升。</summary>
    public static async Task<(StringCollection Paths, int SkippedCount)> PrepareExportFilesAsync(
        IReadOnlyList<Shot> shots,
        CancellationToken ct = default)
    {
        var paths = new StringCollection();
        var skipped = 0;
        if (shots.Count == 0) return (paths, 0);

        Directory.CreateDirectory(BatchExportDir);
        var batchStamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
        var batchFolder = Path.Combine(BatchExportDir, $"b-{batchStamp}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(batchFolder);

        try
        {
            for (var i = 0; i < shots.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var shot = shots[i];
                var seq = (i + 1).ToString("D2");
                try
                {
                    if (shot.Kind == ShotKind.Text)
                    {
                        var text = shot.Text ?? string.Empty;
                        var path = StackExpandLayout.BuildUniqueFilePath(
                            batchFolder, $"note-{seq}-{shot.CreatedAt:HHmmss}", ".txt", File.Exists);
                        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), ct);
                        paths.Add(path);
                        continue;
                    }

                    using var lease = shot.Asset?.AcquireUsageLock();
                    var targetPath = StackExpandLayout.BuildUniqueFilePath(
                        batchFolder, $"shot-{seq}-{shot.CreatedAt:HHmmss}", ".png", File.Exists);

                    // 优先直接无损复制已落盘原图，免去重复 PNG 编码与大图解码
                    var existingFile = shot.Asset?.DiskPath;
                    if (!string.IsNullOrEmpty(existingFile) && File.Exists(existingFile))
                    {
                        await Task.Run(() => File.Copy(existingFile, targetPath, overwrite: false), ct);
                        paths.Add(targetPath);
                        continue;
                    }

                    var full = shot.Asset is { } asset
                        ? await asset.GetFullImageAsync(ct)
                        : shot.GetFullImage();
                    if (full is null)
                    {
                        skipped++;
                        continue;
                    }

                    await Task.Run(() =>
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(full));
                        using var fs = File.Create(targetPath);
                        encoder.Save(fs);
                    }, ct);
                    paths.Add(targetPath);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    skipped++;
                    Log.Error($"批量准备导出文件失败 shot={shot.Id}", ex);
                }
            }

            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            DiscardUnpublishedFolder(batchFolder);
            throw;
        }
        if (paths.Count == 0) DiscardUnpublishedFolder(batchFolder);
        return (paths, skipped);
    }

    internal static void DiscardUnpublished(StringCollection paths)
    {
        if (paths.Count > 0 && Path.GetDirectoryName(paths[0]) is { } dir)
            DiscardUnpublishedFolder(dir);
    }

    private static void DiscardUnpublishedFolder(string dir)
    {
        try
        {
            var folder = new DirectoryInfo(dir);
            if (!folder.Exists || !string.Equals(folder.Parent?.FullName, BatchExportDir, StringComparison.OrdinalIgnoreCase) ||
                !folder.Name.StartsWith("b-") || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete(false);
        }
        catch (Exception ex) { Log.Debug($"临时批次稍后清理：{ex.Message}"); }
    }

    /// <summary>
    /// 统一批量复制到剪贴板：
    /// - 1 项：直接写原生位图或文本；
    /// - ≥2 项：后台按序准备完整原图副本，通过 CF_HDROP 一次性写入文件列表，绝不拼接或循环覆盖。
    /// </summary>
    public static async Task<BatchCopyResult> CopyShotsToClipboardAsync(
        IReadOnlyList<Shot> shots, bool allowTempFiles, CancellationToken ct = default)
    {
        if (shots.Count > 1 && !allowTempFiles)
            return new(0, shots.Count, "当前禁止临时文件，请选择“导出所选”");
        try { return await CopyCoreAsync(shots, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error("批量复制失败", ex);
            return new(0, shots.Count, "复制失败，请检查磁盘空间和文件权限");
        }
    }

    private static async Task<BatchCopyResult> CopyCoreAsync(
        IReadOnlyList<Shot> shots,
        CancellationToken ct = default)
    {
        if (shots.Count == 0) return new BatchCopyResult(0, 0, "没有可复制的项目");

        if (shots.Count == 1)
        {
            var single = shots[0];
            if (single.Kind == ShotKind.Text)
            {
                return ClipboardService.TrySetText(single.Text ?? string.Empty, out var err)
                    ? new BatchCopyResult(1, 0, null)
                    : new BatchCopyResult(0, 1, err ?? "复制失败");
            }

            using var lease = single.Asset?.AcquireUsageLock();
            var full = single.Asset is { } asset ? await asset.GetFullImageAsync(ct) : single.GetFullImage();
            if (full is null) return new BatchCopyResult(0, 1, "原图缓存已失效");
            return ClipboardService.TrySetImage(full, out var imgErr)
                ? new BatchCopyResult(1, 0, null)
                : new BatchCopyResult(0, 1, imgErr ?? "复制失败");
        }

        var (paths, skipped) = await PrepareExportFilesAsync(shots, ct);
        if (paths.Count == 0)
            return new BatchCopyResult(0, skipped, "所有选定项目均不可用，无法复制");

        if (!ClipboardService.TrySetFileDropList(paths, out var dropErr))
            return new BatchCopyResult(0, skipped, dropErr ?? "写入剪贴板失败");

        return new BatchCopyResult(paths.Count, skipped, null);
    }

    /// <summary>弹窗选择目录并按顺序导出全部完整分辨率图片 / UTF-8 便笺（自动防重名覆盖）。</summary>
    public static async Task<(int Exported, int Skipped, string? Directory)> ExportShotsToFolderAsync(
        IReadOnlyList<Shot> shots)
    {
        if (shots.Count == 0) return (0, 0, null);

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = $"选择保存文件夹（共 {shots.Count} 项，原分辨率图片 / UTF-8 文本，自动避开重名）",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return (0, 0, null);

        var dir = dialog.SelectedPath;
        var exported = 0;
        var skipped = 0;

        for (var i = 0; i < shots.Count; i++)
        {
            var shot = shots[i];
            var seq = (i + 1).ToString("D2");
            try
            {
                if (shot.Kind == ShotKind.Text)
                {
                    var path = StackExpandLayout.BuildUniqueFilePath(
                        dir, $"note-{shot.CreatedAt:yyyyMMdd-HHmmss}-{seq}", ".txt", File.Exists);
                    await File.WriteAllTextAsync(path, shot.Text ?? string.Empty, new UTF8Encoding(false));
                    exported++;
                }
                else
                {
                    using var lease = shot.Asset?.AcquireUsageLock();
                    var full = shot.Asset is { } asset ? await asset.GetFullImageAsync() : shot.GetFullImage();
                    if (full is null) { skipped++; continue; }

                    var path = StackExpandLayout.BuildUniqueFilePath(
                        dir, $"shot-{shot.CreatedAt:yyyyMMdd-HHmmss}-{seq}", ".png", File.Exists);
                    await Task.Run(() =>
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(full));
                        using var fs = File.Create(path);
                        encoder.Save(fs);
                    });
                    exported++;
                }
            }
            catch (Exception ex)
            {
                skipped++;
                Log.Error($"导出所选失败 shot={shot.Id}", ex);
            }
        }

        return (exported, skipped, dir);
    }

    /// <summary>
    /// 构筑批量拖拽叠层缩略图虚影：无论选中 2 张还是 100 张，最多只绘制 3 层错叠缩略图 + 右上角蓝色数量胶囊，
    /// 不生成全部图片的拖拽位图，不抢焦点不参与命中测试。
    /// </summary>
    public static UIElement BuildStackedGhostVisual(
        IReadOnlyList<Shot> shots,
        out double totalWidthDip,
        out double totalHeightDip)
    {
        const double cardW = 148;
        const double cardH = 98;
        var layers = Math.Clamp(shots.Count, 1, 3);
        totalWidthDip = cardW + 20;
        totalHeightDip = cardH + 18;

        var root = new Grid
        {
            Width = totalWidthDip,
            Height = totalHeightDip,
            IsHitTestVisible = false,
        };

        // 从最底层（索引 layers-1）到顶层（索引 0）错层绘制最多 3 张缩略图
        for (var layer = layers - 1; layer >= 0; layer--)
        {
            var shot = shots[layer];
            var card = new Border
            {
                Width = cardW,
                Height = cardH,
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(layer * 6, 4 + layer * 5, 0, 0),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform((layer - 1) * 1.4),
            };

            if (shot.Kind == ShotKind.Image)
            {
                var thumb = shot.Asset is { } media ? media.GetThumbnail(320, 320, PegCrop.None) : shot.GetFullImage();
                if (thumb is not null)
                {
                    card.Child = new Image
                    {
                        Source = thumb,
                        Stretch = Stretch.UniformToFill,
                        Width = cardW,
                        Height = cardH,
                    };
                }
            }
            else
            {
                var scheme = NotePalette.Get(NotePalette.NormalizeKey(shot.NoteColorKey));
                card.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(scheme.BaseHex));
                card.Child = new TextBlock
                {
                    Text = NoteTextPolicy.BuildCardPreviewText(shot.Text),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(10, 8, 10, 8),
                    Foreground = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
                };
            }

            root.Children.Add(card);
        }

        // 右上角蓝色数量胶囊
        if (shots.Count >= 2)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(11),
                MinWidth = 22,
                Height = 22,
                Padding = new Thickness(6, 0, 6, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 2, 0),
                Child = new TextBlock
                {
                    Text = shots.Count.ToString(),
                    Foreground = Brushes.White,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            };
            root.Children.Add(badge);
        }

        return root;
    }

    /// <summary>启动时清理 24 小时前的过期批量导出子目录，避免剪贴板有效期内误删。</summary>
    public static int CleanOldExports(int maxAgeHours = 24)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(BatchExportDir)) return 0;
            var cutoff = DateTime.Now.AddHours(-maxAgeHours);
            // 剪贴板仍引用的文件可能跨会话粘贴；读取失败时本轮不清理。
            var referenced = System.Windows.Clipboard.GetFileDropList().Cast<string>()
                .Select(Path.GetDirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.EnumerateDirectories(BatchExportDir))
            {
                try
                {
                    if (!referenced.Contains(dir) && Directory.GetLastWriteTime(dir) < cutoff
                        && (Path.GetFileName(dir).StartsWith("b-") || Path.GetFileName(dir).StartsWith("d-"))
                        && !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    {
                        Directory.Delete(dir, recursive: true);
                        removed++;
                    }
                }
                catch { /* 被外部进程占用时跳过 */ }
            }
        }
        catch { }
        return removed;
    }
}
