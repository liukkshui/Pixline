using System.Windows;
using System.Windows.Media.Imaging;

namespace Sillshot.Core;

/// <summary>Materialize the selected pixels, without retaining the source bitmap chain.</summary>
public static class BitmapRegion
{
    public static BitmapSource Copy(BitmapSource source, Int32Rect area)
    {
        if (area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0 ||
            area.Width > source.PixelWidth-area.X || area.Height > source.PixelHeight-area.Y)
            throw new ArgumentOutOfRangeException(nameof(area));
        var result = new WriteableBitmap(area.Width,area.Height,source.DpiX,source.DpiY,source.Format,source.Palette);
        result.Lock();
        try
        {
            int stride = result.BackBufferStride;
            source.CopyPixels(area,result.BackBuffer,checked(stride*area.Height),stride);
            result.AddDirtyRect(new Int32Rect(0,0,area.Width,area.Height));
        }
        finally { result.Unlock(); }
        result.Freeze();
        return result;
    }
}
