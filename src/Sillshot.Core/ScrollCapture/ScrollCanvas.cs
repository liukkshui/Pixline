using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.ScrollCapture;

// Fixed-size strips: extending either edge never reallocates or shifts old pixels.
internal sealed class ScrollCanvas(int stride)
{
    private readonly int _rows = Math.Clamp(1024 * 1024 / stride, 1, 128);
    private readonly List<byte[]?> _tiles = new();
    private int _head;

    /// <summary>当前画布分块已分配的总字节数估算。</summary>
    public long EstimatedBytes
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _tiles.Count; i++)
            {
                if (_tiles[i] is { } tile) total += tile.Length;
            }
            return total;
        }
    }

    public void Extend(int prepend, int height)
    {
        if (prepend < 0 || height < 0)
            throw new ArgumentOutOfRangeException(nameof(height));
        checked
        {
            long requiredPixels = (long)(stride / 4) * height;
            if (requiredPixels > ScrollGeometry.MaxCanvasPixels || height > ScrollGeometry.MaxHardHeight)
                throw new InvalidOperationException($"画布高度 {height} 超出安全容量限制");
        }

        _head -= prepend;
        int tileBytes = checked(_rows * stride);
        while (_head < 0)
        {
            _tiles.Insert(0, GC.AllocateUninitializedArray<byte>(tileBytes));
            _head += _rows;
        }
        while (_tiles.Count * _rows < _head + height)
            _tiles.Add(GC.AllocateUninitializedArray<byte>(tileBytes));
    }

    public void Restore(int prepend, int height)
    {
        _head += prepend;
        _tiles.RemoveRange(0, _head / _rows);
        _head %= _rows;
        int count = (_head + height + _rows - 1) / _rows;
        if (count < _tiles.Count)
            _tiles.RemoveRange(count, _tiles.Count - count);
    }

    public void Clear()
    {
        _tiles.Clear();
        _head = 0;
    }

    private Span<byte> Chunk(int y, int count)
    {
        int index = (_head + y) / _rows, row = (_head + y) % _rows;
        var tile = _tiles[index] ?? throw new ObjectDisposedException(nameof(ScrollCanvas));
        return tile.AsSpan(row * stride, Math.Min(count, _rows - row) * stride);
    }

    public ReadOnlySpan<byte> Row(int y) => Chunk(y, 1);

    public void Write(int y, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var piece = Chunk(y, source.Length / stride);
            source[..piece.Length].CopyTo(piece);
            source = source[piece.Length..];
            y += piece.Length / stride;
        }
    }

    public bool Matches(int y, ReadOnlySpan<byte> reference)
    {
        while (!reference.IsEmpty)
        {
            var piece = Chunk(y, reference.Length / stride);
            if (!piece.SequenceEqual(reference[..piece.Length])) return false;
            reference = reference[piece.Length..];
            y += piece.Length / stride;
        }
        return true;
    }

    public byte[] Save(int y, int rows)
    {
        int totalBytes = checked(rows * stride);
        var patch = GC.AllocateUninitializedArray<byte>(totalBytes);
        var remaining = patch.AsSpan();
        while (!remaining.IsEmpty)
        {
            var piece = Chunk(y, remaining.Length / stride);
            piece.CopyTo(remaining);
            remaining = remaining[piece.Length..];
            y += piece.Length / stride;
        }
        return patch;
    }

    /// <summary>无副作用生成冻结完整位图（保留分块数据供后续继续拼接或撤销）。</summary>
    public BitmapSource Snapshot(int height) => BuildBitmap(height, releaseTiles: false);

    /// <summary>
    /// 逐块写入目标 WriteableBitmap，在全部写入且冻结成功后才清空画布，
    /// 确保分配或写入失败时仍能重新导出。
    /// </summary>
    public BitmapSource ExportAndRelease(int height) => BuildBitmap(height, releaseTiles: true);

    private BitmapSource BuildBitmap(int height, bool releaseTiles)
    {
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        int width = stride / 4;
        long totalBytes = checked((long)stride * height);
        long totalPixels = checked((long)width * height);
        if (totalPixels > ScrollGeometry.MaxCanvasPixels || height > ScrollGeometry.MaxHardHeight || totalBytes > int.MaxValue)
            throw new OverflowException($"导出尺寸 {width}x{height} 超出安全容量限制");

        var result = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
        result.Lock();
        try
        {
            for (int y = 0; y < height;)
            {
                int tileIndex = (_head + y) / _rows;
                int row = (_head + y) % _rows;
                int count = Math.Min(_rows - row, height - y);
                var tile = _tiles[tileIndex] ?? throw new ObjectDisposedException(nameof(ScrollCanvas));
                result.WritePixels(new Int32Rect(0, y, width, count), tile, stride, row * stride);
                y += count;
            }
        }
        finally
        {
            result.Unlock();
        }
        result.Freeze();
        if (releaseTiles) Clear();
        return result;
    }
}
