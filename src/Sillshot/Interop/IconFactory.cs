using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;

namespace Sillshot.Interop;

/// <summary>
/// 自绘程序图标：圆角浅色底板上，一根下垂的晾衣绳挂着三件小衣物。
///
/// 同一个画法同时供三处使用：
/// - 托盘（16/32）
/// - exe 文件图标（16..256，见 tools/MakeIcon）
/// - 窗口标题栏（系统自动从 exe 图标取）
/// 所以画法必须能缩放到任何尺寸而不糊——全部用矢量绘制（路径 + 抗锯齿）。
///
/// ── v1.1：底板改浅色（用户要求），但必须够"窗拍" ──
/// 第一版把底板做成几乎纯白（FB→E7），结果 16/20px 下整枚图标淡成一块白斑：
/// 绳子与底板明度差太小、衣物的饱和度也被白底冲淡，"晾衣绳挂衣服"这个图形
/// 在最关键的托盘尺寸上根本认不出来。
///
/// 这一版的改法：
/// 1. 底板压到浅蓝灰（D8DEEF→B9C4DE），和浅色任务栏仍有明显分界，
///    但给绳子和衣物留出了足够的对比空间；
/// 2. 绳子加粗并改成近黑（2A2F3D），弧线是整枚图标的"主结构"，必须一眼可见；
/// 3. 衣物加大、加饱和，三种颜色拉开明度差（蓝/绿/橙），小尺寸下也是三个清晰色块；
/// 4. 小尺寸（≤20px）走另一套坐标：衣物顶到绳上、去掉夹子与高光，只保留可辨认轮廓。
/// </summary>
public static class IconFactory
{
    /// <summary>底板渐变：浅蓝灰，比纯白深一档，保证在浅色任务栏 / 白底资源管理器上都有分界。</summary>
    private static readonly Color PlateTop = Color.FromArgb(0xFF, 0xDE, 0xE3, 0xF2);
    private static readonly Color PlateBottom = Color.FromArgb(0xFF, 0xB8, 0xC3, 0xDD);

    /// <summary>底板描边：中性深灰蓝，给圆角一个明确的轮廓。</summary>
    private static readonly Color PlateBorder = Color.FromArgb(0x66, 0x4A, 0x54, 0x78);

    /// <summary>
    /// 绳子颜色：近黑蓝。原先深底板用浅灰绳，浅底必须反过来——
    /// 绳是整枚图标的主结构线，明度必须压到底，否则 16px 下直接消失。
    /// </summary>
    private static readonly Color RopeColor = Color.FromArgb(0xFF, 0x2A, 0x2F, 0x3D);

    /// <summary>夹子颜色：浅灰白，压在深绳上做"扣住"的读数。</summary>
    private static readonly Color ClipColor = Color.FromArgb(0xFF, 0xF4, 0xF6, 0xFC);

    /// <summary>夹子描边：深色细线，保证白夹子在浅板上也有形。</summary>
    private static readonly Color ClipOutline = Color.FromArgb(0x88, 0x2A, 0x2F, 0x3D);

    private static readonly Color[] Clothes =
    {
        Color.FromArgb(0xFF, 0x3D, 0x8B, 0xF0),   // 蓝（压深，白底上不吃色）
        Color.FromArgb(0xFF, 0x2F, 0xBF, 0x74),   // 绿
        Color.FromArgb(0xFF, 0xF2, 0x8C, 0x33),   // 橙
    };

    /// <summary>托盘用：16 + 32 两档。</summary>
    public static Icon CreateTrayIcon() => CreateIcon(new[] { 16, 32 });

