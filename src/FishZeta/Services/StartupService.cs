using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace FishZeta.Services;

public static class StartupService
{
    private const string DefaultRunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string DefaultRunOnceKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string DefaultStartupApprovedRunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string DefaultValueName = "FishZeta";
    private const string DefaultOneTimeRestoreValueName = "FishZetaRestore";

    public static bool IsEnabled(ILogger? logger = null)
        => IsEnabledCore(
            DefaultRunKeyPath,
            DefaultStartupApprovedRunKeyPath,
            DefaultValueName,
            Environment.ProcessPath,
            logger);

    public static bool SetEnabled(bool enabled, ILogger? logger = null)
        => SetEnabledCore(
            enabled,
            DefaultRunKeyPath,
            DefaultStartupApprovedRunKeyPath,
            DefaultValueName,
            Environment.ProcessPath,
            logger);

    /// <summary>
    /// If startup is registered and not disabled by Windows StartupApproved, but points to a moved/deleted
    /// executable (common for portable builds), updates the registry entry to the current executable path.
    /// </summary>
    public static bool RepairStalePathIfNeeded(ILogger? logger = null)
        => RepairStalePathIfNeededCore(
            DefaultRunKeyPath,
            DefaultStartupApprovedRunKeyPath,
            DefaultValueName,
            Environment.ProcessPath,
            logger);

    public static bool ScheduleOneTimeRestore(ILogger? logger = null)
        => ScheduleOneTimeRestoreCore(
            DefaultRunOnceKeyPath,
            DefaultOneTimeRestoreValueName,
            Environment.ProcessPath,
            logger);

    public static void ClearOneTimeRestore(ILogger? logger = null)
        => ClearOneTimeRestoreCore(
            DefaultRunOnceKeyPath,
            DefaultOneTimeRestoreValueName,
            logger);

    internal static bool IsEnabledCore(
        string runKeyPath,
        string startupApprovedKeyPath,
        string valueName,
        string? currentExePath,
        ILogger? logger = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false);
            var rawCommand = key?.GetValue(valueName) as string;
            var registeredPath = TryExtractExecutablePath(rawCommand);
            if (string.IsNullOrWhiteSpace(registeredPath))
                return false;

            if (IsDisabledByStartupApproved(startupApprovedKeyPath, valueName))
                return false;

            if (string.IsNullOrWhiteSpace(currentExePath))
                return false;

            return PathsEqual(registeredPath, currentExePath) && File.Exists(registeredPath);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled: false);
            return false;
        }
    }

    internal static bool SetEnabledCore(
        bool enabled,
        string runKeyPath,
        string startupApprovedKeyPath,
        string valueName,
        string? currentExePath,
        ILogger? logger = null)
    {
        try
        {
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                    return false;

                var fullExePath = Path.GetFullPath(currentExePath);
                using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
                if (key is null)
                    return false;

                key.SetValue(valueName, $"\"{fullExePath}\"", RegistryValueKind.String);
                ClearStartupApprovedOverride(startupApprovedKeyPath, valueName);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
                key?.DeleteValue(valueName, throwOnMissingValue: false);
                ClearStartupApprovedOverride(startupApprovedKeyPath, valueName);
            }

            return true;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled);
            return false;
        }
    }

    internal static bool RepairStalePathIfNeededCore(
        string runKeyPath,
        string startupApprovedKeyPath,
        string valueName,
        string? currentExePath,
        ILogger? logger = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                return false;

            using var readKey = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false);
            var rawCommand = readKey?.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(rawCommand))
                return false;

            if (IsDisabledByStartupApproved(startupApprovedKeyPath, valueName))
                return false;

            var registeredPath = TryExtractExecutablePath(rawCommand);
            var fullCurrentPath = Path.GetFullPath(currentExePath);

            if (PathsEqual(registeredPath, fullCurrentPath))
                return false;

            // If another existing copy is intentionally registered, do not hijack it.
            if (!string.IsNullOrWhiteSpace(registeredPath) && File.Exists(registeredPath))
                return false;

            using var writeKey = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
            if (writeKey is null)
                return false;

            writeKey.SetValue(valueName, $"\"{fullCurrentPath}\"", RegistryValueKind.String);
            if (logger is not null)
                LogMessages.LogStartupPathRepaired(logger, registeredPath ?? rawCommand, fullCurrentPath);
            return true;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled: true);
            return false;
        }
    }

    internal static bool ScheduleOneTimeRestoreCore(
        string runOnceKeyPath,
        string valueName,
        string? currentExePath,
        ILogger? logger = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                return false;

            var fullExePath = Path.GetFullPath(currentExePath);
            using var key = Registry.CurrentUser.CreateSubKey(runOnceKeyPath, writable: true);
            if (key is null)
                return false;

            key.SetValue(valueName, $"\"{fullExePath}\" {CrashRecoveryService.RestoreArg}", RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled: true);
            return false;
        }
    }

    internal static void ClearOneTimeRestoreCore(
        string runOnceKeyPath,
        string valueName,
        ILogger? logger = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runOnceKeyPath, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled: false);
        }
    }

    internal static bool IsDisabledByStartupApproved(string startupApprovedKeyPath, string valueName)
    {
        using var approvedKey = Registry.CurrentUser.OpenSubKey(startupApprovedKeyPath, writable: false);
        if (approvedKey?.GetValue(valueName) is byte[] data && data.Length > 0)
        {
            // Windows StartupApproved uses even first byte (0x02, 0x06) for enabled
            // and odd first byte (0x03, 0x07, 0x01) for disabled in Task Manager / Settings.
            return (data[0] & 0x01) != 0;
        }

        return false;
    }

    private static void ClearStartupApprovedOverride(string startupApprovedKeyPath, string valueName)
    {
        using var approvedKey = Registry.CurrentUser.OpenSubKey(startupApprovedKeyPath, writable: true);
        approvedKey?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    internal static string? TryExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var trimmed = commandLine.Trim();
        if (trimmed[0] == '"')
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 1)
                return trimmed[1..closingQuote].Trim();

            var unquoted = trimmed.Trim('"').Trim();
            return string.IsNullOrWhiteSpace(unquoted) ? null : unquoted;
        }

        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx >= 0)
        {
            var endIdx = exeIdx + 4;
            if (endIdx == trimmed.Length || char.IsWhiteSpace(trimmed[endIdx]))
                return trimmed[..endIdx];
        }

        var firstSpace = trimmed.IndexOfAny([' ', '\t']);
        return firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
