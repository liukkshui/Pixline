namespace Sillshot.Services;

using System.IO;
using Sillshot.Diagnostics;
using Tesseract;

/// <summary>
/// 离线 OCR 引擎（v1.2.2）：Tesseract 5 + 随应用分发的 tessdata_fast 语言包。
///
/// 为什么换掉 Windows OCR 主通道：Windows OCR 依赖系统已装的语言包
/// （设置 → 时间和语言 → 语言），没装中文语言包的机器直接不可用；
/// Tesseract 的 traineddata 是普通数据文件，随安装程序落到安装目录即可用，**完全离线**。
///
/// 语言包选 tessdata_fast（chi_sim 2.35MB + eng 3.92MB）：它是 LSTM 整数量化版，
/// 速度约比 tessdata_best 快一倍，精度损失对"截图取文字"场景可接受。
///
/// 引擎生命周期：TesseractEngine 原生句柄昂贵（每次创建几十毫秒），
/// 按语言组合缓存复用；进程退出由 OS 回收，无需显式 Dispose 池里全部实例。
/// 线程安全：TesseractEngine **不是**线程安全的，用锁串行化识别——
/// 截图识别本来就是低频操作，串行不会成为瓶颈。
/// </summary>
public static class OfflineOcrService
{
    /// <summary>语言包查找目录（安装目录\tessdata 与本地开发目录都试）。</summary>
    private static readonly string[] TessdataDirs = BuildTessdataDirs();

    private static readonly object Gate = new();
    private static readonly Dictionary<string, TesseractEngine?> EngineCache = new();

    private static string[] BuildTessdataDirs()
    {
        var list = new List<string>();
        try
        {
            // exe 同级的 tessdata（安装布局）
            var exeDir = AppContext.BaseDirectory;
            list.Add(Path.Combine(exeDir, "tessdata"));

            // 源码树 Assets\tessdata（F5 调试布局）：
            // 从 <root>\src\Sillshot\bin\Debug\<tfm>（主工程）或
            // <root>\tools\Probe\bin\Debug\<tfm>（探针）向上回到 <root>。
            var dir = new DirectoryInfo(exeDir);
            for (var up = 0; up < 8 && dir is not null; up++)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Sillshot", "Assets", "tessdata");
                if (Directory.Exists(candidate)) { list.Add(candidate); break; }
                dir = dir.Parent;
            }
        }
        catch { /* 目录解析失败就用空列表，IsAvailable 自然为 false */ }

        return list.ToArray();
    }

    /// <summary>tessdata 目录（存在且含 chi_sim 的那个）。找不到为 null。</summary>
    public static string? TessdataDir => Array.Find(TessdataDirs, d => File.Exists(Path.Combine(d, "chi_sim.traineddata")));

    /// <summary>
    /// 离线 OCR 是否可用：找到 tessdata 目录且中/英语言包齐全。
    /// 结果缓存——语言包在运行期不会消失。
    /// </summary>
    public static readonly bool IsAvailable = TessdataDir is not null
        && File.Exists(Path.Combine(TessdataDir!, "eng.traineddata"));

    /// <summary>语言包状态描述（设置页与按钮 ToolTip 用）。</summary>
    public static string StatusText => (TessdataDir, IsAvailable) switch
    {
        (null, _) => "未找到语言包（tessdata\\chi_sim.traineddata）",
        (_, false) => "缺少英文语言包 eng.traineddata",
        _ => $"离线就绪（{Path.GetFileName(TessdataDir)}）",
    };

    /// <summary>
    /// 用 Tesseract 识别位图文字（中英混合，chi_sim+eng 组合识别）。
    /// 失败返回空字符串，绝不抛异常（与 Windows OCR 通道同一契约）。
    /// </summary>
    public static string Recognize(System.Windows.Media.Imaging.BitmapSource source)
    {
        if (!IsAvailable || source is null) return "";
        var engine = AcquireEngine("chi_sim+eng");
        if (engine is null) return "";

        try
        {
            using var pix = PixConverter.ToPix(source);
            lock (Gate)   // TesseractEngine 非线程安全
            {
                using var page = engine.Process(pix);
                var raw = page.GetText() ?? "";
                // v1.2.2：中文行内空格是 Tesseract 插值残留，按 CJK 规则收紧。
                return Sillshot.Core.OcrPreprocess.CollapseCjkSpaces(raw);
            }
        }
        catch (Exception ex)
        {
            Log.Error("离线 OCR 识别失败", ex);
            return "";
        }
    }

    /// <summary>
    /// 带**行级几何**的识别（v1.2.2 翻译覆盖层用）：每行文本 + 包围盒
    /// （输入位图像素坐标，按行拼装自词级结果）。
    /// 失败返回空列表，绝不抛异常。
    /// </summary>
    public static IReadOnlyList<OcrLineResult> RecognizeLines(System.Windows.Media.Imaging.BitmapSource source)
    {
        var lines = new List<OcrLineResult>();
        if (!IsAvailable || source is null) return lines;
        var engine = AcquireEngine("chi_sim+eng");
        if (engine is null) return lines;

        try
        {
            using var pix = PixConverter.ToPix(source);
            lock (Gate)
            {
                using var page = engine.Process(pix);
                using var iter = page.GetIterator();
                iter.Begin();

                const PageIteratorLevel Level = PageIteratorLevel.TextLine;
                do
                {
                    var text = iter.GetText(Level);
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    if (iter.TryGetBoundingBox(Level, out var rect))
                    {
                        // v1.2.2：行内同样收紧 CJK 空格（覆盖层与整段文本同一口径）。
                        lines.Add(new OcrLineResult(
                            Sillshot.Core.OcrPreprocess.CollapseCjkSpaces(text.Trim()),
                            rect.X1, rect.Y1, rect.Width, rect.Height));
                    }
                }
                while (iter.Next(Level));
            }
        }
        catch (Exception ex)
        {
            Log.Error("离线 OCR（带几何）识别失败", ex);
        }
        return lines;
    }

    /// <summary>一行识别结果的薄记录（文本 + 位图像素包围盒）。</summary>
    public sealed record OcrLineResult(string Text, int X, int Y, int Width, int Height);

    /// <summary>取（或创建）指定语言组合的引擎。创建失败缓存 null，避免反复重试。</summary>
    private static TesseractEngine? AcquireEngine(string languages)
    {
        lock (Gate)
        {
            if (EngineCache.TryGetValue(languages, out var cached)) return cached;
        }

        TesseractEngine? created = null;
        try
        {
            created = new TesseractEngine(TessdataDir, languages, EngineMode.Default);
            // 页面分段模式保持引擎默认（PSM 3 = 全自动），截图场景最稳；
            // 词间空格保留交给预处理后的二值化输出，Tesseract 默认即可。
        }
        catch (Exception ex)
        {
            Log.Error($"创建 Tesseract 引擎失败（{languages}）", ex);
            created = null;
        }

        lock (Gate)
        {
            EngineCache[languages] = created;
        }
        return created;
    }
}

/// <summary>BitmapSource → Tesseract Pix 的转换（走 PNG 编码中转，一次性成本可接受）。</summary>
internal static class PixConverter
{
    public static Tesseract.Pix ToPix(System.Windows.Media.Imaging.BitmapSource source)
    {
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return Tesseract.Pix.LoadFromMemory(ms.ToArray());
    }
}
