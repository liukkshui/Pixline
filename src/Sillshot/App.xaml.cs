using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Sillshot.Capture;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Hotkey;
using Sillshot.Interop;
using Sillshot.Line;
using Sillshot.Screens;
using Sillshot.Services;
using Sillshot.Tray;
using Sillshot.UI;

namespace Sillshot;

public partial class App : Application
{
    private Mutex? _mutex;
    private TrayIcon? _tray;
    private HotkeyService? _hotkeys;
    private ScrollCapture.ScrollCaptureRunner? _scrollRunner;
    private ShotStore? _store;
    private ScreenManager? _screens;
    private FullScreenWatcher? _fullScreen;
    private SessionWatcher? _session;
    private ClipboardWatcher? _clipboardWatcher;
    private System.Timers.Timer? _clearTimer;

    /// <summary>历史记录（v1.0）：只放原图与文字，纯内存，不跨重启。</summary>
    private HistoryStore? _history;

    /// <summary>已编辑照片（v1.0）：只放编辑成品，纯内存，不跨重启。</summary>
    private EditedStore? _editedStore;

    /// <summary>首页窗口（v1.0）。为空表示还没打开或已被用户关掉。</summary>
    private UI.HomeWindow? _home;

    /// <summary>全局滚轮钩子（只拦截绳带区域内的滚轮）。</summary>
    private Sillshot.Line.WheelHook? _wheelHook;

    /// <summary>这次滚轮命中的条子（WheelHitTest 里顺手记下，WheelTurned 直接用）。</summary>
    private Sillshot.Line.LineWindow? _wheelTarget;
    private bool _capturing;
    private bool _debugRebuild;
    private bool _debugFullScreen;

    /// <summary>
    /// 由开机自启的 Run 项带来的 <c>--minimized</c>：正常启动、托盘出现，但条子不自动展开。
    /// 现有启动流程本来就不展开（只有热区悬停/热键/截图落库才 SlideIn），这个标志只用来
    /// 在日志里区分「用户手动启动」与「开机自启」，并在未来往启动路径加自动展开时兜底。
    /// </summary>
    private bool _launchMinimized;
    private AppSettings _settings = new();
    private string _settingsPath = SettingsStore.GetDefaultPath();

    private void OnFullScreenChanged(bool hidden)
    {
        if (_screens is null) return;
        _screens.SetHotspotsEnabled(!hidden);
        if (hidden)
            foreach (var line in _screens.Lines) line.SlideOut();
    }

    private void OnSessionLocked()
    {
        // SystemEvents.SessionSwitch 在自己的线程上触发：所有 WPF/Dispatcher 操作必须
        // 回 UI 线程执行，否则跨线程访问 DispatcherTimer/Canvas/Window 会抛异常。
        Dispatcher.InvokeAsync(() =>
        {
            if (_screens is null) return;
            _screens.SetHotspotsEnabled(false);
            foreach (var line in _screens.Lines) line.SlideOut();
        });
    }

