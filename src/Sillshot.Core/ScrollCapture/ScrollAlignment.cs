namespace Sillshot.Core.ScrollCapture;

// dy = oldY - newY. All seam coordinates are in the NEW viewport.
internal static class ScrollAlignment
{
    internal readonly record struct Match(int Dy, int Start, int End, int Seam, double Score);
    private const int Bands = 8;

    private static int Edge(ReadOnlySpan<byte> p, int a, int b)
    {
        int green = p[a+1]-p[b+1], red = p[a+2]-p[b+2], blue = p[a]-p[b];
        int strongest = Math.Abs(red) > Math.Abs(green) ? red : green;
        return Math.Abs(blue) > Math.Abs(strongest) ? blue : strongest;
    }

    // Sample signed horizontal edges in independent strips. A blinking caret or a
    // scrollbar can invalidate one strip without invalidating the whole scanline.
    internal static int[] Describe(ReadOnlySpan<byte> pixels, int w, int h)
    {
        var keys = new int[h * Bands];
        for (int y = 0; y < h; y++)
        for (int band = 0; band < Bands; band++)
        {
            int left = 1 + (w - 2) * band / Bands, right = 1 + (w - 2) * (band + 1) / Bands;
            int code = 17, edges = 0;
            for (int x = left; x < right; x += Math.Max(1, (right - left) / 56))
            {
                int i = (y * w + x) * 4;
                int dx = Edge(pixels,i+4,i-4);
                int sign = dx > 16 ? 1 : dx < -16 ? -1 : 0;
                if (sign != 0) edges++;
                code = unchecked(code * 31 + sign);
            }
            if (edges > 0) keys[y * Bands + band] = code;
        }
        return keys;
    }

    // Only trust distinctive texture repeated at the same offset across multiple
    // rows. Plain backgrounds, grid lines and identical icons are not anchors.
    private static int ReliableBands(int[] previous, int[] current, int h, int dy)
    {
        int mask = 0;
        int lo = Math.Max(0,-dy), hi = Math.Min(h,h-dy);
        int span = hi-lo;
        for (int band = 0; band < Bands; band++)
        {
            int hits = 0, total = 0, first = hi, last = lo, zones = 0;
            var keys = new HashSet<int>();
            for (int y = lo; y < hi; y++)
            {
                int i = y*Bands+band;
                int a = previous[i+dy*Bands], b = current[i];
                if (a == 0 && b == 0) continue;
                total++;
                if (a != b || (dy != 0 && previous[i] == b)) continue;
                hits++;
                if (keys.Count < 8) keys.Add(b);
                first = Math.Min(first,y);
                last = y;
                zones |= 1 << ((y-lo)*6/span);
            }
            if (hits >= Math.Max(8,span/30) && hits*100 >= total*(dy == 0 ? 78 : 50)
                && keys.Count >= 6 && last-first >= span/3 &&
                System.Numerics.BitOperations.PopCount((uint)zones) >= 3)
                mask |= 1 << band;
        }
        return mask;
    }

    internal static bool Stationary(int[] previous, int[] current, int h) =>
        ReliableBands(previous,current,h,0) != 0;

