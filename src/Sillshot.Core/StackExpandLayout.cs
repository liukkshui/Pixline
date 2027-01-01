using System.IO;

namespace Sillshot.Core;

/// <summary>图集自适应展开布局计算结果（纯 DIP 坐标，零 WPF 依赖）。</summary>
public readonly record struct StackExpandMetrics(
    int VisibleCount,
    double StepDip,
    bool NeedsScroll,
    double TotalHeightDip,
    double ThumbRatio,
    double ThumbTopRatio);

/// <summary>
/// 第 09 项核心纯逻辑：
/// 1. 根据所属显示器实际可用工作区（避让任务栏，兼容混合 DPI/负坐标/上下屏）与卡片尺寸
///    动态计算图集展开可见数量、步距与内部滚动指示条比例；
/// 2. 限制大型图集展开总动画时长（单张 180~240ms，每张错峰 18~25ms，总错峰封顶）；
/// 3. 组内 Shift 连选、Ctrl 点选纯计算；
/// 4. 批量保存防重名路径生成。
/// </summary>
public static class StackExpandLayout
{
    public const int CardAnimDurationMs = 210;
    public const int StaggerStepMs = 22;
    public const int MaxTotalStaggerMs = 140;
    public const double MinRecognizableRatio = 0.44;
    public const double MinRecognizableStepDip = 44.0;
    public const double DefaultOverlapRatio = 0.56;
    public const double WorkAreaBottomMarginDip = 18.0;
    public const int VirtualBufferCount = 2;

    /// <summary>
    /// 计算第 row 张卡片（0-based，0 为封面）的展开错峰延迟，
    /// 保证每张 18~25ms 错峰且大型图集总等待时长严格受控。
    /// </summary>
    public static int ComputeStaggerDelayMs(int row, int visibleCount)
    {
        if (row <= 0 || visibleCount <= 1) return 0;
        var raw = row * StaggerStepMs;
        if (raw <= MaxTotalStaggerMs) return raw;
        var maxRow = Math.Max(1, visibleCount - 1);
        return (int)Math.Round(MaxTotalStaggerMs * Math.Min(1.0, row / (double)maxRow));
    }