    private void OnSessionUnlocked()
    {
        // 同上：SystemEvents 线程上只能查 IsFullScreenNow()（纯 P/Invoke），UI 操作仍要 marshal。
        var fullScreen = FullScreenWatcher.IsFullScreenNow();
        Dispatcher.InvokeAsync(() => _screens?.SetHotspotsEnabled(!fullScreen));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 只读诊断/自检，必须在单实例互斥之前：主实例在跑也该能独立执行，不弹“已经在运行”。
        if (e.Args.Any(a => string.Equals(a, "--screens", StringComparison.OrdinalIgnoreCase)))
        {
            ScreensDiagnostic.Run();
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            var code = Sillshot.Diagnostics.SelfTest.Run();
            Shutdown(code);
            return;
        }

        // v1.2.5 叠放组命中/布局自检：不点鼠标也能判定"牌面是否可命中"。
        if (e.Args.Any(a => string.Equals(a, "--diag-stack", StringComparison.OrdinalIgnoreCase)))
        {
            var code = Sillshot.Diagnostics.StackDiag.Run();
            Shutdown(code);
            return;
        }

        // v1.2.7 界面自检：令牌/隐式样式/滑块接入/spring/玻璃/首页/提示页一次跑完。
        if (e.Args.Any(a => string.Equals(a, "--diag-ui", StringComparison.OrdinalIgnoreCase)))
        {
            var code = Sillshot.Diagnostics.UiDiag.Run();
            Shutdown(code);
            return;
        }

        _debugRebuild = e.Args.Any(a => string.Equals(a, "--debug-rebuild", StringComparison.OrdinalIgnoreCase));
        _debugFullScreen = e.Args.Any(a => string.Equals(a, "--debug-fullscreen", StringComparison.OrdinalIgnoreCase));

        // 开机自启的 Run 项带 --minimized：只起托盘，条子不自动展开。现有启动流程本来就不展开
        // （ScreenManager 建线后不 Show，只有热区悬停 / 热键 / 截图落库才 SlideIn），所以这里只需
        // 记下标志用于日志，并在末尾的自动展开（若有）之前判断。
        _launchMinimized = e.Args.Any(a =>
            string.Equals(a, Sillshot.Startup.AutoStart.MinimizedArg, StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, @"Local\Sillshot.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show("窗拍已经在运行了。", "Sillshot", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("未捕获异常", args.Exception);
            args.Handled = true;   // 保持托盘存活
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                Log.Error($"后台线程未捕获异常（terminating={args.IsTerminating}）", ex);
            else
                Log.Info($"后台线程未捕获非异常对象（terminating={args.IsTerminating}）：{args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("未观察的后台 Task 异常", args.Exception);
            args.SetObserved();
        };

        _settings = SettingsStore.Load(_settingsPath);

        // 自启项可能还指着升级前的旧目录（跑老版本 = 用户以为补丁没生效），启动时就地校正。
        Sillshot.Startup.AutoStart.SyncIfEnabled();

        // 启动埋点（v0.5.0 诊断）：托盘/拖放这类 Shell 交互出问题时，日志里必须有
        // "程序起来了、走到哪一步了"的痕迹，否则只能靠猜。这几行是排障基线，不要删。
        Log.Info($"===== 启动 v{typeof(App).Assembly.GetName().Version} pid={Environment.ProcessId} =====");
        Log.Info($"工作集基线 64位进程={Environment.Is64BitProcess} 会话={System.Diagnostics.Process.GetCurrentProcess().SessionId}");

        _tray = new TrayIcon();
        Log.Info($"托盘对象已构造 CanUndo 回调={(_tray.CanUndo is not null)}");
        // 菜单快捷键提示按当前设置拼，而不是硬编码默认组合（不做完整订阅，够用即止）。
        _tray.CaptureMenuText = $"截图  {_settings.HotkeyCapture}";
        _tray.ToggleLineMenuText = $"显示/隐藏  {_settings.HotkeyToggleLine}";
        _tray.CaptureRequested += () => Dispatcher.InvokeAsync(StartCapture);
        _tray.QuitRequested += () => { _home?.ForceQuit(); Shutdown(); };
        // v1.1：托盘「设置…」不再弹独立小窗，直接打开首页并切到设置页。
        // 全程序只有 SettingsPanel 这一份设置实现，避免两套界面各存一份逻辑。
        _tray.OpenSettings = () => Dispatcher.InvokeAsync(ShowSettingsPage);

        // v1.0：托盘里加「打开首页」——首页是主界面，但用户可能关掉了它
        // （收起到托盘），需要一条回去的路。
        _tray.OpenHome = () => Dispatcher.InvokeAsync(ShowHomeWindow);

        // 队列上限 / 清理时限即时生效：直接写进 store（改小当场淘汰、改 ttl 当场清超龄）。
        var store = new ShotStore(
            maxShots: CloseActionValue.ClampCapacity(_settings.LineCapacity),
            ttl: TimeSpan.FromMinutes(_settings.TtlMinutes),
            memoryBudgetBytes: 256L * 1024 * 1024,
            clock: new SystemClock());
        _store = store;

        // v1.0：首页用的两份内存清单。与绳子独立——历史记录记「发生过什么」，
        // 已编辑照片记「改出来什么」，两者都不参与绳子的容量淘汰。
        _history = new HistoryStore();
        _editedStore = new EditedStore();

        // v1.0：编辑完成的成品进「已编辑照片」。
        // 用静态事件挂一次即可覆盖所有屏幕重建后新建的相框。
        Sillshot.Line.PegView.EditedSink += image => _editedStore?.Add(image);
        Sillshot.Line.PegView.OverwriteOnEdit = _settings.OverwriteOnEdit;
        // 复制文本到别处 → 自动挂一张便笺上绳；每 400ms 轮询剪贴板序列号。
        _clipboardWatcher = new ClipboardWatcher(store);
        WireClipboardAutoShow(_clipboardWatcher);
        _clipboardWatcher.Start();
        // 临时 PNG 只在拖出/打开截图时生成；启动清一次 24h 前的，别让缓存无限长。
        ShotDragService.CleanCache();
        StartClearTimer();

        // 每块屏一条线 + 一个顶边热区；屏幕/缩放变化由它防抖重建。
        // 相框/便笺的渲染选项（高度上限、字体字号粗细倾斜）在这里从设置构造一次，
        // 之后每条线共用；改这些设置走 SetPegOptions + 强制重建。
        var pegOptions = BuildPegOptions(_settings);
        var screens = new ScreenManager(store, _settings.WriteTempFiles, _settings.LineColorMode, _settings.VisibleCount, pegOptions);
        _screens = screens;
        screens.LineRequested += line => line.SlideIn();
        screens.ScreensChanged += () =>
            Log.Info($"显示器布局已更新：{screens.Lines.Count} 条线 / {screens.HotspotCount} 个热区");

        // 全局滚轮钩子：条子是 WS_EX_NOACTIVATE，收不到 WM_MOUSEWHEEL（系统发给前台窗口），
        // 只能靠低级钩子截获。只有光标落在某条绳子的绳带内时才会被吞掉并转成横向滚动，
        // 其他位置一律放行，不影响任何程序。
        _wheelHook = new Sillshot.Line.WheelHook();
        _wheelHook.WheelHitTest = (x, y) =>
        {
            foreach (var line in screens.Lines)
            {
                if (line.HitTestWheel(x, y))
                {
                    _wheelTarget = line;
                    return true;
                }
            }
            _wheelTarget = null;
            return false;
        };
        _wheelHook.WheelTurned = delta => _wheelTarget?.TurnWheel(delta);

        _tray.ToggleLineRequested += TogglePrimaryLine;
        _tray.CanUndo = () => store.CanUndo;
        _tray.UndoRequested += () =>
        {
            var restored = store.Undo();
            Log.Info(restored ? "托盘撤销成功：恢复一张截图" : "托盘撤销未生效");
            if (restored) screens.PrimaryLine?.SlideIn();
        };
        _tray.Show();
        // Show() 只是把 NotifyIcon.Visible 设 true，真正的 Shell_NotifyIcon 注册在里面。
        // 这一步失败不会抛异常（WinForms 会吞），所以必须记一笔，否则托盘不显示时无从判断。
        Log.Info("托盘 Show() 已调用（若此后任务栏仍无图标，说明 Shell_NotifyIcon 注册被系统拒绝）");

        _hotkeys = new HotkeyService();
        _hotkeys.Pressed += id =>
        {
            Log.Info($"hotkey {id}");
            // 不要在 WndProc 里直接开 ShowDialog 的嵌套消息泵：等钩子返回后再跑。
            if (id == 1) Dispatcher.InvokeAsync(StartCapture);
            else if (id == 2) Dispatcher.InvokeAsync(TogglePrimaryLine);
            // 长截图是异步流程（覆盖层开着就返回），和截图共用 _capturing 重入闸。
            else if (id == 5) Dispatcher.InvokeAsync(StartScrollCapture);
            else if (id == 3 && _debugRebuild) Dispatcher.InvokeAsync(() => screens.Rebuild(force: true));
            else if (id == 4 && _debugFullScreen) Dispatcher.InvokeAsync(() => _fullScreen?.Force(!_fullScreen.IsFullScreen));
        };
        if (!_hotkeys.Register(1, _settings.HotkeyCapture)) Log.Error("截图热键被占用");
        if (!_hotkeys.Register(2, _settings.HotkeyToggleLine)) Log.Error("切换热键被占用");
        if (!_hotkeys.Register(5, _settings.HotkeyScrollCapture)) Log.Error("长截图热键被占用");
        if (_debugRebuild)
        {
            // Ctrl+Alt+R 在本机被别的进程占用（注册错误码 1409），调试重建换用 F10。
            if (_hotkeys.Register(3, "Ctrl+Alt+F10")) Log.Info("调试重建热键已注册：Ctrl+Alt+F10");
            else Log.Error("调试重建热键被占用：Ctrl+Alt+F10");
        }

        // 全屏/演示模式检测 + 会话锁屏监听：切走时把条子收起来、热区藏掉。
        _fullScreen = new FullScreenWatcher();
        _fullScreen.Changed += OnFullScreenChanged;
        _session = new SessionWatcher();
        _session.Locked += OnSessionLocked;
        _session.Unlocked += OnSessionUnlocked;

        if (_debugFullScreen)
        {
            // 生产轮询未必能触发（最大化窗口不是 D3D/演示模式），用 Ctrl+Alt+F8 手动翻转。
            if (_hotkeys.Register(4, "Ctrl+Alt+F8")) Log.Info("调试全屏热键已注册：Ctrl+Alt+F8");
            else Log.Error("调试全屏热键被占用：Ctrl+Alt+F8");
        }

        // --minimized 的语义是"启动了但不自动展开条子"。现有启动路径本就没有展开动作
        // （ScreenManager 只建线不 Show，展开由热区悬停 / 热键 / 截图落库触发），所以这里
        // 无需额外判断；记进日志，方便从 %LOCALAPPDATA%\Sillshot\logs 核对自启是否走到了这条分支。
        Log.Info(_launchMinimized ? "Sillshot started (--minimized)" : "Sillshot started");

        // v1.0：启动时清空所有图文。
        //
        // 用户明确要求「关机重启时清空所有图文」——历史记录、已编辑照片、绳子上的
        // 全部不跨进程存活。三个 store 都是纯内存结构（没有序列化代码），
        // 所以这里清一次就够，不需要处理磁盘残留。
        ClearAllContentOnStartup();

        // v1.0：启动后直接打开首页（用户选择「启动时直接开首页」）。
        // --minimized 时不开，保持"静默自启"的原有语义。
        if (!_launchMinimized)
        {
            ShowHomeWindow();
        }
    }

    /// <summary>
    /// 清空历史记录、已编辑照片、绳子上的全部图文（v1.0）。
    ///
    /// 三个 store 都是纯内存结构，理论上一启动就是空的；
    /// 这里显式清一次是为了防住两种边角：
    /// 1) 将来若有人给它们加了持久化，这条清理会自动兜住；
    /// 2) 进程内「重启」类操作（比如将来的重新加载设置）走同一条路径时行为一致。
    /// </summary>
    private void ClearAllContentOnStartup()
    {
        try
        {
            _store?.RemoveAll();
            _history?.Clear();
            _editedStore?.Clear();
            Log.Info("启动清理：历史记录 / 已编辑照片 / 绳子上的图文已清空");
        }
        catch (Exception ex)
        {
            Log.Error("启动清理失败", ex);
        }
    }

    /// <summary>
    /// 打开首页（v1.0）。已打开则只是前置，不重复创建。
    /// </summary>
    private void ShowHomeWindow()
    {
        if (_home is not null)
        {
            if (!_home.IsVisible) _home.Show();
            if (_home.WindowState == WindowState.Minimized) _home.WindowState = WindowState.Normal;
            _home.Activate();
            return;
        }

        try
        {
            _home = new UI.HomeWindow(
                _settings,
                _history!,
                _editedStore!,
                ApplySettings,
                ProbeHotkeyAvailable,
                SuspendHotkeys,
                next =>
                {
                    // 首页保存设置后：落盘 + 就地应用（复用与旧设置窗同一条路径）
                    SettingsStore.Save(next, _settingsPath);
                    _settings = next;
                });

            _home.Closed += (_, _) => _home = null;
            _home.Show();
            Log.Info("首页已打开");
        }
        catch (Exception ex)
        {
            Log.Error("打开首页失败", ex);
        }
    }

    /// <summary>
    /// 打开首页并切到「设置」页（v1.1）。托盘右键的「设置…」直接调这里，
    /// 取代原来的独立设置小窗——设置界面全程序只有首页这一份。
    /// </summary>
    private void ShowSettingsPage()
    {
        ShowHomeWindow();
        // 新建与复用两条路都要切页：ShowHomeWindow 内部可能刚构造出窗口，
        // 也可能只是把已有窗口前置，所以切页放在它之后统一做。
        _home?.ShowSettingsPage();
    }

    /// <summary>
    /// 应用设置窗「保存」出的一套新设置：先试绑新热键（同一个 HotkeyService 实例原位更新，
    /// 已存在 id 会先注销旧绑定），全绑成功才落盘并就地应用队列上限/清理时限；
    /// 任一热键被占则回滚到旧热键并返回 false，让设置窗弹提示。
    /// </summary>
    private bool ApplySettings(AppSettings next)
    {
        if (_hotkeys is null) return false;
        if (_hotkeys.Register(1, next.HotkeyCapture) &&
            _hotkeys.Register(2, next.HotkeyToggleLine) &&
            _hotkeys.Register(5, next.HotkeyScrollCapture))
        {
            ApplyRuntimeConfig(next);
            _settings = next;
            // 清除间隔可能变了：按新值重启计时器（StartClearTimer 对 0=禁用会直接移除）。
            StartClearTimer();
            // 菜单快捷键提示随设置变（下次弹出时生效）。
            if (_tray is not null)
            {
                _tray.CaptureMenuText = $"截图  {next.HotkeyCapture}";
                _tray.ToggleLineMenuText = $"显示/隐藏  {next.HotkeyToggleLine}";
            }
            return true;
        }

        // 回滚到旧热键，保证旧的组合仍然生效。
        _hotkeys.Register(1, _settings.HotkeyCapture);
        _hotkeys.Register(2, _settings.HotkeyToggleLine);
        _hotkeys.Register(5, _settings.HotkeyScrollCapture);
        return false;
    }

    /// <summary>
    /// 设置窗嗅探时用：这条组合现在能不能被分配（也就是有没有被**别的**程序占着）。
    /// 解析失败直接判不可用；解析成功交给 HotkeyService 试注册（临时 id 99，成功即释放）。
    ///
    /// 调用前提是 <see cref="SuspendHotkeys"/> 已经把本进程的热键挂起了，
    /// 否则用户按到自己现有的组合会被误判成「已被别人占用」。
    /// </summary>
    private bool ProbeHotkeyAvailable(string gesture)
    {
        if (_hotkeys is null) return false;
        if (!HotkeyGesture.TryParse(gesture, out var mods, out var vk)) return false;
        return _hotkeys.ProbeAvailable(mods, vk);
    }

    /// <summary>
    /// 设置窗嗅探时用：挂起本进程所有全局热键，返回的委托负责原样恢复。
    /// 挂起期间按 Ctrl+Alt+S 这类组合不会再触发截图/切换；恢复时按当前设置重新绑，
    /// 而不是直接恢复被挂起的那一套 —— 嗅探过程不会改设置，两者等价，但重绑更省状态。
    /// </summary>
    private Action SuspendHotkeys()
    {
        if (_hotkeys is null) return () => { };
        _hotkeys.UnregisterAll();
        return () =>
        {
            if (_hotkeys is null) return;
            if (!_hotkeys.Register(1, _settings.HotkeyCapture)) Log.Error("恢复截图热键失败");
            if (!_hotkeys.Register(2, _settings.HotkeyToggleLine)) Log.Error("恢复切换热键失败");
            // UnregisterAll 把 5 号也注销了：不重绑的话，开过一次设置窗长截图热键就永久失效。
            if (!_hotkeys.Register(5, _settings.HotkeyScrollCapture)) Log.Error("恢复长截图热键失败");
        };
    }

    /// <summary>
    /// 从设置构造相框渲染选项。字体族要用本机**已装**的字体列表回退，
    /// 否则设置里填了个不存在的字体名会渲染成方框。
    /// </summary>
    private static PegOptions BuildPegOptions(AppSettings settings) =>
        PegOptions.FromSettings(settings, FontCatalog.Installed());

    /// <summary>队列上限 / 清理时限即时生效：直接写进 store，不重启就淘汰或扩容。</summary>
    private void ApplyRuntimeConfig(AppSettings next)
    {
        if (_store is null) return;

        // v1.0：上限改用 LineCapacity（1~30）。MaxShots 是它的兼容别名，
        // 两者由设置面板写成同一个值，这里读 LineCapacity 即可。
        var capacity = CloseActionValue.ClampCapacity(next.LineCapacity);
        if (_store.MaxShots != capacity) _store.MaxShots = capacity;
        var ttl = TimeSpan.FromMinutes(next.TtlMinutes);
        if (_store.Ttl != ttl) _store.Ttl = ttl;

        // 配色模式是 LineWindow 的 init-only 属性，改不了只能重建；只在真的变了才折腾。
        var colorChanged =
            LineColorModeValue.Normalize(_settings.LineColorMode) != LineColorModeValue.Normalize(next.LineColorMode);
        if (colorChanged) _screens?.SetLineColorMode(next.LineColorMode);

        // 「每屏显示数」即时生效，不重建：直接把新窗口推进到每条线。
        if (_settings.VisibleCount != next.VisibleCount)
        {
            _screens?.SetVisibleCount(next.VisibleCount);
        }

        // 相框高度上限 / 便笺字体字号：值在 PegView 构造时算进尺寸，只能重建窗口才生效。
        // 先把新选项换进去，最后**统一**重建一次：配色模式和便笺样式同时改时，
        // 各建一次会让条子拆装两遍、肉眼看到闪一下。任一项变了就重建，两项都变也只建一次。
        var pegChanged = PegOptionsChanged(_settings, next);
        if (pegChanged) _screens?.SetPegOptions(BuildPegOptions(next));
        if (colorChanged || pegChanged) _screens?.Rebuild(force: true);

        // v1.0 新增开关：都是"下一次操作时才用"的值，改完立刻生效，不需要重建任何窗口。
        //   TextToLine      → 剪贴板监听器是否把文字挂上绳子
        //   OverwriteOnEdit → 相框编辑后是原地替换还是另起一格
        // CopyAfterCapture 每次截图时现读 _settings，无需同步。
        if (_clipboardWatcher is not null)
        {
            _clipboardWatcher.HangTextToLine = next.TextToLine;
            // v1.2.6：照片上绳开关。关掉后外部复制的图不再上绳（已挂上的不动）。
            _clipboardWatcher.HangImageToLine = next.ImageToLine;
        }
        Sillshot.Line.PegView.OverwriteOnEdit = next.OverwriteOnEdit;
    }

    /// <summary>相框/便笺渲染相关设置是否变了（决定要不要重建条子）。</summary>
    private static bool PegOptionsChanged(AppSettings before, AppSettings after) =>
        before.HeightLimitPercent != after.HeightLimitPercent ||
        before.NoteFontSize != after.NoteFontSize ||
        before.NoteBold != after.NoteBold ||
        before.NoteItalic != after.NoteItalic ||
        // 停留时间也是构造时快照进 LineWindow 的（_options.DwellMs），改了不重建就不生效。
        DwellTime.DwellMs(before.LineDwellSeconds) != DwellTime.DwellMs(after.LineDwellSeconds) ||
        StackExpandLimit.Clamp(before.StackExpandVisibleMax) != StackExpandLimit.Clamp(after.StackExpandVisibleMax) ||
        !string.Equals(before.NoteFontFamily, after.NoteFontFamily, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按 ClearHours 定时整条绳子（含钉住）全清。0=禁用；设了不等 0 就每秒重启。
    /// 用系统 Timer（后台线程）避免 UI 线程耗费；Elapsed 回 UI 线程上做 RemoveAll。
    /// </summary>
    private void StartClearTimer()
    {
        _clearTimer?.Dispose();
        _clearTimer = null;
        if (_settings.ClearHours <= 0) return;

        var hours = Math.Max(1, _settings.ClearHours);
        _clearTimer = new System.Timers.Timer(TimeSpan.FromHours(hours).TotalMilliseconds)
        {
            AutoReset = true,
        };
        _clearTimer.Elapsed += (_, _) =>
            Dispatcher.Invoke(() => { _store?.RemoveAll(); Log.Info("定时：清空晾衣绳"); });
        _clearTimer.Start();
    }

    /// <summary>热键 1 / 托盘「截图」：冻结整块虚拟屏，弹覆盖层让用户框选，拿到裁剪结果后挂到绳子上。</summary>
    private void StartCapture()
    {
        // 覆盖层自己有消息泵，热键在覆盖层开着时还能再触发一次，先把重入挡住。
        if (_capturing)
        {
            Log.Debug("截图进行中，忽略重复热键");
            return;
        }
        _capturing = true;
        // 冻结帧会把抓到的画面原样显示出来，所以抓之前必须先把自家的条子全部撤掉。
        var hidden = new List<LineWindow>();
        try
        {
            // 截图期间暂停屏幕重建并藏掉热区：覆盖层不能被热区压住，也不能被重建拆掉。
            _screens?.SuspendForCapture();

            if (_screens is not null)
            {
                foreach (var line in _screens.Lines)
                {
                    if (!line.IsVisible) continue;
                    hidden.Add(line);
                    line.Hide();
                }
            }

            if (hidden.Count > 0)
            {
                // Hide() 只改窗口可见性；等一轮 Render + 一次合成，否则冻结帧里会留下条子的残影。
                Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                NativeMethods.DwmFlush();
            }

            var (image, x, y) = ScreenCapture.CaptureVirtualScreen();
            // 虚拟屏中心所在显示器的缩放。单屏假设；混合 DPI 多屏由 Task 11 的按屏覆盖层接管。
            var scale = Dpi.ScaleAt(x + image.PixelWidth / 2, y + image.PixelHeight / 2);
            var overlay = new CaptureOverlay(image, x, y, scale);
            var shot = overlay.ShowDialogAndCapture();
            if (shot is null)
            {
                Log.Info("截图取消");
            }
            else
            {
                // v0.3.5：截图直接落库并挂到绳子上，**不再**自动进编辑器。
                // 想标注的图，到绳上右键 →「编辑标注…」再进编辑器。
                AcceptCapture(shot);
            }
        }
        catch (Exception ex)
        {
            Log.Error("截图失败", ex);
        }
        finally
        {
            // 先复位再恢复：截图期间攒下的重建会在 ResumeAfterCapture 里执行，旧窗口可能被关掉。
            _capturing = false;
            _screens?.ResumeAfterCapture();

            // 覆盖层关掉之后再把条子放回去（几块屏就放回几块）；重建关掉的旧窗口不能再 Show。
            foreach (var line in hidden)
            {
                if (line.IsClosed || line.IsVisible) continue;
                line.Show();
            }
        }
    }

    /// <summary>
    /// 长截图入口（v0.4.0）：框选 → 交给 ScrollCaptureRunner。
    ///
    /// 这是异步流程：Runner.Start 铺开覆盖层就返回，条子/热区的恢复必须挂在
    /// onShot / onCancel 两条出口上，**不能**在 finally 里立刻恢复
    /// （那样 Topmost 的条子会压在还开着的覆盖层上面）。
    /// </summary>
    private void StartScrollCapture()
    {
        if (_capturing) return;

        _capturing = true;
        var hidden = new List<LineWindow>();
        try
        {
            _screens?.SuspendForCapture();

            if (_screens is not null)
            {
                foreach (var line in _screens.Lines)
                {
                    if (!line.IsVisible) continue;
                    hidden.Add(line);
                    line.Hide();
                }
            }

            if (hidden.Count > 0)
            {
                Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                Interop.NativeMethods.DwmFlush();
            }

            var (image, x, y) = Capture.ScreenCapture.CaptureVirtualScreen();
            var scale = Interop.Dpi.ScaleAt(x + image.PixelWidth / 2, y + image.PixelHeight / 2);

            var overlay = new Capture.CaptureOverlay(image, x, y, scale);
            var rectPx = overlay.ShowDialogAndSelect();
            if (rectPx is null)
            {
                Log.Info("长截图取消（未框选）");
                RestoreAfterScrollCapture(hidden);
                return;
            }

            var scale2 = Interop.Dpi.ScaleAt(
                rectPx.Value.X + rectPx.Value.Width / 2,
                rectPx.Value.Y + rectPx.Value.Height / 2);

            // 单屏校验：跨屏时缩放不一致，无法对齐。
            var midY = rectPx.Value.Y + rectPx.Value.Height / 2;
            var leftScale = Interop.Dpi.ScaleAt(rectPx.Value.X, midY);
            var rightScale = Interop.Dpi.ScaleAt(rectPx.Value.X + rectPx.Value.Width - 1, midY);
            if (Math.Abs(leftScale - rightScale) > 0.01)
            {
                Log.Error("长截图选区跨越了不同缩放的显示器");
                MessageBox.Show("长截图需要在单块屏幕内", "窗拍", MessageBoxButton.OK, MessageBoxImage.Warning);
                RestoreAfterScrollCapture(hidden);
                return;
            }

            _scrollRunner ??= new ScrollCapture.ScrollCaptureRunner();
            _scrollRunner.Start(
                rectPx.Value,
                scale2,
                shot =>
                {
                    AcceptCapture(shot);
                    RestoreAfterScrollCapture(hidden);
                },
                () => RestoreAfterScrollCapture(hidden));
        }
        catch (Exception ex)
        {
            Log.Error("长截图取选区失败", ex);
            RestoreAfterScrollCapture(hidden);
        }
    }

    /// <summary>长截图结束（出图或取消）后恢复条子与热区。幂等。</summary>
    private void RestoreAfterScrollCapture(List<LineWindow> hidden)
    {
        _capturing = false;
        _screens?.ResumeAfterCapture();
        foreach (var line in hidden)
        {
            if (!line.IsClosed) line.Show();
        }
        hidden.Clear();
    }

    /// <summary>
    /// 一张裁好的截图落库，并按「截图后自动弹出」开关决定要不要把条子弹出来。
    /// 注意两个事实：① 关掉开关只是不弹条子，图照样上绳；② Add 可能当场被挤掉
    /// （钉住的图占满上限/超预算），那时既不弹也不假装挂上了。
    /// </summary>
    private void AcceptCapture(System.Windows.Media.Imaging.BitmapSource shot)
    {
        Log.Info($"截图完成 {shot.PixelWidth}x{shot.PixelHeight}");

        // v1.0：进历史记录（只放原图，编辑成品另有 EditedStore）。
        // 放在入绳之前：即使这张图因为队列上限被当场淘汰，它也该留在历史里。
        _history?.AddImage(shot);

        var added = _store!.Add(shot);
        if (!_store.Shots.Contains(added))
        {
            Log.Error($"截图未入架：{shot.PixelWidth}x{shot.PixelHeight} 被上限/内存预算当场淘汰");
            return;
        }

        // v1.0：按设置自动把截图放进剪贴板（默认开，沿用截图工具惯例）
        if (_settings.CopyAfterCapture)
        {
            if (ClipboardService.TrySetImage(shot, out var copyError))
            {
                Log.Debug("截图已自动复制到剪贴板");
            }
            else
            {
                Log.Error($"截图自动复制失败：{copyError}");
            }
        }

        // 用户得看见新图落下来；但「截图后自动弹出」关掉时只上图、不弹条子。
        if (ShouldAutoShowOnScreenshot()) _screens?.PrimaryLine?.SlideIn();
    }

    /// <summary>
    /// 截图落库后要不要自动把条子弹出来。看 <see cref="AppSettings.AutoShowOnScreenshot"/>，
    /// 与「复制文本后」那个开关（<see cref="ShouldAutoShowOnCopy"/>）完全独立。
    /// </summary>
    private bool ShouldAutoShowOnScreenshot() => _settings.AutoShowOnScreenshot;

    /// <summary>
    /// 文本上绳后要不要自动把条子弹出来。看 <see cref="AppSettings.AutoShowOnCopy"/>。
    /// 关掉只是不弹条子，文本照样上绳（ClipboardWatcher 先入队再触发 TextHung）。
    /// </summary>
    private bool ShouldAutoShowOnCopy() => _settings.AutoShowOnCopy;

    /// <summary>
    /// 剪贴板 watcher 的接线：一段外部文本上绳后，按当前设置决定要不要弹条子。
    /// watcher 用 DispatcherTimer（在 UI 线程上 tick），这里仍走 InvokeAsync 兜底，
    /// 保证将来若 watcher 换到别的线程也不会跨线程碰窗口。
    /// </summary>
    private void WireClipboardAutoShow(ClipboardWatcher watcher)
    {
        // v1.0：文字被捕获就进历史记录（不管是否上绳）。
        // 用户要求：历史记录里要看得到复制过的文字；而「文字上绳」是另一个开关。
        watcher.TextCaptured += text => _history?.AddText(text);

        // v1.0：「文字上绳」开关在启动时同步一次，之后改设置也要跟着变（见 ApplySettings）。
        watcher.HangTextToLine = _settings.TextToLine;

        watcher.TextHung += () =>
        {
            if (!ShouldAutoShowOnCopy()) return;
            Dispatcher.InvokeAsync(() => _screens?.PrimaryLine?.SlideIn());
        };

        // v1.2.6：外部复制的照片也上绳。开关与「复制的照片也挂到绳子上」绑定，
        // 启动时同步一次，改设置后由 ApplySettings 再同步。
        watcher.HangImageToLine = _settings.ImageToLine;
        // 拉不拉出条子沿用「复制文本后自动弹出晾衣绳」——用户不需要记第二个开关。
        watcher.ImageHung += () =>
        {
            if (!ShouldAutoShowOnCopy()) return;
            Dispatcher.InvokeAsync(() => _screens?.PrimaryLine?.SlideIn());
        };
    }

    /// <summary>
    /// 只有主屏那条线响应“显示/隐藏”（托盘与 Ctrl+Alt+T 热键共用）；
    /// 其余屏靠自己的热区呼出。调用方需确保在 UI 线程上执行。
    /// </summary>
    private void TogglePrimaryLine()
    {
        if (_screens is null) return;
        var line = _screens.PrimaryLine;
        if (line is null) return;
        if (line.IsOpen) line.SlideOut();
        else line.SlideIn();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 停掉定时清除，避免退出途中再次触发。
        _clearTimer?.Dispose();
        _clearTimer = null;

        // 停掉剪贴板监听，避免退出途中回写再次上绳。
        _clipboardWatcher?.Dispose();
        _clipboardWatcher = null;

        // 关机/退出时整条绳子（含钉住）全清：隐私——离开即不留下任何截图。
        _store?.RemoveAll();

        // 停掉全局弹簧渲染循环与长截图全局键盘钩子。
        Sillshot.UI.Apple.SpringLoop.StopAll();
        _scrollRunner?.Dispose();
        _scrollRunner = null;

        // 卸载全局滚轮钩子：低级钩子必须显式释放，否则进程退出后系统里会留一个
        // 指向已卸载回调的钩子项（输入会变卡）。
        _wheelHook?.Dispose();
        _wheelHook = null;
        _wheelTarget = null;

        // 先退订静态事件（SystemEvents.SessionSwitch 持有强引用）：不解绑进程退出后仍被吊住。
        if (_session is not null)
        {
            _session.Locked -= OnSessionLocked;
            _session.Unlocked -= OnSessionUnlocked;
            _session.Dispose();
            _session = null;
        }
        if (_fullScreen is not null)
        {
            _fullScreen.Changed -= OnFullScreenChanged;
            _fullScreen.Dispose();
            _fullScreen = null;
        }

        _screens?.Dispose();
        _screens = null;
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
