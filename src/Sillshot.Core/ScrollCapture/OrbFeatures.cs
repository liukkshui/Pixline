namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// FAST 角点检测 + BRIEF 描述子 + 图像金字塔（v0.5.5，移植自 Snow Shot 的 <c>orb.rs</c>）。
///
/// 为什么需要它：行哈希（RowHash）能处理纯文字滚动，但遇到两类内容会失效：
/// 1. **重复行**（等高表格、图标墙）——多行完全相同，哈希分不清位移
/// 2. **淡色/低对比**——行均值几乎不变，哈希碰撞
///
/// ORB 用**角点**而不是整行：角点只在有纹理的地方出现，重复行上不会产生稳定角点；
/// 而且描述子是 256 位二进制指纹，用汉明距离比较，对亮度变化不敏感。
///
/// 本实现是**简化版 ORB**（不移除旋转不变性）：
/// - FAST-9 角点检测（Snow Shot 同款）
/// - 图像金字塔 4 层（抗尺度变化）
/// - BRIEF-256 描述子（32 字节，用固定采样点对）
/// - 不做方向估计（ORB 原版有，但我们滚动截图场景不需要旋转不变）
///
/// 纯逻辑，不依赖 WPF，可单测。
/// </summary>
public static class OrbFeatures
{
    /// <summary>FAST 角点阈值：圆周上与中心亮度差超过它的点算「亮/暗」。</summary>
    public const int FastThreshold = 20;

    /// <summary>FAST-9 要求圆周上连续 9 个点满足条件。</summary>
    public const int FastArcLength = 9;

    /// <summary>描述子长度（字节）。256 位 = 32 字节。</summary>
    public const int DescriptorBytes = 32;

    /// <summary>描述子采样对的半径（像素）。</summary>
    public const int DescriptorRadius = 15;

    /// <summary>金字塔层数与每层缩放。</summary>
    public const int PyramidLevels = 4;
    public const double PyramidScale = 0.5;

    /// <summary>一个特征点。</summary>
    /// <param name="X">原图 X。</param>
    /// <param name="Y">原图 Y。</param>
    /// <param name="Response">响应强度（越大越可能是好角点）。</param>
    /// <param name="Octave">金字塔层（0 = 原始分辨率）。</param>
    /// <param name="Descriptor">32 字节描述子。</param>
    public readonly record struct Feature(int X, int Y, float Response, int Octave, byte[] Descriptor);

    /// <summary>
    /// FAST-9 圆周偏移（16 个点，半径 3）。顺序是顺时针，从正上方开始。
    /// 用连续的 9 点判定需要顺序，所以这张表不能乱序。
    /// </summary>
    private static readonly (int Dx, int Dy)[] Circle16 =
    {
        (0, -3), (1, -3), (2, -2), (3, -1),
        (3, 0), (3, 1), (2, 2), (1, 3),
        (0, 3), (-1, 3), (-2, 2), (-3, 1),
        (-3, 0), (-3, -1), (-2, -2), (-1, -3),
    };

    /// <summary>
    /// BRIEF 采样点对（256 对）。
    ///
    /// 用**确定性伪随机**生成而不是硬编码 512 个坐标：固定种子保证每次运行一致，
    /// 又省掉一大坨常量表。Snow Shot 用的是硬编码表，效果等价。
    /// </summary>
    private static readonly (int Ax, int Ay, int Bx, int By)[] BriefPattern = BuildBriefPattern();

    private static (int, int, int, int)[] BuildBriefPattern()
    {
        // 固定种子：同一份代码在任何机器上产生同一组采样点。
        // 不能用 Random.Shared 或时间种子——描述子必须可复现，否则两帧之间的
        // 匹配会因为采样点不同而全部失效。
        var rng = new DeterministicRandom(0x0B1E5C0DEu);

        var pattern = new (int, int, int, int)[256];
        for (var i = 0; i < pattern.Length; i++)
        {
            // 高斯分布更符合 BRIEF 论文的推荐（中心密集）
            pattern[i] = (
                rng.NextGaussian(DescriptorRadius),
                rng.NextGaussian(DescriptorRadius),
                rng.NextGaussian(DescriptorRadius),
                rng.NextGaussian(DescriptorRadius));
        }
        return pattern;
    }

