using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 单会话复用的对齐计算工作区，消除 ScrollAlignment 每帧的高频数组与 Dictionary 分配。
/// 仅限单写入者（ScrollEngine）内部使用。
/// </summary>
internal sealed class ScrollAlignmentWorkspace
{
    private const int Bands = 8;
    internal readonly bool[] Active;
    internal readonly byte[] Counts;
    internal readonly int[] Votes;
    internal readonly int[] Link;
    internal readonly int[] Cost;
    internal readonly bool[] Mismatch;
    internal readonly Dictionary<int, (int head, int count)> Rows;
    internal readonly Dictionary<int, int> MotionSource;
    internal readonly Dictionary<int, (int count, int columns, int zones)> MotionVotes;
    private readonly int[] _featuresA;
    private readonly int[] _featuresB;
    private int[]? _probeFeaturesA;
    private int[]? _probeFeaturesB;
    private readonly int _featureLength;
    private bool _useA;

    internal ScrollAlignmentWorkspace(int width, int height)
    {
        Active = new bool[width];
        Counts = new byte[width];
        Votes = new int[2 * height];
        Link = new int[height];
        Cost = new int[height];
        Mismatch = new bool[height];
        Rows = new Dictionary<int, (int head, int count)>(height);
        MotionSource = new Dictionary<int, int>(height);
        MotionVotes = new Dictionary<int, (int count, int columns, int zones)>(256);
        _featureLength = height * Bands;
        _featuresA = new int[_featureLength];
        _featuresB = new int[_featureLength];
    }

    internal int[] GetProbeFeaturesA() => _probeFeaturesA ??= new int[_featureLength];
    internal int[] GetProbeFeaturesB() => _probeFeaturesB ??= new int[_featureLength];

    /// <summary>获取与当前已保存特征缓冲不冲突的下一块复用的行特征数组。</summary>
    internal int[] NextFeaturesBuffer(int[]? currentHeld)
    {
        if (ReferenceEquals(currentHeld, _featuresA))
        {
            _useA = false;
            return _featuresB;
        }
        if (ReferenceEquals(currentHeld, _featuresB))
        {
            _useA = true;
            return _featuresA;
        }
        _useA = !_useA;
        return _useA ? _featuresA : _featuresB;
    }
}

// dy = oldY - newY. All seam coordinates are in the NEW viewport.
internal static class ScrollAlignment
{
    internal readonly record struct Match(int Dy, int Start, int End, int Seam, double Score);
    private const int Bands = 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Edge(ref byte p, int a, int b)
    {
        int green = Unsafe.Add(ref p, a + 1) - Unsafe.Add(ref p, b + 1);
        int red = Unsafe.Add(ref p, a + 2) - Unsafe.Add(ref p, b + 2);
        int blue = Unsafe.Add(ref p, a) - Unsafe.Add(ref p, b);
        int strongest = Math.Abs(red) > Math.Abs(green) ? red : green;
        return Math.Abs(blue) > Math.Abs(strongest) ? blue : strongest;
    }

    // Sample signed horizontal edges in independent strips. A blinking caret or a
    // scrollbar can invalidate one strip without invalidating the whole scanline.
    internal static int[] Describe(ReadOnlySpan<byte> pixels, int w, int h)
    {
        var keys = new int[h * Bands];
        DescribeInto(pixels, w, h, keys);
        return keys;
    }

