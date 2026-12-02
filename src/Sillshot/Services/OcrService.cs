namespace Sillshot.Services;

using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Sillshot.Diagnostics;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using WinBitmapFrame = System.Windows.Media.Imaging.BitmapFrame;
using WinBitmapDecoder = System.Windows.Media.Imaging.BitmapDecoder;
using RtBitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;

/// <summary>
/// 用 Windows 内置的 OCR 引擎识别图片文字（v0.3.2）。
///
/// 为什么用它：系统自带、**零运行时依赖**（不打包语言模型），中文识别依赖系统
/// 已装的中文 OCR 语言包。实测本机 `zh-Hans-CN` 可用，能从内存位图识别出
/// 「窗拍测试 OCR 123」。
///
/// 关键约定：**引擎不可用时绝不抛异常、绝不崩溃**。用户机器可能一个 OCR 语言包
/// 都没装，那时按钮应当只是识别不出东西，而不是把程序带崩。
/// </summary>
public static class OcrService
{
    private static readonly Lazy<OcrEngine?> Engine = new(CreateEngine);

    /// <summary>
    /// Windows OCR 引擎是否可用。**v1.2.2 起只作兜底通道**——离线 Tesseract 优先，
    /// 这个属性不再决定 OCR 按钮的可用性（见编辑器对 OfflineOcrService 的判断）。
    /// </summary>
    public static bool IsAvailable => Engine.Value is not null || OfflineOcrService.IsAvailable;

    /// <summary>OCR 能力状态描述（按钮 ToolTip 用，v1.2.2）。</summary>
    public static string AvailabilityText => OfflineOcrService.IsAvailable
        ? $"离线识别（{OfflineOcrService.StatusText}）"
        : Engine.Value is not null
            ? $"系统识别（{LanguageTag}）"
            : "本机无离线语言包且无系统 OCR 语言包";

    /// <summary>当前引擎的识别语言 tag（如 zh-Hans-CN）；不可用时为空串。</summary>
    public static string LanguageTag
    {
        get
        {
            try { return Engine.Value?.RecognizerLanguage.LanguageTag ?? ""; }
            catch { return ""; }
        }
    }

