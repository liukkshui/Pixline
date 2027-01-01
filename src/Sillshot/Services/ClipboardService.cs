using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using Sillshot.Diagnostics;

namespace Sillshot.Services;

/// <summary>
/// 把截图放进剪贴板。剪贴板是全局单例资源，别的进程（微信、Office）正开着时
/// SetImage 会抛 CLIPBRD_E_CANT_OPEN，所以重试几次；实在不行如实返回 false 让调用方决定。
/// </summary>
public static class ClipboardService
{
    internal static readonly string BatchMarker = $"Pixline.Batch.{Guid.NewGuid():N}";
    private const int Attempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SuppressWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 本程序最后一次主动 set 文本到剪贴板的抑制截止时刻。<see cref="ClipboardWatcher"/> 在
    /// 这段时间里忽略剪贴板变化，避免“单击复制便笺 → 又自动上绳一张”的循环。用本地时间
    /// （与 <see cref="SystemClock"/> 的 <c>DateTime.Now</c> 同基准），否则与时区偏移相减会
    /// 让抑制窗失效。每次成功写出就续一次窗口。
    /// </summary>
    public static DateTime SuppressTextUntil { get; private set; } = DateTime.MinValue;

    /// <summary>
    /// 本程序最后一次主动把图片写进剪贴板的抑制截止时刻（v1.2.6）。
    ///
    /// v1.2.6 起 <see cref="ClipboardWatcher"/> 会把「外部复制的照片」挂上绳子，
    /// 所以本程序自己复制出去的图必须先登记，否则它会被当成外部图再挂一遍——
    /// 用户看到的就是复制一张图、绳子上冒出两张一样的。
    ///
    /// 与 <see cref="SuppressTextUntil"/> 分开：文本和图片是两条独立通道，
    /// 复制文字不该让图片通道静默，反之亦然。
    /// </summary>
    public static DateTime SuppressImageUntil { get; private set; } = DateTime.MinValue;

    /// <summary>本程序最后一次主动写入剪贴板的图片指纹（用于精准抑制，不误杀刚截图后复制的外部新图）。</summary>
    public static ulong LastSelfImageSignature { get; private set; }

    private static void MarkSelfProduced() =>
        SuppressTextUntil = DateTime.Now + SuppressWindow;

    private static void MarkSelfProducedImage(BitmapSource image)
    {
        LastSelfImageSignature = ClipboardImageReader.ComputeFingerprint(image);
        SuppressImageUntil = DateTime.Now + SuppressWindow;
    }

    public static bool TrySetImage(BitmapSource image)
    {
        if (TrySetImage(image, out var error)) return true;

        Log.Error($"写入剪贴板失败：{error}");
        return false;
    }

    /// <summary>失败时把具体原因（HRESULT/异常消息）交给调用方，由它带上截图 id 记日志。</summary>
    public static bool TrySetImage(BitmapSource image, out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);

        error = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                Clipboard.SetImage(image);
                MarkSelfProducedImage(image);
                return true;
            }
            catch (ExternalException ex)
            {
                // COMException 是 ExternalException 的子类；剪贴板被占用时等一会儿再抢。
                error = $"第 {attempt}/{Attempts} 次失败 0x{ex.HResult:X8}: {ex.Message}";
                if (attempt < Attempts) Thread.Sleep(RetryDelay);
            }
            catch (Exception ex)
            {
                // 非“被占用”类错误（线程模型/参数等）重试也不会好，直接如实返回。
                error = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";
                return false;
            }
        }

        return false;
    }

    public static bool TrySetText(string text, out string? error)
    {
        error = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                MarkSelfProduced();
                return true;
            }
            catch (ExternalException ex)
            {
                // COMException 是 ExternalException 的子类；剪贴板被占用时等一会儿再抢。
                error = $"第 {attempt}/{Attempts} 次失败 0x{ex.HResult:X8}: {ex.Message}";
                if (attempt < Attempts) Thread.Sleep(RetryDelay);
            }
            catch (Exception ex)
            {
                // 非“被占用”类错误（线程模型/参数等）重试也不会好，直接如实返回。
                error = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 使用 Windows 原生文件列表格式（CF_HDROP）一次性写入多个文件路径，
    /// 支持粘贴到资源管理器、QQ、微信等支持多文件粘贴的应用，绝不循环覆盖剪贴板。
    /// </summary>
    public static bool TrySetFileDropList(System.Collections.Specialized.StringCollection paths, out string? error)
    {
        ArgumentNullException.ThrowIfNull(paths);
        error = null;
        if (paths.Count == 0)
        {
            error = "没有可复制的文件";
            return false;
        }

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                var data = new DataObject();
                data.SetFileDropList(paths);
                data.SetData(BatchMarker, "1", autoConvert: false);
                Clipboard.SetDataObject(data, copy: true);
                SuppressImageUntil = DateTime.Now + SuppressWindow;
                SuppressTextUntil = DateTime.Now + SuppressWindow;
                return true;
            }
            catch (ExternalException ex)
            {
                error = $"第 {attempt}/{Attempts} 次失败 0x{ex.HResult:X8}: {ex.Message}";
                if (attempt < Attempts) Thread.Sleep(RetryDelay);
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";
                return false;
            }
        }

        return false;
    }
}
