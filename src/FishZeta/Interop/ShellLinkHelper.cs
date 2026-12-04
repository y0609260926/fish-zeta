using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using FishZeta.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace FishZeta.Interop;

public sealed record ShortcutTargetInfo(string TargetPath, bool Exists);

public static unsafe class ShellLinkHelper
{
    private sealed record CachedShortcutEntry(long LastWriteTicks, ShortcutTargetInfo? Info);

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly MemoryCache TargetCache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private static readonly ConcurrentQueue<Action> StaWorkQueue = new();
    private static readonly SemaphoreSlim StaSignal = new(0);
    private static int _staWorkerStarted;

    public static bool TryGetCachedShortcutTarget(
        string lnkPath,
        long? knownLastWriteTicks,
        out ShortcutTargetInfo? target)
    {
        target = null;
        if (string.IsNullOrWhiteSpace(lnkPath)
            || SystemShellIcons.IsShellVirtualPath(lnkPath)
            || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var cacheKey = lnkPath.ToUpperInvariant();
        if (!TargetCache.TryGetValue(cacheKey, out CachedShortcutEntry? entry) || entry is null)
            return false;

        if (knownLastWriteTicks is long ticks && entry.LastWriteTicks != ticks)
            return false;

        target = entry.Info;
        return true;
    }

    public static void QueueResolveShortcutTarget(
        string lnkPath,
        Action<ShortcutTargetInfo?> onCompleted,
        Func<bool>? shouldProcess = null)
    {
        if (string.IsNullOrWhiteSpace(lnkPath)
            || SystemShellIcons.IsShellVirtualPath(lnkPath)
            || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            onCompleted(null);
            return;
        }

        EnsureStaWorkerStarted();
        StaWorkQueue.Enqueue(() =>
        {
            if (shouldProcess is not null && !shouldProcess())
                return;

            ShortcutTargetInfo? result = null;
            try
            {
                result = ResolveShortcutTarget(lnkPath);
            }
            catch
            {
                result = null;
            }

            try
            {
                onCompleted(result);
            }
            catch
            {
                // Ignore callback failures
            }
        });
        StaSignal.Release();
    }

    public static ShortcutTargetInfo? ResolveShortcutTarget(string lnkPath)
    {
        if (string.IsNullOrWhiteSpace(lnkPath)
            || SystemShellIcons.IsShellVirtualPath(lnkPath)
            || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(lnkPath))
        {
            return null;
        }

        long ticks;
        try { ticks = File.GetLastWriteTimeUtc(lnkPath).Ticks; } catch { ticks = 0; }

        var cacheKey = lnkPath.ToUpperInvariant();
        if (TargetCache.TryGetValue(cacheKey, out CachedShortcutEntry? cached)
            && cached is not null
            && cached.LastWriteTicks == ticks)
        {
            return cached.Info;
        }

        var resolved = RunOnSta(() => ResolveCore(lnkPath));
        TargetCache.Set(cacheKey, new CachedShortcutEntry(ticks, resolved), new MemoryCacheEntryOptions
        {
            Size = 1,
            SlidingExpiration = TimeSpan.FromMinutes(15)
        });

        return resolved;
    }

    private static ShortcutTargetInfo? ResolveCore(string lnkPath)
    {
        IShellLinkW? shellLink = null;
        try
        {
            if (PInvoke.CoCreateInstance(ClsidShellLink, null, CLSCTX.CLSCTX_INPROC_SERVER, out IShellLinkW link).Failed)
                return null;

            shellLink = link;
            if (shellLink is not IPersistFile persistFile)
                return null;

            persistFile.Load(lnkPath, STGM.STGM_READ);

            Span<char> buffer = stackalloc char[1024];
            fixed (char* pBuf = buffer)
            {
                var hr = shellLink.GetPath(new PWSTR(pBuf), buffer.Length, null, (uint)SLGP_FLAGS.SLGP_RAWPATH);
                if (hr.Failed)
                    return null;
            }

            var nullIdx = buffer.IndexOf('\0');
            var rawTarget = (nullIdx >= 0 ? buffer[..nullIdx] : buffer).ToString().Trim();
            if (string.IsNullOrEmpty(rawTarget))
                return null;

            var expanded = Environment.ExpandEnvironmentVariables(rawTarget);
            var exists = File.Exists(expanded) || Directory.Exists(expanded);
            return new ShortcutTargetInfo(expanded, exists);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shellLink is not null)
                Marshal.ReleaseComObject(shellLink);
        }
    }

    public static bool ShowFileProperties(IntPtr ownerHwnd, string path, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var parseTarget = SystemShellIcons.IsShellVirtualPath(path)
            ? SystemShellIcons.ToShellParseName(path)
            : path;

        try
        {
            fixed (char* pVerb = "properties")
            fixed (char* pFile = parseTarget)
            {
                var sei = new SHELLEXECUTEINFOW
                {
                    cbSize = (uint)sizeof(SHELLEXECUTEINFOW),
                    fMask = PInvoke.SEE_MASK_INVOKEIDLIST | PInvoke.SEE_MASK_UNICODE,
                    hwnd = new HWND(ownerHwnd),
                    lpVerb = new PCWSTR(pVerb),
                    lpFile = new PCWSTR(pFile),
                    nShow = 1
                };
                return PInvoke.ShellExecuteEx(ref sei);
            }
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogMessages.LogShellContextMenuFailed(logger, ex);
            return false;
        }
    }

    private static void EnsureStaWorkerStarted()
    {
        if (Volatile.Read(ref _staWorkerStarted) != 0)
            return;

        if (Interlocked.CompareExchange(ref _staWorkerStarted, 1, 0) != 0)
            return;

        var thread = new Thread(StaWorkerLoop)
        {
            IsBackground = true,
            Name = "FishZeta.ShellLinkStaWorker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void StaWorkerLoop()
    {
        while (true)
        {
            StaSignal.Wait();
            if (!StaWorkQueue.TryDequeue(out var work))
                continue;

            try
            {
                work();
            }
            catch
            {
                // Keep dedicated STA worker alive
            }
        }
    }

    private sealed class StaResultBox<T> where T : class
    {
        public bool Completed;
        public T? Value;
    }

    private static T? RunOnSta<T>(Func<T?> action) where T : class
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        EnsureStaWorkerStarted();
        var box = new StaResultBox<T>();
        StaWorkQueue.Enqueue(() =>
        {
            T? value = null;
            try
            {
                value = action();
            }
            catch
            {
                value = null;
            }

            lock (box)
            {
                box.Value = value;
                box.Completed = true;
                Monitor.PulseAll(box);
            }
        });
        StaSignal.Release();

        lock (box)
        {
            if (!box.Completed)
                Monitor.Wait(box, 2000);
            return box.Completed ? box.Value : null;
        }
    }
}
