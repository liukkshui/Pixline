namespace Sillshot.Core.QuickPreview;

/// <summary>统一预览与编辑中心的打开初始模式。</summary>
public enum PreviewInitialMode
{
    /// <summary>默认预览态（空格触发；便笺可随时点击正文编辑但不自动聚焦）。</summary>
    Preview,

    /// <summary>直接进入图片原地标注编辑态（右键「编辑标注」或主页图片卡片「编辑」）。</summary>
    ImageEdit,

    /// <summary>直接打开便笺并聚焦正文（右键「编辑文字」或主页文字卡片「编辑」）。</summary>
    NoteEdit,
}

/// <summary>统一编辑会话生命周期状态。</summary>
public enum PreviewSessionMode
{
    Preview,
    ImageEditing,
    NoteEditing,
    Saving,
    ConfirmingDiscard,
    Closing,
}

/// <summary>请求离开当前编辑内容的原因，所有出口统一经由离开守卫处理。</summary>
public enum LeaveReason
{
    CloseButton,
    SpaceKey,
    EscapeKey,
    AltF4,
    NavigatePrevious,
    NavigateNext,
    SwitchItem,
    CancelEdit,
    ServiceClose,
    ItemRemoved,
    AppShutdown,
}

/// <summary>未保存修改确认弹窗的选择结果。</summary>
public enum DiscardConfirmChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>统一保存回调返回结果。</summary>
public sealed record PreviewSaveResult(
    bool Success,
    PreviewItem? UpdatedItem = null,
    string? ErrorMessage = null)
{
    public static PreviewSaveResult Ok(PreviewItem updated) => new(true, updated, null);
    public static PreviewSaveResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// 统一预览与编辑会话状态机（纯逻辑，可独立单元测试）。
/// 统一管理图片与便笺的编辑态、精确脏状态（含撤销回基准归零）、保存中防重入与确认弹窗状态。
/// </summary>
public sealed class UnifiedEditSession
{
    private object[] _imageBaseline = [];
    private object[] _imageCurrent = [];
    private PreviewSessionMode _modeBeforeTransient = PreviewSessionMode.Preview;

    public PreviewSessionMode Mode { get; private set; } = PreviewSessionMode.Preview;
    public Guid? CurrentItemId { get; private set; }
    public bool IsNote { get; private set; }
    public bool IsSaving => Mode == PreviewSessionMode.Saving;
    public bool IsConfirmingDiscard => Mode == PreviewSessionMode.ConfirmingDiscard;

    public string OriginalContent { get; private set; } = string.Empty;
    public string CurrentContent { get; private set; } = string.Empty;

    /// <summary>当前是否存在未保存修改（严格比对基准，绝不仅凭撤销栈长度判断）。</summary>
    public bool HasUnsavedChanges => IsNote
        ? !string.Equals(CurrentContent, OriginalContent, StringComparison.Ordinal)
        : !ReferenceSequenceEquals(_imageBaseline, _imageCurrent);

    /// <summary>等价于 <see cref="HasUnsavedChanges"/>。</summary>
    public bool IsDirty => HasUnsavedChanges;

    /// <summary>是否允许触发保存（有实质改动且未在保存或关闭流程中）。</summary>
    public bool CanSave =>
        HasUnsavedChanges &&
        Mode is not PreviewSessionMode.Saving and not PreviewSessionMode.Closing;

    /// <summary>当前是否处于任一编辑或未保存保护态（用于控制失焦不自动关闭）。</summary>
    public bool IsInEditOrDirtyState =>
        Mode is PreviewSessionMode.ImageEditing
            or PreviewSessionMode.NoteEditing
            or PreviewSessionMode.Saving
            or PreviewSessionMode.ConfirmingDiscard
        || HasUnsavedChanges;

    /// <summary>切换到新的预览项目时重置会话状态。</summary>
    public void ResetForItem(Guid itemId, bool isNote, string? noteContent = null)
    {
        CurrentItemId = itemId;
        IsNote = isNote;
        OriginalContent = isNote ? (noteContent ?? string.Empty) : string.Empty;
        CurrentContent = OriginalContent;
        _imageBaseline = [];
        _imageCurrent = [];
        Mode = PreviewSessionMode.Preview;
        _modeBeforeTransient = PreviewSessionMode.Preview;
    }

    /// <summary>进入图片原地标注编辑模式；仅进入编辑绝不标记为已修改。</summary>
    public void EnterImageEdit(IReadOnlyList<object>? baselineAnnotations = null)
    {
        if (IsNote || Mode == PreviewSessionMode.Closing) return;
        _imageBaseline = baselineAnnotations is null ? [] : CopyRefs(baselineAnnotations);
        _imageCurrent = (object[])_imageBaseline.Clone();
        Mode = PreviewSessionMode.ImageEditing;
        _modeBeforeTransient = Mode;
    }

    /// <summary>同步图片当前标注快照序列；当撤销/删改回到基准序列时自动恢复未修改状态。</summary>
    public void UpdateImageAnnotations(IReadOnlyList<object> currentAnnotations)
    {
        if (IsNote) return;
        _imageCurrent = CopyRefs(currentAnnotations);
    }

    /// <summary>退出图片编辑回到预览态（取消或丢弃修改时清空当前未保存序列）。</summary>
    public void ExitImageEditToPreview(bool discardChanges = true)
    {
        if (IsNote) return;
        if (discardChanges)
            _imageCurrent = (object[])_imageBaseline.Clone();
        Mode = PreviewSessionMode.Preview;
        _modeBeforeTransient = PreviewSessionMode.Preview;
    }

    /// <summary>用户点击便笺正文进入文字输入态（仅聚焦不标脏）。</summary>
    public void EnterNoteEditing()
    {
        if (!IsNote || Mode is PreviewSessionMode.ConfirmingDiscard or PreviewSessionMode.Saving or PreviewSessionMode.Closing) return;
        Mode = PreviewSessionMode.NoteEditing;
        _modeBeforeTransient = Mode;
    }

    /// <summary>用户点击便笺正文外部空白区域，退出文字输入焦点但保留已输入内容与脏状态。</summary>
    public void ExitNoteEditingFocus()
    {
        if (!IsNote || Mode != PreviewSessionMode.NoteEditing) return;
        Mode = PreviewSessionMode.Preview;
        _modeBeforeTransient = PreviewSessionMode.Preview;
    }

    /// <summary>更新便笺当前正文（绝不 Trim；改回与原文完全一致时自动清除脏状态）。</summary>
    public void UpdateNoteContent(string content)
    {
        if (!IsNote) return;
        CurrentContent = content ?? string.Empty;
    }

    /// <summary>开始保存（防重入；若已在保存或关闭中返回 false）。</summary>
    public bool BeginSaving()
    {
        if (Mode is PreviewSessionMode.Saving or PreviewSessionMode.Closing) return false;
        _modeBeforeTransient = Mode == PreviewSessionMode.ConfirmingDiscard ? _modeBeforeTransient : Mode;
        Mode = PreviewSessionMode.Saving;
        return true;
    }

    /// <summary>保存成功：刷新保存基准、清除脏状态，图片返回预览态，便笺保持原有编辑/预览态。</summary>
    public void CompleteSavingSuccess(string? savedNoteContent = null, bool returnToPreviewForImage = true)
    {
        if (IsNote)
        {
            var committed = savedNoteContent ?? CurrentContent;
            OriginalContent = committed;
            CurrentContent = committed;
            Mode = _modeBeforeTransient == PreviewSessionMode.NoteEditing
                ? PreviewSessionMode.NoteEditing
                : PreviewSessionMode.Preview;
        }
        else
        {
            _imageBaseline = [];
            _imageCurrent = [];
            Mode = returnToPreviewForImage ? PreviewSessionMode.Preview : PreviewSessionMode.ImageEditing;
        }
        _modeBeforeTransient = Mode;
    }

    /// <summary>保存失败：保留全部未保存内容与编辑态，不允许丢弃或关闭。</summary>
    public void CompleteSavingFailure()
    {
        if (Mode != PreviewSessionMode.Saving) return;
        Mode = _modeBeforeTransient == PreviewSessionMode.Saving
            ? (IsNote ? PreviewSessionMode.NoteEditing : PreviewSessionMode.ImageEditing)
            : _modeBeforeTransient;
    }

    /// <summary>进入未保存确认浮层状态（防重复弹出）。</summary>
    public bool BeginConfirmingDiscard()
    {
        if (Mode is PreviewSessionMode.ConfirmingDiscard or PreviewSessionMode.Saving or PreviewSessionMode.Closing)
            return false;
        _modeBeforeTransient = Mode;
        Mode = PreviewSessionMode.ConfirmingDiscard;
        return true;
    }

    /// <summary>确认弹窗选择「取消」：返回弹窗前的完整编辑态与脏内容。</summary>
    public void CancelConfirmingDiscard()
    {
        if (Mode != PreviewSessionMode.ConfirmingDiscard) return;
        Mode = _modeBeforeTransient;
    }

    /// <summary>确认弹窗选择「不保存」：丢弃未保存内容恢复基准。</summary>
    public void DiscardUnsavedChanges()
    {
        if (IsNote)
        {
            CurrentContent = OriginalContent;
        }
        else
        {
            _imageCurrent = (object[])_imageBaseline.Clone();
        }
        Mode = PreviewSessionMode.Preview;
        _modeBeforeTransient = PreviewSessionMode.Preview;
    }

    public void MarkClosing()
    {
        Mode = PreviewSessionMode.Closing;
    }

    private static object[] CopyRefs(IReadOnlyList<object> list)
    {
        if (list.Count == 0) return [];
        var arr = new object[list.Count];
        for (int i = 0; i < list.Count; i++) arr[i] = list[i];
        return arr;
    }

    private static bool ReferenceSequenceEquals(object[] a, object[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!ReferenceEquals(a[i], b[i]) && !Equals(a[i], b[i]))
                return false;
        }
        return true;
    }
}

