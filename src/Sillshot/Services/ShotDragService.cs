using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 把相框拖出去：位图 + （可选的）临时 PNG 文件。条子窗口没有实体背景、靠 region 决定
/// 可点区域，所以拖拽期间谁要显示“垃圾桶”由 <see cref="DragStarted"/> 通知，拖完
/// <see cref="DragEnded"/> 收走。
/// </summary>
public static class ShotDragService
{
    private const int CleanupAgeHours = 24;

    /// <summary>
    /// 一次整组拖出最多铺多少个文件：CF_HDROP 挂太多条时资源管理器会截断或直接拒绝，
    /// 30 是实测稳定上限（组内设置的最大张数也是 30，两者对齐）。
    /// </summary>
    private const int MaxGroupDragFiles = 30;

    /// <summary>
    /// 拖拽数据里的"这是哪一张"私有格式（v1.2.6 P2-1）。
    ///
    /// CF_HDROP / CF_DIB / PNG 都只描述"内容"，落点方拿不到它对应相框上的哪一条，
    /// 也就没法把"相框 A 拖到相框 B 上"翻译成成组。补一个私有格式即可，
    /// 其他程序会忽略不认识的格式，不影响拖到浏览器/资源管理器/输入框。
    /// </summary>
    public const string ShotIdFormat = "Pixline.ShotId";

    /// <summary>从拖拽数据里读回被拖的 shot id；不是本程序拖的、或格式不对都返回 null。</summary>
    public static Guid? ReadShotId(IDataObject? data)
    {
        if (data is null) return null;
        try
        {
            if (!data.GetDataPresent(ShotIdFormat)) return null;
            return data.GetData(ShotIdFormat) is string raw && Guid.TryParse(raw, out var id) ? id : null;
        }
        catch
        {
            // 拖拽数据由外部进程提供，GetData 可能因为剪贴板所有者已退出而抛异常。
            return null;
        }
    }

    /// <summary>拖拽开始时触发，参数是这次拖的截图 id。</summary>
    public static event Action<Guid>? DragStarted;
    /// <summary>DoDragDrop 返回（无论落在哪）后触发。</summary>
    public static event Action? DragEnded;

    /// <summary>正在拖的截图 id；没在拖时为 null。垃圾桶靠它决定接不接。</summary>
    public static Guid? CurrentShotId { get; private set; }

    /// <summary>正在拖的叠放组 id；整组拖拽时非 null（v1.2.5）。垃圾桶据此整组接住。</summary>
    public static Guid? CurrentGroupId { get; private set; }

    /// <summary>是否有 OLE 拖拽在进行（绳层收起闸门据此冻结自动收起）。</summary>
    public static bool IsBatchDragging { get; private set; }
    private static bool _interruptRequested;
    internal static void Interrupt() => _interruptRequested = IsDragging;
    public static bool IsDragging => IsBatchDragging || CurrentShotId is not null || CurrentGroupId is not null;

    public static string CacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pixline", "cache");

