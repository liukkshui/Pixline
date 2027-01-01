using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Core.QuickPreview;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>
/// 第 07 项「晾衣绳拖拽、排序、叠放与物理动效全面升级」核心状态机、方向判定、
/// 手动排序持久化、三区叠放滞回、图集内部调序/取出、边缘滚动与多屏混 DPI 回归测试。
/// </summary>
public class LineDragAndReorderTests
{
    private sealed class FakeClock : IClock
    {
        public DateTime Now { get; set; } = new(2026, 12, 31, 17, 0, 0);
    }

    private static BitmapSource MakeBmp(int w, int h, byte r = 40, byte g = 130, byte b = 220)
    {
        int stride = w * 4;
        var pixels = new byte[stride * h];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static LineSlotDescriptor[] MakeLogicalSlots(int count, double width = 160, double gap = 20, int pinnedCount = 0)
    {
        var arr = new LineSlotDescriptor[count];
        for (int i = 0; i < count; i++)
            arr[i] = new LineSlotDescriptor(Guid.NewGuid(), null, i < pinnedCount, i * (width + gap), width, ShotKind.Image);
        return arr;
    }

    [Fact]
    public void DraggedCardAlwaysBecomesCover_EvenAcrossGroups()
    {
        var store = new ShotStore(clock: new FakeClock());
        var a = store.AddText("a");
        var b = store.AddText("b");
        var c = store.AddText("c");
        var d = store.AddText("d");
        var first = store.StackByDrag(a.Id, b.Id, null)!.Value;
        Assert.Equal(new[]{a.Id,b.Id}, store.GetGroup(first).Select(x=>x.Id).ToArray());
        var second = store.StackByDrag(d.Id, c.Id, null)!.Value;
        Assert.Equal(first, store.StackByDrag(d.Id, b.Id, null));
        Assert.False(store.IsGroupAlive(second));
        Assert.Null(c.GroupId);
        Assert.Equal(first, store.StackByDrag(c.Id, null, first));
        var members = store.GetOrderedSlots().Single().Members;
        Assert.Equal(new[]{c.Id,d.Id,a.Id,b.Id}, members.Select(x=>x.Id).ToArray());
        Assert.Equal(new[]{0,1,2,3}, members.Select(x=>x.GroupOrder).ToArray());
    }

    [Fact]
    public void ExplicitCentralDropDoesNotNeedAnExtraMoveEvent()
    {
        Assert.True(LineDragEngine.IsStackDrop(80, 40, 160, 90));
        Assert.False(LineDragEngine.IsStackDrop(8, 40, 160, 90));
        Assert.False(LineDragEngine.IsStackDrop(155, 40, 160, 90));
        Assert.False(LineDragEngine.IsStackDrop(80, 120, 160, 90));
    }

    [Fact]
    public void EdgeScroll_MakesRoomWhenDraggedSourceIsOutsidePage()
    {
        Assert.Equal(new double[] { -180, -180, -180, 0 },
            LineDragEngine.ComputeReorderDisplacements(4, -2, 2, 180));
        Assert.Equal(new double[] { 0, 180, 180, 180 },
            LineDragEngine.ComputeReorderDisplacements(4, 7, 1, 180));
    }

    [Fact]
    public void DwellCannotTransferToDifferentStackTarget()
    {
        var slots = MakeLogicalSlots(4);
        var next = LineDragEngine.EvaluateSlotTarget(slots[2].CenterDip, slots, 0, false,
            false, slots[1].Key, 500, 0);
        Assert.Equal(LineDragState.StackPending, next.NextState);
        Assert.Equal(slots[2].Key, next.CandidateTargetKey);
    }

    [Fact]
    public void ExpandedMemberDropIncludesScrolledRowsAndStaysInVisibleRange()
    {
        Assert.Equal(4, LineDragEngine.ExpandedDropOrder(3, 4, 12, 51, 50));
        Assert.Equal(3, LineDragEngine.ExpandedDropOrder(3, 4, 12, -50, 50));
        Assert.Equal(6, LineDragEngine.ExpandedDropOrder(3, 4, 12, 450, 50));
        Assert.Equal(8, LineDragEngine.ExpandedDropOrder(7, 4, 9, 400, 50));
    }

    [Fact]
    public void DirectionIntent_ShortMoveStaysPressed_HorizontalReorders_DownwardExports()
    {
        // 09. 拖动距离不足仍停留在 Pressed（允许回退普通单击）
        Assert.Equal(LineDragState.Pressed,
            LineDragEngine.EvaluateDragIntent(3.0, 2.0, LineDragState.Pressed, cursorBelowCardBottom: false));

        // 横向明显大于纵向 → Reordering
        Assert.Equal(LineDragState.Reordering,
            LineDragEngine.EvaluateDragIntent(18.0, 4.0, LineDragState.Pressed, cursorBelowCardBottom: false));

        // 24. 向下明显大于横向 → ExternalDragging（不误触排序）
        Assert.Equal(LineDragState.ExternalDragging,
            LineDragEngine.EvaluateDragIntent(4.0, 32.0, LineDragState.Pressed, cursorBelowCardBottom: false));

        // 滞回保护：已在 Reordering 中轻微向下抖动不误切 ExternalDragging
        Assert.Equal(LineDragState.Reordering,
            LineDragEngine.EvaluateDragIntent(40.0, 26.0, LineDragState.Reordering, cursorBelowCardBottom: false));

        // 明确大幅向下拖出才切 ExternalDragging
        Assert.Equal(LineDragState.ExternalDragging,
            LineDragEngine.EvaluateDragIntent(15.0, 48.0, LineDragState.Reordering, cursorBelowCardBottom: true));
    }

    [Fact]
    public void SlotTarget_FastPassThroughCenterReorders_Dwell250msActivatesStack_LeaveCancels()
    {
        var slots = MakeLogicalSlots(5); // 0..4, width=160, gap=20, slot[2]: [360..520], center=440
        double centerOfSlot2 = slots[2].CenterDip;

        // 11. 快速经过卡片中央（速度 800 DIP/s > 260）→ 判定为排序，不误叠放
        var fast = LineDragEngine.EvaluateSlotTarget(
            centerOfSlot2, slots, draggedLogicalIndex: 0, draggedPinned: false, draggedIsGroup: false,
            previousPendingTargetKey: null, dwellMs: 300, cursorSpeedDipPerSec: 800);
        Assert.Equal(LineDragState.Reordering, fast.NextState);
        Assert.Null(fast.CandidateTargetKey);

        // 平稳进入中央但停留不足 250ms → StackPending
        var pending = LineDragEngine.EvaluateSlotTarget(
            centerOfSlot2, slots, draggedLogicalIndex: 0, draggedPinned: false, draggedIsGroup: false,
            previousPendingTargetKey: null, dwellMs: 120, cursorSpeedDipPerSec: 60);
        Assert.Equal(LineDragState.StackPending, pending.NextState);
        Assert.Equal(slots[2].Key, pending.CandidateTargetKey);

        // 12. 平稳停留达到 250ms → StackReady
        var ready = LineDragEngine.EvaluateSlotTarget(
            centerOfSlot2, slots, draggedLogicalIndex: 0, draggedPinned: false, draggedIsGroup: false,
            previousPendingTargetKey: slots[2].Key, dwellMs: 260, cursorSpeedDipPerSec: 40);
        Assert.Equal(LineDragState.StackReady, ready.NextState);
        Assert.Equal(slots[2].Key, ready.CandidateTargetKey);

        // 13 & 14. 离开中央进入左侧 25% / 右侧 25% → 取消叠放并正确算出插入索引
        var leftZone = LineDragEngine.EvaluateSlotTarget(
            slots[2].LeftDip + 10, slots, draggedLogicalIndex: 0, draggedPinned: false, draggedIsGroup: false,
            previousPendingTargetKey: null, dwellMs: 400, cursorSpeedDipPerSec: 20);
        Assert.Equal(LineDragState.Reordering, leftZone.NextState);
        Assert.Null(leftZone.CandidateTargetKey);
        Assert.Equal(1, leftZone.TargetInsertIndex);

        var rightZone = LineDragEngine.EvaluateSlotTarget(
            slots[2].RightDip - 10, slots, draggedLogicalIndex: 0, draggedPinned: false, draggedIsGroup: false,
            previousPendingTargetKey: null, dwellMs: 400, cursorSpeedDipPerSec: 20);
        Assert.Equal(LineDragState.Reordering, rightZone.NextState);
        Assert.Equal(2, rightZone.TargetInsertIndex);
    }

    [Fact]
    public void ReorderDisplacements_SupportsMultiSpanAndReverseDragWithoutOverlap()
    {
        // 06. 从 0 跨越拖到 3：1,2,3 向左让位 -180，4 不动
        var forward = LineDragEngine.ComputeReorderDisplacements(5, fromIndex: 0, insertIndex: 3, slotSpacingDip: 180);
        Assert.Equal([0.0, -180.0, -180.0, -180.0, 0.0], forward);

        // 07. 反向从 4 拖回 1：1,2,3 向右让位 +180，0 不动
        var backward = LineDragEngine.ComputeReorderDisplacements(5, fromIndex: 4, insertIndex: 1, slotSpacingDip: 180);
        Assert.Equal([0.0, 180.0, 180.0, 180.0, 0.0], backward);
    }

    [Fact]
    public void ShotStore_ManualReorder_MixedTypesStacksLongImages_PersistsAcrossNewShotsAndEdits()
    {
        var clock = new FakeClock();
        var store = new ShotStore(maxShots: 30, clock: clock);

        var photo = store.Add(MakeBmp(800, 600));
        clock.Now = clock.Now.AddSeconds(1);
        var note = store.AddText("便笺内容");
        clock.Now = clock.Now.AddSeconds(1);
        var tall = store.Add(MakeBmp(800, 4800));
        clock.Now = clock.Now.AddSeconds(1);
        var g1 = store.Add(MakeBmp(600, 400));
        var g2 = store.Add(MakeBmp(600, 400));
        var gid = store.Stack([g1.Id, g2.Id])!.Value;

        // 01-05. 初始顺序：[photo, note, tall, group(g1,g2)]
        var initial = store.GetOrderedSlots();
        Assert.Equal(4, initial.Count);
        Assert.Equal(photo.Id, initial[0].ShotId);
        Assert.Equal(note.Id, initial[1].ShotId);
        Assert.Equal(tall.Id, initial[2].ShotId);
        Assert.Equal(gid, initial[3].GroupId);

        // 把图集整体移到索引 0；把 photo 移到末尾索引 3
        Assert.True(store.ReorderSlot(null, gid, 0));
        Assert.True(store.ReorderSlot(photo.Id, null, 3));

        var afterReorder = store.GetOrderedSlots();
        Assert.Equal(gid, afterReorder[0].GroupId);
        Assert.Equal(note.Id, afterReorder[1].ShotId);
        Assert.Equal(tall.Id, afterReorder[2].ShotId);
        Assert.Equal(photo.Id, afterReorder[3].ShotId);

        // 30. 新增截图自动排在末尾，不破坏已有手动顺序
        clock.Now = clock.Now.AddSeconds(1);
        var newest = store.Add(MakeBmp(500, 500));
        var afterNew = store.GetOrderedSlots();
        Assert.Equal(5, afterNew.Count);
        Assert.Equal(gid, afterNew[0].GroupId);
        Assert.Equal(note.Id, afterNew[1].ShotId);
        Assert.Equal(tall.Id, afterNew[2].ShotId);
        Assert.Equal(photo.Id, afterNew[3].ShotId);
        Assert.Equal(newest.Id, afterNew[4].ShotId);

        // 31. 编辑图片或便笺后手动顺序完全不变
        Assert.True(store.ReplaceText(note.Id, "便笺修改后"));
        Assert.True(store.ReplaceImage(tall.Id, MakeBmp(800, 4800, r: 220)));
        var afterEdit = store.GetOrderedSlots();
        Assert.Equal(gid, afterEdit[0].GroupId);
        Assert.Equal(note.Id, afterEdit[1].ShotId);
        Assert.Equal(tall.Id, afterEdit[2].ShotId);
        Assert.Equal(photo.Id, afterEdit[3].ShotId);
        Assert.Equal(newest.Id, afterEdit[4].ShotId);
    }

    [Fact]
    public void ShotStore_PinnedPartitionPreserved_NeverSilentlyChangesPinnedState()
    {
        var clock = new FakeClock();
        var store = new ShotStore(maxShots: 20, clock: clock);

        var p1 = store.Add(MakeBmp(200, 200));
        var p2 = store.Add(MakeBmp(200, 200));
        var u1 = store.Add(MakeBmp(200, 200));
        var u2 = store.Add(MakeBmp(200, 200));
        store.SetPinned(p1.Id, true);
        store.SetPinned(p2.Id, true);

        // 29. 试图把普通卡片拖到钉住区索引 0：应夹紧在未钉住分区起点，绝不擅自改 Pinned
        Assert.True(store.ReorderSlot(u2.Id, null, 0));
        var slots = store.GetOrderedSlots();
        Assert.True(p1.Pinned && p2.Pinned);
        Assert.False(u1.Pinned || u2.Pinned);
        Assert.Equal(p1.Id, slots[0].ShotId);
        Assert.Equal(p2.Id, slots[1].ShotId);
        Assert.Equal(u2.Id, slots[2].ShotId);
        Assert.Equal(u1.Id, slots[3].ShotId);
    }

    [Fact]
    public void ShotStore_StackByDrag_MixedImageAndNote_MemberReorder_DetachAndAutoDissolve()
    {
        var clock = new FakeClock();
        var store = new ShotStore(maxShots: 20, clock: clock);

        var img = store.Add(MakeBmp(400, 300));
        var note = store.AddText("混合便笺");
        var tall = store.Add(MakeBmp(400, 2400));

        // 16. 拖拽叠放支持图片 + 便笺混合，以及单卡合入已有图集
        var gid = store.StackByDrag(note.Id, img.Id, null);
        Assert.NotNull(gid);
        Assert.Equal(2, store.GetGroup(gid!.Value).Count);

        var gid2 = store.StackByDrag(tall.Id, null, gid);
        Assert.Equal(gid, gid2);
        var members = store.GetGroup(gid.Value);
        Assert.Equal(3, members.Count);
        Assert.Equal([tall.Id, note.Id, img.Id], members.Select(m => m.Id).ToArray());

        // 17. 图集内部成员换位
        Assert.True(store.ReorderGroupMember(gid.Value, img.Id, 1));
        Assert.Equal([tall.Id, img.Id, note.Id], store.GetGroup(gid.Value).Select(m => m.Id).ToArray());

        // 18. 独立取出成员到绳子
        Assert.True(store.DetachMemberToSlot(gid.Value, tall.Id, 0));
        Assert.Null(tall.GroupId);
        Assert.Equal(2, store.GetGroup(gid.Value).Count);

        // 19. 再取出一个成员 → 仅剩 1 张自动解除分组
        Assert.True(store.DetachMemberToSlot(gid.Value, note.Id));
        Assert.False(store.IsGroupAlive(gid.Value));
        Assert.Null(img.GroupId);
        Assert.Null(note.GroupId);
    }

    [Fact]
    public void ExpandedMemberDrop_DistinguishesReorder_Detach_AndExternalCopyExport()
    {
        // 图集内部 → ReorderInsideGroup
        var inside = LineDragEngine.EvaluateExpandedMemberDrop(
            cursorXDip: 150, cursorYDip: 200,
            stackLeftDip: 100, stackWidthDip: 160, stackTopDip: 40, stackBottomDip: 320,
            memberCount: 4, memberPitchDip: 70);
        Assert.Equal(ExpandedMemberDropKind.ReorderInsideGroup, inside.Kind);
        Assert.Equal(2, inside.TargetMemberOrder);

        // 横向拉出图集边界 → DetachToLineSlot
        var detach = LineDragEngine.EvaluateExpandedMemberDrop(
            cursorXDip: 320, cursorYDip: 120,
            stackLeftDip: 100, stackWidthDip: 160, stackTopDip: 40, stackBottomDip: 320,
            memberCount: 4, memberPitchDip: 70);
        Assert.Equal(ExpandedMemberDropKind.DetachToLineSlot, detach.Kind);

        // 20. 向下拖出图集底部 → ExternalCopyExport（不改变图集）
        var export = LineDragEngine.EvaluateExpandedMemberDrop(
            cursorXDip: 150, cursorYDip: 380,
            stackLeftDip: 100, stackWidthDip: 160, stackTopDip: 40, stackBottomDip: 320,
            memberCount: 4, memberPitchDip: 70);
        Assert.Equal(ExpandedMemberDropKind.ExternalCopyExport, export.Kind);
    }

    [Fact]
    public void EdgeScrollVelocity_RespectsDwell_DistanceCurve_AndStateExclusion()
    {
        // 停留不足 150ms 不滚动
        Assert.Equal(0.0, LineDragEngine.ComputeEdgeScrollVelocity(10, 1920, 80, true, true, LineDragState.Reordering));

        // 外部拖放与普通空闲状态绝不滚动
        Assert.Equal(0.0, LineDragEngine.ComputeEdgeScrollVelocity(10, 1920, 300, true, true, LineDragState.ExternalDragging));
        Assert.Equal(0.0, LineDragEngine.ComputeEdgeScrollVelocity(10, 1920, 300, true, true, LineDragState.Idle));

        // 27. 越靠近边缘速度越快（左负右正）
        double leftOuter = LineDragEngine.ComputeEdgeScrollVelocity(45, 1920, 200, true, true, LineDragState.Reordering);
        double leftInner = LineDragEngine.ComputeEdgeScrollVelocity(5, 1920, 200, true, true, LineDragState.Reordering);
        Assert.True(leftInner < leftOuter && leftOuter < 0);

        double rightOuter = LineDragEngine.ComputeEdgeScrollVelocity(1875, 1920, 200, true, true, LineDragState.Reordering);
        double rightInner = LineDragEngine.ComputeEdgeScrollVelocity(1915, 1920, 200, true, true, LineDragState.Reordering);
        Assert.True(rightInner > rightOuter && rightOuter > 0);
    }

    [Fact]
    public void GhostPhysicalBounds_HandlesNegativeCoords_MixedDpi_AndReducedMotion()
    {
        // 32 & 33. 负坐标副屏（-1920）+ 150% DPI：抓取点 (50, 30) 精确对应 (75, 45) 物理像素偏移
        var b1 = LineDragEngine.ComputeGhostPhysicalBounds(
            cursorScreenPxX: -1200, cursorScreenPxY: 300,
            grabOffsetDipX: 50, grabOffsetDipY: 30,
            ghostWidthDip: 160, ghostHeightDip: 96,
            targetMonitorDpiScale: 1.5);
        Assert.Equal(-1275, b1.X);
        Assert.Equal(255, b1.Y);
        Assert.Equal(240, b1.WidthPx);
        Assert.Equal(144, b1.HeightPx);

        // 200% 高分屏换算
        var b2 = LineDragEngine.ComputeGhostPhysicalBounds(
            cursorScreenPxX: 2500, cursorScreenPxY: -600,
            grabOffsetDipX: 40, grabOffsetDipY: 20,
            ghostWidthDip: 160, ghostHeightDip: 96,
            targetMonitorDpiScale: 2.0);
        Assert.Equal(2420, b2.X);
        Assert.Equal(-640, b2.Y);
        Assert.Equal(320, b2.WidthPx);
        Assert.Equal(192, b2.HeightPx);

        // 34. 减少动画模式：倾斜角归零、动画时长归零，但业务坐标计算完全不受影响
        Assert.Equal(0.0, LineDragEngine.ComputeGhostTiltAngle(1200, reducedMotion: true));
        Assert.Equal(0, LineMotionProfile.EffectiveDurationMs(LineMotionProfile.ShiftNeighborMs, reducedMotion: true));
        Assert.True(Math.Abs(LineDragEngine.ComputeGhostTiltAngle(5000, reducedMotion: false)) <= LineMotionProfile.GhostMaxTiltDeg);
    }

    [Fact]
    public void SpacePreviewTrigger_DisabledDuringDrag_AndRestoredAfterDrag()
    {
        // 35 & 36. 拖拽期间空格预览被拦截，拖拽结束后恢复
        var duringDrag = new QuickPreviewTriggerContext(
            IsRepeat: false, HasModifiers: false, IsTextInputFocused: false,
            IsEditingNote: false, IsEditorTextToolActive: false, IsHotkeyRecording: false,
            IsCaptureOverlayActive: false, IsScrollCaptureActive: false,
            IsDragging: true, IsContextMenuOpen: false, HasValidTarget: true, IsPreviewOpen: false);
        Assert.Equal(SpacePreviewAction.Ignore, QuickPreviewTriggerPolicy.EvaluateSpace(duringDrag));

        var afterDrag = duringDrag with { IsDragging = false };
        Assert.Equal(SpacePreviewAction.Open, QuickPreviewTriggerPolicy.EvaluateSpace(afterDrag));
    }
}
