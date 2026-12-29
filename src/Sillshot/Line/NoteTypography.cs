namespace Sillshot.Line;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using Sillshot.Core;

/// <summary>解析后的便笺字体与西文视觉等大缩放系数。</summary>
internal sealed record ResolvedNoteFont(
    FontFamily CjkFontFamily,
    FontFamily LatinFontFamily,
    double LatinScale);

/// <summary>
/// 便笺中西文字号统一排版工具。
/// 按字形轮廓实测汉字与西文高度，为纯西文字体/差异较大的字体计算西文补偿缩放，
/// 并统一使用 zh-CN 语言标记避免纯西文字体回退到日文字体。
/// </summary>
internal static class NoteTypography
{
    private static readonly XmlLanguage ZhCn = XmlLanguage.GetLanguage("zh-CN");
    private static readonly string[] FallbackCjkFamilies =
    {
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "SimSun",
    };

    private static readonly char[] CjkSamples = { '窗', '拍', '汉', '永', '国' };
    private static readonly char[] LatinCapSamples = { 'A', 'H', 'M', '0', '8' };
    private static readonly char[] LatinLowerSamples = { 'a', 'e', 'n', 'x' };

    private static readonly object CacheLock = new();
    private static readonly Dictionary<(string FamilyKey, FontWeight Weight, FontStyle Style), ResolvedNoteFont> Cache = new();

