using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.HighPerformance.Buffers;
using FishZeta.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FishZeta.Interop;

public sealed record IconCacheStats(
    long EntryCount,
    long? EstimatedSize,
    long Hits,
    long Misses,
    double HitRate,
    int DiskThumbCount,
    long DiskThumbBytes);

public interface IShellIconService : IDisposable
{
    bool PauseInFullScreen { get; set; }
    bool EnableDiskThumbnailCache { get; set; }

    bool TryGetCachedThumbnail(string path, bool preferJumbo, long lastWriteTicks, out ImageSource? thumbnail, out bool knownNoThumbnail);
    void QueueThumbnail(string path, bool preferJumbo, long lastWriteTicks, Action<ImageSource?> onCompleted);
    void QueueThumbnail(string path, bool preferJumbo, long? knownLastWriteTicks, Action<ImageSource?> onCompleted, Func<bool>? shouldProcess = null);

    bool TryGetCachedIcon(string path, bool preferJumbo, bool knownIsDirectory, bool knownExists, out ImageSource? icon);
    bool TryGetCachedFallbackIcon(string path, bool isDirectory, bool preferJumbo, out ImageSource? icon)
    {
        icon = null;
        return false;
    }
    ImageSource? GetFastFallbackIcon(string path, bool isDirectory, bool preferJumbo);
    void QueueIcon(string path, bool preferJumbo, bool knownIsDirectory, bool knownExists, Action<ImageSource?> onCompleted, Func<bool>? shouldProcess = null);
    ImageSource? GetIcon(string path, bool preferJumbo = false, bool? knownIsDirectory = null, bool? knownExists = null);

    void InvalidateIcons();
    void InvalidateThumbnails();
    void InvalidateVirtualIcons();
    void InvalidatePath(string path) { }
    void ClearAllCaches(bool clearDisk = false);
    void CompactCache(double percentage = 0.5);
    long MemoryCacheEntryCount => GetStatistics().EntryCount;
    IconCacheStats GetStatistics();
}

internal sealed class ThumbnailDiskSaveWorker(ThumbnailDiskCache diskCache) : IDisposable
{
    private readonly Channel<(string Key, BitmapSource Bitmap)> _channel = Channel.CreateBounded<(string, BitmapSource)>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private int _started;
    private volatile bool _disposed;

    public void Enqueue(string key, BitmapSource bitmap)
    {
        if (_disposed)
            return;

        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
            _ = Task.Run(RunLoopAsync);

        _channel.Writer.TryWrite((key, bitmap));
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var item))
                {
                    if (_disposed)
                        return;
                    diskCache.Save(item.Key, item.Bitmap);
                }
            }
        }
        catch
        {
            // Ignore shutdown or transient channel errors
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _channel.Writer.TryComplete();
    }
}

public sealed unsafe class ShellIconServiceInstance : IShellIconService
{
    private const int MaxPendingWorkItems = 512;

    private enum CacheGroup
    {
        Virtual = 0,
        Icon = 1,
        Thumbnail = 2
    }

    private readonly struct IconCacheKey(byte kind, bool preferJumbo, string value, long version = 0) : IEquatable<IconCacheKey>
    {
        private readonly byte _kind = kind;
        private readonly bool _preferJumbo = preferJumbo;
        private readonly string _value = value;
        private readonly long _version = version;

        public byte Kind => _kind;

        public bool Equals(IconCacheKey other)
            => _kind == other._kind
               && _preferJumbo == other._preferJumbo
               && _version == other._version
               && string.Equals(_value, other._value, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is IconCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_kind);
            hash.Add(_preferJumbo);
            hash.Add(_version);
            hash.Add(_value, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    private sealed record ThumbnailRequest(
        IconCacheKey Key,
        string Path,
        bool PreferJumbo,
        long? KnownLastWriteTicks);

    private sealed record IconRequest(
        IconCacheKey Key,
        string Path,
        bool PreferJumbo,
        bool KnownIsDirectory,
        bool KnownExists);

    private readonly record struct WaiterEntry(
        Action<ImageSource?> Callback,
        Func<bool>? ShouldProcess);

    private sealed class BoundedLifoQueue<T>(int maxCapacity) : IDisposable where T : class
    {
        private readonly List<T> _stack = [];
        private readonly SemaphoreSlim _signal = new(0);
        private volatile bool _completed;

        public void Push(T item, Action<T>? onEvicted = null)
        {
            if (_completed)
            {
                onEvicted?.Invoke(item);
                return;
            }

            T? evicted = null;
            var shouldRelease = false;
            lock (_stack)
            {
                if (_completed)
                {
                    evicted = item;
                }
                else if (_stack.Count >= maxCapacity)
                {
                    evicted = _stack[0];
                    _stack.RemoveAt(0);
                    _stack.Add(item);
                }
                else
                {
                    shouldRelease = true;
                    _stack.Add(item);
                }
            }

            if (evicted is not null)
                onEvicted?.Invoke(evicted);

            if (shouldRelease)
            {
                try { _signal.Release(); } catch (ObjectDisposedException) { }
            }
        }

        public bool TryTake(out T? item)
        {
            while (true)
            {
                try
                {
                    _signal.Wait();
                }
                catch (ObjectDisposedException)
                {
                    item = null;
                    return false;
                }

                lock (_stack)
                {
                    if (_stack.Count > 0)
                    {
                        var last = _stack.Count - 1;
                        item = _stack[last];
                        _stack.RemoveAt(last);
                        return true;
                    }

                    if (_completed)
                    {
                        item = null;
                        return false;
                    }
                }
            }
        }

        public void Dispose()
        {
            _completed = true;
            try { _signal.Release(Math.Max(ThumbnailWorkerCount, IconWorkerCount) + 2); } catch { }
            _signal.Dispose();
        }
    }

    private static readonly object NoThumbnailSentinel = new();
    private static readonly Lazy<int> GenericUnknownFileIconIndex = new(ResolveGenericUnknownFileIconIndex);

    private readonly MemoryCache _cache;
    private readonly bool _ownsMemoryCache;
    private readonly ThumbnailDiskCache _diskCache;
    private readonly ILogger<ShellIconServiceInstance> _logger;
    private readonly object _tokenLock = new();
    private CancellationTokenSource _iconGroupCts = new();
    private CancellationTokenSource _thumbnailGroupCts = new();
    private CancellationTokenSource _virtualGroupCts = new();

    private const int ThumbnailWorkerCount = 2;
    private const int IconWorkerCount = 2;

    private readonly BoundedLifoQueue<ThumbnailRequest> _thumbnailQueue = new(MaxPendingWorkItems);
    private readonly ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> _inFlightThumbnails = new();
    private int _thumbnailWorkerStarted;

    private readonly BoundedLifoQueue<IconRequest> _iconQueue = new(MaxPendingWorkItems);
    private readonly ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> _inFlightIcons = new();
    private ThumbnailDiskSaveWorker? _diskSaveWorker;
    private int _iconWorkerStarted;
    private volatile bool _disposed;

    private volatile bool _pauseInFullScreen;
    public bool PauseInFullScreen
    {
        get => _pauseInFullScreen;
        set => _pauseInFullScreen = value;
    }
    public bool EnableDiskThumbnailCache { get; set; } = true;

    [ActivatorUtilitiesConstructor]
    public ShellIconServiceInstance(
        MemoryCache memoryCache,
        ThumbnailDiskCache diskCache,
        ILogger<ShellIconServiceInstance> logger)
    {
        _cache = memoryCache;
        _ownsMemoryCache = false;
        _diskCache = diskCache;
        _logger = logger;
    }

    public ShellIconServiceInstance(
        MemoryCache? memoryCache = null,
        ThumbnailDiskCache? diskCache = null,
        ILogger<ShellIconServiceInstance>? logger = null,
        bool enableDiskCache = false)
    {
        if (memoryCache is null)
        {
            _cache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = 4096,
                CompactionPercentage = 0.25,
                TrackStatistics = true
            });
            _ownsMemoryCache = true;
        }
        else
        {
            _cache = memoryCache;
            _ownsMemoryCache = false;
        }

        _diskCache = diskCache ?? new ThumbnailDiskCache();
        _logger = logger ?? NullLogger<ShellIconServiceInstance>.Instance;
        EnableDiskThumbnailCache = enableDiskCache;
    }

