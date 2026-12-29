namespace Sillshot.Core;

/// <summary>换算后的窗口位置、尺寸与动态最小宽高（DIP）。</summary>
public readonly record struct WindowBounds(
    double Left,
    double Top,
    double Width,
    double Height,
    double MinWidth,
    double MinHeight);

/// <summary>面向 Win32 <c>SetWindowPos</c> 的物理像素放置参数与对应的 WPF DIP 尺寸。</summary>
public readonly record struct PhysicalWindowPlacement(
    int X,
    int Y,
    int WidthPx,
    int HeightPx,
    double DipWidth,
    double DipHeight,
    double MinWidthDip,
    double MinHeightDip);

/// <summary>长截图三个悬浮窗口（选区框、实时预览条、玻璃工具条）的物理像素布局。</summary>
public readonly record struct ScrollOverlayLayout(
    PhysicalWindowPlacement Selection,
    PhysicalWindowPlacement? Preview,
    PhysicalWindowPlacement Toolbar);

/// <summary>按屏幕逻辑工作区（DIP）自动适配窗口尺寸、记住手动尺寸与防越界的纯计算逻辑。</summary>
public static class WindowSizing
{
    private const double FallbackWorkWidth = 1280;
    private const double FallbackWorkHeight = 720;

    /// <summary>计算首页主窗口初始位置与尺寸；若存在有效的记忆尺寸则在当前屏幕安全范围内恢复。</summary>
    public static WindowBounds ComputeHomeWindow(
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double savedWidth = 0,
        double savedHeight = 0)
    {
        var (wl, wt, ww, wh) = NormalizeWorkArea(workLeft, workTop, workWidth, workHeight);
        var (maxW, maxH) = SafeMaxSize(ww, wh);
        var minW = Math.Min(760, maxW);
        var minH = Math.Min(500, maxH);

        double w;
        double h;
        if (IsPositiveFinite(savedWidth) && IsPositiveFinite(savedHeight))
        {
            w = Math.Clamp(Math.Round(savedWidth), minW, maxW);
            h = Math.Clamp(Math.Round(savedHeight), minH, maxH);
        }
        else
        {
            w = Math.Clamp(Math.Round(ww * 0.72), minW, Math.Min(1360, maxW));
            h = Math.Clamp(Math.Round(wh * 0.78), minH, Math.Min(900, maxH));
        }

        var left = Math.Round(wl + (ww - w) / 2.0);
        var top = Math.Round(wt + (wh - h) / 2.0);
        return new WindowBounds(left, top, w, h, minW, minH);
    }

    /// <summary>将已有窗口拉回目标屏幕工作区内（拔掉外接大屏或跨 DPI 切屏时防止窗口越界）。</summary>
    public static WindowBounds ClampToWorkArea(
        double left,
        double top,
        double width,
        double height,
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight)
    {
        var (wl, wt, ww, wh) = NormalizeWorkArea(workLeft, workTop, workWidth, workHeight);
        var (maxW, maxH) = SafeMaxSize(ww, wh);
        var minW = Math.Min(760, maxW);
        var minH = Math.Min(500, maxH);

        var w = IsPositiveFinite(width)
            ? Math.Clamp(Math.Round(width), minW, maxW)
            : Math.Clamp(Math.Round(ww * 0.72), minW, Math.Min(1360, maxW));
        var h = IsPositiveFinite(height)
            ? Math.Clamp(Math.Round(height), minH, maxH)
            : Math.Clamp(Math.Round(wh * 0.78), minH, Math.Min(900, maxH));

        var maxLeft = Math.Max(wl, wl + ww - w);
        var maxTop = Math.Max(wt, wt + wh - h);
        var clampedLeft = double.IsFinite(left)
            ? Math.Clamp(left, wl, maxLeft)
            : Math.Round(wl + (ww - w) / 2.0);
        var clampedTop = double.IsFinite(top)
            ? Math.Clamp(top, wt, maxTop)
            : Math.Round(wt + (wh - h) / 2.0);

        return new WindowBounds(clampedLeft, clampedTop, w, h, minW, minH);
    }

