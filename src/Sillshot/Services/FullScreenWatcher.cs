using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;

namespace Sillshot.Services;

/// <summary>
/// 检测前台是否处于全屏游戏（含无边框窗口全屏、DX12 Flip Model、锁鼠对局）、独占 D3D 全屏、
/// 全屏视频或演示模式。支持按显示器精准抑制，且提供零延迟实时复核接口 <see cref="QueryStatusNow"/>。
/// </summary>
public sealed class FullScreenWatcher : IDisposable
{
    private const int PollIntervalMs = 600;
    [ThreadStatic]
    private static StringBuilder? t_classNameBuf;

    private readonly DispatcherTimer _timer;
    private FullscreenStatus _status;
    private bool _forced;

    /// <summary>true = 当前存在全屏/游戏免打扰抑制。</summary>
    public bool IsFullScreen => _status.IsSuppressed;

    /// <summary>当前最新的按显示器全屏/游戏状态。</summary>
    public FullscreenStatus Status => _status;

    /// <summary>状态变化时触发（bool 兼容旧订阅；需要屏幕粒度请使用 <see cref="StatusChanged"/>）。</summary>
    public event Action<bool>? Changed;

    /// <summary>全屏/游戏抑制状态或所在显示器发生变化时触发。</summary>
    public event Action<FullscreenStatus>? StatusChanged;

    public FullScreenWatcher()
    {
        _status = QueryStatusNow();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
        _timer.Tick += (_, _) =>
        {
            if (_forced) return;
            var next = QueryStatusNow();
            if (next.IsSuppressed == _status.IsSuppressed &&
                next.SuppressedMonitorBounds == _status.SuppressedMonitorBounds)
            {
                return;
            }

            var prevSuppressed = _status.IsSuppressed;
            _status = next;
            Log.Debug($"全屏/游戏检测变化 suppressed={next.IsSuppressed} reason={next.Reason} monitor={next.SuppressedMonitorBounds}");
            StatusChanged?.Invoke(next);
            if (prevSuppressed != next.IsSuppressed)
            {
                Changed?.Invoke(next.IsSuppressed);
            }
        };
        _timer.Start();
    }

    public static bool IsFullScreenNow() => QueryStatusNow().IsSuppressed;

    /// <summary>
    /// 零延迟实时查询当前全屏/游戏状态与所在显示器边界（纯轻量 Win32 查询，无进程枚举）。
    /// 在热区命中或复制内容准备自动弹出前二次复核，彻底杜绝轮询间隙漏网误弹。
    /// </summary>
    public static FullscreenStatus QueryStatusNow()
    {
        var state = 0;
        var hr = SHQueryUserNotificationState(out var queried);
        if (hr == 0) state = queried;

        var fg = CaptureForegroundSnapshot();
        return FullscreenPolicy.Evaluate(state, fg);
    }

    private static ForegroundWindowSnapshot CaptureForegroundSnapshot()
    {
        try
        {
            var hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return default;

            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            var isSelf = pid == (uint)Environment.ProcessId;
            var visible = NativeMethods.IsWindowVisible(hwnd);
            var minimized = NativeMethods.IsIconic(hwnd);

            var classBuf = t_classNameBuf ??= new StringBuilder(128);
            classBuf.Clear();
            var len = NativeMethods.GetClassName(hwnd, classBuf, classBuf.Capacity);
            var className = len > 0 ? classBuf.ToString(0, len) : string.Empty;

            if (!NativeMethods.GetWindowRect(hwnd, out var winRect))
                return default;

            var hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (hMon == IntPtr.Zero || !NativeMethods.GetMonitorInfo(hMon, ref mi))
                return default;

            var style = unchecked((uint)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64());

            var hasClip = NativeMethods.GetClipCursor(out var clipRect);
            var vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            var vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            var vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
            var vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

            return new ForegroundWindowSnapshot(
                HasForegroundWindow: true,
                IsSelfProcess: isSelf,
                IsVisible: visible,
                IsMinimized: minimized,
                ClassName: className,
                WindowRect: ToPixelRect(winRect),
                MonitorRect: ToPixelRect(mi.rcMonitor),
                MonitorWorkRect: ToPixelRect(mi.rcWork),
                WindowStyle: style,
                HasActiveCursorClip: hasClip,
                CursorClipRect: hasClip ? ToPixelRect(clipRect) : default,
                VirtualDesktopRect: new PixelRect(vx, vy, Math.Max(0, vw), Math.Max(0, vh)));
        }
        catch (Exception ex)
        {
            Log.Debug($"采集前台窗口快照失败：{ex.GetType().Name}");
            return default;
        }
    }

    private static PixelRect ToPixelRect(NativeMethods.RECT r) =>
        new(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));

    /// <summary>succeeded=S_OK(0)；state 只在成功时有意义。</summary>
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    /// <summary>
    /// 调试开关（--debug-fullscreen / Ctrl+Alt+F8）：强制翻转全屏状态并通知订阅方。
    /// </summary>
    public void Force(bool fullScreen)
    {
        _forced = fullScreen;
        var next = fullScreen ? new FullscreenStatus(true, null, "debug-forced") : QueryStatusNow();
        var prevSuppressed = _status.IsSuppressed;
        _status = next;
        Log.Info($"debug-fullscreen 强制全屏状态={fullScreen}");
        StatusChanged?.Invoke(next);
        if (prevSuppressed != next.IsSuppressed)
            Changed?.Invoke(next.IsSuppressed);
    }

    public void Dispose() => _timer.Stop();
}
