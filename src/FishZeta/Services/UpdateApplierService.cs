using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace FishZeta.Services;

public sealed record UpdateApplyResult(
    bool Success,
    bool RolledBack,
    int FilesCopied,
    string? ErrorMessage = null,
    int FilesDeleted = 0);

public static class UpdateApplierService
{
    public const string ApplyUpdateArg = "--apply-update";
    public const string DeltaArg = "--delta";
    public const string DeleteListArg = "--delete-list";

    public static bool TryParseApplyUpdateArgs(
        string[] args,
        out int parentPid,
        out string sourceDir,
        out string targetDir,
        out bool isDeltaPatch,
        out string? deleteListPath)
    {
        parentPid = 0;
        sourceDir = string.Empty;
        targetDir = string.Empty;
        isDeltaPatch = false;
        deleteListPath = null;

        if (args.Length < 7 || !args[0].Equals(ApplyUpdateArg, StringComparison.OrdinalIgnoreCase))
            return false;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag.Equals(DeltaArg, StringComparison.OrdinalIgnoreCase))
            {
                isDeltaPatch = true;
                continue;
            }

            if (i + 1 >= args.Length)
                continue;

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
            else if (flag.Equals(DeleteListArg, StringComparison.OrdinalIgnoreCase))
            {
                deleteListPath = value;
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
        int retryDelayMs = 250,
        bool isDeltaPatch = false,
        string? deleteListPath = null)
    {
        var log = logger ?? NullLogger.Instance;

        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(targetDir))
        {
            const string msg = "Invalid source or target directory.";
            LogMessages.LogUpdateApplyAborted(log, msg);
            return new UpdateApplyResult(false, false, 0, msg);
        }

        string fullSource;
        string fullTarget;
        try
        {
            fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            LogMessages.LogUpdateApplyAborted(log, ex.Message);
            return new UpdateApplyResult(false, false, 0, ex.Message);
        }

