using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace FishZeta.Services;

public static class StartupService
{
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FishZeta";

    public static bool IsEnabled(ILogger? logger = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogStartupRegistryFailed(logger, ex, enabled: false);
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, ILogger? logger = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
                return false;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return false;

                key.SetValue(ValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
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
}
