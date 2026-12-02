namespace Sillshot.Core;

/// <summary>
/// OCR 前的图像预处理（v0.5.1）。
///
/// 为什么需要：Windows 内置 OCR 引擎对小字号、低对比度、带背景纹理的截图识别率很差。
/// 实测同一张图，直接喂原图可能只认出零星几个字；放大 2 倍 + 增强对比后再喂，
/// 识别率显著提升。这不是"调参玄学"——OCR 引擎内部按固定窗口做特征提取，
/// 输入分辨率越高，单字占的像素越多，笔画分离得越清楚。
///
/// 本类是**纯逻辑**（操作 BGRA 字节数组），不依赖 WPF，可单测。
/// 调用方负责把 BitmapSource 转成 BGRA 数组、处理后转回来。
/// </summary>
public static class OcrPreprocess
{
    /// <summary>
    /// 小图的放大倍数上限。超过这个倍数的图不再放大（否则内存与耗时都失控）。
    /// v1.2.1：2.0 → 3.0 —— 中英混排截图里最小的往往是大段英文的小字号说明，
    /// 2 倍放不下 OCR 引擎的特征窗口，3 倍对 10px 级别的小字提升明显。
    /// </summary>
    public const double MaxUpscale = 3.0;

    /// <summary>放大后的像素上限（宽×高）。超过就降低倍数，避免 OOM。</summary>
    public const long MaxPixelsAfterUpscale = 24_000_000;

    /// <summary>
    /// 计算该图应该放大多少倍。
    ///
    /// 规则（v1.2.1 细化）：
    /// - 短边 >= 1400px 不放大（已够大）
    /// - 短边 &lt; 700px 按 <see cref="MaxUpscale"/> 放大（最需要救的小图）
    /// - 700~1400px 之间线性从 3.0 衰减到 1.0（连续过渡，避免阈值两侧跳变）
    /// - 不超过 <see cref="MaxPixelsAfterUpscale"/>，结果不小于 1（永不缩小）
    /// </summary>
    public static double SuggestedScale(int width, int height)
    {
        if (width <= 0 || height <= 0) return 1.0;

        var shortSide = Math.Min(width, height);
        if (shortSide >= 1400) return 1.0;

        // 原图本身已经超过面积上限：无论如何都会超，只能按 1 倍喂（不放大）。
        // 注意这里必须提前返回——否则下面的 sqrt 会算出 <1 的值，被 Max 夹成 1，
        // 看起来"没放大"但调用方可能仍以为面积已达标。
        var originalPixels = (double)width * height;
        if (originalPixels >= MaxPixelsAfterUpscale) return 1.0;

        // 短边 700 以下满倍、1400 线性衰减到 1：连续规则让中英混排的常规截图
        // （1280~1400 宽）也能拿到 1.0~1.5 的温和放大，而不是一分钱不加。
        var scale = shortSide <= 700
            ? MaxUpscale
            : 1.0 + (MaxUpscale - 1.0) * (1400 - shortSide) / (1400 - 700);

        // 按面积上限收敛：w*s*h*s <= MaxPixels → s <= sqrt(MaxPixels/(w*h))
        var maxByArea = Math.Sqrt(MaxPixelsAfterUpscale / originalPixels);
        if (scale > maxByArea) scale = maxByArea;

        return Math.Max(1.0, scale);
    }

