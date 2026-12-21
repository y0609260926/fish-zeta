using System.Globalization;
using System.Net.Http.Json;
using Fish.Precursor.Kernel.Models;
using Fish.Precursor.Kernel.Network;
using Fish.Precursor.Kernel.Serialization;

namespace Fish.Precursor.Kernel.Weather;

public interface IWeatherProvider
{
    string ProviderId { get; }
    Task<WeatherSnapshot> FetchAsync(GeoLocation location, CancellationToken cancellationToken = default);
}

public sealed class OpenMeteoWeatherProvider : IWeatherProvider
{
    private readonly HttpClient _httpClient;

    public string ProviderId => "open-meteo";

    public OpenMeteoWeatherProvider(IPrecursorHttpClientProvider httpClientProvider)
        : this(httpClientProvider.Client)
    {
    }

    internal OpenMeteoWeatherProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<WeatherSnapshot> FetchAsync(GeoLocation location, CancellationToken cancellationToken = default)
    {
        var url = string.Create(
            CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={location.Latitude:F4}&longitude={location.Longitude:F4}&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,weather_code,wind_speed_10m&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=4");

        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content
            .ReadFromJsonAsync(KernelJsonContext.Default.OpenMeteoForecastResponse, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Weather provider returned empty payload.");

        if (payload.Current is null)
            throw new InvalidOperationException("Weather payload missing 'current' block.");

        var dailyList = new List<DailyForecastItem>();
        if (payload.Daily?.Time is { Count: > 0 } times)
        {
            var codes = payload.Daily.WeatherCode;
            var mins = payload.Daily.Temperature2mMin;
            var maxs = payload.Daily.Temperature2mMax;

            for (var i = 0; i < times.Count; i++)
            {
                if (!DateOnly.TryParse(times[i], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;

                var code = codes is not null && i < codes.Count ? codes[i] : payload.Current.WeatherCode;
                var minT = mins is not null && i < mins.Count ? mins[i] : payload.Current.Temperature2m;
                var maxT = maxs is not null && i < maxs.Count ? maxs[i] : payload.Current.Temperature2m;
                dailyList.Add(new DailyForecastItem(date, code, minT, maxT));
            }
        }

        var resolvedLocation = string.IsNullOrWhiteSpace(payload.Timezone) || !string.IsNullOrWhiteSpace(location.Timezone)
            ? location
            : location with { Timezone = payload.Timezone };

        return new WeatherSnapshot(
            Location: resolvedLocation,
            TemperatureC: payload.Current.Temperature2m,
            ApparentTemperatureC: payload.Current.ApparentTemperature,
            RelativeHumidityPercent: Math.Clamp(payload.Current.RelativeHumidity2m, 0, 100),
            WindSpeedKmh: Math.Max(0, payload.Current.WindSpeed10m),
            WeatherCode: payload.Current.WeatherCode,
            IsDay: payload.Current.IsDay != 0,
            FetchedUtc: DateTimeOffset.UtcNow,
            FromCache: false,
            DailyForecast: dailyList);
    }
}
