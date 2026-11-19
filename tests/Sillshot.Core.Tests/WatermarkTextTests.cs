namespace Sillshot.Core.Tests;

using Xunit;

/// <summary>
/// 水印文字归一化（v0.6.1）。用户可自定义水印文本后，
/// 「输入什么会被画出来」必须有确定行为，否则会出现
/// 「我明明写了换行，结果水印糊成一团」这类难解释的问题。
/// </summary>
public class WatermarkTextTests
{
    private const string Fallback = "仅供内部使用";

    [Fact]
    public void PlainTextIsKeptAsIs()
    {
        Assert.Equal("某某公司内部资料",
            WatermarkGeometry.NormalizeText("某某公司内部资料", Fallback));
    }

    [Fact]
    public void LeadingAndTrailingWhitespaceIsTrimmed()
    {
        Assert.Equal("机密",
            WatermarkGeometry.NormalizeText("  机密  ", Fallback));
    }

    [Fact]
    public void NewlinesBecomeSingleSpaces()
    {
        // 平铺水印是单行文字：换行会被 FormattedText 画成多行、撑歪落点
        Assert.Equal("A B C",
            WatermarkGeometry.NormalizeText("A\nB\r\nC", Fallback));
    }

    [Fact]
    public void TabsBecomeSpaces()
    {
        Assert.Equal("A B",
            WatermarkGeometry.NormalizeText("A\tB", Fallback));
    }

    [Fact]
    public void ConsecutiveSpacesCollapseToOne()
    {
        Assert.Equal("A B",
            WatermarkGeometry.NormalizeText("A     B", Fallback));
    }

    [Fact]
    public void EmptyOrWhitespaceFallsBack()
    {
        Assert.Equal(Fallback, WatermarkGeometry.NormalizeText("", Fallback));
        Assert.Equal(Fallback, WatermarkGeometry.NormalizeText("   ", Fallback));
        Assert.Equal(Fallback, WatermarkGeometry.NormalizeText(null, Fallback));
        Assert.Equal(Fallback, WatermarkGeometry.NormalizeText("\n\t ", Fallback));
    }

    [Fact]
    public void TooLongTextIsTruncatedByCharactersNotBytes()
    {
        // 中文按字符计，不该被当成两倍长度
        var raw = new string('密', WatermarkGeometry.MaxTextLength + 20);
        var got = WatermarkGeometry.NormalizeText(raw, Fallback);

        Assert.NotNull(got);
        Assert.Equal(WatermarkGeometry.MaxTextLength, got!.Length);
    }

    [Fact]
    public void ExactlyMaxLengthIsNotTruncated()
    {
        var raw = new string('密', WatermarkGeometry.MaxTextLength);
        Assert.Equal(raw, WatermarkGeometry.NormalizeText(raw, Fallback));
    }

    [Fact]
    public void NoFallbackAndEmptyInputYieldsNull()
    {
        // null 表示「连兜底都没有」，调用方应当放弃绘制
        Assert.Null(WatermarkGeometry.NormalizeText("", null));
        Assert.Null(WatermarkGeometry.NormalizeText("   ", ""));
    }

    [Fact]
    public void CustomTextLongerThanDefaultSurvives()
    {
        // 回归保护：自定义文本不能被默认值悄悄替换掉
        const string custom = "© 2026 某某科技有限公司 内部资料";
        var got = WatermarkGeometry.NormalizeText(custom, Fallback);

        Assert.Equal(custom, got);
        Assert.NotEqual(Fallback, got);
    }
}