    /// <summary>
    /// 增强对比度：把像素值向两端拉开，让文字（深色）与背景（浅色）分得更开。
    ///
    /// 算法：以直方图的 2% / 98% 分位作为黑场与白场，线性拉伸到 0~255。
    /// 用分位数而不是直接看 min/max：截图里常有一两个极值噪点，
    /// 按 min/max 拉伸会让整图几乎不变（对比度没提升）。
    /// </summary>
    /// <param name="bgra">BGRA 像素数组（原地修改）。</param>
    /// <param name="width">宽。</param>
    /// <param name="height">高。</param>
    public static void StretchContrast(byte[] bgra, int width, int height)
    {
        if (bgra is null || width <= 0 || height <= 0) return;
        var pixelCount = width * height;
        if (bgra.Length < pixelCount * 4) return;

        // 灰度直方图（只用绿色通道做代表：Weight 最大、对亮度贡献最高）
        var histogram = new int[256];
        for (var i = 0; i < pixelCount; i++)
        {
            histogram[bgra[i * 4 + 1]]++;
        }

        // 找 2% / 98% 分位
        var lowCount = (int)(pixelCount * 0.02);
        var highCount = (int)(pixelCount * 0.98);

        var low = 0;
        var acc = 0;
        for (var v = 0; v < 256; v++)
        {
            acc += histogram[v];
            if (acc >= lowCount) { low = v; break; }
        }

        var high = 255;
        acc = 0;
        for (var v = 255; v >= 0; v--)
        {
            acc += histogram[v];
            if (acc >= pixelCount - highCount) { high = v; break; }
        }

        // 黑白场太近说明已经是高对比图（或纯色图），拉伸没有意义还会放大噪声
        if (high - low < 24) return;

        var lut = new byte[256];
        var range = high - low;
        for (var v = 0; v < 256; v++)
        {
            var mapped = (v - low) * 255 / range;
            lut[v] = (byte)Math.Clamp(mapped, 0, 255);
        }

        for (var i = 0; i < pixelCount; i++)
        {
            var o = i * 4;
            bgra[o] = lut[bgra[o]];         // B
            bgra[o + 1] = lut[bgra[o + 1]]; // G
            bgra[o + 2] = lut[bgra[o + 2]]; // R
            // A 不动
        }
    }

    /// <summary>
    /// 中英混排文本二值化（v1.2.1）：按整图灰度中位数自动定黑白阈值。
    ///
    /// 为什么不用 Otsu：Otsu 在"大面积背景 + 少量文字"的截图上会把阈值拉向
    /// 背景主色，浅色背景上的深色小字（英文说明、路径、代码）笔画边缘发灰。
    /// 中位数阈值对背景/文字比例不敏感——背景占 95% 也只影响中位数的位置，
    /// 阈值始终落在"背景亮、文字暗"的分界上。
    ///
    /// 深色主题截图（背景暗、文字亮）同样适用：中位数落在背景灰度上，
    /// 亮文字 &gt; 阈值 → 白，暗背景 &lt; 阈值 → 黑，输出自动变成
    /// "白底黑字"，正是 OCR 引擎最吃的形态。
    ///
    /// <paramref name="softness"/>：过渡带半宽（0 = 硬二值）。默认 24：
    /// 在阈值 ±24 灰度内做线性过渡而不是硬切，抗锯齿边缘不会出锯齿状毛刺。
    /// 返回单通道结果的 BGRA 形式（B=G=R=灰度，A 保留）。
    /// </summary>
    public static void BinarizeByMedian(byte[] bgra, int width, int height, int softness = 24)
    {
        if (bgra is null || width <= 0 || height <= 0) return;
        var pixelCount = width * height;
        if (bgra.Length < pixelCount * 4) return;

        // 亮度 = Rec.601 加权灰度（与 StretchContrast 的绿通道口径不同——
        // 二值化对红色文字敏感，绿通道近似会把红字当背景丢掉）。
        var grays = new byte[pixelCount];
        var histogram = new int[256];
        for (var i = 0; i < pixelCount; i++)
        {
            var o = i * 4;
            var luma = (bgra[o] * 114 + bgra[o + 1] * 587 + bgra[o + 2] * 299) / 1000;
            grays[i] = (byte)luma;
            histogram[luma]++;
        }

        // 中位数：偶数个像素取「上/下两个中间值的平均」——50/50 分布（暗底亮字各半）时
        // 若只取下中位，会恰好落在暗值上，暗像素全部落进过渡带输出 128 而不是 0。
        // 两个中位平均后阈值落在两团颜色的正中间，黑白两侧都能干净切出去。
        var lowerIdx = (pixelCount - 1) / 2;
        var upperIdx = pixelCount / 2;
        var lower = -1;
        var upper = -1;
        var acc = 0;
        for (var v = 0; v < 256; v++)
        {
            acc += histogram[v];
            if (lower < 0 && acc > lowerIdx) lower = v;
            if (acc > upperIdx) { upper = v; break; }
        }
        var median = (lower + upper) / 2;

        var soft = Math.Max(0, softness);
        for (var i = 0; i < pixelCount; i++)
        {
            var o = i * 4;
            var g = grays[i];

            byte mapped;
            if (g > median + soft) mapped = 255;          // 亮 → 纸
            else if (g < median - soft) mapped = 0;       // 暗 → 墨
            else
            {
                // 过渡带线性映射：中位数处 = 128，保持抗锯齿边缘平滑。
                mapped = (byte)Math.Clamp((g - median) * 128 / Math.Max(1, soft) + 128, 0, 255);
            }

            bgra[o] = mapped;
            bgra[o + 1] = mapped;
            bgra[o + 2] = mapped;
            // A 不动
        }
    }

