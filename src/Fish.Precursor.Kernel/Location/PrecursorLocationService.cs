using System.Globalization;
using System.Net.Http.Json;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Network;
using Fish.Precursor.Kernel.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Devices.Geolocation;

namespace Fish.Precursor.Kernel.Location;

public interface ILocationService
{
    Task<IReadOnlyList<GeoLocation>> SearchCitiesAsync(
        string query,
        string? language = null,
        int maxResults = 6,
        CancellationToken cancellationToken = default);

    Task<LocationDetectionResult> DetectCurrentLocationAsync(
        string? language = null,
        bool allowIpFallback = true,
        CancellationToken cancellationToken = default);
}

public sealed class PrecursorLocationService : ILocationService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<PrecursorLocationService> _logger;
    private readonly Func<CancellationToken, Task<(GeolocationAccessStatus Status, double Latitude, double Longitude)>>? _windowsGeoOverride;

    public PrecursorLocationService(
        IPrecursorHttpClientProvider httpClientProvider,
        ILogger<PrecursorLocationService>? logger = null)
        : this(httpClientProvider.Client, logger, windowsGeoOverride: null)
    {
    }

    internal PrecursorLocationService(
        HttpClient httpClient,
        ILogger<PrecursorLocationService>? logger = null,
        Func<CancellationToken, Task<(GeolocationAccessStatus Status, double Latitude, double Longitude)>>? windowsGeoOverride = null)
    {
        _httpClient = httpClient;
        _logger = logger ?? NullLogger<PrecursorLocationService>.Instance;
        _windowsGeoOverride = windowsGeoOverride;
    }

    public async Task<IReadOnlyList<GeoLocation>> SearchCitiesAsync(
        string query,
        string? language = null,
        int maxResults = 6,
        CancellationToken cancellationToken = default)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return [];

        var lang = NormalizeLanguageCode(language);
        var count = Math.Clamp(maxResults, 1, 15);
        var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(trimmed)}&count={count}&language={Uri.EscapeDataString(lang)}&format=json";

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var payload = await response.Content
                .ReadFromJsonAsync(KernelJsonContext.Default.OpenMeteoGeocodingResponse, cancellationToken)
                .ConfigureAwait(false);

            if (payload?.Results is not { Count: > 0 })
                return [];

            var list = new List<GeoLocation>(payload.Results.Count);
            foreach (var item in payload.Results)
            {
                if (string.IsNullOrWhiteSpace(item.Name))
                    continue;

                list.Add(new GeoLocation(
                    Name: item.Name.Trim(),
                    AdminRegion: item.Admin1?.Trim(),
                    Country: item.Country?.Trim(),
                    Latitude: item.Latitude,
                    Longitude: item.Longitude,
                    Timezone: item.Timezone?.Trim(),
                    Source: LocationSource.Manual));
            }

            return list;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "City search failed for query '{Query}'", trimmed);
            return [];
        }
    }

    public async Task<LocationDetectionResult> DetectCurrentLocationAsync(
        string? language = null,
        bool allowIpFallback = true,
        CancellationToken cancellationToken = default)
    {
        var permissionDenied = false;

        try
        {
            var (status, lat, lon) = _windowsGeoOverride is not null
                ? await _windowsGeoOverride(cancellationToken).ConfigureAwait(false)
                : await TryQueryWindowsGeolocatorAsync(cancellationToken).ConfigureAwait(false);

            if (status == GeolocationAccessStatus.Allowed && IsValidCoord(lat, lon))
            {
                var label = string.Equals(NormalizeLanguageCode(language), "zh", StringComparison.OrdinalIgnoreCase)
                    ? "当前位置"
                    : "Current Location";

                return new LocationDetectionResult(
                    new GeoLocation(
                        Name: label,
                        AdminRegion: null,
                        Country: null,
                        Latitude: Math.Round(lat, 4),
                        Longitude: Math.Round(lon, 4),
                        Timezone: null,
                        Source: LocationSource.WindowsGeolocation),
                    LocationDetectionStatus.Success);
            }

            if (status == GeolocationAccessStatus.Denied)
                permissionDenied = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            permissionDenied = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Windows Geolocator failed; considering IP fallback.");
        }

        if (allowIpFallback)
        {
            var ipLocation = await TryDetectByIpAsync(cancellationToken).ConfigureAwait(false);
            if (ipLocation is not null)
                return new LocationDetectionResult(ipLocation, LocationDetectionStatus.Success);
        }

        return permissionDenied
            ? new LocationDetectionResult(null, LocationDetectionStatus.PermissionDenied, "Windows location permission is disabled.")
            : new LocationDetectionResult(null, LocationDetectionStatus.OfflineOrFailed, "Unable to determine current location.");
    }

    private static async Task<(GeolocationAccessStatus Status, double Latitude, double Longitude)> TryQueryWindowsGeolocatorAsync(
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        var access = await Geolocator.RequestAccessAsync().AsTask(timeoutCts.Token).ConfigureAwait(false);
        if (access != GeolocationAccessStatus.Allowed)
            return (access, 0, 0);

        var geolocator = new Geolocator
        {
            DesiredAccuracyInMeters = 5000
        };
        var pos = await geolocator
            .GetGeopositionAsync(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(4))
            .AsTask(timeoutCts.Token)
            .ConfigureAwait(false);

        var coord = pos?.Coordinate?.Point?.Position;
        if (coord is null)
            return (GeolocationAccessStatus.Unspecified, 0, 0);

        return (GeolocationAccessStatus.Allowed, coord.Value.Latitude, coord.Value.Longitude);
    }

    private async Task<GeoLocation?> TryDetectByIpAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

            using var response = await _httpClient.GetAsync("https://ipwho.is/", timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var payload = await response.Content
                .ReadFromJsonAsync(KernelJsonContext.Default.IpWhoIsResponse, timeoutCts.Token)
                .ConfigureAwait(false);

            if (payload is not { Success: true } || !IsValidCoord(payload.Latitude, payload.Longitude))
                return null;

            var name = !string.IsNullOrWhiteSpace(payload.City)
                ? payload.City.Trim()
                : (!string.IsNullOrWhiteSpace(payload.Region) ? payload.Region.Trim() : payload.Country?.Trim() ?? "Local");

            return new GeoLocation(
                Name: name,
                AdminRegion: payload.Region?.Trim(),
                Country: payload.Country?.Trim(),
                Latitude: Math.Round(payload.Latitude, 4),
                Longitude: Math.Round(payload.Longitude, 4),
                Timezone: payload.Timezone?.Id?.Trim(),
                Source: LocationSource.IpFallback);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "IP geolocation fallback failed.");
            return null;
        }
    }

    private static bool IsValidCoord(double lat, double lon)
        => double.IsFinite(lat) && double.IsFinite(lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && (lat != 0 || lon != 0);

    private static string NormalizeLanguageCode(string? language)
    {
        var raw = string.IsNullOrWhiteSpace(language)
            ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            : language.Trim();

        if (raw.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return "zh";
        if (raw.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return "en";
        return raw.Length >= 2 ? raw[..2].ToLowerInvariant() : "en";
    }
}
