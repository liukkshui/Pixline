using System.Windows;

namespace Sillshot.Core;

/// <summary>放大镜相对鼠标光标的四个候选方位。</summary>
public enum LoupeQuadrant
{
    BottomRight = 0,
    BottomLeft = 1,
    TopRight = 2,
    TopLeft = 3,
}

/// <summary>放大镜与尺寸标签协同布局计算输入（当前显示器本地 DIP 坐标系，值类型零堆分配）。</summary>
public readonly record struct LoupeLayoutInput(
    double CursorX,
    double CursorY,
    double ScreenWidth,
    double ScreenHeight,
    double LoupeWidth,
    double LoupeHeight,
    bool IsDragging,
    bool IsMovingSelection,
    bool HasSelection,
    Rect SelectionRect,
    double AnchorX,
    double AnchorY,
    double ActiveX,
    double ActiveY,
    bool HasSizeTag,
    double SizeTagWidth,
    double SizeTagHeight,
    bool HasOtherTag,
    Rect OtherTagRect);

/// <summary>同一次协同布局计算产出的放大镜与尺寸标签位置（本地 DIP 坐标系）。</summary>
public readonly record struct LoupeLayoutResult(
    LoupeQuadrant Quadrant,
    Rect LoupeRect,
    bool HasSizeTag,
    Rect SizeTagRect);

/// <summary>
/// 液态玻璃放大镜智能避让、方向迟滞与尺寸标签协同布局纯几何引擎。
///
/// 设计原则：
/// 1. 全部运算在当前显示器的本地 DIP 空间完成，严格约束在当前显示器边界内，绝不跨屏；
/// 2. 零集合分配、零 LINQ、零定时轮询，仅用栈上值类型完成四象限评估与协同排版；
/// 3. 屏幕边缘使用 16 DIP 恢复缓冲（EdgeHysteresis），框选方向使用 12 DIP 过起点缓冲
///    （DragDirectionHysteresis），彻底杜绝临界位置反复横跳与微小反向移动抖动；
/// 4. 兼容按住 Alt 整体移动选区：优先锁定进入移动前的显示方向，仅在边界冲突时重新避让；
/// 5. 与尺寸标签在同一次计算中协同落位：冲突时优先调整放大镜象限，仍冲突再调整尺寸标签，
///    杜绝双向循环跳动。
/// </summary>
public sealed class LoupePlacementEngine
{
    /// <summary>放大镜与鼠标光标的间距（DIP）。</summary>
    public const double CursorGap = 20.0;

    /// <summary>浮动控件距离当前显示器边缘的最小安全留白（DIP）。</summary>
    public const double ScreenMargin = 4.0;

    /// <summary>靠近屏幕边缘时的方向恢复缓冲区（DIP），防止临界点反复横跳。</summary>
    public const double EdgeHysteresis = 16.0;

    /// <summary>框选穿过固定锚点时的方向判断缓冲（DIP），防止极小选区或轻微反向移动抖动。</summary>
    public const double DragDirectionHysteresis = 12.0;

    /// <summary>光标及当前操作端点的禁遮保护半径（DIP）。</summary>
    public const double CursorKeepoutRadius = 10.0;

    /// <summary>尺寸标签与选区边缘的间距（DIP）。</summary>
    public const double TagGap = 4.0;

    // 评分权重（优先级严格分层：完整在屏内 > 不遮光标/端点 > 不遮选区/浮动标签 > 方向稳定与偏好）。
    private const double OutOfBoundsPenalty = 1e9;
    private const double CursorOverlapBasePenalty = 1e8;
    private const double EdgeHysteresisBlockPenalty = 5e6;
    private const double TagOverlapWeight = 25.0;
    private const double SelectionOverlapWeight = 10.0;
    private const double AxisMismatchPenalty = 800.0;
    private const double NonPreferredSwitchThreshold = 3000.0;

    private LoupeQuadrant _currentQuadrant = LoupeQuadrant.BottomRight;
    private bool _hasCurrent;
    private int _dragDirX = 1;
    private int _dragDirY = 1;
    private bool _wasDragging;
    private LoupeQuadrant? _moveLockedQuadrant;

    public LoupeQuadrant CurrentQuadrant => _currentQuadrant;

