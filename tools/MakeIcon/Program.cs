// 使用已定稿的各尺寸 PNG 打包，避免托盘图标覆盖桌面图标。
var target = args.Length > 0
    ? args[0]
    : Path.Combine(FindRepoRoot(), "src", "Sillshot", "Assets", "Sillshot.ico");

int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
var frames = sizes.Select(n => File.ReadAllBytes(Path.Combine(FindRepoRoot(), "tools", "MakeIcon", "Frames", $"app-{n}.png"))).ToArray();
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
var temp = target + ".tmp";
using (var writer = new BinaryWriter(File.Create(temp)))
{
    writer.Write((ushort)0);
    writer.Write((ushort)1);
    writer.Write((ushort)sizes.Length);
    int offset = 6 + 16 * sizes.Length;
    for (int i = 0; i < sizes.Length; i++)
    {
        writer.Write((byte)sizes[i]);
        writer.Write((byte)sizes[i]);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(frames[i].Length);
        writer.Write(offset);
        offset += frames[i].Length;
    }
    foreach (var frame in frames) writer.Write(frame);
}
File.Move(temp, target, true);

var info = new FileInfo(target);
Console.WriteLine($"已生成 {target}");
Console.WriteLine($"大小 {info.Length} 字节");

// 回读验证：.ico 头必须是 6 字节 + 10 个目录项 × 16 字节
var bytes = File.ReadAllBytes(target);
var count = BitConverter.ToUInt16(bytes, 4);
Console.WriteLine($"图标数 {count}（头 6 字节 + {count}×16 字节目录）");
if (count != sizes.Length) throw new Exception($"目录项数量异常：{count}，期望 {sizes.Length}");
for (var i = 0; i < count; i++)
{
    var off = 6 + i * 16;
    var w = bytes[off] == 0 ? 256 : bytes[off];
    var bytesInRes = BitConverter.ToInt32(bytes, off + 8);
    var dataOff = BitConverter.ToInt32(bytes, off + 12);
    if (dataOff + bytesInRes > bytes.Length)
        throw new Exception($"第 {i} 个图标数据越界（off={dataOff} len={bytesInRes}）");
    Console.WriteLine($"  {w,3}×{w,-3} {bytesInRes,7} 字节 @ {dataOff}");
}

Console.WriteLine("图标生成完成");

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Sillshot.sln")))
        dir = dir.Parent;
    return dir?.FullName ?? Directory.GetCurrentDirectory();
}