    /// <summary>计算双击预览窗（文字便笺或图片）的适配尺寸与居中位置。</summary>
    public static WindowBounds ComputeAssetViewer(
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        int? imagePixelWidth,
        int? imagePixelHeight)
    {
        var (wl, wt, ww, wh) = NormalizeWorkArea(workLeft, workTop, workWidth, workHeight);
        var (maxW, maxH) = SafeMaxSize(ww, wh);
        var minW = Math.Min(460, maxW);
        var minH = Math.Min(300, maxH);

        double w;
        double h;
        if (imagePixelWidth is not > 0 || imagePixelHeight is not > 0)
        {
            w = Math.Clamp(Math.Round(ww * 0.48), minW, Math.Min(760, maxW));
            h = Math.Clamp(Math.Round(wh * 0.66), minH, Math.Min(640, maxH));
        }
        else
        {
            const double chromeW = 48;
            const double chromeH = 110;
            var capW = Math.Max(minW, Math.Min(Math.Round(ww * 0.78), maxW));
            var capH = Math.Max(minH, Math.Min(Math.Round(wh * 0.82), maxH));
            var maxContentW = Math.Max(1, capW - chromeW);
            var maxContentH = Math.Max(1, capH - chromeH);

            double contentW = imagePixelWidth.Value;
            double contentH = imagePixelHeight.Value;
            if (contentW > maxContentW || contentH > maxContentH)
            {
                var scale = Math.Min(maxContentW / contentW, maxContentH / contentH);
                contentW *= scale;
                contentH *= scale;
            }

            w = Math.Clamp(Math.Round(contentW + chromeW), minW, capW);
            h = Math.Clamp(Math.Round(contentH + chromeH), minH, capH);
        }

        var left = Math.Round(wl + (ww - w) / 2.0);
        var top = Math.Round(wt + (wh - h) / 2.0);
        return new WindowBounds(left, top, w, h, minW, minH);
    }

