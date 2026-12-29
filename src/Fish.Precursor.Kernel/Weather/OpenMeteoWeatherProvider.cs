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
            $"https://api.open-meteo.com/v1/forecast?latitude={location.Latitude:F4}&longitude={location.Longitude:F4}&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,weather_code,wind_speed_10m,wind_direction_10m,uv_index&hourly=temperature_2m,weather_code,precipitation_probability,is_day&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max&timezone=auto&forecast_days=5");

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
            var precips = payload.Daily.PrecipitationProbabilityMax;

            for (var i = 0; i < times.Count; i++)
            {
                if (!DateOnly.TryParse(times[i], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;

                var code = codes is not null && i < codes.Count ? codes[i] : payload.Current.WeatherCode;
                var minT = mins is not null && i < mins.Count ? mins[i] : payload.Current.Temperature2m;
                var maxT = maxs is not null && i < maxs.Count ? maxs[i] : payload.Current.Temperature2m;
                int? precip = precips is not null && i < precips.Count && precips[i].HasValue
                    ? Math.Clamp(precips[i]!.Value, 0, 100)
                    : null;
                dailyList.Add(new DailyForecastItem(date, code, minT, maxT, precip));
            }
        }

        var hourlyList = ParseUpcomingHourly(payload.Hourly, payload.Current);

        var resolvedLocation = string.IsNullOrWhiteSpace(payload.Timezone) || !string.IsNullOrWhiteSpace(location.Timezone)
            ? location
            : location with { Timezone = payload.Timezone };

        double? uvIndex = payload.Current.UvIndex.HasValue && double.IsFinite(payload.Current.UvIndex.Value)
            ? Math.Max(0.0, payload.Current.UvIndex.Value)
            : null;
        int? windDir = payload.Current.WindDirection10m.HasValue
            ? ((payload.Current.WindDirection10m.Value % 360) + 360) % 360
            : null;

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
            DailyForecast: dailyList,
            HourlyForecast: hourlyList,
            UvIndex: uvIndex,
            WindDirectionDegrees: windDir);
    }

    private static List<HourlyForecastItem> ParseUpcomingHourly(
        OpenMeteoHourlyBlock? hourly,
        OpenMeteoCurrentBlock current)
    {
        var result = new List<HourlyForecastItem>(8);
        if (hourly?.Time is not { Count: > 0 } times)
            return result;

        DateTime? anchorHour = null;
        if (!string.IsNullOrWhiteSpace(current.Time) &&
            DateTime.TryParse(current.Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedCurrent))
        {
            anchorHour = new DateTime(parsedCurrent.Year, parsedCurrent.Month, parsedCurrent.Day, parsedCurrent.Hour, 0, 0);
        }

        var temps = hourly.Temperature2m;
        var codes = hourly.WeatherCode;
        var precips = hourly.PrecipitationProbability;
        var isDays = hourly.IsDay;

        var startIndex = 0;
        if (anchorHour.HasValue)
        {
            var found = -1;
            for (var i = 0; i < times.Count; i++)
            {
                if (DateTime.TryParse(times[i], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) &&
                    dt >= anchorHour.Value)
                {
                    found = i;
                    break;
                }
            }

            if (found >= 0)
                startIndex = found;
        }

        for (var i = startIndex; i < times.Count && result.Count < 8; i++)
        {
            if (!DateTime.TryParse(times[i], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                continue;

            var temp = temps is not null && i < temps.Count ? temps[i] : current.Temperature2m;
            var code = codes is not null && i < codes.Count ? codes[i] : current.WeatherCode;
            var precip = precips is not null && i < precips.Count && precips[i].HasValue
                ? Math.Clamp(precips[i]!.Value, 0, 100)
                : 0;
            var isDay = isDays is not null && i < isDays.Count ? isDays[i] != 0 : current.IsDay != 0;

            result.Add(new HourlyForecastItem(dt, temp, code, precip, isDay));
        }

        return result;
    }
}
