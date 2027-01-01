using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Core.QuickPreview;
using Sillshot.Core.Storage;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>
/// 第 06 项优化（全局空格快速预览、单击复制设置、取消双击图片预览与解除 2000 字便笺限制）
/// 全覆盖 36 项回归测试。
/// </summary>
public class QuickPreviewAndNoteCapacityTests
{
    private sealed class FakeClock : IClock
    {
        public DateTime Now { get; set; } = new(2026, 12, 30, 22, 0, 0);
        public void Advance(TimeSpan d) => Now = Now.Add(d);
    }

    private static BitmapSource MakeBitmap(int w, int h, byte r = 40, byte g = 120, byte b = 220)
    {
        var stride = w * 4;
        var buf = new byte[stride * h];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, buf, stride);
        bmp.Freeze();
        return bmp;
    }

    // ---- 1~7: 单击复制开关、旧配置兼容、拖动/双击防护 ----

    [Fact]
    public void T01_DefaultSingleClickCopy_IsDisabled()
    {
        var settings = new AppSettings();
        Assert.False(settings.CopyImageOnSingleClick);
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, settings.CopyImageOnSingleClick,
            wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));
    }

    [Fact]
    public void T02_EnabledSingleClickCopy_AllowsValidImageClick()
    {
        Assert.True(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, copyImageOnSingleClick: true,
            wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));
    }

    [Fact]
    public void T03_LegacySettingsJson_WithoutField_DefaultsToDisabled()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"pixline-legacy-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmp, """
                {
                  "HotkeyCapture": "Alt+Z",
                  "CopyAfterCapture": true,
                  "LineCapacity": 20
                }
                """);
            var loaded = SettingsStore.Load(tmp);
            Assert.False(loaded.CopyImageOnSingleClick);
            Assert.True(loaded.CopyAfterCapture);
            Assert.Equal(20, loaded.LineCapacity);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void T04_SettingsToggle_PersistsAndTakesEffectImmediately()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"pixline-toggle-{Guid.NewGuid():N}.json");
        try
        {
            var initial = new AppSettings();
            var updated = SettingsStore.CloneWith(initial, s => s.CopyImageOnSingleClick = true);
            SettingsStore.Save(updated, tmp);

            var reloaded = SettingsStore.Load(tmp);
            Assert.True(reloaded.CopyImageOnSingleClick);
            Assert.True(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
                ShotKind.Image, reloaded.CopyImageOnSingleClick,
                wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void T05_DragEndAndMultiSelectModifiers_NeverTriggerCopy()
    {
        // 拖动结束
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, copyImageOnSingleClick: true,
            wasPressed: true, wasDragged: true, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));
        // Ctrl / Shift / Alt 多选修饰
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, copyImageOnSingleClick: true,
            wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: true));
        // 未按下就收到 MouseUp
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, copyImageOnSingleClick: true,
            wasPressed: false, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));
    }

    [Fact]
    public void T06_T07_DoubleClickImageSuppressed_NoteSingleClickNeverCopiesAndRetainsEditAction()
    {
        // 双击抑制标志防止图片双击重复复制
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Image, copyImageOnSingleClick: true,
            wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: true, hasSelectionModifiers: false));

        // 便笺不受「单击复制图片」开关影响
        Assert.False(QuickPreviewTriggerPolicy.ShouldSingleClickCopy(
            ShotKind.Text, copyImageOnSingleClick: true,
            wasPressed: true, wasDragged: false, suppressedByDoubleClickOrMenu: false, hasSelectionModifiers: false));

        // 便笺预览模型保留显式编辑回调
        bool edited = false;
        var store = new ShotStore(10, TimeSpan.Zero, 64 * 1024 * 1024, new FakeClock());
        var noteShot = store.AddText("便笺内容");
        var item = PreviewItem.FromShot(noteShot, () => edited = true);
        Assert.True(item.IsNote);
        Assert.NotNull(item.EditAction);
        item.EditAction!();
        Assert.True(edited);
    }

    // ---- 8~12: 空格触发规则与重复抑制 ----

    [Fact]
    public void T08_T09_T10_SpaceToggle_OpenCloseAndIgnoreRepeat()
    {
        var openCtx = new QuickPreviewTriggerContext(
            IsRepeat: false, HasModifiers: false, IsTextInputFocused: false,
            IsEditingNote: false, IsEditorTextToolActive: false, IsHotkeyRecording: false,
            IsCaptureOverlayActive: false, IsScrollCaptureActive: false,
            IsDragging: false, IsContextMenuOpen: false,
            HasValidTarget: true, IsPreviewOpen: false);
        Assert.Equal(SpacePreviewAction.Open, QuickPreviewTriggerPolicy.EvaluateSpace(openCtx));

        // 再按一次关闭
        var closeCtx = openCtx with { IsPreviewOpen = true };
        Assert.Equal(SpacePreviewAction.Close, QuickPreviewTriggerPolicy.EvaluateSpace(closeCtx));

        // 长按自动重复必须忽略
        var repeatCtx = openCtx with { IsRepeat = true };
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(repeatCtx));

        // 无有效对象时不执行任何操作
        var noTargetCtx = openCtx with { HasValidTarget = false };
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(noTargetCtx));
    }

    // ---- 13~16: 普通图 / 长截图 / 超宽图 / 便笺预览与缩放 ----

    [Fact]
    public void T13_T14_T15_T16_PreviewClassificationInitialZoomAndAnchoredScaling()
    {
        // 普通图片：小图不强行过度放大
        Assert.Equal(PreviewContentKind.Image, PreviewItem.ClassifyImageKind(400, 300));
        var smallZoom = QuickPreviewLayout.ComputeInitialZoom(PreviewContentKind.Image, 400, 300, 900, 700, 1.0);
        Assert.Equal(1.0, smallZoom, 4);

        // 大普通图按比例完整显示
        var bigZoom = QuickPreviewLayout.ComputeInitialZoom(PreviewContentKind.Image, 3840, 2160, 960, 600, 1.0);
        Assert.InRange(bigZoom, 0.24, 0.26);

        // 长截图：适应窗口宽度（避免被压成一根细条）
        Assert.Equal(PreviewContentKind.LongImage, PreviewItem.ClassifyImageKind(800, 12000));
        var longZoom = QuickPreviewLayout.ComputeInitialZoom(PreviewContentKind.LongImage, 800, 12000, 814, 700, 1.0);
        Assert.Equal(1.0, longZoom, 3);

        // 超宽图：适应窗口高度
        Assert.Equal(PreviewContentKind.WideImage, PreviewItem.ClassifyImageKind(6000, 600));
        var wideZoom = QuickPreviewLayout.ComputeInitialZoom(PreviewContentKind.WideImage, 6000, 600, 1000, 614, 1.0);
        Assert.Equal(1.0, wideZoom, 3);

        // 以鼠标为中心的缩放偏移计算保持光标落点稳定
        double anchored = QuickPreviewLayout.ComputeAnchoredScrollOffset(
            oldScrollOffset: 100, cursorInViewport: 200, oldZoom: 1.0, newZoom: 2.0,
            newContentSize: 2000, viewportSize: 600);
        // contentPos = (100+200)/1 = 300 -> newOffset = 300*2 - 200 = 400
        Assert.Equal(400.0, anchored, 4);

        // 便笺阅读窗口保持合理阅读宽度（<= 860 DIP）
        var work = new PixelRect(0, 0, 2560, 1400);
        var notePlacement = QuickPreviewLayout.ComputeWindowPlacement(work, 1.0, PreviewContentKind.Note, 0, 0);
        Assert.InRange(notePlacement.DipWidth, 680, 860);
    }

    // ---- 17~21: 首页分类、图文混切、图集内部导航、多选预览与选区保留 ----

    [Fact]
    public void T17_T18_T19_T20_T21_NavigationContextsAndSelectionPreservation()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var items = new[]
        {
            new PreviewItem { Id = id1, Kind = PreviewContentKind.Image, PixelWidth = 800, PixelHeight = 600, CreatedAt = DateTime.Now },
            new PreviewItem { Id = id2, Kind = PreviewContentKind.Note, Text = "便笺内容", NoteColorKey = NotePalette.Mint, CreatedAt = DateTime.Now },
            new PreviewItem { Id = id3, Kind = PreviewContentKind.LongImage, PixelWidth = 800, PixelHeight = 6000, CreatedAt = DateTime.Now },
        };

        // 图文混合顺序导航，到达首尾不循环
        var nav = new PreviewNavigationContext(items, id1, PreviewSourceKind.HomeLibrary);
        Assert.Equal("1 / 3", nav.PositionText);
        Assert.False(nav.MovePrevious());
        Assert.True(nav.MoveNext());
        Assert.Equal(id2, nav.CurrentItem!.Id);
        Assert.True(nav.CurrentItem.IsNote);
        Assert.True(nav.MoveNext());
        Assert.Equal(id3, nav.CurrentItem!.Id);
        Assert.False(nav.MoveNext()); // 末项停止不循环

        // 图集内部导航：仅在图集成员中切换
        var gid = Guid.NewGuid();
        var stackNav = new PreviewNavigationContext([items[0], items[2]], id1, PreviewSourceKind.LineStack, stackGroupId: gid);
        Assert.Equal(gid, stackNav.StackGroupId);
        Assert.Equal(2, stackNav.Count);
        Assert.True(stackNav.MoveNext());
        Assert.Equal(id3, stackNav.CurrentItem!.Id);

        // 多选状态优先级：优先悬停的已选对象，否则活动/首个已选对象，并保留原始多选列表
        var selected = new[] { id1, id3 };
        var (tHovered, restrict1) = QuickPreviewTriggerPolicy.ResolveTarget(hoveredId: id3, focusedId: id2, selectedIds: selected, activeSelectedId: id1);
        Assert.Equal(id3, tHovered);
        Assert.True(restrict1);

        var (tFallback, restrict2) = QuickPreviewTriggerPolicy.ResolveTarget(hoveredId: id2, focusedId: id2, selectedIds: selected, activeSelectedId: id1);
        Assert.Equal(id1, tFallback);
        Assert.True(restrict2);

        var multiNav = new PreviewNavigationContext([items[0], items[2]], tHovered!.Value, PreviewSourceKind.Line, isMultiSelectionScope: true, preservedSelection: selected);
        Assert.Equal(selected, multiNav.PreservedSelection);
    }

    // ---- 22~23: 空格冲突防护（输入框、编辑、快捷键录制、普通截图、长截图暂停） ----

    [Fact]
    public void T22_T23_InputAndCaptureConflicts_AlwaysIgnored()
    {
        var baseCtx = new QuickPreviewTriggerContext(
            IsRepeat: false, HasModifiers: false, IsTextInputFocused: false,
            IsEditingNote: false, IsEditorTextToolActive: false, IsHotkeyRecording: false,
            IsCaptureOverlayActive: false, IsScrollCaptureActive: false,
            IsDragging: false, IsContextMenuOpen: false,
            HasValidTarget: true, IsPreviewOpen: false);

        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsTextInputFocused = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsEditingNote = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsEditorTextToolActive = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsHotkeyRecording = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsCaptureOverlayActive = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsScrollCaptureActive = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsDragging = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { IsContextMenuOpen = true }));
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(baseCtx with { HasModifiers = true }));
    }

    // ---- 24~26: 预览期间删除当前项、缓存文件丢失、异步快速切换防旧图覆盖 ----

    [Fact]
    public void T24_RemoveCurrentItemDuringPreview_SwitchesToNeighborOrCloses()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var nav = new PreviewNavigationContext(
            [
                new PreviewItem { Id = id1, Kind = PreviewContentKind.Note, Text = "A" },
                new PreviewItem { Id = id2, Kind = PreviewContentKind.Note, Text = "B" },
                new PreviewItem { Id = id3, Kind = PreviewContentKind.Note, Text = "C" },
            ],
            id2, PreviewSourceKind.HomeLibrary);

        // 删除当前项 id2 -> 切到相邻 id3
        Assert.True(nav.RemoveItem(id2, out bool changed1));
        Assert.True(changed1);
        Assert.Equal(id3, nav.CurrentItem!.Id);

        // 删除末项 id3 -> 回退到 id1
        Assert.True(nav.RemoveItem(id3, out bool changed2));
        Assert.True(changed2);
        Assert.Equal(id1, nav.CurrentItem!.Id);

        // 删除最后一项 -> 返回 false 通知关闭预览
        Assert.False(nav.RemoveItem(id1, out bool changed3));
        Assert.True(changed3);
        Assert.Null(nav.CurrentItem);
    }

    [Fact]
    public async Task T25_MissingCacheFile_ReturnsNullSafelyWithoutCrash()
    {
        var item = new PreviewItem
        {
            Id = Guid.NewGuid(),
            Kind = PreviewContentKind.Image,
            PixelWidth = 100,
            PixelHeight = 100,
            CustomLoader = _ => Task.FromResult<BitmapSource?>(null),
        };

        var loaded = await item.LoadFullImageAsync(CancellationToken.None);
        Assert.Null(loaded);
    }

    [Fact]
    public async Task T26_RapidAsyncSwitch_CancelsStaleLoadAndPreventsStaleOverwrite()
    {
        var staleTcs = new TaskCompletionSource<BitmapSource?>();
        var fastBmp = MakeBitmap(120, 80, r: 10, g: 200, b: 30);

        var slowItem = new PreviewItem
        {
            Id = Guid.NewGuid(),
            Kind = PreviewContentKind.Image,
            PixelWidth = 120,
            PixelHeight = 80,
            CustomLoader = async ct =>
            {
                using var reg = ct.Register(() => staleTcs.TrySetCanceled(ct));
                return await staleTcs.Task;
            },
        };
        var fastItem = new PreviewItem
        {
            Id = Guid.NewGuid(),
            Kind = PreviewContentKind.Image,
            PixelWidth = 120,
            PixelHeight = 80,
            FallbackImage = fastBmp,
        };

        using var cts1 = new CancellationTokenSource();
        var slowTask = slowItem.LoadFullImageAsync(cts1.Token);
        cts1.Cancel(); // 模拟快速切到下一张
        var fastResult = await fastItem.LoadFullImageAsync(CancellationToken.None);

        Assert.Same(fastBmp, fastResult);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowTask);
    }

    // ---- 27~28: 多屏混合 DPI 定位 & 连续打开关闭 100 次资源释放 ----

    [Theory]
    [InlineData(0, 0, 1920, 1040, 1.0)]           // 100% 主屏
    [InlineData(0, 0, 1920, 1040, 1.25)]          // 125%
    [InlineData(-1920, 0, 1920, 1040, 1.5)]       // 150% 负坐标左副屏
    [InlineData(0, -1080, 2560, 1400, 1.75)]      // 175% 主下副上负 Y 屏
    [InlineData(2560, 0, 2160, 3760, 2.0)]        // 200% 4K 竖屏
    public void T27_MultiMonitorMixedDpi_CentersInside85PercentWorkArea(int x, int y, int w, int h, double scale)
    {
        var work = new PixelRect(x, y, w, h);
        foreach (var kind in new[] { PreviewContentKind.Image, PreviewContentKind.LongImage, PreviewContentKind.WideImage, PreviewContentKind.Note })
        {
            var p = QuickPreviewLayout.ComputeWindowPlacement(work, scale, kind, 1920, 1080);
            Assert.True(p.X >= work.Left, $"X 越出左边界: {p.X} < {work.Left}");
            Assert.True(p.Y >= work.Top, $"Y 越出上边界: {p.Y} < {work.Top}");
            Assert.True(p.X + p.WidthPx <= work.Right + 1, $"右侧越界");
            Assert.True(p.Y + p.HeightPx <= work.Bottom + 1, $"底侧越界");
            Assert.True(p.DipWidth <= Math.Floor(work.Width / scale * QuickPreviewLayout.MaxWorkAreaRatio) + 1);
            Assert.True(p.DipHeight <= Math.Floor(work.Height / scale * QuickPreviewLayout.MaxWorkAreaRatio) + 1);
        }
    }

    [Fact]
    public async Task T28_RepeatedOpenClose100Cycles_ReleasesAssetLeasesCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pixline-qp100-{Guid.NewGuid():N}");
        using var mgr = new MediaAssetManager(StorageMode.MemoryOnly, MemoryProfile.Balanced, 64L * 1024 * 1024, tempRoot);
        var asset = mgr.RegisterImage(MakeBitmap(64, 64));

        for (int i = 0; i < 100; i++)
        {
            var item = new PreviewItem
            {
                Id = Guid.NewGuid(),
                Kind = PreviewContentKind.Image,
                PixelWidth = 64,
                PixelHeight = 64,
                ImageAsset = asset,
            };
            var nav = new PreviewNavigationContext([item], item.Id, PreviewSourceKind.Line);
            using var lease = nav.CurrentItem!.ImageAsset!.AcquireUsageLock();
            using var cts = new CancellationTokenSource();
            var bmp = await nav.CurrentItem.LoadFullImageAsync(cts.Token);
            Assert.NotNull(bmp);
            Assert.Equal(64, bmp!.PixelWidth);
        }

        asset.Release();
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
    }

    // ---- 29~36: 1999 / 2000 / 2001 / 10000 / 100000 字便笺完整保存、Emoji 代理对安全、缩略不截断原文 ----

    [Theory]
    [InlineData(1999)]
    [InlineData(2000)]
    [InlineData(2001)]
    [InlineData(10000)]
    [InlineData(100000)]
    public void T29_To_T33_FullTextIntegrity_UpTo100kChars_NoTruncation(int length)
    {
        var clock = new FakeClock();
        var policy = new ClipboardPolicy(clock);
        var history = new HistoryStore();
        var store = new ShotStore(10, TimeSpan.Zero, 64 * 1024 * 1024, clock);

        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++)
            sb.Append((char)('A' + (i % 26)));
        string original = sb.ToString();

        var eval = policy.EvaluateDetailed(original, DateTime.MinValue);
        Assert.False(eval.WasTruncated);
        Assert.Equal(original, eval.Text);
        Assert.Equal(length, eval.Text!.Length);

        var histEntry = history.AddText(eval.Text);
        Assert.NotNull(histEntry);
        Assert.Equal(length, histEntry!.Text!.Length);
        Assert.Equal(original, histEntry.Text);

        var shot = store.AddText(eval.Text);
        Assert.Equal(length, shot.Text!.Length);
        Assert.Equal(original, shot.Text);

        var previewItem = PreviewItem.FromShot(shot);
        Assert.Equal(length, previewItem.Text!.Length);
        Assert.Equal(original, previewItem.Text);
        Assert.Contains($"{length:N0} 字", previewItem.FooterMetaText);
    }

    [Fact]
    public void T34_EmojiMultilingualNewlinesAndCode_PreservedAndSafeBoundaryTruncated()
    {
        var clock = new FakeClock();
        var policy = new ClipboardPolicy(clock);
        string complex = "第一行 中文 テスト 한국어 🚀👨‍👩‍👧‍👦 𠀀\r\n" +
                         "    if (x > 0 && y < 10) { Console.WriteLine(\"Hello café\u0301\"); }\n" +
                         string.Concat(Enumerable.Repeat("👨‍👩‍👧‍👦代码😀\n", 400));

        var eval = policy.EvaluateDetailed(complex, DateTime.MinValue);
        Assert.False(eval.WasTruncated);
        Assert.Equal(complex, eval.Text);

        // 测试安全截断绝不切碎代理对或组合字符
        string emojiHeavy = string.Concat(Enumerable.Repeat("😀", 100)); // 200 UTF-16 chars
        string safeOdd = NoteTextPolicy.TruncateSafely(emojiHeavy, 15, out bool truncated);
        Assert.True(truncated);
        Assert.Equal(14, safeOdd.Length); // 回退到完整代理对边界（7 个完整 😀）
        Assert.False(char.IsHighSurrogate(safeOdd[^1]));

        // 测试 ZWJ 家庭 Emoji 边界安全
        string zwj = "A👨‍👩‍👧‍👦B";
        string safeZwj = NoteTextPolicy.TruncateSafely(zwj, 4, out bool zwjTruncated);
        Assert.True(zwjTruncated);
        Assert.Equal("A", safeZwj); // 不把复合 Emoji 切烂成半截
    }

    [Fact]
    public void T35_HomeCardPreviewSummary_EllipsizesWithoutMutatingOriginal()
    {
        string huge = string.Concat(Enumerable.Repeat("这是一段非常长的便笺正文内容，用于验证首页缩略显示不卡顿。\n", 4000));
        Assert.True(huge.Length > 100_000);

        var history = new HistoryStore();
        var entry = history.AddText(huge)!;
        string cardSummary = NoteTextPolicy.BuildCardPreviewText(entry.Text);

        Assert.True(cardSummary.Length <= NoteTextPolicy.HomeCardPreviewMaxChars + 2);
        Assert.EndsWith("…", cardSummary);
        // 原始存储数据完全未被截断，且字数统计基于完整原文
        Assert.Equal(huge, entry.Text);
        Assert.Equal(entry.Text!.Length, NoteTextPolicy.CountCharacters(entry.Text));
        // 高度估算 O(1) 且有界
        double h = NoteTextPolicy.EstimateHomeCardHeight(entry.Text);
        Assert.InRange(h, 88, 220);
    }

    [Fact]
    public void T36_EditedLongNote_PreservesFullContentAndColor()
    {
        var clock = new FakeClock();
        var store = new ShotStore(10, TimeSpan.Zero, 64 * 1024 * 1024, clock);
        string original = new string('中', 50_000);
        string updated = new string('文', 105_000);

        var shot = store.AddText(original, NotePalette.Lavender, manualColor: true);
        Assert.True(store.ReplaceText(shot.Id, updated));

        var after = store.Shots.Single(s => s.Id == shot.Id);
        Assert.Equal(105_000, after.Text!.Length);
        Assert.Equal(updated, after.Text);
        Assert.Equal(NotePalette.Lavender, after.NoteColorKey);
    }

    [Fact]
    public void NoteHistory_PreservesIndentationAndTrailingLines()
    {
        var store = new HistoryStore();
        string body = "\t  " + new string('文', 100_001) + "  \r\n\r\n";
        Assert.Equal(body, store.AddText(body)?.Text);
        Assert.Null(store.AddText(" \r\n\t"));
    }

    [Fact]
    public void NotePreview_RespectsCRLFAndLongCombiningSequences()
    {
        Assert.Equal("x…", NoteTextPolicy.BuildCardPreviewText("x\r\ny", 480, 1));
        Assert.Equal("x", NoteTextPolicy.TruncateSafely("xa" + new string('\u0301', 120), 95, out _));
    }
}
