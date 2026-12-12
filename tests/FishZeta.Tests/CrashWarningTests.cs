using System.IO;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class CrashWarningTests
{
    [Fact]
    public void CrashReport_WriteReadConsume_RoundTripsAndDeletesFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta-crash-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportPath = Path.Combine(tempDir, "crash-report.json");

        try
        {
            var original = CrashWarningService.BuildFromException(
                CrashReportKind.UnhandledUiException,
                new InvalidOperationException("Layout engine exploded\r\nwith details"),
                processId: 4242,
                desktopIconsRestored: true);

            Assert.True(CrashWarningService.TryWriteReport(original, reportPath));
            Assert.True(File.Exists(reportPath));

            var read = CrashWarningService.TryReadReport(reportPath);
            Assert.NotNull(read);
            Assert.Equal(CrashReportKind.UnhandledUiException, read.Kind);
            Assert.Equal(nameof(InvalidOperationException), read.ExceptionType);
            Assert.Equal("Layout engine exploded  with details", read.ExceptionMessage);
            Assert.Equal(4242, read.ProcessId);
            Assert.True(read.DesktopIconsRestored);
            Assert.False(read.ImmediateWarningShown);

            var consumed = CrashWarningService.TryConsumeReport(reportPath);
            Assert.NotNull(consumed);
            Assert.False(File.Exists(reportPath));
            Assert.Null(CrashWarningService.TryReadReport(reportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryReadReport_ReturnsNull_WhenMissingOrCorrupt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta-crash-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportPath = Path.Combine(tempDir, "crash-report.json");

        try
        {
            Assert.Null(CrashWarningService.TryReadReport(reportPath));

            File.WriteAllText(reportPath, "{ not valid json");
            Assert.Null(CrashWarningService.TryReadReport(reportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PrepareWatchdogReport_ReusesMatchingManagedCrashReport_AndCreatesAbnormalOtherwise()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta-crash-wd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportPath = Path.Combine(tempDir, "crash-report.json");

        try
        {
            var managed = CrashWarningService.BuildFromException(
                CrashReportKind.UnhandledDomainException,
                new ArgumentException("Bad state"),
                processId: 7777,
                desktopIconsRestored: false);
            Assert.True(CrashWarningService.TryWriteReport(managed, reportPath));

            var merged = CrashWarningService.PrepareWatchdogReport(parentPid: 7777, restoredByWatchdog: true, reportPath);
            Assert.Equal(CrashReportKind.UnhandledDomainException, merged.Kind);
            Assert.Equal(nameof(ArgumentException), merged.ExceptionType);
            Assert.True(merged.DesktopIconsRestored);

            var abnormal = CrashWarningService.PrepareWatchdogReport(parentPid: 9999, restoredByWatchdog: true, reportPath);
            Assert.Equal(CrashReportKind.AbnormalTermination, abnormal.Kind);
            Assert.Null(abnormal.ExceptionType);
            Assert.Equal(9999, abnormal.ProcessId);
            Assert.True(abnormal.DesktopIconsRestored);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SanitizeExceptionMessage_TruncatesLongMessagesAndStripsNewlines()
    {
        Assert.Null(CrashWarningService.SanitizeExceptionMessage(null));
        Assert.Null(CrashWarningService.SanitizeExceptionMessage("   "));

        var longMsg = new string('A', CrashWarningService.MaxExceptionMessageLength + 50);
        var sanitized = CrashWarningService.SanitizeExceptionMessage(longMsg);
        Assert.NotNull(sanitized);
        Assert.Equal(CrashWarningService.MaxExceptionMessageLength, sanitized.Length);
        Assert.EndsWith("…", sanitized);
    }

    [Fact]
    public void FormatWarningMessage_FormatsManagedAndAbnormalReports()
    {
        var managed = new CrashReport
        {
            TimestampUtc = new DateTime(2026, 12, 11, 15, 0, 0, DateTimeKind.Utc),
            Kind = CrashReportKind.UnhandledUiException,
            ExceptionType = nameof(NullReferenceException),
            ExceptionMessage = "Object reference not set"
        };

        var immediateText = CrashWarningService.FormatWarningMessage(managed, isStartupReminder: false);
        Assert.Contains(Strings.Crash_WarningBodyImmediate, immediateText);
        Assert.Contains("NullReferenceException: Object reference not set", immediateText);

        var abnormal = new CrashReport
        {
            TimestampUtc = new DateTime(2026, 12, 11, 15, 0, 0, DateTimeKind.Utc),
            Kind = CrashReportKind.AbnormalTermination
        };

        var startupText = CrashWarningService.FormatWarningMessage(abnormal, isStartupReminder: true);
        Assert.Contains(Strings.Crash_WarningBodyStartup, startupText);
        Assert.Contains(Strings.Crash_DetailReasonAbnormal, startupText);
    }

    [Fact]
    public void FluentMessageBox_ResolveCustomButtonSpecs_MapsStylesAndDefaults()
    {
        var specs = FluentMessageBox.ResolveCustomButtonSpecs(
        [
            new FluentDialogAction("close", "Close", IsCancel: true),
            new FluentDialogAction("logs", "Open Logs", CloseOnClick: false),
            new FluentDialogAction("restart", "Restart", IsPrimary: true, IsDefault: true),
            new FluentDialogAction("danger", "Reset", IsDanger: true)
        ]);

        Assert.Equal(4, specs.Count);
        Assert.Equal("FluentSecondaryButtonStyle", specs[0].StyleResourceKey);
        Assert.True(specs[0].IsCancel);
        Assert.Equal("FluentSecondaryButtonStyle", specs[1].StyleResourceKey);
        Assert.Equal("FluentPrimaryButtonStyle", specs[2].StyleResourceKey);
        Assert.True(specs[2].IsDefault);
        Assert.Equal("FluentDangerButtonStyle", specs[3].StyleResourceKey);
    }

    [Fact]
    public void TryConsumePendingCrashReport_SynthesizesReportFromStaleSession_WhenNoCrashReportExists()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta-session-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportPath = Path.Combine(tempDir, "crash-report.json");
        var sessionPath = Path.Combine(tempDir, "session-active.json");

        try
        {
            // Clean startup: no report, no stale session
            Assert.Null(CrashWarningService.TryConsumePendingCrashReport(reportPath, sessionPath));

            // Simulate abnormal exit where watchdog also died: only stale session marker remains
            Assert.True(CrashWarningService.TryWriteActiveSession(processId: 5150, sessionPath));
            var synthesized = CrashWarningService.TryConsumePendingCrashReport(reportPath, sessionPath);
            Assert.NotNull(synthesized);
            Assert.Equal(CrashReportKind.AbnormalTermination, synthesized.Kind);
            Assert.Equal(5150, synthesized.ProcessId);
            Assert.False(synthesized.ImmediateWarningShown);
            Assert.False(File.Exists(sessionPath));

            // Clean exit clears session marker -> next startup sees nothing
            Assert.True(CrashWarningService.TryWriteActiveSession(processId: 6160, sessionPath));
            Assert.True(CrashWarningService.TryClearActiveSession(sessionPath));
            Assert.Null(CrashWarningService.TryConsumePendingCrashReport(reportPath, sessionPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HasUncleanExitEvidenceForParent_MatchesCrashReportOrSessionMarker()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta-evidence-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportPath = Path.Combine(tempDir, "crash-report.json");
        var sessionPath = Path.Combine(tempDir, "session-active.json");

        try
        {
            Assert.False(CrashWarningService.HasUncleanExitEvidenceForParent(1234, reportPath, sessionPath));

            Assert.True(CrashWarningService.TryWriteActiveSession(1234, sessionPath));
            Assert.True(CrashWarningService.HasUncleanExitEvidenceForParent(1234, reportPath, sessionPath));
            Assert.False(CrashWarningService.HasUncleanExitEvidenceForParent(9999, reportPath, sessionPath));

            Assert.True(CrashWarningService.TryClearActiveSession(sessionPath));
            var report = CrashWarningService.BuildFromException(
                CrashReportKind.UnhandledUiException,
                new InvalidOperationException("Startup crash"),
                processId: 4321,
                desktopIconsRestored: true);
            Assert.True(CrashWarningService.TryWriteReport(report, reportPath));

            Assert.True(CrashWarningService.HasUncleanExitEvidenceForParent(4321, reportPath, sessionPath));
            Assert.False(CrashWarningService.HasUncleanExitEvidenceForParent(1234, reportPath, sessionPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CrashWarningCliArgs_ParseValidAndRejectInvalid()
    {
        Assert.True(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "4242"], out var pid));
        Assert.Equal(4242, pid);

        var parsed = CliCommandService.Parse(["--crash-warning", "4242"]);
        Assert.Equal(CliMode.CrashWarning, parsed.Mode);
        Assert.Equal(4242, parsed.ParentPid);

        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning"], out _));
        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "0"], out _));
        Assert.False(CrashRecoveryService.TryParseCrashWarningArgs(["--crash-warning", "abc"], out _));
    }
}
