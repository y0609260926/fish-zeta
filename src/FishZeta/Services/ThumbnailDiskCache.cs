using System.IO;
using System.IO.Hashing;
using System.Text;
using System.Windows.Media.Imaging;
using CommunityToolkit.HighPerformance.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class ThumbnailDiskCache
{
    private const long DefaultMaxTotalBytes = 64L * 1024 * 1024;
    private readonly string _cacheDir;
    private readonly long _maxTotalBytes;
    private readonly ILogger<ThumbnailDiskCache> _logger;
    private int _writesSincePrune;
    private int _pruning;
    private readonly object _statsLock = new();
    private bool _statsInitialized;
    private int _cachedFileCount;
    private long _cachedTotalBytes;

    public string CacheDirectory => _cacheDir;

    [ActivatorUtilitiesConstructor]
    public ThumbnailDiskCache(ILogger<ThumbnailDiskCache> logger) : this(null, DefaultMaxTotalBytes, logger)
    {
    }

    public ThumbnailDiskCache(
        string? customCacheDirectory = null,
        long maxTotalBytes = DefaultMaxTotalBytes,
        ILogger<ThumbnailDiskCache>? logger = null)
    {
        _maxTotalBytes = Math.Max(1024 * 64, maxTotalBytes);
        _logger = logger ?? NullLogger<ThumbnailDiskCache>.Instance;

        if (!string.IsNullOrWhiteSpace(customCacheDirectory))
        {
            _cacheDir = customCacheDirectory;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cacheDir = Path.Combine(localAppData, "FishZeta", "ThumbCache");
        }
    }

    public static string ComputeCacheKey(string normalizedPath, long lastWriteTicks, long fileLength, bool preferJumbo)
    {
        var input = $"{normalizedPath.ToUpperInvariant()}|{lastWriteTicks}|{fileLength}|{(preferJumbo ? 256 : 96)}";
        Span<byte> hash = stackalloc byte[16];
        var byteCount = Encoding.UTF8.GetByteCount(input);
        using var owner = byteCount <= 512 ? SpanOwner<byte>.Empty : SpanOwner<byte>.Allocate(byteCount);
        Span<byte> utf8 = byteCount <= 512 ? stackalloc byte[byteCount] : owner.Span;
        Encoding.UTF8.GetBytes(input, utf8);
        XxHash128.Hash(utf8, hash);
        return Convert.ToHexString(hash);
    }

    public BitmapSource? TryLoad(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
            return null;

        var path = GetCacheFilePath(cacheKey);
        if (!File.Exists(path))
            return null;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;

            var frame = decoder.Frames[0];
            frame.Freeze();

            try
            {
                var nowUtc = DateTime.UtcNow;
                var lastAccess = File.GetLastAccessTimeUtc(path);
                if (nowUtc - lastAccess > TimeSpan.FromHours(1))
                    File.SetLastAccessTimeUtc(path, nowUtc);
            }
            catch
            {
                // Ignore read-only / access-time update failures
            }

            return frame;
        }
        catch (Exception ex)
        {
            LogMessages.LogThumbnailExtractionFailed(_logger, ex, path);
            return null;
        }
    }

    public void Save(string cacheKey, BitmapSource bitmap)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        try
        {
            Directory.CreateDirectory(_cacheDir);
            var targetPath = GetCacheFilePath(cacheKey);
            if (File.Exists(targetPath))
                return;

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));

            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            long writtenBytes;
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(fs);
                    writtenBytes = fs.Length;
                }
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }

            lock (_statsLock)
            {
                if (_statsInitialized)
                {
                    _cachedFileCount++;
                    _cachedTotalBytes += writtenBytes;
                }
            }

            if (Interlocked.Increment(ref _writesSincePrune) % 32 == 0)
                PruneIfOverBudget();
        }
        catch (Exception ex)
        {
            LogMessages.LogThumbnailExtractionFailed(_logger, ex, cacheKey);
        }
    }

    public void Clear()
    {
        try
        {
            if (!Directory.Exists(_cacheDir))
                return;

            foreach (var file in new DirectoryInfo(_cacheDir).EnumerateFiles("*.png"))
            {
                try { file.Delete(); } catch { }
            }

            lock (_statsLock)
            {
                _statsInitialized = true;
                _cachedFileCount = 0;
                _cachedTotalBytes = 0;
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public (int FileCount, long TotalBytes) GetDiskUsageStats()
    {
        lock (_statsLock)
        {
            if (_statsInitialized)
                return (_cachedFileCount, _cachedTotalBytes);
        }

        try
        {
            if (!Directory.Exists(_cacheDir))
            {
                lock (_statsLock)
                {
                    _statsInitialized = true;
                    _cachedFileCount = 0;
                    _cachedTotalBytes = 0;
                }
                return (0, 0);
            }

            var count = 0;
            long total = 0;
            foreach (var fi in new DirectoryInfo(_cacheDir).EnumerateFiles("*.png"))
            {
                try
                {
                    total += fi.Length;
                    count++;
                }
                catch { }
            }

            lock (_statsLock)
            {
                _statsInitialized = true;
                _cachedFileCount = count;
                _cachedTotalBytes = total;
            }
            return (count, total);
        }
        catch
        {
            return (0, 0);
        }
    }

    private void PruneIfOverBudget()
    {
        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0)
            return;

        try
        {
            if (!Directory.Exists(_cacheDir))
                return;

            var files = new DirectoryInfo(_cacheDir)
                .EnumerateFiles("*.png")
                .OrderByDescending(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc)
                .ToList();

            long running = 0;
            var keptCount = 0;
            long keptBytes = 0;
            foreach (var f in files)
            {
                var len = f.Length;
                running += len;
                if (running > _maxTotalBytes)
                {
                    try { f.Delete(); } catch { }
                }
                else
                {
                    keptCount++;
                    keptBytes += len;
                }
            }

            lock (_statsLock)
            {
                _statsInitialized = true;
                _cachedFileCount = keptCount;
                _cachedTotalBytes = keptBytes;
            }
        }
        catch
        {
            // Ignore pruning errors
        }
        finally
        {
            Volatile.Write(ref _pruning, 0);
        }
    }

    private string GetCacheFilePath(string cacheKey) => Path.Combine(_cacheDir, $"{cacheKey}.png");
}
