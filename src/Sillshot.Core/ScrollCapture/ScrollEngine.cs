using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.ScrollCapture;

/// <summary>Single-writer stitch session. Snapshots are frozen copies; no export-time row deletion.</summary>
public sealed class ScrollEngine
{
    private readonly int _w, _h, _stride, _limit, _sample, _previewWidth;
    private readonly ScrollCanvas _canvas;
    private byte[] _preview = [];
    private byte[]? _last;
    private int[] _features = [];
    private int _offset, _dirty;
    public int Height { get; private set; }
    public int LastSeam { get; private set; } = -1;
    private sealed record Checkpoint(int Height, int Offset, int Prepend, int Start, ReadOnlyMemory<byte> Patch, byte[] Frame, int Seam, bool Shared)
    {
        public long Bytes => (long)Frame.Length + (Shared ? 0 : Patch.Length);
    }
    private readonly List<Checkpoint> _undo = new();
    public bool CanUndo => _undo.Count != 0;

    public ScrollEngine(int width, int height, int limit = ScrollGeometry.MaxHardHeight)
    {
        _limit = ScrollGeometry.MaxCanvasHeight(width,limit);
        if (width < 8 || height < 16 || height > _limit) throw new ArgumentOutOfRangeException(nameof(height));
        _w = width; _h = height; _stride = checked(width*4);
        _canvas = new ScrollCanvas(_stride);
        _sample = Math.Max(1,(width+239)/240);
        _previewWidth = (width+_sample-1)/_sample;
    }

