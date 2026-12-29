using Sillshot.Core;
using Xunit;

namespace Sillshot.Core.Tests;

public class NoteTextMetricsTests
{
    [Fact]
    public void SplitRuns_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Empty(NoteTextMetrics.SplitRuns(null));
        Assert.Empty(NoteTextMetrics.SplitRuns(string.Empty));
    }

    [Fact]
    public void SplitRuns_PureCjk_SingleRun()
    {
        var runs = NoteTextMetrics.SplitRuns("窗拍便笺预览");
        Assert.Single(runs);
        Assert.Equal("窗拍便笺预览", runs[0].Text);
        Assert.Equal(NoteTextScript.Cjk, runs[0].Script);
    }

    [Fact]
    public void SplitRuns_PureLatin_SingleRun()
    {
        var runs = NoteTextMetrics.SplitRuns("Hello World 123!");
        Assert.Single(runs);
        Assert.Equal("Hello World 123!", runs[0].Text);
        Assert.Equal(NoteTextScript.Latin, runs[0].Script);
    }

    [Fact]
    public void SplitRuns_MixedPreviewText_WhitespaceAttachesToPreviousRun()
    {
        var runs = NoteTextMetrics.SplitRuns("窗拍 · 便笺预览  Aa");
        Assert.Equal(2, runs.Count);
        Assert.Equal(new NoteTextRun("窗拍 · 便笺预览  ", NoteTextScript.Cjk), runs[0]);
        Assert.Equal(new NoteTextRun("Aa", NoteTextScript.Latin), runs[1]);
    }

    [Fact]
    public void SplitRuns_LeadingWhitespace_MergesIntoFirstNonWhitespaceRun()
    {
        var runs = NoteTextMetrics.SplitRuns("  Hello 窗拍");
        Assert.Equal(2, runs.Count);
        Assert.Equal(new NoteTextRun("  Hello ", NoteTextScript.Latin), runs[0]);
        Assert.Equal(new NoteTextRun("窗拍", NoteTextScript.Cjk), runs[1]);
    }

    [Fact]
    public void SplitRuns_WhitespaceOnly_SingleCjkRun()
    {
        var runs = NoteTextMetrics.SplitRuns("   \t ");
        Assert.Single(runs);
        Assert.Equal(new NoteTextRun("   \t ", NoteTextScript.Cjk), runs[0]);
    }

    [Fact]
    public void SplitRuns_ChineseSymbolsAndPunctuation_StayCjk()
    {
        var runs = NoteTextMetrics.SplitRuns("你好，世界！—…‘测试’“内容”·");
        Assert.Single(runs);
        Assert.Equal(NoteTextScript.Cjk, runs[0].Script);
    }

    [Fact]
    public void SplitRuns_EmojiSurrogatePair_NotSplitAndClassifiedAsOther()
    {
        var runs = NoteTextMetrics.SplitRuns("窗拍😀Ab");
        Assert.Equal(3, runs.Count);
        Assert.Equal(new NoteTextRun("窗拍", NoteTextScript.Cjk), runs[0]);
        Assert.Equal(new NoteTextRun("😀", NoteTextScript.Other), runs[1]);
        Assert.Equal(new NoteTextRun("Ab", NoteTextScript.Latin), runs[2]);
    }

    [Fact]
    public void SplitRuns_CjkExtensionB_NotSplitAndClassifiedAsCjk()
    {
        // U+20000（𠀀）为代理对，应保持完整且归入 Cjk
        var runs = NoteTextMetrics.SplitRuns("𠀀A");
        Assert.Equal(2, runs.Count);
        Assert.Equal(new NoteTextRun("𠀀", NoteTextScript.Cjk), runs[0]);
        Assert.Equal(new NoteTextRun("A", NoteTextScript.Latin), runs[1]);
    }

    [Fact]
    public void ComputeLatinScale_MicrosoftYaHeiUI_ReturnsOne()
    {
        var scale = NoteTextMetrics.ComputeLatinScale(0.947, 0.766, 0.556);
        Assert.Equal(1.0, scale);
    }

    [Fact]
    public void ComputeLatinScale_MicrosoftHimalaya_ScalesUpSignificantly()
    {
        var scale = NoteTextMetrics.ComputeLatinScale(0.947, 0.452, 0.310);
        Assert.InRange(scale, 1.70, 1.78);
    }

    [Fact]
    public void ComputeLatinScale_MongolianBaitiConsolasSimSun_ScalesUpModerately()
    {
        var mongolian = NoteTextMetrics.ComputeLatinScale(0.947, 0.675, 0.463);
        var consolas = NoteTextMetrics.ComputeLatinScale(0.947, 0.645, 0.501);
        var simSun = NoteTextMetrics.ComputeLatinScale(0.898, 0.677, 0.449);

        Assert.InRange(mongolian, 1.12, 1.22);
        Assert.InRange(consolas, 1.10, 1.22);
        Assert.InRange(simSun, 1.08, 1.18);
    }

    [Fact]
    public void ComputeLatinScale_ExtremeValues_Clamped()
    {
        Assert.Equal(NoteTextMetrics.MaxLatinScale, NoteTextMetrics.ComputeLatinScale(1.0, 0.1, 0.05));
        Assert.Equal(NoteTextMetrics.MinLatinScale, NoteTextMetrics.ComputeLatinScale(0.5, 2.0, 1.5));
    }

    [Fact]
    public void ComputeLatinScale_ZeroOrNegativeHeights_ReturnsOne()
    {
        Assert.Equal(1.0, NoteTextMetrics.ComputeLatinScale(0, 0.7, 0.5));
        Assert.Equal(1.0, NoteTextMetrics.ComputeLatinScale(-1, 0.7, 0.5));
        Assert.Equal(1.0, NoteTextMetrics.ComputeLatinScale(0.9, 0, 0.5));
        Assert.Equal(1.0, NoteTextMetrics.ComputeLatinScale(0.9, -0.5, 0.5));
    }
}
