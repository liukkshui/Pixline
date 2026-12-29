using System.Windows;
using System.Windows.Interop;
using Sillshot.Core;
using Sillshot.Interop;
using Forms = System.Windows.Forms;

namespace Sillshot.UI;

/// <summary>获取目标显示器扣除任务栏后的物理像素/WPF 逻辑工作区（DIP）与物理放置工具。</summary>
internal static class ScreenWorkArea
{
    /// <summary>按当前鼠标光标所在显示器返回逻辑工作区。</summary>
    public static Rect GetForCursor() => GetForWindow(null);

    /// <summary>获取目标显示器扣除任务栏后的物理像素工作区与有效 DPI 缩放。</summary>
    public static (PixelRect WorkAreaPx, double Scale) GetPhysicalWorkArea(Window? window)
    {
        try
        {
            var screen = ResolveScreen(window);
            var wa = screen.WorkingArea;
            var rect = new PixelRect(wa.Left, wa.Top, Math.Max(1, wa.Width), Math.Max(1, wa.Height));
            var scale = Interop.Dpi.ScaleAt(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
            return (rect, scale);
        }
        catch
        {
            var fallback = SystemParameters.WorkArea;
            var rect = new PixelRect(
                (int)Math.Round(fallback.Left),
                (int)Math.Round(fallback.Top),
                Math.Max(1, (int)Math.Round(fallback.Width)),
                Math.Max(1, (int)Math.Round(fallback.Height)));
            return (rect, 1.0);
        }
    }

    /// <summary>按指定物理像素坐标获取所在显示器扣除任务栏后的物理工作区与 DPI 缩放。</summary>
    public static (PixelRect WorkAreaPx, double Scale) GetPhysicalWorkAreaAtPoint(int physicalX, int physicalY)
    {
        try
        {
            var screen = Forms.Screen.FromPoint(new System.Drawing.Point(physicalX, physicalY));
            var wa = screen.WorkingArea;
            var rect = new PixelRect(wa.Left, wa.Top, Math.Max(1, wa.Width), Math.Max(1, wa.Height));
            var scale = Interop.Dpi.ScaleAt(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
            return (rect, scale);
        }
        catch
        {
            return GetPhysicalWorkArea(null);
        }
    }

    /// <summary>
    /// 在窗口创建句柄（SourceInitialized）和 Loaded 时用 Win32 <c>SetWindowPos</c>
    /// 直接按物理像素精确定位，避免 WPF 首次显示窗口时按主屏 DPI 错误换算副屏坐标。
    /// </summary>
    public static void AttachPhysicalPlacement(
        Window window,
        PhysicalWindowPlacement placement,
        bool topmost = false,
        bool noActivate = false)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.MinWidth = placement.MinWidthDip;
        window.MinHeight = placement.MinHeightDip;
        window.Width = placement.DipWidth;
        window.Height = placement.DipHeight;
        // 近似 DIP 初值（实际位置在句柄创建后立即由 SetWindowPos 按物理像素钉死）
        window.Left = placement.X / Math.Max(0.5, placement.WidthPx / Math.Max(1.0, placement.DipWidth));
        window.Top = placement.Y / Math.Max(0.5, placement.HeightPx / Math.Max(1.0, placement.DipHeight));

        void Apply()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var flags = topmost
                ? NativeMethods.SWP_NOACTIVATE
                : (NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            if (!noActivate && topmost)
                flags = NativeMethods.SWP_NOACTIVATE;

            NativeMethods.SetWindowPos(
                hwnd,
                topmost ? NativeMethods.HWND_TOPMOST : IntPtr.Zero,
                placement.X, placement.Y,
                placement.WidthPx, placement.HeightPx,
                flags);
        }

        window.SourceInitialized += (_, _) => Apply();
        RoutedEventHandler? onLoaded = null;
        onLoaded = (_, _) =>
        {
            window.Loaded -= onLoaded;
            Apply();
        };
        window.Loaded += onLoaded;
    }

    /// <summary>按指定窗口（或其 Owner，均未创建句柄时按光标位置）所在显示器返回逻辑工作区。</summary>
    public static Rect GetForWindow(Window? window)
    {
        try
        {
            var screen = ResolveScreen(window);
            var wa = screen.WorkingArea;

            if (window is not null)
            {
                var source = PresentationSource.FromVisual(window);
                if (source?.CompositionTarget is { } target)
                {
                    var fromDevice = target.TransformFromDevice;
                    var topLeft = fromDevice.Transform(new Point(wa.Left, wa.Top));
                    var bottomRight = fromDevice.Transform(new Point(wa.Right, wa.Bottom));
                    var width = bottomRight.X - topLeft.X;
                    var height = bottomRight.Y - topLeft.Y;
                    if (width > 0 && height > 0)
                        return new Rect(topLeft, bottomRight);
                }
            }

            if (screen.Primary)
                return SystemParameters.WorkArea;

            var scale = Interop.Dpi.ScaleAt(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            if (scale <= 0 || !double.IsFinite(scale)) scale = 1.0;
            return new Rect(wa.Left / scale, wa.Top / scale, wa.Width / scale, wa.Height / scale);
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    private static Forms.Screen ResolveScreen(Window? window)
    {
        if (window is not null)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
                return Forms.Screen.FromHandle(hwnd);

            if (window.Owner is not null)
            {
                var ownerHwnd = new WindowInteropHelper(window.Owner).Handle;
                if (ownerHwnd != IntPtr.Zero)
                    return Forms.Screen.FromHandle(ownerHwnd);
            }
        }

        return Forms.Screen.FromPoint(Forms.Cursor.Position);
    }
}
