using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 轮询系统剪贴板序列号，检测到外部复制的新内容时自动上绳。
///
/// v1.2.6 起支持两类内容：
/// - **照片**（新增）：在浏览器 / 文件管理器 / 聊天工具里复制一张图，直接挂到绳子最左边；
/// - **文本**（v1.0）：走 <see cref="ClipboardPolicy"/> 做自产抑制、同文去重、长度截断。
///
/// 判定顺序图片优先：很多程序复制图片时会同时在剪贴板里放一份「图片 URL」文本，
/// 用户真正要的是那张图，文本只是附带。
///
/// 每 <see cref="IntervalMs"/> 毫秒用 <see cref="GetClipboardSequenceNumber"/> 看剪贴板变没变；
/// 只在变化时才读内容，不常驻占用剪贴板。
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int IntervalMs = 400;

    /// <summary>短于这个边长的图当图标/装饰位丢掉，不占绳子格子。</summary>
    private const int MinSidePx = 16;

    private uint _lastSeq;
    private ulong _lastImageSignature;

    private readonly ShotStore _store;
    private readonly IClock _clock;
    private readonly ClipboardPolicy _policy;
    private readonly DispatcherTimer _timer;

    /// <summary>
    /// 一段外部文本成功上绳后触发。弹出条子与否由订阅方（App）按设置决定，
    /// watcher 自己不做任何 UI 动作。DispatcherTimer 在创建它的线程（UI 线程）上
    /// tick，所以订阅者在 UI 线程上被调用，无需再 marshal。
    /// </summary>
    public event Action? TextHung;

    /// <summary>
    /// 一张外部照片成功上绳后触发（v1.2.6）。语义同 <see cref="TextHung"/>：
    /// 只通知「已经挂上去了」，要不要把绳子拉出来由订阅方按设置决定。
    /// </summary>
    public event Action? ImageHung;

    /// <summary>
    /// 捕获到一段可用文本时触发（v1.0），**无论是否上绳**。
    ///
    /// 与 <see cref="TextHung"/> 的区别：那个只在真正挂上绳子后触发，
    /// 这个只要通过了剪贴板策略就触发——首页的历史记录靠它记录文字，
    /// 所以「文字上绳」关掉时历史里照样看得到。
    ///
    /// 参数是已按策略裁剪好的文本（超长会被截断）。
    /// </summary>
    public event Action<string>? TextCaptured;

    /// <summary>
    /// 复制文字时是否挂到绳子上（v1.0，对应 <see cref="Core.AppSettings.TextToLine"/>）。
    ///
    /// 默认 true 保持升级前的既有行为。关掉后文字只进历史记录，
    /// 不再占绳子的一格位置。
    /// </summary>
    public bool HangTextToLine { get; set; } = true;

    /// <summary>
    /// 复制照片时是否挂到绳子上（v1.2.6，对应 <see cref="Core.AppSettings.ImageToLine"/>）。
    /// 由 App 在启动与设置变更时同步过来，watcher 自己不读配置。
    /// </summary>
    public bool HangImageToLine { get; set; } = true;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint GetClipboardSequenceNumber();

    public ClipboardWatcher(ShotStore store, IClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _clock = clock ?? new SystemClock();
        _policy = new ClipboardPolicy(_clock);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IntervalMs) };
        _timer.Tick += OnTick;
    }

    private uint _failedSeq;
    private int _failCount;
    private const int MaxRetriesPerSeq = 3;

    public void Start()
    {
        _lastSeq = GetClipboardSequenceNumber();
        _failedSeq = 0;
        _failCount = 0;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        uint seq = 0;
        try
        {
            // 剪贴板是全局单例，可能被别的进程短暂占用（CLIPBRD_E_CANT_OPEN），本轮失败下次再试。
            seq = GetClipboardSequenceNumber();
            if (seq == _lastSeq) return;

            // 照片优先：同时带图与文本时，用户要的是图。
            if (Clipboard.ContainsImage())
            {
                if (TryHangImage())
                {
                    _lastSeq = seq;
                    _failCount = 0;
                }
                else
                {
                    RecordReadFailure(seq);
                }
                return;
            }

            if (!Clipboard.ContainsText())
            {
                _lastSeq = seq;
                _failCount = 0;
                return;
            }

            var text = Clipboard.GetText();
            _lastSeq = seq;
            _failCount = 0;

            var fit = _policy.Evaluate(text, ClipboardService.SuppressTextUntil);
            if (fit is null) return;

            // v1.0：文字先无条件进首页的历史记录（用户要求历史里能看到复制的文字）。
            TextCaptured?.Invoke(fit);

            // 再按「文字上绳」开关决定要不要占一格绳子。
            // 关掉时只进历史，不干扰只拿绳子放截图的人。
            if (!HangTextToLine) return;

            var shot = _store.AddText(fit);
            Log.Info($"文本上绳 shot={shot.Id} len={text.Length}");
            // 只有真的挂上了才通知；订阅方内部再按 AutoShowOnCopy 决定弹不弹。
            TextHung?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("剪贴板监听失败", ex);   // 剪贴板被占等，下次再试
            if (seq != 0) RecordReadFailure(seq);
        }
    }

    private void RecordReadFailure(uint seq)
    {
        if (seq == _failedSeq) _failCount++;
        else { _failedSeq = seq; _failCount = 1; }

        if (_failCount >= MaxRetriesPerSeq)
        {
            _lastSeq = seq;
            _failCount = 0;
        }
    }

    /// <summary>
    /// 把剪贴板里的照片挂上绳子。返回 true 表示本次剪贴板内容已处理完毕（含跳过），
    /// 返回 false 表示遇到瞬时读取失败，调用方应保留 seq 下个 tick 重试。
    /// </summary>
    private bool TryHangImage()
    {
        if (!HangImageToLine)
        {
            Log.Info("照片上绳跳过：开关已关");
            return true;
        }

        if (DateTime.Now < ClipboardService.SuppressImageUntil)
        {
            var left = (ClipboardService.SuppressImageUntil - DateTime.Now).TotalMilliseconds;
            Log.Info($"照片上绳跳过：自产抑制窗口内（剩 {left:0} ms）");
            return true;
        }

        BitmapSource? image;
        try
        {
            image = Clipboard.GetImage();
        }
        catch (Exception ex)
        {
            Log.Info($"剪贴板照片读取失败（下次再试）：{ex.GetType().Name}");
            return false;
        }

        if (image is null)
        {
            Log.Info("照片上绳跳过：GetImage 返回 null（剪贴板里可能只有 .NET 位图对象，没有 DIB）");
            return true;
        }

        if (image.PixelWidth < MinSidePx || image.PixelHeight < MinSidePx)
        {
            Log.Info($"照片上绳跳过：太小 {image.PixelWidth}x{image.PixelHeight}（下限 {MinSidePx}px）");
            return true;
        }

        // 剪贴板返回的是 COM 对象的包装，冻结后才能安全长期持有（绳子上要放很久）。
        if (image.CanFreeze) image.Freeze();

        var signature = Fingerprint(image);
        if (signature == _lastImageSignature)
        {
            Log.Info("照片上绳跳过：与上一张指纹相同");
            return true;
        }

        _lastImageSignature = signature;

        var shot = _store.Add(image);
        Log.Info($"照片上绳 shot={shot.Id} {image.PixelWidth}x{image.PixelHeight}");
        ImageHung?.Invoke();
        return true;
    }

    /// <summary>
    /// 图片指纹：宽高 + 居中 64×64 采样的 FNV-1a 64。
    ///
    /// 不整幅 CopyPixels 是因为 4K 截图一次就是 33MB 拷贝，而轮询间隔只有 400ms；
    /// 中心 64×64 足够区分「换了一张图」，又不会把「同一张图反复复制」误判成新图。
    /// </summary>
    private static ulong Fingerprint(BitmapSource image)
    {
        const int sample = 64;

        try
        {
            var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

            var w = Math.Min(sample, converted.PixelWidth);
            var h = Math.Min(sample, converted.PixelHeight);
            var x = Math.Max(0, (converted.PixelWidth - w) / 2);
            var y = Math.Max(0, (converted.PixelHeight - h) / 2);

            var stride = w * 4;
            var buffer = new byte[stride * h];
            converted.CopyPixels(new Int32Rect(x, y, w, h), buffer, stride, 0);

            var hash = 14695981039346656037UL;   // FNV-1a 64 offset basis
            foreach (var b in buffer)
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }

            hash ^= (ulong)image.PixelWidth << 32;
            hash ^= (ulong)image.PixelHeight;
            return hash;
        }
        catch (Exception ex)
        {
            // 极少数位图格式转 Bgra32 会失败；退回尺寸指纹，至少不会每 tick 重复上绳。
            Log.Info($"图片指纹计算失败，退化为尺寸指纹：{ex.GetType().Name}");
            return ((ulong)image.PixelWidth << 32) ^ (ulong)image.PixelHeight;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
