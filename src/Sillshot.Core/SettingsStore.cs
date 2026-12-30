using System.IO;
using System.Text.Json;

namespace Sillshot.Core;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch
        {
            // 损坏的 JSON 不能把程序打横：回退默认值，让用户重设。
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // 先写同目录的临时文件，再整体 Move 覆盖：若写入中途崩掉，只剩半截的临时文件，
        // 目标 settings.json 保持上一次的完整内容，不至于让下次 Load 把半截 JSON 当损坏回退默认。
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            // Move 成功前崩溃的话临时文件还在；尽力清掉，正常路径这行是 no-op。
            try { File.Delete(tmp); } catch { /* 清不掉不致命 */ }
        }
    }

    public static string GetDefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Pixline", "settings.json");

    public static string GetLegacyDefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Sillshot", "settings.json");

    /// <summary>
    /// 从旧版 %APPDATA%\Sillshot\settings.json 无损迁移至新版 %APPDATA%\Pixline\settings.json。
    /// 仅在目标不存在且旧文件存在时执行，保留旧文件不删；失败静默返回 false。
    /// </summary>
    public static bool MigrateDefaultIfNeeded() =>
        MigrateIfNeeded(GetDefaultPath(), GetLegacyDefaultPath());

    public static bool MigrateIfNeeded(string targetPath, string legacyPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(legacyPath))
                return false;
            if (File.Exists(targetPath) || !File.Exists(legacyPath))
                return false;

            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(legacyPath, tmp, overwrite: true);
                File.Move(tmp, targetPath, overwrite: false);
                return true;
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 复制一份设置并应用一处修改（v1.0）。
    ///
    /// 为什么需要它：设置项改成不可变式更新后，某处只想改一个字段时
    /// 不能构造 <c>new AppSettings()</c>——那会把用户其它配置全部冲回默认值。
    /// 这里用 JSON 往返做深拷贝：AppSettings 全是简单字段，
    /// 这样写比手写 25 个字段的赋值更不容易漏项，且新增字段自动生效。
    ///
    /// 任何一步失败都退回原始实例（宁可这次改动没生效，也不丢用户配置）。
    /// </summary>
    public static AppSettings CloneWith(AppSettings source, Action<AppSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(mutate);

        try
        {
            var json = JsonSerializer.Serialize(source, Options);
            var copy = JsonSerializer.Deserialize<AppSettings>(json, Options);
            if (copy is null) return source;

            mutate(copy);
            return copy;
        }
        catch
        {
            return source;
        }
    }
}