    internal static Match? Find(byte[] old, byte[] next, int[] previous, int[] current, int w, int h)
    {
        // Frozen columns (conversation list, sidebar, gutter) must not vote against
        // the moving pane. Use screen-space motion, not the colour of the background.
        var active = new bool[w];
        int moving = 0;
        // Read consecutive pixels instead of walking a full frame stride per pixel.
        var counts = new byte[w];
        for (int y = 0; y < h && moving < w; y += Math.Max(1,h/240))
        for (int x = 0; x < w; x++)
        {
            if (active[x]) continue;
            int i = (y*w+x)*4;
            if (Math.Abs(old[i]-next[i]) <= 10 && Math.Abs(old[i+1]-next[i+1]) <= 10 &&
                Math.Abs(old[i+2]-next[i+2]) <= 10) continue;
            if (++counts[x] < 3) continue;
            active[x] = true;
            moving++;
        }
        if (moving < Math.Max(3,w/100)) return null;
        var votes = new int[2*h];
        var rows = new Dictionary<int,(int head,int count)>(h);
        var link = new int[h];
        for (int band = 0; band < Bands; band++)
        {
            rows.Clear();
            for (int y = 0; y < h; y++)
            {
                int key = previous[y*Bands+band];
                if (key == 0) continue;
                rows.TryGetValue(key,out var chain);
                link[y] = chain.head;
                rows[key] = (y,chain.count+1);
            }
            for (int y = 0; y < h; y++)
            {
                int key = current[y*Bands+band];
                if (key == 0 || key == previous[y*Bands+band]) continue;
                if (!rows.TryGetValue(key,out var chain) || chain.count > 24) continue;
                int py = chain.head;
                for (int k = 0; k < chain.count; k++,py = link[py]) votes[h+py-y]++;
            }
        }
        int min = Math.Max(10, h / 5);
        var candidates = Enumerable.Range(min, 2*(h-min)+1).Where(i => i != h && votes[i] >= 3)
            .OrderByDescending(i => votes[i]).Take(8).Select(i => i-h);
        Match? best = null;
        double second = 0;
        foreach (int dy in candidates)
        {
            var m = Verify(old, next, w, h, dy, active,255);
            if (m == null)
            {
                // If a live CPU/IO column invalidated the full-width comparison,
                // retry using only columns independently supporting this offset.
                int mask = ReliableBands(previous,current,h,dy);
                if (mask != 0 && mask != 255)
                    m = Verify(old,next,w,h,dy,active,mask);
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
        return best is { } b && b.Score - second >= .045 ? b : null;
    }

    private static Match? Verify(byte[] old, byte[] next, int w, int h, int dy, bool[] active, int mask)
    {
        int lo = Math.Max(0,-dy), hi = Math.Min(h,h-dy);
        var cost = new int[h];
        int first = hi, last = lo, good = 0;
        var mismatch = new bool[h];
        int step = Math.Max(1,w/320), right = w - Math.Min(18,w/16);
        for (int y = lo; y < hi; y++)
        {
            int peak = 0, signed = 0, consistent = 0;
            int n = 0, errors = 0, motion = 0, texture = 0, diff = 0;
            for (int x = 1; x < right; x += step)
            {
                if (!active[x] || (mask & (1 << (x*Bands/w))) == 0) continue;
                int i = (y*w+x)*4, j = i+dy*w*4;
                int d = Math.Max(Math.Abs(next[i+1]-old[j+1]),Math.Max(Math.Abs(next[i]-old[j]),Math.Abs(next[i+2]-old[j+2])));
                diff += Math.Min(d,64);
                peak = Math.Max(peak,d);
                if (d > 14)
                {
                    int delta = next[i]+next[i+1]+next[i+2]-old[j]-old[j+1]-old[j+2];
                    // Majority vote: the first pixel may be the selection outline.
                    if (consistent == 0) signed = delta;
                    consistent += Math.Abs(delta-signed) <= 25 ? 1 : -1;
                }
                if (Math.Abs(Edge(next,i,i-4)) > 14 || Math.Abs(Edge(old,j,j-4)) > 14) texture++;
                if (d <= 8 && (Math.Abs(next[i+1]-old[i+1]) > 14 || Math.Abs(next[i]-old[i]) > 14 || Math.Abs(next[i+2]-old[i+2]) > 14)) motion++;
                if (d > 14) errors++;
                n++;
            }
            cost[y] = diff*5 + texture*16;
            // A selection fills most of a row with a uniform tint. Keep the
            // high seam cost and do not use this row as a positive anchor.
            if (n > 0 && peak <= 120 && consistent*3 >= n && errors*4 >= n*3) continue;
            if (errors > Math.Max(1,n/40) && errors*3 > texture)
            {
                cost[y] += 100000;
                mismatch[y] = true;
                continue;
            }
            if (motion == 0 || texture == 0 || errors > Math.Max(1,texture/12)) continue;
            first = Math.Min(first,y); last = y; good++;
        }
        // Infer the clean interval from moving, aligned texture; ignore fixed bars
        // at either edge, but do not bridge a block of mismatched text inside it.
        int span = last-first+1;
        // A fading footer can contain isolated matching strokes beyond a band of
        // mismatches. Reject broken text in the interior, not in the discarded edges.
        int bad = 0, longest = 0, run = 0;
        for (int y = first+span/6; y <= last-span/6; y++)
        {
            if (mismatch[y]) { bad++; longest = Math.Max(longest,++run); }
            else run = 0;
        }
        if (good < Math.Max(4,h/100) || span < Math.Max(8,h/10) || bad > good*.15 || longest > Math.Max(3,h/100)) return null;
        int middle = (first+last)/2, seam = -1, minCost = int.MaxValue;
        for (int y = first+span/5; y <= last-span/5; y++)
        {
            int value = cost[y]+cost[y-1]+Math.Abs(y-middle);
            if (value < minCost) { seam = y; minCost = value; }
        }
        if (minCost >= 100000) return null;
        return new Match(dy,first,last+1,seam,1.0-bad/(double)good + .03*span/h);
    }

    internal static bool Flat(byte[] data,int w,int y)
    {
        int same = 0, count = 0, start = (y*w+w/2)*4;
        for (int x = 0; x < w; x += Math.Max(1,w/96))
        {
            int i = (y*w+x)*4;
            count++;
            if (Math.Abs(data[i]-data[start]) <= 5 && Math.Abs(data[i+1]-data[start+1]) <= 5 &&
                Math.Abs(data[i+2]-data[start+2]) <= 5) same++;
        }
        return same*10 >= count*9;
    }

    // A percentage is only a hint. Require a complete, bounded card gutter in
    // both frames; avoid cutting through animation or trusting a plain background.
    internal static Match? GridGap(byte[] a, byte[] b, int w, int h, int estimate)
    {
        if (estimate < -h*.75 || estimate > h*.75) return null;
        int radius = Math.Min(5,Math.Abs(estimate)/3);
        int best = int.MaxValue;
        Match? result = null;
        for (int y = 1; y < h-1; y++)
        {
            if (!Flat(b,w,y)) continue;
            int start = y;
            while (y < h && Flat(b,w,y)) y++;
            if (y == h || y-start < 3 || y-start > h/6 || Flat(b,w,start-1)) continue;
            for (int dy = estimate-radius; dy <= estimate+radius; dy++)
            {
                int lo = Math.Max(0,-dy), hi = Math.Min(h,h-dy);
                if (start <= lo+(hi-lo)/8 || y >= hi-(hi-lo)/8 ||
                    Flat(a,w,start+dy-1) || Flat(a,w,y+dy)) continue;
                if (dy != 0 && Flat(a,w,start) && Flat(a,w,y-1) && !Flat(a,w,start-1) && !Flat(a,w,y)) continue;
                bool ok = true;
                for (int row = start; row < y && ok; row++)
                {
                    if (!Flat(a,w,row+dy)) { ok = false; break; }
                    int i = (row*w+w/2)*4, j = i+dy*w*4;
                    for (int c = 0; c < 3; c++) if (Math.Abs(a[j+c]-b[i+c]) > 5) ok = false;
                }
                if (!ok) continue;
                int seam = (start+y)/2;
                int cost = Math.Abs(dy-estimate)*h + Math.Abs(seam-(lo+hi)/2);
                if (cost >= best) continue;
                best = cost;
                result = new Match(dy,lo,hi,seam,1);
            }
        }
        return result;
    }
}
