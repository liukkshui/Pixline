namespace Sillshot.Core.ScrollCapture;

/// <summary>选区内的非侵入式滚动目标候选点（物理屏幕坐标，支持负坐标多屏）。</summary>
public readonly record struct ScrollTargetCandidate(int X, int Y, string Label);

/// <summary>
/// 双栏及多滚动区域的目标候选点规划器（纯几何，不依赖进程名，严格限制在用户框选区域内部）。
///
/// 针对 QQ / 微信 / Antigravity / 浏览器双栏页面：
/// - 所有候选点均严格落在用户框选的矩形内部，绝不为了测试目标而滚动左侧列表或选区外无关区域；
/// - 避开选区顶部固定标题栏（前 18%）、底部固定输入框（后 20%）及最右侧滚动条轨道；
/// - 若用户在目标区域内按快捷键启动，优先尝试该点，随后依次回退中心、偏右中、中下、偏左中。
/// </summary>
public static class ScrollTargetPlan
{
    public static IReadOnlyList<ScrollTargetCandidate> BuildCandidates(
        int left,
        int top,
        int width,
        int height,
        int? preferredX = null,
        int? preferredY = null)
    {
        if (width <= 0 || height <= 0)
            return [];

        int padX = Math.Clamp(width / 10, 4, 24);
        int rightPad = Math.Clamp(Math.Max(width / 10, 20), 4, Math.Max(4, width / 3));
        int topPad = Math.Clamp((int)(height * 0.18), 4, Math.Max(4, height / 3));
        int bottomPad = Math.Clamp((int)(height * 0.22), 4, Math.Max(4, height / 3));

        int minX = left + Math.Min(padX, Math.Max(0, width - 1));
        int maxX = left + Math.Max(0, width - 1 - Math.Min(rightPad, Math.Max(0, width - 1)));
        if (maxX < minX) { minX = left + width / 2; maxX = minX; }

        int minY = top + Math.Min(topPad, Math.Max(0, height - 1));
        int maxY = top + Math.Max(0, height - 1 - Math.Min(bottomPad, Math.Max(0, height - 1)));
        if (maxY < minY) { minY = top + height / 2; maxY = minY; }

        int centerX = (minX + maxX) / 2;
        int upperY = minY + (maxY - minY) * 2 / 5;
        int midY = (minY + maxY) / 2;
        int lowerY = minY + (maxY - minY) * 3 / 4;
        int rightBiasX = minX + (maxX - minX) * 3 / 4;
        int leftBiasX = minX + (maxX - minX) / 4;

        var list = new List<ScrollTargetCandidate>(6);

        void AddUnique(int x, int y, string label)
        {
            // 严格钳位在用户框选矩形内部，绝不越界碰选区外无关区域。
            int cx = Math.Clamp(x, left, left + width - 1);
            int cy = Math.Clamp(y, top, top + height - 1);
            for (int i = 0; i < list.Count; i++)
                if (Math.Abs(list[i].X - cx) <= 6 && Math.Abs(list[i].Y - cy) <= 6)
                    return;
            list.Add(new ScrollTargetCandidate(cx, cy, label));
        }

        if (preferredX is int px && preferredY is int py &&
            px >= left && px < left + width && py >= top && py < top + height)
        {
            AddUnique(px, py, "pointer");
        }

        AddUnique(centerX, upperY, "center-upper");
        AddUnique(centerX, midY, "center");
        AddUnique(rightBiasX, midY, "right-mid");
        AddUnique(centerX, lowerY, "center-lower");
        AddUnique(leftBiasX, midY, "left-mid");

        return list;
    }
}