    private IChangeToken? TryGetGroupToken(CacheGroup group)
    {
        lock (_tokenLock)
        {
            if (_disposed)
                return null;

            var cts = group switch
            {
                CacheGroup.Virtual => _virtualGroupCts,
                CacheGroup.Thumbnail => _thumbnailGroupCts,
                _ => _iconGroupCts
            };
            return new CancellationChangeToken(cts.Token);
        }
    }

    private void SafeCacheSet(object key, object value, MemoryCacheEntryOptions options, IChangeToken? groupToken)
    {
        if (groupToken is null || groupToken.HasChanged || _disposed)
            return;

        try
        {
            options.AddExpirationToken(groupToken);
            _cache.Set(key, value, options);
        }
        catch (ObjectDisposedException)
        {
            // Ignore shutdown races
        }
    }

    private void CancelAndResetGroup(ref CancellationTokenSource target)
    {
        CancellationTokenSource old;
        lock (_tokenLock)
        {
            old = target;
            target = new CancellationTokenSource();
        }

        try { old.Cancel(); } catch { }
        try { old.Dispose(); } catch { }
    }

    public void InvalidateIcons()
    {
        CancelAndResetGroup(ref _iconGroupCts);
        CancelAndResetGroup(ref _virtualGroupCts);
    }

    public void InvalidateThumbnails()
        => CancelAndResetGroup(ref _thumbnailGroupCts);

    public void InvalidateVirtualIcons()
        => CancelAndResetGroup(ref _virtualGroupCts);

    public void InvalidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (SystemShellIcons.IsShellVirtualPath(path))
        {
            var trimmed = path.Trim();
            _cache.Remove(new IconCacheKey(0, false, trimmed));
            _cache.Remove(new IconCacheKey(0, true, trimmed));
            return;
        }

