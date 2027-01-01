using System.Windows;
using Sillshot.Core;
using Sillshot.Core.QuickPreview;
using Sillshot.Diagnostics;

namespace Sillshot.UI.QuickPreview;

/// <summary>
/// 全局统一预览与编辑协调服务（整个进程同一时间最多存在一个活动窗口）。
/// 统一承接晾衣绳、图集、首页历史记录的图片预览/原地标注编辑与便笺预览/原地编辑，
/// 并在关闭、切换或程序退出时统一触发未保存保护检查。
/// </summary>
public sealed class QuickPreviewService : IDisposable
{
    public static QuickPreviewService Shared { get; } = new();

    private QuickPreviewWindow? _activeWindow;
    private Action? _onClosedRestoreCallback;
    private long _lastClosedTick;
    private int _modalBusyCount;
    private bool _disposed;

    public bool IsOpen => _activeWindow is not null;
    public bool IsModalBusy => _modalBusyCount > 0;
    public bool HasUnsavedChanges => _activeWindow?.HasUnsavedChanges == true;
    internal QuickPreviewWindow? ActiveWindow => _activeWindow;

    /// <summary>预览窗口打开/关闭状态变化通知（便于晾衣绳抑制自动收起或恢复状态）。</summary>
    public event Action<bool>? StateChanged;

    private QuickPreviewService() { }

    /// <summary>
    /// 进入截图、长截图、快捷键录制等独占交互时调用；
    /// 若当前预览无未保存修改则自动收起，并阻止期间再次触发预览。
    /// </summary>
    public IDisposable EnterModalBusyScope()
    {
        Interlocked.Increment(ref _modalBusyCount);
        if (_activeWindow is { CanAutoDismiss: true })
            _activeWindow.CloseWithAnimationImmediate();
        return new BusyScope(this);
    }

    private sealed class BusyScope(QuickPreviewService owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Decrement(ref owner._modalBusyCount);
        }
    }

    /// <summary>
    /// 空格触发统一入口：
    /// - 若当前已有窗口打开则经由未保存守卫关闭（单次按键切换）；
    /// - 否则在目标显示器居中打开统一预览窗口。
    /// </summary>
    public bool ToggleOrOpen(
        PreviewNavigationContext context,
        PixelRect monitorWorkAreaPx,
        double dpiScale,
        Action? onClosedRestore = null)
    {
        if (_disposed || IsModalBusy) return false;

        if (_activeWindow is not null)
        {
            _ = _activeWindow.RequestCloseAsync(LeaveReason.SpaceKey);
            return false;
        }

        // 防同一次空格键由不同事件链连续触发关闭又立刻重开（120ms 防抖）
        if (Environment.TickCount64 - _lastClosedTick < 120)
            return false;

        return Open(context, monitorWorkAreaPx, dpiScale, PreviewInitialMode.Preview, onClosedRestore);
    }

    /// <summary>
    /// 直接打开或原地切换统一预览/编辑窗口（右键「编辑标注」/「编辑文字」或主页「编辑」入口）。
    /// 绝不创建第二个重复窗口；已有窗口时原地走未保存确认后切换。
    /// </summary>
    public bool Open(
        PreviewNavigationContext context,
        PixelRect monitorWorkAreaPx,
        double dpiScale,
        PreviewInitialMode initialMode = PreviewInitialMode.Preview,
        Action? onClosedRestore = null)
    {
        if (_disposed || IsModalBusy || context.Count == 0 || context.CurrentItem is null)
            return false;

        if (_activeWindow is { } existing)
        {
            // 已有预览窗口正在显示同一项目时，双击只需激活现有窗口，不重复关闭或重建。
            if (initialMode == PreviewInitialMode.Preview &&
                existing.CurrentItemId == context.CurrentItem.Id)
            {
                existing.Activate();
                return true;
            }
            _ = ReplaceActiveAsync(existing, context, monitorWorkAreaPx, dpiScale, initialMode, onClosedRestore);
            return true;
        }

        var win = new QuickPreviewWindow(context, monitorWorkAreaPx, dpiScale, initialMode);
        _onClosedRestoreCallback = onClosedRestore;
        _activeWindow = win;
        win.ClosedCleanup += () => OnActiveWindowClosed(win);

        try
        {
            StateChanged?.Invoke(true);
            win.Show();
        }
        catch
        {
            try { win.CloseWithAnimationImmediate(); }
            finally { OnActiveWindowClosed(win); }
            throw;
        }
        Log.Info($"打开统一预览编辑中心 source={context.Source} mode={initialMode} count={context.Count} kind={context.CurrentItem.Kind}");
        return true;
    }

    private async Task ReplaceActiveAsync(
        QuickPreviewWindow existing,
        PreviewNavigationContext context,
        PixelRect monitorWorkAreaPx,
        double dpiScale,
        PreviewInitialMode initialMode,
        Action? onClosedRestore)
    {
        bool switched = await existing.ReplaceContextAsync(context, monitorWorkAreaPx, dpiScale, initialMode);
        if (switched && onClosedRestore is not null)
            _onClosedRestoreCallback = onClosedRestore;
    }

    /// <summary>经由统一未保存保护关闭当前窗口。</summary>
    public void Close()
    {
        if (_activeWindow is not null)
            _ = _activeWindow.RequestCloseAsync(LeaveReason.ServiceClose);
    }

    /// <summary>异步请求关闭当前窗口（如程序正常退出前检查未保存修改）。</summary>
    public Task<bool> RequestCloseAsync(LeaveReason reason = LeaveReason.ServiceClose)
    {
        if (_activeWindow is null) return Task.FromResult(true);
        return _activeWindow.RequestCloseAsync(reason);
    }

    private void CloseImmediateForDispose()
    {
        var win = _activeWindow;
        _activeWindow = null;
        if (win is not null)
        {
            try { win.CloseWithAnimationImmediate(); } catch { }
        }
    }

    /// <summary>通知预览服务某个项目已被移除（自动切到相邻项或安全关闭）。</summary>
    public void NotifyItemRemoved(Guid id) => _activeWindow?.NotifyItemRemoved(id);

    /// <summary>通知预览服务某便笺/图片内容已更新。</summary>
    public void NotifyItemUpdated(PreviewItem updated) => _activeWindow?.NotifyItemUpdated(updated);

    private void OnActiveWindowClosed(QuickPreviewWindow closedWindow)
    {
        if (!ReferenceEquals(_activeWindow, closedWindow)) return;
        _activeWindow = null;

        _lastClosedTick = Environment.TickCount64;

        var restore = _onClosedRestoreCallback;
        _onClosedRestoreCallback = null;
        try { restore?.Invoke(); } catch { }

        StateChanged?.Invoke(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseImmediateForDispose();
    }
}
