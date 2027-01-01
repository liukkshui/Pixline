using System.Drawing;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Threading;
using Sillshot.Diagnostics;
using Sillshot.Interop;

namespace Sillshot.Tray;

public sealed class TrayIcon : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private Icon _ownedIcon;
    private bool _lightInk = IconFactory.UseLightInk();

    public event Action? CaptureRequested;
    public event Action? ScrollRequested, EditedRequested;
    public Func<string>? ScrollKey { get; set; }
    public event Action? ToggleLineRequested;
    public event Action? UndoRequested;
    public event Action? QuitRequested;

    /// <summary>菜单弹出时现问一次：撤销项能不能点以 store 的真实状态为准。</summary>
    public Func<bool>? CanUndo { get; set; }

    /// <summary>
    /// 「截图」/「显示/隐藏」的菜单文案默认带缺省快捷键；设置窗改了热键后由 App 注入当前
    /// 文本，让菜单提示与实际组合一致（不做完整订阅，够用即止）。
    /// </summary>
    public string? CaptureMenuText { get; set; }
    public string? ToggleLineMenuText { get; set; }

    private TrayMenuWindow? _activeMenu;
    private HwndSource? _taskbarSink;
    private readonly uint _taskbarCreatedMsg;
    private DispatcherTimer? _retryTimer;
    private int _retryIndex;
    private static readonly int[] RetryDelaysSeconds = { 2, 5, 10 };

    public TrayIcon()
    {
        _ownedIcon = IconFactory.CreateTrayIcon();
        _icon = new NotifyIcon
        {
            Icon = _ownedIcon,
            Text = "轻幕 Pixline",
            Visible = false,
            ContextMenuStrip = null,
        };
        _icon.MouseUp += OnTrayMouseUp;

        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        try
        {
            _taskbarSink = new HwndSource(new HwndSourceParameters("PixlineTaskbarSink")
            {
                Width = 1,
                Height = 1,
                WindowStyle = 0,
            });
            _taskbarSink.AddHook(OnTaskbarMessage);
        }
        catch (Exception ex)
        {
            Log.Error("创建 TaskbarCreated 监听窗口失败", ex);
        }
    }

    private IntPtr OnTaskbarMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is 0x001A or 0x031A || (uint)msg == _taskbarCreatedMsg)
        {
            var light = IconFactory.UseLightInk();
            if (light != _lightInk)
            {
                try
                {
                    var next = IconFactory.CreateTrayIcon();
                    _icon.Icon = next;
                    _iconHandle = next.Handle;
                    _ownedIcon.Dispose();
                    _ownedIcon = next;
                    _lightInk = light;
                }
                catch (Exception ex) { Log.Error("更新托盘标志失败", ex); }
            }
        }
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _retryTimer?.Stop();
            _retryIndex = 0;
            Log.Info("检测到 TaskbarCreated（任务栏启动/重启），重新挂载托盘图标");
            RefreshTrayIcon();
        }
        return IntPtr.Zero;
    }

    internal void CheckAfterResume()
    {
        _retryIndex = 0;
        if (!_icon.Visible || _iconHandle == IntPtr.Zero) RefreshTrayIcon();
        else DiagnoseIfInvisible();
    }

    private void RefreshTrayIcon()
    {
        try
        {
            _icon.Visible = false;
            _icon.Visible = true;
            _iconHandle = _icon.Icon?.Handle ?? IntPtr.Zero;
            DiagnoseIfInvisible();
        }
        catch (Exception ex)
        {
            Log.Error("重新挂载托盘图标失败", ex);
        }
    }

    private void ScheduleRetryIfNeeded(string? detail)
    {
        var taskbarMissing = detail is not null && detail.Contains("Shell_TrayWnd=0x0", StringComparison.OrdinalIgnoreCase);
        if (!taskbarMissing && _iconHandle != IntPtr.Zero) return;
        if (_retryIndex >= RetryDelaysSeconds.Length) return;

        var delay = RetryDelaysSeconds[_retryIndex++];
        _retryTimer?.Stop();
        _retryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
        _retryTimer.Tick += (_, _) =>
        {
            _retryTimer?.Stop();
            Log.Info($"开机托盘重试（第 {_retryIndex} 次，延迟 {delay}s）");
            RefreshTrayIcon();
            if (NativeTrayProbe.TryDescribe(out var d))
                ScheduleRetryIfNeeded(d);
        };
        _retryTimer.Start();
    }

    private void OnTrayMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            ToggleLineRequested?.Invoke();
            return;
        }

        if (e.Button != MouseButtons.Right) return;

        var app = System.Windows.Application.Current;
        if (app is null) return;

        var pos = Cursor.Position;
        app.Dispatcher.BeginInvoke(() => ShowModernMenu(pos.X, pos.Y));
    }

    private void ShowModernMenu(int cursorX, int cursorY)
    {
        _activeMenu?.Dismiss();
        _activeMenu = null;

        var (captureLabel, captureKey) = SplitLabelAndShortcut(CaptureMenuText, "截图", "Alt+Z");
        var (toggleLabel, toggleKey) = SplitLabelAndShortcut(ToggleLineMenuText, "显示 / 隐藏晾衣绳", "Ctrl+Alt+T");
        var scrollKey = ScrollKey?.Invoke() ?? "";
        var canUndo = CanUndo?.Invoke() == true;

        var groups = new List<TrayMenuEntry[]>
        {
            new[]
            {
                new TrayMenuEntry(captureLabel, captureKey, "M3 8V5Q3 3 5 3H8 M16 3H19Q21 3 21 5V8 M21 16V19Q21 21 19 21H16 M8 21H5Q3 21 3 19V16 M8 12H16 M12 8V16", () => CaptureRequested?.Invoke()),
                new TrayMenuEntry(toggleLabel, toggleKey, "M2 5Q12 9 22 5 M5 6.3L3.7 16.3L10 17.1L11.2 7 M14 7L15.2 18.4L21 17.7L19.8 5.9", () => ToggleLineRequested?.Invoke()),
                new TrayMenuEntry("长截图", scrollKey, "M8 2H16Q19 2 19 5V19Q19 22 16 22H8Q5 22 5 19V5Q5 2 8 2Z M9 6H15 M12 10V18 M9 15L12 18L15 15", () => ScrollRequested?.Invoke()),
                new TrayMenuEntry("撤销移除", "", "M8 4L3 9L8 14 M3 9H15A5 5 0 0 1 15 19H10", () => UndoRequested?.Invoke(), Enabled: canUndo),
            },
            new[]
            {
                new TrayMenuEntry("历史记录", "", "M3 4V9H8 M3.4 9A9 9 0 1 1 3.6 15.5 M12 7.5V12L15.5 14", () => OpenHome?.Invoke()),
                new TrayMenuEntry("已编辑照片", "", "M19 14V18Q19 21 16 21H6Q3 21 3 18V8Q3 5 6 5H10 M9 15L10 11L18 3Q19.3 1.7 20.7 3.1L21 3.4Q22.4 4.8 21 6.2L13 14Z M16.5 4.5L19.5 7.5", () => EditedRequested?.Invoke()),
                new TrayMenuEntry("设置", "", "M3 7H7 M13 7H21 M3 17H11 M17 17H21 M7 7A3 3 0 1 0 13 7A3 3 0 1 0 7 7 M11 17A3 3 0 1 0 17 17A3 3 0 1 0 11 17", () => OpenSettings?.Invoke()),
            },
            new[]
            {
                new TrayMenuEntry("退出", "", "M12 2V11 M6.4 5.5A8.5 8.5 0 1 0 17.6 5.5", () => QuitRequested?.Invoke(), IsDanger: true),
            },
        };

        var menu = new TrayMenuWindow(cursorX, cursorY, groups);
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeMenu, menu)) _activeMenu = null;
        };
        _activeMenu = menu;
        menu.Show();
    }

    private static (string Label, string Shortcut) SplitLabelAndShortcut(string? raw, string defaultLabel, string defaultKey)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (defaultLabel, defaultKey);
        var trimmed = raw.Trim();
        var sep = trimmed.IndexOf("  ", StringComparison.Ordinal);
        if (sep > 0)
        {
            var left = trimmed[..sep].Trim();
            var right = trimmed[(sep + 2)..].Trim();
            if (left.Length > 0) return (left, right);
        }
        return (trimmed, "");
    }

    /// <summary>
    /// 让图标出现在通知区域。
    ///
    /// <c>NotifyIcon.Visible = true</c> 内部走 <c>Shell_NotifyIcon(NIM_ADD)</c>，而 WinForms
    /// **把返回值吞掉**：注册失败（例如当前会话没有可用的通知区域、explorer 重建中、
    /// 图标尺寸非法）时既不抛异常也不返回 false，只是"什么都没发生"。
    /// 所以这里用托盘图标最常见的探针——回读 Icon 句柄与 Visible 状态——并在失败时记日志，
    /// 让"托盘不显示"从玄学变成有据可查。
    /// </summary>
    public void Show()
    {
        try
        {
            _icon.Visible = true;
            _iconHandle = _icon.Icon?.Handle ?? IntPtr.Zero;

            DiagnoseIfInvisible();
        }
        catch (Exception ex)
        {
            // 连 Visible=true 都抛，说明构造阶段就有问题（句柄创建失败等）。
            Log.Error("托盘 Show() 抛异常", ex);
        }
    }

    /// <summary>已提交给 Shell 的图标句柄；为 0 表示当前没有有效图标。</summary>
    private IntPtr _iconHandle;

    /// <summary>
    /// 托盘不可见时的诊断。只在日志里留下判断依据，不改变行为。
    ///
    /// 会记录三件能在本机直接验证的事实：
    /// 1. 通知区域窗口是否还在（explorer 重启期间它是 0）；
    /// 2. 托盘里已注册的图标数（我们有没有可能被折叠）；
    /// 3. 图标句柄是否有效（Handle 为 0 说明 IconFactory 产出的 Icon 有问题）。
    /// </summary>
    private void DiagnoseIfInvisible()
    {
        if (NativeTrayProbe.TryDescribe(out var detail))
        {
            Log.Info($"托盘状态：{detail}");
            ScheduleRetryIfNeeded(detail);
        }
        else
        {
            Log.Info("托盘状态：探测失败（不影响运行）");
            ScheduleRetryIfNeeded(null);
        }

        if (_iconHandle == IntPtr.Zero)
        {
            Log.Error("托盘图标句柄无效（IconFactory 产出的 Icon 为空），托盘不会显示");
        }
    }

    public Action? OpenSettings { get; set; }

    /// <summary>打开首页（v1.0）。首页被收起到托盘后，靠这条菜单回去。</summary>
    public Action? OpenHome { get; set; }

    private static Icon LoadIcon() => IconFactory.CreateTrayIcon();

    public void ShowBalloon(string title, string text, int timeoutMs = 4000)
    {
        try
        {
            if (!_icon.Visible) return;
            _icon.ShowBalloonTip(timeoutMs, title, text, ToolTipIcon.Info);
        }
        catch { /* 系统禁用气泡或托盘未就绪时静默忽略 */ }
    }

    public void Dispose()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
        if (_taskbarSink is not null)
        {
            _taskbarSink.RemoveHook(OnTaskbarMessage);
            _taskbarSink.Dispose();
            _taskbarSink = null;
        }
        _activeMenu?.Dismiss();
        _activeMenu = null;
        _icon.MouseUp -= OnTrayMouseUp;
        _icon.Visible = false;
        _icon.Dispose();
        _ownedIcon.Dispose();
    }
}