        var normalized = DesktopCanvasService.NormalizeKey(path);
        _cache.Remove(new IconCacheKey(1, false, normalized));
        _cache.Remove(new IconCacheKey(1, true, normalized));
        ShellLinkHelper.InvalidateCachePath(path);
    }

    public void ClearAllCaches(bool clearDisk = false)
    {
        CancelAndResetGroup(ref _iconGroupCts);
        CancelAndResetGroup(ref _virtualGroupCts);
        CancelAndResetGroup(ref _thumbnailGroupCts);
        _cache.Compact(1.0);
        if (clearDisk)
            _diskCache.Clear();

        LogMessages.LogIconCacheCleared(_logger, clearDisk);
    }

    public void CompactCache(double percentage = 0.5)
    {
        var clamped = Math.Clamp(percentage, 0.0, 1.0);
        _cache.Compact(clamped);
        LogMessages.LogIconCacheCompacted(_logger, clamped, _cache.Count);
    }

    public long MemoryCacheEntryCount => _cache.Count;

    public IconCacheStats GetStatistics()
    {
        var stats = _cache.GetCurrentStatistics();
        var (diskCount, diskBytes) = _diskCache.GetDiskUsageStats();
        var hits = stats?.TotalHits ?? 0;
        var misses = stats?.TotalMisses ?? 0;
        var total = hits + misses;
        var hitRate = total > 0 ? (double)hits / total : 0.0;

        return new IconCacheStats(
            stats?.CurrentEntryCount ?? _cache.Count,
            stats?.CurrentEstimatedSize,
            hits,
            misses,
            hitRate,
            diskCount,
            diskBytes);
    }

    public bool TryGetCachedThumbnail(
        string path,
        bool preferJumbo,
        long lastWriteTicks,
        out ImageSource? thumbnail,
        out bool knownNoThumbnail)
    {
        if (_cache.TryGetValue(new IconCacheKey(3, preferJumbo, path, lastWriteTicks), out var cached))
        {
            if (cached is ImageSource img)
            {
                thumbnail = img;
                knownNoThumbnail = false;
                return true;
            }

            if (ReferenceEquals(cached, NoThumbnailSentinel))
            {
                thumbnail = null;
                knownNoThumbnail = true;
                return true;
            }
        }

        thumbnail = null;
        knownNoThumbnail = false;
        return false;
    }

    public void QueueThumbnail(
        string path,
        bool preferJumbo,
        long lastWriteTicks,
        Action<ImageSource?> onCompleted)
        => QueueThumbnail(path, preferJumbo, (long?)lastWriteTicks, onCompleted, shouldProcess: null);

    public void QueueThumbnail(
        string path,
        bool preferJumbo,
        long? knownLastWriteTicks,
        Action<ImageSource?> onCompleted,
        Func<bool>? shouldProcess = null)
    {
        if (_disposed)
        {
            onCompleted(null);
            return;
        }

        if (knownLastWriteTicks is long knownTicks
            && TryGetCachedThumbnail(path, preferJumbo, knownTicks, out var cached, out var knownNoThumb))
        {
            onCompleted(knownNoThumb ? null : cached);
            return;
        }

        EnsureThumbnailWorkerStarted();

        var key = new IconCacheKey(3, preferJumbo, path, knownLastWriteTicks ?? -1);
        var shouldEnqueue = EnqueueCallback(_inFlightThumbnails, key, onCompleted, shouldProcess);

        if (shouldEnqueue)
        {
            _thumbnailQueue.Push(
                new ThumbnailRequest(key, path, preferJumbo, knownLastWriteTicks),
                evicted => CompleteCallbacks(_inFlightThumbnails, evicted.Key, null));
        }
    }

    public bool TryGetCachedIcon(
        string path,
        bool preferJumbo,
        bool knownIsDirectory,
        bool knownExists,
        out ImageSource? icon)
    {
        icon = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (SystemShellIcons.IsShellVirtualPath(path))
            return _cache.TryGetValue(new IconCacheKey(0, preferJumbo, path.Trim()), out icon) && icon is not null;

        if (!knownExists)
        {
            icon = ShellIconService.BrokenIconPlaceholder;
            return true;
        }

        var cacheKey = BuildFileIconCacheKey(path, preferJumbo, knownIsDirectory, knownExists);
        return _cache.TryGetValue(cacheKey, out icon) && icon is not null;
    }

    public bool TryGetCachedFallbackIcon(string path, bool isDirectory, bool preferJumbo, out ImageSource? icon)
    {
        icon = null;
        if (string.IsNullOrWhiteSpace(path) || SystemShellIcons.IsShellVirtualPath(path))
            return false;

        var ext = isDirectory ? "__dir__" : Path.GetExtension(path);
        if (!isDirectory && IsPerFileUniqueExtension(ext))
            return false;

        if (_cache.TryGetValue(new IconCacheKey(5, preferJumbo, ext), out icon) && icon is not null)
            return true;

        if (!isDirectory && _cache.TryGetValue(new IconCacheKey(2, preferJumbo, ext), out icon) && icon is not null)
            return true;

        return false;
    }

    public ImageSource? GetFastFallbackIcon(string path, bool isDirectory, bool preferJumbo)
    {
        if (string.IsNullOrWhiteSpace(path) || SystemShellIcons.IsShellVirtualPath(path))
            return null;

        var ext = isDirectory ? "__dir__" : Path.GetExtension(path);
        if (!isDirectory && IsPerFileUniqueExtension(ext))
            return null;

        var key = new IconCacheKey(5, preferJumbo, ext);
        return GetOrAddCached(key, preferJumbo, CacheGroup.Icon, () =>
        {
            var dummyPath = isDirectory ? "folder" : $"file{ext}";
            return ExtractHighResIcon(dummyPath, isDirectory, exists: false, preferJumbo);
        });
    }

    public void QueueIcon(
        string path,
        bool preferJumbo,
        bool knownIsDirectory,
        bool knownExists,
        Action<ImageSource?> onCompleted,
        Func<bool>? shouldProcess = null)
    {
        if (_disposed)
        {
            onCompleted(null);
            return;
        }

        if (TryGetCachedIcon(path, preferJumbo, knownIsDirectory, knownExists, out var cached))
        {
            onCompleted(cached);
            return;
        }

        EnsureIconWorkerStarted();

        var key = SystemShellIcons.IsShellVirtualPath(path)
            ? new IconCacheKey(0, preferJumbo, path.Trim())
            : BuildFileIconCacheKey(path, preferJumbo, knownIsDirectory, knownExists);

        var shouldEnqueue = EnqueueCallback(_inFlightIcons, key, onCompleted, shouldProcess);

        if (shouldEnqueue)
        {
            _iconQueue.Push(
                new IconRequest(key, path, preferJumbo, knownIsDirectory, knownExists),
                evicted => CompleteCallbacks(_inFlightIcons, evicted.Key, null));
        }
    }

    private static bool IsPerFileUniqueExtension(string ext)
        => ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".website", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".scr", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".cpl", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".msc", StringComparison.OrdinalIgnoreCase);

    private static IconCacheKey BuildFileIconCacheKey(string path, bool preferJumbo, bool isDir, bool exists)
    {
        var ext = isDir ? string.Empty : Path.GetExtension(path);
        var useUniqueKey = isDir || IsPerFileUniqueExtension(ext);

        return useUniqueKey
            ? new IconCacheKey(1, preferJumbo, DesktopCanvasService.NormalizeKey(path))
            : new IconCacheKey(exists ? (byte)2 : (byte)4, preferJumbo, ext);
    }

    private void EnsureThumbnailWorkerStarted()
    {
        if (Volatile.Read(ref _thumbnailWorkerStarted) != 0)
            return;

        if (Interlocked.CompareExchange(ref _thumbnailWorkerStarted, 1, 0) != 0)
            return;

        for (var i = 0; i < ThumbnailWorkerCount; i++)
        {
            var thread = new Thread(ThumbnailWorkerLoop)
            {
                IsBackground = true,
                Name = $"FishZeta.ThumbnailWorker.{i + 1}"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
    }

    private void EnsureIconWorkerStarted()
    {
        if (Volatile.Read(ref _iconWorkerStarted) != 0)
            return;

        if (Interlocked.CompareExchange(ref _iconWorkerStarted, 1, 0) != 0)
            return;

        for (var i = 0; i < IconWorkerCount; i++)
        {
            var thread = new Thread(IconWorkerLoop)
            {
                IsBackground = true,
                Name = $"FishZeta.IconWorker.{i + 1}"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
    }

    private static bool EnqueueCallback(
        ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> inFlight,
        IconCacheKey key,
        Action<ImageSource?> onCompleted,
        Func<bool>? shouldProcess)
    {
        while (true)
        {
            var shouldEnqueue = false;
            var list = inFlight.GetOrAdd(key, _ =>
            {
                shouldEnqueue = true;
                return [];
            });

            lock (list)
            {
                if (inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, list))
                {
                    list.Add(new WaiterEntry(onCompleted, shouldProcess));
                    return shouldEnqueue;
                }
            }
        }
    }

    private static bool HasAnyActiveWaiter(
        ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> inFlight,
        IconCacheKey key)
    {
        if (!inFlight.TryGetValue(key, out var list))
            return false;

        lock (list)
        {
            if (list.Count == 0)
                return false;

            foreach (var entry in list)
            {
                if (entry.ShouldProcess is null || entry.ShouldProcess())
                    return true;
            }
            return false;
        }
    }

    private void EnqueueDiskSave(string diskKey, BitmapSource bitmap)
    {
        if (_disposed)
            return;

        var worker = Volatile.Read(ref _diskSaveWorker);
        if (worker is null)
        {
            var created = new ThumbnailDiskSaveWorker(_diskCache);
            worker = Interlocked.CompareExchange(ref _diskSaveWorker, created, null) ?? created;
            if (!ReferenceEquals(worker, created))
                created.Dispose();
            if (_disposed)
            {
                worker.Dispose();
                return;
            }
        }

        if (!_disposed)
            worker.Enqueue(diskKey, bitmap);
    }

    private void ThumbnailWorkerLoop()
    {
        while (!_disposed && _thumbnailQueue.TryTake(out var req) && req is not null)
        {
            ImageSource? resultImg = null;
            try
            {
                while (!_disposed && PauseInFullScreen && FullScreenMonitorHelper.IsFullScreenAppRunning())
                {
                    if (!HasAnyActiveWaiter(_inFlightThumbnails, req.Key))
                        break;
                    Thread.Sleep(500);
                }

                if (_disposed || TryDropIfNoActiveWaiter(_inFlightThumbnails, req.Key))
                    continue;

                if (req.KnownLastWriteTicks is long knownTicks
                    && TryGetCachedThumbnail(req.Path, req.PreferJumbo, knownTicks, out var fastCached, out var fastKnownNoThumb))
                {
                    resultImg = fastKnownNoThumb ? null : fastCached;
                }
                else
                {
                    var (ticks, fileLength, attributes) = GetFileInfoSafe(req.Path, req.KnownLastWriteTicks);
                    var cacheKey = new IconCacheKey(3, req.PreferJumbo, req.Path, ticks);

                    if (TryGetCachedThumbnail(req.Path, req.PreferJumbo, ticks, out var cached, out var knownNoThumb))
                    {
                        resultImg = knownNoThumb ? null : cached;
                    }
                    else
                    {
                        var thumbToken = TryGetGroupToken(CacheGroup.Thumbnail);
                        string? diskKey = EnableDiskThumbnailCache
                            ? ThumbnailDiskCache.ComputeCacheKey(DesktopCanvasService.NormalizeKey(req.Path), ticks, fileLength, req.PreferJumbo)
                            : null;

                        resultImg = diskKey is not null ? _diskCache.TryLoad(diskKey) : null;
                        var loadedFromDisk = resultImg is not null;

                        if (resultImg is null)
                            resultImg = ExtractThumbnailCore(req.Path, req.PreferJumbo, attributes);

                        if (resultImg is not null)
                        {
                            SafeCacheSet(cacheKey, resultImg, new MemoryCacheEntryOptions
                            {
                                Size = req.PreferJumbo ? 6 : 2,
                                SlidingExpiration = TimeSpan.FromMinutes(20)
                            }, thumbToken);

                            if (!loadedFromDisk && diskKey is not null && resultImg is BitmapSource bmp)
                                EnqueueDiskSave(diskKey, bmp);
                        }
                        else
                        {
                            SafeCacheSet(cacheKey, NoThumbnailSentinel, new MemoryCacheEntryOptions
                            {
                                Size = 1,
                                SlidingExpiration = TimeSpan.FromMinutes(10)
                            }, thumbToken);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                resultImg = null;
                LogMessages.LogThumbnailExtractionFailed(_logger, ex, req.Path);
            }
            finally
            {
                CompleteCallbacks(_inFlightThumbnails, req.Key, resultImg);
            }
        }
    }

    private void IconWorkerLoop()
    {
        while (!_disposed && _iconQueue.TryTake(out var req) && req is not null)
        {
            ImageSource? img = null;
            var dropped = false;
            try
            {
                if (TryDropIfNoActiveWaiter(_inFlightIcons, req.Key))
                {
                    dropped = true;
                    continue;
                }

                img = GetIcon(req.Path, req.PreferJumbo, req.KnownIsDirectory, req.KnownExists);
            }
            catch (Exception ex)
            {
                LogMessages.LogIconExtractionFailed(_logger, ex, req.Path);
                img = null;
            }
            finally
            {
                if (!dropped)
                    CompleteCallbacks(_inFlightIcons, req.Key, img);
            }
        }
    }

    private static bool TryDropIfNoActiveWaiter(
        ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> inFlight,
        IconCacheKey key)
    {
        if (!inFlight.TryGetValue(key, out var callbacks))
            return true;

        WaiterEntry[]? staleSnapshot = null;
        lock (callbacks)
        {
            if (!inFlight.TryGetValue(key, out var current) || !ReferenceEquals(current, callbacks))
                return true;

            for (var i = 0; i < callbacks.Count; i++)
            {
                var pred = callbacks[i].ShouldProcess;
                if (pred is null || pred())
                    return false;
            }

            if (inFlight.TryRemove(new KeyValuePair<IconCacheKey, List<WaiterEntry>>(key, callbacks)))
                staleSnapshot = callbacks.ToArray();
        }

        if (staleSnapshot is not null)
        {
            foreach (var entry in staleSnapshot)
            {
                try { entry.Callback(null); } catch { }
            }
            return true;
        }

        return false;
    }

    private static void CompleteCallbacks(
        ConcurrentDictionary<IconCacheKey, List<WaiterEntry>> inFlight,
        IconCacheKey key,
        ImageSource? result)
    {
        if (!inFlight.TryRemove(key, out var callbacks))
            return;

        WaiterEntry[] snapshot;
        lock (callbacks)
        {
            snapshot = callbacks.ToArray();
        }
        foreach (var entry in snapshot)
        {
            try { entry.Callback(result); } catch { }
        }
    }

    private static (long Ticks, long Length, FileAttributes? Attributes) GetFileInfoSafe(string path, long? knownTicks)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return (knownTicks ?? 0, 0, null);
            return (knownTicks ?? fi.LastWriteTimeUtc.Ticks, fi.Length, fi.Attributes);
        }
        catch
        {
            return (knownTicks ?? 0, 0, null);
        }
    }

    private const uint CloudPlaceholderMask = 0x00001000u | 0x00040000u | 0x00400000u; // OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS

    internal static bool IsCloudPlaceholderFile(string path)
    {
        try
        {
            var attrs = (uint)File.GetAttributes(path);
            return (attrs & CloudPlaceholderMask) != 0;
        }
        catch
        {
            return false;
        }
    }

    private ImageSource? ExtractThumbnailCore(string path, bool preferJumbo, FileAttributes? knownAttributes = null)
    {
        if (knownAttributes is FileAttributes attrs)
        {
            if (((uint)attrs & CloudPlaceholderMask) != 0)
                return null;
        }
        else if (IsCloudPlaceholderFile(path))
        {
            return null;
        }

        IShellItemImageFactory? factory = null;
        HBITMAP hBitmap = default;

        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            HRESULT hr;
            object? obj;
            fixed (char* pPath = path)
            {
                hr = PInvoke.SHCreateItemFromParsingName(new PCWSTR(pPath), null, &iid, out obj);
            }

            if (hr.Failed || obj is not IShellItemImageFactory imageFactory)
                return null;

            factory = imageFactory;
            var size = preferJumbo ? 256 : 96;
            factory.GetImage(
                new SIZE { cx = size, cy = size },
                SIIGBF.SIIGBF_THUMBNAILONLY | SIIGBF.SIIGBF_RESIZETOFIT,
                &hBitmap);

            if (hBitmap.IsNull)
                return null;

            return ConvertHBitmapToFrozenBitmapSource(hBitmap);
        }
        catch (Exception ex)
        {
            LogMessages.LogThumbnailExtractionFailed(_logger, ex, path);
            return null;
        }
        finally
        {
            if (!hBitmap.IsNull)
                PInvoke.DeleteObject(new HGDIOBJ(hBitmap.Value));

            if (factory is not null)
                Marshal.ReleaseComObject(factory);
        }
    }

    public ImageSource? GetIcon(
        string path,
        bool preferJumbo = false,
        bool? knownIsDirectory = null,
        bool? knownExists = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (SystemShellIcons.IsShellVirtualPath(path))
        {
            var trimmed = path.Trim();
            return GetOrAddCached(
                new IconCacheKey(0, preferJumbo, trimmed),
                preferJumbo,
                CacheGroup.Virtual,
                () => ExtractVirtualShellIcon(trimmed, preferJumbo));
        }

        var isDir = knownIsDirectory ?? Directory.Exists(path);
        var exists = knownExists ?? (isDir || File.Exists(path));
        if (!exists)
            return ShellIconService.BrokenIconPlaceholder;

        var cacheKey = BuildFileIconCacheKey(path, preferJumbo, isDir, exists);
        var includeOverlay = cacheKey.Kind == 1;

        return GetOrAddCached(cacheKey, preferJumbo, CacheGroup.Icon, () =>
            ExtractHighResIcon(path, isDir, exists, preferJumbo, includeOverlay));
    }

    private ImageSource? GetOrAddCached(IconCacheKey key, bool preferJumbo, CacheGroup group, Func<ImageSource?> factory)
    {
        if (_disposed)
            return null;

        try
        {
            if (_cache.TryGetValue(key, out ImageSource? cached))
                return cached;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        var groupToken = TryGetGroupToken(group);
        var created = factory();
        if (created is not null)
        {
            SafeCacheSet(key, created, new MemoryCacheEntryOptions
            {
                Size = preferJumbo ? 4 : 1,
                SlidingExpiration = TimeSpan.FromMinutes(30)
            }, groupToken);
        }
        return created;
    }

    private static ImageSource? ConvertHBitmapToFrozenBitmapSource(HBITMAP hBitmap)
    {
        BITMAP bm = default;
        if (PInvoke.GetObject(new HGDIOBJ(hBitmap.Value), sizeof(BITMAP), &bm) == 0
            || bm.bmWidth <= 0
            || bm.bmHeight <= 0)
        {
            return null;
        }

        var width = bm.bmWidth;
        var height = bm.bmHeight;

        if (bm.bmBitsPixel == 32)
        {
            var hdc = PInvoke.GetDC(HWND.Null);
            try
            {
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = width,
                        biHeight = -height,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };

                var stride = width * 4;
                using var pixelOwner = SpanOwner<byte>.Allocate(stride * height);
                var pixels = pixelOwner.Span;
                fixed (byte* pPixels = pixels)
                {
                    var scanLines = PInvoke.GetDIBits(
                        hdc,
                        hBitmap,
                        0,
                        (uint)height,
                        pPixels,
                        &bmi,
                        DIB_USAGE.DIB_RGB_COLORS);

                    if (scanLines != 0)
                    {
                        var hasAlpha = false;
                        var isPremultiplied = true;
                        var hasNonZeroRgbWithZeroAlpha = false;
                        for (var i = 0; i < pixels.Length; i += 4)
                        {
                            var b = pixels[i];
                            var g = pixels[i + 1];
                            var r = pixels[i + 2];
                            var a = pixels[i + 3];
                            if (a == 0)
                            {
                                if (b != 0 || g != 0 || r != 0)
                                    hasNonZeroRgbWithZeroAlpha = true;
                            }
                            else
                            {
                                hasAlpha = true;
                                if (b > a || g > a || r > a)
                                    isPremultiplied = false;
                            }
                        }

                        if (hasAlpha && hasNonZeroRgbWithZeroAlpha)
                            isPremultiplied = false;

                        var format = !hasAlpha
                            ? PixelFormats.Bgr32
                            : (isPremultiplied ? PixelFormats.Pbgra32 : PixelFormats.Bgra32);

                        var bmpSource = BitmapSource.Create(width, height, 96, 96, format, null, (IntPtr)pPixels, pixels.Length, stride);
                        bmpSource.Freeze();
                        return bmpSource;
                    }
                }
            }
            finally
            {
                if (!hdc.IsNull)
                    PInvoke.ReleaseDC(HWND.Null, hdc);
            }
        }

        var fallback = Imaging.CreateBitmapSourceFromHBitmap(
            (IntPtr)hBitmap.Value,
            IntPtr.Zero,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
        fallback.Freeze();
        return fallback;
    }

    private static int ResolveGenericUnknownFileIconIndex()
    {
        SHFILEINFOW shfi = default;
        nuint res;
        fixed (char* pDummy = ".__fishzeta_unknown_ext__")
        {
            res = PInvoke.SHGetFileInfo(
                new PCWSTR(pDummy),
                FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                &shfi,
                (uint)sizeof(SHFILEINFOW),
                SHGFI_FLAGS.SHGFI_SYSICONINDEX | SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES);
        }

        return res != 0 && shfi.iIcon >= 0 ? (shfi.iIcon & 0x00FFFFFF) : -1;
    }

    internal static bool IsJumboTopLeftPadded(BitmapSource bitmap)
    {
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        if (width < 128 || height < 128)
            return false;

        try
        {
            BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32 || bitmap.Format == PixelFormats.Pbgra32
                ? bitmap
                : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);

            var stride = width * 4;
            var totalBytes = stride * height;
            using var owner = SpanOwner<byte>.Allocate(totalBytes);
            var pixels = owner.Span;
            fixed (byte* pPixels = pixels)
            {
                bgra.CopyPixels(new Int32Rect(0, 0, width, height), (IntPtr)pPixels, totalBytes, stride);
            }

            var innerLimit = Math.Min(72, Math.Min(width, height) / 2);
            var hasTopLeftContent = false;
            var hasOuterContent = false;

            for (var y = 0; y < height; y += 2)
            {
                var rowOffset = y * stride;
                var yInside = y < innerLimit;
                for (var x = 0; x < width; x += 2)
                {
                    var alpha = pixels[rowOffset + x * 4 + 3];
                    if (alpha <= 8)
                        continue;

                    if (yInside && x < innerLimit)
                        hasTopLeftContent = true;
                    else
                        hasOuterContent = true;

                    if (hasOuterContent)
                        return false;
                }
            }

            return hasTopLeftContent && !hasOuterContent;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasBrokenUrlIconFile(string urlPath)
    {
        try
        {
            var linesRead = 0;
            foreach (var rawLine in File.ReadLines(urlPath))
            {
                if (++linesRead > 64)
                    break;

                var line = rawLine.Trim();
                if (!line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = line["IconFile=".Length..].Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(value))
                    return false;

                if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var expanded = Environment.ExpandEnvironmentVariables(value);
                if (Path.IsPathRooted(expanded) && !File.Exists(expanded))
                    return true;

                return false;
            }
        }
        catch
        {
            // Ignore unreadable .url files
        }

        return false;
    }

    private ImageSource? TryExtractViaShellItemImageFactory(string path, bool preferJumbo)
    {
        IShellItemImageFactory? factory = null;
        HBITMAP hBitmap = default;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            HRESULT hr;
            object? obj;
            fixed (char* pPath = path)
            {
                hr = PInvoke.SHCreateItemFromParsingName(new PCWSTR(pPath), null, &iid, out obj);
            }

            if (hr.Failed || obj is not IShellItemImageFactory imageFactory)
                return null;

            factory = imageFactory;
            var size = preferJumbo ? 256 : 64;
            factory.GetImage(
                new SIZE { cx = size, cy = size },
                SIIGBF.SIIGBF_ICONONLY | SIIGBF.SIIGBF_RESIZETOFIT,
                &hBitmap);

            if (hBitmap.IsNull)
                return null;

            return ConvertHBitmapToFrozenBitmapSource(hBitmap);
        }
        catch (Exception ex)
        {
            LogMessages.LogIconExtractionFailed(_logger, ex, path);
            return null;
        }
        finally
        {
            if (!hBitmap.IsNull)
                PInvoke.DeleteObject(new HGDIOBJ(hBitmap.Value));

            if (factory is not null)
                Marshal.ReleaseComObject(factory);
        }
    }

    private static ImageSource? TryDecodeIcoFile(string icoPath)
    {
        try
        {
            using var fs = new FileStream(icoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = new IconBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var best = decoder.Frames
                .OrderByDescending(f => f.PixelWidth * f.PixelHeight)
                .FirstOrDefault();
            if (best is null)
                return null;

            best.Freeze();
            return best;
        }
        catch
        {
            return null;
        }
    }

    private ImageSource? ExtractVirtualShellIcon(string shellUri, bool preferJumbo)
    {
        var parseName = SystemShellIcons.ToShellParseName(shellUri);
        ITEMIDLIST* pidl = null;
        try
        {
            if (PInvoke.SHParseDisplayName(parseName, null, out pidl, 0).Failed || pidl == null)
                return null;

            SHFILEINFOW shfi = default;
            var res = PInvoke.SHGetFileInfo(
                new PCWSTR((char*)pidl),
                0,
                &shfi,
                (uint)sizeof(SHFILEINFOW),
                SHGFI_FLAGS.SHGFI_PIDL | SHGFI_FLAGS.SHGFI_SYSICONINDEX);

            if (res != 0 && shfi.iIcon >= 0)
            {
                if (preferJumbo)
                {
                    var jumboImg = TryExtractFromImageList(shfi.iIcon, 0, (int)PInvoke.SHIL_JUMBO);
                    if (jumboImg is not null && !(jumboImg is BitmapSource jb && IsJumboTopLeftPadded(jb)))
                        return jumboImg;
                }

                var img = TryExtractFromImageList(shfi.iIcon, 0, (int)PInvoke.SHIL_EXTRALARGE);
                if (img is not null)
                    return img;
            }

            SHFILEINFOW shfiIcon = default;
            var resIcon = PInvoke.SHGetFileInfo(
                new PCWSTR((char*)pidl),
                0,
                &shfiIcon,
                (uint)sizeof(SHFILEINFOW),
                SHGFI_FLAGS.SHGFI_PIDL | SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_LARGEICON);

            if (resIcon != 0 && shfiIcon.hIcon != HICON.Null)
            {
                try
                {
                    return CreateFrozenBitmap(shfiIcon.hIcon);
                }
                finally
                {
                    PInvoke.DestroyIcon(shfiIcon.hIcon);
                }
            }

            return null;
        }
        finally
        {
            if (pidl != null)
                PInvoke.CoTaskMemFree(pidl);
        }
    }

    private ImageSource? ExtractHighResIcon(
        string path,
        bool isDirectory,
        bool exists,
        bool preferJumbo,
        bool includeOverlay = false,
        bool allowShortcutTargetFallback = true)
    {
        ShortcutTargetInfo? lnkTarget = null;
        var ext = (!isDirectory && exists) ? Path.GetExtension(path) : string.Empty;

        if (exists && !isDirectory)
        {
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                lnkTarget = ShellLinkHelper.ResolveShortcutTarget(path);
                if (lnkTarget is { Exists: false })
                    return ShellIconService.BrokenIconPlaceholder;

                if (lnkTarget is { Exists: true, HasBrokenIconLocation: true } && allowShortcutTargetFallback)
                {
                    var targetIcon = ExtractHighResIcon(
                        lnkTarget.TargetPath,
                        Directory.Exists(lnkTarget.TargetPath),
                        exists: true,
                        preferJumbo,
                        includeOverlay: false,
                        allowShortcutTargetFallback: false);
                    return targetIcon ?? ShellIconService.BrokenIconPlaceholder;
                }
            }
            else if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase) && HasBrokenUrlIconFile(path))
            {
                return ShellIconService.BrokenIconPlaceholder;
            }
        }

        var attributes = isDirectory
            ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY
            : FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL;

        var indexFlags = SHGFI_FLAGS.SHGFI_SYSICONINDEX;
        if (exists)
        {
            // SHGFI_OVERLAYINDEX requires SHGFI_ICON per Win32 docs; skip SHGFI_ICON otherwise
            // to avoid constructing and immediately destroying a 32x32 GDI HICON on every lookup.
            if (includeOverlay)
                indexFlags |= SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_OVERLAYINDEX;
        }
        else
        {
            indexFlags |= SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES;
        }

        SHFILEINFOW shfi = default;
        nuint res;
        try
        {
            fixed (char* pPath = path)
            {
                res = PInvoke.SHGetFileInfo(new PCWSTR(pPath), attributes, &shfi, (uint)sizeof(SHFILEINFOW), indexFlags);
            }

            if (res != 0 && shfi.iIcon >= 0)
            {
                var iconIndex = shfi.iIcon & 0x00FFFFFF;
                var overlayIndex = (exists && includeOverlay) ? ((shfi.iIcon >> 24) & 0xFF) : 0;

                var isSuspiciousGenericIcon = exists
                    && !isDirectory
                    && IsPerFileUniqueExtension(ext)
                    && GenericUnknownFileIconIndex.Value >= 0
                    && iconIndex == GenericUnknownFileIconIndex.Value;

                if (isSuspiciousGenericIcon)
                {
                    var factoryImg = TryExtractViaShellItemImageFactory(path, preferJumbo);
                    if (factoryImg is not null && !(preferJumbo && factoryImg is BitmapSource fbs && IsJumboTopLeftPadded(fbs)))
                        return factoryImg;

                    if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                        && allowShortcutTargetFallback
                        && lnkTarget is { Exists: true })
                    {
                        var targetIcon = ExtractHighResIcon(
                            lnkTarget.TargetPath,
                            Directory.Exists(lnkTarget.TargetPath),
                            exists: true,
                            preferJumbo,
                            includeOverlay: false,
                            allowShortcutTargetFallback: false);
                        if (targetIcon is not null)
                            return targetIcon;
                    }

                    if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
                        return TryDecodeIcoFile(path) ?? ShellIconService.BrokenIconPlaceholder;
                }

                if (preferJumbo)
                {
                    var jumbo = TryExtractFromImageList(iconIndex, overlayIndex, (int)PInvoke.SHIL_JUMBO);
                    if (jumbo is BitmapSource jumboBmp && IsJumboTopLeftPadded(jumboBmp))
                    {
                        if (exists)
                        {
                            var factoryJumbo = TryExtractViaShellItemImageFactory(path, preferJumbo: true);
                            if (factoryJumbo is not null && !(factoryJumbo is BitmapSource fjBmp && IsJumboTopLeftPadded(fjBmp)))
                                return factoryJumbo;
                        }
                    }
                    else if (jumbo is not null)
                    {
                        return jumbo;
                    }
                }

                var highRes = TryExtractFromImageList(iconIndex, overlayIndex, (int)PInvoke.SHIL_EXTRALARGE);
                if (highRes is not null)
                    return highRes;
            }

            if (shfi.hIcon != HICON.Null)
                return CreateFrozenBitmap(shfi.hIcon);
        }
        finally
        {
            if (shfi.hIcon != HICON.Null)
                PInvoke.DestroyIcon(shfi.hIcon);
        }

        var classic = ExtractClassicIcon(path, attributes, exists);
        if (classic is not null)
            return classic;

        if (exists)
            return TryExtractViaShellItemImageFactory(path, preferJumbo) ?? ShellIconService.BrokenIconPlaceholder;

        return null;
    }

    [ThreadStatic]
    private static IImageList? t_jumboImageList;
    [ThreadStatic]
    private static IImageList? t_extraLargeImageList;

    private static IImageList? GetOrAcquireThreadImageList(int shilSize, out bool shouldRelease)
    {
        shouldRelease = false;
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            if (shilSize == (int)PInvoke.SHIL_JUMBO)
            {
                if (t_jumboImageList is not null)
                    return t_jumboImageList;
                if (PInvoke.SHGetImageList<IImageList>(shilSize, out var list).Succeeded && list is not null)
                {
                    t_jumboImageList = list;
                    return list;
                }
                return null;
            }

            if (shilSize == (int)PInvoke.SHIL_EXTRALARGE)
            {
                if (t_extraLargeImageList is not null)
                    return t_extraLargeImageList;
                if (PInvoke.SHGetImageList<IImageList>(shilSize, out var list).Succeeded && list is not null)
                {
                    t_extraLargeImageList = list;
                    return list;
                }
                return null;
            }
        }

        if (PInvoke.SHGetImageList<IImageList>(shilSize, out var transient).Failed || transient is null)
            return null;

        shouldRelease = true;
        return transient;
    }

    private ImageSource? TryExtractFromImageList(int iconIndex, int overlayIndex, int shilSize)
    {
        IImageList? imageList = null;
        var shouldRelease = false;
        try
        {
            imageList = GetOrAcquireThreadImageList(shilSize, out shouldRelease);
            if (imageList is null)
                return null;

            var drawFlags = (uint)IMAGE_LIST_DRAW_STYLE.ILD_TRANSPARENT;
            if (overlayIndex is >= 1 and <= 15)
                drawFlags |= (uint)overlayIndex << 8;

            HICON hIcon = default;
            imageList.GetIcon(iconIndex, drawFlags, &hIcon);
            if (hIcon == HICON.Null)
                return null;

            try
            {
                return CreateFrozenBitmap(hIcon);
            }
            finally
            {
                PInvoke.DestroyIcon(hIcon);
            }
        }
        catch (Exception ex)
        {
            if (!shouldRelease)
            {
                if (shilSize == (int)PInvoke.SHIL_JUMBO)
                    t_jumboImageList = null;
                else if (shilSize == (int)PInvoke.SHIL_EXTRALARGE)
                    t_extraLargeImageList = null;
            }
            LogMessages.LogImageListIconFailed(_logger, ex, iconIndex, shilSize);
            return null;
        }
        finally
        {
            if (shouldRelease && imageList is not null)
                Marshal.ReleaseComObject(imageList);
        }
    }

    private static ImageSource? ExtractClassicIcon(string path, FILE_FLAGS_AND_ATTRIBUTES attributes, bool exists)
    {
        var flags = SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_LARGEICON;
        if (!exists)
            flags |= SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES;

        SHFILEINFOW shfi = default;
        nuint result;
        fixed (char* pPath = path)
        {
            result = PInvoke.SHGetFileInfo(new PCWSTR(pPath), attributes, &shfi, (uint)sizeof(SHFILEINFOW), flags);
        }

        if (result == 0 || shfi.hIcon == HICON.Null)
            return null;

        try
        {
            return CreateFrozenBitmap(shfi.hIcon);
        }
        finally
        {
            PInvoke.DestroyIcon(shfi.hIcon);
        }
    }

    private static ImageSource CreateFrozenBitmap(HICON hIcon)
    {
        var bitmap = Imaging.CreateBitmapSourceFromHIcon(
            (IntPtr)hIcon,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _diskSaveWorker?.Dispose();
        _thumbnailQueue.Dispose();
        _iconQueue.Dispose();

        foreach (var key in _inFlightThumbnails.Keys.ToList())
            CompleteCallbacks(_inFlightThumbnails, key, null);
        foreach (var key in _inFlightIcons.Keys.ToList())
            CompleteCallbacks(_inFlightIcons, key, null);

        lock (_tokenLock)
        {
            try { _iconGroupCts.Cancel(); } catch { }
            try { _thumbnailGroupCts.Cancel(); } catch { }
            try { _virtualGroupCts.Cancel(); } catch { }
            try { _iconGroupCts.Dispose(); } catch { }
            try { _thumbnailGroupCts.Dispose(); } catch { }
            try { _virtualGroupCts.Dispose(); } catch { }
        }

        if (_ownsMemoryCache)
            _cache.Dispose();
    }
}

