namespace Sillshot.ScrollCapture;

using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core.ScrollCapture;
using Sillshot.Diagnostics;
using Sillshot.Interop;

/// <summary>自动滚动的结束原因。</summary>
public enum AutoEnd { ReachedEnd, NotScrollable, Aborted, Failed }

/// <summary>
/// 长截图流程（v0.4.0）：手动滚动时持续抓帧拼接，按 A 进入自动滚动。
///
/// 这是**异步**流程：Start 铺开覆盖层就返回，成品图经 onShot 回来，取消经 onCancel。
/// </summary>
public sealed class ScrollCaptureRunner : IDisposable
{
    private readonly ScrollOverlay _overlay = new();
    private readonly ScrollCaptureOptions _options = new();
    private readonly int _defaultMaxCanvasHeight;

    /// <summary>最近一次 Append 的滑动平均耗时（毫秒）；-1 表示还没有样本。</summary>
    private double _appendCostMs = -1;

    /// <summary>当前生效的抓帧间隔（毫秒），用于判断是否需要重建定时器。</summary>
    private int _currentTickMs;

    /// <summary>
    /// 画面连续「完全没变」的跳数（v0.5.11）。
    ///
    /// 达到 <see cref="StableTicksBeforeStitch"/> 才认为「滚动已经落地」，此时才拼接。
    /// 这与 v0.5.7 的 stable gate **语义不同**：
    /// - v0.5.7 用它**阻止滚动中拼接**，导致两帧间隔大到没有重叠 → 永远拼不上
    /// - v0.5.11 用它**确认滚动动画结束**，此时两帧位移恰好是一整格（170px），
    ///   重叠 73%，匹配稳且内容完整
    /// </summary>
    private int _stableTickCount;

    /// <summary>
    /// 当前这次「滚动落地」是否已经拼过（v0.5.11）。
    ///
    /// 滚动停下后画面会持续不变，如果不记住「已经拼过」，
    /// 每次到达稳定阈值都会再 Append 一次同一帧 —— 拼接器虽然会判 dy==0 拒绝，
    /// 但那样每 120ms 白跑一次完整匹配。这个标志让静止期间彻底零开销。
    /// </summary>
    private bool _stitchedCurrentStop;

    /// <summary>
    /// 静止后需要连续几跳完全不变，才认为「滚动已落地」（v0.5.11）。
    ///
    /// **只影响「停下后补拼最后一段」的时机，不参与滚动中的拼接决策**。
    /// 取 3：30ms 间隔下约 90ms。太小会把滚动中的短暂停顿误判成落地，
    /// 太大则快速滚动时攒不满（实测取 4 时快速场景一帧不拼）。
    /// </summary>
    private const int StableTicksBeforeStitch = 3;

    private FrameGrabber? _grabber;
    private Stitcher? _stitcher;
    private DispatcherTimer? _manualTimer;
    private DispatcherTimer? _autoDelay;

    private Action<BitmapSource>? _onShot;
    private Action? _onCancel;

    private byte[]? _frameBuffer;
    private ulong[]? _lastFingerprints;
    private bool _autoRunning;
    private int _step;
    private int _endRounds;

    /// <summary>自动滚动已跑轮数（保险计数）。</summary>
    private int _autoRounds;

    /// <summary>本轮注入滚轮后画面是否完全没变（= 到底的唯一可靠证据）。</summary>
    private bool _screenFrozen;

    /// <summary>单轮最多注入多少格滚轮，防止标定失准时一次滚过好几屏。</summary>
    private const int MaxNotchesPerRound = 12;

    /// <summary>自动滚动期间的光标接管（整个会话只持有一个，中途释放会打断滚轮路由）。</summary>
    private CursorTakeover? _autoTakeover;

    /// <summary>
    /// 自动滚动累计已滚动的像素（v0.5.8）。用于 MIUI 式的「滚够 8 屏就收工」判断。
    /// </summary>
    private int _autoScrolledPx;

    /// <summary>本轮实际发出的滚轮格数，用于「拼不上时回退」。</summary>
    private int _lastSentNotches;


    /// <summary>
    /// 自动滚动连续未匹配的次数（v0.5.22）。
    /// 达到阈值判定「这段内容无法可靠拼接」，收工而不是死循环。
    /// </summary>
    private int _autoNoMatchStreak;

    /// <summary>
    /// 自动滚动的总距离上限（像素，v0.5.8）= 帧高 × <see cref="ScrollCaptureOptions.MaxScreensForAutoScroll"/>。
    /// </summary>
    private int _autoDistanceCapPx;

    /// <summary>自动滚动最多跑多少轮，到点强制收工。</summary>
    private const int _autoRoundCap = 120;

    /// <summary>
    /// 每格滚轮实际滚多少像素（实测标定）。初始 0 表示尚未标定，首轮用保守值。
    /// 不同程序差别很大：记事本一行约 22px，浏览器一次可能滚好几行。
    /// </summary>
    private double _pxPerNotch;

    /// <summary>
    /// 全局键盘钩子：长截图期间截住 A / Enter / Esc。
    /// 用户必然会把光标移到下面的窗口去滚动，那时工具条就失去焦点——
    /// 只靠窗口焦点的话，按 A 会被下面那个程序当成文本输入（实测敲进了记事本）。
    /// </summary>
    /// <summary>实时缩略预览节流状态：避免 30ms 抓帧循环频繁生成位图拖慢滚动。</summary>
    private long _lastPreviewTick;
    private int _lastPreviewHeight;
    private const long PreviewIntervalMs = 260;

    private void RefreshPreview(bool force = false)
    {
        if (_stitcher is null || _stitcher.ContentHeight <= 0) return;
        var h = _stitcher.ContentHeight;
        if (!force && h == _lastPreviewHeight) return;
        var now = Environment.TickCount64;
        if (!force && now - _lastPreviewTick < PreviewIntervalMs) return;

        try
        {
            var bmp = _stitcher.ToBitmap();
            if (bmp is null) return;
            _lastPreviewTick = now;
            _lastPreviewHeight = h;
            _overlay.UpdatePreview(bmp);
        }
        catch (Exception ex)
        {
            Log.Debug($"刷新长截图实时预览失败：{ex.GetType().Name}");
        }
    }

    private readonly ScrollKeyboardHook _keyboard = new();

    public ScrollCaptureRunner()
    {
        _defaultIgnoreTopRatio = _options.IgnoreTopRatio;
        _defaultIgnoreBottomRatio = _options.IgnoreBottomRatio;
        _defaultMaxCanvasHeight = _options.MaxCanvasHeight;

        _overlay.Confirmed += OnConfirmed;
        _overlay.Cancelled += OnCancelled;
        _overlay.AutoRequested += OnAutoRequested;

        // 两个来源都接：工具条有焦点时走它，没焦点时走全局钩子。
        // 三个处理函数内部都有重入保护，重复触发不会出错。
        _keyboard.AutoRequested += OnAutoRequested;
        _keyboard.Confirmed += OnConfirmed;
        _keyboard.Cancelled += OnCancelled;
    }

    public void Dispose()
    {
        Stop(invokeCancel: false);
        _keyboard.Dispose();
    }

