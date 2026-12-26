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
    private const string ValueName = "Sillshot";

    /// <summary>自启时附加的参数：正常启动、托盘出现，但条子不自动展开。</summary>
    public const string MinimizedArg = "--minimized";

    /// <summary>按显式 64 位视图打开当前用户的 Run 键；键不存在时返回 null。</summary>
    private static RegistryKey? OpenRunKey(bool writable) =>
        RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)
            .OpenSubKey(RunKey, writable);

    /// <summary>注册表里是否存在非空的 Sillshot 自启项。读失败按“未启用”处理并记日志。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = OpenRunKey(writable: false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch (Exception ex)
        {
            Log.Error("读取开机自启项失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 启动时校正自启项路径：用户把程序从 A 目录升到 B 目录后，注册表里往往还指着 A，
    /// 于是下次开机跑的是旧版（v1.2.5 用户报"改的还是老样子"就是踩了这个）。
    /// 只在校验到"已启用且路径不一致"时重写，不做无谓写注册表。
    /// </summary>
    public static void SyncIfEnabled()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            using var key = OpenRunKey(writable: false);
            if (key?.GetValue(ValueName) is not string current || current.Length == 0) return;

            // 值形如 "C:\path\Sillshot.exe" --minimized；只比对引号内的可执行文件路径。
            var start = current.IndexOf('"');
            var end = start >= 0 ? current.IndexOf('"', start + 1) : -1;
            var registered = start >= 0 && end > start ? current.Substring(start + 1, end - start - 1) : current.Split(' ')[0];

            if (string.Equals(Path.GetFullPath(registered), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                return;

            Log.Info($"自启项指向旧路径，就地校正：注册表=\"{registered}\" 当前=\"{exe}\"");
            if (!SetEnabled(true)) Log.Error("自启项路径校正失败，下次开机仍会启动旧版本");
        }
        catch (Exception ex)
        {
            // 校正失败不能影响启动主流程。
            Log.Error("校正开机自启路径失败", ex);
        }
    }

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
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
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