    internal static void DescribeInto(ReadOnlySpan<byte> pixels, int w, int h, int[] keys)
    {
        Array.Clear(keys, 0, h * Bands);
        ref byte pRef = ref MemoryMarshal.GetReference(pixels);
        Span<int> lefts = stackalloc int[Bands];
        Span<int> rights = stackalloc int[Bands];
        Span<int> steps = stackalloc int[Bands];
        for (int band = 0; band < Bands; band++)
        {
            int left = 1 + (w - 2) * band / Bands;
            int right = 1 + (w - 2) * (band + 1) / Bands;
            lefts[band] = left;
            rights[band] = right;
            steps[band] = Math.Max(1, (right - left) / 56);
        }

        int rowStrideBytes = w * 4;
        for (int y = 0; y < h; y++)
        {
            int rowByteOffset = y * rowStrideBytes;
            int keyRow = y * Bands;
            for (int band = 0; band < Bands; band++)
            {
                int left = lefts[band];
                int right = rights[band];
                int step = steps[band];
                int code = 17, edges = 0;
                for (int x = left; x < right; x += step)
                {
                    int i = rowByteOffset + x * 4;
                    int dx = Edge(ref pRef, i + 4, i - 4);
                    int sign = dx > 16 ? 1 : dx < -16 ? -1 : 0;
                    if (sign != 0) edges++;
                    code = unchecked(code * 31 + sign);
                }
                if (edges > 0) keys[keyRow + band] = code;
            }
        }
    }

    // Only trust distinctive texture repeated at the same offset across multiple
    // rows. Plain backgrounds, grid lines and identical icons are not anchors.
    private static int ReliableBands(int[] previous, int[] current, int h, int dy)
    {
        int mask = 0;
        int lo = Math.Max(0, -dy), hi = Math.Min(h, h - dy);
        int span = hi - lo;
        if (span <= 0) return 0;
        Span<int> seen = stackalloc int[8];
        int dyBands = dy * Bands;
        for (int band = 0; band < Bands; band++)
        {
            int hits = 0, total = 0, first = hi, last = lo, zones = 0;
            int seenCount = 0;
            for (int y = lo; y < hi; y++)
            {
                int i = y * Bands + band;
                int a = previous[i + dyBands], b = current[i];
                if (a == 0 && b == 0) continue;
                total++;
                if (a != b || (dy != 0 && previous[i] == b)) continue;
                hits++;
                if (seenCount < 8)
                {
                    bool dup = false;
                    for (int s = 0; s < seenCount; s++)
                    {
                        if (seen[s] == b) { dup = true; break; }
                    }
                    if (!dup) seen[seenCount++] = b;
                }
                if (y < first) first = y;
                last = y;
                zones |= 1 << ((y - lo) * 6 / span);
            }
            if (hits >= Math.Max(8, span / 30) && hits * 100 >= total * (dy == 0 ? 78 : 50)
                && seenCount >= 6 && last - first >= span / 3 &&
                BitOperations.PopCount((uint)zones) >= 3)
                mask |= 1 << band;
        }
        return mask;
    }

    internal static bool Stationary(int[] previous, int[] current, int h) =>
        ReliableBands(previous, current, h, 0) != 0;

    internal static Match? Find(byte[] old, byte[] next, int[] previous, int[] current, int w, int h) =>
        Find(old, next, previous, current, w, h, workspace: null);