public static class ShellIconService
{
    private static readonly HashSet<string> ThumbnailCapableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Images
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".bmp", ".dib",
        ".webp", ".tif", ".tiff", ".heic", ".heif", ".avif", ".svg",
        ".psd", ".raw", ".cr2", ".nef", ".arw", ".dng", ".tga", ".dds",
        // Videos
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv",
        ".mpg", ".mpeg", ".3gp", ".ts", ".mts", ".m2ts",
        // Documents & Design
        ".pdf", ".docx", ".xlsx", ".pptx", ".epub", ".ai", ".eps"
    };

    private static readonly Lazy<ImageSource> LazyBrokenIcon = new(CreateBrokenIconPlaceholder);
    private static readonly Lazy<IShellIconService> FallbackInstance = new(() => new ShellIconServiceInstance());
    private static IShellIconService? _boundInstance;

    public static ImageSource BrokenIconPlaceholder => LazyBrokenIcon.Value;

    internal static bool ShouldPreferJumbo(int iconSizeDips, double dpiScale = 0)
    {
        if (dpiScale <= 0)
        {
            var (sx, sy) = MonitorHelper.GetPrimaryMonitorDpiScale();
            dpiScale = Math.Max(1.0, Math.Max(sx, sy));
        }

        return Math.Round(iconSizeDips * dpiScale) > 48;
    }

    private static ImageSource CreateBrokenIconPlaceholder()
    {
        var group = new DrawingGroup();

        var fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(215, 72, 76, 84));
        fill.Freeze();
        var stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 255, 255, 255));
        stroke.Freeze();
        var borderPen = new System.Windows.Media.Pen(stroke, 2.5);
        borderPen.Freeze();

        var bg = new GeometryDrawing(fill, borderPen, new RectangleGeometry(new Rect(6, 6, 52, 52), 12, 12));
        bg.Freeze();
        group.Children.Add(bg);

        var markBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(245, 255, 255, 255));
        markBrush.Freeze();
        var markPen = new System.Windows.Media.Pen(markBrush, 4.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        markPen.Freeze();

        var curve = Geometry.Parse("M 23.5,24.5 C 23.5,19 27.5,16 32.5,16 C 37.8,16 41.5,19.2 41.5,23.8 C 41.5,27.5 39.2,29.6 35.8,31.5 C 33.4,32.9 32.2,34.4 32.2,37.2 L 32.2,39.2");
        curve.Freeze();
        var stemDrawing = new GeometryDrawing(null, markPen, curve);
        stemDrawing.Freeze();
        group.Children.Add(stemDrawing);

        var dotGeo = new EllipseGeometry(new System.Windows.Point(32.2, 46.8), 2.9, 2.9);
        dotGeo.Freeze();
        var dotDrawing = new GeometryDrawing(markBrush, null, dotGeo);
        dotDrawing.Freeze();
        group.Children.Add(dotDrawing);

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    internal static IShellIconService Current => Volatile.Read(ref _boundInstance) ?? FallbackInstance.Value;

    public static void BindInstance(IShellIconService? instance)
        => Volatile.Write(ref _boundInstance, instance);

    public static bool MayHaveThumbnail(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || SystemShellIcons.IsShellVirtualPath(path))
            return false;

        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ThumbnailCapableExtensions.Contains(ext);
    }

    public static bool TryGetCachedThumbnail(
        string path,
        bool preferJumbo,
        long lastWriteTicks,
        out ImageSource? thumbnail,
        out bool knownNoThumbnail)
        => Current.TryGetCachedThumbnail(path, preferJumbo, lastWriteTicks, out thumbnail, out knownNoThumbnail);

    public static void QueueThumbnail(
        string path,
        bool preferJumbo,
        long lastWriteTicks,
        Action<ImageSource?> onCompleted)
        => Current.QueueThumbnail(path, preferJumbo, lastWriteTicks, onCompleted);

    public static void QueueThumbnail(
        string path,
        bool preferJumbo,
        long? knownLastWriteTicks,
        Action<ImageSource?> onCompleted,
        Func<bool>? shouldProcess = null)
        => Current.QueueThumbnail(path, preferJumbo, knownLastWriteTicks, onCompleted, shouldProcess);

    public static bool TryGetCachedIcon(
        string path,
        bool preferJumbo,
        bool knownIsDirectory,
        bool knownExists,
        out ImageSource? icon)
        => Current.TryGetCachedIcon(path, preferJumbo, knownIsDirectory, knownExists, out icon);

    public static bool TryGetCachedFallbackIcon(string path, bool isDirectory, bool preferJumbo, out ImageSource? icon)
        => Current.TryGetCachedFallbackIcon(path, isDirectory, preferJumbo, out icon);

    public static ImageSource? GetFastFallbackIcon(string path, bool isDirectory, bool preferJumbo)
        => Current.GetFastFallbackIcon(path, isDirectory, preferJumbo);

    public static void QueueIcon(
        string path,
        bool preferJumbo,
        bool knownIsDirectory,
        bool knownExists,
        Action<ImageSource?> onCompleted,
        Func<bool>? shouldProcess = null)
        => Current.QueueIcon(path, preferJumbo, knownIsDirectory, knownExists, onCompleted, shouldProcess);

    public static ImageSource? GetIcon(
        string path,
        bool preferJumbo = false,
        bool? knownIsDirectory = null,
        bool? knownExists = null)
        => Current.GetIcon(path, preferJumbo, knownIsDirectory, knownExists);
}
