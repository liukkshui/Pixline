using Sillshot.Diagnostics;
using Microsoft.Win32;
using System.IO;

namespace Sillshot.Startup;

/// <summary>
/// 开机自启：读写 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> 下的 <c>Sillshot</c> 值。
/// 只碰当前用户的键，不需要管理员权限。值数据形如 <c>"C:\...\Sillshot.exe" --minimized</c>：
/// 显式 64 位视图，避免 32 位进程读到被重定向的键；路径用 <see cref="Environment.ProcessPath"/>
/// 而不是 <c>Assembly.Location</c>（单文件发布下后者可能为空）。
/// </summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "Pixline";
    private const string LegacyValueName = "Sillshot";

    /// <summary>Windows StartupApproved 表示「已启用」的 12 字节标志。</summary>
    private static readonly byte[] ApprovedEnabledBytes = { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>自启时附加的参数：正常启动、托盘出现，但条子不自动展开。</summary>
    public const string MinimizedArg = "--minimized";

    /// <summary>按显式 64 位视图打开当前用户的 Run 键；键不存在时返回 null。</summary>
    private static RegistryKey? OpenRunKey(bool writable) =>
        RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)
            .OpenSubKey(RunKey, writable);

    private static string? ExtractExecutablePath(string commandLine)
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

    /// <summary>检查任务管理器 StartupApproved\Run 是否允许 Sillshot 自启。</summary>
    public static bool IsApprovedEnabled()
    {
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)
                .OpenSubKey(StartupApprovedKey, writable: false);
            if (key?.GetValue(ValueName) is not byte[] bytes || bytes.Length == 0)
                return true;

            // 首字节偶数（0x02 / 0x06 等）表示启用，奇数（如 0x03）表示被禁用
            return (bytes[0] & 0x01) == 0;
        }
        catch (Exception ex)
        {
            Log.Error("读取 StartupApproved 失败", ex);
            return true;
        }
    }

    /// <summary>注册表里是否存在有效且未禁用的 Sillshot 自启项。读失败按“未启用”处理并记日志。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = OpenRunKey(writable: false);
            if (key?.GetValue(ValueName) is not string s || string.IsNullOrWhiteSpace(s))
                return false;

            var exe = ExtractExecutablePath(s);
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;

            return IsApprovedEnabled();
        }
        catch (Exception ex)
        {
            Log.Error("读取开机自启项失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 按设置项同步开机自启：
    /// 1) 设置中开启时，若注册表缺失、路径过期、目标文件不存在或被 StartupApproved 禁用，就地补写修复；
    /// 2) 设置中关闭时，仅在注册表已有项且指向旧路径时校正（兼容原 SyncIfEnabled 行为）。
    /// </summary>
    public static void SyncWithSetting(bool launchAtLogin)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            using var key = OpenRunKey(writable: false);
            var current = key?.GetValue(ValueName) as string;
            var legacyCurrent = key?.GetValue(LegacyValueName) as string;
            var registered = string.IsNullOrWhiteSpace(current) ? null : ExtractExecutablePath(current);
            var approved = IsApprovedEnabled();

            if (launchAtLogin)
            {
                var pathMatches = registered is not null &&
                                  string.Equals(Path.GetFullPath(registered), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
                var fileExists = registered is not null && File.Exists(registered);

                if (pathMatches && fileExists && approved && legacyCurrent is null) return;

                Log.Info($"同步开机自启：注册表=\"{registered ?? "(无)"}\" 文件存在={fileExists} 允许={approved} → 校正为 \"{exe}\"");
                if (!SetEnabled(true)) Log.Error("开机自启同步失败，下次开机可能无法正常启动");
                return;
            }

            if (registered is null && !string.IsNullOrWhiteSpace(legacyCurrent))
            {
                Log.Info($"检测到旧版 {LegacyValueName} 开机自启项，自动迁移为 {ValueName} → \"{exe}\"");
                if (!SetEnabled(true)) Log.Error("旧版自启项迁移失败");
                return;
            }

            if (registered is null) return;
            if (string.Equals(Path.GetFullPath(registered), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                return;

            Log.Info($"自启项指向旧路径，就地校正：注册表=\"{registered}\" 当前=\"{exe}\"");
            if (!SetEnabled(true)) Log.Error("自启项路径校正失败，下次开机仍会启动旧版本");
        }
        catch (Exception ex)
        {
            Log.Error("校正开机自启路径失败", ex);
        }
    }

    /// <summary>兼容旧调用：按注册表已有项校正路径。</summary>
    public static void SyncIfEnabled() => SyncWithSetting(launchAtLogin: false);

    /// <summary>
    /// 写入/删除自启项。返回 false 表示失败（调用方应弹提示并保持旧值）；失败只记日志，不抛。
    /// </summary>
    public static bool SetEnabled(bool enabled)
    {
        try
        {
            var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(RunKey, writable: true) ?? baseKey.CreateSubKey(RunKey);
            if (key is null)
            {
                Log.Error($"设置开机自启失败（enabled={enabled}）：无法打开或创建 Run 键");
                return false;
            }

            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                {
                    // 单文件发布下 ProcessPath 理论上总有值；拿不到就别写半截命令，否则开机必然失败。
                    Log.Error($"设置开机自启失败：取不到 exe 路径（enabled={enabled}）");
                    return false;
                }
                key.SetValue(ValueName, $"\"{exe}\" {MinimizedArg}", RegistryValueKind.String);
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

                // 若任务管理器 StartupApproved 中曾把本项标为禁用，启用时一并恢复为允许状态
                try
                {
                    using var approvedKey = baseKey.OpenSubKey(StartupApprovedKey, writable: true);
                    if (approvedKey?.GetValue(ValueName) is byte[] bytes && bytes.Length > 0 && (bytes[0] & 0x01) != 0)
                    {
                        approvedKey.SetValue(ValueName, ApprovedEnabledBytes, RegistryValueKind.Binary);
                        Log.Info("已清除 StartupApproved 中的禁用标记");
                    }
                    approvedKey?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                }
                catch (Exception ex)
                {
                    Log.Error("恢复 StartupApproved 启用状态失败", ex);
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"设置开机自启失败（enabled={enabled}）", ex);
            return false;
        }
    }
}