    /// <summary>重置引擎状态（每次新开或退出截图会话时保持干净初始状态）。</summary>
    public void Reset()
    {
        _currentQuadrant = LoupeQuadrant.BottomRight;
        _hasCurrent = false;
        _dragDirX = 1;
        _dragDirY = 1;
        _wasDragging = false;
        _moveLockedQuadrant = null;
    }

    /// <summary>
    /// 在单次计算中同时确定放大镜最佳方位与尺寸标签协同位置。
    /// 保证放大镜始终位于当前显示器内且永不通过隐藏逃避遮挡。
    /// </summary>
    public LoupeLayoutResult Compute(in LoupeLayoutInput input)
    {
        double screenW = Math.Max(1.0, input.ScreenWidth);
        double screenH = Math.Max(1.0, input.ScreenHeight);
        double loupeW = Math.Max(1.0, input.LoupeWidth);
        double loupeH = Math.Max(1.0, input.LoupeHeight);

        // 1. 计算期望方向（含自由框选 12 DIP 过起点缓冲与 Alt 移动方向锁定）
        LoupeQuadrant preferred = ResolvePreferredQuadrant(in input);

        // 2. 先算尺寸标签的默认贴近位置（冲突时先让放大镜避让它）
        bool hasSizeTag = input.HasSizeTag && input.HasSelection &&
                          input.SizeTagWidth > 0 && input.SizeTagHeight > 0;
        Rect primarySizeTag = hasSizeTag
            ? ComputePrimarySizeTagRect(input.SelectionRect, input.SizeTagWidth, input.SizeTagHeight, screenW, screenH)
            : Rect.Empty;

        // 3. 光标与当前操作端点保护区域
        Rect cursorKeepout = new(
            input.CursorX - CursorKeepoutRadius,
            input.CursorY - CursorKeepoutRadius,
            CursorKeepoutRadius * 2,
            CursorKeepoutRadius * 2);

        bool hasActiveEndpoint = input.IsDragging && !input.IsMovingSelection;
        Rect activeKeepout = hasActiveEndpoint
            ? new(
                input.ActiveX - CursorKeepoutRadius,
                input.ActiveY - CursorKeepoutRadius,
                CursorKeepoutRadius * 2,
                CursorKeepoutRadius * 2)
            : Rect.Empty;

        // 4. 评估当前方向是否仍完整落在屏内（仅此时对非当前轴启用 16 DIP 边缘恢复缓冲）
        bool currentFitsScreen = _hasCurrent &&
            FitsWithinScreen(RawQuadrantRect(_currentQuadrant, input.CursorX, input.CursorY, loupeW, loupeH), screenW, screenH);

        // 5. 遍历四个候选象限，零分配选出最优方位
        LoupeQuadrant bestQuadrant = preferred;
        Rect bestRect = ClampRectToScreen(RawQuadrantRect(preferred, input.CursorX, input.CursorY, loupeW, loupeH), screenW, screenH);
        double bestScore = double.PositiveInfinity;

        double currentScore = double.PositiveInfinity;
        Rect currentClampedRect = bestRect;

        for (int qi = 0; qi < 4; qi++)
        {
            var q = (LoupeQuadrant)qi;
            Rect raw = RawQuadrantRect(q, input.CursorX, input.CursorY, loupeW, loupeH);
            bool fits = FitsWithinScreen(raw, screenW, screenH);
            Rect clamped = fits ? raw : ClampRectToScreen(raw, screenW, screenH);

            double score = EvaluateCandidate(
                q,
                raw,
                clamped,
                fits,
                preferred,
                currentFitsScreen,
                in input,
                cursorKeepout,
                hasActiveEndpoint,
                activeKeepout,
                hasSizeTag,
                primarySizeTag,
                screenW,
                screenH);

            if (_hasCurrent && q == _currentQuadrant)
            {
                currentScore = score;
                currentClampedRect = clamped;
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestQuadrant = q;
                bestRect = clamped;
            }
        }

        // 6. 方向切换迟滞保护：
        // 当前方向依然在屏内时，若最优候选既非当前方向也非期望方向，必须具备显著优势才允许切换，
        // 避免在选区或标签临界处微移鼠标导致无意义的反复横跳。
        if (_hasCurrent && currentFitsScreen && bestQuadrant != _currentQuadrant)
        {
            double improvement = currentScore - bestScore;
            if (bestQuadrant != preferred && improvement < NonPreferredSwitchThreshold)
            {
                bestQuadrant = _currentQuadrant;
                bestRect = currentClampedRect;
            }
        }

        _currentQuadrant = bestQuadrant;
        _hasCurrent = true;

        // 7. 尺寸标签二次协同避让：如果优先调整放大镜后仍与尺寸标签重叠，再调整尺寸标签位置
        Rect finalSizeTag = primarySizeTag;
        if (hasSizeTag && (IntersectionArea(bestRect, primarySizeTag) > 0 ||
                           IntersectionArea(cursorKeepout, primarySizeTag) > 0))
        {
            finalSizeTag = ResolveNonOverlappingSizeTag(
                input.SelectionRect,
                input.SizeTagWidth,
                input.SizeTagHeight,
                screenW,
                screenH,
                bestRect,
                cursorKeepout,
                primarySizeTag);
        }

        return new LoupeLayoutResult(bestQuadrant, bestRect, hasSizeTag, finalSizeTag);
    }

