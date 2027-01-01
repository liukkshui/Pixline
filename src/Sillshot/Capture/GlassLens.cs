using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;

namespace Sillshot.Capture;

// All rays sample the same cursor patch. The desktop under the floating
// card never enters the lens, including its outermost reflective band.
//
// 分层架构：
// 1. 共享不可变光学映射层（GlassLensMap + GlassLensMapCache）：仅保存几何、折射射线与只读 LUT；
// 2. 每会话独立运行时渲染层（本类）：独占 WriteableBitmap 与光标局部采样缓冲 _patch，
//    直接写入 WriteableBitmap.BackBuffer 以消除整帧中转数组分配与额外拷贝，释放时清零敏感截图像素。
internal sealed class GlassLens : IDisposable
{
    private readonly GlassLensMap _map;
    private readonly int[] _patch;
    private bool _disposed;

    public WriteableBitmap Surface { get; }
    public GlassLensMapKey MapKey => _map.Key;
    public double Scale => _map.Scale;
    // Read before refraction, crosshair, caption or dimming.
    public int CenterRgb => _disposed ? 0 : (_patch[_map.CenterPatchIndex] & 0xFFFFFF);
    public bool DarkCaption { get; private set; } = true;

    public GlassLens(double scale)
        : this(scale, GlassLensMapCache.Default)
    {
    }

    internal GlassLens(double scale, GlassLensMapCache cache)
        : this(cache.GetOrCreate(scale))
    {
    }

    internal GlassLens(GlassLensMap map)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _patch = new int[map.Side * map.Side];
        Surface = new WriteableBitmap(map.WidthPx, map.HeightPx, 96, 96, PixelFormats.Bgr32, null);
    }

    public unsafe void Update(BitmapSource source, int x, int y)
    {
        if (_disposed) return;

        int radius = _map.Radius;
        int side = _map.Side;
        int l = Math.Max(0, x - radius);
        int top = Math.Max(0, y - radius);
        int w = Math.Min(source.PixelWidth, x + radius + 1) - l;
        int h = Math.Min(source.PixelHeight, y + radius + 1) - top;
        if (w <= 0 || h <= 0) return;

        int dx = l - x + radius;
        int dy = top - y + radius;
        int startIndex = dy * side + dx;

        // 直接使用固定指针重载 CopyPixels，避免托管数组封送与临时对象分配。
        fixed (int* patchPtr = _patch)
        {
            int remainingBytes = (_patch.Length - startIndex) * sizeof(int);
            source.CopyPixels(
                new Int32Rect(l, top, w, h),
                (IntPtr)(patchPtr + startIndex),
                remainingBytes,
                side * sizeof(int));
        }

        // Do not sample another monitor or leave stale pixels at corners.
        if (w < side || h < side)
        {
            GlassLensMap.ClampPatchBorders(_patch, side, dx, dy, w, h);
        }

        bool darkCaption = DarkCaption;
        Surface.Lock();
        try
        {
            int strideBytes = Surface.BackBufferStride;
            int strideInts = strideBytes >> 2;
            var destination = new Span<int>((void*)Surface.BackBuffer, strideInts * _map.HeightPx);
            _map.Render(_patch, destination, strideInts, ref darkCaption);
            Surface.AddDirtyRect(new Int32Rect(0, 0, _map.WidthPx, _map.HeightPx));
        }
        finally
        {
            Surface.Unlock();
        }
        DarkCaption = darkCaption;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 擦除会话私有的用户截图像素缓冲，确保会话结束后不残留用户画面数据。
        Array.Clear(_patch);
    }
}
