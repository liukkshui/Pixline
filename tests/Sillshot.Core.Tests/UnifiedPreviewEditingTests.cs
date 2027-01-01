using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Sillshot.Core.QuickPreview;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>
/// 第 06.1 项「统一预览与编辑中心」核心状态机、快捷键/IME 冲突、失焦保护与原地更新回归测试。
/// </summary>
public class UnifiedPreviewEditingTests
{
    private static BitmapSource MakeFrozenBitmap(int width, int height, byte r = 40, byte g = 120, byte b = 220)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private sealed class FakeClock : IClock
    {
        public DateTime Now { get; set; } = new(2026, 12, 31, 14, 0, 0);
    }

    [Fact]
    public void ImageEditSession_EnterOnlyIsNotDirty_AddThenUndoToBaselineClearsDirty()
    {
        var session = new UnifiedEditSession();
        var itemId = Guid.NewGuid();
        session.ResetForItem(itemId, isNote: false);

        // 02. 仅进入编辑模式不标脏
        var baseline = new object[] { new object() };
        session.EnterImageEdit(baseline);
        Assert.Equal(PreviewSessionMode.ImageEditing, session.Mode);
        Assert.False(session.HasUnsavedChanges);
        Assert.False(session.CanSave);

        // 03. 新增标注进入 Dirty
        var added = new object();
        session.UpdateImageAnnotations([baseline[0], added]);
        Assert.True(session.HasUnsavedChanges);
        Assert.True(session.CanSave);

        // 04. 撤销回到非空保存基准后恢复未修改（不依赖撤销栈长度为 0）
        session.UpdateImageAnnotations([baseline[0]]);
        Assert.False(session.HasUnsavedChanges);
        Assert.False(session.CanSave);

        // 修改/替换原有标注进入 Dirty
        session.UpdateImageAnnotations([new object()]);
        Assert.True(session.HasUnsavedChanges);

        // 删除后只剩空集（与非空基线不同）仍是 Dirty
        session.UpdateImageAnnotations([]);
        Assert.True(session.HasUnsavedChanges);
    }

    [Fact]
    public void NoteEditSession_ExactCompareWithoutTrim_RevertToOriginalClearsDirty()
    {
        const string original = "  前导空格\r\n\t缩进行\r\n\r\n尾部空格  🚀  ";
        var session = new UnifiedEditSession();
        session.ResetForItem(Guid.NewGuid(), isNote: true, noteContent: original);

        // 仅聚焦正文不标脏
        session.EnterNoteEditing();
        Assert.False(session.HasUnsavedChanges);
        Assert.False(session.CanSave);

        // 改动末尾空格立即标脏（严禁 Trim）
        session.UpdateNoteContent(original + " ");
        Assert.True(session.HasUnsavedChanges);
        Assert.True(session.CanSave);

        // 14. 改回原文自动清除 Dirty
        session.UpdateNoteContent(original);
        Assert.False(session.HasUnsavedChanges);
        Assert.False(session.CanSave);
    }

    [Fact]
    public void ConfirmDiscardGuard_PreventsDuplicateDialogs_CancelPreservesState_FailurePreservesState()
    {
        var session = new UnifiedEditSession();
        session.ResetForItem(Guid.NewGuid(), isNote: true, noteContent: "原文");
        session.EnterNoteEditing();
        session.UpdateNoteContent("已修改内容");

        // 26. 防重复弹出多个确认框
        Assert.True(session.BeginConfirmingDiscard());
        Assert.Equal(PreviewSessionMode.ConfirmingDiscard, session.Mode);
        Assert.False(session.BeginConfirmingDiscard());

        // 08. 选择取消后完整保留编辑状态与修改内容
        session.CancelConfirmingDiscard();
        Assert.Equal(PreviewSessionMode.NoteEditing, session.Mode);
        Assert.True(session.HasUnsavedChanges);
        Assert.Equal("已修改内容", session.CurrentContent);

        // 09. 保存失败后保留编辑状态与未保存内容
        Assert.True(session.BeginSaving());
        Assert.False(session.BeginSaving()); // 防重入保存
        session.CompleteSavingFailure();
        Assert.Equal(PreviewSessionMode.NoteEditing, session.Mode);
        Assert.True(session.HasUnsavedChanges);
        Assert.Equal("已修改内容", session.CurrentContent);

        // 保存成功后刷新基准、清除脏状态
        Assert.True(session.BeginSaving());
        session.CompleteSavingSuccess("已修改内容");
        Assert.False(session.HasUnsavedChanges);
        Assert.Equal("已修改内容", session.OriginalContent);
    }

