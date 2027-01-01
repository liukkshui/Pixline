using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class StackInteraction09Tests
{
    private sealed class TestClock : IClock
    {
        public DateTime Now { get; set; } = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    }

    private static BitmapSource MakeBitmap(int w = 160, int h = 90)
    {
        var pixels = new byte[w * h * 4];
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    [Theory]
    [InlineData(2, 1040, false)]
    [InlineData(5, 1040, false)]
    [InlineData(20, 1040, true)]
    [InlineData(100, 1040, true)]
    [InlineData(8, 420, true)] // 矮屏 / 高 DPI 逻辑工作区
    public void AdaptiveExpand_FitsWorkAreaAndEnablesScrollWhenNeeded(
        int count, double workBottomDip, bool expectedScroll)
    {
        var metrics = StackExpandLayout.Compute(
            memberCount: count,
            stackTopDip: 20,
            workAreaBottomDip: workBottomDip,
            topCardHeightDip: 88,
            maxCardHeightDip: 88,
            chromeTopDip: 18,
            chromeBottomDip: 42);

        Assert.True(metrics.VisibleCount >= Math.Min(2, count));
        Assert.True(metrics.VisibleCount <= count);
        Assert.Equal(expectedScroll, metrics.NeedsScroll);

        // 严格避让任务栏底边，且不得压缩到无法辨认
        Assert.True(20 + metrics.TotalHeightDip <= workBottomDip,
            $"展开高度 {20 + metrics.TotalHeightDip:F1} 超出工作区底边 {workBottomDip:F1}");
        Assert.True(metrics.StepDip >= StackExpandLayout.MinRecognizableStepDip);
        Assert.True(metrics.StepDip >= 88 * StackExpandLayout.MinRecognizableRatio - 0.01);
    }

    [Fact]
    public void StaggerDelay_IsGentleAndCappedForLargeStacks()
    {
        Assert.Equal(0, StackExpandLayout.ComputeStaggerDelayMs(0, 10));
        Assert.InRange(StackExpandLayout.ComputeStaggerDelayMs(1, 10), 18, 25);

        var lastDelay = StackExpandLayout.ComputeStaggerDelayMs(11, 12);
        Assert.True(lastDelay <= StackExpandLayout.MaxTotalStaggerMs);
        Assert.True(lastDelay + StackExpandLayout.CardAnimDurationMs <= 360);
    }

    [Fact]
    public void VirtualRange_OnlyMaterializesVisiblePlusBufferFor100ItemStack()
    {
        var (start, end) = StackExpandLayout.ComputeVirtualRange(
            memberCount: 100, scrollOffset: 40, visibleCount: 8, buffer: 2);

        Assert.Equal(38, start);
        Assert.Equal(50, end);
        Assert.Equal(12, end - start);
    }

    [Fact]
    public void ScrollThumb_ProgressMovesMonotonicallyFromTopToBottom()
    {
        var top = StackExpandLayout.Compute(50, 20, 900, 88, 88, 18, 42, scrollOffset: 0);
        var mid = StackExpandLayout.Compute(50, 20, 900, 88, 88, 18, 42, scrollOffset: 20);
        var bot = StackExpandLayout.Compute(50, 20, 900, 88, 88, 18, 42, scrollOffset: 100);

        Assert.True(top.NeedsScroll);
        Assert.InRange(top.ThumbRatio, 0.14, 0.92);
        Assert.Equal(0.0, top.ThumbTopRatio, 3);
        Assert.True(mid.ThumbTopRatio > top.ThumbTopRatio);
        Assert.Equal(1.0, bot.ThumbTopRatio, 3);
    }

    [Fact]
    public void SetGroupCover_PromotesMemberToFirstPreservingOrder_WithoutDuplicatingShots()
    {
        var store = new ShotStore(clock: new TestClock());
        var s0 = store.Add(MakeBitmap(160, 90));
        var s1 = store.AddText("note-1");
        var s2 = store.Add(MakeBitmap(40, 240)); // 长截图
        var s3 = store.Add(MakeBitmap(320, 40)); // 超宽截图

        var gid = store.StackByDrag(s1.Id, s0.Id, null)!.Value;
        store.StackByDrag(s2.Id, null, gid);
        store.StackByDrag(s3.Id, null, gid);
        var beforeOrder = store.GetGroup(gid).Select(s => s.Id).ToList();
        var targetCover = beforeOrder[2];
        var countBefore = store.Shots.Count;

        // 设为封面
        Assert.True(store.SetGroupCover(gid, targetCover));
        Assert.Equal(countBefore, store.Shots.Count); // 不复制记录

        var afterOrder = store.GetGroup(gid).Select(s => s.Id).ToList();
        Assert.Equal(targetCover, afterOrder[0]);
        Assert.Equal(beforeOrder.Where(id => id != targetCover).ToList(), afterOrder.Skip(1).ToList());

        // 已是封面不再重复触发
        Assert.False(store.SetGroupCover(gid, targetCover));

        // 后续新拖入图片仍遵循拖入置顶规则
        var incoming = store.Add(MakeBitmap());
        store.StackByDrag(incoming.Id, null, gid);
        Assert.Equal(incoming.Id, store.GetGroup(gid)[0].Id);
    }

    [Fact]
    public void MultiSelectRange_AndBatchDetach_PreserveOrderAndAutoDissolveSingleRemainder()
    {
        var store = new ShotStore(clock: new TestClock());
        var shots = Enumerable.Range(0, 5).Select(_ => store.Add(MakeBitmap())).ToArray();

        var gid = store.Stack(shots.Select(s => s.Id))!.Value;
        var ordered = store.GetGroup(gid).Select(s => s.Id).ToList();

        // Shift 连选第 1..3 项
        var range = StackExpandLayout.ComputeRangeSelection(ordered, ordered[1], ordered[3]);
        Assert.Equal(new[] { ordered[1], ordered[2], ordered[3] }, range);

        // 批量取出 3 项，还剩 2 项 → 仍保留图集
        var detached = store.DetachMembersFromGroup(gid, range);
        Assert.Equal(3, detached);
        Assert.True(store.IsGroupAlive(gid));
        Assert.Equal(2, store.GetGroup(gid).Count);

        // 再取出 1 项，仅剩 1 项 → 自动解散恢复普通卡片
        var lastRest = store.GetGroup(gid).Select(s => s.Id).ToList();
        Assert.Equal(1, store.DetachMembersFromGroup(gid, new[] { lastRest[0] }));
        Assert.False(store.IsGroupAlive(gid));
        Assert.All(store.Shots, s => Assert.Null(s.GroupId));
    }

    [Fact]
    public void BatchRemoveGroupMembers_RemovesOnlySelectedAndSupportsAutoCleanup()
    {
        var store = new ShotStore(clock: new TestClock());
        var shots = Enumerable.Range(0, 4).Select(i => i % 2 == 0 ? store.Add(MakeBitmap()) : store.AddText($"n{i}")).ToArray();

        var gid = store.StackByDrag(shots[1].Id, shots[0].Id, null)!.Value;
        store.StackByDrag(shots[2].Id, null, gid);
        store.StackByDrag(shots[3].Id, null, gid);
        var ordered = store.GetGroup(gid).Select(s => s.Id).ToList();

        // 移除 2 张，剩下 2 张仍为有效图集
        var removed = store.RemoveGroupMembers(gid, new[] { ordered[0], ordered[2] });
        Assert.Equal(2, removed);
        Assert.True(store.IsGroupAlive(gid));
        Assert.Equal(2, store.GetGroup(gid).Count);
        Assert.Equal(2, store.Shots.Count);

        // 再全部移除，空图集自动清理
        var remaining = store.GetGroup(gid).Select(s => s.Id).ToList();
        Assert.Equal(2, store.RemoveGroupMembers(gid, remaining));
        Assert.False(store.IsGroupAlive(gid));
        Assert.Empty(store.Shots);
    }

    [Fact]
    public void DragFromOneStackToAnotherStack_MovesMemberToTopOfTargetStack()
    {
        var store = new ShotStore(clock: new TestClock());
        var a1 = store.Add(MakeBitmap()); var a2 = store.Add(MakeBitmap()); var a3 = store.Add(MakeBitmap());
        var b1 = store.Add(MakeBitmap()); var b2 = store.Add(MakeBitmap());

        var gA = store.Stack(new[] { a1.Id, a2.Id, a3.Id })!.Value;
        var gB = store.Stack(new[] { b1.Id, b2.Id })!.Value;

        var movedId = store.GetGroup(gA)[1].Id;
        var resultGid = store.StackByDrag(movedId, null, gB);

        Assert.Equal(gB, resultGid);
        Assert.Equal(2, store.GetGroup(gA).Count);
        Assert.Equal(3, store.GetGroup(gB).Count);
        Assert.Equal(movedId, store.GetGroup(gB)[0].Id); // 谁被拖动谁在最上层
    }

    [Fact]
    public void BuildUniqueFilePath_AvoidsSilentOverwrite()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("C:\\out", "shot-1.png"),
            Path.Combine("C:\\out", "shot-1 (1).png"),
        };

        var p = StackExpandLayout.BuildUniqueFilePath("C:\\out", "shot-1", ".png", existing.Contains);
        Assert.Equal(Path.Combine("C:\\out", "shot-1 (2).png"), p);
    }

    [Fact]
    public void LargeStack100Items_100ExpandCollapseCycles_ZeroHeapGrowth()
    {
        var sw = Stopwatch.StartNew();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var m = StackExpandLayout.Compute(100, 20, 1040, 88, 88, 18, 42, scrollOffset: i % 80);
            var (s, e) = StackExpandLayout.ComputeVirtualRange(100, i % 80, m.VisibleCount);
            Assert.True(e - s <= m.VisibleCount + 4);
        }
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 20.0);
        Assert.Equal(0, allocAfter - allocBefore); // 纯结构体零托管分配
    }

    [Fact]
    public void TallScreen_StillHonorsConfiguredLimit()
    {
        var layout = StackExpandLayout.Compute(5, 10, 2160, 88, 88, 18, 42, maxVisibleCap: 2);
        Assert.Equal(2, layout.VisibleCount);
        Assert.True(layout.NeedsScroll);
    }

    [Fact]
    public void BatchRemoval_ReleasesBudgetForNewImages()
    {
        var store = new ShotStore(memoryBudgetBytes: 4 * 160 * 90 * 4, clock: new TestClock());
        var ids = Enumerable.Range(0, 4).Select(_ => store.Add(MakeBitmap()).Id).ToArray();
        var group = store.Stack(ids)!.Value;
        Assert.Equal(2, store.RemoveGroupMembers(group, ids.Take(2).ToArray()));
        store.Add(MakeBitmap());
        store.Add(MakeBitmap());
        Assert.Equal(4, store.Shots.Count);
    }
}
