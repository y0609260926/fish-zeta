using System.Text.Json;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fish.Precursor.Kernel.Weather;

public interface IWeatherService
{
    Task<WeatherSnapshot?> GetWeatherAsync(
        GeoLocation location,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}

public sealed class PrecursorWeatherService : IWeatherService
{
    private readonly IWeatherProvider _provider;
    private readonly string _cacheFilePath;
    private readonly TimeSpan _cacheTtl;
    private readonly ILogger<PrecursorWeatherService> _logger;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private Dictionary<string, WeatherSnapshot>? _cache;

    public PrecursorWeatherService(
        IWeatherProvider provider,
        string cacheDirectory,
        TimeSpan? cacheTtl = null,
        ILogger<PrecursorWeatherService>? logger = null)
    {
        _provider = provider;
        _cacheFilePath = Path.Combine(cacheDirectory, "precursor-weather-cache.json");
        _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(20);
        _logger = logger ?? NullLogger<PrecursorWeatherService>.Instance;
    }

    public async Task<WeatherSnapshot?> GetWeatherAsync(
        GeoLocation location,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var key = location.CacheKey;
        WeatherSnapshot? cached = null;

        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureCacheLoadedLocked();
            if (_cache!.TryGetValue(key, out var existing))
            {
                cached = existing with { Location = location, FromCache = true };
                if (!forceRefresh && DateTimeOffset.UtcNow - existing.FetchedUtc < _cacheTtl)
                    return cached;
            }
        }
        finally
        {
            _cacheLock.Release();
        }

        try
        {
            var fresh = await _provider.FetchAsync(location, cancellationToken).ConfigureAwait(false);
            await SaveEntryAsync(key, fresh, cancellationToken).ConfigureAwait(false);
            return fresh;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Weather fetch failed for '{Location}'; falling back to cached data.", location.DisplayName);
            return cached;
        }
    }

    private async Task SaveEntryAsync(string key, WeatherSnapshot snapshot, CancellationToken cancellationToken)
    {
        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureCacheLoadedLocked();
            _cache![key] = snapshot with { FromCache = false };

            // Keep cache bounded to 16 recent locations
            if (_cache.Count > 16)
            {
                var oldest = _cache
                    .OrderBy(kv => kv.Value.FetchedUtc)
                    .Take(_cache.Count - 16)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var oldKey in oldest)
                    _cache.Remove(oldKey);
            }

            PersistCacheLocked();
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private void EnsureCacheLoadedLocked()
    {
        if (_cache is not null)
            return;

        _cache = new Dictionary<string, WeatherSnapshot>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_cacheFilePath))
            return;

        try
        {
            using var stream = File.OpenRead(_cacheFilePath);
            var doc = JsonSerializer.Deserialize(stream, KernelJsonContext.Default.WeatherDiskCacheDocument);
            if (doc?.Entries is not null)
            {
                foreach (var (k, v) in doc.Entries)
                    _cache[k] = v;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load weather disk cache from {Path}", _cacheFilePath);
        }
    }

    private void PersistCacheLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = _cacheFilePath + ".tmp";
            var doc = new WeatherDiskCacheDocument
            {
                Version = 1,
                Entries = new Dictionary<string, WeatherSnapshot>(_cache!, StringComparer.OrdinalIgnoreCase)
            };

            var json = JsonSerializer.Serialize(doc, KernelJsonContext.Default.WeatherDiskCacheDocument);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _cacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist weather disk cache to {Path}", _cacheFilePath);
        }
    }
}
