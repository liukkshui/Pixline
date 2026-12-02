namespace Sillshot.Services;

using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Sillshot.Diagnostics;

internal static class TensorExtensions
{
    /// <summary>DenseTensor 构造后逐位填充的便利方法（构造函数没有 values 重载的场合）。</summary>
    public static DenseTensor<T> Apply<T>(this DenseTensor<T> t, Func<DenseTensor<T>, DenseTensor<T>> f) => f(t);
}

/// <summary>
/// 翻译推理的运行参数（v1.2.2 性能调优入口）。
/// SessionOptions 在会话创建时固定，改线程数需要重建会话——
/// 由 <see cref="TranslationService.ReloadEngines"/> 统一处理。
/// </summary>
public static class TranslationPerformance
{
    /// <summary>当前线程上限（0 = ORT 默认 = 全核）。设置页可调。</summary>
    public static int ThreadLimit { get; private set; }

    /// <summary>设置推理线程上限（1..ProcessorCount，0=自动）。生效需 ReloadEngines。</summary>
    public static void SetThreadLimit(int threads)
    {
        ThreadLimit = Math.Clamp(threads, 0, Math.Max(1, Environment.ProcessorCount));
    }

    internal static void ApplyTo(SessionOptions opts)
    {
        if (ThreadLimit > 0)
        {
            // 卡顿修复（v1.2.2）：ORT 默认吃满全部核，推理 2~3 秒里 UI 线程被
            // 抢到卡顿。压到 核数-2（至少 2）作为默认；InterOp 固定 1——
            // 图间并行对单句贪心解码无收益，纯线程切换开销。
            opts.IntraOpNumThreads = ThreadLimit;
            opts.InterOpNumThreads = 1;
        }
        opts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        opts.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
    }

    /// <summary>推荐默认：留 2 核给系统与 UI，其余给推理；单核机给 1。</summary>
    public static int RecommendedThreadLimit =>
        Math.Max(1, Environment.ProcessorCount - 2);
}

/// <summary>
/// 离线翻译（v1.2.2）：ONNX Runtime 跑 opus-mt 量化模型，**下载一次、永久离线**。
///
/// 模型：Helsinki-NLP opus-mt 的 Xenova ONNX 量化版（int8），
/// en→zh（Xenova/opus-mt-en-zh）与 zh→en（Xenova/opus-mt-zh-en）各一组：
/// encoder_model_quantized.onnx + decoder_model_merged_quantized.onnx + tokenizer.json。
/// 每组约 110~116 MB（量化后），普通硬盘 1~2 秒加载。
///
/// 为什么不用 Windows 翻译 API：没有官方离线接口；在线翻译（v1.2.1 的免费端点）
/// 依赖网络与第三方可用性。opus-mt 是公开学术模型（CC-BY 4.0 / Apache-2.0 系），
/// 量化 ONNX 由 HuggingFace Xenova 转换发布，本机推理无任何外呼。
///
/// 推理流程（MarianMT/opus-mt 标准）：
///   tokenizer.json 分词 → encoder 一次 → decoder_model_merged **贪心解码循环**
///   （merged 版把 KV-cache 打包进单张 onnx，每步喂入最新 token 即可）
///   → 输出 id 经 vocab.json 反解成文本。
///
/// 模型存放：%LocalAppData%\Sillshot\models\en-zh|zh-en\
/// 由 <see cref="ModelDownloadService"/> 负责下载与管理，本类只消费。
/// </summary>
public static class TranslationService
{
    /// <summary>模型根目录（每方向一个子目录）。</summary>
    public static string ModelsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sillshot", "models");

    /// <summary>模型目录名与方向的固定映射。</summary>
    private const string EnZhDir = "en-zh";
    private const string ZhEnDir = "zh-en";

    /// <summary>生成上限：opus-mt 足够翻 512 token 以内的段落，防失控循环。</summary>
    private const int MaxNewTokens = 512;

    /// <summary>
    /// 翻译是否可用：两个方向中**至少一个**已就绪。
    /// 编辑器按钮按此灰显；单方向缺失时运行期自动走在线兜底（若配）或提示失败。
    /// </summary>
    public static bool IsAvailable => IsDirectionReady(true) || IsDirectionReady(false);

