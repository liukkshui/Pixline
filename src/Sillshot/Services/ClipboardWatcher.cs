using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 优先监听系统剪贴板通知，注册失败时轮询序列号，检测到外部复制的新内容时自动入库并上绳。
///
/// 支持多格式图片：
/// - 浏览器/设计工具/聊天软件写入的 PNG / image/png / JFIF / GIF 内存流（保留 Alpha 透明通道）；
/// - 资源管理器/桌面/微信文件框 Ctrl+C 复制的纯图片文件列表（FileDrop）；
/// - WPF Bitmap 与带 BITMAPV5HEADER 等特殊头的 CF_DIB 补头解码。
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int ActiveIntervalMs = 220;
    private const int IdleIntervalMs = 420;
    private const long IdleAfterMs = 10_000;
    private const int MaxRetriesPerSeq = 5;

    private HwndSource? _listener;
    private bool _disposed;
    private bool _reading;
    private uint _lastSeq;
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private IntPtr OnClipboardMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_CLIPBOARDUPDATE = 0x031D;
        if (message == WM_CLIPBOARDUPDATE && !_disposed)
        {
            // 离开窗口消息回调后再读剪贴板，合并一次复制产生的多条通知。
            _timer.Interval = TimeSpan.FromMilliseconds(25);
            _timer.Start();
        }
        return IntPtr.Zero;
    }

    private uint _failedSeq;
    private int _failCount;
    private long _lastActivityTick;
    private int _currentIntervalMs = ActiveIntervalMs;
    private Guid? _lastExternalShotId;

    private readonly ShotStore _store;
    private readonly IClock _clock;
    private readonly ClipboardPolicy _policy;
    private readonly DispatcherTimer _timer;

    /// <summary>一段外部文本成功上绳后触发。</summary>
    public event Action? TextHung;

    /// <summary>一张或多张外部照片成功上绳后触发。</summary>
    public event Action? ImageHung;

    /// <summary>捕获到一段可用文本时触发（无论是否上绳）。</summary>
    public event Action<string>? TextCaptured;

    /// <summary>捕获文本并完成上绳判定后触发（携带可选的 Shot 引用以便与历史记录建立显式 ID 关联）。</summary>
    public event Action<string, Shot?>? TextCapturedWithShot;

    /// <summary>文本超出 500,000 字极端安全容量上限并触发保护截断时触发（原文长度, 保留长度）。</summary>
    public event Action<int, int>? TextTruncatedForSafety;

    /// <summary>复制文字时是否挂到绳子上。</summary>
    public bool HangTextToLine { get; set; } = true;

    /// <summary>复制照片时是否挂到绳子上。</summary>
    public bool HangImageToLine { get; set; } = true;

    /// <summary>新增便笺配色提供器（固定模式返回色键，自动模式返回 null 交由 ShotStore 避重选色）。</summary>
    public Func<string?>? NoteColorProvider { get; set; }

    /// <summary>
    /// 可选的统一图片入库管线（由 App 注入以复用 MediaAssetManager 磁盘缓存与首页历史记录）。
    /// 参数：(位图, 是否上绳)；返回实际挂上绳的 Shot（未上绳或被淘汰时返回 null）。
    /// </summary>
    public Func<BitmapSource, bool, Shot?>? CustomImageIngest { get; set; }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint GetClipboardSequenceNumber();

    public ClipboardWatcher(ShotStore store, IClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _clock = clock ?? new SystemClock();
        _policy = new ClipboardPolicy(_clock);
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ActiveIntervalMs)
        };
        _timer.Tick += OnTick;
    }

    public void Start()
    {
        if (_disposed || _listener != null || _timer.IsEnabled) return;
        _lastSeq = GetClipboardSequenceNumber();
        _failedSeq = 0;
        _failCount = 0;
        _lastActivityTick = Environment.TickCount64;
        _currentIntervalMs = ActiveIntervalMs;
        _timer.Interval = TimeSpan.FromMilliseconds(ActiveIntervalMs);
        try
        {
            _listener = new HwndSource(new HwndSourceParameters("Pixline.Clipboard")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE
                WindowStyle = 0,
                Width = 0, Height = 0
            });
            _listener.AddHook(OnClipboardMessage);
            if (AddClipboardFormatListener(_listener.Handle))
            {
                if (GetClipboardSequenceNumber() != _lastSeq) _timer.Start();
                return;
            }
        }
        catch (Exception ex) { Log.Debug($"剪贴板通知不可用，回退轮询：{ex.Message}"); }
        _listener?.Dispose();
        _listener = null;
        _timer.Start();
    }

    private void UpdatePollInterval(bool hadChange)
    {
        if (_listener != null) return;
        var now = Environment.TickCount64;
        if (hadChange) _lastActivityTick = now;
        var target = (now - _lastActivityTick >= IdleAfterMs) ? IdleIntervalMs : ActiveIntervalMs;
        if (_currentIntervalMs != target)
        {
            _currentIntervalMs = target;
            _timer.Interval = TimeSpan.FromMilliseconds(target);
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _reading) return;
        if (_listener != null) _timer.Stop();
        _reading = true;
        uint seq = 0;
        try
        {
            seq = GetClipboardSequenceNumber();
            if (seq == _lastSeq)
            {
                UpdatePollInterval(hadChange: false);
                return;
            }
            UpdatePollInterval(hadChange: true);

            var data = Clipboard.GetDataObject();
            if (data == null) { RecordReadFailure(seq); return; }
            if (data.GetDataPresent(ClipboardService.BatchMarker, autoConvert: false))
            {
                _lastSeq = seq;
                _failCount = 0;
                return;
            }

            // 照片优先：同时带图与文本（如网页复制图片附带 URL）时，用户要的是那张图。
            if (ClipboardImageReader.HasCandidateImage(data) || Clipboard.ContainsImage())
            {
                if (TryHangImages(data))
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

            var eval = _policy.EvaluateDetailed(text, ClipboardService.SuppressTextUntil);
            if (eval.Text is null) return;
            if (eval.WasTruncated)
            {
                Log.Info($"剪贴板文本超出安全容量上限，已保留前 {eval.Text.Length} 字（原文 {eval.OriginalLength} 字）");
                TextTruncatedForSafety?.Invoke(eval.OriginalLength, eval.Text.Length);
            }

            Shot? shot = null;
            if (HangTextToLine)
            {
                shot = _store.AddText(eval.Text, NoteColorProvider?.Invoke(), manualColor: false);
                Log.Info($"文本上绳 shot={shot.Id} len={eval.Text.Length}");
            }

            TextCaptured?.Invoke(eval.Text);
            TextCapturedWithShot?.Invoke(eval.Text, shot);

            if (shot is not null)
                TextHung?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("剪贴板监听失败", ex);
            if (seq != 0) RecordReadFailure(seq);
        }
        finally { _reading = false; }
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
        else if (_listener != null && !_disposed)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(ActiveIntervalMs);
            _timer.Start();
        }
    }

    /// <summary>
    /// 读取并处理剪贴板中的一张或多张图片。
    /// 返回 true 表示本次剪贴板变更已处理完毕（含合法跳过）；返回 false 表示瞬时读取失败需重试。
    /// </summary>
    private bool TryHangImages(IDataObject? data)
    {
        if (data is null) return false;

        var images = ClipboardImageReader.ReadImages(data, out var transientError);
        if (images.Count == 0)
        {
            if (transientError) return false;
            Log.Info("照片上绳跳过：剪贴板未能解码出有效图片");
            return true;
        }

        var hungAny = false;
        var prevStillOnLine = _lastExternalShotId is { } lastId &&
                                _store.FindById(lastId) is not null;

        foreach (var image in images)
        {
            if (image.CanFreeze) image.Freeze();

            var signature = ClipboardImageReader.ComputeFingerprint(image);
            var allow = _policy.EvaluateImage(
                signature,
                image.PixelWidth,
                image.PixelHeight,
                ClipboardService.SuppressImageUntil,
                ClipboardService.LastSelfImageSignature,
                prevStillOnLine);

            if (!allow)
            {
                Log.Info($"照片上绳跳过：未通过策略 {image.PixelWidth}x{image.PixelHeight}");
                continue;
            }

            Shot? added;
            if (CustomImageIngest is not null)
            {
                added = CustomImageIngest(image, HangImageToLine);
            }
            else if (HangImageToLine)
            {
                added = _store.Add(image);
            }
            else
            {
                added = null;
            }

            if (added is not null)
            {
                _lastExternalShotId = added.Id;
                prevStillOnLine = true;
                hungAny = true;
                Log.Info($"照片上绳 shot={added.Id} {image.PixelWidth}x{image.PixelHeight}");
            }
        }

        if (hungAny) ImageHung?.Invoke();
        return true;
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
        _disposed = true;
        Pause();
    }

    internal void Pause()
    {
        _timer.Stop();
        if (_listener != null)
        {
            if (!_listener.IsDisposed)
            {
                RemoveClipboardFormatListener(_listener.Handle);
                _listener.RemoveHook(OnClipboardMessage);
                _listener.Dispose();
            }
            _listener = null;
        }
    }
}