    private static (double Left, double Top, double Width, double Height) NormalizeWorkArea(
        double left, double top, double width, double height)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top) || !IsPositiveFinite(width) || !IsPositiveFinite(height))
            return (0, 0, FallbackWorkWidth, FallbackWorkHeight);

        return (left, top, width, height);
    }

    private static (double MaxWidth, double MaxHeight) SafeMaxSize(double workWidth, double workHeight)
    {
        var maxW = workWidth >= 408 ? workWidth - 48 : Math.Max(320, workWidth);
        var maxH = workHeight >= 340 ? workHeight - 40 : Math.Max(260, workHeight);
        return (maxW, maxH);
    }

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0;

    /// <summary>将按 DIP 计算好的窗口尺寸换算并居中放置到目标显示器的物理像素工作区内。</summary>
    public static PhysicalWindowPlacement ToPhysicalCentered(
        PixelRect workAreaPx,
        double scale,
        WindowBounds dipBounds)
    {
        var s = IsPositiveFinite(scale) ? scale : 1.0;
        var waW = Math.Max(1, workAreaPx.Width);
        var waH = Math.Max(1, workAreaPx.Height);
        var pxW = Math.Clamp((int)Math.Round(dipBounds.Width * s), 1, waW);
        var pxH = Math.Clamp((int)Math.Round(dipBounds.Height * s), 1, waH);
        var pxX = workAreaPx.Left + (waW - pxW) / 2;
        var pxY = workAreaPx.Top + (waH - pxH) / 2;
        return new PhysicalWindowPlacement(
            pxX, pxY, pxW, pxH,
            dipBounds.Width, dipBounds.Height,
            dipBounds.MinWidth, dipBounds.MinHeight);
    }

    /// <summary>
    /// 按目标显示器的物理像素工作区与 DPI 缩放计算长截图选区框、实时预览条和底部工具条布局。
    /// 彻底避免在主副屏混合 DPI 场景下依赖主屏 <c>SystemParameters.WorkArea</c> 导致浮层错位。
    /// </summary>
    public static ScrollOverlayLayout ComputeScrollOverlayLayout(
        PixelRect selectionPx,
        PixelRect monitorWorkAreaPx,
        double scale)
    {
        var s = IsPositiveFinite(scale) ? scale : 1.0;
        var waW = Math.Max(1, monitorWorkAreaPx.Width);
        var waH = Math.Max(1, monitorWorkAreaPx.Height);
        var waDipW = waW / s;
        var waDipH = waH / s;

        // 1. 选区外框窗口（四周各留 6 DIP 供边框与尺寸标签显示）
        const double selMarginDip = 6.0;
        var selMarginPx = (int)Math.Round(selMarginDip * s);
        var selDipW = Math.Max(1.0, selectionPx.Width / s) + selMarginDip * 2;
        var selDipH = Math.Max(1.0, selectionPx.Height / s) + selMarginDip * 2;
        var selection = new PhysicalWindowPlacement(
            selectionPx.Left - selMarginPx,
            selectionPx.Top - selMarginPx,
            Math.Max(1, selectionPx.Width + selMarginPx * 2),
            Math.Max(1, selectionPx.Height + selMarginPx * 2),
            selDipW, selDipH, 1, 1);

        // 2. 实时缩略预览条（优先贴选区右侧，放不下试左侧，都放不下则隐藏）
        double previewDipW = 0;
        const double previewPadDip = 6.0;
        const double gapDip = 14.0;
        int previewWPx = 0;
        var previewPadPx = (int)Math.Round(previewPadDip * s);
        var gapPx = (int)Math.Round(gapDip * s);
        var sideMarginPx = (int)Math.Round(6.0 * s);
        var vertMarginPx = (int)Math.Round(10.0 * s);

        PhysicalWindowPlacement? preview = null;
        int? previewContentX = null;
        foreach (int dip in new[] { 172, 128, 88 })
        {
            previewDipW = dip;
            previewWPx = (int)Math.Round(dip*s);
            if (selectionPx.Right + gapPx + previewWPx <= monitorWorkAreaPx.Right - sideMarginPx)
                previewContentX = selectionPx.Right + gapPx;
            else if (selectionPx.Left - gapPx - previewWPx >= monitorWorkAreaPx.Left + sideMarginPx)
                previewContentX = selectionPx.Left - gapPx - previewWPx;
            if (previewContentX.HasValue) break;
        }

        if (previewContentX is int px)
        {
            var maxPreviewDipH = Math.Max(120.0, Math.Min(560.0, waDipH - 40.0));
            var previewDipH = Math.Clamp(selectionPx.Height / s, Math.Min(220.0, maxPreviewDipH), maxPreviewDipH);
            var previewHPx = Math.Clamp((int)Math.Round(previewDipH * s), 1, waH);
            var minPy = monitorWorkAreaPx.Top + vertMarginPx;
            var maxPy = Math.Max(minPy, monitorWorkAreaPx.Bottom - previewHPx - vertMarginPx);
            var py = Math.Clamp(selectionPx.Top, minPy, maxPy);

            preview = new PhysicalWindowPlacement(
                px - previewPadPx,
                py - previewPadPx,
                previewWPx + previewPadPx * 2,
                previewHPx + previewPadPx * 2,
                previewDipW + previewPadDip * 2,
                previewDipH + previewPadDip * 2,
                1, 1);
        }

        // Reserve the full toolbar (including its shadow) before deciding which side fits.
        // Do not reduce the toolbar height to the gap below the selection.
        int gap = Math.Max(1, (int)Math.Ceiling(4 * s));
        int insetX = Math.Min(gap, (waW - 1) / 2);
        int insetY = Math.Min(gap, (waH - 1) / 2);
        int toolbarWPx = Math.Min((int)Math.Ceiling(540 * s), waW - 2 * insetX);
        int toolbarHPx = Math.Min((int)Math.Ceiling(88 * s), waH - 2 * insetY);
        int minY = monitorWorkAreaPx.Top + insetY;
        int maxY = monitorWorkAreaPx.Bottom - insetY - toolbarHPx;
        int below = selectionPx.Bottom + gap;
        int above = selectionPx.Top - gap - toolbarHPx;
        int toolbarY = below <= maxY ? below : above >= minY ? above :
            selectionPx.Bottom - toolbarHPx - 2 * gap;
        toolbarY = Math.Clamp(toolbarY, minY, maxY);
        int toolbarX = Math.Clamp(selectionPx.Left + (selectionPx.Width - toolbarWPx) / 2,
            monitorWorkAreaPx.Left + insetX, monitorWorkAreaPx.Right - insetX - toolbarWPx);

        var toolbar = new PhysicalWindowPlacement(
            toolbarX, toolbarY, toolbarWPx, toolbarHPx,
            toolbarWPx / s, toolbarHPx / s, 1, 1);

        return new ScrollOverlayLayout(selection, preview, toolbar);
    }

    // Streaming displays cannot use WDA_EXCLUDEFROMCAPTURE: the viewer would
    // lose the UI too. Keep controls outside the captured physical rectangle.
    public static ScrollOverlayLayout ForStreamedDisplay(ScrollOverlayLayout layout,
        PixelRect region, PixelRect work, double scale, PixelRect? alternate, double alternateScale)
    {
        static PixelRect Bounds(PhysicalWindowPlacement p) => new(p.X,p.Y,p.WidthPx,p.HeightPx);
        static bool Hit(PixelRect a, PixelRect b) =>
            a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

        var bar = layout.Toolbar;
        var preview = layout.Preview;
        if (Hit(Bounds(bar),region))
        {
            int gap = (int)Math.Ceiling(8*scale);
            int left = region.Left-work.Left, right = work.Right-region.Right;
            int width = Math.Min(bar.WidthPx,Math.Max(left,right)-2*gap);
            if (width >= 390*scale)
            {
                int x = left >= right ? region.Left-gap-width : region.Right+gap;
                bar = bar with { X = x, WidthPx = width, DipWidth = width/scale };
            }
            else if (width >= 64*scale && work.Height >= 280*scale + 2*gap)
            {
                // Prefer the side opposite the preview when it fits the same tier.
                bool compact = width < 152*scale;
                int w = (int)Math.Ceiling((compact ? 64 : 152)*scale);
                int h = Math.Min(work.Height-2*gap,(int)Math.Ceiling((compact ? 300 : 340)*scale));
                bool useLeft = left >= w+2*gap && (right < w+2*gap ||
                    (preview is { } side ? side.X >= region.Right : left >= right));
                int x = useLeft ? region.Left-gap-w : region.Right+gap;
                int y = Math.Clamp(region.Bottom-gap-h,work.Top+gap,work.Bottom-gap-h);
                bar = new(x,y,w,h,w/scale,h/scale,1,1);
            }
            else if (alternate is { } other && !Hit(other,region))
            {
                int w = Math.Min(other.Width,(int)Math.Ceiling(540*alternateScale));
                int h = Math.Min(other.Height,(int)Math.Ceiling(88*alternateScale));
                bar = new(other.Left+(other.Width-w)/2,other.Bottom-h,w,h,
                    w/alternateScale,h/alternateScale,1,1);
            }
        }

        if (preview is { } p && Hit(Bounds(p),Bounds(bar)))
        {
            // Shorten the preview rather than letting the controls cover its last rows.
            int height = bar.Y-p.Y-(int)Math.Ceiling(4*scale);
            preview = height >= 120*scale ? p with { HeightPx = height, DipHeight = height/scale } : null;
        }
        return layout with { Toolbar = bar, Preview = preview };
    }

    /// <summary>
    /// 按光标物理坐标与目标屏幕工作区定位带阴影留白的弹出菜单（如托盘右键菜单）。
    /// 自动判断向上/向下弹出与左右边界翻转，确保可见卡片始终完整落在工作区内。
    /// </summary>
    public static PixelRect PlacePopupNearCursor(
        int cursorX,
        int cursorY,
        int widthPx,
        int heightPx,
        PixelRect workAreaPx,
        int shadowPadPx,
        int gapPx = 6)
    {
        var pad = Math.Max(0, shadowPadPx);
        var gap = Math.Max(0, gapPx);
        var w = Math.Max(1, widthPx);
        var h = Math.Max(1, heightPx);
        var contentW = Math.Max(1, w - pad * 2);
        var contentH = Math.Max(1, h - pad * 2);

        // 竖直方向：任务栏在底部或下方放不下时向上弹出；否则向下弹出。
        int cardTop;
        if (cursorY >= workAreaPx.Bottom - gap || cursorY + gap + contentH > workAreaPx.Bottom)
            cardTop = Math.Min(cursorY, workAreaPx.Bottom) - gap - contentH;
        else
            cardTop = Math.Max(cursorY, workAreaPx.Top) + gap;

        var minTop = workAreaPx.Top + gap;
        var maxTop = Math.Max(minTop, workAreaPx.Bottom - gap - contentH);
        cardTop = Math.Clamp(cardTop, minTop, maxTop);

        // 水平方向：优先左侧对齐光标，右侧放不下则右侧对齐光标。
        int cardLeft;
        if (cursorX + contentW <= workAreaPx.Right - gap)
            cardLeft = cursorX;
        else
            cardLeft = Math.Min(cursorX, workAreaPx.Right - gap) - contentW;

        var minLeft = workAreaPx.Left + gap;
        var maxLeft = Math.Max(minLeft, workAreaPx.Right - gap - contentW);
        cardLeft = Math.Clamp(cardLeft, minLeft, maxLeft);

        return new PixelRect(cardLeft - pad, cardTop - pad, w, h);
    }
}
