using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed record UpdateApplyResult(
    bool Success,
    bool RolledBack,
    int FilesCopied,
    string? ErrorMessage = null);

public static class UpdateApplierService
{
    public const string ApplyUpdateArg = "--apply-update";

    public static bool TryParseApplyUpdateArgs(
        string[] args,
        out int parentPid,
        out string sourceDir,
        out string targetDir)
    {
        parentPid = 0;
        sourceDir = string.Empty;
        targetDir = string.Empty;

        if (args.Length < 7 || !args[0].Equals(ApplyUpdateArg, StringComparison.OrdinalIgnoreCase))
            return false;

        for (var i = 1; i < args.Length - 1; i++)
        {
            var flag = args[i];
            var value = args[i + 1];
            if (flag.Equals("--pid", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, out parentPid) || parentPid < 0)
                    return false;
                i++;
            }
            else if (flag.Equals("--source", StringComparison.OrdinalIgnoreCase))
            {
                sourceDir = value;
                i++;
            }
            else if (flag.Equals("--target", StringComparison.OrdinalIgnoreCase))
            {
                targetDir = value;
                i++;
            }
        }

        return !string.IsNullOrWhiteSpace(sourceDir) && !string.IsNullOrWhiteSpace(targetDir);
    }

    public static UpdateApplyResult Run(
        int parentPid,
        string sourceDir,
        string targetDir,
        bool relaunchApp = true,
        ILogger? logger = null,
        string? backupRootDir = null,
        int waitParentTimeoutMs = 15000,
        int maxCopyAttempts = 8,
        int retryDelayMs = 250)
    {
        var log = logger ?? NullLogger.Instance;

        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(targetDir))
            return new UpdateApplyResult(false, false, 0, "Invalid source or target directory.");

        string fullSource;
        string fullTarget;
        try
        {
            fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            return new UpdateApplyResult(false, false, 0, ex.Message);
        }

        if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
            return new UpdateApplyResult(false, false, 0, "Source and target directories must differ.");

        if (!Directory.Exists(fullSource))
            return new UpdateApplyResult(false, false, 0, $"Source directory not found: {fullSource}");

        var stagedExe = Path.Combine(fullSource, "FishZeta.exe");
        if (!File.Exists(stagedExe))
            return new UpdateApplyResult(false, false, 0, "Staged update does not contain FishZeta.exe.");

        Directory.CreateDirectory(fullTarget);

        if (parentPid > 0)
        {
            WaitForProcessExit(parentPid, waitParentTimeoutMs);
            // Allow WatchdogHost a brief moment to observe graceful exit and release handles.
            Thread.Sleep(250);
        }

        var updatesRoot = !string.IsNullOrWhiteSpace(backupRootDir)
            ? backupRootDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FishZeta", "Updates");
        var backupDir = Path.Combine(updatesRoot, $"backup-{DateTime.UtcNow:yyyyMMdd_HHmmss}-{Guid.NewGuid():N}");

        var backedUpRelativePaths = new List<string>();
        var newlyAddedRelativePaths = new List<string>();
        var copiedCount = 0;

        try
        {
            Directory.CreateDirectory(backupDir);
            var sourceFiles = Directory.GetFiles(fullSource, "*", SearchOption.AllDirectories);

            foreach (var srcFile in sourceFiles)
            {
                var relPath = Path.GetRelativePath(fullSource, srcFile);
                var destFile = Path.Combine(fullTarget, relPath);
                var destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                if (File.Exists(destFile))
                {
                    var backupFile = Path.Combine(backupDir, relPath);
                    var backupSubDir = Path.GetDirectoryName(backupFile);
                    if (!string.IsNullOrEmpty(backupSubDir))
                        Directory.CreateDirectory(backupSubDir);

                    CopyWithRetry(destFile, backupFile, maxCopyAttempts, retryDelayMs);
                    backedUpRelativePaths.Add(relPath);
                }
                else
                {
                    newlyAddedRelativePaths.Add(relPath);
                }

                CopyWithRetry(srcFile, destFile, maxCopyAttempts, retryDelayMs);
                copiedCount++;
            }

            LogMessages.LogUpdateApplySucceeded(log, copiedCount, fullTarget);
            TryDeleteDirectory(backupDir);

            if (relaunchApp)
            {
                var targetExe = Path.Combine(fullTarget, "FishZeta.exe");
                if (File.Exists(targetExe))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = targetExe,
                        Arguments = $"--wait-pid {Environment.ProcessId}",
                        WorkingDirectory = fullTarget,
                        UseShellExecute = false
                    });
                }
            }

            return new UpdateApplyResult(true, false, copiedCount);
        }
        catch (Exception ex)
        {
            var rolledBack = TryRollback(fullTarget, backupDir, backedUpRelativePaths, newlyAddedRelativePaths, maxCopyAttempts, retryDelayMs);
            LogMessages.LogUpdateApplyFailed(log, ex, fullTarget, rolledBack);
            TryDeleteDirectory(backupDir);
            return new UpdateApplyResult(false, rolledBack, copiedCount, ex.Message);
        }
    }

    private static void WaitForProcessExit(int pid, int timeoutMs)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.WaitForExit(timeoutMs);
        }
        catch
        {
            // Parent process already exited.
        }
    }

    private static void CopyWithRetry(string sourceFile, string destFile, int maxAttempts, int retryDelayMs)
    {
        var attempts = Math.Max(1, maxAttempts);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                File.Copy(sourceFile, destFile, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < attempts && (ex is IOException || ex is UnauthorizedAccessException))
            {
                Thread.Sleep(Math.Max(20, retryDelayMs));
            }
        }
    }

    private static bool TryRollback(
        string targetDir,
        string backupDir,
        IReadOnlyList<string> backedUpRelativePaths,
        IReadOnlyList<string> newlyAddedRelativePaths,
        int maxAttempts,
        int retryDelayMs)
    {
        var allRestored = true;

        foreach (var relPath in newlyAddedRelativePaths)
        {
            var addedFile = Path.Combine(targetDir, relPath);
            try
            {
                if (File.Exists(addedFile))
                    File.Delete(addedFile);
            }
            catch
            {
                allRestored = false;
            }
        }

        foreach (var relPath in backedUpRelativePaths)
        {
            var backupFile = Path.Combine(backupDir, relPath);
            var targetFile = Path.Combine(targetDir, relPath);
            try
            {
                if (File.Exists(backupFile))
                    CopyWithRetry(backupFile, targetFile, maxAttempts, retryDelayMs);
            }
            catch
            {
                allRestored = false;
            }
        }

        return allRestored;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; next startup also sweeps stale artifacts.
        }
    }
}
