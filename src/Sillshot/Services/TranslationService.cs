namespace Sillshot.Services;

using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

/// <summary>
/// 截图文本翻译（v1.2.1）。
///
/// 后端选型：**Google translate 免费端点**（translate.googleapis.com 单向
/// translate_a/single），无需 API key、无需注册，桌面工具的事实标准做法。
/// 失败（断网 / 被墙 / 限流）时自动降级到 **MyMemory** 免费端点；
/// 两者都失败时返回 null，调用方在状态栏提示「翻译失败」——绝不抛异常打断编辑。
///
/// 语言方向：源语言自动检测（OCR 结果通常中英混合，自动检测比固定 zh→en 更合理），
/// 目标语言 = 中文 OCR 结果译英、其余译中（用户场景：中文截图看英文资料、
/// 英文截图看中文说明，双向都要覆盖）。
/// 检测规则（<see cref="LooksMostlyChinese"/>）：CJK 字符占比 &gt; 30% 判为中文文本。
/// </summary>
public static class TranslationService
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>服务可用性。HttpClient 构造不会失败，恒 true；保留入口供未来离线降级判断。</summary>
    public static bool IsAvailable => true;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        c.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("Sillshot", "1.2"));
        return c;
    }

    /// <summary>
    /// 翻译一段文本。源语言自动检测，中文 → 英文、其它 → 中文。
    /// 失败返回 null（不抛异常）。
    /// </summary>
    public static async Task<string?> TranslateAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var trimmed = text.Trim();
        if (trimmed.Length > 4500) trimmed = trimmed[..4500];   // 免费端点的长度保护

        var target = LooksMostlyChinese(trimmed) ? "en" : "zh-CN";

        // 主通道失败 → 备用通道；都失败才返回 null。
        var viaGoogle = await TryGoogleAsync(trimmed, target).ConfigureAwait(false);
        if (viaGoogle is not null) return viaGoogle;

        return await TryMyMemoryAsync(trimmed, target).ConfigureAwait(false);
    }

    /// <summary>Google translate_a/single 免费端点：返回 JSON 数组，译文在 [0][0][0]。</summary>
    private static async Task<string?> TryGoogleAsync(string text, string target)
    {
        try
        {
            var url = "https://translate.googleapis.com/translate_a/single" +
                      "?client=gtx&sl=auto&tl=" + Uri.EscapeDataString(target) +
                      "&dt=t&q=" + Uri.EscapeDataString(text);

            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.ValueKind.Equals(JsonValueKind.Array)
                || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            // dt=t 的响应是若干 [translated, original, ...] 段，长文本会被切开，全部拼回。
            var sb = new StringBuilder();
            foreach (var seg in doc.RootElement[0].EnumerateArray())
            {
                if (seg.ValueKind.Equals(JsonValueKind.Array)
                    && seg.GetArrayLength() > 0
                    && seg[0].ValueKind.Equals(JsonValueKind.String))
                {
                    sb.Append(seg[0].GetString());
                }
            }

            var result = sb.ToString();
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>MyMemory 免费端点兜底：GET api/v1/get?q=..&langpair=auto|tl，译文在 responseData.translatedText。</summary>
    private static async Task<string?> TryMyMemoryAsync(string text, string target)
    {
        try
        {
            var url = "https://api.mymemory.translated.net/get" +
                      "?q=" + Uri.EscapeDataString(text) +
                      "&langpair=auto|" + Uri.EscapeDataString(target);

            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("responseData", out var rd)
                || !rd.TryGetProperty("translatedText", out var tt)
                || tt.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var result = tt.GetString();
            if (string.IsNullOrWhiteSpace(result)) return null;

            // MyMemory 对超出配额/非法语言对会返回 "MYMEMORY WARNING:" 开头的错误文本，
            // 把它当失败处理而不是把错误串展示给用户。
            if (result.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase)) return null;

            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 中文判定：CJK 统一表意文字（含扩展 A 区）占比 &gt; 30%。
    /// 中英混排的截图（说明文字 + 代码标识符）正确判为中文；
    /// 纯英文/数字/代码判为非中文。
    /// </summary>
    public static bool LooksMostlyChinese(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var cjk = 0;
        var total = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            total++;
            if ((ch >= 0x4E00 && ch <= 0x9FFF)      // CJK 统一表意文字
                || (ch >= 0x3400 && ch <= 0x4DBF))  // 扩展 A 区
            {
                cjk++;
            }
        }

        if (total == 0) return false;
        return cjk * 10 >= total * 3;   // ≥30%
    }
}
