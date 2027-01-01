using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sillshot.Core;

/// <summary>
/// 规范化后的液态玻璃放大镜光学映射缓存键。
/// 覆盖所有影响光学采样与折射几何的参数，并将浮点缩放比例规范化为万分比整数，
/// 防止微小浮点误差导致缓存键无限膨胀。
/// </summary>
public readonly record struct GlassLensMapKey(
    int ScaleBasisPoints,
    int WidthPx,
    int HeightPx,
    int WidthDipTenths,
    int HeightDipTenths,
    int MagnificationBasisPoints,
    int CornerRadiusTenths,
    int BevelWidthTenths)
{
    public const double DefaultWidthDip = 156.0;
    public const double DefaultHeightDip = 116.0;
    public const double DefaultMagnification = 2.0;
    public const double DefaultCornerRadiusDip = 20.0;
    public const double DefaultBevelWidthDip = 16.0;

    private const int MinScaleBasisPoints = 5000;   // 50%
    private const int MaxScaleBasisPoints = 80000;  // 800%

    /// <summary>规范化后的 DPI 缩放比例（例如 12500 → 1.25）。</summary>
    // Preserve repeating fractions such as 128 / 96, without keying on raw doubles.
    private int NativeDpi { get; init; }
    public double NormalizedScale => NativeDpi > 0 ? NativeDpi / 96.0 : ScaleBasisPoints / 10000.0;

    public double WidthDip => WidthDipTenths / 10.0;
    public double HeightDip => HeightDipTenths / 10.0;
    public double Magnification => MagnificationBasisPoints / 10000.0;
    public double CornerRadiusDip => CornerRadiusTenths / 10.0;
    public double BevelWidthDip => BevelWidthTenths / 10.0;

    /// <summary>
    /// 按给定缩放比例与可选光学几何参数构建规范化缓存键。
    /// 标准缩放（100%/125%/150%/175%/200%/250%/300% 等）与原浮点值完全精确一致。
    /// </summary>
    public static GlassLensMapKey Create(
        double scale,
        double widthDip = DefaultWidthDip,
        double heightDip = DefaultHeightDip,
        double magnification = DefaultMagnification,
        double cornerRadiusDip = DefaultCornerRadiusDip,
        double bevelWidthDip = DefaultBevelWidthDip)
    {
        if (!(scale > 0) || double.IsNaN(scale) || double.IsInfinity(scale))
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "缩放比例必须是有限正数");
        if (!(widthDip > 0) || double.IsNaN(widthDip) || double.IsInfinity(widthDip))
            throw new ArgumentOutOfRangeException(nameof(widthDip), widthDip, "宽度必须是有限正数");
        if (!(heightDip > 0) || double.IsNaN(heightDip) || double.IsInfinity(heightDip))
            throw new ArgumentOutOfRangeException(nameof(heightDip), heightDip, "高度必须是有限正数");
        if (!(magnification > 0) || double.IsNaN(magnification) || double.IsInfinity(magnification))
            throw new ArgumentOutOfRangeException(nameof(magnification), magnification, "放大倍率必须是有限正数");
        if (cornerRadiusDip < 0 || double.IsNaN(cornerRadiusDip) || double.IsInfinity(cornerRadiusDip))
            throw new ArgumentOutOfRangeException(nameof(cornerRadiusDip), cornerRadiusDip, "圆角半径不能为负数");
        if (bevelWidthDip <= 0 || double.IsNaN(bevelWidthDip) || double.IsInfinity(bevelWidthDip))
            throw new ArgumentOutOfRangeException(nameof(bevelWidthDip), bevelWidthDip, "折射边缘宽度必须是有限正数");

        scale = Math.Clamp(scale, MinScaleBasisPoints / 10000.0, MaxScaleBasisPoints / 10000.0);
        int scaleBp = (int)Math.Round(scale * 10000.0);
        double normScale = scaleBp / 10000.0;
        int dpi = (int)Math.Round(scale * 96);
        if (Math.Abs(scale - dpi / 96.0) <= 1e-6 && normScale != dpi / 96.0)
            normScale = dpi / 96.0;
        else
            dpi = 0;
        int wDipTenths = Math.Max(10, (int)Math.Round(widthDip * 10.0));
        int hDipTenths = Math.Max(10, (int)Math.Round(heightDip * 10.0));
        int magBp = Math.Max(1000, (int)Math.Round(magnification * 10000.0));
        int radiusTenths = Math.Max(0, (int)Math.Round(cornerRadiusDip * 10.0));
        int bevelTenths = Math.Max(1, (int)Math.Round(bevelWidthDip * 10.0));

        double normW = wDipTenths / 10.0;
        double normH = hDipTenths / 10.0;
        int widthPx = Math.Max(1, (int)Math.Round(normW * normScale));
        int heightPx = Math.Max(1, (int)Math.Round(normH * normScale));

        return new GlassLensMapKey(
            scaleBp, widthPx, heightPx, wDipTenths, hDipTenths, magBp, radiusTenths, bevelTenths) { NativeDpi = dpi };
    }
}