/// <summary>统一预览与编辑中心窗口内键盘快捷键路由动作。</summary>
public enum PreviewKeyCommand
{
    /// <summary>交由焦点控件或输入法原生处理（绝不截获）。</summary>
    PassToFocusedControl,
    /// <summary>忽略（如重复按键）。</summary>
    ConsumeNoOp,
    /// <summary>请求关闭窗口（走统一未保存确认守卫）。</summary>
    RequestClose,
    /// <summary>请求退出当前图片编辑或关闭窗口。</summary>
    RequestEscape,
    /// <summary>保存当前修改（Ctrl+S）。</summary>
    Save,
    /// <summary>切换到上一项（走统一未保存确认守卫）。</summary>
    NavigatePrevious,
    /// <summary>切换到下一项（走统一未保存确认守卫）。</summary>
    NavigateNext,
    /// <summary>确认弹窗：取消关闭。</summary>
    ConfirmDialogCancel,
    /// <summary>确认弹窗：执行保存。</summary>
    ConfirmDialogSave,
}

/// <summary>窗口内按键仲裁输入上下文。</summary>
public readonly record struct PreviewKeyContext(
    PreviewSessionMode Mode,
    bool IsNote,
    bool IsNoteTextFocused,
    bool IsImageTextBoxFocused,
    bool IsImeComposing,
    bool IsConfirmDialogOpen,
    bool IsRepeat,
    bool HasCtrl,
    bool HasAlt,
    bool HasShift);

