namespace Sillshot.Core;

/// <summary>纯色 RGBA（0..255），独立于 WPF，便于 Core 层纯逻辑计算与单测。</summary>
public readonly record struct RgbaColor(byte A, byte R, byte G, byte B)
{
    public static RgbaColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);

    public static RgbaColor Lerp(RgbaColor a, RgbaColor b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return new RgbaColor(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public bool ApproximatelyEquals(RgbaColor other, int tolerance = 2) =>
        Math.Abs(A - other.A) <= tolerance &&
        Math.Abs(R - other.R) <= tolerance &&
        Math.Abs(G - other.G) <= tolerance &&
        Math.Abs(B - other.B) <= tolerance;
}

/// <summary>绳索自动配色解析后的视觉模式。</summary>
public enum RopeVisualMode
{
    /// <summary>深色背景 → 银灰色绳索。</summary>
    LightOnDark,
    /// <summary>浅色背景 → 石墨灰色绳索。</summary>
    DarkOnLight,
    /// <summary>高对比复杂背景 → 中性双层轮廓保护。</summary>
    ComplexDualOutline,
    /// <summary>明确黑白分屏 → 有限节点局部平滑渐变。</summary>
    SplitGradient,
}

/// <summary>单个渐变节点（用于绳索横跨深浅分屏时的局部平滑过渡）。</summary>
public readonly record struct RopeColorStop(
    double Offset,
    double BackgroundLuminance,
    RgbaColor Body,
    RgbaColor WeaveAccent,
    RgbaColor Outline,
    RgbaColor Highlight,
    RgbaColor Shadow);

/// <summary>
/// 绳索完整视觉配色快照（可直接驱动 RopeVisual 渲染与 200~300ms 平滑插值，
/// 同时为每个夹子提供按位置查询的局部背景明暗信息）。
/// </summary>
public sealed record RopeColorStyle(
    RopeVisualMode Mode,
    double GlobalBackgroundLuminance,
    bool IsComplexBackground,
    RgbaColor Body,
    RgbaColor WeaveAccent,
    RgbaColor Outline,
    RgbaColor Highlight,
    RgbaColor Shadow,
    RopeColorStop[] Stops)
{
    /// <summary>浅色背景：石墨灰主绳（#62666D）+ 细腻编织暗丝 + 柔和阴影 + 克制高光。</summary>
    public static readonly RopeColorStyle DarkOnLightPreset = CreateUniform(
        RopeVisualMode.DarkOnLight,
        bgLuma: 0.85,
        isComplex: false,
        body: new RgbaColor(0xF5, 0x62, 0x66, 0x6D),
        weaveAccent: new RgbaColor(0x6E, 0x45, 0x49, 0x50),
        outline: new RgbaColor(0x68, 0x3A, 0x3E, 0x46),
        highlight: new RgbaColor(0x76, 0xB8, 0xBE, 0xC8),
        shadow: new RgbaColor(0x24, 0x00, 0x00, 0x00));

    /// <summary>深色背景：银灰主绳（#D5D8DE）+ 编织微暗丝 + 暗色轮廓 + 柔和高光。</summary>
    public static readonly RopeColorStyle LightOnDarkPreset = CreateUniform(
        RopeVisualMode.LightOnDark,
        bgLuma: 0.15,
        isComplex: false,
        body: new RgbaColor(0xF6, 0xD5, 0xD8, 0xDE),
        weaveAccent: new RgbaColor(0x64, 0x93, 0x9A, 0xA6),
        outline: new RgbaColor(0xB8, 0x26, 0x2A, 0x32),
        highlight: new RgbaColor(0xB8, 0xF5, 0xF7, 0xFA),
        shadow: new RgbaColor(0x40, 0x00, 0x00, 0x00));

    /// <summary>复杂/高对比背景：稳定中性灰芯 + 双层细描边保护，防止绳索消失。</summary>
    public static readonly RopeColorStyle ComplexPreset = CreateUniform(
        RopeVisualMode.ComplexDualOutline,
        bgLuma: 0.50,
        isComplex: true,
        body: new RgbaColor(0xF5, 0xBE, 0xC3, 0xCC),
        weaveAccent: new RgbaColor(0x72, 0x7A, 0x82, 0x8F),
        outline: new RgbaColor(0xDE, 0x2A, 0x2E, 0x36),
        highlight: new RgbaColor(0x9A, 0xF0, 0xF3, 0xF8),
        shadow: new RgbaColor(0x36, 0x00, 0x00, 0x00));

    public bool UseGradient => Mode == RopeVisualMode.SplitGradient && Stops.Length >= 2;

    /// <summary>按绳索水平归一化位置 (0..1) 查询该处的背景感知亮度，供夹子协同适配明暗。</summary>
    public double SampleBackgroundLuminanceAt(double normalizedX)
    {
        if (Stops.Length == 0) return GlobalBackgroundLuminance;
        if (Stops.Length == 1) return Stops[0].BackgroundLuminance;

        var x = Math.Clamp(normalizedX, 0.0, 1.0);
        if (x <= Stops[0].Offset) return Stops[0].BackgroundLuminance;
        if (x >= Stops[^1].Offset) return Stops[^1].BackgroundLuminance;

        for (var i = 0; i < Stops.Length - 1; i++)
        {
            var a = Stops[i];
            var b = Stops[i + 1];
            if (x >= a.Offset && x <= b.Offset)
            {
                var span = b.Offset - a.Offset;
                var t = span > 1e-6 ? (x - a.Offset) / span : 0.0;
                return a.BackgroundLuminance + (b.BackgroundLuminance - a.BackgroundLuminance) * t;
            }
        }
        return GlobalBackgroundLuminance;
    }

    public bool VisuallyEquals(RopeColorStyle? other)
    {
        if (other is null) return false;
        if (Mode != other.Mode || IsComplexBackground != other.IsComplexBackground) return false;
        if (!Body.ApproximatelyEquals(other.Body, 2) ||
            !Outline.ApproximatelyEquals(other.Outline, 2) ||
            !Highlight.ApproximatelyEquals(other.Highlight, 2))
        {
            return false;
        }
        if (Math.Abs(GlobalBackgroundLuminance - other.GlobalBackgroundLuminance) > 0.035)
            return false;

        if (Stops.Length != other.Stops.Length) return false;
        for (var i = 0; i < Stops.Length; i++)
        {
            if (!Stops[i].Body.ApproximatelyEquals(other.Stops[i].Body, 3))
                return false;
        }
        return true;
    }

    /// <summary>在两个完整配色状态间做平滑插值，支持中途被打断后从当前帧无缝过渡。</summary>
    public static RopeColorStyle Lerp(RopeColorStyle from, RopeColorStyle to, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        if (t <= 0.0) return from;
        if (t >= 1.0) return to;

        var stopCount = Math.Max(from.Stops.Length, to.Stops.Length);
        if (stopCount < 2) stopCount = RopeColorEngine.GradientNodeCount;

        var stops = new RopeColorStop[stopCount];
        for (var i = 0; i < stopCount; i++)
        {
            var offset = stopCount == 1 ? 0.5 : i / (double)(stopCount - 1);
            var sa = SampleStop(from, offset);
            var sb = SampleStop(to, offset);
            stops[i] = new RopeColorStop(
                offset,
                sa.BackgroundLuminance + (sb.BackgroundLuminance - sa.BackgroundLuminance) * t,
                RgbaColor.Lerp(sa.Body, sb.Body, t),
                RgbaColor.Lerp(sa.WeaveAccent, sb.WeaveAccent, t),
                RgbaColor.Lerp(sa.Outline, sb.Outline, t),
                RgbaColor.Lerp(sa.Highlight, sb.Highlight, t),
                RgbaColor.Lerp(sa.Shadow, sb.Shadow, t));
        }

        var useGrad = from.UseGradient || to.UseGradient;
        var mode = useGrad ? RopeVisualMode.SplitGradient : to.Mode;
        return new RopeColorStyle(
            mode,
            from.GlobalBackgroundLuminance + (to.GlobalBackgroundLuminance - from.GlobalBackgroundLuminance) * t,
            t < 0.5 ? from.IsComplexBackground : to.IsComplexBackground,
            RgbaColor.Lerp(from.Body, to.Body, t),
            RgbaColor.Lerp(from.WeaveAccent, to.WeaveAccent, t),
            RgbaColor.Lerp(from.Outline, to.Outline, t),
            RgbaColor.Lerp(from.Highlight, to.Highlight, t),
            RgbaColor.Lerp(from.Shadow, to.Shadow, t),
            stops);
    }

    private static RopeColorStop SampleStop(RopeColorStyle style, double offset)
    {
        if (style.Stops.Length == 0)
        {
            return new RopeColorStop(offset, style.GlobalBackgroundLuminance,
                style.Body, style.WeaveAccent, style.Outline, style.Highlight, style.Shadow);
        }
        if (style.Stops.Length == 1) return style.Stops[0];

        var x = Math.Clamp(offset, 0.0, 1.0);
        if (x <= style.Stops[0].Offset) return style.Stops[0];
        if (x >= style.Stops[^1].Offset) return style.Stops[^1];

        for (var i = 0; i < style.Stops.Length - 1; i++)
        {
            var a = style.Stops[i];
            var b = style.Stops[i + 1];
            if (x >= a.Offset && x <= b.Offset)
            {
                var span = b.Offset - a.Offset;
                var k = span > 1e-6 ? (x - a.Offset) / span : 0.0;
                return new RopeColorStop(
                    x,
                    a.BackgroundLuminance + (b.BackgroundLuminance - a.BackgroundLuminance) * k,
                    RgbaColor.Lerp(a.Body, b.Body, k),
                    RgbaColor.Lerp(a.WeaveAccent, b.WeaveAccent, k),
                    RgbaColor.Lerp(a.Outline, b.Outline, k),
                    RgbaColor.Lerp(a.Highlight, b.Highlight, k),
                    RgbaColor.Lerp(a.Shadow, b.Shadow, k));
            }
        }
        return style.Stops[^1];
    }

    public static RopeColorStyle CreateUniform(
        RopeVisualMode mode,
        double bgLuma,
        bool isComplex,
        RgbaColor body,
        RgbaColor weaveAccent,
        RgbaColor outline,
        RgbaColor highlight,
        RgbaColor shadow)
    {
        var stops = new RopeColorStop[RopeColorEngine.GradientNodeCount];
        for (var i = 0; i < stops.Length; i++)
        {
            var offset = i / (double)(stops.Length - 1);
            stops[i] = new RopeColorStop(offset, bgLuma, body, weaveAccent, outline, highlight, shadow);
        }
        return new RopeColorStyle(mode, bgLuma, isComplex, body, weaveAccent, outline, highlight, shadow, stops);
    }

    /// <summary>根据局部背景亮度（0=纯黑, 1=纯白）生成平滑过渡的单点绳索色。</summary>
    public static RopeColorStop ForLocalLuminance(double offset, double bgLuma)
    {
        // 用柔和的 S 曲线在 [0.34, 0.66] 之间平滑映射，避免中间灰区域突兀跳变，
        // 同时保持纯浅区接近石墨灰 #62666D、纯深区接近银灰 #D5D8DE。
        var t = SmoothStep(0.32, 0.68, bgLuma);
        var light = LightOnDarkPreset;
        var dark = DarkOnLightPreset;
        return new RopeColorStop(
            offset,
            Math.Clamp(bgLuma, 0.0, 1.0),
            RgbaColor.Lerp(light.Body, dark.Body, t),
            RgbaColor.Lerp(light.WeaveAccent, dark.WeaveAccent, t),
            RgbaColor.Lerp(light.Outline, dark.Outline, t),
            RgbaColor.Lerp(light.Highlight, dark.Highlight, t),
            RgbaColor.Lerp(light.Shadow, dark.Shadow, t));
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        var u = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return u * u * (3.0 - 2.0 * u);
    }
}

/// <summary>单次稀疏条带采样的空间统计结果（无状态，供时间平滑器消费）。</summary>
public sealed record RopeSampleFrame(
    double GlobalLuminance,
    double MedianLuminance,
    double SpatialSpan,
    double AverageLocalContrast,
    int PolarityTransitions,
    double[] NodeLuminances);

/// <summary>时间防抖器每次更新的决策输出。</summary>
public readonly record struct RopeColorUpdate(
    RopeColorStyle Style,
    bool ShouldUpdateVisual,
    bool IsRapidChange,
    double RawLuminance,
    double SmoothedLuminance);

/// <summary>
/// 第 08 项核心算法：智能绳索背景感知、空间平滑、局部渐变与时间防抖。
/// 纯计算实现（零 WPF/GDI 依赖），通过 256 项 sRGB 线性查找表实现极低 CPU 占用。
/// </summary>
public static class RopeColorEngine
{
    public const int DefaultSampleSegments = 32;
    public const int MinSampleSegments = 24;
    public const int MaxSampleSegments = 48;
    public const int GradientNodeCount = 8;

    /// <summary>浅背景/深背景切换迟滞区间。</summary>
    public const double EnterLightOnDarkBound = 0.44;
    public const double EnterDarkOnLightBound = 0.56;

    /// <summary>复杂背景迟滞阈值（基于分段 P90-P10 局部对比度）。</summary>
    public const double EnterComplexContrast = 0.34;
    public const double ExitComplexContrast = 0.25;

    /// <summary>左右分屏渐变进入/退出迟滞阈值。</summary>
    public const double EnterSplitSpan = 0.34;
    public const double ExitSplitSpan = 0.24;

    /// <summary>预计算 sRGB 0..255 → 线性光强度查找表（避免高频 Math.Pow）。</summary>
    private static readonly double[] LinearLut = BuildLinearLut();

    private static double[] BuildLinearLut()
    {
        var lut = new double[256];
        for (var i = 0; i < 256; i++)
        {
            var s = i / 255.0;
            lut[i] = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    /// <summary>快速查表计算 Rec.709 感知亮度（与 SurfaceContrast.RelativeLuminance 数学等价）。</summary>
    public static double FastLuminance(byte r, byte g, byte b) =>
        0.2126 * LinearLut[r] + 0.7152 * LinearLut[g] + 0.0722 * LinearLut[b];

    /// <summary>
    /// 对绳索附近的 BGRA32 窄条带进行 24~48 段稀疏采样与稳健统计。
    /// 支持可选的水平排除区间（例如在特殊远控环境下避开卡片/夹子占据的 X 范围）。
    /// </summary>
    public static RopeSampleFrame AnalyzeStrip(
        ReadOnlySpan<byte> bgra,
        int stride,
        int width,
        int height,
        int segments = DefaultSampleSegments,
        ReadOnlySpan<(int StartX, int EndX)> excludedXRanges = default)
    {
        var segCount = Math.Clamp(segments, MinSampleSegments, MaxSampleSegments);
        var nodes = new double[GradientNodeCount];

        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < stride * height)
        {
            Array.Fill(nodes, 0.5);
            return new RopeSampleFrame(0.5, 0.5, 0.0, 0.0, 0, nodes);
        }

        // 每段在栈上最多采样 32 个像素点（4 行 × 8 列），做截尾稳健统计，零堆分配。
        Span<double> segLumas = stackalloc double[segCount];
        Span<bool> segValid = stackalloc bool[segCount];
        Span<double> segContrasts = stackalloc double[segCount];
        Span<double> localSamples = stackalloc double[32];

        var rows = Math.Min(4, height);
        var stepY = Math.Max(1, height / rows);
        var validCount = 0;

        for (var s = 0; s < segCount; s++)
        {
            var x0 = (int)((long)s * width / segCount);
            var x1 = (int)((long)(s + 1) * width / segCount);
            if (x1 <= x0) x1 = Math.Min(width, x0 + 1);

            var cols = Math.Min(8, Math.Max(1, x1 - x0));
            var stepX = Math.Max(1, (x1 - x0) / cols);
            var count = 0;

            for (var y = 0; y < height && count < localSamples.Length; y += stepY)
            {
                var rowOffset = y * stride;
                for (var x = x0; x < x1 && count < localSamples.Length; x += stepX)
                {
                    if (IsExcluded(x, excludedXRanges)) continue;
                    var idx = rowOffset + x * 4;
                    if (idx + 2 >= bgra.Length) break;
                    localSamples[count++] = FastLuminance(bgra[idx + 2], bgra[idx + 1], bgra[idx]);
                }
            }

            if (count == 0)
            {
                segValid[s] = false;
                segLumas[s] = 0.5;
                segContrasts[s] = 0.0;
                continue;
            }

            var slice = localSamples[..count];
            slice.Sort();

            // 15% 截尾均值 + 中位数，过滤少量文字、图标边缘与光标尖峰。
            var trim = count >= 8 ? count / 6 : 0;
            var sum = 0.0;
            var used = 0;
            for (var i = trim; i < count - trim; i++)
            {
                sum += slice[i];
                used++;
            }
            var trimmedMean = used > 0 ? sum / used : slice[count / 2];
            var median = count % 2 == 1
                ? slice[count / 2]
                : (slice[count / 2 - 1] + slice[count / 2]) * 0.5;

            var p10 = slice[(int)((count - 1) * 0.10)];
            var p90 = slice[(int)((count - 1) * 0.90)];

            segLumas[s] = trimmedMean * 0.55 + median * 0.45;
            segContrasts[s] = Math.Max(0.0, p90 - p10);
            segValid[s] = true;
            validCount++;
        }

        if (validCount == 0)
        {
            Array.Fill(nodes, 0.5);
            return new RopeSampleFrame(0.5, 0.5, 0.0, 0.0, 0, nodes);
        }

        // 用最近邻有效段填补被排除的段落，保持空间连续性。
        FillExcludedSegments(segLumas, segValid);

        // 两次 [0.25, 0.5, 0.25] 空间平滑，抑制小图标/细边框引起的局部毛刺。
        Span<double> smoothed = stackalloc double[segCount];
        Smooth1D(segLumas, smoothed);
        Smooth1D(smoothed, segLumas);

        // 计算全局稳健统计量。
        Span<double> sortedLumas = stackalloc double[segCount];
        segLumas.CopyTo(sortedLumas);
        sortedLumas.Sort();

        var globalMedian = segCount % 2 == 1
            ? sortedLumas[segCount / 2]
            : (sortedLumas[segCount / 2 - 1] + sortedLumas[segCount / 2]) * 0.5;

        var gTrim = segCount / 8;
        var gSum = 0.0;
        var gUsed = 0;
        for (var i = gTrim; i < segCount - gTrim; i++)
        {
            gSum += sortedLumas[i];
            gUsed++;
        }
        var globalMean = gUsed > 0 ? gSum / gUsed : globalMedian;
        var globalLuma = globalMean * 0.5 + globalMedian * 0.5;

        // 空间极差使用 P90 - P10 避免单个极亮/极暗窗口边角触发伪分屏。
        var p10Global = sortedLumas[(int)((segCount - 1) * 0.10)];
        var p90Global = sortedLumas[(int)((segCount - 1) * 0.90)];
        var spatialSpan = Math.Max(0.0, p90Global - p10Global);

        var contrastSum = 0.0;
        var contrastCount = 0;
        for (var i = 0; i < segCount; i++)
        {
            if (segValid[i])
            {
                contrastSum += segContrasts[i];
                contrastCount++;
            }
        }
        var avgLocalContrast = contrastCount > 0 ? contrastSum / contrastCount : 0.0;

        // 降采样到有限 8 个渐变节点，并统计明暗极性交替次数（防斑马纹）。
        for (var n = 0; n < GradientNodeCount; n++)
        {
            var start = (int)((long)n * segCount / GradientNodeCount);
            var end = (int)((long)(n + 1) * segCount / GradientNodeCount);
            if (end <= start) end = Math.Min(segCount, start + 1);
            var acc = 0.0;
            for (var i = start; i < end; i++) acc += segLumas[i];
            nodes[n] = acc / (end - start);
        }

        // 再对 8 个节点做一次轻量平滑，保证渐变过渡极其自然。
        var finalNodes = new double[GradientNodeCount];
        for (var n = 0; n < GradientNodeCount; n++)
        {
            var left = nodes[Math.Max(0, n - 1)];
            var mid = nodes[n];
            var right = nodes[Math.Min(GradientNodeCount - 1, n + 1)];
            finalNodes[n] = left * 0.2 + mid * 0.6 + right * 0.2;
        }

        var transitions = CountPolarityTransitions(finalNodes);
        return new RopeSampleFrame(globalLuma, globalMedian, spatialSpan, avgLocalContrast, transitions, finalNodes);
    }

    private static bool IsExcluded(int x, ReadOnlySpan<(int StartX, int EndX)> excluded)
    {
        for (var i = 0; i < excluded.Length; i++)
        {
            if (x >= excluded[i].StartX && x < excluded[i].EndX) return true;
        }
        return false;
    }

    private static void FillExcludedSegments(Span<double> values, ReadOnlySpan<bool> valid)
    {
        var n = values.Length;
        for (var i = 0; i < n; i++)
        {
            if (valid[i]) continue;
            var left = -1;
            for (var l = i - 1; l >= 0; l--)
            {
                if (valid[l]) { left = l; break; }
            }
            var right = -1;
            for (var r = i + 1; r < n; r++)
            {
                if (valid[r]) { right = r; break; }
            }

            if (left >= 0 && right >= 0)
            {
                var t = (i - left) / (double)(right - left);
                values[i] = values[left] + (values[right] - values[left]) * t;
            }
            else if (left >= 0) values[i] = values[left];
            else if (right >= 0) values[i] = values[right];
            else values[i] = 0.5;
        }
    }

    private static void Smooth1D(ReadOnlySpan<double> src, Span<double> dst)
    {
        var n = src.Length;
        if (n == 0) return;
        if (n == 1) { dst[0] = src[0]; return; }

        dst[0] = src[0] * 0.75 + src[1] * 0.25;
        for (var i = 1; i < n - 1; i++)
        {
            dst[i] = src[i - 1] * 0.25 + src[i] * 0.50 + src[i + 1] * 0.25;
        }
        dst[n - 1] = src[n - 2] * 0.25 + src[n - 1] * 0.75;
    }

    private static int CountPolarityTransitions(ReadOnlySpan<double> nodes)
    {
        var lastSign = 0;
        var transitions = 0;
        for (var i = 0; i < nodes.Length; i++)
        {
            var sign = nodes[i] < 0.42 ? -1 : (nodes[i] > 0.58 ? 1 : 0);
            if (sign == 0) continue;
            if (lastSign != 0 && sign != lastSign) transitions++;
            lastSign = sign;
        }
        return transitions;
    }

    /// <summary>根据平滑后的空间特征与上一帧模式，应用迟滞区间决策目标配色样式。</summary>
    public static RopeColorStyle ResolveStyle(
        double smoothedGlobalLuma,
        double smoothedLocalContrast,
        ReadOnlySpan<double> smoothedNodes,
        RopeVisualMode previousMode,
        bool hasPrevious)
    {
        var minNode = 1.0;
        var maxNode = 0.0;
        var darkNodes = 0;
        var brightNodes = 0;
        for (var i = 0; i < smoothedNodes.Length; i++)
        {
            var v = smoothedNodes[i];
            if (v < minNode) minNode = v;
            if (v > maxNode) maxNode = v;
            if (v < 0.40) darkNodes++;
            if (v > 0.60) brightNodes++;
        }

        var nodeSpan = Math.Max(0.0, maxNode - minNode);
        var transitions = CountPolarityTransitions(smoothedNodes);

        // 1. 复杂高对比背景优先使用稳定中性色 + 双层轮廓，避免花哨壁纸或斑马纹导致绳索消失/跳色。
        var complexThreshold = hasPrevious && previousMode == RopeVisualMode.ComplexDualOutline
            ? ExitComplexContrast
            : EnterComplexContrast;
        var isZebra = transitions >= 3;
        if (smoothedLocalContrast >= complexThreshold || isZebra)
        {
            return RopeColorStyle.ComplexPreset with { GlobalBackgroundLuminance = Math.Clamp(smoothedGlobalLuma, 0.0, 1.0) };
        }

        // 2. 明确左右分屏（1~2 次大块过渡、无高频杂乱）：使用有限 8 节点局部平滑渐变。
        var splitThreshold = hasPrevious && previousMode == RopeVisualMode.SplitGradient
            ? ExitSplitSpan
            : EnterSplitSpan;
        var hasDistinctEnds = darkNodes >= 2 && brightNodes >= 2;
        if (nodeSpan >= splitThreshold && hasDistinctEnds && transitions is >= 1 and <= 2)
        {
            var stops = new RopeColorStop[smoothedNodes.Length];
            for (var i = 0; i < smoothedNodes.Length; i++)
            {
                var offset = smoothedNodes.Length == 1 ? 0.5 : i / (double)(smoothedNodes.Length - 1);
                stops[i] = RopeColorStyle.ForLocalLuminance(offset, smoothedNodes[i]);
            }

            // 全局摘要色取中位代表色，供兼容接口或回退使用。
            var center = RopeColorStyle.ForLocalLuminance(0.5, smoothedGlobalLuma);
            return new RopeColorStyle(
                RopeVisualMode.SplitGradient,
                Math.Clamp(smoothedGlobalLuma, 0.0, 1.0),
                IsComplexBackground: false,
                center.Body,
                center.WeaveAccent,
                center.Outline,
                center.Highlight,
                center.Shadow,
                stops);
        }

        // 3. 普通单色浅/深背景，带 [0.44, 0.56] 迟滞区间防抖。
        RopeVisualMode mode;
        if (smoothedGlobalLuma < EnterLightOnDarkBound)
        {
            mode = RopeVisualMode.LightOnDark;
        }
        else if (smoothedGlobalLuma > EnterDarkOnLightBound)
        {
            mode = RopeVisualMode.DarkOnLight;
        }
        else if (hasPrevious && previousMode is RopeVisualMode.LightOnDark or RopeVisualMode.DarkOnLight)
        {
            mode = previousMode;
        }
        else
        {
            mode = smoothedGlobalLuma < 0.5 ? RopeVisualMode.LightOnDark : RopeVisualMode.DarkOnLight;
        }

        var preset = mode == RopeVisualMode.LightOnDark
            ? RopeColorStyle.LightOnDarkPreset
            : RopeColorStyle.DarkOnLightPreset;
        return preset with { GlobalBackgroundLuminance = Math.Clamp(smoothedGlobalLuma, 0.0, 1.0) };
    }
}

/// <summary>
/// 单台显示器的自动颜色时间防抖与状态追踪器（每屏独立实例，互不干扰）。
/// 实现：EMA 时间平滑、明暗迟滞、小幅死区、持续确认时间、大范围突变快速响应与交互冻结。
/// </summary>
public sealed class RopeAdaptiveState
{
    private const double NormalEmaAlpha = 0.28;
    private const double RapidEmaAlpha = 0.68;
    private const double RapidDeltaThreshold = 0.26;
    private const double SmallChangeDeadband = 0.035;
    private const long ConfirmHoldMs = 320;

    private readonly double[] _emaNodes = new double[RopeColorEngine.GradientNodeCount];
    private double _emaGlobalLuma = 0.5;
    private double _emaLocalContrast;
    private bool _initialized;
    private bool _frozen;
    private RopeColorStyle _committedStyle;
    private RopeVisualMode? _pendingMode;
    private long _pendingSinceMs;
    private int _consecutiveFailures;

    public RopeAdaptiveState(bool systemDarkThemeDefault = false)
    {
        _committedStyle = systemDarkThemeDefault
            ? RopeColorStyle.LightOnDarkPreset
            : RopeColorStyle.DarkOnLightPreset;
        Array.Fill(_emaNodes, systemDarkThemeDefault ? 0.15 : 0.85);
        _emaGlobalLuma = systemDarkThemeDefault ? 0.15 : 0.85;
    }

    public RopeColorStyle CurrentStyle => _committedStyle;
    public bool IsInitialized => _initialized;
    public bool IsFrozen => _frozen;
    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>拖拽、排序、叠放或图集展开期间冻结自动颜色更新，结束后恢复。</summary>
    public void SetFrozen(bool frozen)
    {
        _frozen = frozen;
        if (frozen)
        {
            _pendingMode = null;
            _pendingSinceMs = 0;
        }
    }

    /// <summary>睡眠唤醒或显示器拓扑变化后，重置确认计时但保留上次有效配色以免闪烁。</summary>
    public void ResetTransientState()
    {
        _pendingMode = null;
        _pendingSinceMs = 0;
        _consecutiveFailures = 0;
    }

    /// <summary>采样失败时的安全回退：保留上一次有效颜色；从未成功过时回退系统主题默认色。</summary>
    public RopeColorUpdate RecordFailure(bool systemDarkThemeFallback)
    {
        _consecutiveFailures++;
        if (!_initialized)
        {
            var fallback = systemDarkThemeFallback
                ? RopeColorStyle.LightOnDarkPreset
                : RopeColorStyle.DarkOnLightPreset;
            if (!fallback.VisuallyEquals(_committedStyle))
            {
                _committedStyle = fallback;
                return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: true, IsRapidChange: false, _emaGlobalLuma, _emaGlobalLuma);
            }
        }
        return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: false, IsRapidChange: false, _emaGlobalLuma, _emaGlobalLuma);
    }

    /// <summary>
    /// 喂入新一帧条带统计结果，返回是否应更新绳索配色以及是否处于快速变化态。
    /// </summary>
    public RopeColorUpdate Update(RopeSampleFrame sample, long timestampMs, bool immediate = false)
    {
        _consecutiveFailures = 0;
        if (_frozen)
        {
            return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: false, IsRapidChange: false, sample.GlobalLuminance, _emaGlobalLuma);
        }

        if (!_initialized || immediate)
        {
            _emaGlobalLuma = sample.GlobalLuminance;
            _emaLocalContrast = sample.AverageLocalContrast;
            CopyNodes(sample.NodeLuminances, _emaNodes);
            var resolved = RopeColorEngine.ResolveStyle(
                _emaGlobalLuma, _emaLocalContrast, _emaNodes, _committedStyle.Mode, _initialized);
            var changed = !_initialized || !resolved.VisuallyEquals(_committedStyle);
            _initialized = true;
            _pendingMode = null;
            _committedStyle = resolved;
            return new RopeColorUpdate(_committedStyle, changed, IsRapidChange: false, sample.GlobalLuminance, _emaGlobalLuma);
        }

        // 检测大范围背景突变（如切换全屏黑/白窗口）与单段最大变化。
        var globalDelta = Math.Abs(sample.GlobalLuminance - _emaGlobalLuma);
        var maxNodeDelta = ComputeMaxNodeDelta(sample.NodeLuminances, _emaNodes);
        var isRapid = globalDelta >= RapidDeltaThreshold || maxNodeDelta >= 0.34;
        var alpha = isRapid ? RapidEmaAlpha : NormalEmaAlpha;

        // 极小亮度波动在非突变时直接吸收进缓变 EMA，且不触发重绘。
        _emaGlobalLuma += (sample.GlobalLuminance - _emaGlobalLuma) * alpha;
        _emaLocalContrast += (sample.AverageLocalContrast - _emaLocalContrast) * alpha;
        for (var i = 0; i < _emaNodes.Length && i < sample.NodeLuminances.Length; i++)
        {
            _emaNodes[i] += (sample.NodeLuminances[i] - _emaNodes[i]) * alpha;
        }

        var candidate = RopeColorEngine.ResolveStyle(
            _emaGlobalLuma, _emaLocalContrast, _emaNodes, _committedStyle.Mode, hasPrevious: true);

        // 小幅亮度死区：模式未变且颜色/节点变化极微小时不触发更新。
        if (candidate.Mode == _committedStyle.Mode &&
            Math.Abs(_emaGlobalLuma - _committedStyle.GlobalBackgroundLuminance) < SmallChangeDeadband &&
            candidate.VisuallyEquals(_committedStyle))
        {
            _pendingMode = null;
            return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: false, IsRapidChange: isRapid, sample.GlobalLuminance, _emaGlobalLuma);
        }

        // 模式切换（或显著渐变变化）需要持续确认；大范围背景突变则立即响应。
        if (candidate.Mode != _committedStyle.Mode && !isRapid)
        {
            if (_pendingMode != candidate.Mode)
            {
                _pendingMode = candidate.Mode;
                _pendingSinceMs = timestampMs;
                return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: false, IsRapidChange: false, sample.GlobalLuminance, _emaGlobalLuma);
            }

            if (timestampMs - _pendingSinceMs < ConfirmHoldMs)
            {
                return new RopeColorUpdate(_committedStyle, ShouldUpdateVisual: false, IsRapidChange: false, sample.GlobalLuminance, _emaGlobalLuma);
            }
        }

        _pendingMode = null;
        var shouldUpdate = !candidate.VisuallyEquals(_committedStyle);
        if (shouldUpdate)
        {
            _committedStyle = candidate;
        }
        return new RopeColorUpdate(_committedStyle, shouldUpdate, IsRapidChange: isRapid, sample.GlobalLuminance, _emaGlobalLuma);
    }

    private static void CopyNodes(double[] src, double[] dst)
    {
        var count = Math.Min(src.Length, dst.Length);
        for (var i = 0; i < count; i++) dst[i] = src[i];
        for (var i = count; i < dst.Length; i++) dst[i] = 0.5;
    }

    private static double ComputeMaxNodeDelta(double[] src, double[] dst)
    {
        var count = Math.Min(src.Length, dst.Length);
        var max = 0.0;
        for (var i = 0; i < count; i++)
        {
            var d = Math.Abs(src[i] - dst[i]);
            if (d > max) max = d;
        }
        return max;
    }
}
