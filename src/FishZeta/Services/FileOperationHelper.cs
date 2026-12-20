using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace FishZeta.Services;

internal static unsafe class FileOperationHelper
{
    private static readonly Guid ClsidFileOperation = new("3AD05575-8857-4850-9277-11B85BDB8E09");

    public static string TrimTrailingSeparators(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool IsSameOrSubPath(string parentDir, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var fullParent = TrimTrailingSeparators(Path.GetFullPath(parentDir.Trim()));
            var fullCandidate = TrimTrailingSeparators(Path.GetFullPath(candidatePath.Trim()));

            if (fullCandidate.Equals(fullParent, StringComparison.OrdinalIgnoreCase))
                return true;

            var prefix = fullParent + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static Task<List<string>> CopyEntriesAsync(
        IEnumerable<string> sources,
        string targetDir,
        Func<string, bool>? shouldSkip = null,
        ILogger? logger = null,
        bool allowSameDirectoryCopy = false)
    {
        var sourceList = sources.ToList();
        return RunOnStaAsync(() => CopyEntriesCore(sourceList, targetDir, shouldSkip, logger, allowSameDirectoryCopy).Select(p => p.Dest).ToList());
    }

    public static Task<List<(string Source, string Dest)>> CopyEntriesWithMappingAsync(
        IEnumerable<string> sources,
        string targetDir,
        Func<string, bool>? shouldSkip = null,
        ILogger? logger = null,
        bool allowSameDirectoryCopy = false)
    {
        var sourceList = sources.ToList();
        return RunOnStaAsync(() => CopyEntriesCore(sourceList, targetDir, shouldSkip, logger, allowSameDirectoryCopy));
    }

    public static Task<List<(string Source, string Dest)>> MoveEntriesWithMappingAsync(
        IEnumerable<string> sources,
        string targetDir,
        Func<string, bool>? shouldSkip = null,
        ILogger? logger = null)
    {
        var sourceList = sources.ToList();
        return RunOnStaAsync(() => MoveEntriesCore(sourceList, targetDir, shouldSkip, logger));
    }

    public static bool TryRenameEntry(
        string sourcePath,
        string newFileName,
        out string newPath,
        out string? errorMessage,
        ILogger? logger = null)
    {
        newPath = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;

        var trimmedSource = TrimTrailingSeparators(sourcePath);
        var isDir = Directory.Exists(trimmedSource);
        var isFile = !isDir && File.Exists(trimmedSource);
        if (!isDir && !isFile)
            return false;

        var dir = Path.GetDirectoryName(trimmedSource);
        var currentName = Path.GetFileName(trimmedSource);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrEmpty(currentName))
            return false;

        var trimmedName = (newFileName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmedName))
            return false;

        if (trimmedName is "." or ".." || trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errorMessage = Resources.Strings.Canvas_RenameInvalidNameError;
            return false;
        }

        if (string.Equals(trimmedName, currentName, StringComparison.Ordinal))
            return false;

        var dest = Path.Combine(dir, trimmedName);
        var isCaseOnlyRename = string.Equals(trimmedName, currentName, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnlyRename && (File.Exists(dest) || Directory.Exists(dest)))
        {
            errorMessage = Resources.Strings.Canvas_RenameExistsError;
            return false;
        }

        try
        {
            if (isDir)
            {
                if (isCaseOnlyRename)
                {
                    var tempHop = Path.Combine(dir, $"{currentName}.__fzrename_{Guid.NewGuid():N}");
                    Directory.Move(trimmedSource, tempHop);
                    Directory.Move(tempHop, dest);
                }
                else
                {
                    Directory.Move(trimmedSource, dest);
                }
            }
            else
            {
                File.Move(trimmedSource, dest);
            }

            newPath = dest;
            return true;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogFileOperationFailed(logger, ex, "RenameEntry", trimmedSource);
            errorMessage = ex.Message;
            return false;
        }
    }

    private enum CopyOpOutcome
    {
        Succeeded,
        AbortedByUser,
        ComFailed
    }

