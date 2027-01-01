using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;
using Sillshot.Services;

namespace Sillshot.Line;

/// <summary>
/// 晾衣绳统一拖拽协调器（第 07 项优化）：
/// 统一接管单卡、折叠图集与展开图集成员的按压、方向仲裁、横向排序动态让位、
/// 中央停留 250ms 叠放、向下透明虚影拖出、边缘自动滚动及全路径异常恢复。
/// </summary>
public partial class LineWindow
{
    private LineDragSession? _dragSession;
    private FrameworkElement? _draggedElement;
    private StackPeg? _draggedMemberParentStack;
    private PegView? _draggedMemberPeg;
    private LineSlotDescriptor[] _logicalSlots = [];
    private double _dragSlotSpacingDip = 180.0;
    private int _dragOriginalZIndex;
    private double _lastCursorXDip;
    private long _lastMoveTickMs;
    private bool _recheckAfterMove;

    private Border? _dragPlaceholder;
    private FrameworkElement? _highlightedStackTarget;
    private Guid? _highlightedStackTargetKey;
    private bool _suppressNextStackDrop;

    private DispatcherTimer? _dragWatch;
    private bool _memberOutside;
    private long _lastEdgeTick;
    private int _initialViewport;
    private int LocalSourceIndex => _dragSession!.OriginalLogicalIndex + _initialViewport - _viewport.Offset;

    private bool CaptureDrag(FrameworkElement element)
    {
        _initialViewport = _viewport.Offset;
        _memberOutside = false;
        if (!element.CaptureMouse())
        {
            CancelActiveDrag();
            return false;
        }
        if (_dragWatch is null)
        {
            _dragWatch = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
            _dragWatch.Tick += OnDragWatch;
        }
        _dragWatch.Start();
        return true;
    }

    // MouseMove stops when the pointer is stationary. Only watch during an internal gesture.
    private void OnDragWatch(object? sender, EventArgs e)
    {
        var session = _dragSession;
        if (session is null || session.HasStartedExternalDrag) { _dragWatch?.Stop(); return; }
        if (session.HasCommitted || session.State == LineDragState.Cancelled) return;
        if (!_closed && Mouse.LeftButton == MouseButtonState.Released && TryCommitShownStack("watch")) return;
        if (_closed || _draggedElement?.IsMouseCaptured != true ||
            (NativeMethods.GetAsyncKeyState(0x1B) & 0x8000) != 0)
        {
            CancelActiveDrag();
            return;
        }
        if (session.GroupId is not null || (_draggedMemberPeg != null && !_memberOutside) ||
            session.State is not (LineDragState.Reordering or LineDragState.StackPending)) return;
        if (Environment.TickCount64 - _lastMoveTickMs < 40 ||
            !_recheckAfterMove) return;
        _recheckAfterMove = false;
        UpdateReorderAndStackCandidate(_lastCursorXDip);
    }

    private DispatcherTimer? _edgeScrollTimer;
    private long _edgeEnterTickMs;
    private int _edgeSide; // -1 左边缘，+1 右边缘，0 不在边缘
    private double _edgeAccumDip;

    /// <summary>当前是否处于任一活跃拖拽会话中（用于全局互斥：冻结自动收起、暂停空格预览与悬停浏览）。</summary>
    internal bool IsUnifiedDragging => _dragSession is { IsDraggingMovement: true };

    private void WirePegUnifiedDrag(PegView peg)
    {
        peg.DragPointerDownHandler = OnPegUnifiedMouseDown;
        peg.DragPointerMoveHandler = OnPegUnifiedMouseMove;
        peg.DragPointerUpHandler = OnPegUnifiedMouseUp;
    }

    private void WireStackUnifiedDrag(StackPeg stack)
    {
        stack.StackPointerDownHandler = OnStackUnifiedMouseDown;
        stack.StackPointerMoveHandler = OnStackUnifiedMouseMove;
        stack.StackPointerUpHandler = OnStackUnifiedMouseUp;
        stack.MemberPointerDownHandler = OnExpandedMemberMouseDown;
        stack.MemberPointerMoveHandler = OnExpandedMemberMouseMove;
        stack.MemberPointerUpHandler = OnExpandedMemberMouseUp;
    }

    // ==================== 1. 独立相框拖拽 ====================

    private bool OnPegUnifiedMouseDown(PegView peg, MouseButtonEventArgs e)
    {
        if (_closed || _dragSession is not null) return false;
        var shot = _store.Shots.FirstOrDefault(s => s.Id == peg.Shot.Id);
        if (shot is null) return false;

        var slots = CaptureLogicalSlots();
        int logicalIdx = Array.FindIndex(slots, s => s.ShotId == shot.Id);
        if (logicalIdx < 0) return false;

        var stagePt = e.GetPosition(Stage);
        var localPt = e.GetPosition(peg);

        _logicalSlots = slots;
        _dragSlotSpacingDip = Math.Max(60.0, _lastSlotSpacing > 10 ? _lastSlotSpacing : peg.Width + 16);
        _draggedElement = peg;
        _draggedMemberParentStack = null;
        _draggedMemberPeg = null;
        _dragOriginalZIndex = Panel.GetZIndex(peg);
        _lastCursorXDip = stagePt.X;
        _lastMoveTickMs = Environment.TickCount64;
        _recheckAfterMove = false;

        _dragSession = new LineDragSession
        {
            ShotId = shot.Id,
            OriginalLogicalIndex = logicalIdx,
            OriginalPinned = shot.Pinned,
            PressPointXDip = stagePt.X,
            PressPointYDip = stagePt.Y,
            GrabOffsetXDip = localPt.X,
            GrabOffsetYDip = localPt.Y,
            MonitorDpiScale = Geometry.Scale,
            State = LineDragState.Pressed,
            CurrentInsertIndex = logicalIdx,
        };

        peg.SetDragPressedVisual(true);
        return CaptureDrag(peg);
    }