    internal static Match? Find(
        byte[] old,
        byte[] next,
        int[] previous,
        int[] current,
        int w,
        int h,
        ScrollAlignmentWorkspace? workspace)
    {
        // Frozen columns (conversation list, sidebar, gutter) must not vote against
        // the moving pane. Use screen-space motion, not the colour of the background.
        bool[] active;
        byte[] counts;
        int[] votes;
        Dictionary<int, (int head, int count)> rows;
        int[] link;
        int[] cost;
        bool[] mismatch;

        if (workspace != null)
        {
            active = workspace.Active;
            counts = workspace.Counts;
            votes = workspace.Votes;
            rows = workspace.Rows;
            link = workspace.Link;
            cost = workspace.Cost;
            mismatch = workspace.Mismatch;
            Array.Clear(active);
            Array.Clear(counts);
            Array.Clear(votes);
        }
        else
        {
            active = new bool[w];
            counts = new byte[w];
            votes = new int[2 * h];
            rows = new Dictionary<int, (int head, int count)>(h);
            link = new int[h];
            cost = new int[h];
            mismatch = new bool[h];
        }

        int moving = 0;
        // Read consecutive pixels instead of walking a full frame stride per pixel.
        ref byte oldRef = ref MemoryMarshal.GetArrayDataReference(old);
        ref byte nextRef = ref MemoryMarshal.GetArrayDataReference(next);
        int yStep = Math.Max(1, h / 240);
        int rowStrideBytes = w * 4;
        for (int y = 0; y < h && moving < w; y += yStep)
        {
            int rowBase = y * rowStrideBytes;
            for (int x = 0; x < w; x++)
            {
                if (active[x]) continue;
                int i = rowBase + x * 4;
                if (Math.Abs(Unsafe.Add(ref oldRef, i) - Unsafe.Add(ref nextRef, i)) <= 10 &&
                    Math.Abs(Unsafe.Add(ref oldRef, i + 1) - Unsafe.Add(ref nextRef, i + 1)) <= 10 &&
                    Math.Abs(Unsafe.Add(ref oldRef, i + 2) - Unsafe.Add(ref nextRef, i + 2)) <= 10)
                    continue;
                if (++counts[x] < 3) continue;
                active[x] = true;
                moving++;
            }
        }
        if (moving < Math.Max(3, w / 100)) return null;

        for (int band = 0; band < Bands; band++)
        {
            rows.Clear();
            for (int y = 0; y < h; y++)
            {
                int key = previous[y * Bands + band];
                if (key == 0) continue;
                rows.TryGetValue(key, out var chain);
                link[y] = chain.head;
                rows[key] = (y, chain.count + 1);
            }
            for (int y = 0; y < h; y++)
            {
                int key = current[y * Bands + band];
                if (key == 0 || key == previous[y * Bands + band]) continue;
                if (!rows.TryGetValue(key, out var chain) || chain.count > 24) continue;
                int py = chain.head;
                for (int k = 0; k < chain.count; k++, py = link[py]) votes[h + py - y]++;
            }
        }

        // 零分配提取 Top-8 候选位移，严格保持平票按索引升序的稳定顺序
        int min = Math.Max(10, h / 5);
        int rangeEnd = 2 * h - min;
        Span<int> topDy = stackalloc int[8];
        Span<int> topVotes = stackalloc int[8];
        int candCount = 0;
        for (int idx = min; idx <= rangeEnd; idx++)
        {
            if (idx == h) continue;
            int v = votes[idx];
            if (v < 3) continue;
            if (candCount == 8 && v <= topVotes[7]) continue;

            int pos = candCount < 8 ? candCount++ : 7;
            while (pos > 0 && v > topVotes[pos - 1])
            {
                topVotes[pos] = topVotes[pos - 1];
                topDy[pos] = topDy[pos - 1];
                pos--;
            }
            topVotes[pos] = v;
            topDy[pos] = idx - h;
        }

        Match? best = null;
        double second = 0;
        for (int c = 0; c < candCount; c++)
        {
            int dy = topDy[c];
            var m = Verify(old, next, w, h, dy, active, 255, cost, mismatch);
            if (m == null)
            {
                // If a live CPU/IO column invalidated the full-width comparison,
                // retry using only columns independently supporting this offset.
                int mask = ReliableBands(previous, current, h, dy);
                if (mask != 0 && mask != 255)
                    m = Verify(old, next, w, h, dy, active, mask, cost, mismatch);
            }
            if (m == null) continue;
            if (best == null || m.Value.Score > best.Value.Score)
            {
                second = best?.Score ?? 0;
                best = m;
            }
            else second = Math.Max(second, m.Value.Score);
        }
        // Equally plausible matches (repeated rows) are not evidence of a scroll.
        if (best is not { } b || b.Score - second < .045) return null;

        // 防止「周期重复卡片 + 局部动态缩略图」导致某些周期位移被动态图过滤后剩余假周期独自通过：
        // 若投票榜存在相距 >=12px 且票数接近（>=65%）的另一峰，且新帧按两峰间距高度自相似，判定为周期歧义拒绝。
        int bestVotes = votes[h + b.Dy];
        if (bestVotes > 0)
        {
            for (int c = 0; c < candCount; c++)
            {
                int otherDy = topDy[c];
                if (Math.Abs(otherDy - b.Dy) < 12) continue;
                if (votes[h + otherDy] * 100 < bestVotes * 65) continue;
                int period = Math.Abs(otherDy - b.Dy);
                if (period < h && IsSelfPeriodic(current, h, period))
                    return null;
            }
        }
        return b;
    }

