namespace Sillshot.ScrollCapture;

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
        if (s.TopologyKey == Topology()) return;
        s.LayoutLost = true;
        Change(s,Mode.Paused,"显示器已变化 · 采集已暂停");
        _keyboard.Enabled = false;
        _overlay.Close();
        Log.Info("长截图：显示器布局或 DPI 变化，停止采集并保留已拼内容");
    }
    private enum Mode { Manual, Auto, Paused, Finish }
    private sealed class Session(ScrollFrameReader grab, ScrollEngine engine, Action<BitmapSource> done, Action? cancel)
    {
        public readonly ScrollFrameReader Grab = grab;
        public readonly ScrollEngine Engine = engine;
        public readonly Action<BitmapSource> Done = done;
        public readonly Action? Cancel = cancel;
        public readonly Queue<byte[]> Pending = new();
        public readonly FrameLog Log = new();
        public Mode Mode;
        public int Epoch, Undos;
        public readonly ScrollTarget Target = new(grab.ScreenX, grab.ScreenY, grab.Width, grab.Height);
        public readonly string TopologyKey = Topology();
        public bool LayoutLost;
        public long NextDisplayCheck;
        public bool AlignPending;
        public bool AutoReady;
        public ScrollPositionReader? Reader;
        public ScrollPosition? Anchor, Settled;
        public int Direction = 1;
        public long WarningDue, NextSample, NextPreview;
        public int IdleSamples;
        public bool? DelayedPreview;
        public readonly Queue<byte[]> Bridges = new();
        // Unused recovery frames have never been submitted to the engine.
        public readonly Stack<byte[]> Spare = new(2);
        public byte[]? LastSample;
        public int Still, Distance, Notches = 1;
    }

    public ScrollCaptureRunner()
    {
        _overlay.AlignRequested += Align;
        _keyboard.AlignRequested += Align;
        _overlay.Confirmed += Finish;
        _overlay.Cancelled += Cancel;
        _overlay.AutoRequested += () => ToggleAuto(1,false);
        _overlay.UpRequested += () => ToggleAuto(-1,false);
        _overlay.UndoRequested += Undo;
        _overlay.PauseRequested += Pause;
        _keyboard.CanHandle = () => _active?.Target.OwnsKeyboard == true;
        _keyboard.Confirmed += Finish;
        _keyboard.Cancelled += Cancel;
        _keyboard.AutoRequested += () => ToggleAuto(1,true);
        _keyboard.UpRequested += () => ToggleAuto(-1,true);
        _keyboard.UndoRequested += Undo;
        _keyboard.PauseRequested += Pause;
    }

    public void Start(Int32Rect rectPx, double scale, Action onShot, Action? onCancel) =>
        Start(rectPx,scale,_ => onShot(),onCancel);

    public void Start(Int32Rect rectPx, double scale, Action<BitmapSource> onShot, Action? onCancel)
    {
        _ = StartAsync(rectPx,scale,onShot,onCancel);
    }

    private async Task StartAsync(Int32Rect rectPx,double scale,Action<BitmapSource> onShot,Action? onCancel)
    {
        Cancel();
        Session? session = null;
        if (rectPx.Width < 32 || rectPx.Height < 32) { onCancel?.Invoke(); return; }
        try
        {
            var engine = new ScrollEngine(rectPx.Width,rectPx.Height);
            var grab = new ScrollFrameReader(rectPx.X,rectPx.Y,rectPx.Width,rectPx.Height);
            session = _active = new Session(grab,engine,onShot,onCancel);
            // Capture the first frame before the overlay can be visible.
            var first = (await grab.ReadAsync())!;
            if (_active != session) return;
            if (session.LayoutLost || session.TopologyKey != Topology()) { Cancel(); return; }
            session.LastSample = first;
            _overlay.Show(rectPx,scale);
            if (!_overlay.HasToolbar && !session.LayoutLost)
            {
                if (!_keyboard.IsInstalled)
                {
                    MessageBox.Show("选区外无法放置工具条，快捷键也不可用。请重新框选，侧边至少留出 80 个逻辑像素。","窗拍");
                    Cancel();
                    return;
                }
                var answer = MessageBox.Show("选区外没有工具条空间。继续使用快捷键？\n在目标窗口按 A 向下、Shift+A 向上、Enter 完成、Esc 取消。\n取消后可重新框选，侧边留出空间。",
                    "窗拍 · 长截图",MessageBoxButton.OKCancel,MessageBoxImage.Information);
                if (answer != MessageBoxResult.OK) { Cancel(); return; }
                Interop.NativeMethods.DwmFlush();
            }
            _keyboard.Enabled = !session.LayoutLost;
            _ = PumpAsync(session,first);
        }
        catch (Exception ex)
        {
            Log.Error("长截图启动失败",ex);
            if (session == null) onCancel?.Invoke(); else if (_active == session) Cancel();
        }
    }

    private void Change(Session s, Mode mode, string hint)
    {
        s.AlignPending = false;
        s.IdleSamples = 0; s.NextSample = 0;
        s.Bridges.Clear(); s.Spare.Clear(); s.WarningDue = 0;
        s.Epoch++; s.Mode = mode; s.Pending.Clear(); s.LastSample = null;
        _overlay.SetVisualState(mode == Mode.Auto ? ScrollVisualState.AutoScrolling :
            mode == Mode.Paused ? ScrollVisualState.Warning : ScrollVisualState.Normal);
        _overlay.SetPaused(mode == Mode.Paused);
        _overlay.UpdateHint(hint);
    }

    private void ToggleAuto(int direction, bool usePointer)
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        if (s.Mode == Mode.Auto) { Change(s,Mode.Manual,"已停止自动滚动 · 可手动滚动"); return; }
        int x = s.Grab.ScreenX, y = s.Grab.ScreenY, w = s.Grab.Width, h = s.Grab.Height;
        int tx = x+w/2, ty = y+h*2/5;
        if (usePointer && Interop.NativeMethods.GetCursorPos(out var p) &&
            p.X >= x && p.X < x+w && p.Y >= y && p.Y < y+h)
        { tx = p.X; ty = p.Y; }
        s.Direction = direction;
        if (!s.Target.SelectPane(tx,ty) || !s.Target.Visible())
        {
            Change(s,Mode.Paused,"请露出原窗口 · 空格切回手动");
            return;
        }
        s.Reader = new ScrollPositionReader(tx,ty,new System.Windows.Rect(x,y,w,h));
        s.Anchor = s.Settled = null;
        s.AutoReady = false;
        Change(s,Mode.Auto,direction < 0 ? "正在向上滚动 · 保持选区可见" : "正在向下滚动 · 保持选区可见");
        s.Still = s.Distance = 0; s.Notches = 1;
    }

    private void Pause()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        if (s.Mode == Mode.Paused) Change(s,Mode.Manual,"手动滚动 · A 自动 · Enter 完成");
        else Change(s,Mode.Paused,"采集已暂停 · 空格继续");
    }

    private void Align()
    {
        if (_active is not { } s || s.Mode == Mode.Finish || s.LayoutLost) return;
        Change(s,Mode.Paused,"正在准备手动对齐…");
        s.AlignPending = true;
    }

    private async Task AlignAsync(Session s)
    {
        s.AlignPending = false;
        if (!s.Target.Visible()) { _overlay.UpdateHint("请露出原窗口后按 M"); return; }
        int epoch = s.Epoch;
        var frame = (await s.Grab.ReadAsync())!;
        if (_active != s || s.Epoch != epoch) return;
        if (!s.Target.Visible()) { _overlay.UpdateHint("请露出原窗口后按 M"); return; }
        var dy = ScrollAlignmentDialog.Choose(s.Engine.ReferenceFrame(),frame,s.Grab.Width,s.Grab.Height,s.Direction);
        if (_active != s || s.Epoch != epoch) return;
        if (dy == null) { _overlay.UpdateHint("未修改 · 空格继续"); return; }
        var result = await Task.Run(() => s.Engine.AppendConfirmed(frame,dy.Value));
        if (_active != s) return;
        await PreviewAsync(s,dy.Value < 0);
        if (_active == s && s.Epoch == epoch)
            _overlay.UpdateHint(result.Status == StitchStatus.HeightLimit ? "已达长度上限" : "已对齐 · 空格继续 · Ctrl+Z 撤销");
    }

    private void Undo()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        Change(s,Mode.Paused,"正在撤销…");
        s.Undos++;
    }

    private void Finish()
    {
        if (_active is not { } s || s.Mode == Mode.Finish) return;
        // Drain accepted candidates, but never append an unverified animation frame.
        s.Mode = Mode.Finish; s.Epoch++;
        _overlay.UpdateHint("正在生成长图…");
    }

    private async Task PumpAsync(Session s, byte[] first)
    {
        try
        {
            await SubmitAsync(s,first);
            while (_active == s)
            {
                if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
                if (s.LayoutLost)
                {
                    var choice = MessageBox.Show("显示器或缩放已变化，已停止滚动。是否保留已拼好的长图？\n选择“否”将取消本次截图。", "窗拍 · 长截图",
                        MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.Yes);
                    if (_active != s) return;
                    if (choice != MessageBoxResult.Yes) { Cancel(); return; }
                    s.LayoutLost = false;
                    s.Undos = 0;
                    Finish();
                }
                if (s.DelayedPreview is bool top && s.Mode != Mode.Finish && Environment.TickCount64 >= s.NextPreview)
                {
                    await PreviewAsync(s,top);
                    if (_active != s) return;
                }
                if (s.Undos > 0)
                {
                    s.Undos--;
                    bool undone = await Task.Run(() => { bool ok = s.Engine.Undo(); if (ok) s.Log.Undo(); return ok; });
                    if (_active != s) return;
                    _overlay.UpdateHint(undone ? "已撤销 · 回滚后按空格继续" : "没有可撤销的拼接 · 空格继续");
                    await PreviewAsync(s,true);
                }
                else if (s.AlignPending && s.Mode == Mode.Paused) await AlignAsync(s);
                else if (s.Pending.TryDequeue(out var frame)) await SubmitAsync(s,frame);
                else if (s.Mode == Mode.Finish)
                {
                    var bitmap = await Task.Run(() => { var image = s.Engine.Snapshot(); DumpIfRequested(image); return image; });
                    if (_active != s) return;
                    Stop();
                    try { s.Done(bitmap); } catch { s.Cancel?.Invoke(); throw; }
                    return;
                }
                else if (s.Mode == Mode.Auto)
                {
                    try { await AutoRoundAsync(s,s.Epoch); }
                    catch (Exception ex)
                    {
                        Log.Error("自动滚动已停止",ex);
                        if (_active == s && s.Mode == Mode.Auto) Change(s,Mode.Paused,"自动滚动失败 · 空格切回手动");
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
                            _overlay.UpdateHint("未接上 · M 手动对齐");
                        }
                    }
                    if (s.Pending.Count == 0)
                        await Task.Delay(s.Mode == Mode.Paused ? 40 : (int)Math.Clamp(s.NextSample-Environment.TickCount64,1,60));
                }
            }
        }
        catch (Exception ex) { Log.Error("长截图处理失败",ex); if (_active == s) Cancel(); }
    }

    private async Task SampleAsync(Session s)
    {
        long started = Environment.TickCount64;
        if (s.Pending.Count >= 2 || started < s.NextSample) return;
        if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
        if (s.LayoutLost) return;
        int epoch = s.Epoch;
        byte[]? pixels;
        try { pixels = await s.Grab.ReadAsync(s.LastSample,exact:true); }
        catch (InvalidOperationException)
        {
            if (_active != s || s.Epoch != epoch) return;
            CheckDisplays();
            if (s.LayoutLost) return;
            Change(s, Mode.Paused, "抓帧中断 · Enter 保留已拼内容");
            return;
        }
        if (_active != s || s.Epoch != epoch) return;
        // Bound continuous animated capture. Leave the dispatcher breathing
        // room after expensive GPU readback, with a short idle backoff.
        bool idle = pixels == null;
        s.IdleSamples = idle ? Math.Min(8,s.IdleSamples+1) : 0;
        long elapsed = Environment.TickCount64-started;
        s.NextSample = started + Math.Clamp(elapsed*2, s.IdleSamples >= 6 ? 48 : 24,60);
        if (pixels == null) return;
        s.LastSample = pixels;
        s.Pending.Enqueue(s.LastSample);
    }

    private async Task<StitchResult> SubmitAsync(Session s, byte[] frame, int direction = 0, int? estimate = null)
    {
        int epoch = s.Epoch, before = s.Engine.Height;
        var work = Task.Run(() =>
        {
            var result = s.Engine.AppendOwned(frame,direction,estimate);
            s.Log.Record(frame,s.Grab.Width,s.Grab.Height,direction);
            return result;
        });
        while (!work.IsCompleted && _active == s && s.Mode == Mode.Manual)
        {
            if (await Task.WhenAny(work,Task.Delay(_options.TimerIntervalMs)) == work) break;
            if (_active == s && s.Mode == Mode.Manual) await SampleAsync(s);
        }
        var r = await work;
        if (_active != s) return r;
        if (r.ContentHeight != before && s.Mode != Mode.Finish)
        {
            if (Environment.TickCount64 < s.NextPreview) s.DelayedPreview = r.Dy < 0;
            else await PreviewAsync(s,r.Dy < 0);
        }
        if (_active != s || s.Epoch != epoch) return r;
        if (r.Status == StitchStatus.HeightLimit) Change(s,Mode.Paused,"已达长度上限 · Enter 完成");
        else if (r.Status == StitchStatus.NoOverlap)
        {
            // Intermediate frames during a fling may not line up. Only warn on a
            // persistent failure, never overwrite a later successful prepend.
            if (s.Mode == Mode.Manual && s.WarningDue == 0) s.WarningDue = Environment.TickCount64 + 220;
        }
        else if (s.Mode == Mode.Manual)
        {
            s.WarningDue = 0;
            _overlay.SetVisualState(ScrollVisualState.Normal);
            _overlay.UpdateHint(r.ContentHeight > before && before > 0
                ? (r.Dy < 0 ? "已向上拼接 · Enter 完成" : "已向下拼接 · Enter 完成")
                : "手动滚动 · A 自动 · Enter 完成");
        }
        return r;
    }

    private async Task PreviewAsync(Session s, bool top)
    {
        s.DelayedPreview = null;
        s.NextPreview = Environment.TickCount64+85;
        _overlay.UpdateStatus($"{s.Grab.Width} × {s.Engine.Height} px");
        _overlay.SetUndo(s.Engine.CanUndo);
        if (!_overlay.HasPreview) return;
        var preview = await Task.Run(() => s.Engine.Snapshot(true));
        if (_active == s) _overlay.UpdatePreview(preview,s.Engine.Height,top);
    }

    private bool Current(Session s,int epoch) => _active == s && s.Epoch == epoch && s.Mode == Mode.Auto;

    private async Task<byte[]?> StableAsync(Session s,int epoch)
    {
        s.Settled = null;
        ScrollPosition? prior = null;
        byte[]? scratch = null;
        long start = Environment.TickCount64;
        var prev = (await s.Grab.ReadAsync(reuse:s.Spare.TryPop(out var buffer) ? buffer : null))!;
        if (!Current(s,epoch)) return null;
        int stable = 0;
        bool moved = s.AutoReady && !ScrollEngine.IsStill(prev,s.LastSample);
        long saved = start, lastProbe = start;
        int anchored = 0;
        while (Environment.TickCount64-start < _options.ConvergeTimeoutMs)
        {
            await Task.Delay(_options.StableSampleMs);
            if (Environment.TickCount64 >= s.NextDisplayCheck) CheckDisplays();
            if (!Current(s,epoch)) return null;
            if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
            if (scratch == null) s.Spare.TryPop(out scratch);
            var sample = await s.Grab.ReadAsync(prev,scratch);
            if (!Current(s,epoch)) return null;
            if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
            if (sample == null) stable++;
            else
            {
                stable = 0;
                long now = Environment.TickCount64;
                if (now-start >= 150 && now-lastProbe >= 50)
                {
                    var position = await s.Reader!.ReadAsync();
                    if (!Current(s,epoch)) return null;
                    if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
                    if (position.HasValue && position == prior && now-start >= 210)
                    {
                        s.Settled = position;
                        var settled = await s.Grab.ReadAsync(reuse:sample);
                        if (!Current(s,epoch)) return null;
                        if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
                        return settled;
                    }
                    prior = position;
                    bool quiet = await Task.Run(() => s.Engine.HasStableAnchors(prev,sample));
                    if (!Current(s,epoch)) return null;
                    if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
                    lastProbe = now;
                    anchored = quiet ? anchored+1 : 0;
                    if (anchored >= 2) return sample;
                }
                scratch = prev;
                if (s.AutoReady && moved && now-saved >= 40 && prev.Length <= 24*1024*1024)
                {
                    // Transfer the old buffer to the recovery queue. Only the
                    // displaced recent bridge may be recycled, never the first.
                    scratch = null;
                    if (s.Bridges.Count == 2)
                    {
                        var first = s.Bridges.Dequeue();
                        scratch = s.Bridges.Dequeue();
                        s.Bridges.Enqueue(first);
                    }
                    s.Bridges.Enqueue(prev);
                    saved = now;
                }
                prev = sample;
                moved = true;
            }
            // No motion yet: give a delayed renderer time to start. Once moving,
            // require a quiet streak instead of the old fixed 110 ms floor.
            if (stable >= _options.StableCountRequired && Environment.TickCount64-start >=
                (!s.AutoReady ? 45 : moved ? 55 : 175))
            {
                // Low-frame-rate GIFs can look still between animation ticks.
                if (!s.AutoReady || s.Anchor.HasValue)
                {
                    var reading = await s.Reader!.ReadAsync();
                    if (!Current(s,epoch)) return null;
                    if (!s.Target.Visible()) { Change(s,Mode.Paused,"窗口移动或被遮挡 · 已暂停"); return null; }
                    s.Settled = reading;
                }
                return prev;
            }
        }
        if (Current(s,epoch)) Change(s,Mode.Paused,"画面未稳定 · M 手动对齐");
        return null;
    }

    private async Task AutoRoundAsync(Session s,int epoch)
    {
        if (!s.AutoReady)
        {
            var initial = await StableAsync(s,epoch);
            if (initial == null) return;
            // A first animated frame still needs a matching stationary gutter.
            var aligned = await SubmitAsync(s,initial,0,s.Settled.HasValue ? 0 : null);
            if (!Current(s,epoch)) return;
            if (aligned.Status == StitchStatus.NoOverlap) { Change(s,Mode.Paused,"请回滚或按 M 手动对齐"); return; }
            s.Anchor = s.Settled;
            s.LastSample = initial;
            s.AutoReady = true;
        }
        while (s.Bridges.TryDequeue(out var unused))
            if (s.Spare.Count < 2) s.Spare.Push(unused);
        CheckDisplays();
        if (!Current(s,epoch)) return;
        if (!s.Target.Scroll(s.Notches,s.Direction))
        {
            Change(s,Mode.Paused,"无法后台滚动 · 空格切回手动");
            return;
        }
        var next = await StableAsync(s,epoch);
        if (next == null) return;
        if (ScrollEngine.IsStill(next,s.LastSample))
        {
            if (++s.Still >= _options.EndRoundsRequired) Change(s,Mode.Paused,
                s.Distance == 0 ? "未滚动 · 在目标栏按 A 或 Shift+A" : "画面未移动，可能已到底 · Enter 完成");
            return;
        }
        int? estimate = s.Settled is { } end ? s.Anchor?.Estimate(end) : null;
        var r = await SubmitAsync(s,next,s.Direction,estimate);
        if (!Current(s,epoch)) return;
        bool recovered = false;
        int advanced = 0;
        if (r.Status == StitchStatus.NoOverlap)
        {
            // Recover a large jump using only independently verified intermediate
            // frames. Never inject extra wheel events to guess the missing offset.
            while (s.Bridges.TryDequeue(out var bridge))
            {
                var mid = await SubmitAsync(s,bridge,s.Direction);
                if (!Current(s,epoch)) return;
                if (mid.Status != StitchStatus.Ok || mid.Dy == 0) continue;
                s.Anchor = null; // The intermediate frame has no corresponding UIA sample.
                advanced += Math.Abs(mid.Dy);
                recovered = true;
                r = await SubmitAsync(s,next,s.Direction);
                if (!Current(s,epoch)) return;
                if (r.Status == StitchStatus.Ok) break;
            }
            if (r.Status == StitchStatus.NoOverlap)
            {
                await Task.Delay(65);
                if (!Current(s,epoch)) return;
                var retry = await StableAsync(s,epoch);
                if (retry == null) return;
                next = retry;
                estimate = s.Settled is { } retried ? s.Anchor?.Estimate(retried) : null;
                r = await SubmitAsync(s,next,s.Direction,estimate);
                if (!Current(s,epoch)) return;
                recovered = true;
            }
        }
        if (r.Status != StitchStatus.Ok)
        { Change(s,Mode.Paused,"未接上 · M 手动对齐"); return; }
        advanced += Math.Abs(r.Dy);
        if (advanced != 0) s.Anchor = s.Settled;
        s.LastSample = next;
        if (advanced == 0)
        {
            if (++s.Still >= _options.EndRoundsRequired) Change(s,Mode.Paused,"无位移 · 请检查方向或滚动区域");
            return;
        }
        s.Still = 0;
        s.Distance += advanced;
        if (s.Distance >= s.Grab.Height*_options.MaxScreensForAutoScroll)
        { Change(s,Mode.Paused,"已达单轮上限 · A 继续"); return; }
        // Conservative when fixed toolbars consume most of the actual overlap.
        int target = recovered ? 1 : (int)Math.Round(Math.Min(s.Grab.Height*.40,
            (r.OverlapRows+advanced)*.44)*s.Notches/advanced);
        s.Notches = Math.Clamp(target,1,Math.Min(4,s.Notches+1));
    }

    private void Cancel() { var s = _active; Stop(); s?.Cancel?.Invoke(); }
    private void Stop()
    {
        var s = _active; _active = null; _keyboard.Enabled = false;
        s?.Grab.Dispose(); _overlay.Close();
    }
    public void Dispose() { Stop(); _keyboard.Dispose(); _overlay.Dispose(); }

    // ---------------- 结束 ----------------

    /// <summary>
    /// 成品图落盘（调试用，默认关闭）。
    ///
    /// 设了环境变量 <c>SILLSHOT_DUMP_LONG</c>（值为目录）时才写文件。
    /// 存在理由：长图平时只挂在绳子上、不落盘，出了问题没法逐像素核对。
    /// 这个出口让「边框有没有被截进去」「哪里重复了」可以直接量出来。
    /// </summary>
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
