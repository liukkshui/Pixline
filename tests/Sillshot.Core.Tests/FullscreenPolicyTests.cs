using Sillshot.Core;
using Xunit;

public class FullscreenPolicyTests
{
    private static readonly PixelRect PrimaryMon = new(0, 0, 1920, 1080);
    private static readonly PixelRect PrimaryWork = new(0, 0, 1920, 1040);
    private static readonly PixelRect SecondaryMon = new(0, 1080, 1920, 1080);
    private static readonly PixelRect VirtualDual = new(0, 0, 1920, 2160);

    [Fact]
    public void ExclusiveD3DGameSuppressesForegroundMonitorOnly()
    {
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "UnrealWindow", WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsPopup,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(NotificationState.RunningD3DFullScreen, fg);
        Assert.True(status.IsSuppressed);
        Assert.True(status.IsMonitorSuppressed(PrimaryMon));
        Assert.False(status.IsMonitorSuppressed(SecondaryMon));
    }

    [Fact]
    public void BorderlessFullscreenGameSuppressedEvenWhenNotificationStateAccepts()
    {
        // 现代 DX12 / Unity / UE 无边框全屏游戏，SHQueryUserNotificationState 常返回 5，且即便自动隐藏任务栏也应精准识别。
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "UnityWndClass", WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryMon,
            WindowStyle: FullscreenPolicy.WsPopup,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.True(status.IsSuppressed);
        Assert.Equal("borderless-fullscreen", status.Reason);
        Assert.True(status.IsMonitorSuppressed(PrimaryMon));
        Assert.False(status.IsMonitorSuppressed(SecondaryMon));
    }

    [Fact]
    public void F11VideoCoveringVisibleTaskbarIsSuppressed()
    {
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "Chrome_WidgetWin_1", WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsCaption | FullscreenPolicy.WsThickFrame,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.True(status.IsSuppressed);
        Assert.True(status.IsMonitorSuppressed(PrimaryMon));
    }

    [Fact]
    public void WindowedGameWithActiveCursorClipIsSuppressed()
    {
        var win = new PixelRect(160, 90, 1600, 900);
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "RiotWindowClass", WindowRect: win, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsCaption | FullscreenPolicy.WsThickFrame,
            HasActiveCursorClip: true, CursorClipRect: win, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.True(status.IsSuppressed);
        Assert.Equal("cursor-clip-game", status.Reason);
        Assert.True(status.IsMonitorSuppressed(PrimaryMon));
        Assert.False(status.IsMonitorSuppressed(SecondaryMon));
    }

    [Fact]
    public void NormalMaximizedBrowserWithVisibleTaskbarIsNotSuppressed()
    {
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "Chrome_WidgetWin_1", WindowRect: PrimaryWork, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsCaption | FullscreenPolicy.WsThickFrame,
            HasActiveCursorClip: true, CursorClipRect: VirtualDual, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.False(status.IsSuppressed);
    }

    [Fact]
    public void NormalMaximizedWindowWithAutoHideTaskbarIsNotSuppressed()
    {
        // 自动隐藏任务栏时 rcWork == rcMonitor，但普通最大化窗口带有 WS_CAPTION | WS_THICKFRAME。
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: "Chrome_WidgetWin_1", WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryMon,
            WindowStyle: FullscreenPolicy.WsCaption | FullscreenPolicy.WsThickFrame,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.False(status.IsSuppressed);
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    public void DesktopAndTaskbarAreNeverSuppressed(string shellClass)
    {
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: false, IsVisible: true, IsMinimized: false,
            ClassName: shellClass, WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsPopup,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.False(status.IsSuppressed);
    }

    [Fact]
    public void SelfProcessWindowIsNeverSuppressed()
    {
        var fg = new ForegroundWindowSnapshot(
            HasForegroundWindow: true, IsSelfProcess: true, IsVisible: true, IsMinimized: false,
            ClassName: "HwndWrapper", WindowRect: PrimaryMon, MonitorRect: PrimaryMon, MonitorWorkRect: PrimaryWork,
            WindowStyle: FullscreenPolicy.WsPopup,
            HasActiveCursorClip: false, CursorClipRect: default, VirtualDesktopRect: VirtualDual);

        var status = FullscreenPolicy.Evaluate(5, fg);
        Assert.False(status.IsSuppressed);
    }
}
