using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class BatchStackOperations105Tests
{
    private sealed class TestClock : IClock
    {
        public DateTime Now { get; set; } = new(2027, 1, 1, 0, 30, 0, DateTimeKind.Utc);
    }

    private static BitmapSource MakeBmp(int w = 120, int h = 80)
    {
        var px = new byte[w * h * 4];
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        b.Freeze();
        return b;
    }

    [Fact]
    public void Merge_TwoAndMultipleIndependentImages_CreatesGroupAndSupportsUndo()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());
        var c = store.Add(MakeBmp());
        store.SetPinned(a.Id, true);

        var origSortA = a.SortOrder;
        var origSortB = b.SortOrder;
        var origSortC = c.SortOrder;

        var sel = new[]
        {
            LineSelectionItem.ForShot(a.Id),
            LineSelectionItem.ForShot(b.Id),
            LineSelectionItem.ForShot(c.Id),
        };
        var gid = store.MergeSelectionIntoGroup(sel, out var undo);

        Assert.NotNull(gid);
        Assert.NotNull(undo);
        var members = store.GetGroup(gid!.Value);
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, members.Select(m => m.Id).ToArray());
        // 不得意外改变钉住状态
        Assert.True(a.Pinned);
        Assert.False(b.Pinned);

        // 撤销合并：完整恢复独立卡片与原 SortOrder
        Assert.True(store.UndoMerge(undo));
        Assert.False(store.IsGroupAlive(gid.Value));
        Assert.Null(a.GroupId);
        Assert.Null(b.GroupId);
        Assert.Null(c.GroupId);
        Assert.Equal(origSortA, a.SortOrder);
        Assert.Equal(origSortB, b.SortOrder);
        Assert.Equal(origSortC, c.SortOrder);
    }

    [Fact]
    public void Merge_ImagesIntoExistingGroup_PlacesNewImagesOnTopAndPreservesGroupOrder()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());
        var c1 = store.Add(MakeBmp());
        var c2 = store.Add(MakeBmp());
        var c3 = store.Add(MakeBmp());
        var c4 = store.Add(MakeBmp());

        var gC = store.Stack(new[] { c1.Id, c2.Id, c3.Id, c4.Id })!.Value;
        var origCOrder = store.GetGroup(gC).Select(s => s.Id).ToList();

        var sel = new[]
        {
            LineSelectionItem.ForShot(a.Id),
            LineSelectionItem.ForShot(b.Id),
            LineSelectionItem.ForGroup(gC),
        };
        var resultGid = store.MergeSelectionIntoGroup(sel, out var undo);

        Assert.Equal(gC, resultGid);
        var merged = store.GetGroup(gC).Select(s => s.Id).ToList();
        Assert.Equal(6, merged.Count);
        // 新加入的 A、B 位于目标图集上层，原有 C 组 4 张保持原有顺序紧随其后
        Assert.Equal(new[] { a.Id, b.Id }, merged.Take(2).ToArray());
        Assert.Equal(origCOrder, merged.Skip(2).ToList());

        // 撤销后恢复为独立 A、B + 原 4 张图集 C
        Assert.True(store.UndoMerge(undo));
        Assert.Null(a.GroupId);
        Assert.Null(b.GroupId);
        Assert.Equal(origCOrder, store.GetGroup(gC).Select(s => s.Id).ToList());
    }

    [Fact]
    public void Merge_TwoGroupsAndMixedItems_CreatesSingleFlatGroupWithNoNesting_AndUndoesCleanly()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var gAIds = Enumerable.Range(0, 3).Select(_ => store.Add(MakeBmp()).Id).ToArray();
        var gBIds = Enumerable.Range(0, 5).Select(_ => store.Add(MakeBmp()).Id).ToArray();
        var c = store.Add(MakeBmp());
        var d = store.Add(MakeBmp());

        var gA = store.Stack(gAIds)!.Value;
        var gB = store.Stack(gBIds)!.Value;

        var sel = new[]
        {
            LineSelectionItem.ForGroup(gA),
            LineSelectionItem.ForGroup(gB),
            LineSelectionItem.ForShot(c.Id),
            LineSelectionItem.ForShot(d.Id),
        };
        var mergedGid = store.MergeSelectionIntoGroup(sel, out var undo);

        Assert.Equal(gA, mergedGid); // 优先以首次选中的已有图集为目标
        Assert.False(store.IsGroupAlive(gB));
        Assert.Equal(10, store.GetGroup(gA).Count);

        // 撤销后两个原图集与独立 C、D 全部精确复原
        Assert.True(store.UndoMerge(undo));
        Assert.Equal(3, store.GetGroup(gA).Count);
        Assert.Equal(5, store.GetGroup(gB).Count);
        Assert.Null(c.GroupId);
        Assert.Null(d.GroupId);
    }

    [Fact]
    public void Merge_SingleItem_OrOnlyOneGroup_PerformsNoStructuralChange()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());

        Assert.Null(store.MergeSelectionIntoGroup(new[] { LineSelectionItem.ForShot(a.Id) }, out var u1));
        Assert.Null(u1);

        var gid = store.Stack(new[] { a.Id, b.Id })!.Value;
        Assert.Null(store.MergeSelectionIntoGroup(new[] { LineSelectionItem.ForGroup(gid) }, out var u2));
        Assert.Null(u2);
    }

    [Fact]
    public void ResolveUniqueShots_DeduplicatesWhenBothGroupAndItsMemberAreSelected()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());
        var c = store.Add(MakeBmp());
        var gid = store.Stack(new[] { a.Id, b.Id })!.Value;

        var sel = new[]
        {
            LineSelectionItem.ForGroup(gid),
            LineSelectionItem.ForShot(a.Id), // 重复选中同组内成员
            LineSelectionItem.ForShot(c.Id),
        };
        var resolved = ShotBatchOperations.ResolveUniqueShots(store, sel);

        Assert.Equal(3, resolved.Count);
        Assert.Equal(3, resolved.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public void BatchRemoveSelection_RemovesOnlySelectedAndAutoDissolvesSingleRemainder()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());
        var c = store.Add(MakeBmp());
        var d = store.Add(MakeBmp());
        var gid = store.Stack(new[] { a.Id, b.Id, c.Id })!.Value;

        var removed = store.RemoveSelectionBatch(new[]
        {
            LineSelectionItem.ForShot(a.Id),
            LineSelectionItem.ForShot(b.Id),
            LineSelectionItem.ForShot(d.Id),
        });

        Assert.Equal(3, removed);
        Assert.Single(store.Shots);
        Assert.Equal(c.Id, store.Shots[0].Id);
        Assert.Null(store.Shots[0].GroupId); // 仅剩 1 张自动解散
    }

    [Fact]
    public void Batch100Items_ResolveAndMergePerformance_IsFast()
    {
        var store = new ShotStore(maxShots: 120, clock: new TestClock());
        var bmp = MakeBmp(160, 90);
        var items = new List<LineSelectionItem>(100);
        for (var i = 0; i < 100; i++)
            items.Add(LineSelectionItem.ForShot(store.Add(bmp).Id));

        var sw = Stopwatch.StartNew();
        var unique = ShotBatchOperations.ResolveUniqueShots(store, items);
        var gid = store.MergeSelectionIntoGroup(items, out var undo);
        Assert.NotNull(gid);
        Assert.Equal(100, unique.Count);
        Assert.Equal(100, store.GetGroup(gid!.Value).Count);
        Assert.True(store.UndoMerge(undo));
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 100, $"100 张批量解析/合并/撤销耗时 {sw.Elapsed.TotalMilliseconds:F1}ms");
    }

    [Fact]
    public void BatchUndo_RestoresMoreThanTenAndDissolvedGroupInOneStep()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var shots = Enumerable.Range(0, 15).Select(_ => store.Add(MakeBmp())).ToArray();
        var group = store.Stack(shots.Take(3).Select(x => x.Id).ToArray())!.Value;
        var before = store.GetGroup(group).Select(x => x.Id).ToArray();
        var selection = shots.Skip(1).Select(x => LineSelectionItem.ForShot(x.Id)).ToArray();
        Assert.Equal(14, store.RemoveSelectionBatch(selection));
        Assert.Null(shots[0].GroupId);
        Assert.Equal(14, store.UndoGroup());
        Assert.Equal(15, store.Shots.Count);
        Assert.Equal(before, store.GetGroup(group).Select(x => x.Id));
        Assert.False(store.CanUndo);
    }

    [Fact]
    public void Merge_EarlierSourceDoesNotPullTargetOutOfPosition()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var shots = Enumerable.Range(0, 5).Select(_ => store.Add(MakeBmp())).ToArray();
        var a = store.Stack(new[]{shots[0].Id, shots[1].Id})!.Value;
        var b = store.Stack(new[]{shots[3].Id, shots[4].Id})!.Value;
        var pos = store.GetGroup(b).Min(x => x.SortOrder);
        store.MergeSelectionIntoGroup(new[]{LineSelectionItem.ForGroup(b), LineSelectionItem.ForGroup(a)}, out _);
        Assert.All(store.GetGroup(b), x => Assert.Equal(pos, x.SortOrder));
    }

    [Fact]
    public void Merge_PartialSelectionNeverTakesUnselectedMembers()
    {
        var store = new ShotStore(maxShots: 50, clock: new TestClock());
        var a = store.Add(MakeBmp());
        var b = store.Add(MakeBmp());
        var c = store.Add(MakeBmp());
        var g = store.Stack(new[] { a.Id, b.Id })!.Value;
        var merged = store.MergeSelectionIntoGroup(new[] { LineSelectionItem.ForShot(a.Id), LineSelectionItem.ForShot(c.Id) }, out var snapshot);
        Assert.Equal(2, store.GetGroup(merged!.Value).Count);
        Assert.Null(b.GroupId);
        Assert.True(store.UndoMerge(snapshot));
        Assert.Equal(g, b.GroupId);
        Assert.Equal(g, a.GroupId);
        Assert.Null(c.GroupId);
    }
}
