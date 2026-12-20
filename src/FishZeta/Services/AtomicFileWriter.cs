using System.IO;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

internal sealed class CrossProcessStateLock : IDisposable
{
    public const string DefaultMutexName = @"Local\FishZeta_LayoutState_Mutex_v1";

    private readonly Mutex? _mutex;
    private readonly bool _ownsLock;
    private int _disposed;

    public bool IsAcquired => _ownsLock;

    private CrossProcessStateLock(Mutex? mutex, bool ownsLock)
    {
        _mutex = mutex;
        _ownsLock = ownsLock;
    }

    public static CrossProcessStateLock TryAcquire(
        int timeoutMs = 1500,
        ILogger? logger = null,
        string? mutexName = null)
    {
        var name = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
            var acquired = false;
            try
            {
                acquired = mutex.WaitOne(Math.Max(0, timeoutMs));
            }
            catch (AbandonedMutexException)
            {
                // Previous process exited unexpectedly while holding the mutex;
                // current thread now owns it and can safely reconcile state.
                acquired = true;
            }

            if (!acquired)
            {
                if (logger is not null)
                    LogMessages.LogCrossProcessLockTimeout(logger, timeoutMs);
                mutex.Dispose();
                return new CrossProcessStateLock(null, ownsLock: false);
            }

            return new CrossProcessStateLock(mutex, ownsLock: true);
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogDesktopShellWarning(logger, ex, nameof(CrossProcessStateLock.TryAcquire));
            mutex?.Dispose();
            return new CrossProcessStateLock(null, ownsLock: false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_mutex is null)
            return;

        try
        {
            if (_ownsLock)
                _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Mutex released on another context or already abandoned
        }
        finally
        {
            _mutex.Dispose();
        }
    }
}

internal static class AtomicFileWriter
{
    public static void WriteBytes(string destinationPath, ReadOnlySpan<byte> bytes)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{destinationPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            MoveWithRetry(tempPath, destinationPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public static void WriteStream(string destinationPath, Action<FileStream> writeAction)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{destinationPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                writeAction(fs);
                fs.Flush(flushToDisk: true);
            }

            MoveWithRetry(tempPath, destinationPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static void MoveWithRetry(string tempPath, string destinationPath)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && (ex is IOException || ex is UnauthorizedAccessException))
            {
                Thread.Sleep(25 * attempt);
            }
        }
    }
}