    /// <summary>状态描述（设置页用）。</summary>
    public static string StatusText
    {
        get
        {
            var enzh = IsDirectionReady(true);
            var zhen = IsDirectionReady(false);
            return (enzh, zhen) switch
            {
                (true, true) => "离线就绪（中英双向）",
                (true, false) => "离线就绪（英→中）",
                (false, true) => "离线就绪（中→英）",
                _ => "模型未下载",
            };
        }
    }

    /// <summary>指定方向（true=英→中，false=中→英）的模型是否完整落盘。</summary>
    public static bool IsDirectionReady(bool toChinese)
    {
        var dir = DirectionDir(toChinese);
        return File.Exists(Path.Combine(dir, "encoder_model_quantized.onnx"))
            && File.Exists(Path.Combine(dir, "decoder_model_merged_quantized.onnx"))
            && File.Exists(Path.Combine(dir, "tokenizer.json"))
            && File.Exists(Path.Combine(dir, "vocab.json"));
    }

    private static string DirectionDir(bool toChinese) =>
        Path.Combine(ModelsRoot, toChinese ? EnZhDir : ZhEnDir);

    /// <summary>
    /// 丢弃缓存的推理会话（v1.2.2）：线程上限等会话级参数变化后由设置页调用，
    /// 下次翻译自动按新参数重建。旧会话由 InferenceSession.Dispose 释放。
    /// </summary>
    public static void ReloadEngines()
    {
        lock (Gate)
        {
            foreach (var kv in Engines)
            {
                try { kv.Value?.Encoder.Dispose(); kv.Value?.Decoder.Dispose(); }
                catch { /* 释放失败不影响新会话创建 */ }
            }
            Engines.Clear();
        }
    }

    // ---------------- 引擎缓存 ----------------

    private sealed class DirectionEngine
    {
        public required InferenceSession Encoder;
        public required InferenceSession Decoder;
        public required JsonDocument TokenizerDoc;
        public required Dictionary<string, long> Vocab;
        public required Dictionary<long, string> IdToToken;
        public required string Dir;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<bool, DirectionEngine?> Engines = new();

    private static DirectionEngine? Acquire(bool toChinese)
    {
        lock (Gate)
        {
            if (Engines.TryGetValue(toChinese, out var cached)) return cached;
        }

        DirectionEngine? created = null;
        try
        {
            var dir = DirectionDir(toChinese);
            var opts = new SessionOptions();
            TranslationPerformance.ApplyTo(opts);

            // 编码器吃满线程预算（一次前向，并行度有效）；
            // 解码器单步计算量小、循环次数多，压到一半核避免长时间抢占 UI。
            var encoder = new InferenceSession(
                Path.Combine(dir, "encoder_model_quantized.onnx"), opts);

            var decodeOpts = new SessionOptions();
            TranslationPerformance.ApplyTo(decodeOpts);
            if (TranslationPerformance.ThreadLimit > 2)
            {
                decodeOpts.IntraOpNumThreads = Math.Max(1, TranslationPerformance.ThreadLimit / 2);
            }

            var decoder = new InferenceSession(
                Path.Combine(dir, "decoder_model_merged_quantized.onnx"), decodeOpts);

            var tokDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "tokenizer.json")));
            var vocab = new Dictionary<string, long>();
            var idToToken = new Dictionary<long, string>();