    /// <summary>
    /// 最近的放大倍数（用于日志与测试断言）。
    /// </summary>
    public static bool ShouldUpscale(int width, int height) => SuggestedScale(width, height) > 1.0;

    /// <summary>
    /// 中文文本去赘空格（v1.2.2）：识别文字之后**中文字符之间**的空格几乎都是
    /// Tesseract 的插值残留——LSTM 对相邻汉字的间隔拿不准时按英文习惯插一个空格，
    /// 但中文排版本来就没有词间空格。
    ///
    /// 规则（保守，只删确定错的）：
    /// - CJK 字符 与 CJK 字符 之间的空格 → 删（含全角空格）
    /// - CJK 与 全角标点 之间的空格 → 删
    /// - 数字/拉丁字母 **内部**的空格一律保留（"Hello world"、"30 秒" 的语义空格不动）
    /// - 行首行尾空白清掉
    ///
    /// 纯函数（可单测）：<c>"你 好 世 界"</c> → <c>"你好世界"</c>；
    /// <c>"Hello world 你 好"</c> → <c>"Hello world 你好"</c>。
    /// </summary>
    public static string CollapseCjkSpaces(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        var lineStart = true;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            // 只关心空格（半角 + 全角）。
            var isSpace = c == ' ' || c == '\u3000';
            if (!isSpace)
            {
                sb.Append(c);
                lineStart = false;
                continue;
            }

            // 行/段边界上的空白直接丢（调用方逐行处理时行尾空白无意义）。
            var prev = sb.Length > 0 ? sb[^1] : '\0';
            if (lineStart || prev == '\n' || prev == '\0')
            {
                continue;   // 行首空白丢弃
            }

            // 找下一个非空白字符，判断它和前一个字符是否都是"CJK 家族"。
            var j = i + 1;
            while (j < text.Length && (text[j] == ' ' || text[j] == '\u3000')) j++;
            var next = j < text.Length ? text[j] : '\0';

            if (next == '\n' || next == '\0')
            {
                continue;   // 行尾空白丢弃
            }

            if (IsCjkFamily(prev) && IsCjkFamily(next))
            {
                // 两侧都是 CJK：这个空格是插值残留，删。
                i = j - 1;   // 连续空格一并吃掉
                continue;
            }

            // 其它情况（英文词内、英文与数字间……）保留一个空格。
            sb.Append(' ');
        }

        return sb.ToString();
    }

    /// <summary>
    /// CJK 家族判定：汉字 + 中文标点（全角逗号句号等）+ 全角括号引号。
    /// 这些字符之间的空格在中文排版里都不该存在。
    /// </summary>
    public static bool IsCjkFamily(char c)
    {
        // CJK 统一表意文字 + 扩展 A 区
        if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF)) return true;
        // 全角标点（，。！？；：（）《》“”‘’—— 等）
        if (c >= 0x3000 && c <= 0x303F) return true;
        // 全角形式（！＂＃　等 ASCII 全角变体）
        if (c >= 0xFF00 && c <= 0xFFEF) return true;
        return false;
    }
}
