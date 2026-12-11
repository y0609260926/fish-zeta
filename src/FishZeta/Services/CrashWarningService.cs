using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using FishZeta.Models;
using FishZeta.Resources;

namespace FishZeta.Services;

public static class CrashWarningService
{
    internal const int MaxExceptionMessageLength = 240;

    public static CrashReport BuildFromException(
        string kind,
        Exception? exception,
        int processId,
        bool desktopIconsRestored)
    {
        return new CrashReport
        {
            TimestampUtc = DateTime.UtcNow,
            Kind = string.IsNullOrWhiteSpace(kind) ? CrashReportKind.UnhandledDomainException : kind,
            ExceptionType = exception?.GetType().Name,
            ExceptionMessage = SanitizeExceptionMessage(exception?.Message),
            ProcessId = processId,
            AppVersion = AppVersionInfo.FromAssembly().FullDisplayText,
            DesktopIconsRestored = desktopIconsRestored,
            ImmediateWarningShown = false
        };
    }

    public static CrashReport BuildForAbnormalTermination(int processId, bool desktopIconsRestored)
    {
        return new CrashReport
        {
            TimestampUtc = DateTime.UtcNow,
            Kind = CrashReportKind.AbnormalTermination,
            ProcessId = processId,
            AppVersion = AppVersionInfo.FromAssembly().FullDisplayText,
            DesktopIconsRestored = desktopIconsRestored,
            ImmediateWarningShown = false
        };
    }

    public static CrashReport PrepareWatchdogReport(
        int parentPid,
        bool restoredByWatchdog,
        string? reportPath = null)
    {
        var existing = TryReadReport(reportPath);
        if (existing is not null
            && existing.ProcessId == parentPid
            && (DateTime.UtcNow - existing.TimestampUtc) <= TimeSpan.FromMinutes(5))
        {
            existing.DesktopIconsRestored = existing.DesktopIconsRestored || restoredByWatchdog;
            return existing;
        }

        return BuildForAbnormalTermination(parentPid, restoredByWatchdog);
    }

    public static bool TryWriteReport(CrashReport report, string? reportPath = null)
    {
        var path = string.IsNullOrWhiteSpace(reportPath) ? AppPaths.CrashReportFile : reportPath;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(report, FishZetaJsonContext.Default.CrashReport);
            AtomicFileWriter.WriteBytes(path, bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static CrashReport? TryReadReport(string? reportPath = null)
    {
        var path = string.IsNullOrWhiteSpace(reportPath) ? AppPaths.CrashReportFile : reportPath;
        try
        {
            if (!File.Exists(path))
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize(fs, FishZetaJsonContext.Default.CrashReport);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryDeleteReport(string? reportPath = null)
    {
        var path = string.IsNullOrWhiteSpace(reportPath) ? AppPaths.CrashReportFile : reportPath;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static CrashReport? TryConsumeReport(string? reportPath = null)
    {
        var report = TryReadReport(reportPath);
        TryDeleteReport(reportPath);
        return report;
    }

    public static string FormatWarningMessage(CrashReport report, bool isStartupReminder)
    {
        var sb = new StringBuilder();
        sb.Append(isStartupReminder ? Strings.Crash_WarningBodyStartup : Strings.Crash_WarningBodyImmediate);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine(string.Format(Strings.Crash_DetailTimeFormat, report.TimestampUtc.ToLocalTime()));

        if (!string.IsNullOrWhiteSpace(report.ExceptionType) || !string.IsNullOrWhiteSpace(report.ExceptionMessage))
        {
            var summary = !string.IsNullOrWhiteSpace(report.ExceptionType) && !string.IsNullOrWhiteSpace(report.ExceptionMessage)
                ? $"{report.ExceptionType}: {report.ExceptionMessage}"
                : report.ExceptionType ?? report.ExceptionMessage!;
            sb.Append(string.Format(Strings.Crash_DetailExceptionFormat, summary));
        }
        else
        {
            sb.Append(Strings.Crash_DetailReasonAbnormal);
        }

        return sb.ToString();
    }

    public static void OpenLogDirectory(string? logDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(logDirectory) ? AppPaths.LogsDirectory : logDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failure
        }
    }

    public static bool TryRelaunchApp(string? exePath = null)
    {
        var target = string.IsNullOrWhiteSpace(exePath) ? Environment.ProcessPath : exePath;
        if (string.IsNullOrWhiteSpace(target))
            return false;

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
            return process is not null;
        }
        catch
        {
            return false;
        }
    }

    internal static string? SanitizeExceptionMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;

        var normalized = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (normalized.Length <= MaxExceptionMessageLength)
            return normalized;

        return string.Concat(normalized.AsSpan(0, MaxExceptionMessageLength - 1), "…");
    }
}
