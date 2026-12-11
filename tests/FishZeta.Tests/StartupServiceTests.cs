using System.IO;
using FishZeta.Services;
using Microsoft.Win32;
using Xunit;

namespace FishZeta.Tests;

public sealed class StartupServiceTests : IDisposable
{
    private readonly string _rootKeyPath;
    private readonly string _runKeyPath;
    private readonly string _approvedKeyPath;
    private readonly string _tempDir;
    private const string TestValueName = "FishZetaTest";

    public StartupServiceTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _rootKeyPath = $@"SOFTWARE\FishZeta_Tests_{id}";
        _runKeyPath = $@"{_rootKeyPath}\Run";
        _approvedKeyPath = $@"{_rootKeyPath}\Explorer\StartupApproved\Run";
        _tempDir = Path.Combine(Path.GetTempPath(), $"FishZeta_StartupTests_{id}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(_rootKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort cleanup
        }

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private string CreateDummyExe(string name)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        return path;
    }

    [Fact]
    public void SetEnabled_True_CreatesMissingRunKey_AndEnablesStartup()
    {
        var exePath = CreateDummyExe("FishZeta.exe");

        Assert.False(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exePath));
        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exePath));
        Assert.True(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exePath));

        using var key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
        Assert.Equal($"\"{Path.GetFullPath(exePath)}\"", key?.GetValue(TestValueName) as string);
    }

    [Fact]
    public void SetEnabled_False_SucceedsWhenRunKeyDoesNotExist()
    {
        Assert.True(StartupService.SetEnabledCore(false, _runKeyPath, _approvedKeyPath, TestValueName, currentExePath: null));
    }

    [Theory]
    [InlineData(0x03)]
    [InlineData(0x07)]
    [InlineData(0x01)]
    public void IsEnabled_ReturnsFalse_WhenDisabledInStartupApproved(byte firstByte)
    {
        var exePath = CreateDummyExe("FishZeta.exe");
        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exePath));

        using (var approved = Registry.CurrentUser.CreateSubKey(_approvedKeyPath, writable: true))
        {
            approved!.SetValue(TestValueName, new byte[] { firstByte, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        Assert.False(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exePath));

        // Re-enabling must clear the StartupApproved disabled override
        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exePath));
        Assert.True(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exePath));
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x06)]
    public void IsEnabled_ReturnsTrue_WhenEnabledInStartupApproved(byte firstByte)
    {
        var exePath = CreateDummyExe("FishZeta.exe");
        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exePath));

        using (var approved = Registry.CurrentUser.CreateSubKey(_approvedKeyPath, writable: true))
        {
            approved!.SetValue(TestValueName, new byte[] { firstByte, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        Assert.True(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exePath));
    }

    [Fact]
    public void SetEnabled_False_RemovesRunValueAndStartupApprovedOverride()
    {
        var exePath = CreateDummyExe("FishZeta.exe");
        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exePath));

        using (var approved = Registry.CurrentUser.CreateSubKey(_approvedKeyPath, writable: true))
        {
            approved!.SetValue(TestValueName, new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        Assert.True(StartupService.SetEnabledCore(false, _runKeyPath, _approvedKeyPath, TestValueName, exePath));

        using var runKey = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
        Assert.Null(runKey?.GetValue(TestValueName));

        using var approvedKey = Registry.CurrentUser.OpenSubKey(_approvedKeyPath, writable: false);
        Assert.Null(approvedKey?.GetValue(TestValueName));
    }

    [Fact]
    public void IsEnabled_ReturnsFalse_WhenRegisteredPathDiffersOrIsMissing()
    {
        var exeA = CreateDummyExe("FishZetaA.exe");
        var exeB = CreateDummyExe("FishZetaB.exe");

        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exeA));
        Assert.False(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exeB));

        File.Delete(exeA);
        Assert.False(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exeA));
    }

    [Fact]
    public void RepairStalePathIfNeeded_UpdatesMissingExecutablePath()
    {
        var oldExe = CreateDummyExe("OldFishZeta.exe");
        var newExe = CreateDummyExe("NewFishZeta.exe");

        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, oldExe));
        File.Delete(oldExe);

        Assert.True(StartupService.RepairStalePathIfNeededCore(_runKeyPath, _approvedKeyPath, TestValueName, newExe));
        Assert.True(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, newExe));
    }

    [Fact]
    public void RepairStalePathIfNeeded_DoesNotRepair_WhenDisabledInStartupApproved()
    {
        var oldExe = CreateDummyExe("OldFishZeta.exe");
        var newExe = CreateDummyExe("NewFishZeta.exe");

        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, oldExe));
        File.Delete(oldExe);

        using (var approved = Registry.CurrentUser.CreateSubKey(_approvedKeyPath, writable: true))
        {
            approved!.SetValue(TestValueName, new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        Assert.False(StartupService.RepairStalePathIfNeededCore(_runKeyPath, _approvedKeyPath, TestValueName, newExe));
    }

    [Fact]
    public void RepairStalePathIfNeeded_DoesNotHijack_WhenRegisteredCopyStillExists()
    {
        var exeA = CreateDummyExe("InstalledFishZeta.exe");
        var exeB = CreateDummyExe("PortableCopyFishZeta.exe");

        Assert.True(StartupService.SetEnabledCore(true, _runKeyPath, _approvedKeyPath, TestValueName, exeA));

        Assert.False(StartupService.RepairStalePathIfNeededCore(_runKeyPath, _approvedKeyPath, TestValueName, exeB));
        Assert.True(StartupService.IsEnabledCore(_runKeyPath, _approvedKeyPath, TestValueName, exeA));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\FishZeta\\FishZeta.exe\"", "C:\\Program Files\\FishZeta\\FishZeta.exe")]
    [InlineData("\"C:\\Program Files\\FishZeta\\FishZeta.exe\" --minimized", "C:\\Program Files\\FishZeta\\FishZeta.exe")]
    [InlineData("C:\\Apps\\FishZeta.exe", "C:\\Apps\\FishZeta.exe")]
    [InlineData("C:\\Program Files\\FishZeta\\FishZeta.exe", "C:\\Program Files\\FishZeta\\FishZeta.exe")]
    [InlineData("C:\\Program Files\\FishZeta\\FishZeta.exe --arg", "C:\\Program Files\\FishZeta\\FishZeta.exe")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void TryExtractExecutablePath_ParsesCommandLines(string? commandLine, string? expected)
    {
        Assert.Equal(expected, StartupService.TryExtractExecutablePath(commandLine));
    }

    [Fact]
    public void ScheduleAndClearOneTimeRestore_WritesAndRemovesRunOnceEntry()
    {
        var runOnceKeyPath = $@"{_rootKeyPath}\RunOnce";
        var exePath = CreateDummyExe("FishZeta.exe");

        // Clearing when missing should not throw
        StartupService.ClearOneTimeRestoreCore(runOnceKeyPath, TestValueName);

        Assert.True(StartupService.ScheduleOneTimeRestoreCore(runOnceKeyPath, TestValueName, exePath));
        using (var key = Registry.CurrentUser.OpenSubKey(runOnceKeyPath, writable: false))
        {
            Assert.Equal(
                $"\"{Path.GetFullPath(exePath)}\" {CrashRecoveryService.RestoreArg}",
                key?.GetValue(TestValueName) as string);
        }

        StartupService.ClearOneTimeRestoreCore(runOnceKeyPath, TestValueName);
        using (var key = Registry.CurrentUser.OpenSubKey(runOnceKeyPath, writable: false))
        {
            Assert.Null(key?.GetValue(TestValueName));
        }
    }
}