    [Fact]
    public void ShortcutPolicy_ProtectsTextInput_ImageTextTool_Ime_AndConfirmDialog()
    {
        // 1. 普通图片预览：Space 关闭、方向键导航
        var imgPreview = new PreviewKeyContext(
            PreviewSessionMode.Preview, IsNote: false, IsNoteTextFocused: false,
            IsImageTextBoxFocused: false, IsImeComposing: false, IsConfirmDialogOpen: false,
            IsRepeat: false, HasCtrl: false, HasAlt: false, HasShift: false);
        Assert.Equal(PreviewKeyCommand.RequestClose, PreviewShortcutPolicy.EvaluateSpace(imgPreview));
        Assert.Equal(PreviewKeyCommand.NavigatePrevious, PreviewShortcutPolicy.EvaluateNavigationArrow(imgPreview, isLeft: true));
        Assert.Equal(PreviewKeyCommand.NavigateNext, PreviewShortcutPolicy.EvaluateNavigationArrow(imgPreview, isLeft: false));

        // 2. 图片编辑未输入文字：Space 请求关闭（走未保存守卫），方向键交编辑器微调
        var imgEditing = imgPreview with { Mode = PreviewSessionMode.ImageEditing };
        Assert.Equal(PreviewKeyCommand.RequestClose, PreviewShortcutPolicy.EvaluateSpace(imgEditing));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateNavigationArrow(imgEditing, isLeft: true));
        Assert.Equal(PreviewKeyCommand.Save, PreviewShortcutPolicy.EvaluateCtrlS(imgEditing with { HasCtrl = true }));