    /// <summary>
    /// 检测并计算描述子。
    /// </summary>
    /// <param name="bgra">BGRA 像素。</param>
    /// <param name="width">宽。</param>
    /// <param name="height">高。</param>
    /// <param name="maxFeatures">最多返回多少个特征（按响应强度排序）。</param>
    public static IReadOnlyList<Feature> Detect(
        byte[] bgra, int width, int height, int maxFeatures)
    {
        if (bgra is null || width <= 8 || height <= 8 || maxFeatures <= 0)
            return Array.Empty<Feature>();

        var minBytes = (long)width * height * 4;
        if (bgra.LongLength < minBytes) return Array.Empty<Feature>();

        // 转灰度一次，后面所有层共用
        var gray = ToGray(bgra, width, height);

        var all = new List<Feature>(maxFeatures * 2);

        // 逐层检测。层 0 是原图，越往上越小。
        for (var octave = 0; octave < PyramidLevels; octave++)
        {
            var scale = Math.Pow(PyramidScale, octave);
            var w = (int)(width * scale);
            var h = (int)(height * scale);

            // 太小就没意义了（FAST 需要半径 3 + 描述子半径 15）
            if (w < DescriptorRadius * 2 + 4 || h < DescriptorRadius * 2 + 4) break;

            var layer = octave == 0 ? gray : Downscale(gray, width, height, w, h);

            var corners = DetectFast(layer, w, h);

            // 每个角点算描述子，坐标换算回原图
            foreach (var (cx, cy, response) in corners)
            {
                var descriptor = ComputeDescriptor(layer, w, h, cx, cy);
                if (descriptor is null) continue;

                var origX = (int)Math.Round(cx / scale);
                var origY = (int)Math.Round(cy / scale);

                all.Add(new Feature(origX, origY, response, octave, descriptor));
                if (all.Count >= maxFeatures * 4) break;
            }

            if (all.Count >= maxFeatures * 4) break;
        }

        if (all.Count == 0) return Array.Empty<Feature>();

        // 按响应强度排序，取前 maxFeatures 个
        all.Sort((a, b) => b.Response.CompareTo(a.Response));

        var take = Math.Min(maxFeatures, all.Count);
        var result = new Feature[take];
        for (var i = 0; i < take; i++) result[i] = all[i];
        return result;
    }

    /// <summary>
    /// 计算两个描述子的汉明距离（不同的位数）。
    ///
    /// 用预计算的 popcount 表加速：256 位 = 32 字节，每个字节查表累加。
    /// 直接 BitOperations.PopCount 更快，但这里为了可读性用查表（32 次查表也够快）。
    /// </summary>
    public static int HammingDistance(byte[] a, byte[] b)
    {
        if (a is null || b is null || a.Length != b.Length) return int.MaxValue;

        var distance = 0;
        for (var i = 0; i < a.Length; i++)
        {
            distance += PopCount((byte)(a[i] ^ b[i]));
        }
        return distance;
    }

    /// <summary>8 位数的 1 的个数。</summary>
    private static int PopCount(byte value)
    {
        var count = 0;
        while (value != 0)
        {
            count += value & 1;
            value >>= 1;
        }
        return count;
    }

    /// <summary>BGRA → 灰度（BT.601 系数，与 Snow Shot 一致）。</summary>
    private static byte[] ToGray(byte[] bgra, int width, int height)
    {
        var gray = new byte[(long)width * height];
        for (long i = 0; i < gray.Length; i++)
        {
            var o = (int)(i * 4);
            var b = bgra[o];
            var g = bgra[o + 1];
            var r = bgra[o + 2];
            gray[i] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
        }
        return gray;
    }

    /// <summary>灰度图降采样（最近邻，够用且快）。</summary>
    private static byte[] Downscale(byte[] source, int sw, int sh, int dw, int dh)
    {
        var result = new byte[(long)dw * dh];
        for (var y = 0; y < dh; y++)
        {
            var sy = y * sh / dh;
            for (var x = 0; x < dw; x++)
            {
                var sx = x * sw / dw;
                result[(long)y * dw + x] = source[(long)sy * sw + sx];
            }
        }
        return result;
    }

    /// <summary>
    /// FAST-9 角点检测。
    ///
    /// 判定：圆周上存在**连续 9 个点**，每个点与中心亮度差都超过阈值（全亮或全暗）。
    /// 响应强度 = 这些点与中心差值的绝对值之和（越大说明角点越锐利）。
    /// </summary>
    private static List<(int X, int Y, float Response)> DetectFast(byte[] gray, int width, int height)
    {
        var corners = new List<(int, int, float)>();

        // 边界留出圆周半径 3
        for (var y = 3; y < height - 3; y++)
        {
            for (var x = 3; x < width - 3; x++)
            {
                var center = gray[y * width + x];

                // 快速预筛：先用上下左右四个点排除大部分非角点。
                // 这是 FAST 论文推荐的加速手段，能砍掉 90% 的无效点。
                var p1 = gray[(y - 3) * width + x];
                var p9 = gray[(y + 3) * width + x];
                var p5 = gray[y * width + (x + 3)];
                var p13 = gray[y * width + (x - 3)];

                var bright = FastThreshold;
                var dark = -FastThreshold;

                var anyBright = p1 - center > bright || p9 - center > bright
                                || p5 - center > bright || p13 - center > bright;
                var anyDark = p1 - center < dark || p9 - center < dark
                              || p5 - center < dark || p13 - center < dark;
                if (!anyBright && !anyDark) continue;

                // 完整判定：圆周 16 点找连续 9 点
                var response = CheckArc(gray, width, x, y, center);
                if (response > 0) corners.Add((x, y, response));
            }
        }

        return corners;
    }

