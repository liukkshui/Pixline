using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class HistoryExperience10Tests
{
    private static BitmapSource MakeBitmap(int w = 120, int h = 80)
    {
        var pixels = new byte[w * h * 4];
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    [Fact]
    public void BatchRemoveAndUndo_RestoresExactIdOrderTimestampAndReferenceWithoutCopying()
    {
        var history = new HistoryStore();
        var edited = new EditedStore();
        using var undo = new HistoryUndoStack();

        var bmp0 = MakeBitmap(200, 100);
        var bmp1 = MakeBitmap(300, 600);
        var e0 = history.AddImage(bmp0);
        var e1 = history.AddText("第一段便笺\n含换行与空格  ");
        var e2 = history.AddImage(bmp1);
        var ed0 = edited.Add(bmp0, e0.Id);

        // 批量移除 e0 和 e2 以及 ed0
        var removedH = history.RemoveBatchForUndo(new[] { e0.Id, e2.Id });
        var removedE = edited.RemoveBatchForUndo(new[] { ed0.Id });
        undo.Push(new HistoryUndoBatch(removedH, removedE, DateTime.UtcNow));

        Assert.Single(history.Entries);
        Assert.Equal(e1!.Id, history.Entries[0].Id);
        Assert.Empty(edited.Entries);
        Assert.True(undo.CanUndo);

        // 撤销：精确原地恢复原 ID、顺序、时间戳与同一位图引用
        var batch = undo.PopLatest()!;
        history.RestoreBatch(batch.HistoryItems);
        edited.RestoreBatch(batch.EditedItems);

        Assert.Equal(3, history.Count);
        Assert.Equal(new[] { e0.Id, e1.Id, e2.Id }, history.Entries.Select(x => x.Id).ToArray());
        Assert.Same(bmp0, history.Entries[0].GetFullImage());
        Assert.Same(bmp1, history.Entries[2].GetFullImage());
        Assert.Equal(e0.CreatedAt, history.Entries[0].CreatedAt);

        Assert.Single(edited.Entries);
        Assert.Equal(ed0.Id, edited.Entries[0].Id);
        Assert.Equal(e0.Id, edited.Entries[0].SourceHistoryId);
    }

    [Fact]
    public void UndoStack_SupportsMultiBatchLifo_AndRespectsDepthAndExpiry()
    {
        var history = new HistoryStore();
        using var undo = new HistoryUndoStack(maxDepth: 2);

        var a = history.AddText("A")!;
        var b = history.AddText("B")!;
        var c = history.AddText("C")!;

        var now = DateTime.UtcNow;
        undo.Push(new HistoryUndoBatch(history.RemoveBatchForUndo(new[] { a.Id }), Array.Empty<(EditedEntry, int)>(), now.AddMinutes(-5)));
        undo.Push(new HistoryUndoBatch(history.RemoveBatchForUndo(new[] { b.Id }), Array.Empty<(EditedEntry, int)>(), now.AddSeconds(-2)));
        undo.Push(new HistoryUndoBatch(history.RemoveBatchForUndo(new[] { c.Id }), Array.Empty<(EditedEntry, int)>(), now));

        // 深度上限 2：最早的 A 已被淘汰，只剩 B 和 C
        Assert.Equal(2, undo.BatchCount);
        Assert.Equal(c.Id, undo.PopLatest()!.HistoryItems[0].Entry.Id);
        Assert.Equal(b.Id, undo.PopLatest()!.HistoryItems[0].Entry.Id);
        Assert.Null(undo.PopLatest());

        // 过期清理
        undo.Push(new HistoryUndoBatch(new[] { (a, 0) }, Array.Empty<(EditedEntry, int)>(), now.AddMinutes(-2)));
        Assert.Equal(1, undo.PurgeExpired(now, TimeSpan.FromSeconds(30)));
        Assert.False(undo.CanUndo);
    }

    [Fact]
    public void DateGroupState_FormatsTodayYesterdayDates_AndTracksCollapsePerTab()
    {
        var today = new DateTime(2027, 1, 1);
        Assert.Equal("今天", HistoryDateGroupState.FormatDateHeader(today, today));
        Assert.Equal("昨天", HistoryDateGroupState.FormatDateHeader(today.AddDays(-1), today));
        Assert.Equal("2026年12月20日", HistoryDateGroupState.FormatDateHeader(new DateTime(2026, 12, 20), today));
        Assert.Equal("1月15日", HistoryDateGroupState.FormatDateHeader(new DateTime(2027, 1, 15), today));

        var state = new HistoryDateGroupState();
        Assert.True(state.Toggle(HistoryTabCategory.All, today));
        Assert.True(state.IsCollapsed(HistoryTabCategory.All, today));
        Assert.False(state.IsCollapsed(HistoryTabCategory.Images, today));
        Assert.False(state.IsCollapsed(HistoryTabCategory.Text, today));
        Assert.False(state.IsCollapsed(HistoryTabCategory.Edited, today));

        Assert.False(state.Toggle(HistoryTabCategory.All, today));
        Assert.False(state.IsCollapsed(HistoryTabCategory.All, today));
    }

    [Fact]
    public void ScrollAnchorMap_MaintainsIndependentTabs_AndFallsBackToNearestNeighbor()
    {
        var map = new HistoryScrollAnchorMap();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        map.Save(HistoryTabCategory.All, id1, 18.0, 240.0, new[] { id2, id3 });
        map.Save(HistoryTabCategory.Images, id3, 4.0, 620.0, new[] { id2 });

        Assert.Equal(id1, map.ResolveTargetAnchorId(HistoryTabCategory.All, new HashSet<Guid> { id1, id2, id3 }));
        // 原锚点 id1 被删除后，自动回退最近邻居 id2
        Assert.Equal(id2, map.ResolveTargetAnchorId(HistoryTabCategory.All, new HashSet<Guid> { id2, id3 }));
        // Images 分类保持独立
        Assert.Equal(id3, map.ResolveTargetAnchorId(HistoryTabCategory.Images, new HashSet<Guid> { id2, id3 }));
    }

    [Fact]
    public void LegacyConfigWithCopyImageOnSingleClick_LoadsCleanlyWithoutErrors()
    {
        const string legacyJson = """
        {
          "HotkeyCapture": "Alt+Z",
          "CopyImageOnSingleClick": true,
          "LineColorMode": "auto"
        }
        """;

        var loaded = JsonSerializer.Deserialize<AppSettings>(legacyJson);
        Assert.NotNull(loaded);
        Assert.Equal("Alt+Z", loaded!.HotkeyCapture);
    }

    [Fact]
    public void History500Items_50RapidAdds_And100FilterQueries_CompleteFast()
    {
        var store = new HistoryStore(capacity: 500);
        var bmp = MakeBitmap(160, 90);
        for (var i = 0; i < 450; i++)
        {
            if (i % 3 == 0) store.AddText($"便笺 #{i} 多行测试\nHello Pixline");
            else store.AddImage(bmp);
        }

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 50; i++) store.AddImage(bmp);
        for (var i = 0; i < 100; i++)
        {
            var filter = (HistoryFilter)(i % 3);
            var list = store.Query(filter);
            Assert.NotEmpty(list);
        }
        sw.Stop();

        Assert.Equal(500, store.Count);
        Assert.True(sw.Elapsed.TotalMilliseconds < 250, $"500条历史+50新增+100次筛选耗时 {sw.Elapsed.TotalMilliseconds:F1}ms 超出预算");
    }
}