/// <summary>
/// 统一预览与编辑中心快捷键冲突与失焦保护纯策略（可 100% 单元测试）。
/// 严格执行：输入法优先 → 确认弹窗优先 → 文本输入保护 → 窗口级导航与快捷键。
/// </summary>
public static class PreviewShortcutPolicy
{
    public static PreviewKeyCommand EvaluateSpace(PreviewKeyContext ctx)
    {
        if (ctx.IsImeComposing) return PreviewKeyCommand.PassToFocusedControl;
        if (ctx.IsConfirmDialogOpen) return PreviewKeyCommand.ConsumeNoOp;
        if (ctx.HasCtrl || ctx.HasAlt || ctx.HasShift) return PreviewKeyCommand.PassToFocusedControl;

        // 便笺正文输入中或图片标注文字工具输入中：必须正常输入空格，绝不关闭预览
        if (ctx.IsNoteTextFocused || ctx.IsImageTextBoxFocused)
            return PreviewKeyCommand.PassToFocusedControl;

        if (ctx.IsRepeat) return PreviewKeyCommand.ConsumeNoOp;
        return PreviewKeyCommand.RequestClose;
    }

    public static PreviewKeyCommand EvaluateEscape(PreviewKeyContext ctx)
    {
        if (ctx.IsImeComposing) return PreviewKeyCommand.PassToFocusedControl;
        if (ctx.IsConfirmDialogOpen) return PreviewKeyCommand.ConfirmDialogCancel;
        if (ctx.IsImageTextBoxFocused) return PreviewKeyCommand.PassToFocusedControl;
        return PreviewKeyCommand.RequestEscape;
    }