/// <summary>单条折射光线的双线性采样坐标与高光/菲涅耳权重（不可变值类型，8 字节）。</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct GlassLensRay(int Index, byte Fx, byte Fy, ushort Light);

/// <summary>边缘折射像素的六波段光学采样描述（不可变值类型，52 字节）。</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct GlassLensRim(
    int Pixel,
    GlassLensRay R1,
    GlassLensRay R2,
    GlassLensRay G1,
    GlassLensRay G2,
    GlassLensRay B1,
    GlassLensRay B2);

/// <summary>
/// 不可变的液态玻璃放大镜光学映射数据层。
/// 仅包含与截图实际像素无关的光学射线映射、双线性插值参数、菲涅耳/高光权重及只读色彩空间 LUT，
/// 可在多个显示器与多次截图会话间安全共享，不含任何截图像素、可变缓冲区或 WPF 对象。
/// </summary>
public sealed class GlassLensMap
{
    // Cauchy 折射率常量：1.42 + 0.036 / (wavelength^2)，六波段 + 绿光参考波段 (0.55um)。
    private const double IndexR1 = 1.42 + 0.036 / (0.665 * 0.665);
    private const double IndexR2 = 1.42 + 0.036 / (0.605 * 0.605);
    private const double IndexG1 = 1.42 + 0.036 / (0.57 * 0.57);
    private const double IndexG2 = 1.42 + 0.036 / (0.52 * 0.52);
    private const double IndexB1 = 1.42 + 0.036 / (0.475 * 0.475);
    private const double IndexB2 = 1.42 + 0.036 / (0.435 * 0.435);
    private const double IndexRef = 1.42 + 0.036 / (0.55 * 0.55);

    // 全局只读 sRGB <-> Linear 查找表，启动时按需初始化一次并永不修改。
    private static readonly int[] s_linear = BuildLinearLut();
    private static readonly int[] s_srgb = BuildSrgbLut();

    private readonly int[] _focus;
    private readonly GlassLensRim[] _rims;

    public GlassLensMapKey Key { get; }
    public double Scale { get; }
    public int WidthPx { get; }
    public int HeightPx { get; }
    public int PixelCount { get; }
    public int Radius { get; }
    public int Side { get; }
    public int CenterPatchIndex { get; }
    public int CaptionRowStart { get; }
    public int CaptionRowEnd { get; }
    public int CaptionColStart { get; }
    public int CaptionColEnd { get; }
    public int RimCount => _rims.Length;

    /// <summary>该映射对象实际占用的托管内存估算（字节）。</summary>
    public long EstimatedBytes { get; }

    public static ReadOnlySpan<int> LinearLut => s_linear;
    public static ReadOnlySpan<int> SrgbLut => s_srgb;
    public ReadOnlySpan<int> Focus => _focus;
    public ReadOnlySpan<GlassLensRim> Rims => _rims;

