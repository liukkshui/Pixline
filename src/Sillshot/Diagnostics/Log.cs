using System.IO;

namespace Sillshot.Diagnostics;

public static class Log
{
    private static readonly object Gate = new();

    /// <summary>日志目录。LocalApplicationData 取不到时退回基目录，避免把文件写进当前工作目录。</summary>
    private static readonly string Dir = ResolveDir();

    /// <summary>只把第一次写入失败的原因报到 stderr：日志静默消失过一次，之后无从排查。</summary>
    private static bool _failureReported;
    private static bool _dirInitialized;

    /// <summary>Debug 级日志开关：Debug 构建默认开；Release 默认关（设环境变量 PIXLINE_DEBUG_LOG=1 或旧 SILLSHOT_DEBUG_LOG=1 可临时打开）。</summary>
    public static bool DebugEnabled { get; set; } =
#if DEBUG
        true;
#else
        string.Equals(Environment.GetEnvironmentVariable("PIXLINE_DEBUG_LOG"), "1", StringComparison.Ordinal) ||
        string.Equals(Environment.GetEnvironmentVariable("SILLSHOT_DEBUG_LOG"), "1", StringComparison.Ordinal);
#endif

    public static void Info(string message) => Write("INFO", message);
    public static void Debug(string message)
    {
        if (!DebugEnabled) return;
        Write("DEBUG", message);
    }
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}{Environment.NewLine}{ex}");

    private static string ResolveDir()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            root = Path.Combine(Path.GetTempPath(), "Pixline");
        return Path.Combine(root, "Pixline", "logs");
    }

    private static void CleanOldLogsLocked(int keepDays = 14)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var path in Directory.EnumerateFiles(Dir, "*.log"))
            {
                if (File.GetLastWriteTime(path) < cutoff)
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
        catch { /* 清理旧日志失败不影响主流程 */ }
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                if (!_dirInitialized)
                {
                    Directory.CreateDirectory(Dir);
                    CleanOldLogsLocked();
                    _dirInitialized = true;
                }
                var file = Path.Combine(Dir, $"{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception ex)
        {
            // 日志失败不能影响主流程，但必须留下一次线索。
            if (_failureReported) return;
            _failureReported = true;
            try { Console.Error.WriteLine($"[Log] 写入失败 dir=\"{Dir}\" {ex.GetType().Name}: {ex.Message}"); }
            catch { /* stderr 也不可用就算了 */ }
        }
    }
}