    private static bool IsSelfPeriodic(int[] current, int h, int period)
    {
        int matched = 0, total = 0;
        int limit = h - period;
        for (int y = 0; y < limit; y++)
        for (int band = 0; band < Bands; band++)
        {
            int a = current[y * Bands + band];
            int b = current[(y + period) * Bands + band];
            if (a == 0 && b == 0) continue;
            total++;
            if (a == b) matched++;
        }
        return total >= 24 && matched * 100 >= total * 55;
    }

    private static Match? Verify(
        byte[] old,
        byte[] next,
        int w,
        int h,
        int dy,
        bool[] active,
        int mask,
        int[] cost,
        bool[] mismatch)
    {
        int lo = Math.Max(0, -dy), hi = Math.Min(h, h - dy);
        Array.Clear(cost, lo, hi - lo);
        Array.Clear(mismatch, lo, hi - lo);
        int first = hi, last = lo, good = 0;
        int step = Math.Max(1, w / 320), right = w - Math.Min(18, w / 16);
        int rowStrideBytes = w * 4;
        int dyBytes = dy * rowStrideBytes;
        ref byte oldRef = ref MemoryMarshal.GetArrayDataReference(old);
        ref byte nextRef = ref MemoryMarshal.GetArrayDataReference(next);

        for (int y = lo; y < hi; y++)
        {
            int peak = 0, signed = 0, consistent = 0;
            int n = 0, errors = 0, motion = 0, texture = 0, diff = 0;
            int rowBase = y * rowStrideBytes;
            for (int x = 1; x < right; x += step)
            {
                if (!active[x] || (mask & (1 << (x * Bands / w))) == 0) continue;
                int i = rowBase + x * 4;
                int j = i + dyBytes;
                int n0 = Unsafe.Add(ref nextRef, i);
                int n1 = Unsafe.Add(ref nextRef, i + 1);
                int n2 = Unsafe.Add(ref nextRef, i + 2);
                int o0 = Unsafe.Add(ref oldRef, j);
                int o1 = Unsafe.Add(ref oldRef, j + 1);
                int o2 = Unsafe.Add(ref oldRef, j + 2);
                int d = Math.Max(Math.Abs(n1 - o1), Math.Max(Math.Abs(n0 - o0), Math.Abs(n2 - o2)));
                diff += Math.Min(d, 64);
                if (d > peak) peak = d;
                if (d > 14)
                {
                    int delta = n0 + n1 + n2 - o0 - o1 - o2;
                    // Majority vote: the first pixel may be the selection outline.
                    if (consistent == 0) signed = delta;
                    consistent += Math.Abs(delta - signed) <= 25 ? 1 : -1;
                }
                if (Math.Abs(Edge(ref nextRef, i, i - 4)) > 14 || Math.Abs(Edge(ref oldRef, j, j - 4)) > 14) texture++;
                if (d <= 8 && (Math.Abs(n1 - Unsafe.Add(ref oldRef, i + 1)) > 14 ||
                    Math.Abs(n0 - Unsafe.Add(ref oldRef, i)) > 14 ||
                    Math.Abs(n2 - Unsafe.Add(ref oldRef, i + 2)) > 14)) motion++;
                if (d > 14) errors++;
                n++;
            }
            cost[y] = diff * 5 + texture * 16;
            // A selection fills most of a row with a uniform tint. Keep the
            // high seam cost and do not use this row as a positive anchor.
            if (n > 0 && peak <= 120 && consistent * 3 >= n && errors * 4 >= n * 3) continue;
            if (errors > Math.Max(1, n / 40) && errors * 3 > texture)
            {
                cost[y] += 100000;
                mismatch[y] = true;
                continue;
            }
            if (motion == 0 || texture == 0 || errors > Math.Max(1, texture / 12)) continue;
            if (y < first) first = y;
            last = y;
            good++;
        }
        // Infer the clean interval from moving, aligned texture; ignore fixed bars
        // at either edge, but do not bridge a block of mismatched text inside it.
        int span = last - first + 1;
        // A fading footer can contain isolated matching strokes beyond a band of
        // mismatches. Reject broken text in the interior, not in the discarded edges.
        int bad = 0, longest = 0, run = 0;
        for (int y = first + span / 6; y <= last - span / 6; y++)
        {
            if (mismatch[y]) { bad++; longest = Math.Max(longest, ++run); }
            else run = 0;
        }
        if (good < Math.Max(4, h / 100) || span < Math.Max(8, h / 10) || bad > good * .15 || longest > Math.Max(3, h / 100)) return null;
        int middle = (first + last) / 2, seam = -1, minCost = int.MaxValue;
        for (int y = first + span / 5; y <= last - span / 5; y++)
        {
            int value = cost[y] + cost[y - 1] + Math.Abs(y - middle);
            if (value < minCost) { seam = y; minCost = value; }
        }
        if (minCost >= 100000) return null;
        return new Match(dy, first, last + 1, seam, 1.0 - bad / (double)good + .03 * span / h);
    }

