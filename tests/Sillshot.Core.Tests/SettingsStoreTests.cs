using System.IO;
using Sillshot.Core;
using Xunit;

public class SettingsStoreTests
{
    [Fact]
    public void RoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hl-{Guid.NewGuid():N}.json");
        try
        {
            var s = new AppSettings { MaxShots = 30, TtlMinutes = 0, HotkeyCapture = "Ctrl+Shift+X", HotkeyScrollCapture = "Ctrl+Alt+L" };
            SettingsStore.Save(s, path);
            var back = SettingsStore.Load(path);
            Assert.Equal(30, back.MaxShots);
            Assert.Equal("Ctrl+Alt+L", back.HotkeyScrollCapture);
            Assert.Equal(0, back.TtlMinutes);
            Assert.Equal("Ctrl+Shift+X", back.HotkeyCapture);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReturnsDefaultsWhenMissing()
    {
        var s = SettingsStore.Load(Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}.json"));
        Assert.Equal(100, s.MaxShots);
        Assert.Equal("Alt+Z", s.HotkeyCapture);
        Assert.Equal("Alt+C", s.HotkeyScrollCapture);
        Assert.True(s.WriteTempFiles);
    }

    // --- Task 12 additions: defaults must be complete and stable ---

    [Fact]
    public void DefaultsCarryAllTaskFields()
    {
        var s = new AppSettings();
        Assert.Equal("Alt+Z", s.HotkeyCapture);
        Assert.Equal("Alt+C", s.HotkeyScrollCapture);
        Assert.Equal("Ctrl+Alt+T", s.HotkeyToggleLine);
        Assert.Equal(100, s.MaxShots);
        Assert.Equal(30, s.TtlMinutes);
        Assert.True(s.WriteTempFiles);
        Assert.False(s.LaunchAtLogin);
        Assert.Equal("zh-CN", s.Language);
    }

    [Fact]
    public void RoundTripsEveryField()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hl-{Guid.NewGuid():N}.json");
        try
        {
            var s = new AppSettings
            {
                HotkeyCapture = "Ctrl+Shift+X",
                HotkeyToggleLine = "Ctrl+Alt+F9",
                MaxShots = 7,
                TtlMinutes = 0,
                WriteTempFiles = false,
                LaunchAtLogin = true,
                Language = "en-US"
            };
            SettingsStore.Save(s, path);
            var back = SettingsStore.Load(path);
            Assert.Equal("Ctrl+Shift+X", back.HotkeyCapture);
            Assert.Equal("Ctrl+Alt+F9", back.HotkeyToggleLine);
            Assert.Equal(7, back.MaxShots);
            Assert.Equal(0, back.TtlMinutes);
            Assert.False(back.WriteTempFiles);
            Assert.True(back.LaunchAtLogin);
            Assert.Equal("en-US", back.Language);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void HistoryThumbnailSizeDefaultsAndRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sillshot-grid-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{}");
            var settings = SettingsStore.Load(path);
            Assert.Equal(1, settings.HistoryThumbnailSize);
            foreach (var size in new[] { 0, 2, 1, -1, 3 })
            {
                var copy = SettingsStore.CloneWith(settings, s => s.HistoryThumbnailSize = size);
                SettingsStore.Save(copy, path);
                Assert.Equal(size is 0 or 2 ? size : 1, SettingsStore.Load(path).HistoryThumbnailSize);
                Assert.Equal(1, settings.HistoryThumbnailSize);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void HomeWindowSizeDefaultsAndRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sillshot-win-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{}");
            var settings = SettingsStore.Load(path);
            Assert.Equal(0, settings.HomeWindowWidth);
            Assert.Equal(0, settings.HomeWindowHeight);
            Assert.False(settings.HomeWindowMaximized);

            var updated = SettingsStore.CloneWith(settings, s =>
            {
                s.HomeWindowWidth = 1120;
                s.HomeWindowHeight = 760;
                s.HomeWindowMaximized = true;
            });
            SettingsStore.Save(updated, path);

            var reloaded = SettingsStore.Load(path);
            Assert.Equal(1120, reloaded.HomeWindowWidth);
            Assert.Equal(760, reloaded.HomeWindowHeight);
            Assert.True(reloaded.HomeWindowMaximized);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadCorruptFileFallsBackToDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hl-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{{{ not json at all !!!");
            var s = SettingsStore.Load(path);
            Assert.Equal(100, s.MaxShots);
            Assert.Equal("Alt+Z", s.HotkeyCapture);
        Assert.Equal("Alt+C", s.HotkeyScrollCapture);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SaveCreatesMissingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hl-dir-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "sub", "settings.json");
        try
        {
            SettingsStore.Save(new AppSettings(), path);
            Assert.True(File.Exists(path));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void SaveLeavesNoTempLeftoverAndProducesLoadableFile()
    {
        // 原子写承诺：Save 结束后只有目标文件，不留 .tmp 半截档（写中断时才可能留，最后也会尽力清）。
        var dir = Path.Combine(Path.GetTempPath(), $"hl-tmp-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            SettingsStore.Save(new AppSettings { MaxShots = 42 }, path);

            Assert.True(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
            Assert.Equal(42, SettingsStore.Load(path).MaxShots);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void LegacyWriteTempFilesFalseResolvesToMemoryOnly()
    {
        var legacy = new AppSettings { WriteTempFiles = false, StorageModeExplicit = false };
        Assert.Equal(Sillshot.Core.Storage.StorageMode.MemoryOnly, legacy.ResolveEffectiveStorageMode());

        var explicitSmart = new AppSettings { WriteTempFiles = false, StorageModeExplicit = true, StorageMode = Sillshot.Core.Storage.StorageModeValue.Smart };
        Assert.Equal(Sillshot.Core.Storage.StorageMode.SmartCache, explicitSmart.ResolveEffectiveStorageMode());
    }

    [Fact]
    public void StorageSettingsRoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hl-storage-{Guid.NewGuid():N}.json");
        try
        {
            var s = new AppSettings
            {
                StorageMode = Sillshot.Core.Storage.StorageModeValue.Memory,
                StorageModeExplicit = true,
                MemoryProfile = Sillshot.Core.Storage.MemoryProfileValue.Eco,
                DiskCacheLimitMb = 4096,
                CustomCacheDirectory = @"C:\Temp\CustomSillshotCache",
            };
            SettingsStore.Save(s, path);
            var back = SettingsStore.Load(path);
            Assert.Equal("memory", back.StorageMode);
            Assert.True(back.StorageModeExplicit);
            Assert.Equal("eco", back.MemoryProfile);
            Assert.Equal(4096, back.DiskCacheLimitMb);
            Assert.Equal(@"C:\Temp\CustomSillshotCache", back.CustomCacheDirectory);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void NoteColorAndDynamicEffectsDefaultForLegacyAndRoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hl-v1283-{Guid.NewGuid():N}.json");
        try
        {
            // 旧配置缺少新字段时使用合理默认值
            File.WriteAllText(path, "{}");
            var legacy = SettingsStore.Load(path);
            Assert.Equal(NoteColorModeValue.Auto, legacy.NoteColorMode);
            Assert.Equal(NotePalette.Butter, legacy.FixedNoteColor);
            Assert.True(legacy.EnableDynamicEffects);
            Assert.True(legacy.PauseInFullscreenGame);

            var updated = SettingsStore.CloneWith(legacy, s =>
            {
                s.NoteColorMode = NoteColorModeValue.Fixed;
                s.FixedNoteColor = NotePalette.Mint;
                s.EnableDynamicEffects = false;
                s.PauseInFullscreenGame = false;
            });
            SettingsStore.Save(updated, path);

            var reloaded = SettingsStore.Load(path);
            Assert.Equal(NoteColorModeValue.Fixed, reloaded.NoteColorMode);
            Assert.Equal(NotePalette.Mint, reloaded.FixedNoteColor);
            Assert.False(reloaded.EnableDynamicEffects);
            Assert.False(reloaded.PauseInFullscreenGame);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DefaultPathsUsePixlineAndLegacySillshot()
    {
        var current = SettingsStore.GetDefaultPath();
        var legacy = SettingsStore.GetLegacyDefaultPath();
        Assert.EndsWith(Path.Combine("Pixline", "settings.json"), current);
        Assert.EndsWith(Path.Combine("Sillshot", "settings.json"), legacy);
    }

    [Fact]
    public void MigrateIfNeededCopiesLegacySettingsWithoutOverwritingTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pixline-migrate-{Guid.NewGuid():N}");
        var legacyPath = Path.Combine(root, "Sillshot", "settings.json");
        var targetPath = Path.Combine(root, "Pixline", "settings.json");
        try
        {
            // 1. 旧文件不存在时不创建空文件
            Assert.False(SettingsStore.MigrateIfNeeded(targetPath, legacyPath));
            Assert.False(File.Exists(targetPath));

            // 2. 目标不存在、旧文件存在时无损迁移且保留原文件
            SettingsStore.Save(new AppSettings { HotkeyCapture = "Ctrl+Alt+Z", NoteColorMode = NoteColorModeValue.Fixed, FixedNoteColor = NotePalette.Lavender }, legacyPath);
            Assert.True(SettingsStore.MigrateIfNeeded(targetPath, legacyPath));
            Assert.True(File.Exists(legacyPath));
            Assert.True(File.Exists(targetPath));
            var migrated = SettingsStore.Load(targetPath);
            Assert.Equal("Ctrl+Alt+Z", migrated.HotkeyCapture);
            Assert.Equal(NoteColorModeValue.Fixed, migrated.NoteColorMode);
            Assert.Equal(NotePalette.Lavender, migrated.FixedNoteColor);

            // 3. 目标已存在时不覆盖新配置
            SettingsStore.Save(new AppSettings { HotkeyCapture = "Alt+Q" }, targetPath);
            Assert.False(SettingsStore.MigrateIfNeeded(targetPath, legacyPath));
            Assert.Equal("Alt+Q", SettingsStore.Load(targetPath).HotkeyCapture);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}