    /// <summary>解析并缓存指定字体族与字重/斜体组合的便笺字体配置。</summary>
    internal static ResolvedNoteFont Resolve(string preferredFamily, FontWeight weight, FontStyle style)
    {
        var normalized = string.IsNullOrWhiteSpace(preferredFamily) ? "Microsoft YaHei UI" : preferredFamily.Trim();
        var key = (normalized.ToUpperInvariant(), weight, style);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached))
                return cached;
        }

        var resolved = ResolveCore(normalized, weight, style);
        lock (CacheLock)
        {
            Cache[key] = resolved;
        }
        return resolved;
    }

    /// <summary>将文本以统一后的中西文字体与视觉字号渲染到目标 <see cref="TextBlock"/>。</summary>
    internal static void Apply(
        TextBlock target,
        string? text,
        string fontFamilyName,
        double baseFontSize,
        FontWeight weight,
        FontStyle style,
        bool enforceLineHeight = false)
    {
        var resolved = Resolve(fontFamilyName, weight, style);

        target.Language = ZhCn;
        target.FontFamily = resolved.CjkFontFamily;
        target.FontSize = baseFontSize;
        target.FontWeight = weight;
        target.FontStyle = style;

        if (enforceLineHeight)
        {
            target.LineHeight = Math.Ceiling(baseFontSize * 1.38);
            target.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }
        else
        {
            target.ClearValue(TextBlock.LineHeightProperty);
            target.ClearValue(TextBlock.LineStackingStrategyProperty);
        }

        target.Inlines.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var latinFontSize = baseFontSize * resolved.LatinScale;
        foreach (var run in NoteTextMetrics.SplitRuns(text))
        {
            if (run.Script == NoteTextScript.Latin)
            {
                target.Inlines.Add(new Run(run.Text)
                {
                    FontFamily = resolved.LatinFontFamily,
                    FontSize = latinFontSize,
                });
            }
            else
            {
                target.Inlines.Add(new Run(run.Text)
                {
                    FontFamily = resolved.CjkFontFamily,
                    FontSize = baseFontSize,
                });
            }
        }
    }

    private static ResolvedNoteFont ResolveCore(string preferred, FontWeight weight, FontStyle style)
    {
        var primaryGlyph = TryGetGlyphTypeface(preferred, weight, style);

        // 查找可用的中文回退字体
        string fallbackName = "Microsoft YaHei UI";
        GlyphTypeface? fallbackGlyph = null;
        foreach (var candidate in FallbackCjkFamilies)
        {
            var gt = TryGetGlyphTypeface(candidate, weight, style);
            if (gt is null) continue;
            var (cjkH, cjkHits) = MeasureAverageHeight(gt, CjkSamples);
            if (cjkHits >= 3 && cjkH > 0)
            {
                fallbackName = candidate;
                fallbackGlyph = gt;
                break;
            }
        }

        // 度量首选字体对中文和西文的支持情况与实际轮廓高度
        var primaryCjkHeight = 0.0;
        var primaryCjkHits = 0;
        var primaryCapHeight = 0.0;
        var primaryCapHits = 0;
        var primaryLowerHeight = 0.0;

        if (primaryGlyph is not null)
        {
            (primaryCjkHeight, primaryCjkHits) = MeasureAverageHeight(primaryGlyph, CjkSamples);
            (primaryCapHeight, primaryCapHits) = MeasureAverageHeight(primaryGlyph, LatinCapSamples);
            (primaryLowerHeight, _) = MeasureAverageHeight(primaryGlyph, LatinLowerSamples);
        }

        var supportsCjk = primaryCjkHits >= 3 && primaryCjkHeight > 0;
        var supportsLatin = primaryCapHits >= 2 && primaryCapHeight > 0;

        var cjkFamily = supportsCjk
            ? BuildFamily(preferred, fallbackName)
            : new FontFamily(fallbackName);

        var latinFamily = supportsLatin
            ? BuildFamily(preferred, fallbackName)
            : new FontFamily(fallbackName);

        var cjkHeight = supportsCjk ? primaryCjkHeight : 0.0;
        var latinCapHeight = supportsLatin ? primaryCapHeight : 0.0;
        var latinLowerHeight = supportsLatin ? primaryLowerHeight : 0.0;

        if (fallbackGlyph is not null)
        {
            if (cjkHeight <= 0)
                (cjkHeight, _) = MeasureAverageHeight(fallbackGlyph, CjkSamples);

            if (latinCapHeight <= 0)
            {
                (latinCapHeight, _) = MeasureAverageHeight(fallbackGlyph, LatinCapSamples);
                (latinLowerHeight, _) = MeasureAverageHeight(fallbackGlyph, LatinLowerSamples);
            }
        }

        var latinScale = NoteTextMetrics.ComputeLatinScale(cjkHeight, latinCapHeight, latinLowerHeight);
        return new ResolvedNoteFont(cjkFamily, latinFamily, latinScale);
    }

    private static FontFamily BuildFamily(string primary, string fallback) =>
        string.Equals(primary, fallback, StringComparison.OrdinalIgnoreCase)
            ? new FontFamily(primary)
            : new FontFamily($"{primary}, {fallback}");

    private static GlyphTypeface? TryGetGlyphTypeface(string familyName, FontWeight weight, FontStyle style)
    {
        try
        {
            var family = new FontFamily(familyName);
            var typeface = new Typeface(family, style, weight, FontStretches.Normal);
            if (typeface.TryGetGlyphTypeface(out var gt) && gt is not null)
                return gt;

            var fallback = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            if (fallback.TryGetGlyphTypeface(out gt) && gt is not null)
                return gt;
        }
        catch
        {
            // 字体名失效或未安装时交由调用方回退
        }

        return null;
    }

    private static (double AverageHeight, int HitCount) MeasureAverageHeight(GlyphTypeface glyphTypeface, char[] samples)
    {
        var sum = 0.0;
        var hits = 0;

        foreach (var ch in samples)
        {
            if (!glyphTypeface.CharacterToGlyphMap.TryGetValue(ch, out var glyphIndex))
                continue;

            var bounds = glyphTypeface.GetGlyphOutline(glyphIndex, 100.0, 100.0).Bounds;
            if (bounds.IsEmpty || bounds.Height <= 0)
                continue;

            sum += bounds.Height / 100.0;
            hits++;
        }

        return hits == 0 ? (0.0, 0) : (sum / hits, hits);
    }
}
