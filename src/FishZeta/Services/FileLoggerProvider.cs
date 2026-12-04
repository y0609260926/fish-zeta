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

    private readonly string _logDir;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxRetainedFiles;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _channel;
    private readonly ConcurrentQueue<ManualResetEventSlim> _flushWaiters = new();
    private readonly ManualResetEventSlim _writerStopped = new(false);
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();
    private StreamWriter? _writer;
    private string? _currentDateKey;
    private long _currentFileBytes;
    private int _currentFileIndex;
    private volatile int _minLevel;
    private volatile bool _disposed;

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
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _logDir = Path.Combine(localAppData, "FishZeta", "logs");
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

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4096)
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
        if (_disposed)
            return;

        _channel.Writer.TryWrite(line);
    }

    public void Flush(int timeoutMs = 1500)
    {
        if (_disposed)
            return;

        using var mre = new ManualResetEventSlim(false);
        _flushWaiters.Enqueue(mre);
        if (!_channel.Writer.TryWrite(FlushSentinel))
        {
            DrainFlushWaiters();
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
                while (_channel.Reader.TryRead(out var line))
                {
                    if (!ReferenceEquals(line, FlushSentinel))
                        WriteLineToDisk(line);
                }

                try { _writer?.Flush(); } catch { }
                DrainFlushWaiters();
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

            DrainFlushWaiters();
            try { _writerStopped.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void DrainFlushWaiters()
    {
        while (_flushWaiters.TryDequeue(out var waiter))
        {
            try { waiter.Set(); } catch { }
        }
    }

    private void WriteLineToDisk(string line)
    {
        try
        {
            var dateKey = DateTime.Now.ToString("yyyyMMdd");
            var lineBytes = Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(Environment.NewLine);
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
        if (_disposed)
            return;
        _disposed = true;

        _channel.Writer.TryComplete();
        var stopped = _writerStopped.Wait(1500);
        if (stopped)
            _writerStopped.Dispose();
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