        // 3. 图片标注文字工具正在输入：Space 和 Esc 放行给输入框
        var imgTextTool = imgEditing with { IsImageTextBoxFocused = true };
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateSpace(imgTextTool));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateEscape(imgTextTool));

        // 4. 便笺刚打开未点击正文：Space 关闭，方向键可切换
        var notePreview = imgPreview with { IsNote = true };
        Assert.Equal(PreviewKeyCommand.RequestClose, PreviewShortcutPolicy.EvaluateSpace(notePreview));
        Assert.Equal(PreviewKeyCommand.NavigateNext, PreviewShortcutPolicy.EvaluateNavigationArrow(notePreview, isLeft: false));

        // 5. 便笺正文输入中（11 & 12）：Space 正常输入空格，左右方向键移动光标不切图，Ctrl+S 保存
        var noteEditing = notePreview with { Mode = PreviewSessionMode.NoteEditing, IsNoteTextFocused = true };
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateSpace(noteEditing));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateNavigationArrow(noteEditing, isLeft: true));
        Assert.Equal(PreviewKeyCommand.Save, PreviewShortcutPolicy.EvaluateCtrlS(noteEditing with { HasCtrl = true }));

        // 7. 中文输入法正在选词（13）：Space、Enter、Esc、方向键全交输入法
        var imeActive = noteEditing with { IsImeComposing = true };
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateSpace(imeActive));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateEnter(imeActive));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateEscape(imeActive));
        Assert.Equal(PreviewKeyCommand.PassToFocusedControl, PreviewShortcutPolicy.EvaluateNavigationArrow(imeActive, isLeft: true));

        // 9. 确认弹窗显示时：Esc 取消、Enter 保存，屏蔽底层 Space/导航
        var confirming = noteEditing with { Mode = PreviewSessionMode.ConfirmingDiscard, IsConfirmDialogOpen = true };
        Assert.Equal(PreviewKeyCommand.ConfirmDialogCancel, PreviewShortcutPolicy.EvaluateEscape(confirming));
        Assert.Equal(PreviewKeyCommand.ConfirmDialogSave, PreviewShortcutPolicy.EvaluateEnter(confirming));
        Assert.Equal(PreviewKeyCommand.ConsumeNoOp, PreviewShortcutPolicy.EvaluateSpace(confirming));
        Assert.Equal(PreviewKeyCommand.ConsumeNoOp, PreviewShortcutPolicy.EvaluateNavigationArrow(confirming, isLeft: true));
    }

    [Fact]
    public void DeactivatePolicy_BlocksCloseDuringEditDirtyOrOverlays()
    {
        // 纯预览且干净允许失焦关闭
        Assert.True(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.Preview, hasUnsavedChanges: false,
            isConfirmDialogOpen: false, isModalFileDialogOpen: false, isContextMenuOpen: false));

        // 23. 正在编辑或有未保存修改时绝不失焦销毁窗口
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.ImageEditing, hasUnsavedChanges: false,
            isConfirmDialogOpen: false, isModalFileDialogOpen: false, isContextMenuOpen: false));
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.NoteEditing, hasUnsavedChanges: false,
            isConfirmDialogOpen: false, isModalFileDialogOpen: false, isContextMenuOpen: false));
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.Preview, hasUnsavedChanges: true,
            isConfirmDialogOpen: false, isModalFileDialogOpen: false, isContextMenuOpen: false));

        // 打开确认浮层 / 文件保存框 / 右键菜单时绝不失焦误关
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.Preview, hasUnsavedChanges: false,
            isConfirmDialogOpen: true, isModalFileDialogOpen: false, isContextMenuOpen: false));
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.Preview, hasUnsavedChanges: false,
            isConfirmDialogOpen: false, isModalFileDialogOpen: true, isContextMenuOpen: false));
        Assert.False(PreviewShortcutPolicy.ShouldCloseOnDeactivate(
            PreviewSessionMode.Preview, hasUnsavedChanges: false,
            isConfirmDialogOpen: false, isModalFileDialogOpen: false, isContextMenuOpen: true));
    }

    [Fact]
    public void HistoryStore_UpdateText_InPlacePreservesIdTimestampOrderColor_And100kCharsWithWhitespace()
    {
        var store = new HistoryStore();
        var e1 = store.AddText("第一条")!;
        e1.NoteColorKey = NotePalette.Mint;
        var e2 = store.AddText("第二条")!;
        e2.NoteColorKey = NotePalette.Lavender;
        var e3 = store.AddText("第三条")!;

        // 15 & 16. 100,000+ 字 + 首尾空格 + 缩进 + 空白行 + Emoji，绝不 Trim
        var longPayload = "   前导空格\r\n\t缩进\r\n\r\n" + new string('轻', 105_000) + "\r\n尾部空格🎉   ";
        var origId = e2.Id;
        var origTime = e2.CreatedAt;

        Assert.True(store.UpdateText(e2.Id, longPayload));

        // 17. 原地更新：ID、创建时间、顺序、便笺颜色完全不变
        Assert.Equal(3, store.Count);
        Assert.Equal(e1.Id, store.Entries[0].Id);
        Assert.Equal(origId, store.Entries[1].Id);
        Assert.Equal(e3.Id, store.Entries[2].Id);
        Assert.Equal(origTime, store.Entries[1].CreatedAt);
        Assert.Equal(NotePalette.Lavender, store.Entries[1].NoteColorKey);
        Assert.Equal(longPayload, store.Entries[1].Text);
        Assert.True(store.Entries[1].Text!.Length > 100_000);
    }

    [Fact]
    public void ShotStore_ReplaceImageInStack_PreservesGroupOrderPinAndRefreshesRevision()
    {
        var clock = new FakeClock();
        var store = new ShotStore(maxShots: 20, clock: clock);

        var s1 = store.Add(MakeFrozenBitmap(400, 300));
        clock.Now = clock.Now.AddSeconds(1);
        var s2 = store.Add(MakeFrozenBitmap(800, 600));
        clock.Now = clock.Now.AddSeconds(1);
        var s3 = store.Add(MakeFrozenBitmap(500, 500));

        // 叠放成组并钉住 s2
        var gid = store.Stack([s1.Id, s2.Id, s3.Id]);
        Assert.NotNull(gid);
        store.SetPinned(s2.Id, true);

        int orderBefore = s2.GroupOrder;
        int revBefore = s2.ImageRevision;
        var createdBefore = s2.CreatedAt;

        // 18 & 19 & 24. 原地保存超长分辨率编辑结果，保留图集结构、顺序、钉住与元数据，并递增 ImageRevision
        var editedBmp = MakeFrozenBitmap(800, 4800, r: 220, g: 40, b: 40);
        Assert.True(store.ReplaceImage(s2.Id, editedBmp));

        Assert.Equal(gid, s2.GroupId);
        Assert.Equal(orderBefore, s2.GroupOrder);
        Assert.True(s2.Pinned);
        Assert.True(s2.IsEdited);
        Assert.Equal(createdBefore, s2.CreatedAt);
        Assert.Equal(revBefore + 1, s2.ImageRevision);
        Assert.Equal(800, s2.PixelWidth);
        Assert.Equal(4800, s2.PixelHeight);

        // 其他图集成员完全未受影响
        Assert.Equal(400, s1.PixelWidth);
        Assert.Equal(500, s3.PixelWidth);
        Assert.Equal(gid, s1.GroupId);
        Assert.Equal(gid, s3.GroupId);
    }

    [Fact]
    public void EditedStore_ReplaceImage_PreservesIdOrderSourceHistoryWithoutMutatingOriginalHistory()
    {
        var history = new HistoryStore();
        var editedStore = new EditedStore();

        var originalBmp = MakeFrozenBitmap(640, 480, r: 10, g: 20, b: 30);
        var histEntry = history.AddImage(originalBmp);
        var edited1 = editedStore.Add(MakeFrozenBitmap(640, 480, r: 100, g: 100, b: 100), histEntry.Id);
        var edited2 = editedStore.Add(MakeFrozenBitmap(320, 240, r: 200, g: 200, b: 200), null);

        int revBefore = edited1.ImageRevision;
        var replacement = MakeFrozenBitmap(640, 480, r: 255, g: 0, b: 0);
        Assert.True(editedStore.ReplaceImage(edited1.Id, replacement));

        // 原地更新已编辑条目：ID、位置、SourceHistoryId 不变，历史原图绝不被覆盖
        Assert.Equal(2, editedStore.Count);
        Assert.Equal(edited1.Id, editedStore.Entries[0].Id);
        Assert.Equal(edited2.Id, editedStore.Entries[1].Id);
        Assert.Equal(histEntry.Id, edited1.SourceHistoryId);
        Assert.Equal(revBefore + 1, edited1.ImageRevision);
        Assert.Same(originalBmp, histEntry.GetFullImage());
    }

    [Fact]
    public void NavigationContext_CancelSwitchPreservesIndex_AndUpdateItemRefreshesInPlace()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var item1 = new PreviewItem { Id = id1, Kind = PreviewContentKind.Note, Text = "A" };
        var item2 = new PreviewItem { Id = id2, Kind = PreviewContentKind.Note, Text = "B" };
        var nav = new PreviewNavigationContext([item1, item2], id1, PreviewSourceKind.HomeLibrary);

        // 27. 未通过离开保护时不调用 MoveNext，索引保持 0
        Assert.Equal(0, nav.CurrentIndex);
        Assert.True(nav.UpdateItem(item1.WithUpdatedText("A-已保存")));
        Assert.Equal("A-已保存", nav.CurrentItem!.Text);
        Assert.Equal(0, nav.CurrentIndex);
    }

    [Fact]
    public void MultiMonitorNegativeCoordsAndMixedDpi_PlacementStaysWithinTargetMonitor()
    {
        var monitors = new[]
        {
            (Work: new PixelRect(-1920, 0, 1920, 1040), Scale: 1.0),
            (Work: new PixelRect(0, -1440, 2560, 1400), Scale: 1.5),
            (Work: new PixelRect(2560, 0, 3840, 2100), Scale: 2.0),
            (Work: new PixelRect(0, 1080, 1920, 1040), Scale: 1.25),
        };

        foreach (var (work, scale) in monitors)
        {
            foreach (var kind in new[] { PreviewContentKind.Image, PreviewContentKind.LongImage, PreviewContentKind.WideImage, PreviewContentKind.Note })
            {
                var p = QuickPreviewLayout.ComputeWindowPlacement(work, scale, kind, 1920, 1080);
                Assert.True(p.X >= work.Left, $"X out of left bound on scale={scale}");
                Assert.True(p.Y >= work.Top, $"Y out of top bound on scale={scale}");
                Assert.True(p.X + p.WidthPx <= work.Right + 2, $"Right out of bound on scale={scale}");
                Assert.True(p.Y + p.HeightPx <= work.Bottom + 2, $"Bottom out of bound on scale={scale}");
            }
        }
    }

    [Fact]
    public void NoteFocusCannotOverridePendingConfirmationOrSave()
    {
        var session = new UnifiedEditSession();
        session.ResetForItem(Guid.NewGuid(), true, "old");
        session.EnterNoteEditing();
        session.UpdateNoteContent("draft");
        Assert.True(session.BeginConfirmingDiscard());
        session.EnterNoteEditing();
        Assert.True(session.IsConfirmingDiscard);
        Assert.False(session.BeginConfirmingDiscard());
        Assert.True(session.BeginSaving());
        session.EnterNoteEditing();
        Assert.True(session.IsSaving);
        session.CompleteSavingFailure();
        Assert.Equal("draft", session.CurrentContent);
        Assert.True(session.HasUnsavedChanges);
        Assert.Equal(PreviewSessionMode.NoteEditing, session.Mode);
    }
}