    /// <summary>
    /// 识别一张位图里的文字；行之间用 <c>\n</c> 连接。
    /// 引擎不可用、或识别失败时返回空字符串（调用方据空串决定提示）。
    ///
    /// v1.2.2 通道选择：**离线 Tesseract 优先**（语言包随安装程序分发，任何机器可用），
    /// Windows OCR 作为兜底（离线包缺失但系统语言包在的机器）。两通道都走
    /// 同一套预处理（放大 + 对比度拉伸 + 中位数二值化）。
    /// </summary>
    public static async Task<string> RecognizeAsync(BitmapSource source)
    {
        if (source is null) return "";

        // ---- 主通道：离线 Tesseract（v1.2.2）----
        if (OfflineOcrService.IsAvailable)
        {
            var prepared = Prepare(source);
            var text = OfflineOcrService.Recognize(prepared);
            if (!string.IsNullOrWhiteSpace(text)) return text.TrimEnd();
            Log.Debug("离线 Tesseract 未识别到文字，尝试 Windows OCR 兜底");
        }

        // ---- 兜底通道：Windows 内置 OCR ----
        var engine = Engine.Value;
        if (engine is null) return "";

        try
        {
            // v0.5.1 预处理：放大 + 对比度拉伸。
            // Windows 内置 OCR 对小字号、低对比度的截图识别率很差，
            // 先放大（短边 < 1000px 时最多 2 倍）再拉伸对比度，明显改善。
            var prepared = Prepare(source);

            // BitmapSource → SoftwareBitmap。OCR 要求 Bgra8 格式。
            var software = await ToSoftwareBitmapAsync(prepared).ConfigureAwait(false);
            if (software is null) return "";

            // WinRT 的 IAsyncOperation 没有 ConfigureAwait，用 AsTask() 转成 Task。
            var result = await engine.RecognizeAsync(software).AsTask().ConfigureAwait(false);
            var lines = result.Lines;
            if (lines.Count == 0) return "";

            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(lines[i].Text);
            }
            // v1.2.2：中文行内空格收紧（与 Tesseract 通道同一口径）。
            return Sillshot.Core.OcrPreprocess.CollapseCjkSpaces(sb.ToString());
        }
        catch (Exception ex)
        {
            Log.Error("OCR 识别失败", ex);
            return "";
        }
    }

    /// <summary>
    /// OCR 结果的一行：文本 + 它在图中的包围盒（**输入位图像素坐标**）。
    /// 覆盖层（v1.2.2）按盒定位译文。
    /// </summary>
    public sealed record OcrLine(string Text, int X, int Y, int Width, int Height);

    /// <summary>
    /// 带**逐行几何**的识别（v1.2.2，翻译覆盖层用）。
    /// 返回的行按阅读序（上→下）排列；盒坐标是**传入位图**的像素坐标系——
    /// 注意预处理会放大图片，这里把盒按放大系数**反算回原图坐标**。
    /// 失败返回空列表（调用方回退到无定位的整段译文展示）。
    /// </summary>
    public static async Task<List<OcrLine>> RecognizeWithGeometryAsync(BitmapSource source)
    {
        var result = new List<OcrLine>();
        if (source is null) return result;

        // ---- 主通道：离线 Tesseract（有词级几何）----
        if (OfflineOcrService.IsAvailable)
        {
            var prep = PrepareWithScale(source, out var scale);
            foreach (var line in OfflineOcrService.RecognizeLines(prep))
            {
                // 预处理放大了 scale 倍，盒要除回去才是原图坐标。
                result.Add(new OcrLine(
                    line.Text,
                    (int)(line.X / scale), (int)(line.Y / scale),
                    (int)(line.Width / scale), (int)(line.Height / scale)));
            }
            if (result.Count > 0) return result;
        }

        // ---- 兜底通道：Windows OCR（行级几何）----
        var engine = Engine.Value;
        if (engine is null) return result;

        try
        {
            var prep = PrepareWithScale(source, out var scale);
            var software = await ToSoftwareBitmapAsync(prep).ConfigureAwait(false);
            if (software is null) return result;

            var ocr = await engine.RecognizeAsync(software).AsTask().ConfigureAwait(false);
            foreach (var line in ocr.Lines)
            {
                // 行盒 = 行内全部词盒的并集（OcrLine 没有直接的 BoundingRect，
                // 词盒是稳定 API；聚合一遍成本低）。
                if (line.Words.Count == 0) continue;

                var minX = line.Words.Min(w => w.BoundingRect.X);
                var minY = line.Words.Min(w => w.BoundingRect.Y);
                var maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                var maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);

                result.Add(new OcrLine(
                    line.Text,
                    (int)(minX / scale), (int)(minY / scale),
                    (int)((maxX - minX) / scale), (int)((maxY - minY) / scale)));
            }
        }
        catch (Exception ex)
        {
            Log.Error("带几何 OCR 识别失败", ex);
        }
        return result;
    }

    /// <summary>Prepare 的变体：同时带出放大倍数（几何反算用）。</summary>
    private static BitmapSource PrepareWithScale(BitmapSource source, out double scale)
    {
        // 复刻 Prepare 的放大逻辑，把 factor 记下来。
        var suggested = Sillshot.Core.OcrPreprocess.SuggestedScale(
            source.PixelWidth, source.PixelHeight);
        scale = Math.Min(suggested, Sillshot.Core.OcrPreprocess.MaxUpscale);
        return Prepare(source);
    }

    /// <summary>把 WPF 位图编码成 PNG 再解码成 OCR 需要的 SoftwareBitmap（Bgra8）。</summary>
    private static async Task<SoftwareBitmap?> ToSoftwareBitmapAsync(BitmapSource source)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(WinBitmapFrame.Create(source));

        using var ms = new MemoryStream();
        png.Save(ms);
        ms.Position = 0;

        var raStream = ms.AsRandomAccessStream();
        var decoder = await RtBitmapDecoder.CreateAsync(raStream).AsTask().ConfigureAwait(false);

        // GetSoftwareBitmapAsync 直接给 Bgra8 premultiplied，正好是 OCR 要的格式。
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask().ConfigureAwait(false);
    }

    /// <summary>
    /// v1.2.1 预处理三段：按需放大 → 对比度拉伸 → 中位数二值化。
    ///
    /// 相比 v0.5.1 的两段，新增的二值化直接针对**中英混排**痛点：
    /// 截图里中文正文 + 英文小字/代码/路径混在一起时，灰度对 OCR 引擎是噪音
    /// （抗锯齿、次像素渲染、ClearType 彩边），白底黑字输出让引擎的特征提取稳定得多。
    ///
    /// 失败时**返回原图**而不是抛异常——宁可识别率低一点，也不能因为预处理把 OCR 搞挂。
    /// 放大倍数、对比度、二值化阈值都在 <see cref="Sillshot.Core.OcrPreprocess"/> 里，
    /// 那边的规则有单元测试覆盖。
    /// </summary>
    private static BitmapSource Prepare(BitmapSource source)
    {
        try
        {
            BitmapSource current = source;

            // 1) 放大（v1.2.1：最高 3x，中英混排小字的主收益来源）
            var scale = Sillshot.Core.OcrPreprocess.SuggestedScale(
                source.PixelWidth, source.PixelHeight);

            if (scale > 1.0)
            {
                var factor = Math.Min(scale, Sillshot.Core.OcrPreprocess.MaxUpscale);
                current = new TransformedBitmap(source,
                    new System.Windows.Media.ScaleTransform(factor, factor));
                Log.Debug($"OCR 预处理：放大 {factor:F2}x → {current.PixelWidth}x{current.PixelHeight}");
            }

            // 2) 对比度拉伸 + 3) 中位数二值化：BGRA 字节数组往返
            var converted = new FormatConvertedBitmap(
                current, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var w = converted.PixelWidth;
            var h = converted.PixelHeight;
            if (w <= 0 || h <= 0) return current;

            var stride = w * 4;
            var pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            Sillshot.Core.OcrPreprocess.StretchContrast(pixels, w, h);
            Sillshot.Core.OcrPreprocess.BinarizeByMedian(pixels, w, h);

            var result = BitmapSource.Create(
                w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
            result.Freeze();
            return result;
        }
        catch (Exception ex)
        {
            Log.Debug($"OCR 预处理失败，回退原图：{ex.GetType().Name}");
            return source;
        }
    }

    /// <summary>
    /// 创建引擎：优先简体/繁体中文，其次用户配置语言。任何异常都吞掉返回 null
    /// （这句是「不能崩」的落点）。
    /// </summary>
    private static OcrEngine? CreateEngine()
    {
        try
        {
            var langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs.Count == 0)
            {
                Log.Error("本机没有可用的 OCR 识别语言包，识别图中文字将不可用");
                return null;
            }

            foreach (var l in langs)
            {
                if (l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                {
                    var zh = OcrEngine.TryCreateFromLanguage(l);
                    if (zh is not null) return zh;
                }
            }

            var fallback = OcrEngine.TryCreateFromUserProfileLanguages();
            if (fallback is null)
            {
                Log.Error("OCR 引擎创建失败（用户配置语言不可用）");
            }
            return fallback;
        }
        catch (Exception ex)
        {
            Log.Error("创建 OCR 引擎时异常", ex);
            return null;
        }
    }
}