    public void Start(Int32Rect rectPx, double scale, Action onShot, Action? onCancel)
        => StartCore(rectPx, scale, onShot, onCancel);

    public void Start(Int32Rect rectPx, double scale, Action<BitmapSource> onShot, Action? onCancel)
        => StartCore(rectPx, scale, onShot, onCancel);

    private void StartCore(Int32Rect rectPx, double scale, Delegate onShot, Action? onCancel)
    {
        Stop(invokeCancel: false);

        if (rectPx.Width < 32 || rectPx.Height < 32)
        {
            Log.Info($"长截图选区太小：{rectPx.Width}x{rectPx.Height}");
            onCancel?.Invoke();
            return;
        }

        _onShot = BitmapHandler(onShot);
        _onCancel = onCancel;
        _options.MaxCanvasHeight = ScrollGeometry.MaxCanvasHeight(rectPx.Width, _defaultMaxCanvasHeight);

        try
        {
            _grabber = new FrameGrabber(rectPx.X, rectPx.Y, rectPx.Width, rectPx.Height);
            _stitcher = new Stitcher(rectPx.Width, _options);
            _frameBuffer = new byte[rectPx.Width * rectPx.Height * 4];
        }
        catch (Exception ex)
        {
            Log.Error("创建长截图抓帧器失败", ex);
            Stop(invokeCancel: true);
            return;
        }

        _overlay.Show(rectPx, scale);
        _keyboard.Enabled = true;   // 长截图期间接管 A / Enter / Esc
        _overlay.UpdateStatus("已抓首帧…");

        _manualTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(_options.TimerIntervalMs)
        };
        _manualTimer.Tick += OnManualTick;
        _manualTimer.Start();

