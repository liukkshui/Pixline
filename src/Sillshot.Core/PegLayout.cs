namespace Sillshot.Core;

/// <summary>窗口内 DIP 坐标矩形（纯值类型，便于核心层单测）。</summary>
public readonly record struct DipRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;

    public bool ContainsExpanded(double x, double y, double pad) =>
        Width > 0 && Height > 0
        && x >= Left - pad && x <= Right + pad
        && y >= Top - pad && y <= Bottom + pad;
}

/// <summary>相框、便笺与多屏自适应比例换算（纯函数，便于单测）。</summary>
public static class PegLayout
{
    /// <summary>条子基准总高（DIP，标准 1080p 逻辑尺寸参考）。图片高度上限按它的百分比算。</summary>
    public const double LineHeight = 220;

    /// <summary>
    /// 按单块显示器的逻辑尺寸（DIP）计算晾衣绳与卡片的平滑自适应比例，范围 [0.66, 1.08]。
    /// 让 150%/175% 小屏副屏紧凑不占屏，2K/4K 大屏舒展协调。
    /// </summary>
    public static double ComputeScreenScale(double dipWidth, double dipHeight)
    {
        if (dipWidth <= 0 || dipHeight <= 0 || double.IsNaN(dipWidth) || double.IsNaN(dipHeight))
            return 1.0;

        var wRatio = dipWidth / 1840.0;
        var hRatio = dipHeight / 1020.0;
        var raw = Math.Min(wRatio, hRatio);
        var scale = Math.Pow(Math.Max(0.2, raw), 0.78);
        return Math.Clamp(Math.Round(scale, 3), 0.66, 1.08);
    }

    /// <summary>把设置里的百分比换算成相框最大高度（DIP）。</summary>
    public static double MaxFrameHeight(int percent) =>
        LineHeight * Math.Clamp(percent, 10, 100) / 100.0;

    /// <summary>便笺字号夹在 9~16。</summary>
    public static int NoteFontSize(int size) => Math.Clamp(size, 9, 16);

    /// <summary>
    /// 通用晾衣绳光标保活判定（空绳、常态卡片、收起/展开图集共用）：
    /// 仅当光标在顶部窄绳带或任一可见活跃元素紧凑矩形（含缓冲）内时返回 true，
    /// 其余左右空白区、卡片间隙及矮图下方空白区一律返回 false，确保及时自动收起。
    /// </summary>
    public static bool IsCursorInExpandedLine(
        double dipX,
        double dipY,
        double screenDipWidth,
        double ropeBandBottom,
        IReadOnlyList<DipRect> activeRects,
        double pad = 10.0)
    {
        if (dipX < 0 || dipX >= screenDipWidth || dipY < 0) return false;
        if (dipY <= ropeBandBottom + pad) return true;

        for (var i = 0; i < activeRects.Count; i++)
        {
            if (activeRects[i].ContainsExpanded(dipX, dipY, pad)) return true;
        }
        return false;
    }
}
