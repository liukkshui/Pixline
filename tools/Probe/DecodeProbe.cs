namespace Sillshot.Probe;

using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

internal static class TensorExt2
{
    public static DenseTensor<T> Apply<T>(this DenseTensor<T> t, Func<DenseTensor<T>, DenseTensor<T>> f) => f(t);
}

/// <summary>
/// en→zh 解码步进诊断：打印前 8 步每步的 top-1 token 与分数，
/// 判断是「立即 EOS」「卡死循环」还是「生成了但反解丢了」。
/// </summary>
public static class DecodeProbe
{
    public static void Run(string modelDir)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var encoder = new InferenceSession(System.IO.Path.Combine(modelDir, "encoder_model_quantized.onnx"));
        var decoder = new InferenceSession(System.IO.Path.Combine(modelDir, "decoder_model_merged_quantized.onnx"));

        // 加载数组形态 vocab
        var json = System.IO.File.ReadAllText(System.IO.Path.Combine(modelDir, "tokenizer.json"));
        var doc = System.Text.Json.JsonDocument.Parse(json);
        var vocabEl = doc.RootElement.GetProperty("model").GetProperty("vocab");
        var idToToken = new Dictionary<long, string>();
        var vocab = new Dictionary<string, long>();
        long idx = 0;
        foreach (var pair in vocabEl.EnumerateArray())
        {
            if (pair.ValueKind == System.Text.Json.JsonValueKind.Array && pair.GetArrayLength() >= 1)
            {
                var tok = pair[0].GetString()!;
                idToToken[idx] = tok;
                vocab[tok] = idx;
            }
            idx++;
        }
        Console.WriteLine($"vocab 条目: {vocab.Count}");

        // 编码（诊断输入：英文 "Hello world"；对 zh-en 模型则用中文）
        var isZhModel = System.IO.Path.GetFileName(modelDir.TrimEnd('\\')) == "zh-en";
        var text = isZhModel ? "今天天气很好" : "Hello world, this is a test.";
        Console.WriteLine($"input text: {text}");
        // 简化分词（与产品一致的最长匹配）
        var ids = new List<long> { vocab["<pad>"] };
        var norm = text;
        var i = 0;
        while (i < norm.Length)
        {
            if (char.IsWhiteSpace(norm[i])) { i++; continue; }
            var matched = -1L;
            for (var len = Math.Min(24, norm.Length - i); len >= 1; len--)
            {
                var piece = norm.Substring(i, len);
                if (i == 0 || char.IsWhiteSpace(norm[i - 1]))
                {
                    if (vocab.TryGetValue("▁" + piece, out var w)) { matched = w; i += len; goto done; }
                }
                if (vocab.TryGetValue(piece, out var m)) { matched = m; i += len; goto done; }
            }
            i++;
        done:;
            if (matched >= 0) ids.Add(matched);
        }
        ids.Add(vocab["</s>"]);
        Console.WriteLine($"input ids: {string.Join(' ', ids)}");

        var seq = ids.Count;
        var inputIds = new DenseTensor<long>(new[] { 1, seq });
        var attn = new DenseTensor<long>(new[] { 1, seq });
        for (var k = 0; k < seq; k++) { inputIds[0, k] = ids[k]; attn[0, k] = 1; }

        using var encOut = encoder.Run(new NamedOnnxValue[]
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attn),
        });
        var hidden = (encOut.First().Value as Tensor<float>)!;
        Console.WriteLine($"encoder hidden: [{string.Join(',', hidden.Dimensions.ToArray())}]");

        long start = 65000;
        if (System.IO.File.Exists(System.IO.Path.Combine(modelDir, "config.json")))
        {
            var cfg = System.Text.Json.JsonDocument.Parse(
                System.IO.File.ReadAllText(System.IO.Path.Combine(modelDir, "config.json")));
            if (cfg.RootElement.TryGetProperty("decoder_start_token_id", out var ds))
            {
                start = ds.GetInt64();
                Console.WriteLine($"decoder_start_token_id = {start}");
            }
        }

        var tokens = new List<long>();
        for (var step = 0; step < 8; step++)
        {
            var cur = new[] { start }.Concat(tokens).ToArray();
            var dec = new DenseTensor<long>(new[] { 1, cur.Length });
            for (var k = 0; k < cur.Length; k++) dec[0, k] = cur[k];

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", dec),
                NamedOnnxValue.CreateFromTensor("encoder_attention_mask", attn),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden),
                NamedOnnxValue.CreateFromTensor("use_cache_branch",
                    new DenseTensor<bool>(new[] { 1 }).Apply(b => { b[0] = false; return b; })),
            };

            using var res = decoder.Run(inputs);
            var logits = (res.First(r => r.Name == "logits").Value as Tensor<float>)!;
            var last = logits.Dimensions[1] - 1;
            var vs = logits.Dimensions[2];

            // top-3
            var top = new (long Id, float Score)[3];
            for (var v = 0; v < vs; v++)
            {
                var s = logits[0, last, v];
                for (var t = 0; t < 3; t++)
                {
                    if (s > top[t].Score)
                    {
                        for (var t2 = 2; t2 > t; t2--) top[t2] = top[t2 - 1];
                        top[t] = (v, s);
                        break;
                    }
                }
            }

            var desc = string.Join(" | ", top.Select(t =>
                $"{t.Id}({(idToToken.TryGetValue(t.Id, out var tk) ? tk.Replace("\u2581", "_") : "?")})={t.Score:F2}"));
            Console.WriteLine($"step {step}: last={last} top: {desc}");

            if (top[0].Id == 0) { Console.WriteLine("  → EOS，停止"); break; }
            tokens.Add(top[0].Id);
        }

        Console.WriteLine($"tokens: {string.Join(' ', tokens.Select(t => idToToken.TryGetValue(t, out var x) ? x : "?"))}");
    }
}
