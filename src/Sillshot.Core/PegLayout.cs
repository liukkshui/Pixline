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

/// <summary>相框与便笺的尺寸换算（纯函数，便于单测）。</summary>
public static class PegLayout
{
    /// <summary>条子总高（DIP）。图片高度上限按它的百分比算。</summary>
    public const double LineHeight = 220;

    /// <summary>把设置里的百分比换算成相框最大高度（DIP）。</summary>
    public static double MaxFrameHeight(int percent) =>
        LineHeight * Math.Clamp(percent, 10, 100) / 100.0;

    /// <summary>便笺字号夹在 9~16。</summary>
    public static int NoteFontSize(int size) => Math.Clamp(size, 9, 16);

    /// <summary>
    /// 展开叠放集时的光标保活判定：仅当光标在顶部绳带或任一活跃元素矩形（含缓冲）内时返回 true，
    /// 其余左右空白区（即使仍处于展开图集高度范围内）返回 false，避免悬停空白区无法自动收起。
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
