using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;
using Sillshot.Screens;
using Forms = System.Windows.Forms;

namespace Sillshot.Capture;

/// <summary>
/// 多显示器按屏独立冻结的截图/选区会话。
/// 每块显示器各自抓物理像素、各自铺设一个物理对齐的 <see cref="CaptureOverlay"/>，
/// 从根源上消除混合 DPI（如主屏 150% + 副屏 100%、主上副下）下单个覆盖层错位或缩偏的问题。
/// </summary>
internal static class MultiMonitorCaptureSession
{
    private static Action? _interrupt;
    private static string? _topology;
    internal static void Interrupt() => _interrupt?.Invoke();
    internal static void InterruptIfChanged()
    {
        if (_interrupt == null) return;
        try { if (_topology != ScreenManager.DescribeTopology(Forms.Screen.AllScreens)) Interrupt(); }
        catch (Exception ex) { Log.Error("框选时显示器不可用", ex); Interrupt(); }
    }

    public static BitmapSource? Capture(out PixelRect? capturedScreenBounds)
    {
        capturedScreenBounds = null;
        var (shot, _, screenBounds) = RunSession(selectionOnly: false);
        if (shot is not null)
            capturedScreenBounds = screenBounds;
        return shot;
    }

    public static Int32Rect? SelectRegion()
    {
        var (shot, selectedRect, _) = RunSession(selectionOnly: true);
        return shot is null ? null : selectedRect;
    }

    private static (BitmapSource? Shot, Int32Rect? SelectedRect, PixelRect? ScreenBounds) RunSession(bool selectionOnly)
    {
        var screens = Forms.Screen.AllScreens;
        if (screens.Length == 0)
            throw new InvalidOperationException("未检测到可用显示器");

        // 必须先一次性抓完所有屏幕的冻结帧，再显示任何覆盖层，避免遮罩污染其余屏幕。
        var snapshots = new List<(PixelRect Bounds, double Scale, BitmapSource Frozen)>(screens.Length);
        foreach (var screen in screens)
        {
            var b = screen.Bounds;
            var geom = MonitorGeometry.For(screen);
            var frozen = ScreenCapture.CaptureRegion(b.Left, b.Top, b.Width, b.Height);
            snapshots.Add((geom.PhysicalBounds, geom.Scale, frozen));
        }

        var overlays = new List<(CaptureOverlay Overlay, PixelRect Bounds)>(snapshots.Count);
        var frame = new DispatcherFrame();
        var done = false;
        BitmapSource? resultShot = null;
        Int32Rect? resultRect = null;
        PixelRect? resultBounds = null;

        _topology = ScreenManager.DescribeTopology(screens);
        _interrupt = () => { done = true; frame.Continue = false; };
        try
        {
            foreach (var (bounds, scale, frozen) in snapshots)
            {
                var overlay = new CaptureOverlay(frozen, bounds.Left, bounds.Top, scale, selectionOnly);
                var capturedBounds = bounds;

                overlay.PointerEntered += entered =>
                {
                    if (done) return;
                    if (overlays.Any(o => !ReferenceEquals(o.Overlay, entered) && o.Overlay.IsDragging))
                        return;

                    foreach (var other in overlays)
                    {
                        if (!ReferenceEquals(other.Overlay, entered))
                            other.Overlay.ClearTransientVisuals();
                    }

                    try
                    {
                        entered.Activate();
                        entered.Focus();
                    }
                    catch { /* 切换焦点失败不中断截图 */ }
                };

                overlay.Completed += (sender, shot) =>
                {
                    if (done) return;
                    done = true;
                    resultShot = shot;
                    resultBounds = capturedBounds;
                    if (selectionOnly && shot is not null)
                        resultRect = sender.SelectedScreenRectPx;
                    frame.Continue = false;
                };

                overlays.Add((overlay, bounds));
            }

            foreach (var (overlay, _) in overlays)
                overlay.Show();

            var cursor = Forms.Cursor.Position;
            var active = overlays.FirstOrDefault(o =>
                cursor.X >= o.Bounds.Left && cursor.X < o.Bounds.Right &&
                cursor.Y >= o.Bounds.Top && cursor.Y < o.Bounds.Bottom).Overlay
                ?? overlays[0].Overlay;

            var activeHwnd = new WindowInteropHelper(active).Handle;
            if (activeHwnd != IntPtr.Zero)
                NativeMethods.SetForegroundWindow(activeHwnd);
            active.Activate();
            active.Focus();
            Keyboard.Focus(active);

            Log.Info($"多屏{(selectionOnly ? "长截图选区" : "截图")}已打开：{overlays.Count} 块屏");
            if (!done) Dispatcher.PushFrame(frame);
            return (resultShot, resultRect, resultBounds);
        }
        finally
        {
            _interrupt = null;
            _topology = null;
            done = true;
            foreach (var (overlay, _) in overlays)
            {
                try { overlay.Close(); } catch { /* 窗口可能已关闭 */ }
            }
        }
    }
}