    private LoupeQuadrant ResolvePreferredQuadrant(in LoupeLayoutInput input)
    {
        if (!input.IsDragging)
        {
            _wasDragging = false;
            _moveLockedQuadrant = null;
            return LoupeQuadrant.BottomRight;
        }

        if (input.IsMovingSelection)
        {
            // 按住 Alt 移动选区期间锁定进入移动前的方向，必要时仅由边界评分临时避让。
            _moveLockedQuadrant ??= _hasCurrent
                ? _currentQuadrant
                : QuadrantFromSigns(_dragDirX, _dragDirY);
            _wasDragging = true;
            return _moveLockedQuadrant.Value;
        }

        // 自由框选（含松开 Alt 恢复自由框选）
        _moveLockedQuadrant = null;
        if (!_wasDragging)
        {
            _wasDragging = true;
            // 刚按下左键时沿用当前所在象限方向，避免点击瞬间无故跳动。
            if (_hasCurrent)
            {
                _dragDirX = IsRight(_currentQuadrant) ? 1 : -1;
                _dragDirY = IsBottom(_currentQuadrant) ? 1 : -1;
            }
            else
            {
                _dragDirX = 1;
                _dragDirY = 1;
            }
        }

        double dx = input.ActiveX - input.AnchorX;
        double dy = input.ActiveY - input.AnchorY;

        // 基于选区固定端点与活动端点位置关系，并加入 12 DIP 过起点缓冲，
        // 避免极小选区或轻微反向移动引发放大镜抖动。
        if (dx >= DragDirectionHysteresis)
            _dragDirX = 1;
        else if (dx <= -DragDirectionHysteresis)
            _dragDirX = -1;

        if (dy >= DragDirectionHysteresis)
            _dragDirY = 1;
        else if (dy <= -DragDirectionHysteresis)
            _dragDirY = -1;

        return QuadrantFromSigns(_dragDirX, _dragDirY);
    }

