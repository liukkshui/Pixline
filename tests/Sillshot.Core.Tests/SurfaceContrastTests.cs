using Sillshot.Core;
using Xunit;

public class SurfaceContrastTests
{
    [Fact]
    public void BlackIsZeroAndWhiteIsOne()
    {
        Assert.Equal(0.0, SurfaceContrast.RelativeLuminance(0, 0, 0), 3);
        Assert.Equal(1.0, SurfaceContrast.RelativeLuminance(255, 255, 255), 3);
    }

    [Fact]
    public void GreenOutweighsRedAndBlue()
    {
        // Rec.709：绿通道权重最高，同样 255 亮度绿比红亮。
        var green = SurfaceContrast.RelativeLuminance(0, 255, 0);
        var red = SurfaceContrast.RelativeLuminance(255, 0, 0);
        var blue = SurfaceContrast.RelativeLuminance(0, 0, 255);
        Assert.True(green > red);
        Assert.True(red > blue);
    }

    [Fact]
    public void DarkSurfaceWantsLightForeground()
    {
        Assert.True(SurfaceContrast.UseLightForeground(0.1));
        Assert.True(SurfaceContrast.UseLightForeground(0.49));
    }

    [Fact]
    public void LightSurfaceWantsDarkForeground()
    {
        Assert.False(SurfaceContrast.UseLightForeground(0.51));
        Assert.False(SurfaceContrast.UseLightForeground(0.9));
    }

    [Fact]
    public void AverageOverUniformBufferMatchesSinglePixel()
    {
        // 4x4 全白 BGRA（每像素 4 字节，stride = 16）。
        var w = 4;
        var h = 4;
        var stride = w * 4;
        var buf = new byte[stride * h];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = 255;      // B
            buf[i + 1] = 255;  // G
            buf[i + 2] = 255;  // R
            buf[i + 3] = 255;  // A
        }

        Assert.Equal(1.0, SurfaceContrast.AverageLuminance(buf, stride, w, h), 3);
    }

    [Fact]
    public void AverageOverBlackBufferIsZero()
    {
        var buf = new byte[16 * 4];
        for (var i = 3; i < buf.Length; i += 4) buf[i] = 255;   // 只填 alpha，颜色全黑

        Assert.Equal(0.0, SurfaceContrast.AverageLuminance(buf, 16, 4, 4), 3);
    }

    [Fact]
    public void RejectsImpossibleGeometry()
    {
        Assert.Equal(0.5, SurfaceContrast.AverageLuminance(Array.Empty<byte>(), 0, 0, 10));
        Assert.Equal(0.5, SurfaceContrast.AverageLuminance(new byte[8], 4, 10, 1));   // stride 小于 width*4
    }

    [Theory]
    [InlineData("auto", LineColorModeValue.Auto)]
    [InlineData("GREY ", LineColorModeValue.Grey)]
    [InlineData(" grey", LineColorModeValue.Grey)]
    [InlineData("light", LineColorModeValue.Light)]
    [InlineData("Dark", LineColorModeValue.Dark)]
    [InlineData("", LineColorModeValue.Auto)]
    [InlineData(null, LineColorModeValue.Auto)]
    [InlineData("nonsense", LineColorModeValue.Auto)]
    public void NormalizesColorMode(string? input, string expected)
    {
        Assert.Equal(expected, LineColorModeValue.Normalize(input));
    }

    [Fact]
    public void DefaultColorModeIsAuto()
    {
        Assert.Equal(LineColorModeValue.Auto, new AppSettings().LineColorMode);
    }

    [Fact]
    public void GreyIsDescribedAsReadableOnAnyBackground()
    {
        // 中性灰这一档存在的理由就是"深浅背景都看得清"，文案里得说清楚。
        Assert.Contains("推荐", LineColorModeValue.Describe(LineColorModeValue.Grey));
    }

    private static byte[] MakeSolidBgra(int w, int h, byte r, byte g, byte b)
    {
        var stride = w * 4;
        var buf = new byte[stride * h];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
        return buf;
    }

    [Fact]
    public void AnalyzeRopeBackgroundHandlesLightDarkAndMixedComplex()
    {
        var w = 320;
        var h = 24;
        var stride = w * 4;

        var white = MakeSolidBgra(w, h, 245, 247, 250);
        Assert.Equal("dark", SurfaceContrast.AnalyzeRopeBackground(white, stride, w, h).Tone);

        var black = MakeSolidBgra(w, h, 18, 22, 30);
        Assert.Equal("light", SurfaceContrast.AnalyzeRopeBackground(black, stride, w, h).Tone);

        // 左半黑、右半白 → 深浅混合壁纸，启用 grey 双层保护。
        var mixed = new byte[stride * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * stride + x * 4;
                var v = (byte)(x < w / 2 ? 15 : 245);
                mixed[i] = mixed[i + 1] = mixed[i + 2] = v;
                mixed[i + 3] = 255;
            }
        }
        var d = SurfaceContrast.AnalyzeRopeBackground(mixed, stride, w, h);
        Assert.True(d.IsComplexMixed);
        Assert.Equal("grey", d.Tone);
    }

    [Fact]
    public void AnalyzeRopeBackgroundAppliesHysteresisInMidBand()
    {
        var w = 320;
        var h = 24;
        var stride = w * 4;
        // sRGB 186 -> 线性亮度 ≈ 0.491，正好落在 [0.44, 0.56] 滞回临界带内。
        var midGrey = MakeSolidBgra(w, h, 186, 186, 186);

        Assert.Equal("light", SurfaceContrast.AnalyzeRopeBackground(midGrey, stride, w, h, previousTone: "light").Tone);
        Assert.Equal("dark", SurfaceContrast.AnalyzeRopeBackground(midGrey, stride, w, h, previousTone: "dark").Tone);
    }
}