        if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase)
            || FileOperationHelper.IsSameOrSubPath(fullSource, fullTarget)
            || FileOperationHelper.IsSameOrSubPath(fullTarget, fullSource))
        {
            const string msg = "Source and target directories must not overlap.";
            LogMessages.LogUpdateApplyAborted(log, msg);
            return new UpdateApplyResult(false, false, 0, msg);
        }

        if (!Directory.Exists(fullSource))
        {
            var msg = $"Source directory not found: {fullSource}";
            LogMessages.LogUpdateApplyAborted(log, msg);
            return new UpdateApplyResult(false, false, 0, msg);
        }

        if (!isDeltaPatch)
        {
            var stagedExe = Path.Combine(fullSource, "FishZeta.exe");
            if (!File.Exists(stagedExe))
            {
                const string msg = "Staged update does not contain FishZeta.exe.";
                LogMessages.LogUpdateApplyAborted(log, msg);
                return new UpdateApplyResult(false, false, 0, msg);
            }
        }

        Directory.CreateDirectory(fullTarget);

        if (parentPid > 0)
        {
            if (!WaitForProcessExit(parentPid, waitParentTimeoutMs))
            {
                var msg = $"Timed out waiting for parent process ({parentPid}) to exit.";
                LogMessages.LogUpdateApplyAborted(log, msg);
                return new UpdateApplyResult(false, false, 0, msg);
            }
            // Allow WatchdogHost a brief moment to observe graceful exit and release handles.
            Thread.Sleep(250);
        }

        var updatesRoot = !string.IsNullOrWhiteSpace(backupRootDir)
            ? backupRootDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FishZeta", "Updates");
        var backupDir = Path.Combine(updatesRoot, $"backup-{DateTime.UtcNow:yyyyMMdd_HHmmss}-{Guid.NewGuid():N}");

        var backedUpRelativePaths = new List<string>();
        var backedUpSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyAddedRelativePaths = new List<string>();
        var copiedCount = 0;
        var deletedCount = 0;

        try
        {
            Directory.CreateDirectory(backupDir);
            var fullTargetWithSep = fullTarget + Path.DirectorySeparatorChar;

            // 1. Delete obsolete files specified by delta patch (backed up first for atomic rollback).
            if (!string.IsNullOrWhiteSpace(deleteListPath))
            {
                if (!File.Exists(deleteListPath))
                    throw new FileNotFoundException($"Delta delete list file not found: {deleteListPath}", deleteListPath);

                var lines = File.ReadAllLines(deleteListPath);
                foreach (var rawLine in lines)
                {
                    var relPath = rawLine.Trim();
                    if (string.IsNullOrEmpty(relPath))
                        continue;

                    if (!TryResolveSafeChildPath(fullTargetWithSep, relPath, out var targetFile))
                        throw new InvalidDataException($"Unsafe delete path in update manifest: {relPath}");

                    if (!File.Exists(targetFile))
                        continue;

                    BackupFileOnce(targetFile, relPath, backupDir, backedUpSet, backedUpRelativePaths, maxCopyAttempts, retryDelayMs);
                    DeleteWithRetry(targetFile, maxCopyAttempts, retryDelayMs);
                    deletedCount++;
                }
            }

            // 2. Copy new/updated files from staging directory into target directory.
            var sourceFiles = Directory.GetFiles(fullSource, "*", SearchOption.AllDirectories);
            var sourceRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shouldPruneSelfContainedRuntime = !isDeltaPatch
                && IsSelfContainedDirectory(fullTarget)
                && !IsSelfContainedDirectory(fullSource);

            foreach (var srcFile in sourceFiles)
            {
                var relPath = Path.GetRelativePath(fullSource, srcFile);
                sourceRelPaths.Add(relPath);
                var destFile = Path.Combine(fullTarget, relPath);
                var destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                if (File.Exists(destFile))
                {
                    BackupFileOnce(destFile, relPath, backupDir, backedUpSet, backedUpRelativePaths, maxCopyAttempts, retryDelayMs);
                }
                else if (!backedUpSet.Contains(relPath))
                {
                    newlyAddedRelativePaths.Add(relPath);
                }

                CopyWithRetry(srcFile, destFile, maxCopyAttempts, retryDelayMs);
                copiedCount++;
            }

            // 3. When applying a full package, remove obsolete files so old runtime/bundled/satellite artifacts do not linger.
            //    - Self-contained -> framework-dependent: prune all files absent from the new package (except companion files).
            //    - Framework-dependent -> framework-dependent: prune only known obsolete bundled or satellite resource files.
            if (!isDeltaPatch)
            {
                var existingTargetFiles = Directory.GetFiles(fullTarget, "*", SearchOption.AllDirectories);
                foreach (var targetFile in existingTargetFiles)
                {
                    var relPath = Path.GetRelativePath(fullTarget, targetFile);
                    if (sourceRelPaths.Contains(relPath) || IsPreservedCompanionFile(relPath))
                        continue;

                    if (!shouldPruneSelfContainedRuntime && !IsObsoleteLegacyArtifact(relPath))
                        continue;

                    BackupFileOnce(targetFile, relPath, backupDir, backedUpSet, backedUpRelativePaths, maxCopyAttempts, retryDelayMs);
                    DeleteWithRetry(targetFile, maxCopyAttempts, retryDelayMs);
                    deletedCount++;
                }
            }

            if (deletedCount > 0)
            {
                TryRemoveEmptySubdirectories(fullTarget);
            }

            LogMessages.LogUpdateApplySucceeded(log, copiedCount, fullTarget);
            TryDeleteDirectory(backupDir);

            if (relaunchApp)
            {
                NotifyShellIconCache();
                var targetExe = Path.Combine(fullTarget, "FishZeta.exe");
                if (File.Exists(targetExe))
                {
                    if (IsCurrentProcessElevated())
                    {
                        // De-elevate via Explorer so relaunched FishZeta runs at medium integrity (preserving Explorer drag-and-drop / UIPI)
                        using var relaunched = Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"\"{targetExe}\"",
                            WorkingDirectory = fullTarget,
                            UseShellExecute = false
                        });
                    }
                    else
                    {
                        using var relaunched = Process.Start(new ProcessStartInfo
                        {
                            FileName = targetExe,
                            Arguments = $"--wait-pid {Environment.ProcessId}",
                            WorkingDirectory = fullTarget,
                            UseShellExecute = false
                        });
                    }
                }
            }

            return new UpdateApplyResult(true, false, copiedCount, FilesDeleted: deletedCount);
        }
        catch (Exception ex)
        {
            var rolledBack = TryRollback(fullTarget, backupDir, backedUpRelativePaths, newlyAddedRelativePaths, maxCopyAttempts, retryDelayMs);
            LogMessages.LogUpdateApplyFailed(log, ex, fullTarget, rolledBack);
            if (rolledBack)
                TryDeleteDirectory(backupDir);
            return new UpdateApplyResult(false, rolledBack, copiedCount, ex.Message, deletedCount);
        }
    }

    private static unsafe void NotifyShellIconCache()
    {
        try
        {
            PInvoke.SHChangeNotify(
                SHCNE_ID.SHCNE_ASSOCCHANGED,
                SHCNF_FLAGS.SHCNF_IDLIST | SHCNF_FLAGS.SHCNF_FLUSHNOWAIT,
                null,
                null);
        }
        catch
        {
            // Non-fatal if Explorer shell is unavailable
        }
    }

    internal static bool TryResolveSafeChildPath(string fullRootWithSep, string relativePath, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;

        try
        {
            var candidate = Path.GetFullPath(Path.Combine(fullRootWithSep, relativePath));
            if (!candidate.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                return false;

            resolvedFullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void BackupFileOnce(
        string sourceTargetFile,
        string relPath,
        string backupDir,
        HashSet<string> backedUpSet,
        List<string> backedUpList,
        int maxAttempts,
        int retryDelayMs)
    {
        if (!backedUpSet.Add(relPath))
            return;

        var backupFile = Path.Combine(backupDir, relPath);
        var backupSubDir = Path.GetDirectoryName(backupFile);
        if (!string.IsNullOrEmpty(backupSubDir))
            Directory.CreateDirectory(backupSubDir);

        CopyWithRetry(sourceTargetFile, backupFile, maxAttempts, retryDelayMs);
        backedUpList.Add(relPath);
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.WaitForExit(timeoutMs);
        }
        catch
        {
            // Parent process already exited.
            return true;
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
                if (ex is UnauthorizedAccessException)
                    TryClearReadOnly(destFile);
                Thread.Sleep(Math.Max(20, retryDelayMs));
            }
        }
    }

    private static void DeleteWithRetry(string filePath, int maxAttempts, int retryDelayMs)
    {
        var attempts = Math.Max(1, maxAttempts);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
                return;
            }
            catch (Exception ex) when (attempt < attempts && (ex is IOException || ex is UnauthorizedAccessException))
            {
                if (ex is UnauthorizedAccessException)
                    TryClearReadOnly(filePath);
                Thread.Sleep(Math.Max(20, retryDelayMs));
            }
        }
    }

    private static void TryClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // Ignore attribute clear failures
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
                {
                    var targetSubDir = Path.GetDirectoryName(targetFile);
                    if (!string.IsNullOrEmpty(targetSubDir))
                        Directory.CreateDirectory(targetSubDir);
                    CopyWithRetry(backupFile, targetFile, maxAttempts, retryDelayMs);
                }
            }
            catch
            {
                allRestored = false;
            }
        }

        return allRestored;
    }

    internal static bool IsSelfContainedDirectory(string directoryPath)
    {
        if (File.Exists(Path.Combine(directoryPath, "hostfxr.dll"))
            || File.Exists(Path.Combine(directoryPath, "coreclr.dll")))
        {
            return true;
        }

        var runtimeConfigPath = Path.Combine(directoryPath, "FishZeta.runtimeconfig.json");
        if (!File.Exists(runtimeConfigPath))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            return doc.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions)
                && runtimeOptions.TryGetProperty("includedFrameworks", out var included)
                && included.ValueKind == JsonValueKind.Array
                && included.GetArrayLength() > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPreservedCompanionFile(string relativePath)
        => string.Equals(relativePath, "FishZetaLauncher.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsObsoleteLegacyArtifact(string relativePath)
    {
        if (string.Equals(relativePath, "FishZeta.dll", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativePath, "FishZeta.runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativePath, "FishZeta.deps.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            && (string.Equals(parts[1], "System.CommandLine.resources.dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parts[1], "FishZeta.resources.dll", StringComparison.OrdinalIgnoreCase));
    }

    private static void TryRemoveEmptySubdirectories(string rootDir)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(rootDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(static d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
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
