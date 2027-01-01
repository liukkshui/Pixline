namespace Sillshot.Core.QuickPreview;

/// <summary>快速预览窗口布局、缩放与多屏定位纯数学计算（严格区分物理像素与 DIP）。</summary>
public static class QuickPreviewLayout
{
    public const double MaxWorkAreaRatio = 0.85;
    public const double MinWindowWidthDip = 480.0;
    public const double MinWindowHeightDip = 360.0;
    public const double ChromeHeightDip = 42.0 + 44.0 + 36.0; // 顶栏 + 底栏 + 上下内边距
    public const double ChromeWidthDip = 36.0;                // 左右内边距
    public const double NotePreferredReadingWidthDip = 780.0;
    public const double MinZoom = 0.1;
    public const double MaxZoom = 8.0;

    /// <summary>
    /// 按目标显示器物理工作区与 DPI 缩放计算快速预览窗口的物理定位与尺寸。
    /// 兼容负坐标显示器、主上副下、竖屏以及 100%–200%+ 混合 DPI。
    /// </summary>
    public static PhysicalWindowPlacement ComputeWindowPlacement(
        PixelRect monitorWorkAreaPx,
        double scale,
        PreviewContentKind kind,
        int pixelWidth,
        int pixelHeight,
        double? previousDipWidth = null,
        double? previousDipHeight = null)
    {
        double safeScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        double workDipW = Math.Max(320.0, monitorWorkAreaPx.Width / safeScale);
        double workDipH = Math.Max(260.0, monitorWorkAreaPx.Height / safeScale);

        double maxW = Math.Max(320.0, Math.Floor(workDipW * MaxWorkAreaRatio));
        double maxH = Math.Max(260.0, Math.Floor(workDipH * MaxWorkAreaRatio));
        double minW = Math.Min(MinWindowWidthDip, maxW);
        double minH = Math.Min(MinWindowHeightDip, maxH);

        double targetW;
        double targetH;

        switch (kind)
        {
            case PreviewContentKind.Note:
                // 便笺以舒适阅读宽度为主（正文 720–820 DIP），避免过宽导致单行过长
                targetW = Math.Clamp(NotePreferredReadingWidthDip + ChromeWidthDip, minW, Math.Min(maxW, 860.0));
                targetH = Math.Clamp(workDipH * 0.68, minH, Math.Min(maxH, 740.0));
                break;

            case PreviewContentKind.LongImage:
                // 长截图：优先适配宽度并给予充足纵向浏览高度，绝不压成细条
                double longContentW = pixelWidth > 0 ? pixelWidth / safeScale : 760.0;
                targetW = Math.Clamp(Math.Min(longContentW, 820.0) + ChromeWidthDip + 16.0, Math.Min(560.0, maxW), maxW);
                targetH = Math.Clamp(workDipH * 0.80, minH, maxH);
                break;

            case PreviewContentKind.WideImage:
                // 超宽图：优先给足水平浏览宽度，高度适中
                double wideContentH = pixelHeight > 0 ? pixelHeight / safeScale : 480.0;
                targetW = Math.Clamp(workDipW * 0.82, minW, maxW);
                targetH = Math.Clamp(Math.Min(wideContentH, 640.0) + ChromeHeightDip + 16.0, Math.Min(420.0, maxH), maxH);
                break;

            default:
                // 普通图片：按自然比例自适应；小图不强行放大，大图完整纳入 85% 工作区
                if (pixelWidth > 0 && pixelHeight > 0)
                {
                    double imgDipW = pixelWidth / safeScale;
                    double imgDipH = pixelHeight / safeScale;
                    double availW = Math.Max(200.0, maxW - ChromeWidthDip);
                    double availH = Math.Max(160.0, maxH - ChromeHeightDip);
                    double fit = Math.Min(1.0, Math.Min(availW / imgDipW, availH / imgDipH));
                    targetW = Math.Clamp(Math.Ceiling(imgDipW * fit) + ChromeWidthDip, minW, maxW);
                    targetH = Math.Clamp(Math.Ceiling(imgDipH * fit) + ChromeHeightDip, minH, maxH);
                }
                else
                {
                    targetW = Math.Clamp(workDipW * 0.56, minW, maxW);
                    targetH = Math.Clamp(workDipH * 0.62, minH, maxH);
                }
                break;
        }

        // 连续切换时平滑约束窗口尺寸，避免窗口忽大忽小剧烈跳动
        if (previousDipWidth is double prevW && prevW > 0 &&
            previousDipHeight is double prevH && prevH > 0)
        {
            double clampedPrevW = Math.Clamp(prevW, minW, maxW);
            double clampedPrevH = Math.Clamp(prevH, minH, maxH);
            if (Math.Abs(targetW - clampedPrevW) < 120.0) targetW = clampedPrevW;
            else targetW = Math.Clamp(clampedPrevW + Math.Sign(targetW - clampedPrevW) * Math.Min(Math.Abs(targetW - clampedPrevW), 180.0), minW, maxW);

            if (Math.Abs(targetH - clampedPrevH) < 100.0) targetH = clampedPrevH;
            else targetH = Math.Clamp(clampedPrevH + Math.Sign(targetH - clampedPrevH) * Math.Min(Math.Abs(targetH - clampedPrevH), 140.0), minH, maxH);
        }

        var bounds = new WindowBounds(0, 0, Math.Round(targetW), Math.Round(targetH), minW, minH);
        return WindowSizing.ToPhysicalCentered(monitorWorkAreaPx, safeScale, bounds);
    }

