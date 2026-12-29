using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.ScrollCapture;

// Fixed-size strips: extending either edge never reallocates or shifts old pixels.
internal sealed class ScrollCanvas(int stride)
{
    private readonly int _rows = Math.Clamp(1024*1024/stride,1,128);
    private readonly List<byte[]> _tiles = new();
    private int _head;

    public void Extend(int prepend,int height)
    {
        _head -= prepend;
        while (_head < 0)
        {
            _tiles.Insert(0,GC.AllocateUninitializedArray<byte>(_rows*stride));
            _head += _rows;
        }
        while (_tiles.Count*_rows < _head+height)
            _tiles.Add(GC.AllocateUninitializedArray<byte>(_rows*stride));
    }

    public void Restore(int prepend,int height)
    {
        _head += prepend;
        _tiles.RemoveRange(0,_head/_rows);
        _head %= _rows;
        int count = (_head+height+_rows-1)/_rows;
        _tiles.RemoveRange(count,_tiles.Count-count);
    }

    private Span<byte> Chunk(int y,int count)
    {
        int index = (_head+y)/_rows, row = (_head+y)%_rows;
        return _tiles[index].AsSpan(row*stride,Math.Min(count,_rows-row)*stride);
    }

    public ReadOnlySpan<byte> Row(int y) => Chunk(y,1);

    public void Write(int y, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var piece = Chunk(y,source.Length/stride);
            source[..piece.Length].CopyTo(piece);
            source = source[piece.Length..];
            y += piece.Length/stride;
        }
    }

    public bool Matches(int y,ReadOnlySpan<byte> reference)
    {
        while (!reference.IsEmpty)
        {
            var piece = Chunk(y,reference.Length/stride);
            if (!piece.SequenceEqual(reference[..piece.Length])) return false;
            reference = reference[piece.Length..];
            y += piece.Length/stride;
        }
        return true;
    }

    public byte[] Save(int y,int rows)
    {
        var patch = GC.AllocateUninitializedArray<byte>(rows*stride);
        var remaining = patch.AsSpan();
        while (!remaining.IsEmpty)
        {
            var piece = Chunk(y,remaining.Length/stride);
            piece.CopyTo(remaining);
            remaining = remaining[piece.Length..];
            y += piece.Length/stride;
        }
        return patch;
    }

    public BitmapSource Snapshot(int height)
    {
        var result = new WriteableBitmap(stride/4,height,96,96,PixelFormats.Bgr32,null);
        result.Lock();
        try
        {
            for (int y = 0; y < height;)
            {
                int row = (_head+y)%_rows, count = Math.Min(_rows-row,height-y);
                result.WritePixels(new Int32Rect(0,y,stride/4,count),_tiles[(_head+y)/_rows],stride,row*stride);
                y += count;
            }
        }
        finally { result.Unlock(); }
        result.Freeze();
        return result;
    }
}
