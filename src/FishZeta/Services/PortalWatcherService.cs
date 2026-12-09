using System.Collections.Concurrent;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class PortalWatcherService : IDisposable
{
    private readonly ILogger<PortalWatcherService> _logger;
    private readonly ConcurrentDictionary<string, WatcherEntry> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _syncRoot = new();
    private volatile bool _disposed;

    public PortalWatcherService(ILogger<PortalWatcherService>? logger = null)
    {
        _logger = logger ?? NullLogger<PortalWatcherService>.Instance;
    }

    public void Watch(
        string key,
        string directoryPath,
        Action onChanged,
        int debounceMs = 250,
        bool watchLastWrite = false)
    {
        if (_disposed)
            return;

        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            Unwatch(key);
            return;
        }

        WatcherEntry? created = null;
        try
        {
            created = new WatcherEntry(key, directoryPath, onChanged, debounceMs, watchLastWrite, _logger, RebuildEntry);
        }
        catch (Exception ex)
        {
            LogMessages.LogPortalWatcherError(_logger, ex, key, directoryPath);
            Unwatch(key);
            return;
        }

        WatcherEntry? displaced = null;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                displaced = created;
            }
            else
            {
                _watchers.TryRemove(key, out displaced);
                _watchers[key] = created;
            }
        }

        displaced?.Dispose();
    }

    private void RebuildEntry(WatcherEntry failedEntry, string key, string directoryPath, Action onChanged, int debounceMs, bool watchLastWrite)
    {
        if (_disposed)
            return;

        lock (_syncRoot)
        {
            if (_disposed || !_watchers.TryGetValue(key, out var current) || !ReferenceEquals(current, failedEntry))
                return;
        }

        Watch(key, directoryPath, onChanged, debounceMs, watchLastWrite);
        if (_watchers.ContainsKey(key))
        {
            LogMessages.LogPortalWatcherRebuilt(_logger, key, directoryPath);
            try { onChanged(); } catch (Exception ex) { LogMessages.LogPortalWatcherError(_logger, ex, key, directoryPath); }
        }
    }

    public void Unwatch(string key)
    {
        WatcherEntry? existing;
        lock (_syncRoot)
        {
            _watchers.TryRemove(key, out existing);
        }
        existing?.Dispose();
    }

    private void UnwatchCore(string key)
    {
        if (_watchers.TryRemove(key, out var existing))
        {
            existing.Dispose();
        }
    }

    public void Dispose()
    {
        List<WatcherEntry> toDispose;
        lock (_syncRoot)
        {
            if (_disposed)
                return;
            _disposed = true;

            toDispose = _watchers.Values.ToList();
            _watchers.Clear();
        }

        foreach (var entry in toDispose)
            entry.Dispose();
    }

    private sealed class WatcherEntry : IDisposable
    {
        private readonly string _key;
        private readonly string _path;
        private readonly FileSystemWatcher _watcher;
        private readonly Action _callback;
        private readonly int _debounceMs;
        private readonly bool _watchLastWrite;
        private readonly ILogger _logger;
        private readonly Action<WatcherEntry, string, string, Action, int, bool> _rebuild;
        private readonly Lock _gate = new();
        private readonly System.Threading.Timer _timer;
        private int _rebuildScheduled;
        private volatile bool _disposed;

        public WatcherEntry(
            string key,
            string path,
            Action callback,
            int debounceMs,
            bool watchLastWrite,
            ILogger logger,
            Action<WatcherEntry, string, string, Action, int, bool> rebuild)
        {
            _key = key;
            _path = path;
            _callback = callback;
            _debounceMs = debounceMs;
            _watchLastWrite = watchLastWrite;
            _logger = logger;
            _rebuild = rebuild;
            _timer = new System.Threading.Timer(_ =>
            {
                if (_disposed)
                    return;
                try
                {
                    _callback();
                }
                catch (Exception ex)
                {
                    LogMessages.LogPortalWatcherError(_logger, ex, _key, _path);
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            var filter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
            if (watchLastWrite)
                filter |= NotifyFilters.LastWrite;

            _watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 65536,
                NotifyFilter = filter
            };

            _watcher.Created += OnEvent;
            _watcher.Deleted += OnEvent;
            _watcher.Renamed += OnRenamed;
            _watcher.Error += OnError;
            if (watchLastWrite)
                _watcher.Changed += OnEvent;

            // Enable events only after all handlers are subscribed
            _watcher.EnableRaisingEvents = true;
        }

        private void OnEvent(object sender, FileSystemEventArgs e) => Schedule();
        private void OnRenamed(object sender, RenamedEventArgs e) => Schedule();

        private void OnError(object sender, ErrorEventArgs e)
        {
            if (_disposed || Interlocked.CompareExchange(ref _rebuildScheduled, 1, 0) != 0)
                return;

            LogMessages.LogPortalWatcherError(_logger, e.GetException(), _key, _path);
            RebuildAfterDelayAsync().SafeFireAndForget(_logger, "PortalWatcherRebuild");
        }

        private async Task RebuildAfterDelayAsync()
        {
            int[] delaysMs = [500, 2000, 5000];
            foreach (var delay in delaysMs)
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (_disposed)
                    return;

                if (Directory.Exists(_path))
                {
                    _rebuild(this, _key, _path, _callback, _debounceMs, _watchLastWrite);
                    return;
                }
            }

            Volatile.Write(ref _rebuildScheduled, 0);
        }

        private void Schedule()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _timer.Change(_debounceMs, Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _timer.Dispose();
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnEvent;
                _watcher.Deleted -= OnEvent;
                _watcher.Renamed -= OnRenamed;
                _watcher.Error -= OnError;
                if (_watchLastWrite)
                    _watcher.Changed -= OnEvent;
                _watcher.Dispose();
            }
        }
    }
}
