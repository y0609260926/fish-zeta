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
        ILogger? logger = null)
    {
        var sourceList = sources.ToList();
        return RunOnStaAsync(() => CopyEntriesCore(sourceList, targetDir, shouldSkip, logger).Select(p => p.Dest).ToList());
    }

    public static Task<List<(string Source, string Dest)>> CopyEntriesWithMappingAsync(
        IEnumerable<string> sources,
        string targetDir,
        Func<string, bool>? shouldSkip = null,
        ILogger? logger = null)
    {
        var sourceList = sources.ToList();
        return RunOnStaAsync(() => CopyEntriesCore(sourceList, targetDir, shouldSkip, logger));
    }

    private static List<(string Source, string Dest)> CopyEntriesCore(
        List<string> sourceList,
        string targetDir,
        Func<string, bool>? shouldSkip,
        ILogger? logger)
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
            if (string.Equals(parent, normalizedTarget, StringComparison.OrdinalIgnoreCase))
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

        if (TryCopyViaIFileOperation(planned, targetDir, logger))
        {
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

        // Fallback if IFileOperation COM fails
        foreach (var (src, dest, _, isDir) in planned)
        {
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

    private static bool TryCopyViaIFileOperation(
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
                return false;

            fileOp = op;
            fileOp.SetOperationFlags(
                FILEOPERATION_FLAGS.FOF_ALLOWUNDO
                | FILEOPERATION_FLAGS.FOF_NOCONFIRMMKDIR
                | FILEOPERATION_FLAGS.FOFX_ADDUNDORECORD
                | FILEOPERATION_FLAGS.FOF_NOERRORUI);

            var iidShellItem = typeof(IShellItem).GUID;
            if (CreateShellItem(targetDir, &iidShellItem, out destFolderItem) is false || destFolderItem is null)
                return false;

            foreach (var item in planned)
            {
                if (!CreateShellItem(item.Source, &iidShellItem, out var srcItem) || srcItem is null)
                    return false;

                srcItems.Add(srcItem);
                fixed (char* pDestName = item.DestName)
                {
                    fileOp.CopyItem(srcItem, destFolderItem, new PCWSTR(pDestName), null!);
                }
            }

            fileOp.PerformOperations();
            fileOp.GetAnyOperationsAborted(out var aborted);
            return !aborted;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogFileOperationFailed(logger, ex, "IFileOperation.CopyItem", targetDir);
            return false;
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

        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: false);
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
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return;

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            DeleteManyViaIFileOperation([path], logger);
            return;
        }

        EnsureStaWorkerStarted();
        using var done = new ManualResetEventSlim(false);
        StaWorkQueue.Enqueue(() =>
        {
            try
            {
                DeleteManyViaIFileOperation([path], logger);
            }
            finally
            {
                try { done.Set(); } catch (ObjectDisposedException) { }
            }
        });
        StaSignal.Release();
        done.Wait(TimeSpan.FromSeconds(10));
    }

    public static Task DeleteToRecycleBinAsync(IReadOnlyList<string> paths, ILogger? logger = null)
    {
        var existing = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .ToList();
        if (existing.Count == 0)
            return Task.CompletedTask;

        return RunOnStaAsync(() =>
        {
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

    private static readonly ConcurrentQueue<Action> StaWorkQueue = new();
    private static readonly SemaphoreSlim StaSignal = new(0);
    private static int _staWorkerStarted;

    private static void EnsureStaWorkerStarted()
    {
        if (Volatile.Read(ref _staWorkerStarted) != 0)
            return;

        if (Interlocked.CompareExchange(ref _staWorkerStarted, 1, 0) != 0)
            return;

        var thread = new Thread(() =>
        {
            while (true)
            {
                StaSignal.Wait();
                if (!StaWorkQueue.TryDequeue(out var work))
                    continue;
                try { work(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "FishZeta.FileOpStaWorker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> action)
    {
        EnsureStaWorkerStarted();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaWorkQueue.Enqueue(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        StaSignal.Release();
        return tcs.Task;
    }
}
