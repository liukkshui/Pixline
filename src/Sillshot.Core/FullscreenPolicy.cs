namespace Sillshot.Core;

/// <summary>前台窗口与光标锁定的纯数据快照（供 <see cref="FullscreenPolicy"/> 进行无 Win32 依赖的判定与单测）。</summary>
public readonly record struct ForegroundWindowSnapshot(
    bool HasForegroundWindow,
    bool IsSelfProcess,
    bool IsVisible,
    bool IsMinimized,
    string ClassName,
    PixelRect WindowRect,
    PixelRect MonitorRect,
    PixelRect MonitorWorkRect,
    uint WindowStyle,
    bool HasActiveCursorClip,
    PixelRect CursorClipRect,
    PixelRect VirtualDesktopRect);

/// <summary>全屏/游戏免打扰状态评估结果。</summary>
public readonly record struct FullscreenStatus(
    bool IsSuppressed,
    PixelRect? SuppressedMonitorBounds,
    string Reason)
{
    public static FullscreenStatus None { get; } = new(false, null, "none");

    /// <summary>判断指定物理边界的显示器是否应暂停自动弹出。</summary>
    public bool IsMonitorSuppressed(PixelRect monitorBounds)
    {
        if (!IsSuppressed) return false;
        if (SuppressedMonitorBounds is null) return true;
        return SuppressedMonitorBounds.Value == monitorBounds;
    }
}

/// <summary>
/// 游戏与全屏应用免打扰判定策略：
/// 覆盖独占 D3D 全屏、演示模式、无边框窗口全屏（Borderless Fullscreen）、F11 全屏视频，
/// 以及窗口化/无边框游戏对局中的 ClipCursor 鼠标锁定状态；
/// 同时精确排除普通最大化窗口（Chrome/VSCode/Office）、桌面壁纸、任务栏与本程序自身窗口。
/// </summary>
public static class FullscreenPolicy
{
    public const int QunsBusy = 2;
    public const uint WsCaption = 0x00C00000;
    public const uint WsThickFrame = 0x00040000;
    public const uint WsPopup = 0x80000000;

    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "Windows.UI.Core.CoreWindow",
    };

    public static FullscreenStatus Evaluate(int notificationState, ForegroundWindowSnapshot fg)
    {
        var validForeground = fg.HasForegroundWindow
                              && !fg.IsSelfProcess
                              && fg.IsVisible
                              && !fg.IsMinimized
                              && !string.IsNullOrWhiteSpace(fg.ClassName)
                              && !IgnoredShellClasses.Contains(fg.ClassName)
                              && fg.MonitorRect.Width > 0
                              && fg.MonitorRect.Height > 0;

        PixelRect? fgMonitor = validForeground ? fg.MonitorRect : null;

        // 1. 系统级独占 D3D 全屏或演示模式。
        if (NotificationState.IsFullScreen(notificationState))
        {
            return new FullscreenStatus(true, fgMonitor, notificationState == NotificationState.PresentationMode ? "presentation" : "d3d-fullscreen");
        }

        if (!validForeground)
        {
            return FullscreenStatus.None;
        }

        // 2. 游戏对局锁鼠（ClipCursor 明显小于合并虚拟桌面且落在前台窗口区域内）。
        if (IsCursorClippedToForeground(fg))
        {
            return new FullscreenStatus(true, fg.MonitorRect, "cursor-clip-game");
        }

        // 3. 前台窗口完整覆盖整块显示器（含无边框全屏游戏 / F11 全屏视频）。
        if (CoversMonitor(fg.WindowRect, fg.MonitorRect, tolerancePx: 2))
        {
            var hasVisibleTaskbar = fg.MonitorWorkRect != fg.MonitorRect;
            var hasCaption = (fg.WindowStyle & WsCaption) == WsCaption;
            var hasThickFrame = (fg.WindowStyle & WsThickFrame) != 0;
            var isBorderless = !hasCaption || ((fg.WindowStyle & WsPopup) != 0 && !hasThickFrame);

            // (a) 盖住了可见任务栏（普通最大化窗口绝不会盖住可见任务栏）
            // (b) 无边框全屏窗口（即使开启自动隐藏任务栏，也能与带标题栏的普通最大化窗口精准区分）
            // (c) Windows 明确报告 QUNS_BUSY 且前台铺满整屏
            if (hasVisibleTaskbar || isBorderless || notificationState == QunsBusy)
            {
                var reason = isBorderless ? "borderless-fullscreen" : (hasVisibleTaskbar ? "covers-taskbar-fullscreen" : "quns-busy-fullscreen");
                return new FullscreenStatus(true, fg.MonitorRect, reason);
            }
        }

        return FullscreenStatus.None;
    }

    private static bool CoversMonitor(PixelRect window, PixelRect monitor, int tolerancePx) =>
        window.Left <= monitor.Left + tolerancePx
        && window.Top <= monitor.Top + tolerancePx
        && window.Right >= monitor.Right - tolerancePx
        && window.Bottom >= monitor.Bottom - tolerancePx;

    private static bool IsCursorClippedToForeground(ForegroundWindowSnapshot fg)
    {
        if (!fg.HasActiveCursorClip) return false;
        var clip = fg.CursorClipRect;
        var vd = fg.VirtualDesktopRect;
        if (clip.Width <= 0 || clip.Height <= 0 || vd.Width <= 0 || vd.Height <= 0) return false;

        // 正常的“未锁鼠”状态下 GetClipCursor 返回整块虚拟桌面（误差数像素内）。
        var smallerThanDesktop =
            clip.Left > vd.Left + 4 ||
            clip.Top > vd.Top + 4 ||
            clip.Right < vd.Right - 4 ||
            clip.Bottom < vd.Bottom - 4;
        if (!smallerThanDesktop) return false;

        // 锁鼠区域需与前台窗口存在交集，避免后台残留异常矩形干扰。
        var interLeft = Math.Max(clip.Left, fg.WindowRect.Left);
        var interTop = Math.Max(clip.Top, fg.WindowRect.Top);
        var interRight = Math.Min(clip.Right, fg.WindowRect.Right);
        var interBottom = Math.Min(clip.Bottom, fg.WindowRect.Bottom);
        return interRight > interLeft && interBottom > interTop;
    }
}
