// StitchVerify：把一串「视口帧」喂给真实的 Sillshot Stitcher，输出拼接结果。
// 输入文件格式：uint32 w, uint32 frameH, uint32 frameCount, 然后连续 frameCount 帧 BGRA。
// 输出文件格式：uint32 w, uint32 h, 然后 BGRA。
//
// 用法:
//   StitchVerify <in> <out>            纯算法（关闭所有增强，基准对照）
//   StitchVerify <in> <out> real       真实 app 默认配置（含固定区自动检测）
using System;
using System.IO;
using Sillshot.Core.ScrollCapture;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("用法: StitchVerify <input.bin> <output.bin> [real]");
            return 2;
        }

        var inPath = args[0];
        var outPath = args[1];
        var realMode = args.Length > 2 && args[2] == "real";

        using var fs = new FileStream(inPath, FileMode.Open, FileAccess.Read);
        using var br = new BinaryReader(fs);
        var w = br.ReadUInt32();
        var frameH = br.ReadUInt32();
        var count = br.ReadUInt32();

        var frameBytes = (int)(w * frameH * 4);
        var frames = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            frames[i] = br.ReadBytes(frameBytes);
        }

        Console.WriteLine($"读入 {count} 帧，每帧 {w}x{frameH}  模式={(realMode ? "real" : "pure")}");

        ScrollCaptureOptions options;
        if (realMode)
        {
            // 完全用 app 的默认值：IgnoreTopRatio=0.12、EnableAutoFixedRegion=true、
            // ORB / 块级兜底 全开。这是用户实际跑的那套配置。
            options = new ScrollCaptureOptions();
            Console.WriteLine($"  默认参数: IgnoreTop={options.IgnoreTopRatio:P0} " +
                              $"AutoFixedRegion={options.EnableAutoFixedRegion} " +
                              $"OrbFallback={options.EnableOrbFallback} " +
                              $"TileFallback={options.EnableTileFallback}");
        }
        else
        {
            options = new ScrollCaptureOptions
            {
                EnableAutoFixedRegion = false,
                EnableReverseScroll = false,
                EnableOrbFallback = false,
                EnableTileFallback = false,
                EnableInertialPrior = false,
                IgnoreTopRatio = 0.0,
                IgnoreBottomRatio = 0.0,
                MaxCanvasHeight = 100000,
            };
        }

        var st = new Stitcher((int)w, options);

        var okCount = 0;
        var noOverlap = 0;
        var firstFrame = 0;

        for (var i = 0; i < count; i++)
        {
            var r = st.Append(frames[i]);

            // real 模式下复刻 app 里 ScrollCaptureRunner 的固定区自动检测逻辑。
            //
            // 关键：Ok 用带 dy 的精确检测、NoOverlap 用静态差分检测 —— 与 v0.5.12 一致。
            // 并且都从 st.PreviousFrame 取旧帧（LastFrame 此时已是当前帧）。
            if (realMode && options.EnableAutoFixedRegion && st.PreviousFrame is not null)
            {
                var prev = st.PreviousFrame!;
                var dyForDetect = r.Status == StitchStatus.Ok ? r.Dy : 0;
                if (r.Status == StitchStatus.Ok || r.Status == StitchStatus.NoOverlap)
                {
                    var det = dyForDetect != 0
                        ? FixedRegionDetector.Detect(prev, frames[i], (int)w, (int)frameH, dyForDetect,
                            leftPixels: 0, rightPixels: (int)(w * 0.06))
                        : FixedRegionDetector.DetectStatic(prev, frames[i], (int)w, (int)frameH,
                            leftPixels: 0, rightPixels: (int)(w * 0.06));

                    if (det.Valid)
                    {
                        var (tr, br2) = FixedRegionDetector.ToRatios(det, (int)frameH);
                        var ch = false;
                        // 与 Runner 一致：只增不减地单向收敛 + 合理上限，避免冷启动震荡
                        // 与 Runner 一致：底部采信、顶部保守（顶部检测值普遍偏大）
                        if (tr > 0.005 && tr <= 0.20 && Math.Abs(tr - options.IgnoreTopRatio) > 0.02)
                        {
                            options.IgnoreTopRatio = tr; ch = true;
                        }
                        if (br2 > 0.005 && br2 <= 0.45 && Math.Abs(br2 - options.IgnoreBottomRatio) > 0.02)
                        {
                            options.IgnoreBottomRatio = br2; ch = true;
                        }
                        if (ch)
                        {
                            Console.WriteLine($"      固定区检测({(dyForDetect != 0 ? "dy" : "static")}): " +
                                              $"顶={options.IgnoreTopRatio:P1} 底={options.IgnoreBottomRatio:P1} " +
                                              $"(本次 {tr:P1}/{br2:P1})");
                        }
                    }
                }
            }

            switch (r.Status)
            {
                case StitchStatus.FirstFrame:
                    firstFrame++;
                    Console.WriteLine($"  帧 {i}: FirstFrame  h={st.ContentHeight}");
                    break;
                case StitchStatus.Ok:
                    okCount++;
                    Console.WriteLine($"  帧 {i}: Ok dy={r.Dy} overlap={r.OverlapRows} h={st.ContentHeight}");
                    break;
                case StitchStatus.NoOverlap:
                    noOverlap++;
                    Console.WriteLine($"  帧 {i}: NoOverlap  h={st.ContentHeight}");
                    break;
                case StitchStatus.HeightLimit:
                    Console.WriteLine($"  帧 {i}: HeightLimit h={st.ContentHeight}");
                    break;
            }
        }

        Console.WriteLine($"统计: 首帧={firstFrame} 成功={okCount} 失败={noOverlap} 最终高度={st.ContentHeight}");

        var bmp = st.ToBitmap();
        var stride = bmp.PixelWidth * 4;
        var buf = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(buf, stride, 0);

        using var os2 = new FileStream(outPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(os2);
        bw.Write((uint)bmp.PixelWidth);
        bw.Write((uint)bmp.PixelHeight);
        bw.Write(buf);
        Console.WriteLine($"已导出 {bmp.PixelWidth}x{bmp.PixelHeight} -> {outPath}");

        return 0;
    }
}
