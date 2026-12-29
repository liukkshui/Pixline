namespace Sillshot.Core;

using System.Text;

/// <summary>便笺文本片段的文字体系分类，用于在中西文混排时统一视觉字号。</summary>
public enum NoteTextScript
{
    /// <summary>汉字、CJK 标点、全角字符及常见中文符号。</summary>
    Cjk,

    /// <summary>ASCII 可见字符与拉丁扩展字母（英文、数字、半角标点）。</summary>
    Latin,

    /// <summary>Emoji、特殊符号等其余非空白字符（保持基准字号不缩放）。</summary>
    Other,
}

/// <summary>按文字体系切分后的连续文本片段。</summary>
public readonly record struct NoteTextRun(string Text, NoteTextScript Script);

/// <summary>便笺中西文视觉字号统一的纯逻辑：脚本分段与西文缩放系数计算。</summary>
public static class NoteTextMetrics
{
    /// <summary>
    /// 目标西文综合视觉高度 / 汉字实高比例。
    /// 与 Microsoft YaHei UI 原生等大视觉比例（0.766 / 0.947 ≈ 0.809）保持一致。
    /// </summary>
    public const double TargetLatinToCjkRatio = 0.81;

    /// <summary>西文缩放下限，避免极大字面的西文字体被压得过小。</summary>
    public const double MinLatinScale = 0.65;

    /// <summary>西文缩放上限，避免极端小字面的字体（如部分藏文/手写体）过度撑爆版面。</summary>
    public const double MaxLatinScale = 2.20;

    /// <summary>
    /// 将文本按码点切分为连续的 <see cref="NoteTextRun"/>。
    /// 正确处理 Unicode 代理对（Emoji / 扩展汉字），不会拆断字符。
    /// 空白符吸附到前一段（若位于开头则并入首个非空白段；纯空白文本归为单个 Cjk 段）。
    /// </summary>
    public static IReadOnlyList<NoteTextRun> SplitRuns(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<NoteTextRun>();

        var runs = new List<NoteTextRun>();
        var current = new StringBuilder();
        var leadingWhitespace = new StringBuilder();
        NoteTextScript? currentScript = null;

        for (var i = 0; i < text.Length;)
        {
            var ch = text[i];
            int codePoint;
            int step;

            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                codePoint = char.ConvertToUtf32(ch, text[i + 1]);
                step = 2;
            }
            else
            {
                codePoint = ch;
                step = 1;
            }

            if (IsWhitespace(codePoint))
            {
                if (currentScript is not null)
                    current.Append(text, i, step);
                else
                    leadingWhitespace.Append(text, i, step);

                i += step;
                continue;
            }

            var script = Classify(codePoint);
            if (currentScript is null)
            {
                currentScript = script;
                if (leadingWhitespace.Length > 0)
                {
                    current.Append(leadingWhitespace);
                    leadingWhitespace.Clear();
                }
            }
            else if (currentScript != script)
            {
                runs.Add(new NoteTextRun(current.ToString(), currentScript.Value));
                current.Clear();
                currentScript = script;
            }

            current.Append(text, i, step);
            i += step;
        }

        if (currentScript is null)
        {
            // 全空白文本归为单个 Cjk 段
            return new[] { new NoteTextRun(leadingWhitespace.ToString(), NoteTextScript.Cjk) };
        }

        if (current.Length > 0)
            runs.Add(new NoteTextRun(current.ToString(), currentScript.Value));

        return runs;
    }

    /// <summary>
    /// 根据实测的汉字视觉高度、西文大写高度与小写 x-height 计算西文相对于基准字号的缩放系数。
    /// 差异不足 2% 时返回 1.0，避免无意义的亚像素重排。
    /// </summary>
    public static double ComputeLatinScale(double cjkVisualHeight, double latinCapHeight, double latinXHeight)
    {
        if (cjkVisualHeight <= 0 || double.IsNaN(cjkVisualHeight) || double.IsInfinity(cjkVisualHeight))
            return 1.0;

        if (latinCapHeight <= 0 || double.IsNaN(latinCapHeight) || double.IsInfinity(latinCapHeight))
            return 1.0;

        var hasValidXHeight = latinXHeight > 0 && !double.IsNaN(latinXHeight) && !double.IsInfinity(latinXHeight);
        var latinVisual = hasValidXHeight
            ? (0.65 * latinCapHeight + 0.35 * (latinXHeight * 1.38))
            : latinCapHeight;

        if (latinVisual <= 0 || double.IsNaN(latinVisual) || double.IsInfinity(latinVisual))
            return 1.0;

        var raw = (cjkVisualHeight * TargetLatinToCjkRatio) / latinVisual;
        var clamped = Math.Clamp(raw, MinLatinScale, MaxLatinScale);
        return Math.Abs(clamped - 1.0) < 0.02 ? 1.0 : Math.Round(clamped, 3);
    }

    private static bool IsWhitespace(int codePoint) =>
        codePoint <= 0xFFFF && char.IsWhiteSpace((char)codePoint);

    private static NoteTextScript Classify(int cp)
    {
        // CJK 统一表意文字及扩展区、CJK 标点、全角字符、中文常用符号（· — … ‘’ “”）
        if ((cp is >= 0x4E00 and <= 0x9FFF) ||
            (cp is >= 0x3400 and <= 0x4DBF) ||
            (cp is >= 0xF900 and <= 0xFAFF) ||
            (cp is >= 0x20000 and <= 0x2FA1F) ||
            (cp is >= 0x3000 and <= 0x303F) ||
            (cp is >= 0xFF00 and <= 0xFFEF) ||
            cp == 0x00B7 || cp == 0x2014 || cp == 0x2026 ||
            (cp is >= 0x2018 and <= 0x201D))
        {
            return NoteTextScript.Cjk;
        }

        // ASCII 可见字符与拉丁扩展字母
        if ((cp is >= 0x0021 and <= 0x007E) ||
            (cp is >= 0x00C0 and <= 0x024F))
        {
            return NoteTextScript.Latin;
        }

        return NoteTextScript.Other;
    }
}