    private bool OnPegUnifiedMouseMove(PegView peg, MouseEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedElement, peg)) return false;

        if (_dragSession.HasStartedExternalDrag || _dragSession.HasCommitted ||
            _dragSession.State == LineDragState.Cancelled) return true;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (!TryCommitShownStack("move-up")) CancelActiveDrag();
            return true;
        }

        var stagePt = e.GetPosition(Stage);
        double dx = stagePt.X - _dragSession.PressPointXDip;
        double dy = stagePt.Y - _dragSession.PressPointYDip;
        TrackCursor(stagePt.X);

        double pegTop = Canvas.GetTop(peg);
        if (double.IsNaN(pegTop)) pegTop = 0;
        bool belowCard = stagePt.Y > pegTop + peg.ActualHeight + 8.0;

        var prevState = _dragSession.State;
        var nextIntent = LineDragEngine.EvaluateDragIntent(dx, dy, prevState, belowCard);

        if (nextIntent == LineDragState.Pressed)
            return true;

        // 首次脱离 Pressed：进入拖拽互斥态（暂停空格预览、悬停浏览与自动隐藏）
        if (prevState == LineDragState.Pressed)
            EnterDragMutualExclusion();

        // 1) 向下拖出：原卡片留在绳上，创建无夹子透明虚影走系统原生拖放
        if (nextIntent == LineDragState.ExternalDragging)
        {
            StartExternalExportForPeg(peg, _dragSession.ShotId!.Value, _dragSession.GrabOffsetXDip, _dragSession.GrabOffsetYDip);
            return true;
        }

        if (nextIntent == LineDragState.Dragging)
        {
            _dragSession.State = nextIntent;
            return true;
        }

        // 2) 横向整理 / 叠放等待
        if (prevState is LineDragState.Pressed or LineDragState.Dragging &&
            nextIntent == LineDragState.Reordering)
        {
            BeginReorderVisuals(peg, _dragSession.OriginalLogicalIndex);
        }

        _dragSession.State = nextIntent;
        peg.SetImmediateReorderTranslation(dx, Math.Clamp(dy * 0.25, -14, 18));
        UpdateReorderAndStackCandidate(stagePt.X);
        UpdateEdgeScrollForCursor(stagePt.X);
        return true;
    }

    private bool OnPegUnifiedMouseUp(PegView peg, MouseButtonEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedElement, peg)) return false;

        var session = _dragSession;
        if (session.HasStartedExternalDrag || session.HasCommitted || session.State == LineDragState.Cancelled) return true;
        if (TryCommitShownStack("card-up")) return true;
        // Let PegView read its pressed flag before LostMouseCapture clears it.
        if (session.State != LineDragState.Pressed && peg.IsMouseCaptured) peg.ReleaseMouseCapture();

        // 若始终停留在 Pressed（移动距离未达阈值），退回普通单击反馈路径，不吞单击
        if (session.State == LineDragState.Pressed)
        {
            peg.SetDragPressedVisual(false);
            CleanupDragSessionOnly();
            return false;
        }

        peg.CancelClickForDrag();
        if (session.IsDraggingMovement)
            ResolveRelease(session, e.GetPosition(Stage));
        CommitActiveDrag();
        return true;
    }

    // ==================== 2. 折叠图集整体拖拽 ====================

    private bool OnStackUnifiedMouseDown(StackPeg stack, MouseButtonEventArgs e)
    {
        if (_closed || _dragSession is not null || stack.IsExpanded) return false;
        if (stack.GroupId is not { } gid) return false;

        var slots = CaptureLogicalSlots();
        int logicalIdx = Array.FindIndex(slots, s => s.GroupId == gid);
        if (logicalIdx < 0) return false;

        var members = _store.GetGroup(gid);
        if (members.Count < 2) return false;

        var stagePt = e.GetPosition(Stage);
        var localPt = e.GetPosition(stack);

        _logicalSlots = slots;
        _dragSlotSpacingDip = Math.Max(60.0, _lastSlotSpacing > 10 ? _lastSlotSpacing : stack.Width + 16);
        _draggedElement = stack;
        _draggedMemberParentStack = null;
        _draggedMemberPeg = null;
        _dragOriginalZIndex = Panel.GetZIndex(stack);
        _lastCursorXDip = stagePt.X;
        _lastMoveTickMs = Environment.TickCount64;
        _recheckAfterMove = false;

        _dragSession = new LineDragSession
        {
            GroupId = gid,
            OriginalLogicalIndex = logicalIdx,
            OriginalPinned = members.Any(m => m.Pinned),
            PressPointXDip = stagePt.X,
            PressPointYDip = stagePt.Y,
            GrabOffsetXDip = localPt.X,
            GrabOffsetYDip = localPt.Y,
            MonitorDpiScale = Geometry.Scale,
            State = LineDragState.Pressed,
            CurrentInsertIndex = logicalIdx,
        };

        return CaptureDrag(stack);
    }

    private bool OnStackUnifiedMouseMove(StackPeg stack, MouseEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedElement, stack)) return false;

        if (_dragSession.HasStartedExternalDrag || _dragSession.HasCommitted ||
            _dragSession.State == LineDragState.Cancelled) return true;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (!TryCommitShownStack("move-up")) CancelActiveDrag();
            return true;
        }

        var stagePt = e.GetPosition(Stage);
        double dx = stagePt.X - _dragSession.PressPointXDip;
        double dy = stagePt.Y - _dragSession.PressPointYDip;
        TrackCursor(stagePt.X);

        // 保留原有「上提抽顶牌」手势
        if ((_dragSession.State is LineDragState.Pressed or LineDragState.Dragging) && dy <= -36 && Math.Abs(dy) > Math.Abs(dx) * 1.2)
        {
            var gid = _dragSession.GroupId!.Value;
            if (stack.IsMouseCaptured) stack.ReleaseMouseCapture();
            CleanupDragSessionOnly();
            var members = _store.GetGroup(gid);
            if (members.Count > 0)
            {
                _store.DetachMember(gid, members[0].Id);
                RebuildPegs();
            }
            return true;
        }

        double stackTop = Canvas.GetTop(stack);
        if (double.IsNaN(stackTop)) stackTop = 0;
        bool belowCard = stagePt.Y > stackTop + stack.ActualHeight + 8.0;

        var prevState = _dragSession.State;
        var nextIntent = LineDragEngine.EvaluateDragIntent(dx, dy, prevState, belowCard);
        if (nextIntent == LineDragState.Pressed) return true;

        if (prevState == LineDragState.Pressed)
            EnterDragMutualExclusion();

        if (nextIntent == LineDragState.ExternalDragging)
        {
            StartExternalExportForStack(stack, _dragSession.GroupId!.Value, _dragSession.GrabOffsetXDip, _dragSession.GrabOffsetYDip);
            return true;
        }

        if (prevState is LineDragState.Pressed or LineDragState.Dragging &&
            nextIntent == LineDragState.Reordering)
        {
            BeginReorderVisuals(stack, _dragSession.OriginalLogicalIndex);
        }

        if (nextIntent == LineDragState.Dragging)
        {
            _dragSession.State = nextIntent;
            return true;
        }
        _dragSession.State = LineDragState.Reordering;
        stack.SetImmediateReorderTranslation(dx, Math.Clamp(dy * 0.2, -12, 16));
        UpdateReorderAndStackCandidate(stagePt.X);
        UpdateEdgeScrollForCursor(stagePt.X);
        return true;
    }

    private bool OnStackUnifiedMouseUp(StackPeg stack, MouseButtonEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedElement, stack)) return false;

        var session = _dragSession;
        if (session.HasStartedExternalDrag || session.HasCommitted || session.State == LineDragState.Cancelled) return true;
        if (TryCommitShownStack("card-up")) return true;
        if (stack.IsMouseCaptured) stack.ReleaseMouseCapture();

        if (session.State == LineDragState.Pressed)
        {
            CleanupDragSessionOnly();
            stack.Expand();
            return true;
        }

        stack.SuppressNextClickExpand();
        CommitActiveDrag();
        return true;
    }

    // ==================== 3. 展开图集内部成员拖拽（调序 / 独立取出 / 叠放 / 向下导出副本） ====================

    private long _lastGroupEdgeScrollMs;

    private bool OnExpandedMemberMouseDown(StackPeg stack, PegView member, MouseButtonEventArgs e)
    {
        if (_closed || _dragSession is not null || stack.GroupId is not { } gid) return false;
        var shot = _store.Shots.FirstOrDefault(s => s.Id == member.Shot.Id);
        if (shot is null) return false;

        // 展开图集多选：Ctrl + 单击追加/取消，Shift + 单击连续范围选择（不触发拖拽与复制）
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Control) || mods.HasFlag(ModifierKeys.Shift))
        {
            if (stack.HandleMemberClickSelection(shot.Id, mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Shift)))
            {
                member.CancelClickForDrag();
                return true;
            }
        }

        var slots = CaptureLogicalSlots();
        var stagePt = e.GetPosition(Stage);
        var localPt = e.GetPosition(member);

        _logicalSlots = slots;
        _dragSlotSpacingDip = Math.Max(60.0, _lastSlotSpacing > 10 ? _lastSlotSpacing : member.Width + 16);
        _draggedElement = member;
        _draggedMemberParentStack = stack;
        _draggedMemberPeg = member;
        _dragOriginalZIndex = Panel.GetZIndex(member);
        _lastCursorXDip = stagePt.X;
        _lastMoveTickMs = Environment.TickCount64;
        _recheckAfterMove = false;

        _dragSession = new LineDragSession
        {
            ShotId = shot.Id,
            SourceGroupId = gid,
            OriginalGroupOrder = shot.GroupOrder,
            OriginalLogicalIndex = Array.FindIndex(slots, s => s.GroupId == gid),
            OriginalPinned = shot.Pinned,
            PressPointXDip = stagePt.X,
            PressPointYDip = stagePt.Y,
            GrabOffsetXDip = localPt.X,
            GrabOffsetYDip = localPt.Y,
            MonitorDpiScale = Geometry.Scale,
            State = LineDragState.Pressed,
            CurrentInsertIndex = Math.Max(0, Array.FindIndex(slots, s => s.GroupId == gid)),
        };

        member.SetDragPressedVisual(true);
        return CaptureDrag(member);
    }

    private bool OnExpandedMemberMouseMove(StackPeg stack, PegView member, MouseEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedMemberPeg, member)) return false;

        if (_dragSession.HasStartedExternalDrag || _dragSession.HasCommitted ||
            _dragSession.State == LineDragState.Cancelled) return true;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (!TryCommitShownStack("move-up")) CancelActiveDrag();
            return true;
        }

        var stagePt = e.GetPosition(Stage);
        double dx = stagePt.X - _dragSession.PressPointXDip;
        double dy = stagePt.Y - _dragSession.PressPointYDip;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (_dragSession.State == LineDragState.Pressed && dist < LineMotionProfile.DragStartThresholdDip)
            return true;

        TrackCursor(stagePt.X);

        if (_dragSession.State == LineDragState.Pressed)
        {
            EnterDragMutualExclusion();
            member.SetDragLiftedVisual(true);
            Panel.SetZIndex(member, 999);
            _dragSession.State = LineDragState.Reordering;
        }

        double stackLeft = Canvas.GetLeft(stack);
        if (double.IsNaN(stackLeft)) stackLeft = 0;
        double stackTop = Canvas.GetTop(stack);
        if (double.IsNaN(stackTop)) stackTop = 0;
        double stackBottom = stackTop + stack.ActualHeight;

        var (dropKind, _) = LineDragEngine.EvaluateExpandedMemberDrop(
            stagePt.X, stagePt.Y,
            stackLeft, stack.ActualWidth,
            stackTop, stackBottom,
            stack.MemberIds.Count,
            stack.DragMemberPitch);

        // 拖出展开图集底部：启动透明虚影导出完整副本，绝不改变原图集成员关系
        if (dropKind == ExpandedMemberDropKind.ExternalCopyExport)
        {
            StartExternalExportForPeg(member, _dragSession.ShotId!.Value, _dragSession.GrabOffsetXDip, _dragSession.GrabOffsetYDip);
            return true;
        }

        member.SetImmediateReorderTranslation(dx, dy);

        // 拖到图集外部横向绳带上：允许与外部其他卡片/图集进行叠放或空位插入预览
        if (dropKind == ExpandedMemberDropKind.DetachToLineSlot)
        {
            if (!_memberOutside) stack.ClearMemberReorderPreview();
            _memberOutside = true;
            UpdateReorderAndStackCandidate(stagePt.X);
        }
        else
        {
            if (_memberOutside) ResetNeighborOffsetsImmediate();
            _memberOutside = false;
            _dragSession.State = LineDragState.Reordering;
            _dragSession.CandidateStackTargetKey = null;
            _dragSession.CurrentInsertIndex = _dragSession.OriginalLogicalIndex;
            ClearStackHighlight();

            // 靠近展开图集顶部/底部时自动滚动，便于大型图集跨页拖拽排序
            var now = Environment.TickCount64;
            if (now - _lastGroupEdgeScrollMs >= 220)
            {
                if (stagePt.Y < stackTop + 34 && stack.ExpandOffset > 0)
                {
                    if (stack.TurnExpandWheel(120)) _lastGroupEdgeScrollMs = now;
                }
                else if (stagePt.Y > stackBottom - 34 && stack.HiddenBelow > 0)
                {
                    if (stack.TurnExpandWheel(-120)) _lastGroupEdgeScrollMs = now;
                }
            }

            // 组内纵向排序：实时平滑让位预览，不修改 ShotStore
            var targetOrder = LineDragEngine.ExpandedDropOrder(
                stack.ExpandOffset,
                stack.ExpandVisibleCount,
                stack.MemberIds.Count,
                stagePt.Y - stackTop - _dragSession.GrabOffsetYDip,
                stack.DragMemberPitch);
            stack.PreviewMemberReorder(_dragSession.ShotId!.Value, targetOrder);
        }
        return true;
    }

    private bool OnExpandedMemberMouseUp(StackPeg stack, PegView member, MouseButtonEventArgs e)
    {
        if (_dragSession is null || !ReferenceEquals(_draggedMemberPeg, member)) return false;

        var session = _dragSession;
        if (session.HasStartedExternalDrag || session.HasCommitted || session.State == LineDragState.Cancelled) return true;
        if (TryCommitShownStack("card-up")) return true;
        // Let PegView read its pressed flag before LostMouseCapture clears it.
        if (session.State != LineDragState.Pressed && member.IsMouseCaptured) member.ReleaseMouseCapture();

        if (session.State == LineDragState.Pressed)
        {
            member.SetDragPressedVisual(false);
            CleanupDragSessionOnly();
            return false;
        }

        member.CancelClickForDrag();

        var stagePt = e.GetPosition(Stage);
        double stackLeft = Canvas.GetLeft(stack);
        if (double.IsNaN(stackLeft)) stackLeft = 0;
        double stackTop = Canvas.GetTop(stack);
        if (double.IsNaN(stackTop)) stackTop = 0;
        double stackBottom = stackTop + stack.ActualHeight;

        var (dropKind, targetMemberOrder) = LineDragEngine.EvaluateExpandedMemberDrop(
            stagePt.X, stagePt.Y,
            stackLeft, stack.ActualWidth,
            stackTop, stackBottom,
            stack.MemberIds.Count,
            stack.DragMemberPitch);

        targetMemberOrder = LineDragEngine.ExpandedDropOrder(stack.ExpandOffset,
            stack.ExpandVisibleCount, stack.MemberIds.Count, stagePt.Y - stackTop - session.GrabOffsetYDip,
            stack.DragMemberPitch);
        if (dropKind == ExpandedMemberDropKind.DetachToLineSlot || _highlightedStackTargetKey.HasValue)
            ResolveRelease(session, stagePt);
        var gid = session.SourceGroupId!.Value;
        var sid = session.ShotId!.Value;
        session.HasCommitted = true;

        bool stackedFromMember = false;
        try
        {
            if (session.State == LineDragState.StackReady && session.CandidateStackTargetKey is { } targetKey)
            {
                Guid? tShot = session.CandidateStackTargetIsGroup ? null : targetKey;
                Guid? tGroup = session.CandidateStackTargetIsGroup ? targetKey : null;
                var prevVisualLefts = SnapshotVisualLeftsByKey();
                ResetAllDragVisuals();
                _suppressNextStackDrop = true;
                Guid? newGid;
                try
                {
                    newGid = _store.StackByDrag(sid, tShot, tGroup);
                    if (newGid is not null)
                    {
                        _rebuildQueued = false;
                        RebuildPegs();
                    }
                }
                finally { _suppressNextStackDrop = false; }

                if (newGid is { } stackedGid)
                {
                    stackedFromMember = true;
                    ApplyFlipAfterLayout(prevVisualLefts, stackedGid, targetKey);
                    TriggerRopeBounce(2.0);
                }
                else
                    ShowTransientHint("叠放目标已变化，请重试");
            }
            else if (dropKind == ExpandedMemberDropKind.DetachToLineSlot)
            {
                var prevVisualLefts = SnapshotVisualLeftsByKey();
                ResetAllDragVisuals();
                _store.DetachMemberToSlot(gid, sid, _viewport.Offset + session.CurrentInsertIndex);
                _rebuildQueued = false;
                RebuildPegs();
                ApplyFlipAfterLayout(prevVisualLefts, null, null);
                TriggerRopeBounce(1.8);
            }
            else if (dropKind == ExpandedMemberDropKind.ReorderInsideGroup && targetMemberOrder != session.OriginalGroupOrder)
            {
                ResetAllDragVisuals();
                _store.ReorderGroupMember(gid, sid, targetMemberOrder);
            }
        }
        finally
        {
            if (!stackedFromMember) ResetAllDragVisuals();
            CleanupDragSessionOnly();
        }
        return true;
    }

    // ==================== 4. 核心排序让位、叠放停留与外部虚影导出 ====================

    private LineSlotDescriptor[] CaptureLogicalSlots()
    {
        var list = new List<LineSlotDescriptor>(_orderedMounts.Count);
        foreach (var mount in _orderedMounts)
        {
            double left = Canvas.GetLeft(mount);
            if (double.IsNaN(left)) left = 0;
            double width = mount.ActualWidth > 1 ? mount.ActualWidth : mount.Width;
            if (mount is PegView peg)
            {
                list.Add(new LineSlotDescriptor(peg.Shot.Id, null, peg.Shot.Pinned, left, width, peg.Shot.Kind));
            }
            else if (mount is StackPeg st && st.GroupId is { } gid)
            {
                var members = _store.GetGroup(gid);
                list.Add(new LineSlotDescriptor(
                    null, gid,
                    members.Any(m => m.Pinned),
                    left, width,
                    members.FirstOrDefault()?.Kind));
            }
        }
        return list.ToArray();
    }

    private void BeginReorderVisuals(FrameworkElement dragged, int originalLogicalIndex)
    {
        if (dragged is PegView peg) peg.SetDragLiftedVisual(true);
        else if (dragged is StackPeg st) st.SetDragLiftedVisual(true);

        Panel.SetZIndex(dragged, 999);
        ShowDragPlaceholderAt(originalLogicalIndex, dragged.ActualWidth > 1 ? dragged.ActualWidth : dragged.Width,
            dragged.ActualHeight > 1 ? dragged.ActualHeight : dragged.Height);
        TriggerRopeBounce(-1.5);
    }

    private void ShowDragPlaceholderAt(int logicalIndex, double width, double height)
    {
        RemoveDragPlaceholder();
        if (logicalIndex < 0 || logicalIndex >= _logicalSlots.Length) return;

        var slot = _logicalSlots[logicalIndex];
        _dragPlaceholder = new Border
        {
            Width = Math.Max(48, width - 16),
            Height = Math.Max(40, height - 28),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0x0A, 0x84, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x0A, 0x84, 0xFF)),
            BorderThickness = new Thickness(1.2),
            Opacity = LineMotionProfile.PlaceholderOpacity,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(_dragPlaceholder, slot.LeftDip + 8);
        Canvas.SetTop(_dragPlaceholder, PegView.FrameTop);
        Panel.SetZIndex(_dragPlaceholder, 1);
        Stage.Children.Add(_dragPlaceholder);
    }

    private void MoveDragPlaceholderTo(int insertIndex)
    {
        if (_dragPlaceholder is null || insertIndex < 0 || insertIndex >= _logicalSlots.Length) return;
        Canvas.SetLeft(_dragPlaceholder, _logicalSlots[insertIndex].LeftDip + 8);
    }

    private void RemoveDragPlaceholder()
    {
        if (_dragPlaceholder is null) return;
        Stage.Children.Remove(_dragPlaceholder);
        _dragPlaceholder = null;
    }

    private LineSlotDescriptor? CenterAt(Point p, LineDragSession session)
    {
        if (session.ShotId is null) return null;
        for (int i = 0; i < _logicalSlots.Length && i < _orderedMounts.Count; ++i)
        {
            var slot = _logicalSlots[i];
            var view = _orderedMounts[i];
            if (slot.Key == session.Key || ReferenceEquals(view, _draggedMemberParentStack)) continue;
            var rect = view is PegView peg ? peg.FrameBounds : new Rect(view.RenderSize);
            double shift = view is PegView pv ? pv.DragOffsetX : ((StackPeg)view).DragOffsetX;
            if (LineDragEngine.IsStackDrop(p.X - Canvas.GetLeft(view) - rect.Left - shift,
                    p.Y - Canvas.GetTop(view) - rect.Top, rect.Width, rect.Height))
                return slot;
        }
        return null;
    }

    private void ResolveRelease(LineDragSession session, Point p)
    {
        // The visible hint is a promise: don't re-hit-test a moving target on mouse-up.
        if (_highlightedStackTargetKey is Guid shown && _highlightedStackTarget != null)
        {
            session.State = LineDragState.StackReady;
            session.CandidateStackTargetKey = shown;
            session.CandidateStackTargetIsGroup = _highlightedStackTarget is StackPeg;
            return;
        }
        if (CenterAt(p, session) is { } target)
        {
            session.State = LineDragState.StackReady;
            session.CandidateStackTargetKey = target.Key;
            session.CandidateStackTargetIsGroup = target.IsGroup;
        }
        else if (session.State == LineDragState.StackReady)
        {
            session.State = LineDragState.Reordering;
            session.CurrentInsertIndex = LocalSourceIndex;
        }
    }

    private void UpdateReorderAndStackCandidate(double cursorXDip)
    {
        if (_dragSession is null || _logicalSlots.Length == 0) return;
        var point = Mouse.GetPosition(Stage);
        point.X = cursorXDip;
        if (CenterAt(point, _dragSession) is { } target)
        {
            _dragSession.State = LineDragState.StackReady;
            _dragSession.CandidateStackTargetKey = target.Key;
            _dragSession.CandidateStackTargetIsGroup = target.IsGroup;
            SetStackHighlight(target.Key, target.IsGroup);
            return;
        }

        bool wasStacking = _dragSession.State == LineDragState.StackReady;
        _dragSession.CandidateStackTargetKey = null;
        var eval = LineDragEngine.EvaluateSlotTarget(cursorXDip, _logicalSlots, LocalSourceIndex,
            _dragSession.OriginalPinned, _dragSession.GroupId != null, null, 0, 0, allowStack: false);
        _dragSession.State = eval.NextState;
        ClearStackHighlight();

        if (wasStacking || eval.TargetInsertIndex != _dragSession.CurrentInsertIndex)
        {
            int prevInsert = _dragSession.CurrentInsertIndex;
            _dragSession.CurrentInsertIndex = eval.TargetInsertIndex;
            MoveDragPlaceholderTo(eval.TargetInsertIndex);

            // 动态让位：仅更新非拖拽卡片的 RenderTransform（绝不调用 RebuildPegs）
            var offsets = LineDragEngine.ComputeReorderDisplacements(
                _logicalSlots.Length,
                LocalSourceIndex,
                eval.TargetInsertIndex,
                _dragSlotSpacingDip);

            double swayDir = eval.TargetInsertIndex > prevInsert ? -1.4 : 1.4;
            for (int i = 0; i < _orderedMounts.Count && i < offsets.Length; i++)
            {
                if (i == LocalSourceIndex) continue;
                var mount = _orderedMounts[i];
                if (mount is PegView pv) pv.AnimateReorderOffset(offsets[i], 0, Math.Abs(offsets[i]) > 1 ? swayDir : 0);
                else if (mount is StackPeg sp) sp.AnimateReorderOffset(offsets[i], 0);
            }
        }
    }

    private void SetStackHighlight(Guid targetKey, bool isGroup)
    {
        if (_highlightedStackTargetKey == targetKey) return;
        ClearStackHighlight();

        FrameworkElement? target = isGroup
            ? (_stackById.TryGetValue(targetKey, out var st) ? st : null)
            : (_pegById.TryGetValue(targetKey, out var pv) ? pv : null);

        if (target is PegView pegTarget) pegTarget.SetStackTargetHighlight(true);
        else if (target is StackPeg stackTarget) stackTarget.SetStackTargetHighlight(true);

        if (_dragSession is { HasStartedExternalDrag: false } && _draggedElement is PegView source)
        {
            source.ShowStackDropHint(true);
            if (target is PegView p) p.SetImmediateReorderTranslation(p.DragOffsetX, 0);
            if (target is StackPeg stp) stp.SetImmediateReorderTranslation(stp.DragOffsetX, 0);
        }
        _highlightedStackTarget = target;
        _highlightedStackTargetKey = target is not null ? targetKey : null;
    }

    private void ClearStackHighlight()
    {
        if (_highlightedStackTarget is not null && _draggedElement is PegView source) source.ShowStackDropHint(false);
        if (_highlightedStackTarget is PegView pegTarget) pegTarget.SetStackTargetHighlight(false);
        else if (_highlightedStackTarget is StackPeg stackTarget) stackTarget.SetStackTargetHighlight(false);
        _highlightedStackTarget = null;
        _highlightedStackTargetKey = null;
    }

    // OLE owns the mouse after a downward pull. Handle our own drag before nested
    // image controls and the generic file importer, including notes and stack covers.
    private void OnNativeCardReturn(object sender, DragEventArgs e)
    {
        if (ShotDragService.IsBatchDragging)
        {
            ClearStackHighlight();
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            return;
        }
        if (ShotDragService.CurrentShotId is not Guid source) return;
        if (e.RoutedEvent == DragDrop.PreviewDropEvent && ShotDragService.ReadShotId(e.Data) != source)
        {
            ClearStackHighlight();
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            return;
        }
        var trash = e.GetPosition(TrashZone);
        if (TrashZone.IsVisible && new Rect(TrashZone.RenderSize).Contains(trash))
        {
            ClearStackHighlight();
            return;
        }
        bool dropping = e.RoutedEvent == DragDrop.PreviewDropEvent;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        foreach (var mount in _orderedMounts)
        {
            if (!mount.IsVisible) continue;
            var p = e.GetPosition(mount);
            var bounds = mount is PegView peg ? peg.FrameBounds : new Rect(mount.RenderSize);
            if (!LineDragEngine.IsStackDrop(p.X - bounds.Left, p.Y - bounds.Top, bounds.Width, bounds.Height)) continue;
            Guid? shot = (mount as PegView)?.Shot.Id;
            Guid? group = (mount as StackPeg)?.GroupId;
            if (shot == source || (group is Guid g && _store.GetGroup(g).Any(m => m.Id == source))) continue;
            if ((group ?? shot) is not Guid key) continue;
            if (!dropping)
            {
                SetStackHighlight(key, group.HasValue);
                e.Effects = DragDropEffects.Copy;
                return;
            }
            var prevVisualLefts = SnapshotVisualLeftsByKey();
            ClearStackHighlight();
            _suppressNextStackDrop = true;
            Guid? stacked;
            try
            {
                stacked = _store.StackByDrag(source, shot, group);
                if (stacked is not null)
                {
                    _rebuildQueued = false;
                    RebuildPegs();
                }
            }
            finally { _suppressNextStackDrop = false; }
            if (stacked is { } sgid)
            {
                ApplyFlipAfterLayout(prevVisualLefts, sgid, key);
                e.Effects = DragDropEffects.Copy;
                TriggerRopeBounce(2.0);
                Log.Info("原生拖回卡片叠放成功");
            }
            return;
        }
        ClearStackHighlight();
    }

    private async void StartExternalExportForPeg(PegView peg, Guid shotId, double grabOffsetX, double grabOffsetY)
    {
        if (_dragSession is null || _dragSession.HasStartedExternalDrag) return;
        _dragSession.HasStartedExternalDrag = true;
        _dragSession.State = LineDragState.ExternalDragging;

        StopEdgeScroll();
        ClearStackHighlight();
        RemoveDragPlaceholder();
        ResetNeighborOffsetsImmediate();

        // 原始实体留在绳上，降低不透明度至 85% 并轻弹夹子
        peg.SetImmediateReorderTranslation(0, 0);
        peg.SetDragLiftedVisual(false);
        peg.SetExternalDragSourceVisual(true);
        if (peg.IsMouseCaptured) peg.ReleaseMouseCapture();

        DragGhostWindow? ghost = null;
        try
        {
            NativeMethods.GetCursorPos(out var startCursor);
            var originScreen = peg.PointToScreen(new Point(grabOffsetX, grabOffsetY));

            // 若拖动的卡片属于 Ctrl 临时多选集合（去重 ≥ 2 张），一次性批量拖出全部已选图片，不组成图集
            if (IsShotInMultiSelection(shotId))
            {
                var batchShots = ResolveSelectedUniqueShots();
                var batchVisual = Sillshot.Services.BatchExportService.BuildStackedGhostVisual(batchShots, out double bw, out double bh);
                ghost = new DragGhostWindow(batchVisual, bw, bh, bw * 0.5, bh * 0.5, startCursor.X, startCursor.Y);
                ghost.ShowGhost(startCursor.X, startCursor.Y);
                await ShotDragService.DragShotsBatchAsync(peg, batchShots, CanStageBatch, ShowTransientHint, ghost, (int)Math.Round(originScreen.X), (int)Math.Round(originScreen.Y));
            }
            else
            {
                var ghostVisual = peg.CreateGhostVisual(out double cardW, out double cardH);
                ghost = new DragGhostWindow(ghostVisual, cardW, cardH, grabOffsetX, grabOffsetY, startCursor.X, startCursor.Y);
                ghost.ShowGhost(startCursor.X, startCursor.Y);
                Log.Info($"拖拽虚影已显示 {cardW:0}x{cardH:0}");
                // 始终使用 Copy 语义导出完整原图/便笺，原卡片与原图集成员 100% 留在绳上
                ShotDragService.Drag(peg, shotId, _store, AllowTempFiles, ghost, (int)Math.Round(originScreen.X), (int)Math.Round(originScreen.Y));
            }
        }
        catch (Exception ex)
        {
            ghost?.ForceCloseImmediate();
            Log.Error("拖拽导出失败", ex);
        }
        finally
        {
            peg.SetExternalDragSourceVisual(false);
            peg.CancelClickForDrag();
            ResetAllDragVisuals();
            CleanupDragSessionOnly();
        }
    }

    private async void StartExternalExportForStack(StackPeg stack, Guid groupId, double grabOffsetX, double grabOffsetY)
    {
        if (_dragSession is null || _dragSession.HasStartedExternalDrag) return;
        _dragSession.HasStartedExternalDrag = true;
        _dragSession.State = LineDragState.ExternalDragging;

        StopEdgeScroll();
        ClearStackHighlight();
        RemoveDragPlaceholder();
        ResetNeighborOffsetsImmediate();

        stack.SetImmediateReorderTranslation(0, 0);
        stack.SetDragLiftedVisual(false);
        stack.SetExternalDragSourceVisual(true);
        if (stack.IsMouseCaptured) stack.ReleaseMouseCapture();

        DragGhostWindow? ghost = null;
        try
        {
            NativeMethods.GetCursorPos(out var startCursor);
            var originScreen = stack.PointToScreen(new Point(grabOffsetX, grabOffsetY));
            var batchShots = IsGroupInMultiSelection(groupId)
                ? ResolveSelectedUniqueShots()
                : _store.GetGroup(groupId);
            var ghostVisual = Sillshot.Services.BatchExportService.BuildStackedGhostVisual(batchShots, out double cardW, out double cardH);
            ghost = new DragGhostWindow(ghostVisual, cardW, cardH, cardW * 0.5, cardH * 0.5, startCursor.X, startCursor.Y);

            ghost.ShowGhost(startCursor.X, startCursor.Y);
            Log.Info($"批量拖拽虚影已显示 {cardW:0}x{cardH:0} n={batchShots.Count}");
            await ShotDragService.DragShotsBatchAsync(stack, batchShots, CanStageBatch, ShowTransientHint, ghost, (int)Math.Round(originScreen.X), (int)Math.Round(originScreen.Y));
        }
        catch (Exception ex)
        {
            ghost?.ForceCloseImmediate();
            Log.Error("拖拽导出失败", ex);
        }
        finally
        {
            stack.SetExternalDragSourceVisual(false);
            stack.SuppressNextClickExpand();
            ResetAllDragVisuals();
            CleanupDragSessionOnly();
        }
    }

    private void OnPreviewDragRelease(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && TryCommitShownStack("preview-up"))
            e.Handled = true;
    }

    // A released move or the capture watchdog can arrive before the routed up event.
    // Commit the displayed target before releasing capture (which may reenter input).
    private bool TryCommitShownStack(string route)
    {
        if (_closed || _dragSession is not { HasStartedExternalDrag: false, HasCommitted: false,
                State: LineDragState.StackReady, ShotId: not null } session ||
            _draggedElement is not PegView source || _highlightedStackTargetKey is not Guid target ||
            _highlightedStackTarget is null) return false;
        if ((NativeMethods.GetAsyncKeyState(0x1B) & 0x8000) != 0)
        {
            CancelActiveDrag();
            return true;
        }

        session.CandidateStackTargetKey = target;
        session.CandidateStackTargetIsGroup = _highlightedStackTarget is StackPeg;
        source.CancelClickForDrag();
        try
        {
            Log.Info($"叠放松手 route={route} src={session.ShotId} target={target}");
            CommitActiveDrag();
        }
        finally
        {
            if (source.IsMouseCaptured) source.ReleaseMouseCapture();
        }
        return true;
    }

    private void CommitActiveDrag()
    {
        var session = _dragSession;
        if (session is null || session.HasCommitted) return;
        session.HasCommitted = true;

        var draggedElem = _draggedElement;
        bool stackedOk = false;
        Guid? stackedGroupId = null;
        try
        {
            if (session.State == LineDragState.StackReady &&
                session.ShotId is { } srcShotId &&
                session.CandidateStackTargetKey is { } targetKey)
            {
                Guid? tShot = session.CandidateStackTargetIsGroup ? null : targetKey;
                Guid? tGroup = session.CandidateStackTargetIsGroup ? targetKey : null;

                // FLIP-First：在清理偏移前拍下每个挂载位当前的真实视觉横坐标
                var prevVisualLefts = SnapshotVisualLeftsByKey();

                // 清理高亮与占位，再同步写 store 并当帧立即 RebuildPegs（绝不等 Loaded 异步帧，彻底消灭先回弹再跳变的闪烁）
                ResetAllDragVisuals();
                _suppressNextStackDrop = true;
                try
                {
                    stackedGroupId = _store.StackByDrag(srcShotId, tShot, tGroup);
                    if (stackedGroupId is not null)
                    {
                        _rebuildQueued = false;
                        RebuildPegs();
                    }
                }
                finally
                {
                    _suppressNextStackDrop = false;
                }

                if (stackedGroupId is { } gid)
                {
                    stackedOk = true;
                    ApplyFlipAfterLayout(prevVisualLefts, gid, targetKey);
                    TriggerRopeBounce(2.0);
                    Log.Info($"拖入置顶成功 group={gid} src={srcShotId} target={targetKey}");
                }
                else ShowTransientHint("叠放目标已变化，请重试");
            }
            else if (session.CurrentInsertIndex != LocalSourceIndex)
            {
                var prevVisualLefts = SnapshotVisualLeftsByKey();
                int globalTarget = _viewport.Offset + session.CurrentInsertIndex;
                ResetAllDragVisuals();
                if (_store.ReorderSlot(session.ShotId, session.GroupId, globalTarget))
                {
                    _rebuildQueued = false;
                    RebuildPegs();
                    ApplyFlipAfterLayout(prevVisualLefts, null, null);
                    TriggerRopeBounce(1.8);
                    Log.Info($"横向拖拽排序提交 key={session.Key} target={globalTarget}");
                }
            }
            else
            {
                ResetAllDragVisuals();
            }
        }
        finally
        {
            if (!stackedOk)
            {
                if (draggedElem is PegView pv) pv.PlaySettleFeedback(2.2);
                else if (draggedElem is StackPeg sp) sp.PlaySettleFeedback(1.8);
            }
            CleanupDragSessionOnly();
        }
    }

    /// <summary>拍下当前所有可见挂载位的真实视觉横坐标（Canvas.Left + 当前拖拽/让位平移量），用于 FLIP 平滑补位。</summary>
    private Dictionary<Guid, double> SnapshotVisualLeftsByKey()
    {
        var map = new Dictionary<Guid, double>(_orderedMounts.Count);
        foreach (var mount in _orderedMounts)
        {
            double left = Canvas.GetLeft(mount);
            if (double.IsNaN(left)) left = 0;
            if (mount is PegView pv)
                map[pv.Shot.Id] = left + pv.DragOffsetX;
            else if (mount is StackPeg sp && sp.GroupId is { } gid)
                map[gid] = left + sp.DragOffsetX;
        }
        return map;
    }

    /// <summary>
    /// FLIP-Invert &amp; Play：把重建后移动到新槽位的卡片与新叠放组先瞬时补偿回上一帧视觉横坐标，
    /// 再用 200ms EaseOut 平滑滑入新槽位，消除槽位数量变化时的瞬间横跳闪烁。
    /// </summary>
    private void ApplyFlipAfterLayout(Dictionary<Guid, double> prevVisualLefts, Guid? newGroupId, Guid? targetAliasKey)
    {
        if (prevVisualLefts.Count == 0) return;

        foreach (var mount in _orderedMounts)
        {
            Guid key = mount is PegView pv ? pv.Shot.Id
                     : (mount is StackPeg sp && sp.GroupId is { } gid ? gid : Guid.Empty);
            if (key == Guid.Empty) continue;

            double oldLeft;
            if (!prevVisualLefts.TryGetValue(key, out oldLeft))
            {
                // 新合成的叠放组映射到原目标卡片的上一帧坐标，实现原位丝滑承接
                if (newGroupId is { } ngid && key == ngid && targetAliasKey is { } alias &&
                    prevVisualLefts.TryGetValue(alias, out var aliasLeft))
                {
                    oldLeft = aliasLeft;
                }
                else
                {
                    continue;
                }
            }

            double newLeft = Canvas.GetLeft(mount);
            if (double.IsNaN(newLeft)) continue;
            double dx = oldLeft - newLeft;
            if (Math.Abs(dx) < 0.8) continue;

            if (mount is PegView p)
            {
                p.SetImmediateReorderTranslation(dx, 0);
                p.AnimateReorderOffset(0, 0, inertiaSwayDeg: 0, customMs: LineMotionProfile.ShiftNeighborMs);
            }
            else if (mount is StackPeg s)
            {
                s.SetImmediateReorderTranslation(dx, 0);
                s.AnimateReorderOffset(0, 0, customMs: LineMotionProfile.ShiftNeighborMs);
            }
        }
    }

    /// <summary>取消当前拖拽并无损恢复全部临时视觉偏移、高亮、占位与互斥状态。</summary>
    internal void CancelActiveDrag()
    {
        if (_dragSession is null || _dragSession.HasStartedExternalDrag || _dragSession.HasCommitted ||
            _dragSession.State == LineDragState.Cancelled) return;
        _dragSession.State = LineDragState.Cancelled;
        if (_draggedElement is { IsMouseCaptured: true } elem)
            elem.ReleaseMouseCapture();

        ResetAllDragVisuals();
        CleanupDragSessionOnly();
    }

    // ==================== 5. 边缘自动滚动 ====================

    private void UpdateEdgeScrollForCursor(double cursorXDip)
    {
        if (_dragSession is null) return;
        double vw = ActualWidth > 1 ? ActualWidth : Geometry.DipWidth;
        int side = cursorXDip <= LineMotionProfile.EdgeScrollZoneDip ? -1
                 : (vw - cursorXDip <= LineMotionProfile.EdgeScrollZoneDip ? 1 : 0);

        if (side == 0)
        {
            StopEdgeScroll();
            return;
        }

        if (side != _edgeSide)
        {
            _edgeSide = side;
            _lastEdgeTick = _edgeEnterTickMs = Environment.TickCount64;
            _edgeAccumDip = 0;
        }

        if (_edgeScrollTimer is null)
        {
            _edgeScrollTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16),
            };
            _edgeScrollTimer.Tick += OnEdgeScrollTick;
        }
        if (!_edgeScrollTimer.IsEnabled) _edgeScrollTimer.Start();
    }

    private void OnEdgeScrollTick(object? sender, EventArgs e)
    {
        if (_closed || _dragSession is null || !_dragSession.IsDraggingMovement)
        {
            StopEdgeScroll();
            return;
        }

        double vw = ActualWidth > 1 ? ActualWidth : Geometry.DipWidth;
        long now = Environment.TickCount64;
        double seconds = Math.Clamp((now - _lastEdgeTick) / 1000.0, 0, 0.05);
        _lastEdgeTick = now;
        double dwell = Math.Max(0, now - _edgeEnterTickMs);
        bool canLeft = _viewport.Offset > 0;
        bool canRight = _viewport.Offset + _viewport.Count < _store.GetOrderedSlots().Count;
        double vel = LineDragEngine.ComputeEdgeScrollVelocity(
            _lastCursorXDip, vw, dwell,
            canLeft, canRight,
            _dragSession.State);

        if (Math.Abs(vel) < 1.0) return;

        _edgeAccumDip += vel * seconds;
        double stepThreshold = Math.Max(80.0, _dragSlotSpacingDip * 0.65);
        if (Math.Abs(_edgeAccumDip) >= stepThreshold)
        {
            int dir = _edgeAccumDip > 0 ? 1 : -1;
            _edgeAccumDip = 0;
            int before = _viewport.Offset;
            _viewport.ScrollBy(dir);
            if (_viewport.Offset != before)
            {
                RebuildPegs(scrollStepDelta: _viewport.Offset - before);
                if (_dragSession is null) return;
                _logicalSlots = CaptureLogicalSlots();
                _dragSession.CandidateStackTargetKey = null;
                _dragSession.CurrentInsertIndex = -1;
                _dragSession.StackDwellStartTickMs = 0;
                ClearStackHighlight();
                UpdateReorderAndStackCandidate(_lastCursorXDip);
                foreach (var mount in _orderedMounts)
                {
                    if (mount is PegView pv) pv.SuppressHoverBrowse = true;
                    if (mount is StackPeg sp) sp.SuppressHoverBrowse = true;
                }
            }
        }
    }

    private void StopEdgeScroll()
    {
        _edgeScrollTimer?.Stop();
        _edgeSide = 0;
        _edgeAccumDip = 0;
    }

    // ==================== 6. 互斥、速度与状态清理 ====================

    private void TrackCursor(double cursorXDip)
    {
        _lastCursorXDip = cursorXDip;
        _lastMoveTickMs = Environment.TickCount64;
        _recheckAfterMove = true;
    }

    private void EnterDragMutualExclusion()
    {
        if (_draggedElement is PegView sourcePeg) sourcePeg.ResetClickSequence();
        _retractTimer.Stop();
        _spaceHook.SetActive(false);
        foreach (var pv in _pegById.Values) pv.SuppressHoverBrowse = true;
        foreach (var sp in _stackById.Values) sp.SuppressHoverBrowse = true;
    }

    private void ExitDragMutualExclusion()
    {
        foreach (var pv in _pegById.Values) pv.SuppressHoverBrowse = false;
        foreach (var sp in _stackById.Values) sp.SuppressHoverBrowse = false;
        UpdateSpaceHookState();
    }

    private void ResetNeighborOffsetsImmediate()
    {
        foreach (var mount in _orderedMounts)
        {
            if (ReferenceEquals(mount, _draggedElement)) continue;
            if (mount is PegView pv) pv.AnimateReorderOffset(0, 0, customMs: 140);
            else if (mount is StackPeg sp) sp.AnimateReorderOffset(0, 0, customMs: 140);
        }
    }

    private void ResetAllDragVisuals()
    {
        StopEdgeScroll();
        ClearStackHighlight();
        RemoveDragPlaceholder();

        if (_draggedElement is not null)
            Panel.SetZIndex(_draggedElement, _dragOriginalZIndex);

        foreach (var mount in _orderedMounts)
        {
            if (mount is PegView pv) pv.ResetDragVisualsImmediate();
            else if (mount is StackPeg sp) sp.ResetDragVisualsImmediate();
        }
        if (_draggedMemberPeg is not null)
            _draggedMemberPeg.ResetDragVisualsImmediate();
        _draggedMemberParentStack?.ClearMemberReorderPreview();
    }

    private void CleanupDragSessionOnly()
    {
        StopEdgeScroll();
        _dragWatch?.Stop();
        bool paged = _dragSession != null && _initialViewport != _viewport.Offset;
        _dragSession = null;
        _draggedElement = null;
        _draggedMemberParentStack = null;
        _draggedMemberPeg = null;
        _logicalSlots = [];
        ExitDragMutualExclusion();
        if (paged && !_closed) RebuildPegs();
    }
}