    private static List<(string Source, string Dest)> CopyEntriesCore(
        List<string> sourceList,
        string targetDir,
        Func<string, bool>? shouldSkip,
        ILogger? logger,
        bool allowSameDirectoryCopy = false)
    {
        var created = new List<(string Source, string Dest)>();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            return created;

        var normalizedTarget = TrimTrailingSeparators(targetDir);
        var planned = new List<(string Source, string Dest, string DestName, bool IsDir)>();
        var reservedDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in sourceList)
        {
            if (string.IsNullOrWhiteSpace(src) || (shouldSkip?.Invoke(src) ?? false))
                continue;

            var trimmedSrc = TrimTrailingSeparators(src);
            var parent = Path.GetDirectoryName(trimmedSrc);
            if (!allowSameDirectoryCopy && string.Equals(parent, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                continue;

            var isDir = Directory.Exists(src);
            if (!isDir && !File.Exists(src))
                continue;

            if (isDir && IsSameOrSubPath(src, targetDir))
                continue;

            var name = Path.GetFileName(trimmedSrc);
            if (string.IsNullOrEmpty(name))
                continue;

            var dest = GetUniquePath(targetDir, name, isDir, reservedDests);
            reservedDests.Add(dest);
            planned.Add((src, dest, Path.GetFileName(dest), isDir));
        }

        if (planned.Count == 0)
            return created;

        var opOutcome = TryCopyViaIFileOperation(planned, targetDir, logger);
        if (opOutcome is CopyOpOutcome.Succeeded or CopyOpOutcome.AbortedByUser)
        {
            // Collect whichever items were copied (respecting user cancellation without falling back to File.Copy)
            foreach (var item in planned)
            {
                if (File.Exists(item.Dest) || Directory.Exists(item.Dest))
                {
                    StripHiddenAndSystemAttributes(item.Dest);
                    created.Add((item.Source, item.Dest));
                }
            }
            return created;
        }

        // Fallback only when IFileOperation COM could not be invoked at all
        foreach (var (src, dest, _, isDir) in planned)
        {
            if (File.Exists(dest) || Directory.Exists(dest))
                continue;

            try
            {
                if (isDir)
                {
                    CopyDirectoryRecursive(src, dest);
                    StripHiddenAndSystemAttributes(dest);
                    created.Add((src, dest));
                }
                else
                {
                    File.Copy(src, dest, overwrite: false);
                    StripHiddenAndSystemAttributes(dest);
                    created.Add((src, dest));
                }
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    LogMessages.LogFileOperationFailed(logger, ex, "CopyEntryFallback", src);
            }
        }

        return created;
    }

    private static List<(string Source, string Dest)> MoveEntriesCore(
        List<string> sourceList,
        string targetDir,
        Func<string, bool>? shouldSkip,
        ILogger? logger)
    {
        var moved = new List<(string Source, string Dest)>();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            return moved;

        var normalizedTarget = TrimTrailingSeparators(targetDir);
        var planned = new List<(string Source, string Dest, string DestName, bool IsDir)>();
        var reservedDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in sourceList)
        {
            if (string.IsNullOrWhiteSpace(src) || (shouldSkip?.Invoke(src) ?? false))
                continue;

            var trimmedSrc = TrimTrailingSeparators(src);
            var parent = Path.GetDirectoryName(trimmedSrc);
            if (string.Equals(parent, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                continue;

            var isDir = Directory.Exists(trimmedSrc);
            if (!isDir && !File.Exists(trimmedSrc))
                continue;

            if (isDir && IsSameOrSubPath(trimmedSrc, targetDir))
                continue;

            var name = Path.GetFileName(trimmedSrc);
            if (string.IsNullOrEmpty(name))
                continue;

            var dest = GetUniquePath(targetDir, name, isDir, reservedDests);
            reservedDests.Add(dest);
            planned.Add((trimmedSrc, dest, Path.GetFileName(dest), isDir));
        }

        if (planned.Count == 0)
            return moved;

        var opOutcome = TryMoveViaIFileOperation(planned, targetDir, logger);
        if (opOutcome is CopyOpOutcome.Succeeded or CopyOpOutcome.AbortedByUser)
        {
            foreach (var item in planned)
            {
                if (File.Exists(item.Dest) || Directory.Exists(item.Dest))
                {
                    StripHiddenAndSystemAttributes(item.Dest);
                    moved.Add((item.Source, item.Dest));
                }
            }
            return moved;
        }

        // Fallback only when IFileOperation COM could not be invoked at all
        foreach (var (src, dest, _, isDir) in planned)
        {
            if (File.Exists(dest) || Directory.Exists(dest))
                continue;

            try
            {
                if (isDir)
                {
                    try
                    {
                        Directory.Move(src, dest);
                    }
                    catch (IOException)
                    {
                        CopyDirectoryRecursive(src, dest);
                        Directory.Delete(src, recursive: true);
                    }
                }
                else
                {
                    File.Move(src, dest, overwrite: false);
                }

                StripHiddenAndSystemAttributes(dest);
                moved.Add((src, dest));
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    LogMessages.LogFileOperationFailed(logger, ex, "MoveEntryFallback", src);
            }
        }

        return moved;
    }

    private static CopyOpOutcome TryMoveViaIFileOperation(
        List<(string Source, string Dest, string DestName, bool IsDir)> planned,
        string targetDir,
        ILogger? logger)
    {
        IFileOperation? fileOp = null;
        IShellItem? destFolderItem = null;
        var srcItems = new List<IShellItem>(planned.Count);

        try
        {
            if (PInvoke.CoCreateInstance(ClsidFileOperation, null, CLSCTX.CLSCTX_ALL, out IFileOperation op).Failed)
                return CopyOpOutcome.ComFailed;

            fileOp = op;
            fileOp.SetOperationFlags(
                FILEOPERATION_FLAGS.FOF_ALLOWUNDO
                | FILEOPERATION_FLAGS.FOF_NOCONFIRMMKDIR
                | FILEOPERATION_FLAGS.FOFX_ADDUNDORECORD
                | FILEOPERATION_FLAGS.FOF_NOERRORUI);

            var iidShellItem = typeof(IShellItem).GUID;
            if (!CreateShellItem(targetDir, &iidShellItem, out destFolderItem) || destFolderItem is null)
                return CopyOpOutcome.ComFailed;

            foreach (var item in planned)
            {
                if (!CreateShellItem(item.Source, &iidShellItem, out var srcItem) || srcItem is null)
                    return CopyOpOutcome.ComFailed;

                srcItems.Add(srcItem);
                fixed (char* pDestName = item.DestName)
                {
                    fileOp.MoveItem(srcItem, destFolderItem, new PCWSTR(pDestName), null!);
                }
            }

            fileOp.PerformOperations();
            fileOp.GetAnyOperationsAborted(out var aborted);
            return aborted ? CopyOpOutcome.AbortedByUser : CopyOpOutcome.Succeeded;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogFileOperationFailed(logger, ex, "IFileOperation.MoveItem", targetDir);
            return CopyOpOutcome.ComFailed;
        }
        finally
        {
            foreach (var si in srcItems)
                Marshal.ReleaseComObject(si);
            if (destFolderItem is not null)
                Marshal.ReleaseComObject(destFolderItem);
            if (fileOp is not null)
                Marshal.ReleaseComObject(fileOp);
        }
    }

    private static CopyOpOutcome TryCopyViaIFileOperation(
        List<(string Source, string Dest, string DestName, bool IsDir)> planned,
        string targetDir,
        ILogger? logger)
    {
        IFileOperation? fileOp = null;
        IShellItem? destFolderItem = null;
        var srcItems = new List<IShellItem>(planned.Count);

        try
        {
            if (PInvoke.CoCreateInstance(ClsidFileOperation, null, CLSCTX.CLSCTX_ALL, out IFileOperation op).Failed)
                return CopyOpOutcome.ComFailed;

            fileOp = op;
            fileOp.SetOperationFlags(
                FILEOPERATION_FLAGS.FOF_ALLOWUNDO
                | FILEOPERATION_FLAGS.FOF_NOCONFIRMMKDIR
                | FILEOPERATION_FLAGS.FOFX_ADDUNDORECORD
                | FILEOPERATION_FLAGS.FOF_NOERRORUI);

            var iidShellItem = typeof(IShellItem).GUID;
            if (CreateShellItem(targetDir, &iidShellItem, out destFolderItem) is false || destFolderItem is null)
                return CopyOpOutcome.ComFailed;

            foreach (var item in planned)
            {
                if (!CreateShellItem(item.Source, &iidShellItem, out var srcItem) || srcItem is null)
                    return CopyOpOutcome.ComFailed;

                srcItems.Add(srcItem);
                fixed (char* pDestName = item.DestName)
                {
                    fileOp.CopyItem(srcItem, destFolderItem, new PCWSTR(pDestName), null!);
                }
            }

            fileOp.PerformOperations();
            fileOp.GetAnyOperationsAborted(out var aborted);
            return aborted ? CopyOpOutcome.AbortedByUser : CopyOpOutcome.Succeeded;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogFileOperationFailed(logger, ex, "IFileOperation.CopyItem", targetDir);
            return CopyOpOutcome.ComFailed;
        }
        finally
        {
            foreach (var si in srcItems)
                Marshal.ReleaseComObject(si);
            if (destFolderItem is not null)
                Marshal.ReleaseComObject(destFolderItem);
            if (fileOp is not null)
                Marshal.ReleaseComObject(fileOp);
        }
    }

    public static void CopyDirectoryRecursive(string sourceDir, string destDir)
        => CopyDirectoryRecursiveCore(sourceDir, destDir, maxDepth: 64);

    private static void CopyDirectoryRecursiveCore(string sourceDir, string destDir, int maxDepth)
    {
        if (maxDepth <= 0)
            return;

        try
        {
            if ((File.GetAttributes(sourceDir) & FileAttributes.ReparsePoint) != 0)
                return;
        }
        catch
        {
            return;
        }

        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: false);
            }
            catch
            {
                // Skip individual locked/unreadable files rather than aborting entire tree copy
            }
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            try
            {
                if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch
            {
                continue;
            }

            var destSub = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryRecursiveCore(subDir, destSub, maxDepth - 1);
        }
    }

