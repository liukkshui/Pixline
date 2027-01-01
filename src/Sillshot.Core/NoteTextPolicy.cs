using System.Globalization;

namespace Sillshot.Core;

/// <summary>
/// 便笺与文字历史记录的容量、安全截断（Unicode 代理对 / Emoji / 组合字符安全）
/// 与首页/晾衣绳缩略显示裁剪策略。
/// </summary>
public static class NoteTextPolicy
{
    /// <summary>
    /// 原始文字内存安全保护上限（50 万 UTF-16 字符 ≈ 1 MB 内存）。
    /// 远高于 100,000 字正常长便笺需求，仅用于防止极端数十 MB 剪贴板文本造成内存突发膨胀。
    /// 超出该上限时必须提示用户，不得静默丢失内容。
    /// </summary>
    public const int SafetyMaxTextLength = 500_000;

    /// <summary>首页卡片缩略显示最大字符预算（仅影响卡片排版，绝不修改原始正文）。</summary>
    public const int HomeCardPreviewMaxChars = 480;

    /// <summary>首页卡片缩略显示最大行数预算。</summary>
    public const int HomeCardPreviewMaxLines = 10;

    /// <summary>晾衣绳便笺卡片排版最大字符预算（仅影响悬停小卡片，完整正文保存在 Shot.Text）。</summary>
    public const int LineNoteCardMaxChars = 900;

    /// <summary>晾衣绳便笺卡片排版最大行数预算。</summary>
    public const int LineNoteCardMaxLines = 28;

    /// <summary>
    /// 在不超过 <paramref name="maxUtf16Length"/> 的前提下安全截取字符串，
    /// 严格避免切断 Unicode 代理对（如 Emoji、CJK 扩展 B/C/D）或组合字符序列。
    /// </summary>
    public static string TruncateSafely(string text, int maxUtf16Length, out bool truncated)
    {
        if (string.IsNullOrEmpty(text) || maxUtf16Length <= 0)
        {
            truncated = !string.IsNullOrEmpty(text);
            return string.Empty;
        }

        if (text.Length <= maxUtf16Length)
        {
            truncated = false;
            return text;
        }

        truncated = true;
        int safeEnd = FindSafeBoundary(text, maxUtf16Length);
        return safeEnd <= 0 ? string.Empty : text[..safeEnd];
    }

    /// <summary>
    /// 为首页或晾衣绳小卡片生成轻量级展示文本，防止对十万字长文本全量排版导致 UI 卡顿。
    /// 不会修改原始字符串；超过显示预算时在安全字符边界截断并附加省略号。
    /// </summary>
    public static string BuildCardPreviewText(
        string? fullText,
        int maxChars = HomeCardPreviewMaxChars,
        int maxLines = HomeCardPreviewMaxLines)
    {
        if (string.IsNullOrEmpty(fullText)) return string.Empty;

        int limit = Math.Min(fullText.Length, Math.Max(16, maxChars));
        int lineCount = 1;
        int cutAt = -1;

        for (int i = 0; i < limit; i++)
        {
            if (fullText[i] == '\n')
            {
                if (lineCount >= maxLines)
                {
                    cutAt = i;
                    break;
                }
                lineCount++;
            }
        }

        if (cutAt >= 0)
        {
            int safe = FindSafeBoundary(fullText, cutAt);
            return safe <= 0 ? "…" : string.Concat(fullText.AsSpan(0, safe), "…");
        }

        if (fullText.Length <= limit)
            return fullText;

        int safeEnd = FindSafeBoundary(fullText, limit);
        return safeEnd <= 0 ? "…" : string.Concat(fullText.AsSpan(0, safeEnd), "…");
    }

    /// <summary>
    /// 快速估算首页文字卡片高度（O(1) 仅扫描前若干字符，绝不对十万字做 Split('\n')）。
    /// </summary>
    public static double EstimateHomeCardHeight(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 96;

        int scanLimit = Math.Min(text.Length, HomeCardPreviewMaxChars);
        int visualLines = 0;
        int col = 0;
        for (int i = 0; i < scanLimit; i++)
        {
            char c = text[i];
            if (c == '\r') continue;
            if (c == '\n')
            {
                visualLines += Math.Max(1, (int)Math.Ceiling(col / 18.0));
                col = 0;
                if (visualLines >= 10) break;
            }
            else
            {
                col++;
            }
        }
        if (col > 0 || visualLines == 0)
            visualLines += Math.Max(1, (int)Math.Ceiling(col / 18.0));

        return Math.Clamp(44 + visualLines * 20, 88, 220);
    }

    /// <summary>
    /// 返回完整原始文本的字符数（基于真实全文，不基于缩略文本）。
    /// </summary>
    public static int CountCharacters(string? fullText) => fullText?.Length ?? 0;

    /// <summary>
    /// 返回不切断代理对和组合字符簇的最大合法索引 (&lt;= targetIndex)。
    /// </summary>
    internal static int FindSafeBoundary(string text, int targetIndex)
    {
        if (targetIndex <= 0) return 0;
        if (targetIndex >= text.Length) return text.Length;

        int pos = 0;
        while (pos < targetIndex)
        {
            int next = pos + StringInfo.GetNextTextElementLength(text.AsSpan(pos));
            if (next > targetIndex) break;
            pos = next;
        }
        return pos;
    }
}
