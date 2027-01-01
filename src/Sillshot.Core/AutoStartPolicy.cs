using System.IO;

namespace Sillshot.Core;

/// <summary>开机自启策略纯逻辑（命令行解析、StartupApproved 判定、临时目录预警，可独立单测）。</summary>
public static class AutoStartPolicy
{
    public const string MinimizedArg = "--minimized";

    /// <summary>生成标准带引号与静默参数的启动命令行。</summary>
    public static string FormatCommandLine(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("可执行文件路径不能为空", nameof(executablePath));
        return $"\"{executablePath.Trim()}\" {MinimizedArg}";
    }

    /// <summary>从注册表 Run 命令行提取可执行文件路径（兼容带空格/中文引号路径与无引号路径）。</summary>
    public static string? ExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 1) return trimmed.Substring(1, end - 1);
        }
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    /// <summary>判断两个 Windows 文件路径是否指向同一程序（忽略大小写与相对段）。</summary>
    public static bool PathsEqual(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(pathA.Trim()),
                Path.GetFullPath(pathB.Trim()),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(pathA.Trim(), pathB.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 判定 Windows Explorer\StartupApproved 字节值是否处于允许启动状态。
    /// 无值或空值表示默认允许；首字节为偶数（0x02/0x06 等）表示允许，奇数（0x03/0x07 等）表示被禁用。
    /// </summary>
    public static bool IsStartupApproved(byte[]? rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0) return true;
        return (rawBytes[0] & 0x01) == 0;
    }

    /// <summary>
    /// 检查当前程序是否运行在临时目录（例如直接从压缩包内双击解压到 %TEMP% 运行），
    /// 临时目录在系统清理或重启后可能丢失，导致开机自启失败。
    /// </summary>
    public static bool IsRunningFromTempDirectory(string? executablePath, string? tempRoot = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        try
        {
            var fullExe = Path.GetFullPath(executablePath);
            var fullTemp = Path.GetFullPath(string.IsNullOrWhiteSpace(tempRoot) ? Path.GetTempPath() : tempRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullExe.StartsWith(fullTemp, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断是否允许对该路径写入开机自启（排除测试宿主 dotnet.exe / testhost.exe 误写）。
    /// </summary>
    public static bool IsValidTargetExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        var fileName = Path.GetFileName(executablePath);
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
