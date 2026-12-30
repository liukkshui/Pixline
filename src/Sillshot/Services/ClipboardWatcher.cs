using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 轮询系统剪贴板序列号，检测到外部复制的新内容时自动入库并上绳。
///
/// 支持多格式图片：
/// - 浏览器/设计工具/聊天软件写入的 PNG / image/png / JFIF / GIF 内存流（保留 Alpha 透明通道）；
/// - 资源管理器/桌面/微信文件框 Ctrl+C 复制的纯图片文件列表（FileDrop）；
/// - WPF Bitmap 与带 BITMAPV5HEADER 等特殊头的 CF_DIB 补头解码。
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int IntervalMs = 250;
    private const int MaxRetriesPerSeq = 5;

    private uint _lastSeq;
    private uint _failedSeq;
    private int _failCount;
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
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IntervalMs) };
        _timer.Tick += OnTick;
    }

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
            seq = GetClipboardSequenceNumber();
            if (seq == _lastSeq) return;

            var data = Clipboard.GetDataObject();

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

            var fit = _policy.Evaluate(text, ClipboardService.SuppressTextUntil);
            if (fit is null) return;

            TextCaptured?.Invoke(fit);

            if (!HangTextToLine) return;

            var shot = _store.AddText(fit, NoteColorProvider?.Invoke(), manualColor: false);
            Log.Info($"文本上绳 shot={shot.Id} len={text.Length}");
            TextHung?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("剪贴板监听失败", ex);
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
                                _store.Shots.Any(s => s.Id == lastId);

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
    }
}
