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

public sealed record ShortcutTargetInfo(string TargetPath, bool Exists, bool HasBrokenIconLocation = false);

public static unsafe class ShellLinkHelper
{
    private sealed record CachedShortcutEntry(long LastWriteTicks, ShortcutTargetInfo? Info);
    private sealed record WaiterEntry(Action<ShortcutTargetInfo?> Callback, Func<bool>? ShouldProcess);

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly MemoryCache TargetCache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private static readonly StaMessagePumpWorker StaWorker = new("FishZeta.ShellLinkStaWorker");
    private static readonly ConcurrentDictionary<string, List<WaiterEntry>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    public static void InvalidateCachePath(string lnkPath)
    {
        if (!string.IsNullOrWhiteSpace(lnkPath))
            TargetCache.Remove(lnkPath.ToUpperInvariant());
    }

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

        var key = lnkPath.ToUpperInvariant();
        var waiter = new WaiterEntry(onCompleted, shouldProcess);
        var shouldEnqueue = false;
        while (true)
        {
            if (InFlight.TryGetValue(key, out var existing))
            {
                lock (existing)
                {
                    if (InFlight.TryGetValue(key, out var current) && ReferenceEquals(current, existing))
                    {
                        existing.Add(waiter);
                        break;
                    }
                }
                continue;
            }

            var created = new List<WaiterEntry> { waiter };
            if (InFlight.TryAdd(key, created))
            {
                shouldEnqueue = true;
                break;
            }
        }

        if (!shouldEnqueue)
            return;

        StaWorker.Post(() =>
        {
            ShortcutTargetInfo? result = null;
            try
            {
                if (!HasActiveWaiter(key))
                    return;

                result = ResolveShortcutTarget(lnkPath);
            }
            catch
            {
                result = null;
            }
            finally
            {
                CompleteWaiters(key, result);
            }
        });
    }

    private static bool HasActiveWaiter(string key)
    {
        if (!InFlight.TryGetValue(key, out var list))
            return false;

        lock (list)
        {
            foreach (var entry in list)
            {
                if (entry.ShouldProcess is null || entry.ShouldProcess())
                    return true;
            }
        }
        return false;
    }

    private static void CompleteWaiters(string key, ShortcutTargetInfo? result)
    {
        if (!InFlight.TryRemove(key, out var list))
            return;

        WaiterEntry[] snapshot;
        lock (list)
        {
            snapshot = list.ToArray();
        }

        foreach (var entry in snapshot)
        {
            try
            {
                if (entry.ShouldProcess is null || entry.ShouldProcess())
                    entry.Callback(result);
            }
            catch
            {
                // Ignore callback failures
            }
        }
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

            if (!exists)
            {
                Span<char> uncBuffer = stackalloc char[1024];
                fixed (char* pUncBuf = uncBuffer)
                {
                    if (shellLink.GetPath(new PWSTR(pUncBuf), uncBuffer.Length, null, (uint)SLGP_FLAGS.SLGP_UNCPRIORITY).Succeeded)
                    {
                        var uncNullIdx = uncBuffer.IndexOf('\0');
                        var uncTarget = (uncNullIdx >= 0 ? uncBuffer[..uncNullIdx] : uncBuffer).ToString().Trim();
                        if (!string.IsNullOrEmpty(uncTarget))
                        {
                            var expandedUnc = Environment.ExpandEnvironmentVariables(uncTarget);
                            if (File.Exists(expandedUnc) || Directory.Exists(expandedUnc))
                            {
                                expanded = expandedUnc;
                                exists = true;
                            }
                        }
                    }
                }
            }

            var hasBrokenIconLocation = false;
            try
            {
                Span<char> iconBuf = stackalloc char[1024];
                fixed (char* pIconBuf = iconBuf)
                {
                    shellLink.GetIconLocation(new PWSTR(pIconBuf), iconBuf.Length, out _);
                }

                var iconNullIdx = iconBuf.IndexOf('\0');
                var rawIconLoc = (iconNullIdx >= 0 ? iconBuf[..iconNullIdx] : iconBuf).ToString().Trim();
                if (!string.IsNullOrEmpty(rawIconLoc))
                {
                    var expandedIcon = Environment.ExpandEnvironmentVariables(rawIconLoc);
                    hasBrokenIconLocation = Path.IsPathRooted(expandedIcon) && !File.Exists(expandedIcon);
                }
            }
            catch
            {
                // Ignore icon location query failure so target resolution still succeeds
            }

            return new ShortcutTargetInfo(expanded, exists, hasBrokenIconLocation);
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

    private static T? RunOnSta<T>(Func<T?> action) where T : class
        => StaWorker.Run(action, timeoutMs: 2000);
}