    private double EvaluateCandidate(
        LoupeQuadrant candidate,
        Rect rawRect,
        Rect clampedRect,
        bool fitsScreen,
        LoupeQuadrant preferred,
        bool currentFitsScreen,
        in LoupeLayoutInput input,
        Rect cursorKeepout,
        bool hasActiveEndpoint,
        Rect activeKeepout,
        bool hasSizeTag,
        Rect primarySizeTag,
        double screenW,
        double screenH)
    {
        double score = 0.0;

        // 优先级 1：完整显示在当前显示器内
        if (!fitsScreen)
        {
            double overflow = ComputeOverflow(rawRect, screenW, screenH);
            score += OutOfBoundsPenalty + overflow * 1000.0;
        }
        else if (_hasCurrent && currentFitsScreen && candidate != _currentQuadrant)
        {
            // 边缘恢复迟滞（约 16 DIP）：当当前方向仍在屏内，准备翻回另一侧时，
            // 要求目标翻回轴距屏幕边缘额外留出 16 DIP 缓冲，防止在边缘临界线来回横跳。
            bool flipX = IsRight(candidate) != IsRight(_currentQuadrant);
            bool flipY = IsBottom(candidate) != IsBottom(_currentQuadrant);
            if ((flipX && !FitsHorizontalWithMargin(rawRect, screenW, ScreenMargin + EdgeHysteresis)) ||
                (flipY && !FitsVerticalWithMargin(rawRect, screenH, ScreenMargin + EdgeHysteresis)))
            {
                score += EdgeHysteresisBlockPenalty;
            }
        }

        // 优先级 2：绝不遮挡鼠标及当前操作端点
        double cursorOverlap = IntersectionArea(clampedRect, cursorKeepout);
        if (hasActiveEndpoint)
            cursorOverlap += IntersectionArea(clampedRect, activeKeepout);
        if (cursorOverlap > 0.0)
            score += CursorOverlapBasePenalty + cursorOverlap * 1e4;

        // 优先级 3：尽量不遮挡正在框选的区域（面积越小越好）
        if (input.HasSelection && input.SelectionRect.Width > 0 && input.SelectionRect.Height > 0)
        {
            double selOverlap = IntersectionArea(clampedRect, input.SelectionRect);
            score += selOverlap * SelectionOverlapWeight;
        }

        // 优先级 4：尽量不遮挡尺寸标签及其他浮动控件（冲突时优先调放大镜方向）
        double tagOverlap = 0.0;
        if (hasSizeTag)
            tagOverlap += IntersectionArea(clampedRect, primarySizeTag);
        if (input.HasOtherTag && input.OtherTagRect.Width > 0 && input.OtherTagRect.Height > 0)
            tagOverlap += IntersectionArea(clampedRect, input.OtherTagRect);
        score += tagOverlap * TagOverlapWeight;

        // 优先级 5：契合期望方向（空闲默认右下 / 框选外侧 / Alt 移动锁定方向）
        if (IsRight(candidate) != IsRight(preferred))
            score += AxisMismatchPenalty;
        if (IsBottom(candidate) != IsBottom(preferred))
            score += AxisMismatchPenalty;

        // 轻微微调偏置：完全平手时保持当前方向，其次偏向默认顺序（右下→左下→右上→左上）
        if (_hasCurrent && candidate == _currentQuadrant)
            score -= 50.0;
        else
            score += (int)candidate * 1.0;

        return score;
    }

    private static Rect ComputePrimarySizeTagRect(
        Rect selection, double tagW, double tagH, double screenW, double screenH)
    {
        double y = selection.Top - TagGap - tagH;
        if (y < ScreenMargin)
        {
            y = selection.Height < tagH + 2 * TagGap
                ? selection.Bottom + TagGap
                : selection.Top + TagGap;
        }

        double maxX = Math.Max(ScreenMargin, screenW - tagW - ScreenMargin);
        double maxY = Math.Max(ScreenMargin, screenH - tagH - ScreenMargin);
        double x = Math.Clamp(selection.Left, ScreenMargin, maxX);
        y = Math.Clamp(y, ScreenMargin, maxY);
        return new Rect(x, y, tagW, tagH);
    }

    private static Rect ResolveNonOverlappingSizeTag(
        Rect sel,
        double tagW,
        double tagH,
        double screenW,
        double screenH,
        Rect loupeRect,
        Rect cursorKeepout,
        Rect primary)
    {
        double maxX = Math.Max(ScreenMargin, screenW - tagW - ScreenMargin);
        double maxY = Math.Max(ScreenMargin, screenH - tagH - ScreenMargin);

        Rect ClampTag(double x, double y) =>
            new(Math.Clamp(x, ScreenMargin, maxX), Math.Clamp(y, ScreenMargin, maxY), tagW, tagH);

        Rect best = primary;
        double bestCost = TagConflictCost(primary, loupeRect, cursorKeepout, priorityOrder: 0);

        // 在选区四周及内角依次尝试 5 个紧凑备选位，零堆分配。
        for (int i = 1; i <= 13; i++)
        {
            Rect cand = i switch
            {
                1 => ClampTag(sel.Right - tagW, sel.Top - TagGap - tagH),    // 右上外侧
                2 => ClampTag(sel.Left, sel.Bottom + TagGap),                 // 左下外侧
                3 => ClampTag(sel.Right - tagW, sel.Bottom + TagGap),         // 右下外侧
                4 => ClampTag(sel.Left + TagGap, sel.Top + TagGap),           // 左上内侧
                5 => ClampTag(sel.Right - tagW - TagGap, sel.Top + TagGap),   // 右上内侧
                // 极小选区或靠边反拖时，原有四角都可能贴住指针。
                6 => ClampTag(sel.Left, cursorKeepout.Top - tagH - TagGap),
                7 => ClampTag(sel.Left, cursorKeepout.Bottom + TagGap),
                8 => ClampTag(cursorKeepout.Left - tagW - TagGap, primary.Top),
                9 => ClampTag(cursorKeepout.Right + TagGap, primary.Top),
                10 => ClampTag(primary.Left, loupeRect.Top - tagH - TagGap),
                11 => ClampTag(primary.Left, loupeRect.Bottom + TagGap),
                12 => ClampTag(loupeRect.Left - tagW - TagGap, primary.Top),
                _ => ClampTag(loupeRect.Right + TagGap, primary.Top),
            };

            double cost = TagConflictCost(cand, loupeRect, cursorKeepout, priorityOrder: i);
            if (cost == i) return cand; // 首个无冲突位置即为最优。
            if (cost < bestCost)
            {
                bestCost = cost;
                best = cand;
            }
        }

        return best;
    }

