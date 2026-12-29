using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Core;
using Xunit;

public class BitmapRegionTests
{
    [Fact] public void OffsetCropIsIndependentAndPreservesFormatAndDpi()
    {
        foreach (var format in new[]{PixelFormats.Bgr32,PixelFormats.Bgra32,PixelFormats.Pbgra32,PixelFormats.Bgr24})
        {
            var source = new WriteableBitmap(113,93,120,144,format,null);
            int stride = 113*format.BitsPerPixel/8;
            var bytes = new byte[stride*93];
            new Random(42).NextBytes(bytes);
            var all = new Int32Rect(0,0,113,93);
            source.WritePixels(all,bytes,stride,0);
            var rect = new Int32Rect(82,72,31,21);
            var copy = BitmapRegion.Copy(source,rect);
            int croppedStride = 31*format.BitsPerPixel/8;
            var expected = new byte[21*croppedStride];
            source.CopyPixels(rect,expected,croppedStride,0);
            Array.Clear(bytes);
            source.WritePixels(all,bytes,stride,0);
            var actual = new byte[expected.Length];
            copy.CopyPixels(actual,croppedStride,0);
            Assert.True(copy.IsFrozen && copy.Format == format);
            Assert.Equal(source.DpiX,copy.DpiX);
            Assert.Equal(source.DpiY,copy.DpiY);
            Assert.True(actual.AsSpan().SequenceEqual(expected));
        }
    }

    [Fact] public void RejectsOutOfBoundsBeforeAllocating()
    {
        var src = new WriteableBitmap(20,10,96,96,PixelFormats.Bgr32,null);
        Assert.Throws<ArgumentOutOfRangeException>(()=>BitmapRegion.Copy(src,new Int32Rect(1,0,20,10)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>BitmapRegion.Copy(src,Int32Rect.Empty));
    }
}