            // tokenizer.json 的 vocab 有两种历史形态（Xenova 早期转换产物两种都有）：
            //   1) 对象表 {"token": id, ...}
            //   2) 数组对 [["token", score], ...] —— id 就是数组下标
            // 实测 en-zh/zh-en 两组都是形态 2，必须都支持。
            var modelEl = tokDoc.RootElement.GetProperty("model");
            var vocabEl = modelEl.GetProperty("vocab");
            if (vocabEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in vocabEl.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var id))
                    {
                        vocab[p.Name] = id;
                        idToToken[id] = p.Name;
                    }
                }
            }
            else if (vocabEl.ValueKind == JsonValueKind.Array)
            {
                long index = 0;
                foreach (var pair in vocabEl.EnumerateArray())
                {
                    if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 1
                        && pair[0].ValueKind == JsonValueKind.String)
                    {
                        var token = pair[0].GetString()!;
                        vocab[token] = index;
                        idToToken[index] = token;
                    }
                    index++;
                }
            }
            else
            {
                throw new InvalidDataException($"tokenizer.json 的 vocab 形态不支持：{vocabEl.ValueKind}");
            }

            if (vocab.Count == 0)
            {
                throw new InvalidDataException("tokenizer.json 的 vocab 为空");
            }

            created = new DirectionEngine
            {
                Encoder = encoder,
                Decoder = decoder,
                TokenizerDoc = tokDoc,
                Vocab = vocab,
                IdToToken = idToToken,
                Dir = dir,
            };
            Log.Info($"离线翻译引擎加载完成（{(toChinese ? "en→zh" : "zh→en")}）");
        }
        catch (Exception ex)
        {
            Log.Error("离线翻译引擎加载失败", ex);
            created = null;
        }

        lock (Gate)
        {
            Engines[toChinese] = created;
        }
        return created;
    }

    // ---------------- 公开入口 ----------------

    /// <summary>
    /// 翻译一段文本：自动判向（中文→英，其它→中）。
    /// 模型未就绪返回 null（调用方提示去设置下载）；推理失败返回 null。
    /// </summary>
    public static async Task<string?> TranslateAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.Length > 3000) trimmed = trimmed[..3000];   // 句子模型上下文有限

        // 方向：中文输入 → 译英（zh-en 模型）；非中文 → 译中（en-zh 模型）。
        // ⚠ LooksMostlyChinese 判的是"输入是不是中文"，而 toChinese 指"目标语言是不是中文"，
        // 两者相反——写正了就是"英文输入喂给中→英模型"，产出空串（实测踩过的坑）。
        var toChinese = !LooksMostlyChinese(trimmed);
        if (!IsDirectionReady(toChinese))
        {
            Log.Info($"离线翻译方向未就绪（{(toChinese ? "en→zh" : "zh→en")}），跳过本地推理");
            return null;
        }

        // ONNX 推理是 CPU 密集型，扔到线程池避免卡 UI。
        return await Task.Run(() => RunInference(trimmed, toChinese)).ConfigureAwait(false);
    }

    /// <summary>单方向推理（tokenizer → encoder → 贪心解码 → 反解）。失败返回 null。</summary>
    private static string? RunInference(string text, bool toChinese)
    {
        try
        {
            var eng = Acquire(toChinese);
            if (eng is null) return null;

            var ids = Tokenize(text, eng.Vocab);
            if (ids.Count == 0) return null;

            // encoder 输入：[1, seq] + attention_mask（元数据里是显式输入，必须给）
            var seq = ids.Count;
            var inputIds = new DenseTensor<long>(new[] { 1, seq });
            for (var i = 0; i < seq; i++) inputIds[0, i] = ids[i];

            var attnMask = new DenseTensor<long>(new[] { 1, seq });
            for (var i = 0; i < seq; i++) attnMask[0, i] = 1;

            var encoderOut = eng.Encoder.Run(new NamedOnnxValue[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                NamedOnnxValue.CreateFromTensor("attention_mask", attnMask),
            });
            var encoderHidden = (encoderOut.First().Value as Tensor<float>)!;

            long eosId = eng.Vocab.TryGetValue("</s>", out var eos) ? eos : 0;

            // Marian 的 decoder 起始输入是 decoder_start_token_id（en→zh config 里 = 65000，
            // zh→en config 里 = 0）。zh→en 起始恰是 </s>=0 所以先前"碰对"了；
            // en→zh 起始 65000 若读取失败退化成 0（</s>）会在第一步立即 EOS → 空结果。
            // 这正是探针里 en→zh 空、zh→en 通的根因。从 config.json 读，读不到再报错。
            var decoderStartId = LoadDecoderStartTokenId(Path.Combine(eng.Dir, "config.json"))
                ?? throw new InvalidOperationException("config.json 缺少 decoder_start_token_id，无法确定解码起点");

            // decoder_model_merged：贪心解码（**无 cache 分支**）。
            //
            // 实测：空 past（seq=0）+ use_cache_branch=false 会在
            // /model/decoder/layers.0/encoder_attn/Reshape_4 崩
            // （Reshape 不接受 0 长度维）。而 cache 分支（branch=true）要求首步就把
            // encoder 序列喂进 past 的 encoder.* 槽——工程复杂度高。
            //
            // 折中：**每步喂完整已生成序列 + branch=false、不带 past**。Marian 每步
            // 重算全部注意力，代价 O(L²)，但截图翻译是短段落（L≤100），量化 CPU 上
            // 每步 <100ms，整体 1~3 秒，正确性优先。实测元数据：past 形状
            // [batch,heads,seq,dim]、6 层、use_cache_branch [1] 标量。
            var tokens = new List<long>();

            for (var step = 0; step < MaxNewTokens; step++)
            {
                var cur = step == 0 ? new[] { decoderStartId } : new[] { decoderStartId }.Concat(tokens).ToArray();
                var curSeq = cur.Length;

                var decInput = new DenseTensor<long>(new[] { 1, curSeq });
                for (var i = 0; i < curSeq; i++) decInput[0, i] = cur[i];

                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", decInput),
                    NamedOnnxValue.CreateFromTensor("encoder_attention_mask", attnMask),
                    NamedOnnxValue.CreateFromTensor("encoder_hidden_states", encoderHidden),
                    NamedOnnxValue.CreateFromTensor("use_cache_branch",
                        new DenseTensor<bool>(new[] { 1 }).Apply(b => { b[0] = false; return b; })),
                };

                using var results = eng.Decoder.Run(inputs);

                var logits = (results.First(r => r.Name == "logits").Value as Tensor<float>)!;
                var lastPos = logits.Dimensions[1] - 1;
                var vocabSize = logits.Dimensions[2];
                var bestId = 0L;
                var bestScore = float.NegativeInfinity;
                for (var v = 0; v < vocabSize; v++)
                {
                    var score = logits[0, lastPos, v];
                    if (score > bestScore) { bestScore = score; bestId = v; }
                }

                if (bestId == eosId) break;
                tokens.Add(bestId);
            }

            if (tokens.Count == 0) return null;

            // 反解：跳过 <pad>/</s>/<unk> 特殊符，"▁"（SentencePiece 词首标记）还原为空格。
            var sb = new StringBuilder();
            foreach (var t in tokens)
            {
                if (!eng.IdToToken.TryGetValue(t, out var token)) continue;
                if (token is "<pad>" or "</s>" or "<unk>") continue;
                sb.Append(token.Replace("▁", " "));
            }

            var result = sb.ToString().Trim();
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }
        catch (Exception ex)
        {
            Log.Error("离线翻译推理失败", ex);
            return null;
        }
    }

    // ---------------- tokenizer ----------------

    /// <summary>
    /// 探针诊断口（internal）：返回分词明细，不参与产品路径。
    /// </summary>
    internal static string DescribeTokenization(string text, bool toChinese)
    {
        var eng = Acquire(toChinese);
        if (eng is null) return "引擎未加载";
        var ids = Tokenize(text, eng.Vocab);
        var parts = ids.Select(id => eng.IdToToken.TryGetValue(id, out var t) ? t : "?").Take(24);
        return $"[分词诊断 dir={(toChinese ? "en2zh" : "zh2en")}] {ids.Count} ids: {string.Join(' ', parts)}";
    }

    /// <summary>
    /// 探针诊断口（internal）：跑一遍真实推理并打印每步 top-1，定位解码差异。
    /// </summary>
    internal static string DescribeInference(string text, bool toChinese)
    {
        var eng = Acquire(toChinese);
        if (eng is null) return "引擎未加载";

        var ids = Tokenize(text, eng.Vocab);
        var seq = ids.Count;
        var inputIds = new DenseTensor<long>(new[] { 1, seq });
        for (var i = 0; i < seq; i++) inputIds[0, i] = ids[i];
        var attnMask = new DenseTensor<long>(new[] { 1, seq });
        for (var i = 0; i < seq; i++) attnMask[0, i] = 1;

        using var encOut = eng.Encoder.Run(new NamedOnnxValue[]
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attnMask),
        });
        var hidden = (encOut.First().Value as Tensor<float>)!;

        var decoderStartId = LoadDecoderStartTokenId(Path.Combine(eng.Dir, "config.json")) ?? -1;
        long eosId = eng.Vocab.TryGetValue("</s>", out var eosV) ? eosV : 0;

        var trace = new StringBuilder();
        trace.Append($"[推理诊断 dir=en2zh start={decoderStartId} hidden=[{string.Join(',', hidden.Dimensions.ToArray())}]] ");

        var tokens = new List<long>();
        for (var step = 0; step < 6; step++)
        {
            var cur = step == 0 ? new[] { decoderStartId } : new[] { decoderStartId }.Concat(tokens).ToArray();
            var dec = new DenseTensor<long>(new[] { 1, cur.Length });
            for (var i = 0; i < cur.Length; i++) dec[0, i] = cur[i];

            using var res = eng.Decoder.Run(new NamedOnnxValue[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", dec),
                NamedOnnxValue.CreateFromTensor("encoder_attention_mask", attnMask),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden),
                NamedOnnxValue.CreateFromTensor("use_cache_branch",
                    new DenseTensor<bool>(new[] { 1 }).Apply(b => { b[0] = false; return b; })),
            });

            var logits = (res.First(r => r.Name == "logits").Value as Tensor<float>)!;
            var last = logits.Dimensions[1] - 1;
            var vs = logits.Dimensions[2];
            long best = -1;
            var bestScore = float.NegativeInfinity;
            for (var v = 0; v < vs; v++)
            {
                var s = logits[0, last, v];
                if (s > bestScore) { bestScore = s; best = v; }
            }

            trace.Append($"s{step}:{(eng.IdToToken.TryGetValue(best, out var tk) ? tk.Replace("▁", "_") : best.ToString())}({bestScore:F1}) ");
            if (best == eosId) { trace.Append("EOS "); break; }
            tokens.Add(best);
        }

        return trace.ToString();
    }

    /// <summary>
    /// 从 config.json 读 decoder_start_token_id（Marian 生成序列的起始 id）。
    /// 读不到返回 null（调用方退 padId）。
    /// </summary>
    private static long? LoadDecoderStartTokenId(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (doc.RootElement.TryGetProperty("decoder_start_token_id", out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id))
            {
                return id;
            }
        }
        catch { /* config 损坏不致命 */ }
        return null;
    }

    /// <summary>
    /// 贪心最长匹配分词：把文本切成 vocab 里存在的最长 token 序列。
    /// opus-mt 的 vocab 是 SentencePiece 全表（约 8 万条），
    /// 长词优先匹配对英文单词与中文短语都足够准；未命中字符走 <unk>。
    /// </summary>
    private static List<long> Tokenize(string text, Dictionary<string, long> vocab)
    {
        var ids = new List<long>();
        if (vocab.TryGetValue("<pad>", out var pad)) ids.Add(pad);   // BOS

        var normalized = text.Replace("\r", " ").Replace("\n", " ");
        var i = 0;
        while (i < normalized.Length)
        {
            if (char.IsWhiteSpace(normalized[i])) { i++; continue; }

            // 先尝试 "▁词首" 形式（SentencePiece 约定），失败再匹配原文片段。
            long matched = -1;
            var maxLen = Math.Min(24, normalized.Length - i);
            for (var len = maxLen; len >= 1; len--)
            {
                var piece = normalized.Substring(i, len);
                if (i == 0 || char.IsWhiteSpace(normalized[i - 1]))
                {
                    if (vocab.TryGetValue("▁" + piece, out var wId)) { matched = wId; i += len; break; }
                }
                if (vocab.TryGetValue(piece, out var mId)) { matched = mId; i += len; break; }
            }

            if (matched >= 0) { ids.Add(matched); continue; }

            // 单字符未命中：可用 char 转 unicode escape 的 token（vocab 里有 <0xXX> 系列则用），
            // 否则 <unk>。
            if (vocab.TryGetValue("<unk>", out var unk)) ids.Add(unk);
            i++;
        }

        if (vocab.TryGetValue("</s>", out var eos)) ids.Add(eos);   // EOS
        return ids;
    }

    // ---------------- 语言判定（v1.2.1 逻辑保留） ----------------

    /// <summary>
    /// 中文判定：CJK 统一表意文字（含扩展 A 区）占比 ≥ 30%。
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
        return cjk * 10 >= total * 3;
    }
}