        Log.Info($"长截图开始 {rectPx.Width}x{rectPx.Height}px @ ({rectPx.X},{rectPx.Y})");
    }

    /// <summary>
    /// 自适应抓帧间隔（v0.5.6）。
    ///
    /// 原来固定 30ms 一跳。问题在于单次 Append 的耗时**不确定**：
    /// 正常走行哈希是几毫秒，但走到 ORB 兜底（提取 2500 个特征 + 得分候选）
    /// 可能上百毫秒。此时 30ms 的定时器会不断积压，表现为「频繁上下滚就卡顿」。
    ///
    /// 做法：记录最近若干次 Append 的耗时，慢了就把间隔拉长。
    /// - 快（< 40ms）：回到基础间隔，保证灵敏
    /// - 慢（> 120ms）：间隔拉到 200ms 以上，给 UI 线程喘息
    ///
    /// 用**滑动平均**而不是单次值：单次抖动（GC、系统调度）不该改变节奏。
    /// </summary>
    private void AdaptTickInterval(long lastAppendMs)
    {
        if (_manualTimer is null) return;

        // 指数滑动平均：新值权重 0.3，避免单次抖动改变节奏
        _appendCostMs = _appendCostMs < 0
            ? lastAppendMs
            : _appendCostMs * 0.7 + lastAppendMs * 0.3;

        var baseMs = _options.TimerIntervalMs;

        // 目标：单次 Append 不超过基础间隔的 2 倍，否则降频
        var targetMs = _appendCostMs < 40
            ? baseMs
            : (int)Math.Min(500, Math.Max(baseMs, _appendCostMs * 2.5));

        if (Math.Abs(targetMs - _currentTickMs) < 5) return;   // 变化太小不必重建

        _currentTickMs = targetMs;
        _manualTimer.Interval = TimeSpan.FromMilliseconds(targetMs);

        if (targetMs > baseMs)
        {
            Log.Debug($"长截图：帧耗时 {_appendCostMs:F0}ms，抓帧间隔调到 {targetMs}ms");
        }
    }

    /// <summary>
    /// 按**滚动速度**调整抓帧间隔（v0.5.13）。
    ///
    /// 用户不是匀速滚的：可能先慢慢看，然后猛地一甩。
    /// 固定 30ms 采样在「猛甩」时会漏掉整屏 —— 上一帧还在 A 处，
    /// 下一帧已经跳到 A+两屏，两帧没有重叠，直接 NoOverlap 丢一段。
    ///
    /// 判据是**实测 dy**（拼接器给出的真实位移）：
    /// - dy 小（&lt; 帧高 5%）：滚得慢，30ms 足够，甚至不必更快
    /// - dy 大（&gt; 帧高 15%）：滚得快，缩短间隔以提高采样率
    /// - dy 极大（&gt; 帧高 30%）：已经接近「一帧跨一屏」，立刻用最小间隔
    ///
    /// 下限 12ms：再快也没有意义（BitBlt + 行哈希本身就要几毫秒），
    /// 而且会把 UI 线程占满。上限沿用耗时自适应给的值。
    ///
    /// **不改上限**：如果 Append 本身很慢（复杂页面走 ORB 兜底要上百毫秒），
    /// 强行加快采样只会让帧堆积，反而更卡。所以取两者较小值。
    /// </summary>
    private void AdaptTickIntervalForScrollSpeed(int dy, int frameHeight)
    {
        if (_manualTimer is null || frameHeight <= 0) return;

        var ratio = Math.Abs(dy) / (double)frameHeight;

        // 目标间隔：滚得越快，采得越密
        int wantMs;
        if (ratio < 0.05) wantMs = _options.TimerIntervalMs;          // 慢滚：基础间隔
        else if (ratio < 0.15) wantMs = 12;                            // 中速
        else if (ratio < 0.30) wantMs = 10;                            // 快滚
        else wantMs = MinTickMs;                                       // 猛甩

        // 不能比「帧耗时决定的间隔」更快——那会造成帧堆积
        var costFloor = _appendCostMs < 0
            ? _options.TimerIntervalMs
            : (int)Math.Min(500, Math.Max(MinTickMs, _appendCostMs * 1.5));

        var targetMs = Math.Max(wantMs, costFloor);

        if (Math.Abs(targetMs - _currentTickMs) < 3) return;

        _currentTickMs = targetMs;
        _manualTimer.Interval = TimeSpan.FromMilliseconds(targetMs);

        Log.Debug($"长截图：dy={dy}/{frameHeight}（{ratio:P1}）→ 抓帧间隔 {targetMs}ms");
    }

    /// <summary>抓帧间隔下限（毫秒）。再快没必要，且会占满 UI 线程。</summary>
    private const int MinTickMs = 8;

    /// <summary>
    /// 固定区是否已学准并锁定（v0.5.17）。
    ///
    /// 长截图期间窗口布局不变，固定区只该学一次。
    /// 之前每次检测都覆盖，值随滚动位置波动（0%/8%/15%/33%...），
    /// 而拼接是边滚边贴的 —— 在学到正确值之前输入框已被复制进画布，
    /// 之后再调也补不回来。所以学到就锁死。
    /// </summary>
    private bool _fixedRegionLocked;

    /// <summary>本会话开始时的固定区默认值，会话结束时用它复位。</summary>
    private double _defaultIgnoreTopRatio;
    private double _defaultIgnoreBottomRatio;

    /// <summary>
    /// 数「从帧尾往上连续不变」的行数（v0.5.16）。
    ///
    /// 这是判断底部固定区**最强、最简单**的证据：输入框、工具栏、状态栏
    /// 在滚动时逐像素不变，而滚动区的每一行都会变。
    /// 直接数尾巴，不需要知道 dy、不需要拼接成功，冷启动那一刻就能用。
    /// </summary>
    private static int CountStaticTail(byte[] prev, byte[] cur, int w, int h, int rightPixels)
    {
        var xEnd = Math.Max(1, w - rightPixels);
        const int step = 4;
        const int threshold = 8;
        var count = 0;

        var rowBytes = w * 4;
        for (var y = h - 1; y >= 0; y--)
        {
            var rowStart = y * rowBytes;
            long sum = 0;
            var samples = 0;
            for (var x = 0; x < xEnd; x += step)
            {
                var i = rowStart + x * 4;
                sum += Math.Abs(prev[i] - cur[i]);
                sum += Math.Abs(prev[i + 1] - cur[i + 1]);
                sum += Math.Abs(prev[i + 2] - cur[i + 2]);
                samples += 3;
            }
            if (samples == 0 || sum / samples >= threshold) break;
            count++;
        }
        return count;
    }

    /// <summary>onShot 有两个重载（Action 与 Action&lt;BitmapSource&gt;），统一成后者。</summary>
    private static Action<BitmapSource>? BitmapHandler(Delegate d) => d switch
    {
        Action<BitmapSource> withImage => withImage,
        Action _ => _ => { },          // 只关心副作用（如 AcceptCapture 内部落库）
        _ => null,
    };

    // ---------------- 手动模式 ----------------

    /// <summary>
    /// 用「上一帧 vs 当前帧」的差分自动检测顶/底固定区域（v0.5.4，v0.5.12 修死锁）。
    ///
    /// 为什么值得做：网页顶部有标题栏、聊天窗口底部有输入框，这两块滚动时完全不动。
    /// 写死比例（IgnoreTopRatio=0.12）只能碰运气——顶栏可能是 8% 也可能是 20%，
    /// 底栏更是从来没排除过。差分能直接测出「哪几行在两帧之间一点没变」，
    /// 那就是固定区域。
    ///
    /// ⚠ v0.5.12 修掉一个死锁：
    ///
    /// 原来只在 `Status == Ok && dy != 0` 时调用本方法。而固定底栏（微信输入框）
    /// 恰恰会让匹配失败产生 NoOverlap —— 于是检测永远轮不到执行：
    /// <code>
    /// 底栏没排除 → 匹配粘在底栏上 → NoOverlap → 不触发检测 → 底栏永远不排除
    /// </code>
    /// 实测真实微信（41 帧）：28 帧 NoOverlap，检测触发 0 次，最终只拼出 1.75x。
    ///
    /// 现在 <paramref name="dy"/> 传 0 时走 <see cref="FixedRegionDetector.DetectStatic"/>，
    /// 用纯行差分识别固定区，**不需要知道位移**。这样 NoOverlap 也能推进检测。
    ///
    /// 失败时**保持原值**，让固定比例继续兜底。宁可退回旧行为，也不能写进一个坏结果。
    /// </summary>
    private void TryUpdateFixedRegions(int dy, byte[]? prevOverride = null)
    {
        if (_options is null || _stitcher is null || _frameBuffer is null) return;
        if (_grabber is null) return;

        try
        {
            // prevOverride：NoOverlap 时 LastFrame 已被替换成当前帧，
            // 必须用 Stitcher.PreviousFrame 才能拿到「刚才比较的那一帧」。
            var prev = prevOverride ?? _stitcher.LastFrame;
            if (prev is null) return;

            var w = _grabber.Width;
            var h = _grabber.Height;
            var right = (int)(w * 0.06);   // 右侧滚动条不参与

            // dy 已知 → 用带位移的精确检测；dy 未知（NoOverlap）→ 用静态差分
            var detected = dy != 0
                ? FixedRegionDetector.Detect(prev, _frameBuffer, w, h, dy, leftPixels: 0, rightPixels: right)
                : FixedRegionDetector.DetectStatic(prev, _frameBuffer, w, h, leftPixels: 0, rightPixels: right);

            // v0.5.16：检测器判无效时，仍然用「帧尾连续不变行」兜一个底部固定区。            //
            // 为什么必须兜：微信/QQ 的输入框常常占掉帧下部一大块，
            // 这时 top+bottom 很容易超过 3/4（或接近整帧），检测器按既有约定
            // 返回无效。而输入框顶部的分隔线（实测 247/222/244 三行）
            // 一旦没被排除，就会**每贴一帧复制一条**，
            // 在长图里表现为精确每 dy 一条、横贯全宽的灰色横线。
            //
            // 兜底只在检测器无效时生效，且只用「从帧尾往上连续不变」这一条
            // 最强证据，幅度限制在帧高 1/3 以内，不会把可滚动区吃光。
            if (!detected.Valid)
            {
                var tail = CountStaticTail(prev, _frameBuffer, w, h, right);

            // v0.5.17 诊断：把「传入检测器的两帧到底差多少」量出来。
            // 如果 prev 与 _frameBuffer 几乎相同（差值全 0），说明拿到的是同一帧，
            // 那所有固定区检测都是无效的 —— 这能直接定位到根因。
            if (Environment.GetEnvironmentVariable("SILLSHOT_DUMP_LONG") is { } dumpDir17)
            {
                try
                {
                    var rowBytes = w * 4;
                    var diffRows = 0;
                    for (var yy = 0; yy < h; yy++)
                    {
                        var off = yy * rowBytes;
                        var differ = false;
                        for (var xx = 0; xx < (w - right) * 4; xx += 16)
                        {
                            if (prev[off + xx] != _frameBuffer[off + xx]) { differ = true; break; }
                        }
                        if (differ) diffRows++;
                    }
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(dumpDir17, "tail-probe.txt"),
                        $"h={h} tail={tail} 两帧不同的行数={diffRows} dy={dy}\n");
                }
                catch { }
            }
                if (tail >= 3 && tail <= h / 3)
                {
                    var tailRatio = (double)tail / h;
                    if (tailRatio > _options.IgnoreBottomRatio)
                    {
                        _options.IgnoreBottomRatio = tailRatio;
                        Log.Debug($"固定区兜底：检测器无效，用帧尾连续不变 {tail} 行 " +
                                  $"({tailRatio:P1}) 作为底部固定区");
                    }
                }
                return;
            }

            var (topRatio, bottomRatio) = FixedRegionDetector.ToRatios(detected, h);

            // v0.5.17：**一次学准就锁死**。
            //
            // 实测发现的问题是：检测值会随滚动位置波动（0%/8%/15%/33%/39%...），
            // 而拼接是**边滚边贴**的 —— 在学到正确值之前，输入框分隔线
            // 已经被复制进画布了，之后再怎么调也补不回来。
            //
            // 长截图期间窗口布局是固定的（用户不会在截图途中改窗口大小），
            // 所以固定区只该学一次。取「第一次可信检测」的结果锁定，
            // 后续不再覆盖，避免波动把已经从画布上抹不掉的错误又带回来。
            if (_fixedRegionLocked) return;

            var changed = false;

            if (topRatio > 0.005 && topRatio <= 0.35)
            {
                _options.IgnoreTopRatio = Math.Min(topRatio, 0.35);
                changed = true;
            }

            if (bottomRatio > 0.02 && bottomRatio <= 0.45)
            {
                _options.IgnoreBottomRatio = Math.Min(bottomRatio, 0.45);
                changed = true;
            }

            if (changed)
            {
                // 两侧都拿到像样的值才锁死；只学到一侧时继续观察。
                if (topRatio > 0.02 && bottomRatio > 0.02)
                {
                    _fixedRegionLocked = true;
                }
                Log.Debug($"长截图：固定区 顶={_options.IgnoreTopRatio:P1} 底={_options.IgnoreBottomRatio:P1}" +
                          $"（本次 顶={topRatio:P1} 底={bottomRatio:P1} / {detected.TopRows}+{detected.BottomRows} 行，" +
                          $"帧高 {h}，dy={dy}，锁定={_fixedRegionLocked}）");
            }

            if (changed)
            {
                Log.Debug($"长截图：自动检测固定区 顶={_options.IgnoreTopRatio:P1} 底={_options.IgnoreBottomRatio:P1}" +
                          $"（本次 顶={topRatio:P1} 底={bottomRatio:P1} / {detected.TopRows}+{detected.BottomRows} 行，帧高 {h}，dy={dy}）");
            }
        }
        catch (Exception ex)
        {
            // 检测失败不影响拼接主流程
            Log.Debug($"长截图：固定区检测失败 {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 抓一帧到缓冲区（v0.5.7）。
    ///
    /// **不再隐藏/恢复浮层**。v0.5.6 用了「抓前 Hide、抓后 Show」，
    /// 在 30ms 的抓帧周期里等于每秒把界面藏了又显示 30 次——
    /// 用户看到的就是持续闪烁，而且每次 Visibility 变更都要重新布局 + 重绘，
    /// 这才是「只要滚动就卡」的主因。
    ///
    /// 现在只靠 <see cref="Interop.WindowCaptureExclusion"/>：
    /// 在窗口创建时一次性设置 <c>WDA_EXCLUDEFROMCAPTURE</c>，
    /// 之后 BitBlt 永远抓不到它，**零运行时开销、零闪烁**。
    ///
    /// 万一系统的 SetWindowDisplayAffinity 不生效（老系统/特殊驱动），
    /// 代价是浮层可能出现在长图里——但那比每秒闪 30 次好得多，
    /// 而且用户能从长图里看出问题、关掉提示再截。
    /// </summary>
    private void GrabFrame(byte[] destination)
    {
        if (_grabber is null) return;
        _grabber.GrabInto(destination);
    }

    /// <summary>
    /// 手动模式的一次抓帧（v0.5.9 重写）。
    ///
    /// ═══════════════════════════════════════════════════════════════
    /// v0.5.7/v0.5.8 的设计是错的，这里说清为什么
    /// ═══════════════════════════════════════════════════════════════
    ///
    /// 那两版的做法是「画面动了就 return，只有连续 3 跳没动才 Append」。
    /// 出发点是省 CPU：滚动期间不跑拼接。但它有一个致命的逻辑倒置：
    ///
    /// <code>
    /// 滚动中 → 不 Append → _lastFrame 停在滚动开始那一刻
    /// 停下后 → 才 Append → 拿「滚动前」和「滚动后」两帧比对
    /// 而这两帧之间内容位移已经超过一整屏 → 毫无重叠 → 必然 NoOverlap
    /// </code>
    ///
    /// 实测日志（2026-11-12 11:35:30~39）：连续 45 次
    /// `est.Outcome=Motion dy=1 conf=0.996 ref=1824 matched=1767`
    /// —— dy=1 说明两帧几乎完全相同，可它仍在反复穷举整个拼接链路；
    /// 40 秒只拼出 5 屏（1850x6220 / 帧高 1203）。
    ///
    /// **QQ / 微信长截图不是这么做的**。它们在滚动过程中**持续追帧**：
    /// 相邻两帧只差几行到几十行，重叠极大，行哈希一撞就中，
    /// 于是每帧都能稳稳贴上去。开销靠「跳帧 + 廉价预筛」控制，
    /// 而不是靠「等画面静止」来 gate。
    ///
    /// ═══════════════════════════════════════════════════════════════
    /// v0.5.9 的做法
    /// ═══════════════════════════════════════════════════════════════
    ///
    /// 1. **滚动中照样拼**，每帧都尝试。位移小 → 重叠大 → 必然匹配成功。
    /// 2. **廉价预筛**：先用横带指纹判断「这一帧是不是和上一帧一模一样」，
    ///    一样就跳过（省掉一次完整 Append）。这个判断只要几毫秒。
    /// 3. **自适应降频**：Append 太慢时拉长抓帧间隔（保留 v0.5.6 的 AdaptTickInterval）。
    /// 4. **静止补拼**：画面停住后再补一次 Append，把最后那一小段也收进来
    ///    （如果上一步已经拼过同一帧，这里会因为指纹相同而被跳过）。
    /// </summary>
    private void OnManualTick(object? sender, EventArgs e)
    {
        if (_autoRunning) return;   // 自动模式期间不重复抓
        if (_grabber is null || _stitcher is null || _frameBuffer is null) return;

        try
        {
            GrabFrame(_frameBuffer);

            // 廉价预筛：只算一条横带（高约 H/8）的指纹，用来判断
            // 「这一帧和上一帧是不是同一幅画面」。
            //
            // 位置取 H/4 起、高 H/8 的那条：避开顶部标题栏（那里常年不动，
            // 用它判断会一直判「没动」）和底部输入框，选真正会滚动的中上区。
            var bandH = Math.Max(8, _grabber.Height / 8);
            var bandTop = Math.Max(0, _grabber.Height / 4);
            if (bandTop + bandH > _grabber.Height) bandH = _grabber.Height - bandTop;

            var band = RowHash.ComputeRowFingerprints(
                _frameBuffer, _grabber.Width, bandTop, bandTop + bandH, (int)(_grabber.Width * 0.06));

            var sameAsLast = _lastFingerprints is not null && band.SequenceEqual(_lastFingerprints);
            var isFirstFrame = _stitcher.ContentHeight == 0;

            // ── v0.5.12：滚动中照拼，但**只在画面真正停下来时才消费一次** ──
            //
            // 走过的弯路都记在这里，避免以后重犯：
            //
            // v0.5.7「滚动期间完全不拼」→ 用户滚一屏，两帧间隔一整屏，无重叠，永远拼不上。
            // v0.5.11「只在稳定后拼」→ 用户持续滚时永远等不到稳定，一次都不拼。
            //
            // 两个极端都错。真正的约束是**采样与拼接各自要什么**：
            //   - 稳定后才能拿到「这一格已经走完」的完整位移（170px，重叠 73%）
            //   - 但持续滚动时也必须有机会拼，否则整段丢失
            //
            // 所以改成：**画面变了就拼**（位移可能不完整，但重叠大、必能匹配），
            // 同时**静止时再补一次**（把最后那段完整位移收进来）。
            // 拼接器自己会拒绝 dy==0 / 无重叠的帧，不会产生重复内容。
            //
            // 关键改动：**不再用 stable gate 阻止滚动中拼接**，只把它当作
            // 「静止后补拼」的触发条件。
            if (!isFirstFrame && sameAsLast)
            {
                // 画面没变：静止期。若这一轮「滚动落地」已消费过就跳过，
                // 否则说明刚停下，补拼一次以收进最后那段位移。
                if (_stitchedCurrentStop)
                {
                    _overlay.UpdateStatus($"已拼 {_stitcher.ContentHeight} px");
                    return;
                }
                if (++_stableTickCount < StableTicksBeforeStitch)
                {
                    _overlay.UpdateStatus($"滚动中…已拼 {_stitcher.ContentHeight} px");
                    return;
                }
                // 稳定够久 → 往下执行补拼
            }
            else if (!sameAsLast)
            {
                // 画面在动：清零稳定计数，**继续往下拼**
                // （v0.5.11 这里 return 了，导致持续滚动时永不拼接）
                _stableTickCount = 0;
                _stitchedCurrentStop = false;
            }

            _lastFingerprints = band;

            var appendWatch = System.Diagnostics.Stopwatch.StartNew();
            var result = _stitcher.Append(_frameBuffer);
            appendWatch.Stop();
            AdaptTickInterval(appendWatch.ElapsedMilliseconds);

            // v0.5.13：按实测位移调整采样率。
            // 只在拼成功时采信 dy（失败时 dy 恒为 0，没有信息量）。
            if (_stitcher.ContentHeight > 0)
            {
                AdaptTickIntervalForScrollSpeed(result.Dy, _grabber.Height);
            }

            // 这一轮「滚动落地」已经消费掉了，静止期间不再重复拼
            _stitchedCurrentStop = true;
            _stableTickCount = 0;

            // v0.5.10 诊断：逐帧记录拼接结果与耗时。
            // 没有这条日志就判断不了「拼出来的图偏短」到底是
            // 「匹配失败丢帧」还是「抓帧频率跟不上滚动」——
            // 前者看 Status，后者看相邻两帧的 dy 是否明显大于帧高。
            Log.Debug($"长截图帧：{result.Status} dy={result.Dy} 重叠={result.OverlapRows} " +
                      $"耗时={appendWatch.ElapsedMilliseconds}ms 内容={_stitcher.ContentHeight} " +
                      $"间隔={_currentTickMs}ms");

            // v0.5.4：拼成功且有位移时，用这两帧的差分**自动检测**顶/底固定区域。
            //
            // ⚠ v0.5.12：必须传 Stitcher.PreviousFrame，不能让它内部读 LastFrame。
            // Append 返回后 LastFrame 已经是**当前帧**，拿它跟 _frameBuffer（也是当前帧）
            // 做差分恒为 0 —— 检测器看到「全帧都不变」直接判无效。
            // 这就是这个功能从 v0.5.4 起就一直没真正生效的原因。
            if (_options.EnableAutoFixedRegion && result.Status == StitchStatus.Ok && result.Dy != 0)
            {
                TryUpdateFixedRegions(result.Dy, _stitcher.PreviousFrame);
            }
            switch (result.Status)
            {
                case StitchStatus.FirstFrame:
                    _overlay.SetVisualState(ScrollVisualState.Normal);
                    _overlay.UpdateStatus($"已抓首帧（{_stitcher.ContentHeight} px）");
                    RefreshPreview(force: true);
                    break;

                case StitchStatus.Ok:
                    _overlay.SetVisualState(_autoRunning ? ScrollVisualState.AutoScrolling : ScrollVisualState.Normal);
                    _overlay.UpdateStatus($"已拼 {_stitcher.ContentHeight} px");
                    _overlay.UpdateHint("滚动页面拼接 · A 自动滚 · Enter 完成");
                    RefreshPreview();
                    break;

                case StitchStatus.HeightLimit:
                    _overlay.SetVisualState(ScrollVisualState.Warning);
                    _overlay.UpdateStatus($"已达上限 {_stitcher.ContentHeight} px，请点「完成」");
                    RefreshPreview(force: true);
                    break;

                case StitchStatus.NoOverlap:
                    // 位移太大（用户一次滚了整屏）或内容太淡导致匹配不上。
                    //
                    // 这一步不能报错吓用户：滚快了必然偶发。正确做法是
                    // **保留当前帧作为下一轮的基准**——拼不上也要更新 _lastFrame，
                    // 否则下次还是在跟一张很旧的帧比，越比越对不上。
                    var fallback = _stitcher.LastFallbackEstimate;
                    if (fallback is not null)
                    {
                        Log.Debug($"长截图帧判不出：est.Outcome={fallback.Value.Outcome} " +
                                  $"dy={fallback.Value.Dy} conf={fallback.Value.Confidence:F3} " +
                                  $"ref={fallback.Value.ReferenceTiles} matched={fallback.Value.MatchedTiles}");
                    }

                    // v0.5.12：**NoOverlap 也要推进固定区检测**，否则死锁。
                    //
                    // 固定底栏（微信输入框）正是让匹配失败的原因：它不动，
                    // LCS 粘在它上面就判不出位移 → NoOverlap → 原来不触发检测
                    // → 底栏永远不被排除 → 下一帧继续失败。
                    //
                    // 这里 dy 传 0，走 DetectStatic：纯行差分，不需要位移，
                    // 只要能看出「哪几行在两帧间完全没变」就够了。
                    if (_options.EnableAutoFixedRegion)
                    {
                        TryUpdateFixedRegions(0, _stitcher.PreviousFrame);
                    }

                    // v0.5.13：拼不上大概率是滚太快了 —— 立刻加快采样。
                    // 这是「用户猛甩一下」场景的补救：不加快的话，
                    // 后面每一帧都会跨过一整屏，连续失败直到用户停下来。
                    //
                    // 传入「大位移」的等价量：拼接失败说明位移至少超过半屏
                    // （否则重叠充足、不会失败），所以按半屏估算。
                    AdaptTickIntervalForScrollSpeed(_grabber.Height / 2, _grabber.Height);

                    _overlay.SetVisualState(ScrollVisualState.Warning);
                    _overlay.UpdateStatus($"已拼 {_stitcher.ContentHeight} px");
                    _overlay.UpdateHint("滚太快了，稍微回滚一点即可接上");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("长截图抓帧失败", ex);
            _overlay.UpdateHint("抓帧失败：" + ex.Message);
        }
    }

    // ---------------- 自动模式 ----------------

    private void OnAutoRequested()
    {
        Log.Info($"自动滚动请求：running={_autoRunning} pending={_autoDelay is not null} grabber={_grabber is not null} stitcher={_stitcher is not null}");
        if (_grabber is null || _stitcher is null) return;

        // 正在自动滚动时再按 A（或点「暂停」）：立即暂停并保留当前已拼好的长图，切回手动模式。
        if (_autoRunning)
        {
            FinishAuto(AutoEnd.Aborted, "已暂停自动滚动 · 可手动微调或点「完成」");
            return;
        }

        // 800ms 倒计时期间再按 A：取消本次启动并恢复手动抓帧。
        if (_autoDelay is not null)
        {
            _autoDelay.Stop();
            _autoDelay = null;
            _overlay.SetVisualState(ScrollVisualState.Normal);
            _overlay.UpdateHint("已取消自动滚动 · 可继续手动滚动");
            if (_manualTimer is not null && !_manualTimer.IsEnabled) _manualTimer.Start();
            return;
        }

        _overlay.SetVisualState(ScrollVisualState.AutoScrolling);
        _overlay.UpdateHint("即将自动滚动 · 再按 A 可随时暂停保留当前长图");

        // **先停掉手动模式的抓帧定时器**：它每 30ms 抓一次全帧并算指纹，
        // 持续占满 UI 线程，下面那个 800ms 的启动定时器根本排不上队（实测永不触发）。
        // 自动模式自己按需抓帧，不需要它。
        _manualTimer?.Stop();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _autoDelay = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_autoDelay, timer)) _autoDelay = null;
            StartAuto();
        };
        timer.Start();
    }

    private void StartAuto()
    {
        if (_autoRunning || _grabber is null || _stitcher is null) return;

        var cx = _grabber.ScreenX + _grabber.Width / 2;
        var cy = _grabber.ScreenY + _grabber.Height / 2;

        if (!PrepareForeground(cx, cy))
        {
            _overlay.SetVisualState(ScrollVisualState.Warning);
            _overlay.UpdateHint("无法接管前台窗口，请手动滚动");
            // OnAutoRequested 曾暂停手动定时器，接管失败必须恢复，否则手动滚动无法抓帧。
            _manualTimer?.Start();
            return;
        }

        _autoRunning = true;
        _overlay.SetVisualState(ScrollVisualState.AutoScrolling);
        _overlay.UpdateHint("自动滚动中 · 按 A 暂停保留 · 按 Esc 取消");
        _step = Math.Max(4, (int)(_grabber.Height * _options.InitialStepRatio));
        _endRounds = 0;
        _autoRounds = 0;
        _pxPerNotch = 22.0;

        // v0.5.8：总滚动距离上限 = 帧高 × MaxScreensForAutoScroll（MIUI 的 8 屏上限）。
        // 无限信息流/日志窗口永远滚不到底，没有这个上限会一直滚下去。
        _autoDistanceCapPx = _grabber.Height * _options.MaxScreensForAutoScroll;
        _autoScrolledPx = 0;
        _autoNoMatchStreak = 0;
        _lastSentNotches = 0;

        // **整个自动滚动期间只接管一次光标**，不是每轮接管。
        // 实测：每轮都 Take/Dispose（移过去→滚→移回来）时，只有第一轮生效，
        // 之后滚轮全部石沉大海（画面 100% 不动）。频繁移动光标会让目标窗口的
        // 鼠标悬停状态反复丢失，滚轮路由随之失效。
        var (centerX, centerY) = (cx, cy);
        _autoTakeover = CursorTakeover.Take(centerX, centerY);

        Log.Info($"自动滚动开始：中心=({cx},{cy}) 帧高={_grabber.Height} 步长={_step}");

        // 自驱动：一轮做完再开下一轮，不用固定间隔的 DispatcherTimer。
        _ = RunAutoLoopAsync();
    }

    /// <summary>
    /// 自动滚动的自驱动循环（v0.4.0）。一轮彻底做完再开下一轮，直到收工或被中止。
    ///
    /// 为什么不用 DispatcherTimer 固定间隔：单轮耗时不定（收敛等待最长 700ms），
    /// 固定 60ms 间隔会让大量 tick 撞在"上一轮还没做完"上直接丢掉，
    /// 实测表现为日志停住、进程卡死。
    /// </summary>
    private async Task RunAutoLoopAsync()
    {
        while (_autoRunning)
        {
            await RunOneAutoRoundAsync();
            if (!_autoRunning) return;
            await Task.Delay(30);   // 小憩，让 UI 处理重绘与钩子
        }
    }

    private async Task RunOneAutoRoundAsync()
    {
        // 捕获成局部变量：await 之后编译器不保证字段非空，
        // 而且中途被 Stop 置空时也能安全走完这一轮。
        var grabber = _grabber;
        var stitcher = _stitcher;
        var frameBuffer = _frameBuffer;
        Log.Info($"自动轮次：running={_autoRunning} g={grabber is not null} s={stitcher is not null} fb={frameBuffer is not null}");
        if (!_autoRunning || grabber is null || stitcher is null || frameBuffer is null) return;

        try
        {
            var cx = grabber.ScreenX + grabber.Width / 2;
            var cy = grabber.ScreenY + grabber.Height / 2;

            StitchResult result;
            {
                // 每格滚多少像素是**实测标定**出来的，不写死。
                // 不同程序的行高差别很大（记事本约 22px × 1 行、浏览器可能是 3 行 × 40px），
                // 写死"每格 48px"会导致有的程序滚过头（重叠不足 → 匹配失败 → 误判到底）。
                var notches = Math.Max(1, (int)Math.Round(_step / Math.Max(8.0, _pxPerNotch)));

                // 单轮最多发这么多格。不发上限的话，一旦 _pxPerNotch 被标定成很小的值
                // （比如某程序一格只滚 3px），就会一次性发几十格、直接滚过好几屏，
                // 重叠不足 → 匹配失败 → 误判到底。宁可多发几轮。
                notches = Math.Min(notches, MaxNotchesPerRound);
                _lastSentNotches = notches;
                Log.Debug($"自动滚动：发送 -{notches} 格（步长 {_step}px，每格 {_pxPerNotch:F1}px）");

                // 注入前后各抓一帧比对：这是判断"滚轮到底有没有让画面动"的唯一直接证据。
                //
                // v0.5.7：**只对有效滚动区做哈希**，不再对整帧。
                // 原来传 (0, grabber.Height) 每次都算整帧的行分段哈希——
                // 1920x1080 的选区就是 1000+ 行 × 32 段均值，几十万次运算，
                // 而自动模式每轮要跑两次（注入前后各一次），是卡顿的主要来源。
                // 顶栏与底栏是**不动的**，把它们算进来也不提供任何「有没有滚动」的信息。
                GrabFrame(frameBuffer);

                var scanTop = (int)(grabber.Height * _options.IgnoreTopRatio);
                var scanBottom = grabber.Height - (int)(grabber.Height * _options.IgnoreBottomRatio);
                if (scanBottom <= scanTop + 16)
                {
                    // 跳边比例配得太狠（有效区不足 16 行）时退回整帧，别算出一堆空
                    scanTop = 0;
                    scanBottom = grabber.Height;
                }

                var beforeRows = RowHash.ComputeRowSegmentHashes(
                    frameBuffer, grabber.Width, scanTop, scanBottom, 0);

                // 注入前确认光标下到底是哪个窗口：滚轮是按光标位置路由的，
                // 若命中覆盖层自己的窗口，滚轮就被它吞了、画面当然不动。
                var pt = new NativeMethods.POINT { X = cx, Y = cy };
                var underCursor = NativeMethods.WindowFromPoint(pt);
                var rootUnder = NativeMethods.GetAncestor(underCursor, NativeMethods.GA_ROOT);
                Log.Debug($"自动滚动：光标({cx},{cy}) 下 child={underCursor} root={rootUnder}");

                // SetCursorPos 是异步的，紧接着发滚轮有概率还是投给旧位置（实测时灵时不灵）。

                SendWheel(-notches);
                await WaitForStableAsync();

                GrabFrame(frameBuffer);
                var afterRows = RowHash.ComputeRowSegmentHashes(
                    frameBuffer, grabber.Width, scanTop, scanBottom, 0);
                var sameRows = 0;
                for (var i = 0; i < Math.Min(beforeRows.Length, afterRows.Length); i++)
                {
                    if (beforeRows[i] == afterRows[i]) sameRows++;
                }
                Log.Debug($"自动滚动：注入前后相同行 = {sameRows}/{beforeRows.Length}" +
                          $"（{sameRows * 100.0 / Math.Max(1, beforeRows.Length):F1}%）");

                result = stitcher.Append(frameBuffer);
                Log.Debug($"自动滚动：{result.Status} dy={result.Dy} 重叠={result.OverlapRows} 内容={stitcher.ContentHeight}");

                // 「到底」的唯一可靠证据是**画面在注入前后完全没变**。
                // 只看 dy≈0 会误判：小步滚动（比如只滚了 5 行）也会报 dy=0，
                // 但那明显还远没到底。所以这里用 sameRows 做判据，dy 只作参考。
                _screenFrozen = sameRows >= beforeRows.Length;

                // 用本轮实测位移校准「每格像素」：dy 是实际滚了多远，notches 是发了几格。
                // 只采信「重叠充足」的那几轮：重叠太小说明这轮已经滚过头，dy 不可信，
                // 拿它当标定会让 _pxPerNotch 越滚越小、下一轮发更多格、更容易过头（恶性循环）。
                //
                // **并且只采信实测重叠**：块级兜底给出的 OverlapRows 是 h-|dy| 算出来的推测值，
                // 拿它做门槛等于用「猜的重叠」判「dy 可不可信」，会把标定带偏。
                var overlapRatio = result.OverlapRows / (double)grabber.Height;
                if (result.Status == StitchStatus.Ok && result.Dy > 8
                    && result.OverlapIsExact && overlapRatio >= 0.30)
                {
                    var measured = result.Dy / (double)notches;
                    // 标定值本身也夹在合理区间：每格至少 8px、最多 120px。
                    measured = Math.Clamp(measured, 8.0, 120.0);
                    _pxPerNotch = _pxPerNotch <= 0 ? measured : (_pxPerNotch * 0.6 + measured * 0.4);
                }
            }

            if (result.Status == StitchStatus.HeightLimit)
            {
                FinishAuto(AutoEnd.ReachedEnd, "长图已达上限，已保存当前部分");
                return;
            }

            // v0.5.22：拼不上时**不回退**，只把步长减半继续往前。
            //
            // v0.5.21 试过「回退同样格数重试」，实测会卡死：
            // 回退量与实际滚动量对不上，画面没真正回到原位，
            // 于是每一轮都在同一个死点重复失败，内容停在 964 不动，
            // 连消耗 19 次重试预算后彻底停摆。
            //
            // 死循环比丢一小段糟得多：用户看到的是「卡住不动」，
            // 而不是「少了一小条」。所以改为**继续前进、但步子放小**：
            // 下一轮位移更小、重叠更大，通常就能重新匹配上，
            // 从而把链路接回去，最多漏掉当前这一小段。
            if (result.Status == StitchStatus.NoOverlap)
            {
                _autoNoMatchStreak++;
                _step = Math.Max((int)(grabber.Height * 0.08), (int)(_step * 0.55));

                Log.Debug($"自动滚动：本轮未匹配（连续 {_autoNoMatchStreak} 次），" +
                          $"步长收到 {_step}px 继续");

                // 连续多次都匹配不上：说明页面本身无法可靠拼接
                // （纯色页、动画页、canvas 内容）。此时别再硬滚，
                // 明确收工并把已拼部分交给用户。
                if (_autoNoMatchStreak >= 6)
                {
                    FinishAuto(AutoEnd.ReachedEnd,
                        $"这部分内容拼不上（已拼 {stitcher.ContentHeight} px），按 Enter 完成");
                    return;
                }

                _overlay.UpdateStatus($"自动滚动…已拼 {stitcher.ContentHeight} px");
            RefreshPreview();
                return;
            }

            _autoNoMatchStreak = 0;   // 拼上了，计数清零

            // v0.5.8：累计位移达到 8 屏上限就收工（移植 MIUI 的
            // `mTotalScrollDistance >= mScreenRect.height() * MAX_HEIGHT_FOR_SCREEN_COUNT`）。
            // 无限信息流永远滚不到底，这是唯一能兜住它的硬约束。
            if (result.Dy != 0) _autoScrolledPx += Math.Abs(result.Dy);
            if (_autoDistanceCapPx > 0 && _autoScrolledPx >= _autoDistanceCapPx)
            {
                FinishAuto(AutoEnd.ReachedEnd,
                    $"已滚 {_autoScrolledPx / Math.Max(1, grabber.Height)} 屏（上限 {_options.MaxScreensForAutoScroll} 屏），按 Enter 完成");
                return;
            }

            if (_screenFrozen)
            {
                _endRounds++;
                if (_endRounds >= _options.EndRoundsRequired)
                {
                    FinishAuto(AutoEnd.ReachedEnd, $"已滚到底（{stitcher.ContentHeight} px）");
                }
                else
                {
                    _overlay.UpdateStatus($"自动滚动…已拼 {stitcher.ContentHeight} px");
            RefreshPreview();
                }
                return;
            }

            // 保险：最多跑 _autoRoundCap 轮。任何原因（内容循环、匹配异常、钩子干扰）
            // 让它停不下来时，到点强制收工，绝不让整个程序卡在这里。
            _autoRounds++;
            if (_autoRounds >= _autoRoundCap)
            {
                FinishAuto(AutoEnd.ReachedEnd, $"已自动滚 {_autoRounds} 轮，按 Enter 完成");
                return;
            }

            _endRounds = 0;

            // 自适应步长：按实际重叠调整，目标是 TargetOverlapRatio。
            var gap = grabber.Height - Math.Abs(result.Dy);   // 实际重叠行数
            var target = grabber.Height * _options.TargetOverlapRatio;
            _step = (int)Math.Clamp(
                _step + (gap - target) * _options.WheelGain,
                grabber.Height * 0.20,
                // 上限 0.60（不是 0.85）：步长到 0.85 时重叠只剩 15%，
                // 加上顶部跳过区就几乎无可匹配的行，必然匹配失败。留 40% 重叠才稳。
                grabber.Height * 0.60);

            _overlay.UpdateStatus($"自动滚动…已拼 {stitcher.ContentHeight} px");
            RefreshPreview();
        }
        catch (Exception ex)
        {
            Log.Error("自动滚动失败", ex);
            FinishAuto(AutoEnd.Failed, "自动滚动出错，请手动滚动");
        }
    }

    private async Task WaitForStableAsync()
    {
        if (_grabber is null || _frameBuffer is null) return;

        var deadline = Environment.TickCount64 + _options.ConvergeTimeoutMs;
        var prev = CaptureProfile();
        var stable = 0;

        while (Environment.TickCount64 < deadline)
        {
            // await 而不是 Thread.Sleep：UI 线程必须保持空闲，
            // 否则 Timer 排不上队、钩子回调也进不来——实测会整段卡死。
            await Task.Delay(_options.StableSampleMs);
            var cur = CaptureProfile();

            var delta = prev.Zip(cur, (a, b) => a == b ? 0 : 1).Sum();
            if (delta <= _options.StableEpsilonPx) stable++;
            else stable = 0;

            if (stable >= _options.StableCountRequired) return;
            prev = cur;
        }
    }

    private ulong[] CaptureProfile()
    {
        if (_grabber is null || _frameBuffer is null) return Array.Empty<ulong>();
        GrabFrame(_frameBuffer);
        var band = Math.Max(8, _grabber.Height / 16);
        var top = Math.Max(0, _grabber.Height / 4);
        if (top + band > _grabber.Height) band = _grabber.Height - top;
        return RowHash.ComputeRowFingerprints(_frameBuffer, _grabber.Width, top, top + band, 0);
    }

    private void FinishAuto(AutoEnd end, string hint)
    {
        Log.Info($"自动滚动结束：{end}");
        _autoRunning = false;

        // 释放光标接管：把光标还给用户原位置（整个会话只接管一次，这里统一收回）。
        _autoTakeover?.Dispose();
        _autoTakeover = null;

        // 自动滚动收工后把手动模式的抓帧定时器接回来：
        // 用户很可能还想自己继续滚几行，或者在降级后手动滚完。
        if (_manualTimer is not null && !_manualTimer.IsEnabled) _manualTimer.Start();

        _overlay.SetVisualState(ScrollVisualState.Normal);
        _overlay.UpdateHint(end == AutoEnd.ReachedEnd ? "已滚到底 · 点「完成」或按 Enter 保存" : hint);
        _overlay.UpdateStatus($"已拼 {_stitcher?.ContentHeight ?? 0} px");
        RefreshPreview(force: true);
    }

    private void SendWheel(int notches)
    {
        if (notches == 0) return;

        var count = Math.Abs(notches);
        var dir = notches > 0 ? NativeMethods.WHEEL_DELTA : -NativeMethods.WHEEL_DELTA;
        var inputs = new NativeMethods.INPUT[count];

        for (var i = 0; i < count; i++)
        {
            inputs[i].type = NativeMethods.INPUT_MOUSE;
            inputs[i].mi.dwFlags = NativeMethods.MOUSEEVENTF_WHEEL;
            inputs[i].mi.mouseData = (uint)dir;
        }

        var sent = NativeMethods.SendInput(
            (uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException(
                $"SendInput 失败（发送 {sent}/{inputs.Length}）");
    }

    private static bool PrepareForeground(int px, int py)
    {
        try
        {
            NativeMethods.SetCursorPos(px, py);
            var pt = new NativeMethods.POINT { X = px, Y = py };
            var target = NativeMethods.WindowFromPoint(pt);
            if (target == IntPtr.Zero) return false;

            var root = NativeMethods.GetAncestor(target, NativeMethods.GA_ROOT);
            if (root == IntPtr.Zero) root = target;

            if (NativeMethods.GetForegroundWindow() == root) return true;
            var ok = NativeMethods.SetForegroundWindow(root);
            Log.Info($"自动滚动：目标窗口 {root}，提前台={(ok ? "成功" : "失败")}");
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error("准备前台窗口失败", ex);
            return false;
        }
    }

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

    private void OnConfirmed()
    {
        if (_stitcher is null) { Stop(invokeCancel: true); return; }

        try
        {
            var bmp = _stitcher.ToBitmap();
            var onShot = _onShot;
            Stop(invokeCancel: false);
            Log.Info($"长截图完成：{bmp.PixelWidth}x{bmp.PixelHeight}");

            // 临时调试：把成品图落盘，便于逐像素核对边缘污染与拼接错误。
            // 由环境变量 SILLSHOT_DUMP_LONG 控制，默认关闭，不影响正常使用。
            DumpIfRequested(bmp);

            onShot?.Invoke(bmp);
        }
        catch (Exception ex)
        {
            Log.Error("生成长图失败", ex);
            Stop(invokeCancel: true);
        }
    }

    private void OnCancelled()
    {
        Log.Info("长截图取消");        Stop(invokeCancel: true);
    }

    private void Stop(bool invokeCancel)
    {
        var cancel = _onCancel;

        _manualTimer?.Stop();
        if (_manualTimer is not null) _manualTimer.Tick -= OnManualTick;
        _manualTimer = null;

        _autoDelay?.Stop();
        _autoDelay = null;

        _autoRunning = false;

        // 中止（Esc）时也要把光标还回去，否则它会停在选区中央。
        _autoTakeover?.Dispose();
        _autoTakeover = null;

        _overlay.Close();
        _keyboard.Enabled = false;   // 立刻交还按键，别干扰用户正常操作
        _grabber?.Dispose();
        _grabber = null;
        _stitcher = null;
        _frameBuffer = null;
        _lastFingerprints = null;
        _fixedRegionLocked = false;   // 下次长截图重新学习固定区
        _lastPreviewTick = 0;
        _lastPreviewHeight = 0;

        // 固定区比例同样要复位：它是本会话学到的东西，
        // 留着会把上一个窗口（比如微信）的布局套到下一个窗口（比如浏览器）上。
        _options.IgnoreTopRatio = _defaultIgnoreTopRatio;
        _options.IgnoreBottomRatio = _defaultIgnoreBottomRatio;

        _onShot = null;
        _onCancel = null;

        if (invokeCancel) cancel?.Invoke();
    }
}

/// <summary>
/// 光标接管：把光标移到指定位置，Dispose 时还原位置。
///
/// **刻意不隐藏光标**（v0.4.0 实测结论）。
/// 滚轮消息是按光标位置路由的：<c>ShowCursor(false)</c> 之后光标不再参与命中测试，
/// 滚轮会被丢弃——实测注入前后画面 375/375 行完全相同，等于一格都没滚。
/// 让光标在自动滚动期间可见，代价只是"屏幕上多一个箭头"，换来滚轮真的生效。
/// </summary>
public sealed class CursorTakeover : IDisposable
{
    private readonly int _savedX, _savedY;
    private bool _disposed;

    private CursorTakeover(int sx, int sy, int tx, int ty)
    {
        _savedX = sx;
        _savedY = sy;
        if (!NativeMethods.SetCursorPos(tx, ty))
        {
            throw new InvalidOperationException("SetCursorPos 失败");
        }
    }

    public static CursorTakeover Take(int x, int y)
    {
        if (!NativeMethods.GetCursorPos(out var p)) throw new InvalidOperationException("GetCursorPos 失败");
        return new CursorTakeover(p.X, p.Y, x, y);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeMethods.SetCursorPos(_savedX, _savedY);
    }
}
