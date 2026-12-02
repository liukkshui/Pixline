namespace Sillshot.Probe;

using System.IO;
using Microsoft.ML.OnnxRuntime;

/// <summary>诊断：列出 decoder_model_merged 的输入输出元数据，验证推理脚本的张量命名。</summary>
public static class ModelInspector
{
    public static void Inspect(string dir)
    {
        Console.WriteLine($"== {dir} ==");
        var enc = Path.Combine(dir, "encoder_model_quantized.onnx");
        var dec = Path.Combine(dir, "decoder_model_merged_quantized.onnx");

        using (var s = new InferenceSession(enc))
        {
            Console.WriteLine("-- encoder inputs --");
            foreach (var i in s.InputMetadata) Console.WriteLine($"  {i.Key}  dims=[{string.Join(',', i.Value.Dimensions ?? Array.Empty<int>())}]");
            Console.WriteLine("-- encoder outputs --");
            foreach (var o in s.OutputMetadata) Console.WriteLine($"  {o.Key}");
        }

        using (var s = new InferenceSession(dec))
        {
            Console.WriteLine("-- decoder inputs --");
            foreach (var i in s.InputMetadata) Console.WriteLine($"  {i.Key}  dims=[{string.Join(',', i.Value.Dimensions ?? Array.Empty<int>())}]");
            Console.WriteLine("-- decoder outputs --");
            foreach (var o in s.OutputMetadata) Console.WriteLine($"  {o.Key}");
        }
    }
}