    private GlassLensMap(
        GlassLensMapKey key,
        int radius,
        int side,
        int[] focus,
        GlassLensRim[] rims)
    {
        Key = key;
        Scale = key.NormalizedScale;
        WidthPx = key.WidthPx;
        HeightPx = key.HeightPx;
        PixelCount = WidthPx * HeightPx;
        Radius = radius;
        Side = side;
        CenterPatchIndex = radius * side + radius;
        CaptionRowStart = Math.Clamp((int)(91 * Scale), 0, HeightPx);
        CaptionRowEnd = Math.Clamp((int)(104 * Scale), 0, HeightPx);
        CaptionColStart = Math.Clamp((int)(31 * Scale), 0, WidthPx);
        CaptionColEnd = Math.Clamp((int)(125 * Scale), 0, WidthPx);
        _focus = focus;
        _rims = rims;

        // 精确估算：_focus (int[]) + _rims (GlassLensRim[]) + 数组及对象固定开销
        EstimatedBytes = (long)focus.Length * sizeof(int)
                       + (long)rims.Length * Unsafe.SizeOf<GlassLensRim>()
                       + 256L;
    }

    private static int[] BuildLinearLut()
    {
        var table = new int[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            table[i] = (int)Math.Round(4095 * (c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4)));
        }
        return table;
    }

    private static int[] BuildSrgbLut()
    {
        var table = new int[4096];
        for (int i = 0; i < 4096; i++)
        {
            double c = i / 4095.0;
            table[i] = (int)Math.Round(255 * (c <= .0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - .055));
        }
        return table;
    }

    /// <summary>
    /// 按规范化键构建只读光学映射表。
    /// 数学公式与原版 GlassLens 逐项等价，仅提前提取循环不变量并预估边缘数组容量，确保逐像素零偏差。
    /// </summary>
    public static GlassLensMap Build(GlassLensMapKey key)
    {
        double scale = key.NormalizedScale;
        double width = key.WidthDip;
        double height = key.HeightDip;
        double radius = key.CornerRadiusDip;
        double bevel = key.BevelWidthDip;
        // Two display pixels per physical source pixel, independent of DPI.
        double zoom = key.Magnification / scale;

        if (key.WidthPx <= 0 || key.HeightPx <= 0 || width <= 0 || height <= 0 ||
            key.ScaleBasisPoints <= 0 || key.MagnificationBasisPoints <= 0 ||
            bevel <= 0 || radius < 0 || radius > Math.Min(width, height) / 2)
            throw new ArgumentOutOfRangeException(nameof(key));
        int patchRadius = checked((int)Math.Ceiling(Math.Max(width, height) / 2 / zoom) + 2);
        int side = checked(patchRadius * 2 + 1);
        _ = checked(side * side);
        int w = key.WidthPx;
        int h = key.HeightPx;
        int totalPixels = checked(w * h);

        var focus = new int[totalPixels];
        // 预估边缘像素占比以减少 List<GlassLensRim> 倍增扩容次数（典型占比约 43%~48%）。
        int estimatedRimCapacity = Math.Max(64, (int)(totalPixels * 0.48));
        var rimList = new List<GlassLensRim>(estimatedRimCapacity);

        double halfWidth = width / 2;
        double halfHeight = height / 2;

        for (int j = 0; j < h; j++)
        {
            double y = (j + .5) * height / h - halfHeight;
            double v = Math.Abs(y) - halfHeight + radius;
            double b = Math.Max(0, v);
            double b2 = b * b;
            int rowOffset = j * w;
            int focusYOffset = (patchRadius + (int)Math.Round(y / zoom)) * side + patchRadius;

            for (int i = 0; i < w; i++)
            {
                double x = (i + .5) * width / w - halfWidth;
                double u = Math.Abs(x) - halfWidth + radius;
                double a = Math.Max(0, u);
                double len = Math.Sqrt(a * a + b2);
                double d = radius - len - Math.Min(0, Math.Max(u, v));
                int k = rowOffset + i;

                if (d < 0 || d >= bevel)
                {
                    focus[k] = focusYOffset + (int)Math.Round(x / zoom);
                    continue;
                }

                double nx = len > 0 ? Math.Sign(x) * a / len : (u >= v ? Math.Sign(x) : 0);
                double ny = len > 0 ? Math.Sign(y) * b / len : (v > u ? Math.Sign(y) : 0);
                // Snell displacement fades smoothly into the flat center.
                double t = 1 - d / bevel;
                double sin = .999 * t * t * (3 - 2 * t);
                double angle = Math.Asin(sin);
                double cos = Math.Cos(angle);
                double keyLight = Math.Pow(Math.Abs(nx * .6 + ny * .8), 6);
                double aperture = Math.Exp(-Math.Pow((x * .56 - y * .83) / 46, 2));
                double glint = (.10 + .55 * keyLight) * Math.Exp(-Math.Pow((d - 1.6) / 1.15, 2));

                // 提前计算该像素六个波段共用的循环不变量，同时保留与原版一致的浮点运算顺序。
                double reference = angle - Math.Asin(sin / IndexRef);
                double tanRef = Math.Tan(reference);
                double causticAmp = .004 + .12 * aperture + .40 * keyLight;
                double oneMinusGlint = 1 - glint;
                double fresnelScale = t * (.25 + .65 * keyLight);
                double dMinus = d - 4.8;
                double deltaTail = -1.2 * nx + .9 * ny + 1.8 * (1 - aperture);

                GlassLensRay Trace(double index)
                {
                    double theta = Math.Asin(sin / index);
                    double ct = Math.Cos(theta);
                    double rs = (cos - index * ct) / (cos + index * ct);
                    double rp = (index * cos - ct) / (index * cos + ct);
                    double fresnel = .5 * (rs * rs + rp * rp);
                    double deviation = angle - theta;
                    double tanDev = Math.Tan(deviation);
                    double bend = 24 * tanDev;
                    double sx = Math.Clamp(patchRadius + (x - nx * bend) / zoom, 0, side - 1.001);
                    double sy = Math.Clamp(patchRadius + (y - ny * bend) / zoom, 0, side - 1.001);
                    double split = 68 * (tanDev - tanRef);
                    double delta = (dMinus - split + deltaTail) / 1.28;
                    double caustic = causticAmp * Math.Exp(-delta * delta);
                    double light = 1 - oneMinusGlint * (1 - caustic) * (1 - fresnel * fresnelScale);
                    return new GlassLensRay(
                        (int)sy * side + (int)sx,
                        (byte)((sx % 1) * 256),
                        (byte)((sy % 1) * 256),
                        (ushort)Math.Round(256 * light));
                }

                rimList.Add(new GlassLensRim(
                    k,
                    Trace(IndexR1),
                    Trace(IndexR2),
                    Trace(IndexG1),
                    Trace(IndexG2),
                    Trace(IndexB1),
                    Trace(IndexB2)));
            }
        }

        return new GlassLensMap(key, patchRadius, side, focus, rimList.ToArray());
    }

    /// <summary>
    /// 使用只读光学映射将单会话 patch 渲染到目标 Bgr32 像素缓冲区（零托管内存分配），
    /// 并基于折射后的实际底部像素计算坐标文字深浅（带滞回防闪烁）。
    /// </summary>
    public void Render(
        ReadOnlySpan<int> patch,
        Span<int> destination,
        int destinationStrideInts,
        ref bool darkCaption)
    {
        int expectedPatchLen = Side * Side;
        if (patch.Length < expectedPatchLen)
            throw new ArgumentException($"patch 长度不足：需要 {expectedPatchLen}，实际 {patch.Length}", nameof(patch));
        if (destinationStrideInts < WidthPx)
            throw new ArgumentOutOfRangeException(nameof(destinationStrideInts));
        if (destination.Length < (long)(HeightPx - 1) * destinationStrideInts + WidthPx)
            throw new ArgumentException("目标像素缓冲区容量不足", nameof(destination));

        int side = Side;
        int widthPx = WidthPx;
        int heightPx = HeightPx;
        ref int patchRef = ref MemoryMarshal.GetReference(patch);
        ref int dstRef = ref MemoryMarshal.GetReference(destination);
        ref int focusRef = ref MemoryMarshal.GetArrayDataReference(_focus);
        ref int linearRef = ref MemoryMarshal.GetArrayDataReference(s_linear);
        ref int srgbRef = ref MemoryMarshal.GetArrayDataReference(s_srgb);

        if (destinationStrideInts == widthPx)
        {
            // 连续紧凑路径（最常见：WriteableBitmap Bgr32 行步长等于 WidthPx * 4）
            int count = PixelCount;
            for (int k = 0; k < count; k++)
            {
                Unsafe.Add(ref dstRef, k) = Unsafe.Add(ref patchRef, Unsafe.Add(ref focusRef, k));
            }

            ref GlassLensRim rimRef = ref MemoryMarshal.GetArrayDataReference(_rims);
            int rimCount = _rims.Length;
            for (int idx = 0; idx < rimCount; idx++)
            {
                ref readonly GlassLensRim r = ref Unsafe.Add(ref rimRef, idx);
                int rBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.R1, r.R2, 16);
                int gBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.G1, r.G2, 8);
                int bBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.B1, r.B2, 0);
                Unsafe.Add(ref dstRef, r.Pixel) = rBand | gBand | bBand;
            }
        }
        else
        {
            // 非紧凑 stride 回退路径（支持带行对齐填充的位图缓冲区）
            for (int row = 0; row < heightPx; row++)
            {
                int srcRowBase = row * widthPx;
                int dstRowBase = row * destinationStrideInts;
                for (int col = 0; col < widthPx; col++)
                {
                    Unsafe.Add(ref dstRef, dstRowBase + col) =
                        Unsafe.Add(ref patchRef, Unsafe.Add(ref focusRef, srcRowBase + col));
                }
            }

            ref GlassLensRim rimRef = ref MemoryMarshal.GetArrayDataReference(_rims);
            int rimCount = _rims.Length;
            for (int idx = 0; idx < rimCount; idx++)
            {
                ref readonly GlassLensRim r = ref Unsafe.Add(ref rimRef, idx);
                int row = Math.DivRem(r.Pixel, widthPx, out int col);
                int rBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.R1, r.R2, 16);
                int gBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.G1, r.G2, 8);
                int bBand = SampleBand(ref patchRef, ref linearRef, ref srgbRef, side, r.B1, r.B2, 0);
                Unsafe.Add(ref dstRef, row * destinationStrideInts + col) = rBand | gBand | bBand;
            }
        }

        // 与原版逐项一致的底部标签亮度采样与滞回阈值（115 / 145）。
        long sum = 0;
        int sampleCount = 0;
        int rowStart = CaptionRowStart;
        int rowEnd = CaptionRowEnd;
        int colStart = CaptionColStart;
        int colEnd = CaptionColEnd;
        for (int row = rowStart; row < rowEnd; row += 2)
        {
            int rowBase = row * destinationStrideInts;
            for (int col = colStart; col < colEnd; col += 2)
            {
                int rgb = Unsafe.Add(ref dstRef, rowBase + col);
                sum += 54 * ((rgb >> 16) & 255) + 183 * ((rgb >> 8) & 255) + 19 * (rgb & 255);
                sampleCount++;
            }
        }
        darkCaption = sum >= (darkCaption ? 115L : 145L) * 256 * sampleCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SampleChannel(
        ref int patchRef,
        ref int linearRef,
        int side,
        GlassLensRay ray,
        int shift)
    {
        int i = ray.Index;
        int j = i + side;
        int x = ray.Fx;
        int y = ray.Fy;
        int invX = 256 - x;
        int top = Unsafe.Add(ref linearRef, (Unsafe.Add(ref patchRef, i) >> shift) & 255) * invX
                + Unsafe.Add(ref linearRef, (Unsafe.Add(ref patchRef, i + 1) >> shift) & 255) * x;
        int bottom = Unsafe.Add(ref linearRef, (Unsafe.Add(ref patchRef, j) >> shift) & 255) * invX
                   + Unsafe.Add(ref linearRef, (Unsafe.Add(ref patchRef, j + 1) >> shift) & 255) * x;
        int v = (top * (256 - y) + bottom * y + 32768) >> 16;
        return v + (((4095 - v) * ray.Light + 128) >> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SampleBand(
        ref int patchRef,
        ref int linearRef,
        ref int srgbRef,
        int side,
        GlassLensRay a,
        GlassLensRay b,
        int shift)
    {
        int avg = (SampleChannel(ref patchRef, ref linearRef, side, a, shift)
                 + SampleChannel(ref patchRef, ref linearRef, side, b, shift) + 1) >> 1;
        return Unsafe.Add(ref srgbRef, avg) << shift;
    }

    /// <summary>
    /// 当采样窗口超出屏幕边缘时，用边界像素向外延展填满整个 Side × Side patch，
    /// 数学结果与逐像素 Clamp 完全一致，避免内部有效区域无谓自拷贝。
    /// </summary>
    public static void ClampPatchBorders(Span<int> patch, int side, int dx, int dy, int w, int h)
    {
        if (w <= 0 || h <= 0 || (w == side && h == side))
            return;

        int rightStart = dx + w;
        int bottomStart = dy + h;

        // 1. 先填齐有效行 [dy, dy + h) 的左右越界列
        for (int row = dy; row < bottomStart; row++)
        {
            int rowBase = row * side;
            if (dx > 0)
            {
                int leftVal = patch[rowBase + dx];
                patch.Slice(rowBase, dx).Fill(leftVal);
            }
            if (rightStart < side)
            {
                int rightVal = patch[rowBase + rightStart - 1];
                patch.Slice(rowBase + rightStart, side - rightStart).Fill(rightVal);
            }
        }

        // 2. 上方越界行直接复用第 dy 行
        if (dy > 0)
        {
            ReadOnlySpan<int> topRow = patch.Slice(dy * side, side);
            for (int row = 0; row < dy; row++)
            {
                topRow.CopyTo(patch.Slice(row * side, side));
            }
        }

        // 3. 下方越界行直接复用第 dy + h - 1 行
        if (bottomStart < side)
        {
            ReadOnlySpan<int> bottomRow = patch.Slice((bottomStart - 1) * side, side);
            for (int row = bottomStart; row < side; row++)
            {
                bottomRow.CopyTo(patch.Slice(row * side, side));
            }
        }
    }
}

/// <summary>光学映射缓存的只读运行统计快照。</summary>
public readonly record struct GlassLensMapCacheStats(
    int EntryCount,
    long TotalBytes,
    int MaxEntries,
    long MaxTotalBytes,
    long HitCount,
    long MissCount,
    long BuildCount,
    long EvictionCount,
    long BypassCount);

/// <summary>
/// 线程安全的有界 LRU 液态玻璃光学映射缓存。
/// - 同时受条目上限与总字节预算约束；
/// - 同一缓存键并发请求去重（仅构建一次）；
/// - 单条超出字节预算的极端映射仅返回给当前会话使用，不强行常驻缓存；
/// - 支持内存紧张时即时释放全部可重建缓存；
/// - 不做无意义的启动预热。
/// </summary>
public sealed class GlassLensMapCache
{
    public const int DefaultMaxEntries = 4;
    public const long DefaultMaxTotalBytes = 16L * 1024 * 1024; // 16 MiB

    public static GlassLensMapCache Default { get; } = new();

    private sealed class CacheNode
    {
        public required GlassLensMapKey Key { get; init; }
        public required GlassLensMap Map { get; init; }
    }

    private readonly object _gate = new();
    private readonly LinkedList<CacheNode> _lru = new();
    private readonly Dictionary<GlassLensMapKey, LinkedListNode<CacheNode>> _entries = new();
    private readonly Dictionary<GlassLensMapKey, Lazy<GlassLensMap>> _inFlight = new();

    private long _totalBytes;
    private long _hitCount;
    private long _missCount;
    private long _buildCount;
    private long _evictionCount;
    private long _bypassCount;

    public int MaxEntries { get; }
    public long MaxTotalBytes { get; }

    public GlassLensMapCache(int maxEntries = DefaultMaxEntries, long maxTotalBytes = DefaultMaxTotalBytes)
    {
        if (maxEntries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "最大条目数不能为负数");
        if (maxTotalBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), maxTotalBytes, "最大字节预算不能为负数");

        MaxEntries = maxEntries;
        MaxTotalBytes = maxTotalBytes;
    }

    public GlassLensMap GetOrCreate(double scale) => GetOrCreate(GlassLensMapKey.Create(scale));

    public GlassLensMap GetOrCreate(GlassLensMapKey key)
    {
        Lazy<GlassLensMap> loader;
        bool isOwner = false;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existingNode))
            {
                if (!ReferenceEquals(existingNode, _lru.First))
                {
                    _lru.Remove(existingNode);
                    _lru.AddFirst(existingNode);
                }
                _hitCount++;
                return existingNode.Value.Map;
            }

            _missCount++;
            if (!_inFlight.TryGetValue(key, out loader!))
            {
                isOwner = true;
                loader = CreateInFlightLoader(key);
                _inFlight[key] = loader;
            }
        }

        GlassLensMap? built = null;
        try
        {
            // Build outside the lock. Publish before releasing the in-flight slot.
            built = loader.Value;
            return built;
        }
        finally
        {
            if (isOwner)
            {
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, loader))
                    {
                        _inFlight.Remove(key);
                        if (built is not null) InsertOrBypassLocked(key, built);
                    }
                }
            }
        }
    }

    private Lazy<GlassLensMap> CreateInFlightLoader(GlassLensMapKey key) =>
        new(
            () =>
            {
                Interlocked.Increment(ref _buildCount);
                return GlassLensMap.Build(key);
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

    private void InsertOrBypassLocked(GlassLensMapKey key, GlassLensMap map)
    {
        if (MaxEntries == 0 || map.EstimatedBytes > MaxTotalBytes)
        {
            _bypassCount++;
            return;
        }

        while (_entries.Count >= MaxEntries || (_totalBytes + map.EstimatedBytes > MaxTotalBytes && _lru.Last is not null))
        {
            EvictLeastRecentlyUsedLocked();
        }

        var node = new LinkedListNode<CacheNode>(new CacheNode { Key = key, Map = map });
        _lru.AddFirst(node);
        _entries[key] = node;
        _totalBytes += map.EstimatedBytes;
    }

    private void EvictLeastRecentlyUsedLocked()
    {
        var tail = _lru.Last;
        if (tail is null) return;
        _lru.RemoveLast();
        _entries.Remove(tail.Value.Key);
        _totalBytes -= tail.Value.Map.EstimatedBytes;
        if (_totalBytes < 0) _totalBytes = 0;
        _evictionCount++;
    }

    /// <summary>尝试查询已缓存的映射（不触发构建，不计入 Miss）。</summary>
    public bool TryGetCached(GlassLensMapKey key, out GlassLensMap? map)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                map = node.Value.Map;
                return true;
            }
            map = null;
            return false;
        }
    }

    /// <summary>在内存紧张时裁剪至指定字节上限，保留最近使用的映射。</summary>
    public void Trim(long targetMaxBytes)
    {
        if (targetMaxBytes < 0) targetMaxBytes = 0;
        lock (_gate)
        {
            while (_totalBytes > targetMaxBytes && _lru.Last is not null)
            {
                EvictLeastRecentlyUsedLocked();
            }
        }
    }

    /// <summary>清空全部可重建的光学映射缓存（不影响正在进行的截图会话持有的引用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _lru.Clear();
            _entries.Clear();
            // Older builders can finish for their callers, but cannot repopulate the cache.
            _inFlight.Clear();
            _totalBytes = 0;
        }
    }

    /// <summary>返回缓存当前运行状态快照。</summary>
    public GlassLensMapCacheStats GetStats()
    {
        lock (_gate)
        {
            return new GlassLensMapCacheStats(
                _entries.Count,
                _totalBytes,
                MaxEntries,
                MaxTotalBytes,
                _hitCount,
                _missCount,
                Volatile.Read(ref _buildCount),
                _evictionCount,
                _bypassCount);
        }
    }
}
