using System.IO;
using Sillshot.Core;
using Sillshot.Core.Storage;
using Xunit;

namespace Sillshot.Core.Tests;

/// <summary>开机自启纯策略与设置持久化完整性回归测试。</summary>
public class AutoStartAndSettingsTests
{
    [Fact]
    public void FormatAndExtractExecutablePath_HandlesSpacesAndChinesePaths()
    {
        const string exe = @"D:\Microsoft\Desktop\晾图\Pixline 轻幕 v1.3.1\Pixline.exe";
        var cmd = AutoStartPolicy.FormatCommandLine(exe);
        Assert.Equal($"\"{exe}\" --minimized", cmd);
        Assert.Equal(exe, AutoStartPolicy.ExtractExecutablePath(cmd));
    }

    [Fact]
    public void ExtractExecutablePath_HandlesUnquotedCommandLine()
    {
        Assert.Equal(@"C:\Tools\Pixline.exe", AutoStartPolicy.ExtractExecutablePath(@"C:\Tools\Pixline.exe --minimized"));
        Assert.Equal(@"C:\Tools\Pixline.exe", AutoStartPolicy.ExtractExecutablePath(@"C:\Tools\Pixline.exe"));
        Assert.Null(AutoStartPolicy.ExtractExecutablePath("   "));
    }

    [Fact]
    public void StartupApproved_EvaluatesEvenEnabledAndOddDisabled()
    {
        Assert.True(AutoStartPolicy.IsStartupApproved(null));
        Assert.True(AutoStartPolicy.IsStartupApproved([]));
        Assert.True(AutoStartPolicy.IsStartupApproved([0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.True(AutoStartPolicy.IsStartupApproved([0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(AutoStartPolicy.IsStartupApproved([0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(AutoStartPolicy.IsStartupApproved([0x07, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void IsRunningFromTempDirectory_DetectsZipTempExtraction()
    {
        var tempRoot = @"C:\Users\Test\AppData\Local\Temp";
        Assert.True(AutoStartPolicy.IsRunningFromTempDirectory(
            @"C:\Users\Test\AppData\Local\Temp\Rar$EXa1234\Pixline.exe", tempRoot));
        Assert.False(AutoStartPolicy.IsRunningFromTempDirectory(
            @"D:\Apps\Pixline\Pixline.exe", tempRoot));
    }

    [Fact]
    public void IsValidTargetExecutable_RejectsDotnetAndTestHosts()
    {
        Assert.True(AutoStartPolicy.IsValidTargetExecutable(@"D:\Apps\Pixline.exe"));
        Assert.False(AutoStartPolicy.IsValidTargetExecutable(@"C:\Program Files\dotnet\dotnet.exe"));
        Assert.False(AutoStartPolicy.IsValidTargetExecutable(@"C:\test\testhost.exe"));
        Assert.False(AutoStartPolicy.IsValidTargetExecutable(@"D:\Apps\Pixline.dll"));
    }

    [Fact]
    public void PathsEqual_IgnoresCaseAndRelativeSegments()
    {
        Assert.True(AutoStartPolicy.PathsEqual(
            @"D:\Apps\Pixline\..\Pixline\Pixline.exe",
            @"d:\apps\pixline\pixline.exe"));
        Assert.False(AutoStartPolicy.PathsEqual(@"D:\A\Pixline.exe", @"D:\B\Pixline.exe"));
    }

    [Fact]
    public void SettingsStore_RoundTripPreservesAllOptionFields()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"pixline-all-opts-{Guid.NewGuid():N}.json");
        try
        {
            var src = new AppSettings
            {
                HotkeyCapture = "Alt+Q",
                HotkeyToggleLine = "Alt+W",
                HotkeyScrollCapture = "Alt+E",
                ColorCopyKey = "K",
                ScrollDisplayMode = "stream",
                LaunchAtLogin = true,
                CloseAction = CloseActionValue.MinimizeToTray,
                AutoShowOnScreenshot = false,
                AutoShowOnCopy = false,
                TextToLine = false,
                ImageToLine = false,
                CopyAfterCapture = false,
                CopyImageOnSingleClick = true,
                OverwriteOnEdit = false,
                PauseInFullscreenGame = false,
                LineDwellSeconds = 3.0,
                LineColorMode = LineColorModeValue.Dark,
                HeightLimitPercent = 60,
                NoteColorMode = NoteColorModeValue.Fixed,
                FixedNoteColor = NotePalette.Mint,
                NoteFontSize = 14,
                NoteBold = true,
                NoteItalic = true,
                LineCapacity = 20,
                VisibleCount = 8,
                StackExpandVisibleMax = 5,
                ClearHours = 6,
                TtlMinutes = 45,
                StorageMode = StorageModeValue.Memory,
                StorageModeExplicit = true,
                MemoryProfile = MemoryProfileValue.Eco,
                DiskCacheLimitMb = 1024,
            };

            SettingsStore.Save(src, tmp);
            var dst = SettingsStore.Load(tmp);

            Assert.Equal("Alt+Q", dst.HotkeyCapture);
            Assert.Equal("Alt+W", dst.HotkeyToggleLine);
            Assert.Equal("Alt+E", dst.HotkeyScrollCapture);
            Assert.Equal("K", dst.ColorCopyKey);
            Assert.Equal("stream", dst.ScrollDisplayMode);
            Assert.True(dst.LaunchAtLogin);
            Assert.Equal(CloseActionValue.MinimizeToTray, dst.CloseAction);
            Assert.False(dst.AutoShowOnScreenshot);
            Assert.False(dst.AutoShowOnCopy);
            Assert.False(dst.TextToLine);
            Assert.False(dst.ImageToLine);
            Assert.False(dst.CopyAfterCapture);
            Assert.True(dst.CopyImageOnSingleClick);
            Assert.False(dst.OverwriteOnEdit);
            Assert.False(dst.PauseInFullscreenGame);
            Assert.Equal(3.0, dst.LineDwellSeconds);
            Assert.Equal(LineColorModeValue.Dark, dst.LineColorMode);
            Assert.Equal(60, dst.HeightLimitPercent);
            Assert.Equal(NoteColorModeValue.Fixed, dst.NoteColorMode);
            Assert.Equal(NotePalette.Mint, dst.FixedNoteColor);
            Assert.Equal(14, dst.NoteFontSize);
            Assert.True(dst.NoteBold);
            Assert.True(dst.NoteItalic);
            Assert.Equal(20, dst.LineCapacity);
            Assert.Equal(8, dst.VisibleCount);
            Assert.Equal(5, dst.StackExpandVisibleMax);
            Assert.Equal(6, dst.ClearHours);
            Assert.Equal(45, dst.TtlMinutes);
            Assert.Equal(StorageModeValue.Memory, dst.StorageMode);
            Assert.True(dst.StorageModeExplicit);
            Assert.Equal(MemoryProfileValue.Eco, dst.MemoryProfile);
            Assert.Equal(1024, dst.DiskCacheLimitMb);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
