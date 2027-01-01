using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sillshot.Diagnostics;

/// <summary>
/// 轻量级事件驱动异步缓冲日志：
/// - UI 主线程调用仅无锁入队，不再每次同步打开/关闭文件阻塞渲染帧；
/// - 无日志时零后台轮询、零唤醒（SemaphoreSlim 事件驱动）；
/// - 合并短时间内连续日志批量落盘，大幅降低磁盘小 I/O 次数；
/// - Error 级日志与进程退出时确保刷盘不丢失。
/// </summary>
public static class Log
{
    private static readonly object FileGate = new();
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly SemaphoreSlim Signal = new(0, 1);
    private static readonly string Dir = ResolveDir();

    private static bool _failureReported;
    private static bool _dirInitialized;
    private static int _workerStarted;

    /// <summary>Debug 级日志开关：Debug 构建默认开；Release 默认关（设环境变量 PIXLINE_DEBUG_LOG=1 或旧 SILLSHOT_DEBUG_LOG=1 可临时打开）。</summary>
    public static bool DebugEnabled { get; set; } =
#if DEBUG
        true;
#else
        string.Equals(Environment.GetEnvironmentVariable("PIXLINE_DEBUG_LOG"), "1", StringComparison.Ordinal) ||
        string.Equals(Environment.GetEnvironmentVariable("SILLSHOT_DEBUG_LOG"), "1", StringComparison.Ordinal);
#endif

    static Log()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public static void Info(string message) => Enqueue("INFO", message, urgent: false);

    public static void Debug(string message)
    {
        if (!DebugEnabled) return;
        Enqueue("DEBUG", message, urgent: false);
    }

    public static void Error(string message, Exception? ex = null) =>
        Enqueue("ERROR", ex is null ? message : $"{message}{Environment.NewLine}{ex}", urgent: true);

    /// <summary>立即把当前缓冲队列中的日志同步刷盘（退出或诊断前调用）。</summary>
    public static void Flush()
    {
        lock (FileGate)
        {
            while (!Queue.IsEmpty) DrainBatchToDisk();
        }
    }

    private static void Enqueue(string level, string message, bool urgent)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
        Queue.Enqueue(line);

        if (urgent)
        {
            Flush();
            return;
        }

        EnsureWorker();
        if (Signal.CurrentCount == 0)
        {
            try { Signal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    private static void EnsureWorker()
    {
        if (Interlocked.CompareExchange(ref _workerStarted, 1, 0) != 0) return;
        _ = Task.Run(WorkerLoop);
    }

    private static async Task WorkerLoop()
    {
        while (true)
        {
            await Signal.WaitAsync().ConfigureAwait(false);
            // 轻量合并 120ms 内的突发连续日志，减少磁盘打开/关闭次数
            if (Queue.Count < 32)
                await Task.Delay(120).ConfigureAwait(false);
            Flush();
        }
    }

    private static void DrainBatchToDisk()
    {
        if (Queue.IsEmpty) return;

        var sb = new StringBuilder(512);
        while (Queue.TryDequeue(out var line))
        {
            sb.Append(line);
            if (sb.Length >= 64 * 1024) break;
        }
        if (sb.Length == 0) return;

        try
        {
            if (!_dirInitialized)
            {
                Directory.CreateDirectory(Dir);
                CleanOldLogsLocked();
                _dirInitialized = true;
            }
            var file = Path.Combine(Dir, $"{DateTime.Now:yyyy-MM-dd}.log");
            File.AppendAllText(file, sb.ToString());
        }
        catch (Exception ex)
        {
            if (_failureReported) return;
            _failureReported = true;
            try { Console.Error.WriteLine($"[Log] 写入失败 dir=\"{Dir}\" {ex.GetType().Name}: {ex.Message}"); }
            catch { }
        }
    }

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
}
