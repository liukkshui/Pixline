namespace Sillshot.Core;

/// <summary>多区域背景分析结果：驱动绳索配色与滞回稳定。</summary>
public readonly record struct BackgroundToneDecision(
    string Tone,
    double WeightedLuminance,
    double MedianLuminance,
    double RegionSpread,
    double AverageLocalContrast,
    bool IsComplexMixed);

/// <summary>
/// 桌面深浅判定：决定绳子和夹子该画成白、石墨灰还是混合双层保护。
/// 纯计算（无 WPF/无 IO），便于单测。真实采样由 Line/LightnessProbe 负责。
/// </summary>
public static class SurfaceContrast
{
    /// <summary>
    /// 低于这个亮度就用亮色（白绳），高于就用暗色（石墨灰绳）。
    /// 0.5 是感知中点：深色壁纸（&lt;0.5）配银白绳对比强，浅色壁纸配石墨灰绳。
    /// </summary>
    public const double Threshold = 0.5;

    /// <summary>滞回下界：亮度低于 0.44 明确切为亮色（银白绳）。</summary>
    public const double DarkToLightBound = 0.44;

    /// <summary>滞回上界：亮度高于 0.56 明确切为暗色（石墨灰绳）。</summary>
    public const double LightToDarkBound = 0.56;

    /// <summary>相对亮度（Rec. 709 加权）。输入 sRGB 0..255，返回 0..1。</summary>
    public static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Linear(byte v)
        {
            var s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    /// <summary>
    /// 一帧 BGRA32 像素（不含行尾填充）的平均亮度。
    /// 用抽样而不是全量：一块 40 像素高的条带全量也就几万像素，
    /// 但按 16 步长跳着取已经足够稳定，且不受噪点/孤立亮点影响。
    /// </summary>
    public static double AverageLuminance(ReadOnlySpan<byte> bgra, int stride, int width, int height)
    {
        if (width <= 0 || height <= 0 || stride < width * 4) return 0.5;

        const int step = 16;
        var sum = 0.0;
        var count = 0;

        for (var y = 0; y < height; y += step)
        {
            var rowStart = y * stride;
            for (var x = 0; x < width; x += step)
            {
                var i = rowStart + x * 4;
                sum += RelativeLuminance(bgra[i + 2], bgra[i + 1], bgra[i]);
                count++;
            }
        }

        return count == 0 ? 0.5 : sum / count;
    }

    /// <summary>
    /// 多区域感知亮度与背景复杂度分析（12～24 个水平分区），
    /// 对极亮/极暗异常像素降权，支持混合/复杂壁纸双层边缘保护及滞回防抖。
    /// 返回 tone："light"（银白绳）、"dark"（石墨灰绳）、"grey"（双层保护）。
    /// </summary>
    public static BackgroundToneDecision AnalyzeRopeBackground(
        ReadOnlySpan<byte> bgra,
        int stride,
        int width,
        int height,
        string? previousTone = null,
        int regions = 16)
    {
        if (width <= 0 || height <= 0 || stride < width * 4)
            return new BackgroundToneDecision(previousTone is "light" or "dark" or "grey" ? previousTone : "dark", 0.5, 0.5, 0, 0, false);

        var regionCount = Math.Clamp(regions, 12, 24);
        var regionWidth = Math.Max(1, width / regionCount);
        var regionLumas = new List<double>(regionCount);
        var localContrasts = new List<double>(regionCount);
        var allWeightedSum = 0.0;
        var allWeight = 0.0;

        var stepY = Math.Max(1, height / 6);
        for (var r = 0; r < regionCount; r++)
        {
            var x0 = r * regionWidth;
            var x1 = r == regionCount - 1 ? width : Math.Min(width, x0 + regionWidth);
            if (x1 <= x0) continue;

            var stepX = Math.Max(1, (x1 - x0) / 8);
            var sumW = 0.0;
            var wTotal = 0.0;
            var minL = 1.0;
            var maxL = 0.0;

            for (var y = 0; y < height; y += stepY)
            {
                var rowStart = y * stride;
                for (var x = x0; x < x1; x += stepX)
                {
                    var idx = rowStart + x * 4;
                    if (idx + 2 >= bgra.Length) continue;
                    var l = RelativeLuminance(bgra[idx + 2], bgra[idx + 1], bgra[idx]);
                    // 极亮 (>0.95) 或极暗 (<0.05) 异常高光/黑边像素适度降权，防止少量高光窗口误导整条绳子。
                    var weight = l is > 0.95 or < 0.05 ? 0.35 : 1.0;
                    sumW += l * weight;
                    wTotal += weight;
                    allWeightedSum += l * weight;
                    allWeight += weight;
                    if (l < minL) minL = l;
                    if (l > maxL) maxL = l;
                }
            }

            if (wTotal > 0)
            {
                regionLumas.Add(sumW / wTotal);
                localContrasts.Add(maxL - minL);
            }
        }

        if (regionLumas.Count == 0 || allWeight <= 0)
            return new BackgroundToneDecision(previousTone is "light" or "dark" or "grey" ? previousTone : "dark", 0.5, 0.5, 0, 0, false);

        var weightedMean = allWeightedSum / allWeight;
        regionLumas.Sort();
        var mid = regionLumas.Count / 2;
        var median = regionLumas.Count % 2 == 1
            ? regionLumas[mid]
            : (regionLumas[mid - 1] + regionLumas[mid]) / 2.0;

        var spread = regionLumas[^1] - regionLumas[0];
        var avgContrast = localContrasts.Count > 0 ? localContrasts.Average() : 0.0;
        var combined = weightedMean * 0.45 + median * 0.55;

        // 统计跨亮暗两端的区域比例，区分真正的"深浅混合壁纸"。
        var darkCount = regionLumas.Count(l => l < 0.38);
        var brightCount = regionLumas.Count(l => l > 0.62);
        var isMixedEnds = darkCount >= Math.Max(2, regionLumas.Count / 5) &&
                          brightCount >= Math.Max(2, regionLumas.Count / 5);
        var isHighComplexity = isMixedEnds || (spread > 0.58 && avgContrast > 0.42);

        string tone;
        if (isHighComplexity)
        {
            tone = "grey";
        }
        else if (combined < DarkToLightBound)
        {
            tone = "light";
        }
        else if (combined > LightToDarkBound)
        {
            tone = "dark";
        }
        else
        {
            // 临界带 [0.44, 0.56] 启用滞回：沿用上一次有效色调，避免在阈值附近反复跳变。
            tone = previousTone is "light" or "dark"
                ? previousTone
                : (combined < Threshold ? "light" : "dark");
        }

        return new BackgroundToneDecision(tone, weightedMean, median, spread, avgContrast, isHighComplexity);
    }

    /// <summary>深色背景 → 用亮色前景（银白绳）。</summary>
    public static bool UseLightForeground(double luminance) => luminance < Threshold;
}
