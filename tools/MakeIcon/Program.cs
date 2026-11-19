// 重新生成 Sillshot.ico —— 用 IconFactory 的矢量画法导出 16..256 全套尺寸。
//
// 单独放一个工具而不是塞进主程序：改图标是开发期动作，
// 主程序的命令行参数只应留给运行时诊断（--screens / --selftest）。
//
// 用法：
//   dotnet run --project tools/MakeIcon -- <输出路径>
// 默认输出到 src/Sillshot/Assets/Sillshot.ico

using Sillshot.Interop;

var target = args.Length > 0
    ? args[0]
    : Path.Combine(FindRepoRoot(), "src", "Sillshot", "Assets", "Sillshot.ico");

IconFactory.WriteIcoFile(target, 16, 20, 24, 32, 40, 48, 64, 128, 256);

var info = new FileInfo(target);
Console.WriteLine($"已生成 {target}");
Console.WriteLine($"大小 {info.Length} 字节");

// 回读验证：.ico 头必须是 6 字节 + 9 个目录项 × 16 字节
var bytes = File.ReadAllBytes(target);
var count = BitConverter.ToUInt16(bytes, 4);
Console.WriteLine($"图标数 {count}（头 6 字节 + {count}×16 字节目录）");
if (count != 9) throw new Exception($"目录项数量异常：{count}，期望 9");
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