    public static PreviewKeyCommand EvaluateEnter(PreviewKeyContext ctx)
    {
        if (ctx.IsImeComposing) return PreviewKeyCommand.PassToFocusedControl;
        if (ctx.IsConfirmDialogOpen) return PreviewKeyCommand.ConfirmDialogSave;
        return PreviewKeyCommand.PassToFocusedControl;
    }

    public static PreviewKeyCommand EvaluateNavigationArrow(PreviewKeyContext ctx, bool isLeft)
    {
        if (ctx.IsImeComposing) return PreviewKeyCommand.PassToFocusedControl;
        if (ctx.IsConfirmDialogOpen) return PreviewKeyCommand.ConsumeNoOp;
        if (ctx.HasCtrl || ctx.HasAlt || ctx.HasShift) return PreviewKeyCommand.PassToFocusedControl;

        // 便笺正文输入中、图片文字输入中、或图片编辑模式（方向键用于微调选中标注）均不切图
        if (ctx.IsNoteTextFocused || ctx.IsImageTextBoxFocused || ctx.Mode == PreviewSessionMode.ImageEditing)
            return PreviewKeyCommand.PassToFocusedControl;

        return isLeft ? PreviewKeyCommand.NavigatePrevious : PreviewKeyCommand.NavigateNext;
    }

    public static PreviewKeyCommand EvaluateCtrlS(PreviewKeyContext ctx)
    {
        if (ctx.IsImeComposing) return PreviewKeyCommand.PassToFocusedControl;
        if (ctx.IsConfirmDialogOpen) return PreviewKeyCommand.ConsumeNoOp;
        if (!ctx.HasCtrl || ctx.HasAlt || ctx.HasShift) return PreviewKeyCommand.PassToFocusedControl;

        if (ctx.Mode is PreviewSessionMode.ImageEditing or PreviewSessionMode.NoteEditing || ctx.IsNote)
            return PreviewKeyCommand.Save;

        return PreviewKeyCommand.PassToFocusedControl;
    }

    /// <summary>
    /// 窗口失焦时是否允许自动关闭：
    /// - 仅在纯预览态、无未保存修改、且没有任何浮层/对话框/右键菜单时允许关闭；
    /// - 正在编辑或有未保存修改时绝不销毁窗口或丢失修改。
    /// </summary>
    public static bool ShouldCloseOnDeactivate(
        PreviewSessionMode mode,
        bool hasUnsavedChanges,
        bool isConfirmDialogOpen,
        bool isModalFileDialogOpen,
        bool isContextMenuOpen)
    {
        if (hasUnsavedChanges) return false;
        if (isConfirmDialogOpen || isModalFileDialogOpen || isContextMenuOpen) return false;
        return mode == PreviewSessionMode.Preview;
    }
}