    public static void StripHiddenAndSystemAttributes(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return;

            var attrs = File.GetAttributes(path);
            var cleaned = attrs & ~(FileAttributes.Hidden | FileAttributes.System);
            if (cleaned != attrs)
                File.SetAttributes(path, cleaned == 0 ? FileAttributes.Normal : cleaned);
        }
        catch
        {
            // Ignore attribute cleanup failures
        }
    }

    public static string GetUniquePath(string folder, string name, bool isDir, ISet<string>? reservedPaths = null)
    {
        bool IsTaken(string path)
            => File.Exists(path) || Directory.Exists(path) || (reservedPaths?.Contains(path) ?? false);

        var candidate = Path.Combine(folder, name);
        if (!IsTaken(candidate))
            return candidate;

        var baseName = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? string.Empty : Path.GetExtension(name);
        for (var i = 1; i < 1000; i++)
        {
            candidate = Path.Combine(folder, $"{baseName} ({i}){ext}");
            if (!IsTaken(candidate))
                return candidate;
        }
        return Path.Combine(folder, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }

    public static void DeleteToRecycleBin(string path, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        DeleteStaWorker.Run(() =>
        {
            if (File.Exists(path) || Directory.Exists(path))
                DeleteManyViaIFileOperation([path], logger);
            return true;
        }, timeoutMs: 10000);
    }

    public static Task DeleteToRecycleBinAsync(IReadOnlyList<string> paths, ILogger? logger = null)
    {
        if (paths.Count == 0)
            return Task.CompletedTask;

        var snapshot = paths.ToList();
        return RunOnDeleteStaAsync(() =>
        {
            var existing = snapshot
                .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                .ToList();
            if (existing.Count > 0)
                DeleteManyViaIFileOperation(existing, logger);
            return true;
        });
    }

    private static void DeleteManyViaIFileOperation(List<string> existing, ILogger? logger)
    {
        IFileOperation? fileOp = null;
        var items = new List<IShellItem>(existing.Count);

        try
        {
            if (PInvoke.CoCreateInstance(ClsidFileOperation, null, CLSCTX.CLSCTX_ALL, out IFileOperation op).Failed)
                return;

            fileOp = op;
            fileOp.SetOperationFlags(
                FILEOPERATION_FLAGS.FOF_ALLOWUNDO
                | FILEOPERATION_FLAGS.FOF_NOCONFIRMATION
                | FILEOPERATION_FLAGS.FOF_SILENT
                | FILEOPERATION_FLAGS.FOF_NOERRORUI
                | FILEOPERATION_FLAGS.FOFX_RECYCLEONDELETE);

            var iidShellItem = typeof(IShellItem).GUID;
            foreach (var p in existing)
            {
                if (CreateShellItem(p, &iidShellItem, out var shellItem) && shellItem is not null)
                {
                    items.Add(shellItem);
                    fileOp.DeleteItem(shellItem, null!);
                }
            }

            if (items.Count > 0)
                fileOp.PerformOperations();
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogFileOperationFailed(logger, ex, "IFileOperation.DeleteItem", existing[0]);
        }
        finally
        {
            foreach (var si in items)
                Marshal.ReleaseComObject(si);
            if (fileOp is not null)
                Marshal.ReleaseComObject(fileOp);
        }
    }

    private static bool CreateShellItem(string path, Guid* riid, out IShellItem? item)
    {
        item = null;
        HRESULT hr;
        object? obj;
        fixed (char* pPath = path)
        {
            hr = PInvoke.SHCreateItemFromParsingName(new PCWSTR(pPath), null, riid, out obj);
        }

        if (hr.Failed || obj is not IShellItem shellItem)
            return false;

        item = shellItem;
        return true;
    }

    // Separate message-pumping STA workers for copy and delete so slow copies never block Recycle Bin deletions
    private static readonly Interop.StaMessagePumpWorker CopyStaWorker = new("FishZeta.FileCopyStaWorker");
    private static readonly Interop.StaMessagePumpWorker DeleteStaWorker = new("FishZeta.FileDeleteStaWorker");

    private static Task<T> RunOnStaAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        CopyStaWorker.Post(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static Task<T> RunOnDeleteStaAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        DeleteStaWorker.Post(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }
}