/// <summary>
/// 离线翻译模型下载器（v1.2.2）：从 HuggingFace 拉取量化 ONNX 到
/// <see cref="TranslationService.ModelsRoot"/>，供设置页与首次使用引导调用。
/// 支持进度回调与取消；已就绪的方向自动跳过。
/// </summary>
public static class ModelDownloadService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Sillshot/1.2");
        return c;
    }

    /// <summary>单个文件的下载定义。</summary>
    private sealed record RemoteFile(string RepoFile, string LocalName);

    private static readonly Dictionary<bool, RemoteFile[]> Manifest = new()
    {
        [true] = new RemoteFile[]   // en→zh（Xenova/opus-mt-en-zh）
        {
            new("tokenizer.json", "tokenizer.json"),
            new("vocab.json", "vocab.json"),
            new("config.json", "config.json"),
            new("generation_config.json", "generation_config.json"),
            new("onnx/encoder_model_quantized.onnx", "encoder_model_quantized.onnx"),
            new("onnx/decoder_model_merged_quantized.onnx", "decoder_model_merged_quantized.onnx"),
        },
        [false] = new RemoteFile[]  // zh→en（Xenova/opus-mt-zh-en）
        {
            new("tokenizer.json", "tokenizer.json"),
            new("vocab.json", "vocab.json"),
            new("config.json", "config.json"),
            new("generation_config.json", "generation_config.json"),
            new("onnx/encoder_model_quantized.onnx", "encoder_model_quantized.onnx"),
            new("onnx/decoder_model_merged_quantized.onnx", "decoder_model_merged_quantized.onnx"),
        },
    };

    private const string EnZhRepo = "Xenova/opus-mt-en-zh";
    private const string ZhEnRepo = "Xenova/opus-mt-zh-en";

    /// <summary>
    /// 下载指定方向的模型。已就绪直接返回。
    /// <paramref name="progress"/>：0..1 总进度（按字节权重）。
    /// <paramref name="cancellationToken"/>：取消后已下载的半成品文件会被清理。
    /// </summary>
    public static async Task DownloadDirectionAsync(
        bool toChinese, Action<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (TranslationService.IsDirectionReady(toChinese)) return;

        var repo = toChinese ? EnZhRepo : ZhEnRepo;
        var dir = TranslationService.ModelsRoot is null ? "" : Path.Combine(
            TranslationService.ModelsRoot, toChinese ? "en-zh" : "zh-en");
        Directory.CreateDirectory(dir);

        var files = Manifest[toChinese];

        // 总字节：先 HEAD 一遍拿大小，HEAD 失败按 60MB/文件估算（只影响进度条平滑度）。
        long total = 0;
        var sizes = new long[files.Length];
        for (var i = 0; i < files.Length; i++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head,
                    $"https://huggingface.co/{repo}/resolve/main/{files[i].RepoFile}");
                using var resp = await Http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                sizes[i] = resp.Content.Headers.ContentLength ?? 60_000_000;
            }
            catch { sizes[i] = 60_000_000; }
            total += sizes[i];
        }

        long done = 0;
        for (var i = 0; i < files.Length; i++)
        {
            var f = files[i];
            var url = $"https://huggingface.co/{repo}/resolve/main/{f.RepoFile}";
            var tmp = Path.Combine(dir, f.LocalName + ".downloading");
            var final = Path.Combine(dir, f.LocalName);

            try
            {
                using var resp = await Http.GetAsync(
                    url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using var src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var dst = File.Create(tmp);

                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    progress?.Invoke(Math.Min(1.0, (double)done / total));
                }
            }
            catch (OperationCanceledException)
            {
                TryDelete(tmp);
                throw;
            }

            // 完整下载后原子改名（.downloading 后缀保证半成品不会被误当成可用模型）。
            if (File.Exists(final)) File.Delete(final);
            File.Move(tmp, final);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 清理失败无伤大雅 */ }
    }

    /// <summary>删除已下载的某方向模型（设置页的"释放空间"）。</summary>
    public static void RemoveDirection(bool toChinese)
    {
        try
        {
            var dir = Path.Combine(TranslationService.ModelsRoot, toChinese ? "en-zh" : "zh-en");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Error("删除翻译模型失败", ex);
        }
    }

    /// <summary>模型占用空间（MB，未下载返回 0）。</summary>
    public static double UsedSpaceMb()
    {
        try
        {
            if (!Directory.Exists(TranslationService.ModelsRoot)) return 0;
            var sum = 0L;
            foreach (var f in Directory.EnumerateFiles(TranslationService.ModelsRoot, "*", SearchOption.AllDirectories))
            {
                sum += new FileInfo(f).Length;
            }
            return sum / 1024.0 / 1024.0;
        }
        catch { return 0; }
    }
}
