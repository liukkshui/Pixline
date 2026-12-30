using System.IO;
using System.Windows.Media.Imaging;
using Sillshot.Core.ScrollCapture;

if (args.Length != 2)
{
    Console.Error.WriteLine("ScrollReplay <session directory> <new output.png>");
    return 2;
}
ScrollEngine? engine = null;
int width = 0, height = 0, count = 0;
foreach (var path in Directory.EnumerateFiles(args[0], "*.bgra").Order(StringComparer.Ordinal))
{
    var name = Path.GetFileNameWithoutExtension(path);
    var parts = name.Split('-', 'x');
    if (parts.Length is < 3 or > 4 || int.Parse(parts[0]) != count++) throw new InvalidDataException(name);
    int w = int.Parse(parts[1]), h = int.Parse(parts[2]);
    if (w == 0 && h == 0 && new FileInfo(path).Length == 0)
    {
        if (engine?.Undo() != true) throw new InvalidDataException(name);
        Console.WriteLine($"{name}: undo -> {engine.Height}");
        continue;
    }
    if (engine == null) { engine = new ScrollEngine(w,h); width = w; height = h; }
    if (w != width || h != height || new FileInfo(path).Length != 4L*w*h) throw new InvalidDataException(name);
    int direction = parts.Length == 3 ? 0 : parts[3] switch
    {
        "up" => -1, "down" => 1, _ => throw new InvalidDataException(name)
    };
    var r = engine.Append(File.ReadAllBytes(path),direction);
    Console.WriteLine($"{name}: {r.Status} dy={r.Dy} height={r.ContentHeight} seam={engine.LastSeam}");
}
if (engine == null) throw new InvalidDataException("No frames");
var encoder = new PngBitmapEncoder();
encoder.Frames.Add(BitmapFrame.Create(engine.Snapshot()));
using var output = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write);
encoder.Save(output);
return 0;