    /// <summary>把位图写成 PNG 供资源管理器/浏览器接收；返回文件路径。</summary>
    public static string WriteTemp(BitmapSource image)
    {
        ArgumentNullException.ThrowIfNull(image);

        Directory.CreateDirectory(CacheDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
        var path = Path.Combine(CacheDir, $"shot-{stamp}.png");
        // 同一毫秒里连开两次（双击/拖拽）就加序号，绝不覆盖前一个文件。
        for (var i = 1; File.Exists(path); i++)
        {
            path = Path.Combine(CacheDir, $"shot-{stamp}-{i}.png");
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    /// <summary>把便笺文本写成 UTF-8 .txt 供资源管理器/文本编辑器接收；返回文件路径。</summary>
    public static string WriteTextTemp(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        Directory.CreateDirectory(CacheDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
        var path = Path.Combine(CacheDir, $"note-{stamp}.txt");
        for (var i = 1; File.Exists(path); i++)
        {
            path = Path.Combine(CacheDir, $"note-{stamp}-{i}.txt");
        }

        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// 按 id 从 store 重新取截图再拖——拖拽期间 store 可能已经把它淘汰/撤回了。
    /// 临时文件写不出来时只丢位图，拖拽本身仍然成立。
    /// 支持可选透明虚影窗口（通过 GiveFeedback 零滞后更新物理坐标与倾斜角，Esc 取消回弹）。
    /// </summary>
    public static DragDropEffects Drag(
        DependencyObject source,
        Guid shotId,
        ShotStore store,
        bool allowTempFile,
        Sillshot.Line.DragGhostWindow? ghost = null,
        int? originScreenPxX = null,
        int? originScreenPxY = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(store);

        var shot = store.Shots.FirstOrDefault(s => s.Id == shotId);
        if (shot is null)
        {
            ghost?.ForceCloseImmediate();
            Log.Info($"拖拽忽略：shot={shotId} 已不在架上");
            return DragDropEffects.None;
        }

        _interruptRequested = false;
        CurrentShotId = shotId;
        Stream? png = null;
        bool cancelledByEsc = false;
        DragDropEffects finalEffects = DragDropEffects.None;
        using var lease = shot.Asset?.AcquireUsageLock();

        GiveFeedbackEventHandler? feedbackHandler = null;
        QueryContinueDragEventHandler? queryHandler = null;
        if (ghost is not null && source is UIElement uiSource)
        {
            feedbackHandler = (_, args) =>
            {
                if (Interop.NativeMethods.GetCursorPos(out var pt))
                    ghost.UpdateAtCursor(pt.X, pt.Y);
                args.UseDefaultCursors = true;
                args.Handled = true;
            };
            queryHandler = (_, args) =>
            {
                if (args.EscapePressed || _interruptRequested)
                {
                    cancelledByEsc = true;
                    args.Action = DragAction.Cancel;
                    args.Handled = true;
                }
            };
            uiSource.GiveFeedback += feedbackHandler;
            uiSource.QueryContinueDrag += queryHandler;
        }

        try
        {
            DragStarted?.Invoke(shotId);

            var data = new DataObject();

            // 先挂私有 id 格式：落点如果也是本程序的相框，就能据此成组（P2-1）；
            // 别的程序不认识这个格式会直接忽略，不影响原有拖放行为。
            data.SetData(ShotIdFormat, shot.Id.ToString());

            // 文本便笺：提供完整 Unicode 文本（拖进聊天框/编辑器直接粘贴）+ 可选 .txt 文件（拖到桌面/文件夹直接落盘）。
            if (shot.Kind == ShotKind.Text)
            {
                var fullText = shot.Text ?? string.Empty;
                data.SetText(fullText);

                if (allowTempFile)
                {
                    try
                    {
                        if (shot.TempPath is null || !File.Exists(shot.TempPath))
                            shot.TempPath = WriteTextTemp(fullText);
                        data.SetFileDropList(new StringCollection { shot.TempPath });
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"写单张便笺临时文件失败（降级纯文本）shot={shot.Id}: {ex.Message}");
                    }
                }

                finalEffects = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
                Log.Info($"拖出结束(文本) shot={shot.Id} effects={finalEffects} esc={cancelledByEsc}");
                return finalEffects;
            }

            var fullImage = shot.GetFullImage();
            if (fullImage is null)
            {
                Log.Error($"拖出忽略：shot={shot.Id} 原图不可用");
                return DragDropEffects.None;
            }

            data.SetImage(fullImage);

            // 浏览器/网页上传框更认 image/png 这一口；多给一份不吃亏。
            try
            {
                var buffer = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(fullImage));
                encoder.Save(buffer);
                buffer.Position = 0;
                png = buffer;
                data.SetData("PNG", png, false);
            }
            catch (Exception ex)
            {
                Log.Debug($"准备 PNG 拖拽数据失败：{ex.Message}");
            }

            if (allowTempFile)
            {
                try
                {
                    // 优先复用统一存储层已有的无损 PNG 原图，避免重复编码。
                    var reusePath = shot.Asset?.GetOrCreateDragFile(true);
                    if (!string.IsNullOrEmpty(reusePath) && File.Exists(reusePath))
                    {
                        shot.TempPath = reusePath;
                    }
                    else if (shot.TempPath is null || !File.Exists(shot.TempPath))
                    {
                        shot.TempPath = WriteTemp(fullImage);
                        Log.Debug($"拖拽临时文件已重建 shot={shot.Id} path={shot.TempPath}");
                    }

                    data.SetFileDropList(new StringCollection { shot.TempPath });
                }
                catch (Exception ex)
                {
                    // 缓存目录不可写（沙箱/权限）时退回只拖位图，不能连拖都拖不动。
                    Log.Error($"写拖拽临时文件失败，退回只拖位图 shot={shot.Id}", ex);
                }
            }

            finalEffects = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
            Log.Info($"拖出结束 shot={shot.Id} effects={finalEffects} esc={cancelledByEsc}");
            return finalEffects;
        }
        catch (Exception ex)
        {
            Log.Error($"拖出失败 shot={shot.Id}", ex);
            return DragDropEffects.None;
        }
        finally
        {
            if (source is UIElement uiSrc)
            {
                if (feedbackHandler is not null) uiSrc.GiveFeedback -= feedbackHandler;
                if (queryHandler is not null) uiSrc.QueryContinueDrag -= queryHandler;
            }
            if (ghost is not null)
            {
                bool accepted = !cancelledByEsc && finalEffects != DragDropEffects.None;
                ghost.FinishAndClose(accepted, originScreenPxX, originScreenPxY);
            }
            png?.Dispose();
            CurrentShotId = null;
            DragEnded?.Invoke();
        }
    }

    /// <summary>
    /// 整组拖出（v1.2.5）：收起态叠组按住下拽 → 组内全部条目进一个 DataObject。
    /// 支持可选透明虚影窗口跟随，原图集始终留在晾衣绳上不被移除。
    /// </summary>
    public static DragDropEffects DragStack(
        DependencyObject source,
        Guid groupId,
        ShotStore store,
        bool allowTempFile,
        Sillshot.Line.DragGhostWindow? ghost = null,
        int? originScreenPxX = null,
        int? originScreenPxY = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(store);

        var members = store.GetGroup(groupId);
        if (members.Count == 0)
        {
            ghost?.ForceCloseImmediate();
            Log.Info($"拖拽忽略：group={groupId} 已不在架上");
            return DragDropEffects.None;
        }

        _interruptRequested = false;
        CurrentGroupId = groupId;
        var pngs = new List<Stream>();
        bool cancelledByEsc = false;
        DragDropEffects finalEffects = DragDropEffects.None;

        GiveFeedbackEventHandler? feedbackHandler = null;
        QueryContinueDragEventHandler? queryHandler = null;
        if (ghost is not null && source is UIElement uiSource)
        {
            feedbackHandler = (_, args) =>
            {
                if (Interop.NativeMethods.GetCursorPos(out var pt))
                    ghost.UpdateAtCursor(pt.X, pt.Y);
                args.UseDefaultCursors = true;
                args.Handled = true;
            };
            queryHandler = (_, args) =>
            {
                if (args.EscapePressed || _interruptRequested)
                {
                    cancelledByEsc = true;
                    args.Action = DragAction.Cancel;
                    args.Handled = true;
                }
            };
            uiSource.GiveFeedback += feedbackHandler;
            uiSource.QueryContinueDrag += queryHandler;
        }

        try
        {
            DragStarted?.Invoke(members[0].Id);

            var data = new DataObject();

            if (members[0].Kind == ShotKind.Text)
            {
                data.SetText(string.Join("\r\n", members.Select(m => m.Text ?? string.Empty)));

                var files = new StringCollection();
                var skipped = 0;
                if (allowTempFile)
                {
                    foreach (var shot in members)
                    {
                        if (files.Count >= MaxGroupDragFiles) { skipped++; continue; }
                        try
                        {
                            if (shot.TempPath is null || !File.Exists(shot.TempPath))
                                shot.TempPath = WriteTextTemp(shot.Text ?? string.Empty);
                            files.Add(shot.TempPath);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"写便笺临时文件失败（组拖降级单文本）shot={shot.Id}", ex);
                        }
                    }
                }
                if (files.Count > 0) data.SetFileDropList(files);
                if (skipped > 0)
                    Log.Info($"整组拖出：文件列表按上限截断 group={groupId} 上限={MaxGroupDragFiles} 跳过={skipped}");

                finalEffects = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
                Log.Info($"整组拖出结束(文本) group={groupId} n={members.Count} effects={finalEffects} esc={cancelledByEsc}");
                return finalEffects;
            }

            var imageFiles = new StringCollection();
            BitmapSource? top = null;
            var imageSkipped = 0;
            var leases = new List<IDisposable>();
            try
            {
                foreach (var shot in members)
                {
                    if (shot.Kind != ShotKind.Image) continue;
                    if (shot.Asset is not null) leases.Add(shot.Asset.AcquireUsageLock());
                    top ??= shot.GetFullImage();
                    if (!allowTempFile) continue;
                    if (imageFiles.Count >= MaxGroupDragFiles) { imageSkipped++; continue; }
                    try
                    {
                        var reusePath = shot.Asset?.GetOrCreateDragFile(true);
                        if (!string.IsNullOrEmpty(reusePath) && File.Exists(reusePath))
                        {
                            shot.TempPath = reusePath;
                        }
                        else if (shot.TempPath is null || !File.Exists(shot.TempPath))
                        {
                            var full = shot.GetFullImage();
                            if (full is not null) shot.TempPath = WriteTemp(full);
                        }
                        if (!string.IsNullOrEmpty(shot.TempPath) && File.Exists(shot.TempPath))
                            imageFiles.Add(shot.TempPath);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"写组拖临时 PNG 失败（该张降级位图）shot={shot.Id}", ex);
                    }
                }
                if (imageFiles.Count > 0) data.SetFileDropList(imageFiles);
                if (imageSkipped > 0)
                    Log.Info($"整组拖出：文件列表按上限截断 group={groupId} 上限={MaxGroupDragFiles} 跳过={imageSkipped}");
                if (top is not null)
                {
                    data.SetImage(top);
                    try
                    {
                        var buffer = new MemoryStream();
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(top));
                        encoder.Save(buffer);
                        buffer.Position = 0;
                        pngs.Add(buffer);
                        data.SetData("PNG", buffer, false);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"准备组拖 PNG 流失败：{ex.Message}");
                    }
                }

                finalEffects = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
                Log.Info($"整组拖出结束 group={groupId} n={members.Count} effects={finalEffects} esc={cancelledByEsc}");
                return finalEffects;
            }
            finally
            {
                foreach (var l in leases) l.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"整组拖出失败 group={groupId}", ex);
            return DragDropEffects.None;
        }
        finally
        {
            if (source is UIElement uiSrc)
            {
                if (feedbackHandler is not null) uiSrc.GiveFeedback -= feedbackHandler;
                if (queryHandler is not null) uiSrc.QueryContinueDrag -= queryHandler;
            }
            if (ghost is not null)
            {
                bool accepted = !cancelledByEsc && finalEffects != DragDropEffects.None;
                ghost.FinishAndClose(accepted, originScreenPxX, originScreenPxY);
            }
            foreach (var s in pngs) s.Dispose();
            CurrentGroupId = null;
            DragEnded?.Invoke();
        }
    }

    /// <summary>清掉 24 小时前的临时 PNG/便笺 .txt；启动时调一次。被占用删不掉的留着下次再说。</summary>
    public static int CleanCache()
    {
        try
        {
            BatchExportService.CleanOldExports(CleanupAgeHours);
            if (!Directory.Exists(CacheDir)) return 0;

            var cutoff = DateTime.Now.AddHours(-CleanupAgeHours);
            var deleted = 0;
            // 截图 PNG + 便笺 .txt 一起清。
            foreach (var pattern in new[] { "shot-*.png", "note-*.txt" })
            {
                foreach (var file in Directory.EnumerateFiles(CacheDir, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                        {
                            File.Delete(file);
                            deleted++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"删除缓存失败 {Path.GetFileName(file)}: {ex.Message}");
                    }
                }
            }

            Log.Info($"清理截图/便笺缓存：删除 {deleted} 个 {CleanupAgeHours}h 前的临时文件");

            return deleted;
        }
        catch (Exception ex)
        {
            Log.Error("清理截图缓存失败", ex);
            return 0;
        }
    }

    /// <summary>
    /// 统一批量拖出（供 Ctrl 多选批量导出、收起图集整组拖出、展开图集公共夹子整组拖出共用）：
    /// - 所有导出文件均写入独立安全导出副本目录，绝不将唯一原始缓存暴露给可能移动源文件的外部目标；
    /// - 仅允许 DragDropEffects.Copy，原图集与原卡片始终留在晾衣绳上；
    /// - 支持最多 3 层叠放缩略图 + 右上角数量胶囊虚影，拖拽结束或 Esc 取消立即销毁虚影。
    /// </summary>
    public static async Task<DragDropEffects> DragShotsBatchAsync(
        DependencyObject source,
        IReadOnlyList<Shot> shots,
        bool allowTempFile, Action<string> hint,
        Sillshot.Line.DragGhostWindow? ghost = null,
        int? originScreenPxX = null,
        int? originScreenPxY = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (shots is null || shots.Count == 0)
        {
            ghost?.ForceCloseImmediate();
            return DragDropEffects.None;
        }

        if (!allowTempFile || IsDragging)
        {
            ghost?.ForceCloseImmediate();
            if (!allowTempFile) hint("当前禁止临时文件，请使用右键导出");
            return DragDropEffects.None;
        }
        _interruptRequested = false;
        IsBatchDragging = true;
        bool cancelledByEsc = false;
        DragDropEffects finalEffects = DragDropEffects.None;
        var leases = new List<IDisposable>();

        GiveFeedbackEventHandler? feedbackHandler = null;
        QueryContinueDragEventHandler? queryHandler = null;
        if (ghost is not null && source is UIElement uiSource)
        {
            feedbackHandler = (_, args) =>
            {
                if (Interop.NativeMethods.GetCursorPos(out var pt))
                    ghost.UpdateAtCursor(pt.X, pt.Y);
                args.UseDefaultCursors = true;
                args.Handled = true;
            };
            queryHandler = (_, args) =>
            {
                if (args.EscapePressed || _interruptRequested)
                {
                    cancelledByEsc = true;
                    args.Action = DragAction.Cancel;
                    args.Handled = true;
                }
            };
            uiSource.GiveFeedback += feedbackHandler;
            uiSource.QueryContinueDrag += queryHandler;
        }

        try
        {
            DragStarted?.Invoke(shots[0].Id);
            foreach (var s in shots)
            {
                if (s.Asset is not null) leases.Add(s.Asset.AcquireUsageLock());
            }

            using var cancel = new System.Threading.CancellationTokenSource();
            bool Released() => _interruptRequested || Interop.NativeMethods.GetAsyncKeyState(1) >= 0 ||
                Interop.NativeMethods.GetAsyncKeyState(0x1B) < 0 ||
                source is UIElement element && !element.IsVisible;
            var follow = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            follow.Tick += (_, _) =>
            {
                if (Released()) { cancel.Cancel(); return; }
                if (Interop.NativeMethods.GetCursorPos(out var mouse)) ghost?.UpdateAtCursor(mouse.X, mouse.Y);
            };
            var data = new DataObject();
            follow.Start();
            try
            {
                var (files, skipped) = await BatchExportService.PrepareExportFilesAsync(shots, cancel.Token);
                if (cancel.IsCancellationRequested || Released())
                {
                    BatchExportService.DiscardUnpublished(files);
                    return DragDropEffects.None;
                }
                if (skipped != 0 || files.Count != shots.Count)
                {
                    BatchExportService.DiscardUnpublished(files);
                    hint($"有 {skipped} 项不可用，已取消批量拖出");
                    return DragDropEffects.None;
                }
                data.SetFileDropList(files);
            }
            finally { follow.Stop(); }

            finalEffects = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
            Log.Info($"批量拖出结束 n={shots.Count} effects={finalEffects} esc={cancelledByEsc}");
            return finalEffects;
        }
        catch (OperationCanceledException) { return DragDropEffects.None; }
        catch (Exception ex)
        {
            hint("批量拖出失败，请检查文件权限和磁盘空间");
            Log.Error("批量拖出失败", ex);
            return DragDropEffects.None;
        }
        finally
        {
            if (source is UIElement uiSrc)
            {
                if (feedbackHandler is not null) uiSrc.GiveFeedback -= feedbackHandler;
                if (queryHandler is not null) uiSrc.QueryContinueDrag -= queryHandler;
            }
            if (ghost is not null)
            {
                bool accepted = !cancelledByEsc && finalEffects != DragDropEffects.None;
                ghost.FinishAndClose(accepted, originScreenPxX, originScreenPxY);
            }
            foreach (var l in leases) l.Dispose();
            IsBatchDragging = false;
            DragEnded?.Invoke();
        }
    }
}
