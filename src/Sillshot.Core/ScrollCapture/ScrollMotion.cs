using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sillshot.Core.ScrollCapture;

internal static class ScrollMotion
{
    // Describe short textured blocks by local contrast, not absolute brightness.
    // Repeated patches (including tiled icons) cannot cast a vote.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Patch(ref byte pRef, int w, int x, int y, int step)
    {
        int hash = 17, edges = 0;
        int strideBytes = w * 4;
        int stepBytes = step * 4;
        for (int row = y; row <= y + 4; row += 2)
        {
            int rowBase = row * strideBytes + x * 4;
            for (int k = -3; k < 3; k++)
            {
                int i = rowBase + k * stepBytes;
                int j = i + stepBytes;
                int d = Unsafe.Add(ref pRef, i) + 2 * Unsafe.Add(ref pRef, i + 1) + Unsafe.Add(ref pRef, i + 2)
                      - Unsafe.Add(ref pRef, j) - 2 * Unsafe.Add(ref pRef, j + 1) - Unsafe.Add(ref pRef, j + 2);
                if (Math.Abs(d) > 60) edges++;
                hash = unchecked(hash * 31 + (d > 60 ? 1 : d < -60 ? -1 : 0));
            }
        }
        return edges >= 7 ? hash : 0;
    }

    internal static int? Estimate(byte[] a, byte[] b, int w, int h, ScrollAlignmentWorkspace? workspace = null)
    {
        if (w < 96 || h < 60) return null;
        int step = Math.Max(1, w / 120);
        var votes = workspace?.MotionVotes ?? new Dictionary<int, (int count, int columns, int zones)>(256);
        var source = workspace?.MotionSource ?? new Dictionary<int, int>(h);
        votes.Clear();

        ref byte aRef = ref MemoryMarshal.GetArrayDataReference(a);
        ref byte bRef = ref MemoryMarshal.GetArrayDataReference(b);
        int yStep = Math.Max(5, h / 64);
        int maxDy = (int)(h * 0.75);

        for (int col = 0; col < 12; col++)
        {
            int x = (2 * col + 1) * w / 24;
            source.Clear();
            for (int y = 0; y < h - 4; y++)
            {
                int key = Patch(ref aRef, w, x, y, step);
                if (key != 0 && !source.TryAdd(key, y)) source[key] = -1;
            }
            for (int y = 0; y < h - 4; y += yStep)
            {
                int key = Patch(ref bRef, w, x, y, step);
                if (!source.TryGetValue(key, out int py) || py < 0) continue;
                int dy = py - y;
                if (Math.Abs(dy) > maxDy || (dy != 0 && Patch(ref aRef, w, x, y, step) == key)) continue;
                votes.TryGetValue(dy, out var v);
                votes[dy] = (v.count + 1, v.columns | (1 << col), v.zones | (1 << (y * 8 / h)));
            }
        }

        if (votes.Count == 0) return null;

        int bestDy = 0;
        (int count, int columns, int zones) best = default;
        int secondCount = 0;
        foreach (var pair in votes)
        {
            int cnt = pair.Value.count;
            if (cnt > best.count)
            {
                secondCount = best.count;
                best = pair.Value;
                bestDy = pair.Key;
            }
            else if (cnt > secondCount)
            {
                secondCount = cnt;
            }
        }

        if (best.count < 10 || (secondCount > 0 && best.count < 2 * secondCount) ||
            BitOperations.PopCount((uint)best.columns) < 4 ||
            BitOperations.PopCount((uint)best.zones) < 3) return null;
        return bestDy;
    }

    // Independent layout evidence: at least two bounded gutters must move
    // together. Repeating equal-pitch layouts need a separate displacement hint.
    internal static int? Layout(byte[] a, byte[] b, int w, int h)
    {
        List<(int start,int height)> Gaps(byte[] frame)
        {
            var gaps = new List<(int,int)>();
            int start = 0;
            for (int y = 0; y < h; y++)
            {
                if (ScrollAlignment.Flat(frame,w,y)) continue;
                if (start > 0 && y-start >= 3 && y-start <= h/6) gaps.Add((start,y-start));
                start = y+1;
            }
            return gaps;
        }
        var older = Gaps(a);
        var newer = Gaps(b);
        if (older.Count > 96 || newer.Count > 96) return null;
        var scores = new Dictionary<int,int>();
        foreach (var p in older)
        foreach (var q in newer)
        {
            int dy = p.start-q.start;
            if (p.height != q.height || Math.Abs(dy) > h*.75) continue;
            scores[dy] = scores.GetValueOrDefault(dy)+1;
        }
        var top = scores.Where(p => p.Value >= 2).ToArray();
        if (top.Length != 1) return null;
        int shift = top[0].Key;
        var pairs = newer.Where(g => older.Contains((g.start+shift,g.height))).ToArray();
        if (pairs[^1].start-pairs[0].start < h/5 ||
            (shift != 0 && pairs.Select(g => g.height).Distinct().Count() == 1 &&
             pairs.Zip(pairs.Skip(1),(p,q) => q.start-p.start).Distinct().Count() == 1)) return null;
        return shift;
    }

    // A textured separator may span the viewport without any flat gutter.
    // Only permit this recovery for distributed animation, not an isolated
    // missing line in an otherwise perfectly aligned document.
    internal static ScrollAlignment.Match? Seam(byte[] a,byte[] b,int w,int h,int dy)
    {
        int lo = Math.Max(0,-dy), hi = Math.Min(h,h-dy), middle = (lo+hi)/2;
        int run = 0, best = -1, changed = 0, zones = 0;
        for (int y = lo; y < hi; y++)
        {
            int different = 0, count = 0, moving = 0;
            for (int x = 0; x < w; x += Math.Max(1,w/120))
            {
                int i = (y*w+x)*4, j = i+dy*w*4;
                count++;
                if (Math.Abs(a[j]-b[i])+Math.Abs(a[j+1]-b[i+1])+Math.Abs(a[j+2]-b[i+2]) > 36) different++;
                if (Math.Abs(a[i]-b[i])+Math.Abs(a[i+1]-b[i+1])+Math.Abs(a[i+2]-b[i+2]) > 60) moving++;
            }
            if (different*4 > count) { changed++; zones |= 1<<((y-lo)*6/(hi-lo)); }
            run = different*50 <= count && moving*5 >= count ? run+1 : 0;
            int seam = y-2;
            if (run >= 6 && Math.Abs(seam-middle) < (hi-lo)/3 &&
                (best < 0 || Math.Abs(seam-middle) < Math.Abs(best-middle))) best = seam;
        }
        if (best < 0 || changed < (hi-lo)/4 || System.Numerics.BitOperations.PopCount((uint)zones) < 3)
            return null;
        return new ScrollAlignment.Match(dy,lo,hi,best,1);
    }
}