    /// <summary>
    /// 检查圆周是否有连续 9 点满足条件。返回响应强度（0 = 不是角点）。
    /// </summary>
    private static float CheckArc(byte[] gray, int width, int x, int y, int center)
    {
        Span<int> values = stackalloc int[16];
        for (var i = 0; i < 16; i++)
        {
            var (dx, dy) = Circle16[i];
            values[i] = gray[(y + dy) * width + (x + dx)] - center;
        }

        // 找最长的连续「全亮」或「全暗」段
        var bestBright = 0;
        var bestDark = 0;
        var runBright = 0;
        var runDark = 0;

        // 绕两圈，处理跨末尾的情况
        for (var i = 0; i < 32; i++)
        {
            var v = values[i % 16];

            if (v > FastThreshold)
            {
                runBright++;
                if (runBright > bestBright) bestBright = runBright;
            }
            else runBright = 0;

            if (v < -FastThreshold)
            {
                runDark++;
                if (runDark > bestDark) bestDark = runDark;
            }
            else runDark = 0;

            // 连续超过 16 说明整圈都满足，那是纯色区域不是角点
            if (bestBright >= 16 || bestDark >= 16) return 0;
        }

        if (bestBright < FastArcLength && bestDark < FastArcLength) return 0;

        // 响应强度：连续段内差值的绝对值之和
        var response = 0f;
        var target = Math.Max(bestBright, bestDark);
        for (var i = 0; i < 16 && target > 0; i++)
        {
            var v = Math.Abs(values[i]);
            if (v > FastThreshold) { response += v; target--; }
        }

        return response;
    }

    /// <summary>
    /// 计算 BRIEF-256 描述子。
    ///
    /// 对 256 组采样点对，比较两点亮度：前者亮则置 1，否则置 0。
    /// 描述子太靠近边界（采样点会越界）时返回 null。
    /// </summary>
    private static byte[]? ComputeDescriptor(byte[] gray, int width, int height, int cx, int cy)
    {
        const int r = DescriptorRadius;

        // 采样点可能到 ±3σ ≈ ±45，但绝大多数在半径内。
        // 保守起见要求整个 2R 方块都在图内，否则采样会越界读到别的行。
        if (cx < r || cy < r || cx >= width - r || cy >= height - r) return null;

        var descriptor = new byte[DescriptorBytes];

        for (var i = 0; i < 256; i++)
        {
            var (ax, ay, bx, by) = BriefPattern[i];

            // 采样坐标夹进图内（模式是高斯分布，偶尔会超出）
            var axc = Math.Clamp(cx + ax, 0, width - 1);
            var ayc = Math.Clamp(cy + ay, 0, height - 1);
            var bxc = Math.Clamp(cx + bx, 0, width - 1);
            var byc = Math.Clamp(cy + by, 0, height - 1);

            if (gray[ayc * width + axc] < gray[byc * width + bxc])
            {
                descriptor[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        return descriptor;
    }

    /// <summary>
    /// 确定性伪随机数（xorshift32）。
    ///
    /// 为什么不用 System.Random：描述子采样点必须**逐位可复现**，
    /// 而 System.Random 的实现可能随 .NET 版本变化。
    /// 自己实现一个小 PRNG 就锁死了行为。
    /// </summary>
    private sealed class DeterministicRandom
    {
        private uint _state;

        public DeterministicRandom(uint seed)
        {
            _state = seed == 0 ? 0x9E3779B9u : seed;
        }

        public uint Next()
        {
            // xorshift32
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }

        /// <summary>近似高斯（Box-Muller 简化版，用两次均匀分布）。</summary>
        public int NextGaussian(int maxAbs)
        {
            // 用 12 个均匀分布求和近似正态（中心极限定理），再缩放到目标范围
            var sum = 0.0;
            for (var i = 0; i < 12; i++)
            {
                sum += Next() / (double)uint.MaxValue;
            }
            // sum ∈ [0,12]，均值 6，标准差 1
            var gaussian = (sum - 6.0) * (maxAbs / 3.0);
            return (int)Math.Clamp(gaussian, -maxAbs, maxAbs);
        }
    }
}
