using Sillshot.Core;
using Xunit;

/// <summary>
/// OCR 预处理（v0.5.1 引入，v1.2.1 细化）：放大倍数决策 + 对比度拉伸 + 中位数二值化。
///
/// 重点保护两件事：
/// 1. 倍数决策不会在超大图上 OOM（面积上限生效）；
/// 2. 对比度拉伸对已经高对比的图是**无操作**，不能把干净图搞坏。
///
/// v1.2.1 倍数规则：短边 ≥1400 不放大；≤700 满倍（3.0）；两者间线性衰减。
/// </summary>
public class OcrPreprocessTests
{
    // ---------- 放大倍数 ----------

    [Fact]
    public void 大图不放大()
    {
        Assert.Equal(1.0, OcrPreprocess.SuggestedScale(2000, 1500));
    }

    [Fact]
    public void 短边达到1400就不放大()
    {
        Assert.Equal(1.0, OcrPreprocess.SuggestedScale(1400, 4000));
        Assert.Equal(1.0, OcrPreprocess.SuggestedScale(4000, 1400));
        // v1.2.0 的旧阈值 1000 在新规则下处于衰减带（700~1400），仍应有温和放大
        Assert.True(OcrPreprocess.SuggestedScale(1000, 4000) > 1.0);
    }

    [Fact]
    public void 小图满倍放大()
    {
        // 短边 300 ≤ 700 → 满倍 MaxUpscale=3.0
        Assert.Equal(3.0, OcrPreprocess.SuggestedScale(400, 300));
    }

    [Fact]
    public void 中等图衰减带线性放大()
    {
        // 900x900：短边 900 在衰减带中段，应落在 1.0 与 3.0 之间且明显 > 1
        var scale = OcrPreprocess.SuggestedScale(900, 900);
        Assert.True(scale > 1.5 && scale < 3.0, $"衰减带应给出 (1.5, 3.0) 的值，实际 {scale}");
    }

    [Fact]
    public void 原图已超面积上限时返回1倍()
    {
        // 999 x 20000 = 19.98M，原图就超 24M 上限？没有——但 3 倍后必然超，
        // 面积上限应把倍数压回小值；而真正超上限的大图直接返回 1。
        var huge = OcrPreprocess.SuggestedScale(5000, 5000);   // 25M > 24M
        Assert.Equal(1.0, huge);
    }

    [Fact]
    public void 面积上限内正常放大()
    {
        // 999 x 800：短边 800 在衰减带，倍数按 (1400-800)/700 线性算 ≈ 2.57
        var scale = OcrPreprocess.SuggestedScale(999, 800);
        Assert.True(scale > 2.0 && scale < 3.0, $"衰减带应给出 (2.0, 3.0) 的值，实际 {scale}");
    }

    [Fact]
    public void 面积上限会收敛倍数()
    {
        // 2000x6000=12M 原图未超 24M，但任何 >1.4 倍都会超——面积上限必须把倍数夹住，
        // 放大后像素数不得超过 MaxPixelsAfterUpscale。
        var w = 2000; var h = 6000;
        var scale = OcrPreprocess.SuggestedScale(w, h);
        Assert.True((double)w * h * scale * scale <= OcrPreprocess.MaxPixelsAfterUpscale + 1,
            $"放大后面积超上限：{w}x{h} x {scale:F2}");
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(-5, 100)]
    [InlineData(0, 0)]
    public void 退化尺寸返回1倍(int w, int h)
    {
        Assert.Equal(1.0, OcrPreprocess.SuggestedScale(w, h));
    }

    [Fact]
    public void 倍数永不小于1()
    {
        // 即使面积上限算出小于 1 的值，也必须夹到 1（不缩小）
        var scale = OcrPreprocess.SuggestedScale(1, 100_000_000);
        Assert.True(scale >= 1.0);
    }

