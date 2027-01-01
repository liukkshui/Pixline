using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Startup;

/// <summary>当前生效的开机自启机制。</summary>
public enum AutoStartBackend
{
    None,
    RegistryRun,
    StartupFolder,
}

/// <summary>开机自启操作结果与诊断文案。</summary>
public readonly record struct AutoStartResult(
    bool Success,
    AutoStartBackend Backend,
    string? Message = null,
    bool IsTempDirectoryWarning = false);

/// <summary>
/// 高可靠开机自启（纯用户态标准机制，无需管理员权限）：
/// 1. 首选通道：HKCU\Software\Microsoft\Windows\CurrentVersion\Run（显式 64 位视图），
///    自动清理旧版 Sillshot 项并重置 StartupApproved\Run 禁用状态；
/// 2. 自动回退通道：当注册表 Run 被安全软件/组策略拦截或回读状态被禁用时，
///    自动无缝切换至当前用户启动文件夹（%APPDATA%\...\Startup\Pixline.lnk，通过原生 COM IShellLinkW 创建），
///    并重置 StartupApproved\StartupFolder 禁用标记；
/// 3. 双通道互斥避免开机拉起两次，关闭时同时彻底清理两条通道。
/// </summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string StartupApprovedFolderKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string ValueName = "Pixline";
    private const string LegacyValueName = "Sillshot";
    private const string ShortcutFileName = "Pixline.lnk";
    private const string LegacyShortcutFileName = "Sillshot.lnk";

    /// <summary>Windows StartupApproved 表示「已启用」的 12 字节标志。</summary>
    private static readonly byte[] ApprovedEnabledBytes = { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>自启时附加的参数：正常启动、托盘出现，但条子不自动展开。</summary>
    public const string MinimizedArg = AutoStartPolicy.MinimizedArg;

    private static RegistryKey OpenHkcu64() =>
        RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);

    private static RegistryKey? OpenRunKey(bool writable) =>
        OpenHkcu64().OpenSubKey(RunKey, writable);

    private static string GetStartupFolderPath() =>
        Environment.GetFolderPath(Environment.SpecialFolder.Startup);

    private static string GetShortcutPath(string fileName = ShortcutFileName)
    {
        var dir = GetStartupFolderPath();
        return string.IsNullOrWhiteSpace(dir) ? string.Empty : Path.Combine(dir, fileName);
    }

    /// <summary>解析当前进程的真实可执行文件路径（兼容单文件自包含发布）。</summary>
    public static string? ResolveExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            try { path = Process.GetCurrentProcess().MainModule?.FileName; }
            catch { path = null; }
        }
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    /// <summary>检查任务管理器 StartupApproved\Run 是否允许 Pixline 自启。</summary>
    public static bool IsApprovedEnabled() =>
        IsApprovedEnabledFor(StartupApprovedRunKey, ValueName);

    private static bool IsApprovedEnabledFor(string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = OpenHkcu64();
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            var bytes = key?.GetValue(valueName) as byte[];
            return AutoStartPolicy.IsStartupApproved(bytes);
        }
        catch (Exception ex)
        {
            Log.Error($"读取 {subKeyPath} 失败", ex);
            return true;
        }
    }

    private static void EnsureStartupApproved(string subKeyPath, string valueName, string legacyName)
    {
        try
        {
            using var baseKey = OpenHkcu64();
            using var approvedKey = baseKey.OpenSubKey(subKeyPath, writable: true);
            if (approvedKey is null) return;

            if (approvedKey.GetValue(valueName) is byte[] bytes && !AutoStartPolicy.IsStartupApproved(bytes))
            {
                // 先尝试恢复为允许字节；若系统策略需要删值重置也兼容
                approvedKey.SetValue(valueName, ApprovedEnabledBytes, RegistryValueKind.Binary);
                Log.Info($"已恢复 {subKeyPath}\\{valueName} 的允许启动状态");
            }
            approvedKey.DeleteValue(legacyName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error($"恢复 {subKeyPath} 启用状态失败", ex);
        }
    }

    /// <summary>检测当前生效的开机自启通道。</summary>
    public static AutoStartBackend GetActiveBackend()
    {
        if (IsRegistryRunActive(out _))
            return AutoStartBackend.RegistryRun;
        if (IsStartupShortcutActive(out _))
            return AutoStartBackend.StartupFolder;
        return AutoStartBackend.None;
    }

    private static bool IsRegistryRunActive(out string? exePath)
    {
        exePath = null;
        try
        {
            using var key = OpenRunKey(writable: false);
            if (key?.GetValue(ValueName) is not string cmd || string.IsNullOrWhiteSpace(cmd))
                return false;

            var exe = AutoStartPolicy.ExtractExecutablePath(cmd);
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;

            exePath = exe;
            return IsApprovedEnabledFor(StartupApprovedRunKey, ValueName);
        }
        catch (Exception ex)
        {
            Log.Error("读取注册表开机自启项失败", ex);
            return false;
        }
    }

    private static bool IsStartupShortcutActive(out string? targetPath)
    {
        targetPath = null;
        try
        {
            var lnk = GetShortcutPath(ShortcutFileName);
            if (string.IsNullOrWhiteSpace(lnk) || !File.Exists(lnk))
                return false;

            var target = TryReadShortcutTarget(lnk);
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
                return false;

            targetPath = target;
            return IsApprovedEnabledFor(StartupApprovedFolderKey, ShortcutFileName);
        }
        catch (Exception ex)
        {
            Log.Error("读取启动文件夹快捷方式失败", ex);
            return false;
        }
    }

    /// <summary>是否存在任一有效且未被禁用的 Pixline 开机自启项（注册表或启动文件夹）。</summary>
    public static bool IsEnabled() => GetActiveBackend() != AutoStartBackend.None;

    /// <summary>
    /// 按设置项同步开机自启：
    /// 1) 设置中开启时，若两处均缺失、指向旧路径、文件不存在或被禁用，自动就地修复；
    /// 2) 设置中关闭时，仅当已有自启项指向旧路径或存在旧版 Sillshot 项时迁移校正。
    /// </summary>
    public static void SyncWithSetting(bool launchAtLogin)
    {
        try
        {
            var exe = ResolveExecutablePath();
            if (string.IsNullOrEmpty(exe) || !AutoStartPolicy.IsValidTargetExecutable(exe)) return;

            var regActive = IsRegistryRunActive(out var regExe);
            var lnkActive = IsStartupShortcutActive(out var lnkExe);

            string? legacyReg = null;
            try
            {
                using var key = OpenRunKey(writable: false);
                legacyReg = key?.GetValue(LegacyValueName) as string;
            }
            catch { /* 忽略 */ }

            if (launchAtLogin)
            {
                var regReady = regActive && AutoStartPolicy.PathsEqual(regExe, exe) && string.IsNullOrWhiteSpace(legacyReg);
                var lnkReady = lnkActive && AutoStartPolicy.PathsEqual(lnkExe, exe);
                if ((regReady && !lnkActive) || (!regActive && lnkReady))
                    return;

                var currentTarget = regExe ?? lnkExe ?? "(无)";
                Log.Info($"同步开机自启：当前=\"{currentTarget}\" → 校正为 \"{exe}\"");
                var res = SetEnabledWithDetails(true);
                if (!res.Success)
                    Log.Error($"开机自启同步失败：{res.Message}");
                return;
            }

            // launchAtLogin == false 时，如果仅存在旧版 Sillshot 注册表项则迁移清理
            if (!regActive && !lnkActive && !string.IsNullOrWhiteSpace(legacyReg))
            {
                Log.Info($"检测到旧版 {LegacyValueName} 开机自启项，清理旧项避免残留");
                TryRemoveRegistryRun();
            }
        }
        catch (Exception ex)
        {
            Log.Error("校正开机自启路径失败", ex);
        }
    }

    /// <summary>兼容旧调用：按已有项校正路径。</summary>
    public static void SyncIfEnabled() => SyncWithSetting(launchAtLogin: false);

    /// <summary>写入/删除开机自启项（兼容原有 bool 返回值）。</summary>
    public static bool SetEnabled(bool enabled) => SetEnabledWithDetails(enabled).Success;

    /// <summary>
    /// 写入/删除开机自启项并返回详细生效通道与诊断信息。
    /// 启用时优先写 HKCU\Run 并回读验证；若被系统或安全软件拦截/禁用，自动无缝切换至用户启动文件夹快捷方式。
    /// </summary>
    public static AutoStartResult SetEnabledWithDetails(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                var regOk = TryRemoveRegistryRun();
                var lnkOk = TryRemoveStartupShortcuts();
                var stillOn = IsEnabled();
                if (!stillOn)
                    return new AutoStartResult(true, AutoStartBackend.None);

                return new AutoStartResult(
                    false,
                    GetActiveBackend(),
                    $"未能完全关闭开机自启（注册表清理={regOk}，启动文件夹清理={lnkOk}），请在任务管理器「启动应用」中检查。");
            }

            var exe = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                Log.Error("设置开机自启失败：取不到有效的可执行文件路径");
                return new AutoStartResult(false, AutoStartBackend.None, "无法定位当前程序路径，未启用开机自启。");
            }

            bool isTempDir = AutoStartPolicy.IsRunningFromTempDirectory(exe);
            string? regError = null;

            // 通道 1（首选）：HKCU\Software\Microsoft\Windows\CurrentVersion\Run
            if (TryEnableRegistryRun(exe, out regError) &&
                IsRegistryRunActive(out var verifiedRegExe) &&
                AutoStartPolicy.PathsEqual(verifiedRegExe, exe))
            {
                // 避免启动文件夹残留导致双启
                TryRemoveStartupShortcuts();
                Log.Info($"开机自启已启用（注册表 Run）：\"{exe}\"");
                var warn = isTempDir ? "开机自启已开启，但程序正运行于临时目录，建议移到固定文件夹避免重启失效。" : null;
                return new AutoStartResult(true, AutoStartBackend.RegistryRun, warn, isTempDir);
            }

            Log.Info($"注册表 Run 通道未生效（{regError ?? "被系统或安全软件禁用"}），自动切换至用户启动文件夹通道");

            // 通道 2（自动回退）：%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Pixline.lnk
            if (TryEnableStartupShortcut(exe, out var lnkError) &&
                IsStartupShortcutActive(out var verifiedLnkExe) &&
                AutoStartPolicy.PathsEqual(verifiedLnkExe, exe))
            {
                // 清理未能生效的注册表项，避免策略解除后双启
                TryRemoveRegistryRun();
                Log.Info($"开机自启已启用（用户启动文件夹快捷方式）：\"{exe}\"");
                var warn = isTempDir
                    ? "开机自启已通过启动文件夹开启，但程序正运行于临时目录，建议移到固定文件夹。"
                    : null;
                return new AutoStartResult(true, AutoStartBackend.StartupFolder, warn, isTempDir);
            }

            var reason = $"注册表写入受阻（{regError ?? "被禁止"}）且启动文件夹快捷方式创建失败（{lnkError ?? "无写入权限"}）。" +
                         "请检查安全软件拦截或手动将程序快捷方式放入 shell:startup。";
            Log.Error($"开机自启双通道均失败：{reason}");
            return new AutoStartResult(false, AutoStartBackend.None, reason, isTempDir);
        }
        catch (Exception ex)
        {
            Log.Error($"设置开机自启异常（enabled={enabled}）", ex);
            return new AutoStartResult(false, AutoStartBackend.None, $"设置开机自启时发生错误：{ex.Message}");
        }
    }

    private static bool TryEnableRegistryRun(string exePath, out string? error)
    {
        error = null;
        try
        {
            using var baseKey = OpenHkcu64();
            using var key = baseKey.OpenSubKey(RunKey, writable: true) ?? baseKey.CreateSubKey(RunKey);
            if (key is null)
            {
                error = "无法打开 HKCU\\Run 注册表键";
                return false;
            }

            key.SetValue(ValueName, AutoStartPolicy.FormatCommandLine(exePath), RegistryValueKind.String);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            EnsureStartupApproved(StartupApprovedRunKey, ValueName, LegacyValueName);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("写入注册表 Run 失败", ex);
            return false;
        }
    }

    private static bool TryRemoveRegistryRun()
    {
        try
        {
            using var baseKey = OpenHkcu64();
            using var key = baseKey.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            key?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("清理注册表 Run 失败", ex);
            return false;
        }
    }

    private static bool TryEnableStartupShortcut(string exePath, out string? error)
    {
        error = null;
        try
        {
            var startupDir = GetStartupFolderPath();
            if (string.IsNullOrWhiteSpace(startupDir))
            {
                error = "无法解析当前用户启动文件夹路径";
                return false;
            }

            Directory.CreateDirectory(startupDir);
            var lnkPath = Path.Combine(startupDir, ShortcutFileName);
            var workDir = Path.GetDirectoryName(exePath) ?? string.Empty;

            CreateShellShortcut(lnkPath, exePath, MinimizedArg, workDir, "轻幕 Pixline 截图工具");

            var legacyLnk = Path.Combine(startupDir, LegacyShortcutFileName);
            if (File.Exists(legacyLnk))
            {
                try { File.Delete(legacyLnk); } catch { /* 忽略 */ }
            }

            EnsureStartupApproved(StartupApprovedFolderKey, ShortcutFileName, LegacyShortcutFileName);
            return File.Exists(lnkPath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("创建用户启动文件夹快捷方式失败", ex);
            return false;
        }
    }

    private static bool TryRemoveStartupShortcuts()
    {
        try
        {
            var ok = true;
            foreach (var name in new[] { ShortcutFileName, LegacyShortcutFileName })
            {
                var path = GetShortcutPath(name);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                try { File.Delete(path); }
                catch (Exception ex)
                {
                    ok = false;
                    Log.Error($"删除启动快捷方式失败：{path}", ex);
                }
            }
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error("清理启动文件夹失败", ex);
            return false;
        }
    }

    // ---------------- 原生 COM IShellLinkW：零第三方依赖创建/读取 .lnk ----------------

    private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");

    private static IShellLinkW CreateShellLinkInstance()
    {
        var type = Type.GetTypeFromCLSID(ShellLinkClsid)
            ?? throw new InvalidOperationException("无法获取 ShellLink COM 类型。");
        var instance = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("无法创建 ShellLink COM 实例。");
        return (IShellLinkW)instance;
    }

    private static void CreateShellShortcut(string shortcutPath, string targetPath, string arguments, string workingDirectory, string description)
    {
        var link = CreateShellLinkInstance();
        try
        {
            Marshal.ThrowExceptionForHR(link.SetPath(targetPath));
            Marshal.ThrowExceptionForHR(link.SetArguments(arguments));
            if (!string.IsNullOrEmpty(workingDirectory))
                Marshal.ThrowExceptionForHR(link.SetWorkingDirectory(workingDirectory));
            Marshal.ThrowExceptionForHR(link.SetDescription(description));
            Marshal.ThrowExceptionForHR(link.SetIconLocation(targetPath, 0));

            var file = (IPersistFile)link;
            file.Save(shortcutPath, false);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    private static string? TryReadShortcutTarget(string shortcutPath)
    {
        IShellLinkW? link = null;
        try
        {
            link = CreateShellLinkInstance();
            var file = (IPersistFile)link;
            file.Load(shortcutPath, 0);
            var sb = new StringBuilder(1024);
            var hr = link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            return hr >= 0 && sb.Length > 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (link is not null)
                Marshal.FinalReleaseComObject(link);
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        [PreserveSig] int GetIDList(out IntPtr ppidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out short pwHotkey);
        [PreserveSig] int SetHotkey(short wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
