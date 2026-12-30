using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sillshot.Capture;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Screens;

namespace Sillshot.Line;

/// <summary>
/// 采样条子即将占据的绳带背景（仅在晾衣绳展开前且 auto 模式下抓一次窄带，绝不抓全屏大 Bitmap）。
/// 结合 16 区域 Rec.709 感知亮度、中位数、极亮/极暗异常降权、局部复杂度与滞回阈值判断色调。
/// </summary>
internal static class LightnessProbe
{
    public static LineTone ProbeTone(ScreenGeometry geometry, LineTone? previousTone = null)
    {
        try
        {
            var scale = geometry.Scale > 0 ? geometry.Scale : 1.0;

            // 只采集绳子与夹子所在的窄带（28 DIP 高），避开最边缘停靠栏/滚动条。
            var bandTopPx = geometry.Top + (int)Math.Round((RopeVisual.EdgeY - 4) * scale);
            var bandHeightPx = Math.Max(12, (int)Math.Round(28 * scale));
            var insetPx = (int)Math.Round(geometry.Width * 0.08);
            var widthPx = Math.Max(48, geometry.Width - insetPx * 2);

            var frame = ScreenCapture.CaptureRegion(
                geometry.Left + insetPx, bandTopPx, widthPx, bandHeightPx);

            var bgra = frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            var stride = bgra.PixelWidth * 4;
            var buffer = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(buffer, stride, 0);

            var prevKey = previousTone switch
            {
                LineTone.Light => "light",
                LineTone.Dark => "dark",
                LineTone.Grey => "grey",
                _ => null,
            };

            var decision = SurfaceContrast.AnalyzeRopeBackground(
                buffer, stride, bgra.PixelWidth, bgra.PixelHeight, prevKey, regions: 16);

            var tone = decision.Tone switch
            {
                "light" => LineTone.Light,
                "grey" => LineTone.Grey,
                _ => LineTone.Dark,
            };

            Log.Debug($"绳带多区采样 mean={decision.WeightedLuminance:0.###} med={decision.MedianLuminance:0.###} " +
                      $"spread={decision.RegionSpread:0.###} contrast={decision.AverageLocalContrast:0.###} " +
                      $"complex={decision.IsComplexMixed} -> {tone}");
            return tone;
        }
        catch (Exception ex)
        {
            var fallback = previousTone ?? LineTone.Dark;
            Log.Error($"桌面亮度采样失败，沿用默认/上次色调 {fallback}", ex);
            return fallback;
        }
    }

    /// <summary>兼容旧调用点：返回 true 表示背景偏深、该用银白绳。</summary>
    public static bool PreferLightForeground(ScreenGeometry geometry) =>
        ProbeTone(geometry, null) == LineTone.Light;
}