    internal static bool Flat(byte[] data, int w, int y)
    {
        int same = 0, count = 0, start = (y * w + w / 2) * 4;
        ref byte dRef = ref MemoryMarshal.GetArrayDataReference(data);
        byte s0 = Unsafe.Add(ref dRef, start);
        byte s1 = Unsafe.Add(ref dRef, start + 1);
        byte s2 = Unsafe.Add(ref dRef, start + 2);
        int rowBase = y * w * 4;
        int step = Math.Max(1, w / 96);
        for (int x = 0; x < w; x += step)
        {
            int i = rowBase + x * 4;
            count++;
            if (Math.Abs(Unsafe.Add(ref dRef, i) - s0) <= 5 &&
                Math.Abs(Unsafe.Add(ref dRef, i + 1) - s1) <= 5 &&
                Math.Abs(Unsafe.Add(ref dRef, i + 2) - s2) <= 5) same++;
        }
        return same * 10 >= count * 9;
    }

    // A percentage is only a hint. Require a complete, bounded card gutter in
    // both frames; avoid cutting through animation or trusting a plain background.
    internal static Match? GridGap(byte[] a, byte[] b, int w, int h, int estimate)
    {
        if (estimate < -h * .75 || estimate > h * .75) return null;
        int radius = Math.Min(5, Math.Abs(estimate) / 3);
        int best = int.MaxValue;
        Match? result = null;
        for (int y = 1; y < h - 1; y++)
        {
            if (!Flat(b, w, y)) continue;
            int start = y;
            while (y < h && Flat(b, w, y)) y++;
            if (y == h || y - start < 3 || y - start > h / 6 || Flat(b, w, start - 1)) continue;
            for (int dy = estimate - radius; dy <= estimate + radius; dy++)
            {
                int lo = Math.Max(0, -dy), hi = Math.Min(h, h - dy);
                if (start <= lo + (hi - lo) / 8 || y >= hi - (hi - lo) / 8 ||
                    Flat(a, w, start + dy - 1) || Flat(a, w, y + dy)) continue;
                if (dy != 0 && Flat(a, w, start) && Flat(a, w, y - 1) && !Flat(a, w, start - 1) && !Flat(a, w, y)) continue;
                bool ok = true;
                for (int row = start; row < y && ok; row++)
                {
                    if (!Flat(a, w, row + dy)) { ok = false; break; }
                    int i = (row * w + w / 2) * 4, j = i + dy * w * 4;
                    for (int c = 0; c < 3; c++) if (Math.Abs(a[j + c] - b[i + c]) > 5) ok = false;
                }
                if (!ok) continue;
                int seam = (start + y) / 2;
                int cost = Math.Abs(dy - estimate) * h + Math.Abs(seam - (lo + hi) / 2);
                if (cost >= best) continue;
                best = cost;
                result = new Match(dy, lo, hi, seam, 1);
            }
        }
        return result;
    }
}
