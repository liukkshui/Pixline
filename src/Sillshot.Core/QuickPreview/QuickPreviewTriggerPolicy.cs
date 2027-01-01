namespace Sillshot.Core.QuickPreview;

/// <summary>空格键动作决策。</summary>
public enum SpacePreviewAction
{
    Ignore,
    Open,
    Close,
}

/// <summary>空格键触发时的完整输入上下文，供纯逻辑单元测试与 UI 冲突防护共用。</summary>
public readonly record struct QuickPreviewTriggerContext(
    bool IsRepeat,
    bool HasModifiers,
    bool IsTextInputFocused,
    bool IsEditingNote,
    bool IsEditorTextToolActive,
    bool IsHotkeyRecording,
    bool IsCaptureOverlayActive,
    bool IsScrollCaptureActive,
    bool IsDragging,
    bool IsContextMenuOpen,
    bool HasValidTarget,
    bool IsPreviewOpen);

/// <summary>
/// 空格快速预览触发策略、目标优先级解析与晾衣绳单击复制判定（纯逻辑，可单测）。
/// </summary>
public static class QuickPreviewTriggerPolicy
{
    /// <summary>
    /// 判定本次 Space 按键应忽略、打开还是关闭快速预览。
    /// 任何输入冲突场景一律返回 Ignore，优先保障文本输入、快捷键录制、截图框选、长截图暂停等原生行为。
    /// </summary>
    public static SpacePreviewAction EvaluateSpace(QuickPreviewTriggerContext ctx)
    {
        if (ctx.IsRepeat || ctx.HasModifiers) return SpacePreviewAction.Ignore;
        if (ctx.IsTextInputFocused ||
            ctx.IsEditingNote ||
            ctx.IsEditorTextToolActive ||
            ctx.IsHotkeyRecording ||
            ctx.IsCaptureOverlayActive ||
            ctx.IsScrollCaptureActive ||
            ctx.IsDragging ||
            ctx.IsContextMenuOpen)
        {
            return SpacePreviewAction.Ignore;
        }

        if (ctx.IsPreviewOpen)
            return SpacePreviewAction.Close;

        return ctx.HasValidTarget ? SpacePreviewAction.Open : SpacePreviewAction.Ignore;
    }

    /// <summary>
    /// 按需求优先级解析预览起始目标及导航范围：
    /// 1. 多选状态下（selectedIds.Count >= 2）：优先悬停的已选对象，否则首个/活动已选对象，仅在已选项目中导航；
    /// 2. 否则按优先级：当前鼠标悬停的有效卡片 &gt; 当前具有键盘焦点的有效卡片 &gt; 当前明确选中的单个项目。
    /// </summary>
    public static (Guid? TargetId, bool RestrictToSelection) ResolveTarget(
        Guid? hoveredId,
        Guid? focusedId,
        IReadOnlyList<Guid>? selectedIds,
        Guid? activeSelectedId = null)
    {
        if (selectedIds is { Count: >= 2 })
        {
            if (hoveredId is { } hid && ContainsId(selectedIds, hid))
                return (hid, true);
            if (activeSelectedId is { } aid && ContainsId(selectedIds, aid))
                return (aid, true);
            return (selectedIds[0], true);
        }

        if (hoveredId is { } h) return (h, false);
        if (focusedId is { } f) return (f, false);
        if (selectedIds is { Count: 1 }) return (selectedIds[0], false);
        return (null, false);
    }

    /// <summary>
    /// 晾衣绳单击复制判定纯逻辑：
    /// - 仅当设置开启（CopyImageOnSingleClick == true）
    /// - 且条目为图片（不影响便笺编辑）
    /// - 且确认为有效单击松开（已按下、未拖动、非双击/长按、无 Ctrl/Shift/Alt 多选修饰键）
    /// 时才允许执行复制。
    /// </summary>
    public static bool ShouldSingleClickCopy(
        ShotKind kind,
        bool copyImageOnSingleClick,
        bool wasPressed,
        bool wasDragged,
        bool suppressedByDoubleClickOrMenu,
        bool hasSelectionModifiers)
    {
        if (kind != ShotKind.Image) return false;
        if (!copyImageOnSingleClick) return false;
        if (!wasPressed || wasDragged || suppressedByDoubleClickOrMenu || hasSelectionModifiers) return false;
        return true;
    }

    private static bool ContainsId(IReadOnlyList<Guid> list, Guid id)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] == id) return true;
        return false;
    }
}