    // Permit a blinking caret, but never advance the anchor on a near-duplicate.
    public static bool IsStill(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length || a.Length % 4 != 0) return false;
        int budget = Math.Min(96, a.Length / 8000);
        // Compare unchanged blocks with the runtime's vectorized path. A caret
        // near the bottom should not force a scalar scan of millions of pixels.
        for (int start = 0; start < a.Length; start += 8192)
        {
            int end = Math.Min(a.Length,start+8192);
            if (a[start..end].SequenceEqual(b[start..end])) continue;
            for (int i = start; i < end; i += 4)
                if ((a[i] != b[i] || a[i+1] != b[i+1] || a[i+2] != b[i+2]) && --budget < 0) return false;
        }
        return true;
    }

    // Used by the automatic capture loop only when exact settling times out.
    // A moving pane must still be checked for displacement by Append.
    public bool HasStableAnchors(byte[] a, byte[] b)
    {
        if (a.Length != _stride*_h || b.Length != a.Length) return false;
        var oldKeys = ScrollAlignment.Describe(a,_w,_h);
        var newKeys = ScrollAlignment.Describe(b,_w,_h);
        // A fixed sidebar alone is not proof that the document stopped moving.
        if (ScrollAlignment.Find(a,b,oldKeys,newKeys,_w,_h) != null) return false;
        if (ScrollAlignment.Stationary(oldKeys,newKeys,_h)) return true;
        return ScrollMotion.Layout(a,b,_w,_h) == 0 || ScrollMotion.Estimate(a,b,_w,_h) == 0 ||
            ScrollAlignment.GridGap(a,b,_w,_h,0) != null;
    }

    // Small transient regions (hover controls, scrollbar fading, typing caret) do
    // not invalidate an accepted offset. Only consulted after alignment failed.
    private bool LocalRepaint(byte[] a, byte[] b)
    {
        int count = 0, minY = _h, maxY = -1;
        for (int y = 0; y < _h; y += 2)
        for (int x = 0; x < _w; x += 2)
        {
            int i = (y*_w+x)*4;
            if (Math.Abs(a[i]-b[i]) <= 8 && Math.Abs(a[i+1]-b[i+1]) <= 8 && Math.Abs(a[i+2]-b[i+2]) <= 8) continue;
            if (x >= _w-Math.Min(14,_w/40)) continue;
            minY = Math.Min(minY,y); maxY = y;
            if (++count > _w*_h/200 || maxY-minY > _h/6) return false;
        }
        return true;
    }

    public StitchResult Append(byte[] frame, int direction = 0, int? estimatedDy = null) =>
        AppendCore(frame,direction,estimatedDy,false);

    // The capture runner never mutates submitted buffers. Public Append still
    // isolates callers that reuse their input array.
    public StitchResult AppendOwned(byte[] frame,int direction = 0,int? estimatedDy = null) =>
        AppendCore(frame,direction,estimatedDy,true);

    private StitchResult AppendCore(byte[] frame,int direction,int? estimatedDy,bool owned)
    {
        if (frame.Length != _stride*_h) throw new ArgumentException("帧尺寸不一致",nameof(frame));
        if (_last != null && IsStill(frame,_last)) return new(StitchStatus.Ok,0,_h,Height);
        var keys = ScrollAlignment.Describe(frame,_w,_h);
        if (_last == null)
        {
            _canvas.Extend(0,_h); _canvas.Write(0,frame); _last = owned ? frame : frame.ToArray(); _features = keys; Height = _h;
            return new(StitchStatus.FirstFrame,0,_h,Height);
        }
        var match = ScrollAlignment.Find(_last,frame,_features,keys,_w,_h);
        // A stale provider can disagree with a valid visual match. Require a
        // second visual cue before overriding a nonzero native displacement.
        if (match is { } visual && estimatedDy is int native && native != 0 &&
            Math.Abs((long)visual.Dy-native) > Math.Max(5,Math.Abs(visual.Dy)/10) &&
            ScrollMotion.Layout(_last,frame,_w,_h) != visual.Dy &&
            ScrollMotion.Estimate(_last,frame,_w,_h) != visual.Dy)
            return new(StitchStatus.NoOverlap,0,0,Height);
        if (match == null)
        {
            int? layout = ScrollMotion.Layout(_last,frame,_w,_h);
            int? motion = ScrollMotion.Estimate(_last,frame,_w,_h);
            int? candidate = estimatedDy ?? layout ?? motion;
            if (candidate == null && ScrollAlignment.GridGap(_last,frame,_w,_h,0) != null)
                return new(StitchStatus.Ok,0,_h,Height);
            if (candidate is int dy)
            {
                if (layout.HasValue && motion.HasValue && layout != motion)
                    return new(StitchStatus.NoOverlap,0,0,Height);
                match = ScrollAlignment.GridGap(_last,frame,_w,_h,dy);
                if (match == null && motion is int md && md != 0 && Math.Abs((long)md-dy) <= 3)
                    match = ScrollMotion.Seam(_last,frame,_w,_h,md);
                if (match is { } gap && ((layout.HasValue && gap.Dy != layout) ||
                    (motion.HasValue && gap.Dy != motion))) match = null;
                if (match is { Dy: 0 } || (dy == 0 && motion == 0))
                    return new(StitchStatus.Ok,0,_h,Height);
                if (match == null && dy != 0) return new(StitchStatus.NoOverlap,0,0,Height);
            }
        }
        if (match is not { } m)
            return LocalRepaint(frame,_last) || ScrollAlignment.Stationary(_features,keys,_h) ? new(StitchStatus.Ok,0,_h,Height) : new(StitchStatus.NoOverlap,0,0,Height);
        if (direction != 0 && Math.Sign(m.Dy) != direction)
            return new(StitchStatus.NoOverlap,0,0,Height);
        return Commit(frame,keys,m,owned);
    }

    public byte[] ReferenceFrame() => _last?.ToArray() ?? throw new InvalidOperationException();

    public StitchResult AppendConfirmed(byte[] frame,int dy)
    {
        if (_last == null || frame.Length != _stride*_h || dy == 0 || dy <= -_h || dy >= _h)
            throw new ArgumentException("手动对齐需要有效的重叠区域");
        int lo = Math.Max(0,-dy), hi = Math.Min(_h,_h-dy);
        return Commit(frame,ScrollAlignment.Describe(frame,_w,_h),
            new ScrollAlignment.Match(dy,lo,hi,(lo+hi)/2,1));
    }

    private StitchResult Commit(byte[] frame,int[] keys,ScrollAlignment.Match m,bool owned = false)
    {
        int top = _offset+m.Dy, prepend = Math.Max(0,-top);
        int newHeight = Math.Max(Height,top+_h)+prepend;
        if (newHeight > _limit) return new(StitchStatus.HeightLimit,0,0,Height);
        if (newHeight > Height)
        {
            // Replace the old fading edge, not just the newly exposed rows.
            int cut = top+m.Seam;
            int start = prepend > 0 ? 0 : cut, end = prepend > 0 ? cut : Height;
            // Most straight scrolls replace pixels already held by the immutable
            // reference frame. After a reversal or animation the canvas can differ:
            // compare the full range before sharing, otherwise save actual pixels.
            var reference = _last!;
            int source = start-_offset, rows = end-start;
            bool shared = source >= 0 && source+rows <= _h &&
                _canvas.Matches(start,reference.AsSpan(source*_stride,rows*_stride));
            ReadOnlyMemory<byte> patch = shared
                ? reference.AsMemory(source*_stride,rows*_stride)
                : _canvas.Save(start,rows);
            _canvas.Extend(prepend,newHeight);
            _undo.Add(new(Height,_offset,prepend,start,patch,reference,LastSeam,shared));
            while (_undo.Count > 1 && (_undo.Count > 6 || _undo.Sum(c => c.Bytes) > 96L*1024*1024))
                _undo.RemoveAt(0);
            if (prepend > 0) _canvas.Write(0,frame.AsSpan(0,m.Seam*_stride));
            else _canvas.Write(cut,frame.AsSpan(m.Seam*_stride));
            _dirty = Math.Min(_dirty,start);
            Height = newHeight; LastSeam = cut+prepend;
        }
        _offset = top+prepend; _features = keys; _last = owned ? frame : frame.ToArray();
        return new(StitchStatus.Ok,m.Dy,m.End-m.Start,Height,false);
    }

    public bool Undo()
    {
        if (!CanUndo) return false;
        var c = _undo[^1]; _undo.RemoveAt(_undo.Count-1);
        _canvas.Restore(c.Prepend,c.Height);
        _canvas.Write(c.Start,c.Patch.Span);
        _offset = c.Offset; Height = c.Height; LastSeam = c.Seam;
        _last = c.Frame; _features = ScrollAlignment.Describe(_last,_w,_h);
        _dirty = Math.Min(_dirty,c.Start);
        return true;
    }

    public BitmapSource Snapshot(bool preview = false)
    {
        if (Height == 0) throw new InvalidOperationException("尚未采集");
        if (!preview) return _canvas.Snapshot(Height);
        int width = _previewWidth, height = (Height+_sample-1)/_sample;
        if (_preview.Length < width*height*4)
            Array.Resize(ref _preview,Math.Max(width*height*4,_preview.Length*2));
        for (int y = _dirty/_sample; y < height; y++)
        {
            var row = _canvas.Row(y*_sample);
            for (int x = 0; x < width; x++)
                row.Slice(x*_sample*4,4).CopyTo(_preview.AsSpan((y*width+x)*4,4));
        }
        _dirty = Height;
        var bitmap = BitmapSource.Create(width,height,96,96,PixelFormats.Bgr32,null,_preview,width*4);
        bitmap.Freeze();
        return bitmap;
    }
}
