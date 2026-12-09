using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

public sealed class FileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private const long DefaultMaxFileSizeBytes = 5 * 1024 * 1024;
    private const int DefaultMaxRetainedFiles = 14;
    private const string FlushSentinel = "__FISHZETA_FLUSH__";
    private static readonly int NewLineByteCount = Encoding.UTF8.GetByteCount(Environment.NewLine);

    private readonly record struct LogQueueEntry(long Seq, string Line);
    private readonly record struct FlushWaiter(long TargetSeq, ManualResetEventSlim Signal);

    private readonly string _logDir;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxRetainedFiles;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<LogQueueEntry> _channel;
    private readonly ConcurrentQueue<FlushWaiter> _flushWaiters = new();
    private readonly ManualResetEventSlim _writerStopped = new(false);
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();
    private StreamWriter? _writer;
    private string? _currentDateKey;
    private int _cachedDayStamp;
    private string _cachedDateKey = string.Empty;
    private long _currentFileBytes;
    private int _currentFileIndex;
    private long _enqueuedSeq;
    private long _processedSeq;
    private volatile int _minLevel;
    private int _disposed;

    public string LogDirectory => _logDir;

    public LogLevel MinimumLevel
    {
        get => (LogLevel)_minLevel;
        set => _minLevel = (int)value;
    }

    public FileLoggerProvider(
        string? customLogDirectory = null,
        LogLevel minLevel = LogLevel.Information,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes,
        int maxRetainedFiles = DefaultMaxRetainedFiles)
    {
        _minLevel = (int)minLevel;
        _maxFileSizeBytes = Math.Max(1024, maxFileSizeBytes);
        _maxRetainedFiles = Math.Max(1, maxRetainedFiles);

        if (!string.IsNullOrWhiteSpace(customLogDirectory))
        {
            _logDir = customLogDirectory;
        }
        else
        {
            _logDir = AppPaths.LogsDirectory;
        }

        try
        {
            Directory.CreateDirectory(_logDir);
            PruneOldLogs(_maxRetainedFiles);
        }
        catch
        {
            // Logging must never crash startup
        }

        _channel = Channel.CreateBounded<LogQueueEntry>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _ = Task.Run(WriterLoopAsync);
    }

    public void SetMinimumLevel(LogLevel level) => MinimumLevel = level;

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
        => _scopeProvider = scopeProvider ?? new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new FileLogger(name, this));

    internal void EnqueueLine(string line)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var seq = Interlocked.Increment(ref _enqueuedSeq);
        _channel.Writer.TryWrite(new LogQueueEntry(seq, line));
    }

    public void Flush(int timeoutMs = 1500)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var targetSeq = Volatile.Read(ref _enqueuedSeq);
        if (Volatile.Read(ref _processedSeq) >= targetSeq && targetSeq == 0)
            return;

        using var mre = new ManualResetEventSlim(false);
        _flushWaiters.Enqueue(new FlushWaiter(targetSeq, mre));
        if (!_channel.Writer.TryWrite(new LogQueueEntry(targetSeq, FlushSentinel)))
        {
            DrainFlushWaiters(long.MaxValue);
            return;
        }

        mre.Wait(timeoutMs);
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var entry))
                {
                    if (!ReferenceEquals(entry.Line, FlushSentinel))
                        WriteLineToDisk(entry.Line);

                    if (entry.Seq > _processedSeq)
                        Volatile.Write(ref _processedSeq, entry.Seq);
                }

                try { _writer?.Flush(); } catch { }
                DrainFlushWaiters(Volatile.Read(ref _processedSeq));
            }
        }
        catch
        {
            // Never crash background writer
        }
        finally
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
                _writer = null;
            }
            catch { }

            DrainFlushWaiters(long.MaxValue);
            try { _writerStopped.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void DrainFlushWaiters(long processedSeq)
    {
        List<FlushWaiter>? pending = null;
        while (_flushWaiters.TryDequeue(out var waiter))
        {
            if (waiter.TargetSeq <= processedSeq)
            {
                try { waiter.Signal.Set(); } catch { }
            }
            else
            {
                pending ??= new List<FlushWaiter>(2);
                pending.Add(waiter);
            }
        }

        if (pending is not null)
        {
            foreach (var waiter in pending)
                _flushWaiters.Enqueue(waiter);
        }
    }

    private string GetTodayDateKey()
    {
        var now = DateTime.Now;
        var dayStamp = now.Year * 10000 + now.Month * 100 + now.Day;
        if (dayStamp != _cachedDayStamp)
        {
            _cachedDayStamp = dayStamp;
            _cachedDateKey = now.ToString("yyyyMMdd");
        }
        return _cachedDateKey;
    }

    private void WriteLineToDisk(string line)
    {
        try
        {
            var dateKey = GetTodayDateKey();
            var lineBytes = Encoding.UTF8.GetByteCount(line) + NewLineByteCount;
            var sizeExceeded = _currentFileBytes > 0 && _currentFileBytes + lineBytes > _maxFileSizeBytes;

            if (_writer is null
                || !string.Equals(_currentDateKey, dateKey, StringComparison.Ordinal)
                || sizeExceeded)
            {
                OpenOrRotateWriter(dateKey, forceRotate: sizeExceeded);
            }

            _writer!.WriteLine(line);
            _currentFileBytes += lineBytes;
        }
        catch
        {
            // Ignore transient file contention
        }
    }

    private void OpenOrRotateWriter(string dateKey, bool forceRotate = false)
    {
        _writer?.Flush();
        _writer?.Dispose();
        _writer = null;

        Directory.CreateDirectory(_logDir);

        if (!string.Equals(_currentDateKey, dateKey, StringComparison.Ordinal))
        {
            _currentDateKey = dateKey;
            _currentFileIndex = FindStartIndexForDate(dateKey);
        }
        else if (forceRotate || _currentFileBytes >= _maxFileSizeBytes)
        {
            _currentFileIndex++;
        }

        string path;
        while (true)
        {
            path = BuildLogPath(dateKey, _currentFileIndex);
            if (!File.Exists(path) || new FileInfo(path).Length < _maxFileSizeBytes)
                break;
            _currentFileIndex++;
        }

        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _currentFileBytes = fs.Length;
        _writer = new StreamWriter(fs, Encoding.UTF8) { AutoFlush = false };
        PruneOldLogs(_maxRetainedFiles);
    }

    private int FindStartIndexForDate(string dateKey)
    {
        var prefix = $"fishzeta-{dateKey}";
        var maxIdx = 0;
        foreach (var file in Directory.EnumerateFiles(_logDir, $"{prefix}*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (name.Length > prefix.Length + 1 && name[prefix.Length] == '-'
                && int.TryParse(name[(prefix.Length + 1)..], out var idx)
                && idx > maxIdx)
            {
                maxIdx = idx;
            }
        }
        return maxIdx;
    }

    private string BuildLogPath(string dateKey, int index)
        => index <= 0
            ? Path.Combine(_logDir, $"fishzeta-{dateKey}.log")
            : Path.Combine(_logDir, $"fishzeta-{dateKey}-{index:D2}.log");

    private void PruneOldLogs(int maxFiles)
    {
        try
        {
            var files = new DirectoryInfo(_logDir).EnumerateFiles("fishzeta-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(maxFiles);

            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        _writerStopped.Wait(1500);
        _loggers.Clear();
    }

    private sealed class FileLogger(string category, FileLoggerProvider owner) : ILogger
    {
        private readonly string _shortCategory = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
            => owner._scopeProvider.Push(state);

        public bool IsEnabled(LogLevel logLevel)
            => logLevel != LogLevel.None && logLevel >= owner.MinimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var msg = formatter(state, exception);
            var sb = new StringBuilder(160);
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            sb.Append(" [").Append(logLevel).Append("] ");
            if (eventId.Id != 0)
                sb.Append('(').Append(eventId.Id).Append(") ");
            sb.Append(_shortCategory).Append(": ").Append(msg);

            owner._scopeProvider.ForEachScope(static (scope, builder) =>
            {
                builder.Append(" => [").Append(scope).Append(']');
            }, sb);

            if (exception is not null)
                sb.AppendLine().Append(exception);

            owner.EnqueueLine(sb.ToString());
        }
    }
}
