using System.IO;
using Sillshot.Diagnostics;

namespace Sillshot.ScrollCapture;

// Only explicitly opted-in sessions write pixels. Log accepted and rejected inputs
// in submission order, not just successful joins. Never block capture on disk errors.
internal sealed class FrameLog
{
    private string? _root = Environment.GetEnvironmentVariable("SILLSHOT_RECORD_SCROLL");
    private string? _folder;
    private int _index;
    private long _remaining = 512L * 1024 * 1024;
    public void Undo() => Record([],0,0);
    public void Record(byte[] pixels,int width,int height,int direction = 0)
    {
        if (string.IsNullOrWhiteSpace(_root)) return;
        if (pixels.Length > _remaining) { _root = null; return; }
        _remaining -= pixels.Length;
        try
        {
            _folder ??= Directory.CreateDirectory(Path.Combine(_root,$"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")).FullName;
            string mode = direction switch { -1 => "-up", 1 => "-down", _ => "" };
            var file = Path.Combine(_folder,$"{_index++:D6}-{width}x{height}{mode}.bgra");
            File.WriteAllBytes(file,pixels);
        }
        catch (Exception ex) { _root = null; Log.Error("已停止写入长截图诊断帧",ex); }
    }
}
