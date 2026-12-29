using System.Drawing;
using System.Windows.Media.Imaging;
using Media = System.Windows.Media;
using System.IO;
using System.Text;

namespace Sillshot.Interop;

/// <summary>托盘用黑白晾衣绳。桌面图标使用独立的白底风景图。</summary>
public static class IconFactory
{
    internal static bool UseLightInk()
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme", 1) is 0;
        }
        catch { return false; }
    }

    public static Icon CreateTrayIcon() => CreateIcon(16, 20, 24, 32, 40, 48);

    /// <summary>生成多尺寸 Icon 对象（托盘/运行时用）。</summary>
    public static Icon CreateIcon(params int[] sizes)
    {
        var target = sizes is { Length: > 0 } ? sizes : new[] { 16, 32 };
        using var ms = new MemoryStream(BuildIco(target));
        return new Icon(ms);
    }

    /// <summary>按 ICO 容器格式拼出完整字节：头 + 每个尺寸的目录项 + PNG 数据。</summary>
    private static byte[] BuildIco(IReadOnlyList<int> sizes)
    {
        var pngs = new List<byte[]>(sizes.Count);
        var light = UseLightInk();
        foreach (var size in sizes)
            pngs.Add(Render(size,light));

        var headerSize = 6 + 16 * sizes.Count;
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((ushort)0);            // 保留
            writer.Write((ushort)1);            // 类型：图标
            writer.Write((ushort)sizes.Count);  // 图像数

            var offset = headerSize;
            for (var i = 0; i < sizes.Count; i++)
            {
                WriteDirEntry(writer, sizes[i], pngs[i].Length, offset);
                offset += pngs[i].Length;
            }

            foreach (var png in pngs) writer.Write(png);
        }

        return ms.ToArray();
    }

    /// <summary>在给定边长上绘制整枚图标。所有坐标按 32×32 设计，再等比缩放。</summary>
    internal static byte[] Render(int size, bool light)
    {
        var visual = new Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var scale = size / 100d;
            dc.PushTransform(new Media.ScaleTransform(scale, scale));
            dc.PushTransform(new Media.TranslateTransform(0,20));
            dc.DrawGeometry(light ? Media.Brushes.White : Media.Brushes.Black, null,
                size <= 24 ? BrandMark.Small : BrandMark.Symbol);
            dc.Pop();
            dc.Pop();
        }
        var pixels = new RenderTargetBitmap(size,size,96,96,Media.PixelFormats.Pbgra32);
        pixels.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(pixels));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void WriteDirEntry(BinaryWriter writer, int size, int byteCount, int offset)
    {
        // ICO 里 256 宽高要写成 0；其余直接写像素数。
        writer.Write((byte)(size >= 256 ? 0 : size));   // 宽
        writer.Write((byte)(size >= 256 ? 0 : size));   // 高
        writer.Write((byte)0);                          // 调色板数
        writer.Write((byte)0);                          // 保留
        writer.Write((ushort)1);                        // 颜色平面
        writer.Write((ushort)32);                       // 位深
        writer.Write(byteCount);
        writer.Write(offset);
    }
}
