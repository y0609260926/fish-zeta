using System.Text.Json.Serialization;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.Kernel.Serialization;

internal sealed class OpenMeteoGeocodingResponse
{
    [JsonPropertyName("results")]
    public List<OpenMeteoGeocodingItem>? Results { get; set; }
}

internal sealed class OpenMeteoGeocodingItem
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("admin1")]
    public string? Admin1 { get; set; }

    [JsonPropertyName("country")]
    public string? Country { get; set; }

    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }

    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }
}

internal sealed class OpenMeteoForecastResponse
{
    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }

    [JsonPropertyName("current")]
    public OpenMeteoCurrentBlock? Current { get; set; }

    [JsonPropertyName("hourly")]
    public OpenMeteoHourlyBlock? Hourly { get; set; }

    [JsonPropertyName("daily")]
    public OpenMeteoDailyBlock? Daily { get; set; }
}

internal sealed class OpenMeteoCurrentBlock
{
    [JsonPropertyName("time")]
    public string? Time { get; set; }

    [JsonPropertyName("temperature_2m")]
    public double Temperature2m { get; set; }

    [JsonPropertyName("apparent_temperature")]
    public double ApparentTemperature { get; set; }

    [JsonPropertyName("relative_humidity_2m")]
    public int RelativeHumidity2m { get; set; }

    [JsonPropertyName("wind_speed_10m")]
    public double WindSpeed10m { get; set; }

    [JsonPropertyName("wind_direction_10m")]
    public int? WindDirection10m { get; set; }

    [JsonPropertyName("uv_index")]
    public double? UvIndex { get; set; }

    [JsonPropertyName("weather_code")]
    public int WeatherCode { get; set; }

    [JsonPropertyName("is_day")]
    public int IsDay { get; set; }
}

internal sealed class OpenMeteoHourlyBlock
{
    [JsonPropertyName("time")]
    public List<string>? Time { get; set; }

    [JsonPropertyName("temperature_2m")]
    public List<double>? Temperature2m { get; set; }

    [JsonPropertyName("weather_code")]
    public List<int>? WeatherCode { get; set; }

    [JsonPropertyName("precipitation_probability")]
    public List<int?>? PrecipitationProbability { get; set; }

    [JsonPropertyName("is_day")]
    public List<int>? IsDay { get; set; }
}

internal sealed class OpenMeteoDailyBlock
{
    [JsonPropertyName("time")]
    public List<string>? Time { get; set; }

    [JsonPropertyName("weather_code")]
    public List<int>? WeatherCode { get; set; }

    [JsonPropertyName("temperature_2m_min")]
    public List<double>? Temperature2mMin { get; set; }

    [JsonPropertyName("temperature_2m_max")]
    public List<double>? Temperature2mMax { get; set; }

    [JsonPropertyName("precipitation_probability_max")]
    public List<int?>? PrecipitationProbabilityMax { get; set; }
}

internal sealed class IpWhoIsResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("city")]
    public string? City { get; set; }

    [JsonPropertyName("region")]
    public string? Region { get; set; }

    [JsonPropertyName("country")]
    public string? Country { get; set; }

    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }

    [JsonPropertyName("timezone")]
    public IpWhoIsTimezone? Timezone { get; set; }
}

internal sealed class IpWhoIsTimezone
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

internal sealed class WeatherDiskCacheDocument
{
    public int Version { get; set; } = 1;
    public Dictionary<string, WeatherSnapshot> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OpenMeteoGeocodingResponse))]
[JsonSerializable(typeof(OpenMeteoForecastResponse))]
[JsonSerializable(typeof(IpWhoIsResponse))]
[JsonSerializable(typeof(WeatherDiskCacheDocument))]
[JsonSerializable(typeof(WeatherSnapshot))]
[JsonSerializable(typeof(DailyForecastItem))]
[JsonSerializable(typeof(HourlyForecastItem))]
[JsonSerializable(typeof(GeoLocation))]
internal sealed partial class KernelJsonContext : JsonSerializerContext
{
}
