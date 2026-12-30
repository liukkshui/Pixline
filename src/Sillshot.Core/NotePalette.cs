namespace Sillshot.Core;

/// <summary>单套便笺纸张配色定义（纯数据，无 WPF 依赖）。</summary>
public readonly record struct NoteColorScheme(
    string Key,
    string DisplayName,
    string BaseHex,
    string TopHex,
    string BottomHex,
    string FoldBackHex,
    string CreaseHex,
    string InkHex);

/// <summary>便笺配色模式值域。</summary>
public static class NoteColorModeValue
{
    public const string Auto = "auto";
    public const string Fixed = "fixed";

    public static string Normalize(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v == Fixed ? Fixed : Auto;
    }

    public static string Describe(string? value) => Normalize(value) switch
    {
        Fixed => "固定颜色",
        _ => "自动配色（推荐）",
    };
}

/// <summary>
/// 便笺六色莫兰迪/马卡龙纸张配色表与自动选色算法（与晾衣绳背景自动颜色完全独立）。
/// </summary>
public static class NotePalette
{
    public const string Butter = "butter";
    public const string Mist = "mist";
    public const string Mint = "mint";
    public const string Lavender = "lavender";
    public const string Sakura = "sakura";
    public const string Cloud = "cloud";

    public static IReadOnlyList<NoteColorScheme> All { get; } =
    [
        new(Butter,   "奶油黄", "#FFF4CC", "#FFF8DF", "#F7E6AD", "#E9D186", "#CBB064", "#2C2618"),
        new(Mist,     "雾霾蓝", "#DFEEFF", "#ECF5FF", "#C9E0FA", "#B0CCE9", "#87A7CC", "#1D2A3A"),
        new(Mint,     "薄荷绿", "#DEF4E7", "#ECF9F1", "#C6E8D5", "#A8D5BC", "#7EB196", "#1C3025"),
        new(Lavender, "薰衣草", "#EBE4FC", "#F3EFFE", "#DACFF4", "#C3B3E7", "#9B88C5", "#28203B"),
        new(Sakura,   "樱花粉", "#FFE4E8", "#FFF0F2", "#F7CFD6", "#E5B2BC", "#C28894", "#361E24"),
        new(Cloud,    "云朵白", "#F5F5F7", "#FFFFFF", "#E8E8EE", "#D5D6DF", "#AEAFC0", "#222328"),
    ];

    public static string NormalizeKey(string? key)
    {
        var k = (key ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var item in All)
        {
            if (string.Equals(item.Key, k, StringComparison.Ordinal))
                return item.Key;
        }
        return Butter;
    }

    public static NoteColorScheme Get(string? key)
    {
        var normalized = NormalizeKey(key);
        foreach (var item in All)
        {
            if (string.Equals(item.Key, normalized, StringComparison.Ordinal))
                return item;
        }
        return All[0];
    }

    /// <summary>
    /// 自动选色：优先避开紧邻上一张颜色，并选择最近出现次数最少的配色，保持整条绳子色彩舒朗均衡。
    /// </summary>
    public static string PickAutoColor(IReadOnlyList<string?> recentColors)
    {
        string? lastColor = null;
        for (var i = recentColors.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(recentColors[i]))
            {
                lastColor = NormalizeKey(recentColors[i]);
                break;
            }
        }

        // 仅统计最近 8 张便笺的频次，避免久远历史干扰当前视觉分布。
        var start = Math.Max(0, recentColors.Count - 8);
        var counts = new Dictionary<string, int>(All.Count, StringComparer.Ordinal);
        foreach (var item in All) counts[item.Key] = 0;
        for (var i = start; i < recentColors.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(recentColors[i])) continue;
            var key = NormalizeKey(recentColors[i]);
            counts[key]++;
        }

        var bestKey = All[0].Key;
        var bestScore = int.MaxValue;
        for (var i = 0; i < All.Count; i++)
        {
            var candidate = All[i].Key;
            var penalty = string.Equals(candidate, lastColor, StringComparison.Ordinal) ? 100 : 0;
            var score = penalty + counts[candidate] * 10 + i;
            if (score < bestScore)
            {
                bestScore = score;
                bestKey = candidate;
            }
        }

        return bestKey;
    }
}
