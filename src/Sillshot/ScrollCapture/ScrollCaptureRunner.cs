namespace Sillshot.ScrollCapture;

using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using Sillshot.Core.ScrollCapture;
using Sillshot.Diagnostics;

/// <summary>Input stays on the dispatcher. Each session has one GDI reader and one ordered stitch writer.</summary>
public sealed class ScrollCaptureRunner : IDisposable
{
    private readonly ScrollOverlay _overlay = new();
    private readonly ScrollKeyboardHook _keyboard = new() { Enabled = false };
    private readonly ScrollCaptureOptions _options = new();
    private Session? _active;
    internal string DisplayMode { set => _overlay.DisplayMode = value; }
    private static string Topology() => Screens.ScreenManager.DescribeTopology(System.Windows.Forms.Screen.AllScreens);

    internal void CheckDisplays()
    {
        if (_active is not { } s || s.Mode == Mode.Finish || s.LayoutLost) return;
        s.NextDisplayCheck = Environment.TickCount64 + 250;
        try { if (s.TopologyKey == Topology()) return; }
        catch (Exception ex) { Log.Error("无法确认屏幕布局", ex); }
        InterruptSession(s);
    }

    private TaskCompletionSource<bool>? _desktopWait;
    internal void SuspendDesktop()
    {
        _desktopWait ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_active is { LayoutLost: false } s && s.Mode != Mode.Finish) InterruptSession(s);
    }

    internal void ResumeDesktop()
    {
        var wait = _desktopWait;
        _desktopWait = null;
        wait?.TrySetResult(true);
    }

    private void InterruptSession(Session s)
    {
        s.LayoutLost = true;
        Change(s, Mode.Paused, "显示器已变化 · 已暂停");
        _keyboard.Enabled = false;
        _overlay.Close();
        Log.Info("长截图：桌面状态或显示器变化，停止采集并保留已拼内容");
    }

    private enum Mode { Manual, Auto, Paused, Finish }

    private sealed class Session : IDisposable
    {
        public readonly ScrollFrameReader Grab;
        public readonly ScrollEngine Engine;
        public readonly Action<BitmapSource> Done;
        public readonly Action? Cancel;
        public readonly Queue<byte[]> Pending = new();
        public readonly FrameLog Log = new();
        public readonly ScrollTarget Target;
        public readonly AdaptiveScrollController Controller;
        public readonly FrameStabilityDetector Stability;
        public readonly ScrollRecoveryPolicy Recovery = new();
        public readonly string TopologyKey = Topology();
        public readonly Queue<byte[]> Bridges = new();
        // 单会话私有有界帧缓冲池：仅复从未提交给 Engine 的抓帧缓冲。
        public readonly ScrollFramePool Pool;
        public readonly ScrollLoadMonitor LoadMonitor = new();

        public Mode Mode;
        public int Epoch, Undos;
        public bool LayoutLost;
        public long NextDisplayCheck;
        public bool AlignPending;
        public bool AutoReady;
        public ScrollPositionReader? Reader;
        public ScrollPosition? Anchor, Settled;
        public int Direction = 1;
        public long WarningDue, NextSample, NextPreview, LastHintAt;
        public int IdleSamples;
        public bool? DelayedPreview;
        public byte[]? LastSample;
        public long CanvasBytes;
        public CancellationTokenSource? AutoCts;
        public bool Submitting;

        public Session(
            ScrollFrameReader grab,
            ScrollEngine engine,
            int maxAutoScreens,
            Action<BitmapSource> done,
            Action? cancel)
        {
            Grab = grab;
            Engine = engine;
            Done = done;
            Cancel = cancel;
            Pool = new ScrollFramePool(checked(grab.Width * grab.Height * 4), maxRetained: 4);
            Target = new ScrollTarget(grab.ScreenX, grab.ScreenY, grab.Width, grab.Height);
            Controller = new AdaptiveScrollController(grab.Height, maxAutoScreens);
            Stability = new FrameStabilityDetector(grab.Width, grab.Height);
        }

        public CancellationToken ResetAutoCancellation()
        {
            CancelAuto();
            AutoCts = new CancellationTokenSource();
            return AutoCts.Token;
        }

        public void CancelAuto()
        {
            var cts = AutoCts;
            AutoCts = null;
            if (cts == null) return;
            try { cts.Cancel(); } catch { /* 忽略已取消 */ }
            cts.Dispose();
        }

        public void Dispose()
        {
            CancelAuto();
            Pending.Clear();
            Bridges.Clear();
            LastSample = null;
            Pool.Dispose();
            Engine.Dispose();
            Grab.Dispose();
        }
    }

    public ScrollCaptureRunner()
    {
        _overlay.AlignRequested += Align;
        _keyboard.AlignRequested += Align;
        _overlay.Confirmed += Finish;
        _overlay.Cancelled += Cancel;
        _overlay.AutoRequested += () => ToggleAuto(1, false);
        _overlay.UpRequested += () => ToggleAuto(-1, false);
        _overlay.UndoRequested += Undo;
        _overlay.PauseRequested += Pause;
        _keyboard.CanHandle = () => _active?.Target.OwnsKeyboard == true;
        _keyboard.Confirmed += Finish;
        _keyboard.Cancelled += Cancel;
        _keyboard.AutoRequested += () => ToggleAuto(1, true);
        _keyboard.UpRequested += () => ToggleAuto(-1, true);
        _keyboard.UndoRequested += Undo;
        _keyboard.PauseRequested += Pause;
    }

    public void Start(Int32Rect rectPx, double scale, Action onShot, Action? onCancel) =>
        Start(rectPx, scale, _ => onShot(), onCancel);

    public void Start(Int32Rect rectPx, double scale, Action<BitmapSource> onShot, Action? onCancel)
    {
        _ = StartAsync(rectPx, scale, onShot, onCancel);
    }

    private async Task StartAsync(Int32Rect rectPx, double scale, Action<BitmapSource> onShot, Action? onCancel)
    {
        Cancel();
        Session? session = null;
        if (rectPx.Width < 32 || rectPx.Height < 32) { onCancel?.Invoke(); return; }
        try
        {
            var engine = new ScrollEngine(rectPx.Width, rectPx.Height);
            var grab = new ScrollFrameReader(rectPx.X, rectPx.Y, rectPx.Width, rectPx.Height);
            session = _active = new Session(grab, engine, _options.MaxScreensForAutoScroll, onShot, onCancel);
            // Capture the first frame before the overlay can be visible.
            byte[]? first = (await grab.ReadAsync())!;
            if (_active != session) return;
            if (session.LayoutLost || session.TopologyKey != Topology()) { Cancel(); return; }
            session.LastSample = first;
            _overlay.Show(rectPx, scale);
            if (!_overlay.HasToolbar && !session.LayoutLost)
            {
                if (!_keyboard.IsInstalled)
                {
                    MessageBox.Show("选区外无法放置工具条，快捷键也不可用。请重新框选，侧边至少留出 80 个逻辑像素。", "轻幕");
                    Cancel();
                    return;
                }
                var answer = MessageBox.Show("选区外没有工具条空间。继续使用快捷键？\n在目标窗口按 A 向下、Shift+A 向上、Enter 完成、Esc 取消。\n取消后可重新框选，侧边留出空间。",
                    "轻幕 · 长截图", MessageBoxButton.OKCancel, MessageBoxImage.Information);
                if (answer != MessageBoxResult.OK) { Cancel(); return; }
                Interop.NativeMethods.DwmFlush();
            }
            _keyboard.Enabled = !session.LayoutLost;
            var pump = PumpAsync(session, first);
            first = null;
            await pump;
        }
        catch (Exception ex)
        {
            Log.Error("长截图启动失败", ex);
            if (session == null) onCancel?.Invoke(); else if (_active == session) Cancel();
        }
        finally
        {
            // Stop 只中断调度，等抓帧、拼接、导出等工作退出后再释放画布。
            session?.Dispose();
        }
    }

    private void Change(Session s, Mode mode, string hint)
    {
        s.CancelAuto();
        s.AlignPending = false;
        s.IdleSamples = 0;
        s.NextSample = 0;
        var heldSample = s.LastSample;
        while (s.Bridges.TryDequeue(out var bridge))
        {
            if (!ReferenceEquals(bridge, heldSample)) s.Pool.Return(bridge);
        }
        while (s.Pending.TryDequeue(out var queued))
        {
            if (!ReferenceEquals(queued, heldSample)) s.Pool.Return(queued);
        }
        s.WarningDue = 0;
        s.Recovery.Reset();
        s.Epoch++;
        s.Mode = mode;
        s.LastSample = null;
        _overlay.SetVisualState(mode == Mode.Auto ? ScrollVisualState.AutoScrolling :
            mode == Mode.Paused ? ScrollVisualState.Warning : ScrollVisualState.Normal);
        _overlay.SetPaused(mode == Mode.Paused);
        SetHint(s, hint, force: true);
    }

    private void SetHint(Session s, string hint, bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - s.LastHintAt < 180) return;
        s.LastHintAt = now;
        _overlay.UpdateHint(hint);
    }

    private void ToggleAuto(int direction, bool usePointer)
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        if (s.Mode == Mode.Auto) { Change(s, Mode.Manual, "已停止自动滚动 · 建议手动滚动"); return; }

        int x = s.Grab.ScreenX, y = s.Grab.ScreenY, w = s.Grab.Width, h = s.Grab.Height;
        int? preferredX = null, preferredY = null;
        if (usePointer && Interop.NativeMethods.GetCursorPos(out var p) &&
            p.X >= x && p.X < x + w && p.Y >= y && p.Y < y + h)
        {
            preferredX = p.X;
            preferredY = p.Y;
        }

        s.Direction = direction;
        if (!s.Target.PrepareCandidates(preferredX, preferredY) || !s.Target.Visible())
        {
            Change(s, Mode.Paused, "滚动未响应 · 建议手动滚动");
            return;
        }

        s.Reader = new ScrollPositionReader(s.Target.CurrentX, s.Target.CurrentY, new System.Windows.Rect(x, y, w, h));
        s.Anchor = s.Settled = null;
        s.AutoReady = false;
        s.Controller.Reset(direction);
        s.LoadMonitor.PrepareAutoRestart();
        s.Stability.ResetHistory();
        Change(s, Mode.Auto, "正在滚动");
        s.ResetAutoCancellation();
    }

    private void Pause()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        if (s.Mode == Mode.Paused) Change(s, Mode.Manual, "手动滚动 · A 自动 · Enter 完成");
        else Change(s, Mode.Paused, "采集已暂停 · 空格继续");
    }

    private void Align()
    {
        if (_active is not { } s || s.Mode == Mode.Finish || s.LayoutLost) return;
        Change(s, Mode.Paused, "正在调整");
        s.AlignPending = true;
    }

    private async Task AlignAsync(Session s)
    {
        s.AlignPending = false;
        if (!s.Target.Visible()) { SetHint(s, "请露出原窗口后按 M", force: true); return; }
        int epoch = s.Epoch;
        var frame = (await s.Grab.ReadAsync())!;
        if (_active != s || s.Epoch != epoch) return;
        if (!s.Target.Visible()) { SetHint(s, "请露出原窗口后按 M", force: true); return; }
        var dy = ScrollAlignmentDialog.Choose(s.Engine.ReferenceFrame(), frame, s.Grab.Width, s.Grab.Height, s.Direction);
        if (_active != s || s.Epoch != epoch) return;
        if (dy == null) { SetHint(s, "未修改 · 空格继续", force: true); return; }
        var result = await Task.Run(() => s.Engine.AppendConfirmed(frame, dy.Value));
        if (_active != s) return;
        await PreviewAsync(s, dy.Value < 0);
        if (_active == s && s.Epoch == epoch)
            SetHint(s, result.Status == StitchStatus.HeightLimit ? "已达长度上限" : "已接续", force: true);
    }

    private void Undo()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        Change(s, Mode.Paused, "正在调整");
        s.Undos++;
    }

    private void Finish()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        // 立即取消正在进行的自动滚动，避免结束后发出残留滚轮指令。
        s.CancelAuto();
        s.Mode = Mode.Finish;
        s.Epoch++;
        SetHint(s, "正在生成长图…", force: true);
    }

    private async Task PumpAsync(Session s, byte[] first)
    {
        try
        {
            await SubmitAsync(s, first);
            first = null!;
            while (_active == s)
            {
                if (_desktopWait is { } pending) { await pending.Task; continue; }
                if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
                if (s.LayoutLost)
                {
                    var choice = MessageBox.Show("桌面状态或显示器已变化，已停止滚动。是否保留已拼好的长图？\n选择“否”将取消本次截图。", "轻幕 · 长截图",
                        MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.Yes);
                    if (_active != s) return;
                    if (choice != MessageBoxResult.Yes) { Cancel(); return; }
                    s.LayoutLost = false;
                    s.Undos = 0;
                    Finish();
                }
                if (s.DelayedPreview is bool top && s.Mode != Mode.Finish && Environment.TickCount64 >= s.NextPreview)
                {
                    await PreviewAsync(s, top);
                    if (_active != s) return;
                    if (_desktopWait != null || s.LayoutLost) continue;
                }
                if (s.Undos > 0)
                {
                    s.Undos--;
                    bool undone = await Task.Run(() => { bool ok = s.Engine.Undo(); if (ok) s.Log.Undo(); return ok; });
                    if (_active != s) return;
                    SetHint(s, undone ? "已撤销 · 请稍微回滚" : "没有可撤销的拼接 · 空格继续", force: true);
                    await PreviewAsync(s, true);
                }
                else if (s.AlignPending && s.Mode == Mode.Paused) await AlignAsync(s);
                else if (s.Pending.TryDequeue(out var frame)) await SubmitAsync(s, frame);
                else if (s.Mode == Mode.Finish)
                {
                    // 最终导出前释放暂存帧与缓冲池，降低导出瞬时峰值内存。
                    s.Pending.Clear();
                    s.Bridges.Clear();
                    s.LastSample = null;
                    s.Pool.Dispose();
                    BitmapSource bitmap;
                    try
                    {
                        bitmap = await Task.Run(() =>
                        {
                            var image = s.Engine.ExportAndRelease();
                            DumpIfRequested(image);
                            return image;
                        });
                    }
                    catch (OutOfMemoryException ex)
                    {
                        Log.Error("长截图导出时内存不足", ex);
                        if (_active == s)
                        {
                            var retry = MessageBox.Show("内存不足，已保留长图。释放一些内存后重试导出？选择“否”将放弃这张长图。",
                                "轻幕 · 长截图", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
                            if (_active != s) return;
                            if (retry == MessageBoxResult.Yes) continue;
                            Cancel();
                        }
                        return;
                    }
                    while (_desktopWait is { } pause) await pause.Task;
                    if (_active != s) return;
                    Stop();
                    try { s.Done(bitmap); } catch { s.Cancel?.Invoke(); throw; }
                    return;
                }
                else if (s.Mode == Mode.Auto)
                {
                    var ct = s.AutoCts?.Token ?? CancellationToken.None;
                    try
                    {
                        await AutoRoundAsync(s, s.Epoch, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        // 正常取消/暂停，不报错
                    }
                    catch (Exception ex)
                    {
                        Log.Error("自动滚动已停止", ex);
                        if (_active == s && s.Mode == Mode.Auto)
                            Change(s, Mode.Paused, "滚动未响应 · 建议手动滚动");
                    }
                }
                else
                {
                    if (s.Mode == Mode.Manual)
                    {
                        await SampleAsync(s);
                        if (_active != s || s.Mode != Mode.Manual) continue;
                        if (s.WarningDue != 0 && s.Pending.Count == 0 && Environment.TickCount64 >= s.WarningDue)
                        {
                            s.WarningDue = 0;
                            _overlay.SetVisualState(ScrollVisualState.Warning);
                            SetHint(s, "请稍微回滚", force: true);
                        }
                    }
                    if (s.Pending.Count == 0)
                        await Task.Delay(s.Mode == Mode.Paused ? 40 : (int)Math.Clamp(s.NextSample - Environment.TickCount64, 1, 60));
                }
            }
        }
        catch (Exception ex) { Log.Error("长截图处理失败", ex); if (_active == s) Cancel(); }
    }

    private async Task SampleAsync(Session s)
    {
        long started = Environment.TickCount64;
        int maxPending = s.LoadMonitor.CurrentPolicy.MaxPendingQueue;
        if (s.Pending.Count >= maxPending || started < s.NextSample) return;
        if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
        if (s.LayoutLost) return;
        int epoch = s.Epoch;
        var reuse = s.Pool.Rent();
        long grabStart = Stopwatch.GetTimestamp();
        byte[]? pixels;
        try { pixels = await s.Grab.ReadAsync(s.LastSample, reuse, exact: true); }
        catch (InvalidOperationException)
        {
            s.Pool.Return(reuse);
            if (_active != s || s.Epoch != epoch) return;
            CheckDisplays();
            if (s.LayoutLost) return;
            Change(s, Mode.Paused, "抓帧中断 · Enter 保留已拼内容");
            return;
        }
        catch
        {
            s.Pool.Return(reuse);
            throw;
        }
        double grabMs = Stopwatch.GetElapsedTime(grabStart).TotalMilliseconds;
        if (_active != s || s.Epoch != epoch)
        {
            s.Pool.Return(reuse);
            return;
        }
        s.LoadMonitor.RecordGrab(grabMs, s.Pending.Count, s.CanvasBytes);
        bool idle = pixels == null;
        s.IdleSamples = idle ? Math.Min(8, s.IdleSamples + 1) : 0;
        long elapsed = Environment.TickCount64 - started;
        s.NextSample = started + Math.Clamp(elapsed * 2, s.IdleSamples >= 6 ? 48 : 24, 60);
        if (pixels == null)
        {
            s.Pool.Return(reuse);
            return;
        }
        s.LastSample = pixels;
        s.Pending.Enqueue(s.LastSample);
    }

    private async Task<StitchResult> SubmitAsync(
        Session s,
        byte[] frame,
        int direction = 0,
        int? estimate = null,
        bool reevaluate = false)
    {
        // 单写者保护：避免并发提交两次拼接结果。
        if (s.Submitting) return new(StitchStatus.Ok, 0, 0, s.Engine.Height);
        s.Submitting = true;
        try
        {
            int epoch = s.Epoch, before = s.Engine.Height;
            long matchStart = Stopwatch.GetTimestamp();
            var work = Task.Run(() =>
            {
                var result = reevaluate
                    ? s.Engine.ReevaluateOwned(frame, direction, estimate)
                    : s.Engine.AppendOwned(frame, direction, estimate);
                s.Log.Record(frame, s.Grab.Width, s.Grab.Height, direction);
                return result;
            });
            try
            {
                while (!work.IsCompleted && _active == s && s.Mode == Mode.Manual)
                {
                    if (await Task.WhenAny(work, Task.Delay(_options.TimerIntervalMs)) == work) break;
                    if (_active == s && s.Mode == Mode.Manual) await SampleAsync(s);
                }
            }
            catch
            {
                // 并行采样失败也必须等写入完成，避免与会话清理并发。
                await work;
                throw;
            }
            var r = await work;
            double matchMs = Stopwatch.GetElapsedTime(matchStart).TotalMilliseconds;
            if (_active != s) return r;
            s.CanvasBytes = s.Engine.EstimatedCanvasBytes;
            s.LoadMonitor.RecordMatch(matchMs, s.Pending.Count, s.CanvasBytes);
            if (r.ContentHeight != before && s.Mode != Mode.Finish)
            {
                if (Environment.TickCount64 < s.NextPreview) s.DelayedPreview = r.Dy < 0;
                else await PreviewAsync(s, r.Dy < 0);
            }
            if (_active != s || s.Epoch != epoch) return r;

            if (r.Status == StitchStatus.HeightLimit)
            {
                Change(s, Mode.Paused, "已达长度上限 · Enter 完成");
            }
            else if (r.Status == StitchStatus.NoOverlap)
            {
                // 手动滚动惯性中间帧可能短暂错位：延迟确认，不立刻闪烁提示。
                if (s.Mode == Mode.Manual && s.WarningDue == 0)
                    s.WarningDue = Environment.TickCount64 + 260;
            }
            else if (s.Mode == Mode.Manual)
            {
                s.WarningDue = 0;
                _overlay.SetVisualState(ScrollVisualState.Normal);
                var diag = s.Engine.LastDiagnostics;
                if (r.ContentHeight > before && before > 0)
                    SetHint(s, "正在拼接");
                else if (diag.IsRevisit)
                    // 手动回滚到已有画布范围内：绝不报“未接上”。
                    SetHint(s, "已接续");
                else if (!diag.IsLocalDynamicOnly)
                    SetHint(s, "手动滚动 · A 自动 · Enter 完成");
            }
            return r;
        }
        finally
        {
            s.Submitting = false;
        }
    }

    private async Task PreviewAsync(Session s, bool top)
    {
        s.DelayedPreview = null;
        int previewInterval = s.LoadMonitor.CurrentPolicy.PreviewIntervalMs;
        s.NextPreview = Environment.TickCount64 + previewInterval;
        _overlay.UpdateStatus($"{s.Grab.Width} × {s.Engine.Height} px");
        _overlay.SetUndo(s.Engine.CanUndo);
        if (!_overlay.HasPreview) return;
        long t0 = Stopwatch.GetTimestamp();
        var preview = await Task.Run(() => s.Engine.Snapshot(true));
        double previewMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (_active == s)
        {
            s.LoadMonitor.RecordPreview(previewMs, s.Engine.EstimatedCanvasBytes);
            _overlay.UpdatePreview(preview, s.Engine.Height, top);
        }
    }

    private bool Current(Session s, int epoch, CancellationToken ct) =>
        !ct.IsCancellationRequested && _active == s && s.Epoch == epoch && s.Mode == Mode.Auto;

    private async Task<(byte[]? Frame, bool MotionDetected, int MotionStartMs, int ElapsedMs)> StableAsync(
        Session s,
        int epoch,
        ScrollStepCommand cmd,
        CancellationToken ct)
    {
        s.Settled = null;
        ScrollPosition? prior = null;
        byte[]? scratch = null;
        byte[]? prev = null;
        byte[]? returnedFrame = null;
        long start = Environment.TickCount64;

        try
        {
            var firstBuf = s.Pool.Rent();
            long grabT0 = Stopwatch.GetTimestamp();
            prev = (await s.Grab.ReadAsync(reuse: firstBuf))!;
            s.LoadMonitor.RecordGrab(Stopwatch.GetElapsedTime(grabT0).TotalMilliseconds, s.Pending.Count, s.Engine.EstimatedCanvasBytes);
            if (!Current(s, epoch, ct)) return (null, false, 0, 0);

            // 若本轮已有滚动前参考帧，以此作为稳定检测基线以确认目标是否开始运动。
            if (s.AutoReady && s.LastSample != null)
                s.Stability.BeginRound(s.LastSample, cmd.MotionStartWaitMs, cmd.SettleFloorMs, cmd.SettleTimeoutMs, requiredQuietStreak: 2);
            else
                s.Stability.BeginRound(prev, motionStartWaitMs: 45, settleFloorMs: 36, settleTimeoutMs: cmd.SettleTimeoutMs, requiredQuietStreak: 2);

            var initObs = s.Stability.Observe(prev, 0);
            long saved = start, lastProbe = start;
            int anchored = 0;

            while (Environment.TickCount64 - start < cmd.SettleTimeoutMs)
            {
                await Task.Delay(_options.StableSampleMs, ct);
                if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
                if (!Current(s, epoch, ct)) return (null, false, 0, 0);
                if (!s.Target.Visible())
                {
                    Change(s, Mode.Paused, "窗口被遮挡 · 已暂停");
                    return (null, false, 0, 0);
                }

                scratch ??= s.Pool.Rent();
                long sampleT0 = Stopwatch.GetTimestamp();
                var sample = await s.Grab.ReadAsync(prev, scratch);
                if (!Current(s, epoch, ct)) return (null, false, 0, 0);
                s.LoadMonitor.RecordGrab(Stopwatch.GetElapsedTime(sampleT0).TotalMilliseconds, s.Pending.Count, s.Engine.EstimatedCanvasBytes);
                if (!s.Target.Visible())
                {
                    Change(s, Mode.Paused, "窗口被遮挡 · 已暂停");
                    return (null, false, 0, 0);
                }

                long now = Environment.TickCount64;
                int elapsed = (int)(now - start);
                byte[] currentFrame = sample ?? prev;

                var obs = s.Stability.Observe(currentFrame, elapsed);
                if (obs.State == StabilitySampleState.Settled)
                {
                    // 确认 UIA 位置（如有），用于后续真实位移交叉验证与边界判断。
                    if (!s.AutoReady || s.Anchor.HasValue)
                    {
                        var reading = await s.Reader!.ReadAsync();
                        if (!Current(s, epoch, ct)) return (null, false, 0, 0);
                        if (!s.Target.Visible()) { Change(s, Mode.Paused, "窗口被遮挡 · 已暂停"); return (null, false, 0, 0); }
                        s.Settled = reading;
                    }
                    returnedFrame = currentFrame;
                    return (currentFrame, obs.MotionDetected || initObs.MotionDetected, obs.MotionStartMs, elapsed);
                }

                if (sample != null)
                {
                    // 此时 sample 占用了 scratch，将 scratch 置空避免重复归还。
                    scratch = null;

                    // 局部动态持续变化但页面可能已停止滚动：周期性用 UIA 与锚点检测兜底确认。
                    if (elapsed >= 130 && now - lastProbe >= 55)
                    {
                        var position = await s.Reader!.ReadAsync();
                        if (!Current(s, epoch, ct)) { s.Pool.Return(sample); return (null, false, 0, 0); }
                        if (!s.Target.Visible()) { s.Pool.Return(sample); Change(s, Mode.Paused, "窗口被遮挡 · 已暂停"); return (null, false, 0, 0); }
                        if (position.HasValue && position == prior && elapsed >= Math.Max(190, cmd.MotionStartWaitMs) &&
                            obs.State != StabilitySampleState.Moving)
                        {
                            s.Settled = position;
                            var settled = await s.Grab.ReadAsync(reuse: sample);
                            if (!Current(s, epoch, ct)) { s.Pool.Return(sample); return (null, false, 0, 0); }
                            if (!s.Target.Visible()) { s.Pool.Return(sample); Change(s, Mode.Paused, "窗口被遮挡 · 已暂停"); return (null, false, 0, 0); }
                            returnedFrame = settled;
                            return (settled, obs.MotionDetected, obs.MotionStartMs, (int)(Environment.TickCount64 - start));
                        }
                        prior = position;

                        bool quiet = await Task.Run(() => s.Engine.HasStableAnchors(prev, sample));
                        if (!Current(s, epoch, ct)) { s.Pool.Return(sample); return (null, false, 0, 0); }
                        if (!s.Target.Visible()) { s.Pool.Return(sample); Change(s, Mode.Paused, "窗口被遮挡 · 已暂停"); return (null, false, 0, 0); }
                        lastProbe = now;
                        anchored = quiet ? anchored + 1 : 0;
                        if (anchored >= 2 && (obs.MotionDetected || elapsed >= cmd.MotionStartWaitMs))
                        {
                            returnedFrame = sample;
                            return (sample, obs.MotionDetected, obs.MotionStartMs, (int)(Environment.TickCount64 - start));
                        }
                    }

                    // 保留最多 2 帧中间桥接帧，供大步滚动恢复验证使用。
                    scratch = prev;
                    if (s.AutoReady && obs.MotionDetected && now - saved >= 40 && prev.Length <= 24 * 1024 * 1024)
                    {
                        scratch = null;
                        if (s.Bridges.Count == 2)
                        {
                            var firstBridge = s.Bridges.Dequeue();
                            scratch = s.Bridges.Dequeue();
                            s.Bridges.Enqueue(firstBridge);
                        }
                        s.Bridges.Enqueue(prev);
                        saved = now;
                    }
                    prev = sample;
                }
            }

            // 超时不代表静止。只在原位置补采样，不向尚在运动的页面继续发滚轮。
            for (int retry = 0; retry < 2; retry++)
            {
                await Task.Delay(60, ct);
                if (!Current(s, epoch, ct)) return (null, false, 0, 0);
                if (!s.Target.Visible()) break;
                scratch ??= s.Pool.Rent();
                var follow = await s.Grab.ReadAsync(prev, scratch);
                if (!Current(s, epoch, ct)) return (null, false, 0, 0);
                if (!s.Target.Visible()) break;
                if (follow != null)
                {
                    scratch = prev;
                    prev = follow;
                }
                int elapsed = (int)(Environment.TickCount64 - start);
                var obs = s.Stability.Observe(prev, elapsed);
                if (obs.State == StabilitySampleState.Settled)
                {
                    returnedFrame = prev;
                    return (prev, obs.MotionDetected, obs.MotionStartMs, elapsed);
                }
            }
            Change(s, Mode.Paused, s.Target.Visible() ? "画面仍在变化 · 建议手动滚动" : "窗口被遮挡 · 已暂停");
            int totalElapsed = (int)(Environment.TickCount64 - start);
            return (null, s.Stability.MotionDetected, s.Stability.MotionStartElapsedMs, totalElapsed);
        }
        finally
        {
            if (scratch != null && !ReferenceEquals(scratch, returnedFrame))
                s.Pool.Return(scratch);
            if (prev != null && !ReferenceEquals(prev, returnedFrame) && !ReferenceEquals(prev, scratch))
                s.Pool.Return(prev);
        }
    }

    private async Task AutoRoundAsync(Session s, int epoch, CancellationToken ct)
    {
        if (s.LoadMonitor.CurrentPolicy.ShouldPauseAuto)
        {
            Change(s, Mode.Paused, "系统负载较高 · 已暂停并保留内容");
            return;
        }

        var cmd = s.Controller.PlanNextStep();

        if (!s.AutoReady)
        {
            var (initial, _, _, _) = await StableAsync(s, epoch, cmd, ct);
            if (initial == null || !Current(s, epoch, ct)) return;
            var aligned = await SubmitAsync(s, initial, 0, s.Settled.HasValue ? 0 : null);
            if (!Current(s, epoch, ct)) return;
            if (aligned.Status == StitchStatus.NoOverlap)
            {
                Change(s, Mode.Paused, "请稍微回滚");
                return;
            }
            s.Anchor = s.Settled;
            s.LastSample = initial;
            s.AutoReady = true;
        }

        while (s.Bridges.TryDequeue(out var unused))
            s.Pool.Return(unused);

        CheckDisplays();
        if (!Current(s, epoch, ct)) return;

        // 1. 发送非侵入式滚动指令（绝不抢鼠标/焦点）
        bool posted = s.Target.Scroll(cmd.Notches, s.Direction);
        if (!posted)
        {
            if (s.Target.TrySelectNextCandidate(out int nx, out int ny))
            {
                s.Reader = new ScrollPositionReader(nx, ny,
                    new System.Windows.Rect(s.Grab.ScreenX, s.Grab.ScreenY, s.Grab.Width, s.Grab.Height));
                s.Anchor = s.Settled = null;
                posted = s.Target.Scroll(cmd.Notches, s.Direction);
            }
            if (!posted)
            {
                Change(s, Mode.Paused, "滚动未响应 · 建议手动滚动");
                return;
            }
        }

        SetHint(s, "正在滚动");

        // 2. 自适应稳定检测：等运动开始 → 追踪结束 → 获取有效稳定帧
        var (next, _, motionStartMs, settleMs) = await StableAsync(s, epoch, cmd, ct);
        if (next == null || !Current(s, epoch, ct)) return;

        bool frameStill = s.LastSample != null && ScrollEngine.IsStill(next, s.LastSample);
        if (frameStill)
        {
            // 若目标尚未确认滚动生效，尝试切换选区内下一个候选点（如双栏右侧聊天区域）
            if (!s.Target.IsTargetConfirmed &&
                !AdaptiveScrollController.IsAtNativeBoundary(s.Settled, s.Direction) &&
                s.Target.TrySelectNextCandidate(out int cx, out int cy))
            {
                s.Reader = new ScrollPositionReader(cx, cy,
                    new System.Windows.Rect(s.Grab.ScreenX, s.Grab.ScreenY, s.Grab.Width, s.Grab.Height));
                s.Anchor = s.Settled = null;
                SetHint(s, "正在调整");
                return;
            }

            var stillOutcome = s.Controller.RecordStep(new ScrollStepFeedback(
                ScrollPosted: true,
                SentNotches: cmd.Notches,
                Direction: s.Direction,
                ActualDy: 0,
                OverlapRows: s.Grab.Height,
                GrewCanvas: false,
                IsStill: true,
                IsLocalDynamicOnly: false,
                MatchFailed: false,
                WasRecovered: false,
                Confidence: 1.0,
                ReliableStaticRatio: 1.0,
                MotionStartMs: motionStartMs,
                SettleElapsedMs: settleMs,
                StartPosition: s.Anchor,
                EndPosition: s.Settled));

            HandleOutcomeStopIfNeeded(s, stillOutcome);
            return;
        }

        // 3. 提交拼接
        var startPosition = s.Anchor;
        int beforeHeight = s.Engine.Height;
        int? estimate = s.Settled is { } end ? s.Anchor?.Estimate(end) : null;
        var r = await SubmitAsync(s, next, s.Direction, estimate);
        if (!Current(s, epoch, ct)) return;

        bool recovered = false;
        int advanced = 0;

        // 4. 拼接失败 → 启动 4 级有限恢复机制（绝不盲目向前滚或写入未验证帧）
        if (r.Status == StitchStatus.NoOverlap)
        {
            // 优先尝试经独立验证的中间桥接帧（零额外滚动）
            while (s.Bridges.TryDequeue(out var bridge))
            {
                var mid = await SubmitAsync(s, bridge, s.Direction);
                if (!Current(s, epoch, ct)) return;
                if (mid.Status != StitchStatus.Ok || mid.Dy == 0) continue;
                s.Anchor = null;
                estimate = null; // 桥接成功后，旧估计仍以移动前画面为基准。
                advanced += Math.Abs(mid.Dy);
                recovered = true;
                r = await SubmitAsync(s, next, s.Direction);
                if (!Current(s, epoch, ct)) return;
                if (r.Status == StitchStatus.Ok) break;
            }

            s.Recovery.Reset();
            bool suspectedOvershoot = cmd.Notches > 1 || cmd.TargetDistancePx > s.Grab.Height * 0.35;

            while (r.Status == StitchStatus.NoOverlap && Current(s, epoch, ct))
            {
                var decision = s.Recovery.NextStep(
                    Environment.TickCount64,
                    targetReliable: s.Target.IsTargetConfirmed && s.Target.Visible(),
                    suspectedOvershoot: suspectedOvershoot);

                if (decision.Action == RecoveryAction.PauseAndKeepCanvas)
                {
                    s.Controller.RecordStep(new ScrollStepFeedback(
                        ScrollPosted: true,
                        SentNotches: cmd.Notches,
                        Direction: s.Direction,
                        ActualDy: 0,
                        OverlapRows: 0,
                        GrewCanvas: false,
                        IsStill: false,
                        IsLocalDynamicOnly: false,
                        MatchFailed: true,
                        WasRecovered: false,
                        Confidence: 0,
                        ReliableStaticRatio: s.Engine.LastDiagnostics.ReliableStaticRatio,
                        MotionStartMs: motionStartMs,
                        SettleElapsedMs: settleMs));

                    Change(s, Mode.Paused, s.Target.IsTargetConfirmed ? "请稍微回滚" : "滚动未响应 · 建议手动滚动");
                    return;
                }

                // 仅在第 3 级或延迟较长时提示「正在调整」，避免短暂内部重试频繁闪烁
                if (decision.Level >= 2)
                    SetHint(s, decision.UserHint);

                if (decision.Action == RecoveryAction.SmallReverseScroll)
                {
                    // 第三级：有限次小步反向回滚（1 格）并重新稳定匹配
                    if (!s.Target.Scroll(decision.ReverseNotches, -s.Direction))
                        continue;
                    await Task.Delay(decision.WaitMs, ct);
                    if (!Current(s, epoch, ct)) return;
                    var (revFrame, _, _, _) = await StableAsync(s, epoch, cmd, ct);
                    if (revFrame == null || !Current(s, epoch, ct)) return;
                    next = revFrame;
                    estimate = s.Settled is { } revPos ? s.Anchor?.Estimate(revPos) : null;
                    r = await SubmitAsync(s, next, s.Direction, estimate);
                    if (!Current(s, epoch, ct)) return;
                    recovered = true;
                }
                else if (decision.Action == RecoveryAction.ReevaluateWithBlockConsensus)
                {
                    // 第二级：分块动态掩码 + 多区域位移共识交叉重评
                    await Task.Delay(decision.WaitMs, ct);
                    if (!Current(s, epoch, ct)) return;
                    r = await SubmitAsync(s, next, s.Direction, estimate, reevaluate: true);
                    if (!Current(s, epoch, ct)) return;
                    recovered = true;
                }
                else
                {
                    // 第一级：暂停滚动，等待画面进一步稳定后原地重采样
                    await Task.Delay(decision.WaitMs, ct);
                    if (!Current(s, epoch, ct)) return;
                    var (retryFrame, _, _, _) = await StableAsync(s, epoch, cmd, ct);
                    if (retryFrame == null || !Current(s, epoch, ct)) return;
                    next = retryFrame;
                    estimate = s.Settled is { } retried ? s.Anchor?.Estimate(retried) : null;
                    r = await SubmitAsync(s, next, s.Direction, estimate);
                    if (!Current(s, epoch, ct)) return;
                    recovered = true;
                }
            }
        }

        if (r.Status == StitchStatus.HeightLimit) return;
        if (r.Status != StitchStatus.Ok)
        {
            Change(s, Mode.Paused, "请稍微回滚");
            return;
        }

        s.Recovery.Reset();
        var diag = s.Engine.LastDiagnostics;
        advanced += Math.Abs(r.Dy);
        if (advanced > 0)
        {
            s.Target.MarkTargetConfirmed();
            s.Anchor = s.Settled;
        }
        else if (!s.Target.IsTargetConfirmed &&
                !AdaptiveScrollController.IsAtNativeBoundary(s.Settled, s.Direction) &&
                s.Target.TrySelectNextCandidate(out int nx2, out int ny2))
        {
            // 仅局部动态刷新而未真正产生滚动，且尚未找到有效目标：尝试选区内下一个候选点。
            s.Reader = new ScrollPositionReader(nx2, ny2,
                new System.Windows.Rect(s.Grab.ScreenX, s.Grab.ScreenY, s.Grab.Width, s.Grab.Height));
            s.Anchor = s.Settled = null;
            s.LastSample = next;
            SetHint(s, "正在调整");
            return;
        }

        s.LastSample = next;

        // 5. 反馈给自适应滚动控制器更新速度与阶段
        var outcome = s.Controller.RecordStep(new ScrollStepFeedback(
            ScrollPosted: true,
            SentNotches: cmd.Notches,
            Direction: s.Direction,
            ActualDy: advanced * s.Direction,
            OverlapRows: Math.Min(r.OverlapRows, Math.Max(0, s.Grab.Height - advanced)),
            GrewCanvas: s.Engine.Height > beforeHeight,
            IsStill: advanced == 0,
            IsLocalDynamicOnly: diag.IsLocalDynamicOnly,
            MatchFailed: false,
            WasRecovered: recovered,
            Confidence: diag.Confidence,
            ReliableStaticRatio: diag.ReliableStaticRatio,
            MotionStartMs: motionStartMs,
            SettleElapsedMs: settleMs,
            StartPosition: startPosition,
            EndPosition: s.Settled));

        if (HandleOutcomeStopIfNeeded(s, outcome)) return;

        if (s.Controller.ReachedAutoLimit)
        {
            Change(s, Mode.Paused, "已达单轮上限 · A 继续");
            return;
        }

        if (recovered)
            SetHint(s, "已接续", force: true);
        else if (outcome == ScrollStepOutcome.AppendedNewContent)
            SetHint(s, "正在拼接");

        int stepDelay = cmd.InterStepDelayMs + s.LoadMonitor.CurrentPolicy.ExtraInterStepDelayMs;
        if (stepDelay > 0)
            await Task.Delay(stepDelay, ct);
    }

    private bool HandleOutcomeStopIfNeeded(Session s, ScrollStepOutcome outcome)
    {
        switch (outcome)
        {
            case ScrollStepOutcome.ReachedTop:
                Change(s, Mode.Paused, "已到顶部 · Enter 完成");
                return true;
            case ScrollStepOutcome.ReachedBottom:
                Change(s, Mode.Paused, "已到底部 · Enter 完成");
                return true;
            case ScrollStepOutcome.TargetUnresponsive:
                Change(s, Mode.Paused, "滚动未响应 · 建议手动滚动");
                return true;
            default:
                return false;
        }
    }

    private void Cancel()
    {
        var s = _active;
        Stop();
        s?.Cancel?.Invoke();
    }

    private void Stop()
    {
        var s = _active;
        _active = null;
        _keyboard.Enabled = false;
        s?.CancelAuto();
        _overlay.Close();
    }

    public void Dispose()
    {
        Stop();
        ResumeDesktop();
        _keyboard.Dispose();
        _overlay.Dispose();
    }

    /// <summary>成品图落盘（调试用，默认关闭）。设了环境变量 SILLSHOT_DUMP_LONG（目录）时才写文件。</summary>
    private static void DumpIfRequested(System.Windows.Media.Imaging.BitmapSource bmp)
    {
        var dir = Environment.GetEnvironmentVariable("SILLSHOT_DUMP_LONG");
        if (string.IsNullOrWhiteSpace(dir)) return;

        try
        {
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, $"long-{DateTime.Now:HHmmssfff}-{bmp.PixelWidth}x{bmp.PixelHeight}.png");
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = System.IO.File.Create(path);
            enc.Save(fs);
            Log.Info($"长图已落盘（调试）：{path}");
        }
        catch (Exception ex)
        {
            Log.Error("长图落盘失败（调试）", ex);
        }
    }
}