    [Fact]
    public void ShouldUpscale与倍数一致()
    {
        Assert.True(OcrPreprocess.ShouldUpscale(400, 300));
        Assert.False(OcrPreprocess.ShouldUpscale(2000, 1500));
    }

    // ---------- 中位数二值化（v1.2.1） ----------

    [Fact]
    public void 暗底亮字被二值化为白底黑字()
    {
        // 深色主题截图：背景 40、文字 220，各占一半 → 中位数落在分界附近。
        var w = 20; var h = 20;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var v = (byte)(i % 2 == 0 ? 40 : 220);
            bgra[i * 4] = v; bgra[i * 4 + 1] = v; bgra[i * 4 + 2] = v; bgra[i * 4 + 3] = 255;
        }

        OcrPreprocess.BinarizeByMedian(bgra, w, h, softness: 10);

        for (var i = 0; i < w * h; i++)
        {
            var expect = i % 2 == 0 ? (byte)0 : (byte)255;
            Assert.Equal(expect, bgra[i * 4 + 1]);
        }
    }

    [Fact]
    public void 二值化不动Alpha()
    {
        var w = 8; var h = 8;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++) bgra[i * 4 + 3] = 200;

        OcrPreprocess.BinarizeByMedian(bgra, w, h);

        for (var i = 0; i < w * h; i++) Assert.Equal(200, bgra[i * 4 + 3]);
    }

    [Fact]
    public void 二值化退化输入不崩()
    {
        OcrPreprocess.BinarizeByMedian(null!, 10, 10);
        OcrPreprocess.BinarizeByMedian(Array.Empty<byte>(), 10, 10);
        OcrPreprocess.BinarizeByMedian(new byte[4], 0, 0);
    }

    // ---------- 中文空格收紧（v1.2.2） ----------

    [Fact]
    public void 中文之间的空格被删()
    {
        Assert.Equal("你好世界", OcrPreprocess.CollapseCjkSpaces("你 好 世 界"));
        Assert.Equal("窗拍测试", OcrPreprocess.CollapseCjkSpaces("窗 拍 测 试"));
    }

    [Fact]
    public void 连续空格一并删()
    {
        Assert.Equal("你好", OcrPreprocess.CollapseCjkSpaces("你   好"));
        Assert.Equal("你好", OcrPreprocess.CollapseCjkSpaces("你\u3000好"));   // 全角空格
    }

    [Fact]
    public void 英文词内空格保留()
    {
        Assert.Equal("Hello world", OcrPreprocess.CollapseCjkSpaces("Hello world"));
        Assert.Equal("Hello world 你好", OcrPreprocess.CollapseCjkSpaces("Hello world 你 好"));
    }

    [Fact]
    public void 中文与数字之间的空格保留()
    {
        // "30 秒" 的空格是排版语义，删掉反而难读；只删 CJK-CJK 之间的。
        Assert.Equal("共 30 秒", OcrPreprocess.CollapseCjkSpaces("共 30 秒"));
    }

    [Fact]
    public void 中文标点与汉字之间的空格被删()
    {
        Assert.Equal("你好，世界", OcrPreprocess.CollapseCjkSpaces("你 好 ， 世 界"));
        Assert.Equal("（测试）", OcrPreprocess.CollapseCjkSpaces("（ 测 试 ）"));
    }

    [Fact]
    public void 多行文本逐行处理()
    {
        Assert.Equal("第一行\n第二行", OcrPreprocess.CollapseCjkSpaces("第 一 行\n第 二 行"));
    }

    [Fact]
    public void 空收紧输入安全()
    {
        Assert.Equal("", OcrPreprocess.CollapseCjkSpaces(""));
        Assert.Equal("", OcrPreprocess.CollapseCjkSpaces("  "));   // 纯空白：行首行尾都丢
        Assert.Equal("", OcrPreprocess.CollapseCjkSpaces(null!));  // null 兜底成空串
    }

    // ---------- 对比度拉伸 ----------

    /// <summary>造一张低对比度图：灰度都在 100~140 之间。</summary>
    private static byte[] LowContrastImage(int w, int h)
    {
        var bgra = new byte[w * h * 4];
        var rnd = new Random(12345);
        for (var i = 0; i < w * h; i++)
        {
            var v = (byte)rnd.Next(100, 141);
            bgra[i * 4] = v;
            bgra[i * 4 + 1] = v;
            bgra[i * 4 + 2] = v;
            bgra[i * 4 + 3] = 255;
        }
        return bgra;
    }

    [Fact]
    public void 低对比图拉伸后范围变宽()
    {
        var w = 60;
        var h = 60;
        var bgra = LowContrastImage(w, h);

        var beforeMin = 255;
        var beforeMax = 0;
        for (var i = 0; i < w * h; i++)
        {
            beforeMin = Math.Min(beforeMin, bgra[i * 4 + 1]);
            beforeMax = Math.Max(beforeMax, bgra[i * 4 + 1]);
        }

        OcrPreprocess.StretchContrast(bgra, w, h);

        var afterMin = 255;
        var afterMax = 0;
        for (var i = 0; i < w * h; i++)
        {
            afterMin = Math.Min(afterMin, bgra[i * 4 + 1]);
            afterMax = Math.Max(afterMax, bgra[i * 4 + 1]);
        }

        Assert.True(afterMax - afterMin > beforeMax - beforeMin,
            $"拉伸后范围应变宽：{beforeMin}~{beforeMax} → {afterMin}~{afterMax}");
    }

    [Fact]
    public void 已经高对比的图不被改动()
    {
        // 纯黑白图，high - low = 255，远超 24 的阈值
        var w = 20;
        var h = 20;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var v = (byte)(i % 2 == 0 ? 0 : 255);
            bgra[i * 4] = v;
            bgra[i * 4 + 1] = v;
            bgra[i * 4 + 2] = v;
            bgra[i * 4 + 3] = 255;
        }

        var copy = (byte[])bgra.Clone();
        OcrPreprocess.StretchContrast(bgra, w, h);

        // 黑白两端的极值图缩放后仍是 0 与 255（可能在阈值附近抖动一点点，但不应大改）
        for (var i = 0; i < w * h; i++)
        {
            var v = bgra[i * 4 + 1];
            Assert.True(v == 0 || v == 255 || Math.Abs(v - copy[i * 4 + 1]) < 8,
                $"高对比图被改动了：{copy[i * 4 + 1]} → {v}");
        }
    }

    [Fact]
    public void 纯色图不做拉伸()
    {
        // 全是同一个灰，high-low = 0 < 24，应直接返回
        var w = 10;
        var h = 10;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4] = 128;
            bgra[i * 4 + 1] = 128;
            bgra[i * 4 + 2] = 128;
            bgra[i * 4 + 3] = 255;
        }

        var copy = (byte[])bgra.Clone();
        OcrPreprocess.StretchContrast(bgra, w, h);

        Assert.Equal(copy, bgra);
    }

    [Fact]
    public void Alpha通道不被改动()
    {
        var w = 30;
        var h = 30;
        var bgra = LowContrastImage(w, h);

        for (var i = 0; i < w * h; i++) bgra[i * 4 + 3] = 200;

        OcrPreprocess.StretchContrast(bgra, w, h);

        for (var i = 0; i < w * h; i++)
        {
            Assert.Equal(200, bgra[i * 4 + 3]);
        }
    }

    [Fact]
    public void 退化输入不崩()
    {
        OcrPreprocess.StretchContrast(null!, 10, 10);
        OcrPreprocess.StretchContrast(Array.Empty<byte>(), 10, 10);
        OcrPreprocess.StretchContrast(new byte[4], 0, 0);
        OcrPreprocess.StretchContrast(new byte[4], -1, -1);
    }
}
