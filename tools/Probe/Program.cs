namespace Sillshot.Probe;

using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Services;

/// <summary>
/// v1.2.2 离线能力探针：验证 Tesseract OCR 与 ONNX 翻译在真实模型上工作。
/// 独立进程跑，退出码 0 = 全部通过。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 诊断模式：--inspect <modelDir> 列出 ONNX 元数据后退出。
        if (args.Length >= 2 && args[0] == "--inspect")
        {
            ModelInspector.Inspect(args[1]);
            return 0;
        }

        // 诊断模式：--decode <modelDir> 步进打印 en→zh 解码。
        if (args.Length >= 2 && args[0] == "--decode")
        {
            DecodeProbe.Run(args[1]);
            return 0;
        }

        // 诊断模式：--panprobe 复现手型拖动事件链（SendInput 真拖）。
        if (args.Length >= 1 && args[0] == "--panprobe")
        {
            return SillshotProbe.PanProbe.Run();
        }

        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
            if (ok) pass++; else fail++;
        }

        // WPF 位图 API 需要_STA_ 线程；探针全程单线程即可。
        // ---- 1. 离线 OCR：真实中文位图 ----
        Console.WriteLine($"OfflineOcr.IsAvailable = {OfflineOcrService.IsAvailable}");
        Console.WriteLine($"OfflineOcr.StatusText = {OfflineOcrService.StatusText}");

        var bmp = RenderText("窗拍测试 OCR 一二三");
        Check("离线OCR-位图创建", bmp is not null, $"{bmp?.PixelWidth}x{bmp?.PixelHeight}");

        if (bmp is not null)
        {
            var text = OfflineOcrService.Recognize(bmp).Replace("\n", " ").Trim();
            var hasAny = text.Length > 0;
            var hasDigits = text.Contains('1') || text.Contains('2') || text.Contains('3')
                || text.Contains('一') || text.Contains('二') || text.Contains('三')
                || text.Contains("OCR");
            Check("离线OCR-中文识别", hasAny && hasDigits, $"识别出:「{text}」");
        }

        // ---- 2. 离线翻译：两个方向 ----
        Console.WriteLine($"Translation.StatusText = {TranslationService.StatusText}");
        Console.WriteLine($"en→zh ready = {TranslationService.IsDirectionReady(true)}");
        Console.WriteLine($"zh→en ready = {TranslationService.IsDirectionReady(false)}");

        if (TranslationService.IsDirectionReady(true))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var t = TranslationService.TranslateAsync("Hello world, this is a test.").GetAwaiter().GetResult();
            sw.Stop();
            var ok = !string.IsNullOrWhiteSpace(t);
            Check("离线翻译-en2zh", ok, $"「Hello world, this is a test.」→「{t}」 ({sw.ElapsedMilliseconds}ms)");
        }
        else
        {
            Check("离线翻译-en2zh", false, "模型未就绪");
        }

        // 分词诊断：en→zh 词表对英文句子的覆盖率
        Console.WriteLine(Sillshot.Services.TranslationService.DescribeTokenization("Hello world, this is a test.", true));
        Console.WriteLine(Sillshot.Services.TranslationService.DescribeInference("Hello world, this is a test.", true));

        if (TranslationService.IsDirectionReady(false))
        {
            var t = TranslationService.TranslateAsync("今天天气很好").GetAwaiter().GetResult();
            var ok = !string.IsNullOrWhiteSpace(t);
            Check("离线翻译-zh2en", ok, $"「今天天气很好」→「{t}」");
        }
        else
        {
            Check("离线翻译-zh2en", false, "模型未就绪");
        }

        // ---- 3. 语言判定回归 ----
        Check("判向-中文", TranslationService.LooksMostlyChinese("今天天气很好"), "");
        Check("判向-英文", !TranslationService.LooksMostlyChinese("Hello world"), "");
        Check("判向-混排中文主导", TranslationService.LooksMostlyChinese("这个接口的 timeout 是 30 秒"), "");

        // ---- 4. v1.2.2 译文覆盖层：按行切分 ----
        var t3 = Sillshot.Editor.EditorOverlay.SplitTranslation("全世界你好,这是个测试。今天天气很好。", 3);
        Check("覆盖层-切3份", t3.Length == 3 && t3.All(s => s.Length > 0),
            string.Join(" | ", t3));
        var t1 = Sillshot.Editor.EditorOverlay.SplitTranslation("单一句子", 1);
        Check("覆盖层-切1份", t1.Length == 1 && t1[0] == "单一句子", t1[0]);

        // ---- 5. v1.2.2 线程参数 ----
        var rec = Sillshot.Services.TranslationPerformance.RecommendedThreadLimit;
        Check("线程-推荐值合理", rec >= 1 && rec <= Environment.ProcessorCount,
            $"推荐 {rec} / 全核 {Environment.ProcessorCount}");

        // ---- 6. v1.2.2 OCR 空格收紧（识别路径出口同一函数）----
        Check("空格-中文间删除", Sillshot.Core.OcrPreprocess.CollapseCjkSpaces("你 好 世 界") == "你好世界", "");
        Check("空格-英文保留", Sillshot.Core.OcrPreprocess.CollapseCjkSpaces("Hello world 你 好") == "Hello world 你好", "");

        Console.WriteLine($"=== PASS={pass} FAIL={fail} ===");
        return fail == 0 ? 0 : 1;
    }

    /// <summary>用 WPF 渲染一张白底黑字位图（无需真实截图）。</summary>
    private static BitmapSource? RenderText(string text)
    {
        try
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 600, 120));
                var ft = new FormattedText(
                    text,
                    System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei"),
                    36,
                    Brushes.Black,
                    1.25);
                dc.DrawText(ft, new Point(20, 30));
            }

            var rtb = new RenderTargetBitmap(600, 120, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"位图渲染失败: {ex.Message}");
            return null;
        }
    }
}