    /// <summary>
    /// 根据所在显示器的可用工作区底边（DIP）、图集顶部 Y、卡片高度与总数，
    /// 自适应计算图集可见张数与步距，保证绝不超出任务栏或屏幕底部，也不强行压缩至无法辨认。
    /// </summary>
    public static StackExpandMetrics Compute(
        int memberCount,
        double stackTopDip,
        double workAreaBottomDip,
        double topCardHeightDip,
        double maxCardHeightDip,
        double chromeTopDip,
        double chromeBottomDip,
        int scrollOffset = 0,
        int maxVisibleCap = 12)
    {
        if (memberCount <= 0)
            return new StackExpandMetrics(0, 0, false, 0, 1.0, 0.0);

        var cardH = Math.Max(36.0, topCardHeightDip);
        var maxCardH = Math.Max(cardH, maxCardHeightDip);

        // 保留足够的可识别露出高度（>= 44 DIP 且 >= 卡片高度的 44%）。
        var minStep = Math.Max(MinRecognizableStepDip, cardH * MinRecognizableRatio);
        var idealStep = Math.Max(minStep, maxCardH * DefaultOverlapRatio);

        // 可用于展开图集的垂直净高（严格避让任务栏和底部留白）。
        var availHeight = Math.Max(chromeTopDip + cardH + chromeBottomDip + 8.0,
            workAreaBottomDip - stackTopDip - WorkAreaBottomMarginDip);

        var firstCardFullH = chromeTopDip + maxCardH + chromeBottomDip;
        var extraHeight = Math.Max(0.0, availHeight - firstCardFullH);

        // 先按理想步距估算能放几张；如果刚好差一点放得下，允许在不低于 minStep 的前提下轻微收紧步距。
        var cap = Math.Clamp(maxVisibleCap, 2, 24);
        var fitIdeal = 1 + (int)Math.Floor(extraHeight / idealStep);
        var fitMin = 1 + (int)Math.Floor(extraHeight / minStep);

        int visible;
        double step;
        if (memberCount <= fitIdeal && memberCount <= cap)
        {
            visible = memberCount;
            step = idealStep;
        }
        else if (memberCount <= fitMin && memberCount <= cap)
        {
            visible = memberCount;
            step = Math.Max(minStep, extraHeight / Math.Max(1, memberCount - 1));
        }
        else
        {
            visible = Math.Clamp(Math.Max(2, fitIdeal), 2, Math.Min(cap, memberCount));
            // 确保 visible 张完全落在 availHeight 内（若屏幕极矮，使用 minStep）
            if (visible > 1 && firstCardFullH + (visible - 1) * idealStep > availHeight)
            {
                step = Math.Max(minStep, extraHeight / Math.Max(1, visible - 1));
                while (visible > 2 && firstCardFullH + (visible - 1) * minStep > availHeight)
                {
                    visible--;
                }
                step = Math.Clamp(extraHeight / Math.Max(1, visible - 1), minStep, idealStep);
            }
            else
            {
                step = idealStep;
            }
        }

        var needsScroll = memberCount > visible;
        var maxOffset = Math.Max(0, memberCount - visible);
        var clampedOffset = Math.Clamp(scrollOffset, 0, maxOffset);
        var thumbRatio = needsScroll ? Math.Clamp(visible / (double)memberCount, 0.14, 0.92) : 1.0;
        var thumbTopRatio = maxOffset > 0 ? clampedOffset / (double)maxOffset : 0.0;
        var totalHeight = firstCardFullH + Math.Max(0, visible - 1) * step;

        return new StackExpandMetrics(visible, step, needsScroll, totalHeight, thumbRatio, thumbTopRatio);
    }

    /// <summary>计算大型图集虚拟化渲染区间（可见窗口前后各扩展 buffer 张）。</summary>
    public static (int StartIndex, int EndExclusive) ComputeVirtualRange(
        int memberCount, int scrollOffset, int visibleCount, int buffer = VirtualBufferCount)
    {
        if (memberCount <= 0) return (0, 0);
        var start = Math.Max(0, scrollOffset - Math.Max(0, buffer));
        var end = Math.Min(memberCount, scrollOffset + Math.Max(1, visibleCount) + Math.Max(0, buffer));
        return (start, end);
    }

    /// <summary>组内 Shift 连选纯计算：返回锚点与当前目标之间的全部成员 ID。</summary>
    public static IReadOnlyList<Guid> ComputeRangeSelection(
        IReadOnlyList<Guid> orderedMemberIds, Guid anchorId, Guid targetId)
    {
        var a = -1;
        var b = -1;
        for (var i = 0; i < orderedMemberIds.Count; i++)
        {
            if (orderedMemberIds[i] == anchorId) a = i;
            if (orderedMemberIds[i] == targetId) b = i;
        }
        if (b < 0) return Array.Empty<Guid>();
        if (a < 0) return new[] { targetId };

        var start = Math.Min(a, b);
        var end = Math.Max(a, b);
        var result = new List<Guid>(end - start + 1);
        for (var i = start; i <= end; i++) result.Add(orderedMemberIds[i]);
        return result;
    }

    /// <summary>生成不与已有文件重名的安全保存路径（如 shot.png → shot (1).png），绝不静默覆盖。</summary>
    public static string BuildUniqueFilePath(string directory, string baseName, string extension, Func<string, bool> exists)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var candidate = Path.Combine(directory, baseName + ext);
        if (!exists(candidate)) return candidate;

        for (var n = 1; n < 10000; n++)
        {
            candidate = Path.Combine(directory, $"{baseName} ({n}){ext}");
            if (!exists(candidate)) return candidate;
        }

        return Path.Combine(directory, $"{baseName}-{Guid.NewGuid():N}{ext}");
    }
}
