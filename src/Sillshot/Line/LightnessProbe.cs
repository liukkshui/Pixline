using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Line;

/// <summary>
/// 兼容入口：执行单次无闪烁窄带背景探测（内部复用零分配 RopeBackgroundSampler 与 RopeColorEngine）。
/// 常规多屏常驻场景请走共享调度器 <see cref="RopeColorScheduler"/>。
/// </summary>
internal static class LightnessProbe
{
    public static LineTone ProbeTone(ScreenGeometry geometry, LineTone? previousTone = null)
    {
        try
        {
            using var sampler = new RopeBackgroundSampler();
            if (!sampler.TrySampleStrip(geometry, RopeVisual.EdgeY, out var frame))
            {
                return previousTone ?? (RopeBackgroundSampler.IsSystemDarkTheme() ? LineTone.Light : LineTone.Dark);
            }

            var prevMode = previousTone switch
            {
                LineTone.Light => RopeVisualMode.LightOnDark,
                LineTone.Grey => RopeVisualMode.ComplexDualOutline,
                LineTone.Dark => RopeVisualMode.DarkOnLight,
                _ => RopeVisualMode.DarkOnLight,
            };

            var style = RopeColorEngine.ResolveStyle(
                frame.GlobalLuminance,
                frame.AverageLocalContrast,
                frame.NodeLuminances,
                prevMode,
                previousTone.HasValue);

            var tone = RopeVisual.ToneForStyle(style);
            Log.Debug($"绳带稀疏采样 luma={frame.GlobalLuminance:0.###} med={frame.MedianLuminance:0.###} " +
                      $"span={frame.SpatialSpan:0.###} contrast={frame.AverageLocalContrast:0.###} -> {tone}");
            return tone;
        }
        catch (Exception ex)
        {
            var fallback = previousTone ?? (RopeBackgroundSampler.IsSystemDarkTheme() ? LineTone.Light : LineTone.Dark);
            Log.Error($"桌面亮度采样失败，沿用默认/上次色调 {fallback}", ex);
            return fallback;
        }
    }

    /// <summary>兼容旧调用点：返回 true 表示背景偏深、该用银灰绳。</summary>
    public static bool PreferLightForeground(ScreenGeometry geometry) =>
        ProbeTone(geometry, null) == LineTone.Light;
}