    /// <summary>
    /// 生成多尺寸 .ico 并写盘。exe 图标需要 16..256 一整套，
    /// 否则资源管理器在不同视图下会拿小图硬放大，很糊。
    /// </summary>
    public static void WriteIcoFile(string path, params int[] sizes)
    {
        var target = sizes is { Length: > 0 } ? sizes : new[] { 16, 24, 32, 48, 64, 128, 256 };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, BuildIco(target));
    }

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
        foreach (var size in sizes)
        {
            using var bmp = Render(size);
            using var pngStream = new MemoryStream();
            bmp.Save(pngStream, ImageFormat.Png);
            pngs.Add(pngStream.ToArray());
        }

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
    private static Bitmap Render(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        // 小尺寸（≤20px）用"简化版"：去边距、衣物撑满、不画夹子和高光。
        // 16px 下夹子只有 1px 不到，画了只会糊成脏点，反而降低辨识度。
        var small = size <= 20;

        // 统一缩放：设计稿是 32×32，大图标按倍数放大、小图标按倍数缩小。
        var k = size / 32f;
        g.ScaleTransform(k, k);

        // 1) 圆角底板。小图不留边，让衣物尽量占满像素。
        var inset = small ? 0f : 1.5f;
        using (var plate = RoundedRect(new RectangleF(inset, inset, 32 - inset * 2, 32 - inset * 2),
                   small ? 6f : 7f))
        using (var brush = new LinearGradientBrush(
                   new RectangleF(0, 0, 32, 32), PlateTop, PlateBottom, 90f))
        {
            g.FillPath(brush, plate);

            // 描边：小图也画，但用更细的笔——它是小尺寸下唯一能勾出圆角形状的东西。
            using var borderPen = new Pen(PlateBorder, small ? 0.7f : 0.9f);
            g.DrawPath(borderPen, plate);
        }

        // 2) 绳子：从左上垂到右上的弧。这是"晾"这个动作唯一的载体，必须够粗。
        //    大图 1.9、小图 2.6（相对设计稿单位），小图更粗是为了缩到 16px 后仍剩 ~1.2px。
        using (var ropePen = new Pen(RopeColor, small ? 2.6f : 1.9f)
               {
                   StartCap = LineCap.Round,
                   EndCap = LineCap.Round,
                   LineJoin = LineJoin.Round,
               })
        {
            using var rope = new GraphicsPath();
            // 小图把弧压得更平（垂度浅），否则缩到 16px 后弧线会顶到衣物、
            // 把"绳在上、衣服垂在下"的层次压没了。
            if (small)
            {
                rope.AddBezier(
                    new PointF(4.0f, 7.0f),
                    new PointF(11f, 12.6f),
                    new PointF(21f, 12.6f),
                    new PointF(28.0f, 7.0f));
            }
            else
            {
                rope.AddBezier(
                    new PointF(4.5f, 6.5f),
                    new PointF(10f, 15.5f),
                    new PointF(22f, 15.5f),
                    new PointF(27.5f, 6.5f));
            }
            g.DrawPath(ropePen, rope);
        }

        // 3) 三件衣物。顶边压在绳的弧线上，尺寸按绳的垂度排：
        //    两侧挂得高、中间挂得低，这个起伏就是"挂在绳上"的读数来源。
        if (small)
        {
            // 简化版：三块色块，但留出四周呼吸位（16px 下撑满反而糊成一团），
            // 顶边严格贴绳弧，中间那件略低 —— 保住"绳 + 三件垂下物"的层次。
            DrawClothes(g, 4.2f, 9.4f, 7.4f, 8.6f, Clothes[0], 1.8f);
            DrawClothes(g, 12.3f, 11.4f, 7.4f, 8.6f, Clothes[1], 1.8f);
            DrawClothes(g, 20.4f, 9.4f, 7.4f, 8.6f, Clothes[2], 1.8f);
        }
        else
        {
            DrawClothes(g, 6.6f, 10.2f, 6.2f, 7.4f, Clothes[0], 1.7f);
            DrawClothes(g, 12.9f, 12.4f, 6.0f, 7.2f, Clothes[1], 1.7f);
            DrawClothes(g, 19.2f, 10.0f, 6.2f, 7.4f, Clothes[2], 1.7f);

            // 4) 高光：只在大尺寸画，压一条更亮的横带，做出"布面"的光泽。
            using (var highlight = new SolidBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)))
            {
                g.FillPath(highlight, RoundedRect(new RectangleF(6.6f, 10.2f, 6.2f, 2.4f), 1.2f));
                g.FillPath(highlight, RoundedRect(new RectangleF(12.9f, 12.4f, 6.0f, 2.3f), 1.2f));
                g.FillPath(highlight, RoundedRect(new RectangleF(19.2f, 10.0f, 6.2f, 2.4f), 1.2f));
            }

            // 5) 夹子：每件衣物顶部一枚小圆角扣，压在绳与衣物的交界处。
            //    白夹子 + 深描边：浅板上白块会糊，必须有轮廓才成形。
            using var clipBrush = new SolidBrush(ClipColor);
            using var clipPen = new Pen(ClipOutline, 0.6f);
            foreach (var clip in new[]
                     {
                         new RectangleF(9.1f, 8.8f, 1.9f, 2.8f),
                         new RectangleF(15.2f, 11.0f, 1.9f, 2.8f),
                         new RectangleF(21.4f, 8.6f, 1.9f, 2.8f),
                     })
            {
                using var clipPath = RoundedRect(clip, 0.8f);
                g.FillPath(clipBrush, clipPath);
                g.DrawPath(clipPen, clipPath);
            }
        }

        return bmp;
    }

    private static void DrawClothes(Graphics g, float x, float y, float w, float h, Color color, float radius)
    {
        using var brush = new SolidBrush(color);
        using var path = RoundedRect(new RectangleF(x, y, w, h), radius);
        g.FillPath(brush, path);
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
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
