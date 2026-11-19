namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 分块相似度图（v0.5.5，对齐 Snow Shot 的 <c>SimilarityMap</c> + <c>TileLayout</c>）。
///
/// 为什么需要它：原来判断「这个位移对不对」只看行哈希匹配了多长，
/// 但「匹配得长」不等于「匹配得对」——重复行内容会让错误的位移也匹配很长。
///
/// Snow Shot 的做法是把画面切成固定大小的块，对**每个块**算一个 0~1 的相似度，
/// 然后：
/// - 用「有多少块相似度高」衡量支持度（空间分散，不挤在一处）
/// - 用「相对零位移的改善量」衡量这个位移是否真的解释了画面变化
/// 这两条一起才能把「重复内容上的假匹配」筛掉。
///
/// 纯逻辑，不依赖 WPF，可单测。
/// </summary>
public static class SimilarityMap
{
    /// <summary>
    /// 计算两帧在给定位移下的逐块相似度。
    ///
    /// 相似度定义：块内像素的平均绝对差归一化到 0~1，差越小相似度越高。
    /// 位移 <paramref name="offset"/> 表示「新帧的第 y 行 对应 参考帧的第 y-offset 行」。
    ///
    /// 越界的块记 <see langword="null"/>（不参与统计），调用方据此跳过。
    /// </summary>
    /// <param name="reference">参考帧 BGRA。</param>
    /// <param name="incoming">新帧 BGRA。</param>
    /// <param name="width">帧宽。</param>
    /// <param name="height">帧高。</param>
    /// <param name="tileSize">块边长（像素）。</param>
    /// <param name="offset">新帧相对参考帧的行位移。</param>
    /// <param name="ignoreRightPixels">右侧跳过的像素（滚动条）。</param>
    public static float?[] Between(
        byte[] reference, byte[] incoming,
        int width, int height, int tileSize, int offset, int ignoreRightPixels)
    {
        var layout = TileLayout.Create(width, height, tileSize, ignoreRightPixels);
        var result = new float?[layout.Count];

        if (reference is null || incoming is null) return result;
        var minBytes = (long)width * height * 4;
        if (reference.LongLength < minBytes || incoming.LongLength < minBytes) return result;
        if (tileSize <= 0 || width <= 0 || height <= 0) return result;

        for (var t = 0; t < layout.Count; t++)
        {
            var (tx, ty, tw, th) = layout.Tile(t);
            var sourceY = ty - offset;

            // 参考帧那一块越界 → 这个块无法比较
            if (sourceY < 0 || sourceY + th > height) continue;

            long sum = 0;
            long samples = 0;

            // 每 2 行 2 列取 1，8 倍降采样：相似度不需要全精度，
            // 而每次滚动要对多个候选位移各算一遍，全像素扫会拖慢抓帧。
            for (var y = 0; y < th; y += 2)
            {
                for (var x = 0; x < tw; x += 2)
                {
                    var iIn = ((ty + y) * width + (tx + x)) * 4;
                    var iRef = ((sourceY + y) * width + (tx + x)) * 4;

                    sum += Math.Abs(reference[iRef] - incoming[iIn]);
                    sum += Math.Abs(reference[iRef + 1] - incoming[iIn + 1]);
                    sum += Math.Abs(reference[iRef + 2] - incoming[iIn + 2]);
                    samples += 3;
                }
            }

            if (samples == 0) continue;

            var meanAbsDiff = (double)sum / samples;
            // 归一化：平均差 0 → 1.0，平均差 >= 48 → 0
            result[t] = (float)Math.Clamp(1.0 - meanAbsDiff / 48.0, 0, 1);
        }

        return result;
    }

    /// <summary>整张相似度图的均值（跳过越界块）。没有可用块时返回 0。</summary>
    public static float Mean(float?[] map)
    {
        if (map is null || map.Length == 0) return 0;

        double sum = 0;
        var count = 0;
        foreach (var v in map)
        {
            if (v is not { } value) continue;
            sum += value;
            count++;
        }

        return count == 0 ? 0 : (float)(sum / count);
    }

    /// <summary>某个块是否「明显相似」（用于统计支持度）。</summary>
    public const float InlierThreshold = 0.55f;
}

/// <summary>
/// 分块布局（v0.5.5，对齐 Snow Shot 的 <c>TileLayout</c>）。
///
/// 按固定边长把画面切块，最后一列/行允许不满。
/// 右侧滚动条区域整体排除（它不随内容滚动，参与比较会污染结果）。
/// </summary>
public sealed class TileLayout
{
    private readonly int _width;
    private readonly int _height;
    private readonly int _tileSize;
    private readonly int _right;

    private TileLayout(int width, int height, int tileSize, int right)
    {
        _width = width;
        _height = height;
        _tileSize = tileSize;
        _right = right;
    }

    /// <summary>块总数。</summary>
    public int Count { get; private init; }

    /// <summary>列数。</summary>
    public int Columns { get; private init; }

    /// <summary>行数。</summary>
    public int Rows { get; private init; }

    /// <summary>建立一个分块布局。宽或高非正时返回空布局（0 个块）。</summary>
    public static TileLayout Create(int width, int height, int tileSize, int ignoreRightPixels)
    {
        // 尺寸非法时**不**造块：调用方据此知道"没有可比较的区域"，
        // 而不是拿到一堆空块后误以为"比较过了但都不相似"。
        if (width <= 0 || height <= 0)
        {
            return new TileLayout(0, 0, 0, 0) { Columns = 0, Rows = 0, Count = 0 };
        }

        var t = Math.Max(8, tileSize);
        var right = Math.Clamp(width - Math.Max(0, ignoreRightPixels), 1, width);

        var cols = Math.Max(1, (int)Math.Ceiling((double)right / t));
        var rows = Math.Max(1, (int)Math.Ceiling((double)height / t));

        return new TileLayout(width, height, t, right)
        {
            Columns = cols,
            Rows = rows,
            Count = cols * rows,
        };
    }

    /// <summary>取第 <paramref name="index"/> 个块的 (x, y, w, h)。</summary>
    public (int X, int Y, int W, int H) Tile(int index)
    {
        if (index < 0 || index >= Count) return (0, 0, 0, 0);

        var col = index % Columns;
        var row = index / Columns;

        var x = col * _tileSize;
        var y = row * _tileSize;
        var w = Math.Min(_tileSize, _right - x);
        var h = Math.Min(_tileSize, _height - y);

        return (x, y, w, h);
    }
}