    private static double TagConflictCost(Rect tag, Rect loupe, Rect cursorKeepout, int priorityOrder)
    {
        double loupeOverlap = IntersectionArea(tag, loupe);
        double cursorOverlap = IntersectionArea(tag, cursorKeepout);
        return (loupeOverlap > 0 || cursorOverlap > 0 ? 100.0 : 0.0)
             + loupeOverlap * 100.0 + cursorOverlap * 200.0 + priorityOrder;
    }

    public static Rect RawQuadrantRect(LoupeQuadrant quadrant, double cursorX, double cursorY, double loupeW, double loupeH)
    {
        double x = IsRight(quadrant) ? cursorX + CursorGap : cursorX - CursorGap - loupeW;
        double y = IsBottom(quadrant) ? cursorY + CursorGap : cursorY - CursorGap - loupeH;
        return new Rect(x, y, loupeW, loupeH);
    }

    public static bool FitsWithinScreen(Rect rect, double screenW, double screenH) =>
        FitsHorizontalWithMargin(rect, screenW, ScreenMargin) &&
        FitsVerticalWithMargin(rect, screenH, ScreenMargin);

    private static bool FitsHorizontalWithMargin(Rect rect, double screenW, double margin) =>
        rect.Left >= margin && rect.Right <= screenW - margin;

    private static bool FitsVerticalWithMargin(Rect rect, double screenH, double margin) =>
        rect.Top >= margin && rect.Bottom <= screenH - margin;

    private static double ComputeOverflow(Rect rect, double screenW, double screenH)
    {
        double ox = 0.0, oy = 0.0;
        if (rect.Left < ScreenMargin) ox += ScreenMargin - rect.Left;
        if (rect.Right > screenW - ScreenMargin) ox += rect.Right - (screenW - ScreenMargin);
        if (rect.Top < ScreenMargin) oy += ScreenMargin - rect.Top;
        if (rect.Bottom > screenH - ScreenMargin) oy += rect.Bottom - (screenH - ScreenMargin);
        return ox + oy;
    }

    private static Rect ClampRectToScreen(Rect rect, double screenW, double screenH)
    {
        double maxX = Math.Max(ScreenMargin, screenW - ScreenMargin - rect.Width);
        double maxY = Math.Max(ScreenMargin, screenH - ScreenMargin - rect.Height);
        double x = Math.Clamp(rect.X, ScreenMargin, maxX);
        double y = Math.Clamp(rect.Y, ScreenMargin, maxY);
        return new Rect(x, y, rect.Width, rect.Height);
    }

    public static double IntersectionArea(Rect a, Rect b)
    {
        double x1 = Math.Max(a.Left, b.Left);
        double y1 = Math.Max(a.Top, b.Top);
        double x2 = Math.Min(a.Right, b.Right);
        double y2 = Math.Min(a.Bottom, b.Bottom);
        double w = x2 - x1;
        double h = y2 - y1;
        return w > 0.0 && h > 0.0 ? w * h : 0.0;
    }

    private static bool IsRight(LoupeQuadrant q) => q is LoupeQuadrant.BottomRight or LoupeQuadrant.TopRight;
    private static bool IsBottom(LoupeQuadrant q) => q is LoupeQuadrant.BottomRight or LoupeQuadrant.BottomLeft;

    private static LoupeQuadrant QuadrantFromSigns(int dirX, int dirY) =>
        (dirX >= 0, dirY >= 0) switch
        {
            (true, true) => LoupeQuadrant.BottomRight,
            (false, true) => LoupeQuadrant.BottomLeft,
            (true, false) => LoupeQuadrant.TopRight,
            (false, false) => LoupeQuadrant.TopLeft,
        };
}
