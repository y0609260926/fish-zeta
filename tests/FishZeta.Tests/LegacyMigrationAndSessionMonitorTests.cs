using System.IO;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class LegacyMigrationAndSessionMonitorTests
{
    [Fact]
    public void LegacyHiddenAttributeMigration_EmptyHiddenMap_ClearsOrphanNativeIconPositions()
    {
        var config = ConfigService.CreateDefaultConfig();
        config.NativeIconPositions[@"C:\Users\Test\Desktop\Stale.lnk"] = new DesktopIconPos { X = 100, Y = 200 };

        var restored = LegacyHiddenAttributeMigration.CleanUpIfNeeded(config, notifyShell: false);

        Assert.Equal(0, restored);
        Assert.Empty(config.NativeIconPositions);
    }

    [Fact]
    public void CrashRecoveryService_RunStandaloneRestore_CleansLegacyHiddenFilesAndPersistsConfig()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fishzeta_standalone_restore_{Guid.NewGuid():N}");
        var fakeDesktop = Path.Combine(tempRoot, "Desktop");
        var configPath = Path.Combine(tempRoot, "config.json");
        Directory.CreateDirectory(fakeDesktop);

        try
        {
            var filePath = Path.Combine(fakeDesktop, "App.lnk");
            File.WriteAllText(filePath, "shortcut");
            var origAttrs = File.GetAttributes(filePath);
            File.SetAttributes(filePath, origAttrs | FileAttributes.Hidden);

            var cfgService = new ConfigService(configPath);
            var cfg = ConfigService.CreateDefaultConfig();
            cfg.NativeHiddenAttributes[filePath] = (int)origAttrs;
            cfg.NativeIconPositions[filePath] = new DesktopIconPos { X = 640, Y = 420 };
            cfgService.Save(cfg);

            var restored = CrashRecoveryService.RunStandaloneRestore(
                customConfigPath: configPath,
                notifyShell: false);

            Assert.True(restored);
            Assert.True((File.GetAttributes(filePath) & FileAttributes.Hidden) == 0);

            var reloaded = cfgService.Load();
            Assert.Empty(reloaded.NativeHiddenAttributes);
            Assert.Empty(reloaded.NativeIconPositions);

            // Second run is an idempotent no-op
            Assert.False(CrashRecoveryService.RunStandaloneRestore(
                customConfigPath: configPath,
                notifyShell: false));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrashRecoveryService_TryParseWatchdogArgs_ParsesValidAndRejectsInvalidArgs()
    {
        Assert.True(CrashRecoveryService.TryParseWatchdogArgs(
            ["--watchdog", "1234", @"Local\Ev1"],
            out var pid,
            out var ev));
        Assert.Equal(1234, pid);
        Assert.Equal(@"Local\Ev1", ev);

        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--restore"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "0", @"Local\Ev1"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "abc", @"Local\Ev1"], out _, out _));
        Assert.False(CrashRecoveryService.TryParseWatchdogArgs(["--watchdog", "12", ""], out _, out _));
    }

    [Fact]
    public void CrashRecoveryService_TryParseCrashWarningArgs_ParsesValidAndRejectsInvalidArgs()
    {
        Assert.True(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "9876"], out var pid));
        Assert.Equal(9876, pid);

        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning"], out _));
        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "0"], out _));
        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "abc"], out _));
    }

    [Fact]
    public void SessionEndMonitor_QueryEndSessionAndCancelledEndSession_InvokeExpectedCallbacks()
    {
        const int WmQueryEndSession = 0x0011;
        const int WmEndSession = 0x0016;
        const int WmNull = 0x0000;

        System.Windows.ReasonSessionEnding? queriedReason = null;
        var cancelled = 0;
        var ended = 0;

        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmQueryEndSession,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out var queryResult,
            onQueryEndSession: r => queriedReason = r,
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(new IntPtr(1), queryResult);
        Assert.Equal(System.Windows.ReasonSessionEnding.Shutdown, queriedReason);
        Assert.Equal(0, cancelled);
        Assert.Equal(0, ended);

        // wParam == 0 indicates shutdown was cancelled by user or another app
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out var cancelResult,
            onQueryEndSession: _ => Assert.Fail("Unexpected query callback"),
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(IntPtr.Zero, cancelResult);
        Assert.Equal(1, cancelled);
        Assert.Equal(0, ended);

        Assert.False(SessionEndMonitor.TryHandleWindowMessage(
            WmNull,
            IntPtr.Zero,
            IntPtr.Zero,
            _ => ended++,
            out _,
            onQueryEndSession: _ => Assert.Fail("Unexpected query callback"),
            onSessionEndCancelled: () => cancelled++));
        Assert.Equal(1, cancelled);
        Assert.Equal(0, ended);
    }

    [Fact]
    public void SessionEndMonitor_ConfirmedEndSession_ReportsShutdownOrLogoffReason()
    {
        const int WmEndSession = 0x0016;

        System.Windows.ReasonSessionEnding? shutdownReason = null;
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            IntPtr.Zero,
            r => shutdownReason = r,
            out var res1));
        Assert.Equal(IntPtr.Zero, res1);
        Assert.Equal(System.Windows.ReasonSessionEnding.Shutdown, shutdownReason);

        System.Windows.ReasonSessionEnding? logoffReason = null;
        var logoffLParam = unchecked((IntPtr)(long)0x80000000UL);
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            logoffLParam,
            r => logoffReason = r,
            out var res2));
        Assert.Equal(IntPtr.Zero, res2);
        Assert.Equal(System.Windows.ReasonSessionEnding.Logoff, logoffReason);

        System.Windows.ReasonSessionEnding? signExtendedLogoffReason = null;
        var signExtendedLParam = unchecked((IntPtr)(long)0xFFFFFFFF80000000UL);
        Assert.True(SessionEndMonitor.TryHandleWindowMessage(
            WmEndSession,
            new IntPtr(1),
            signExtendedLParam,
            r => signExtendedLogoffReason = r,
            out _));
        Assert.Equal(System.Windows.ReasonSessionEnding.Logoff, signExtendedLogoffReason);
    }
}