    /// <summary>
    /// 计算图片在指定视口中的默认初始缩放比例（相对于 1:1 DIP 原始尺寸，1.0 = 原始像素 100% / scale）。
    /// </summary>
    public static double ComputeInitialZoom(
        PreviewContentKind kind,
        int pixelWidth,
        int pixelHeight,
        double viewportWidthDip,
        double viewportHeightDip,
        double dpiScale)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || viewportWidthDip <= 1 || viewportHeightDip <= 1)
            return 1.0;

        double safeScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        double naturalW = pixelWidth / safeScale;
        double naturalH = pixelHeight / safeScale;

        double fit = kind switch
        {
            // 长截图：默认适应窗口宽度（不把超长图压成细条）
            PreviewContentKind.LongImage => Math.Min(1.0, (viewportWidthDip - 14.0) / naturalW),
            // 超宽图：默认适应窗口高度（从左侧开始横向浏览）
            PreviewContentKind.WideImage => Math.Min(1.0, (viewportHeightDip - 14.0) / naturalH),
            // 普通图片：默认完整显示，小图不强行过度放大
            _ => Math.Min(1.0, Math.Min(viewportWidthDip / naturalW, viewportHeightDip / naturalH)),
        };

        return Math.Clamp(fit, MinZoom, MaxZoom);
    }

    /// <summary>按滚轮增量计算下一档缩放比例（每次约 1.15 倍，钳位在 [MinZoom, MaxZoom]）。</summary>
    public static double ComputeNextZoom(double currentZoom, int wheelDelta)
    {
        if (wheelDelta == 0) return Math.Clamp(currentZoom, MinZoom, MaxZoom);
        double factor = wheelDelta > 0 ? 1.15 : 1.0 / 1.15;
        return Math.Clamp(currentZoom * factor, MinZoom, MaxZoom);
    }

    /// <summary>
    /// 计算以鼠标视口坐标 <paramref name="cursorInViewport"/> 为中心缩放后的新滚动条偏移，
    /// 保证光标所指图片像素缩放前后屏幕位置保持不变。
    /// </summary>
    public static double ComputeAnchoredScrollOffset(
        double oldScrollOffset,
        double cursorInViewport,
        double oldZoom,
        double newZoom,
        double newContentSize,
        double viewportSize)
    {
        if (oldZoom <= 0 || newZoom <= 0) return 0;
        double contentPos = (oldScrollOffset + cursorInViewport) / oldZoom;
        double newOffset = contentPos * newZoom - cursorInViewport;
        double maxOffset = Math.Max(0.0, newContentSize - viewportSize);
        return Math.Clamp(newOffset, 0.0, maxOffset);
    }
}
