using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SillshotProbe;

/// <summary>
/// 拖动事件链复现探针（--panprobe）。
/// 复刻 EditorOverlay v1.2.3 的手型拖动结构：Grid 宿主 + 透明 Canvas 子层 +
/// bubbling MouseLeftButtonDown/Move/Up + 宿主 CaptureMouse + 屏幕 DIP 增量平移
/// + ClampView（含「小图居中锁定」分支），用真实 SendInput 按住拖动，
/// 观察视图偏移是否变化、最终落在哪。
/// </summary>
public static class PanProbe
{
    private static Point _viewOffset;
    private static bool _panning;
    private static Point _panDragScreenStart;
    private static Point _panDragViewStart;
    private static Canvas _ink = null!;
    private static Grid _host = null!;
    private static Window _win = null!;

    private const double MinZoom = 0.2;
    private const double MaxZoom = 8.0;

    private static double _zoom = 1.0;
    private const double ImgW = 300;   // 模拟 fit 后整图可见（≤ 宿主 640x480）
    private const double ImgH = 220;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPt p);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    private const uint LEFTDOWN = 0x0002;
    private const uint LEFTUP = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPt { public int X, Y; }

    public static int Run()
    {
        var ok = false;
        var t = new Thread(() =>
        {
            try { ok = RunProbe(); }
            catch (Exception ex) { Console.WriteLine($"FAIL  异常 {ex.Message}"); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        return ok ? 0 : 1;
    }

    private static bool RunProbe()
    {
        double observedDx = 0, observedDy = 0;
        var done = new ManualResetEventSlim(false);

        _win = new Window
        {
            Title = "PanProbe",
            Width = 640,
            Height = 480,
            Left = 100,
            Top = 100,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        _host = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14)), ClipToBounds = true };
        _ink = new Canvas { Background = Brushes.Transparent };
        _host.Children.Add(_ink);
        _win.Content = _host;

        // 与 EditorOverlay 相同的事件结构。
        _host.MouseLeftButtonDown += (s, e) =>
        {
            _panning = true;
            _panDragScreenStart = GetCursorScreenPos();
            _panDragViewStart = _viewOffset;
            _host.CaptureMouse();
            Console.WriteLine($"DOWN  panning=true 起点=({_panDragScreenStart.X:F1},{_panDragScreenStart.Y:F1}) offset=({_viewOffset.X:F1},{_viewOffset.Y:F1})");
            e.Handled = true;
        };
        _host.MouseMove += (s, e) =>
        {
            if (!_panning) return;
            var now = GetCursorScreenPos();
            var raw = new Point(
                _panDragViewStart.X + (now.X - _panDragScreenStart.X),
                _panDragViewStart.Y + (now.Y - _panDragScreenStart.Y));
            _viewOffset = ClampView(raw, ImgW * _zoom, ImgH * _zoom, _host.ActualWidth, _host.ActualHeight);
        };
        _host.MouseLeftButtonUp += (s, e) =>
        {
            _panning = false;
            if (_host.IsMouseCaptured) _host.ReleaseMouseCapture();
            e.Handled = true;
        };

        // 初始视图：整图可见 → 居中（EditorOverlay.InitializeView 的 fit 分支）。
        _viewOffset = new Point((640 - ImgW) / 2, (480 - ImgH) / 2);

        _win.Loaded += (_, _) =>
        {
            var dt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            dt.Tick += (_, _) =>
            {
                dt.Stop();
                try
                {
                    var hwnd = new WindowInteropHelper(_win).Handle;
                    SetForegroundWindow(hwnd);
                    GetWindowRect(hwnd, out var r);

                    // 从窗口中心出发按住左键拖 (+150, -80)。
                    var cx = (r.L + r.R) / 2;
                    var cy = (r.T + r.B) / 2;
                    SetCursorPos(cx, cy);
                    Thread.Sleep(120);
                    mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(120);

                    var start = GetCursorScreenPos();
                    for (var i = 1; i <= 10; i++)
                    {
                        SetCursorPos(cx + 15 * i, cy - 8 * i);
                        Thread.Sleep(30);
                        DoEvents();
                    }
                    var end = GetCursorScreenPos();
                    observedDx = end.X - start.X;
                    observedDy = end.Y - start.Y;

                    mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(100);
                    DoEvents();

                    Console.WriteLine($"MOUSE 屏幕位移 = ({observedDx:F1},{observedDy:F1}) DIP");
                    Console.WriteLine($"END   最终 offset = ({_viewOffset.X:F1},{_viewOffset.Y:F1})（初始 ({(640 - ImgW) / 2},{(480 - ImgH) / 2}）");
                    Console.WriteLine($"      未夹期望值 = ({_panDragViewStart.X + observedDx:F1},{_panDragViewStart.Y + observedDy:F1})");
                    Console.WriteLine(observedDx == 0 && observedDy == 0
                        ? "FAIL  屏幕位移为 0 —— SendInput 未生效"
                        : "MOUSE 位移已生成");
                }
                finally { done.Set(); }
            };
            dt.Start();
        };

        _win.Show();
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        // 消息泵 6 秒后强制退出（防卡死）。
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        watchdog.Tick += (_, _) => done.Set();
        watchdog.Start();
        while (!done.IsSet) dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        _win.Close();
        return true;
    }

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background, new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    /// <summary>屏幕物理像素 → 窗口所在屏的 DIP（与 EditorOverlay.GetCursorScreenPos 同口径）。</summary>
    private static Point GetCursorScreenPos()
    {
        if (GetCursorPos(out var pt))
        {
            return new Point(pt.X / 1.0, pt.Y / 1.0); // 探针按 100% 屏假设；DPI 差异两处同乘则增量不变
        }
        return default;
    }

    /// <summary>EditorOverlay.ClampView/ClampAxis 的同款实现。</summary>
    private static Point ClampView(Point offset, double w, double h, double hostW, double hostH)
    {
        return new Point(
            ClampAxis(offset.X, w, hostW),
            ClampAxis(offset.Y, h, hostH));
    }

    private static double ClampAxis(double offset, double size, double host)
    {
        if (size <= host) return offset;              // v1.2.3 修订后：自由拖动
        return Math.Clamp(offset, host - size, 0);
    }
}
