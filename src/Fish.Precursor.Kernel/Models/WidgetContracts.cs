using System.Globalization;
using System.Text.Json.Serialization;

namespace Fish.Precursor.Kernel.Models;

[JsonConverter(typeof(JsonStringEnumConverter<PrecursorWidgetKind>))]
public enum PrecursorWidgetKind
{
    SystemPerf = 0,
    Weather = 1
}

[JsonConverter(typeof(JsonStringEnumConverter<LocationSource>))]
public enum LocationSource
{
    Manual = 0,
    WindowsGeolocation = 1,
    IpFallback = 2,
    Cached = 3
}

public enum LocationDetectionStatus
{
    Success = 0,
    PermissionDenied = 1,
    OfflineOrFailed = 2
}

public enum WeatherIconKind
{
    ClearDay = 0,
    ClearNight = 1,
    PartlyCloudy = 2,
    Cloudy = 3,
    Fog = 4,
    Drizzle = 5,
    Rain = 6,
    Snow = 7,
    Thunderstorm = 8
}

public readonly record struct SystemPerfSnapshot(
    ulong Sequence,
    DateTimeOffset TimestampUtc,
    double CpuTotalPercent,
    uint CpuFrequencyMhz,
    uint CpuLogicalCores,
    double MemoryUsedPercent,
    ulong MemoryUsedBytes,
    ulong MemoryTotalBytes,
    bool GpuAvailable,
    string GpuName,
    double GpuUtilizationPercent,
    ulong GpuVramUsedBytes,
    ulong GpuVramTotalBytes,
    bool HasCpuData,
    bool HasMemoryData,
    bool HasGpuUtilData,
    bool HasGpuVramData,
    ulong NetworkRxBytesPerSec = 0,
    ulong NetworkTxBytesPerSec = 0,
    ulong DiskReadBytesPerSec = 0,
    ulong DiskWriteBytesPerSec = 0,
    bool HasNetworkData = false,
    bool HasDiskData = false)
{
    public double MemoryUsedGiB => MemoryUsedBytes / 1073741824.0;
    public double MemoryTotalGiB => MemoryTotalBytes / 1073741824.0;
    public double GpuVramUsedGiB => GpuVramUsedBytes / 1073741824.0;
    public double GpuVramTotalGiB => GpuVramTotalBytes / 1073741824.0;
    public double GpuVramUsedPercent => GpuVramTotalBytes > 0
        ? Math.Clamp((GpuVramUsedBytes * 100.0) / GpuVramTotalBytes, 0.0, 100.0)
        : 0.0;
}

public sealed record GeoLocation(
    string Name,
    string? AdminRegion,
    string? Country,
    double Latitude,
    double Longitude,
    string? Timezone = null,
    LocationSource Source = LocationSource.Manual)
{
    public string DisplayName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(AdminRegion) || string.Equals(AdminRegion, Name, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(Country) ? Name : $"{Name}, {Country}";

            return $"{Name}, {AdminRegion}";
        }
    }

    public string CacheKey => string.Create(
        CultureInfo.InvariantCulture,
        $"{Math.Round(Latitude, 3):F3},{Math.Round(Longitude, 3):F3}");
}

public sealed record LocationDetectionResult(
    GeoLocation? Location,
    LocationDetectionStatus Status,
    string? ErrorMessage = null);

public sealed record DailyForecastItem(
    DateOnly Date,
    int WeatherCode,
    double TempMinC,
    double TempMaxC,
    int? PrecipitationProbabilityMax = null);

public sealed record HourlyForecastItem(
    DateTime Time,
    double TemperatureC,
    int WeatherCode,
    int PrecipitationProbability,
    bool IsDay);

public sealed record WeatherSnapshot(
    GeoLocation Location,
    double TemperatureC,
    double ApparentTemperatureC,
    int RelativeHumidityPercent,
    double WindSpeedKmh,
    int WeatherCode,
    bool IsDay,
    DateTimeOffset FetchedUtc,
    bool FromCache,
    IReadOnlyList<DailyForecastItem> DailyForecast,
    IReadOnlyList<HourlyForecastItem>? HourlyForecast = null,
    double? UvIndex = null,
    int? WindDirectionDegrees = null);

public static class WeatherCodeCatalog
{
    public static WeatherIconKind GetIconKind(int wmoCode, bool isDay) => wmoCode switch
    {
        0 => isDay ? WeatherIconKind.ClearDay : WeatherIconKind.ClearNight,
        1 or 2 => WeatherIconKind.PartlyCloudy,
        3 => WeatherIconKind.Cloudy,
        45 or 48 => WeatherIconKind.Fog,
        51 or 53 or 55 or 56 or 57 => WeatherIconKind.Drizzle,
        61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 => WeatherIconKind.Rain,
        71 or 73 or 75 or 77 or 85 or 86 => WeatherIconKind.Snow,
        95 or 96 or 99 => WeatherIconKind.Thunderstorm,
        _ => WeatherIconKind.Cloudy
    };

    public static string GetDescription(int wmoCode, CultureInfo? culture = null)
    {
        var lang = (culture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName;
        var isZh = string.Equals(lang, "zh", StringComparison.OrdinalIgnoreCase);

        return wmoCode switch
        {
            0 => isZh ? "晴" : "Clear",
            1 => isZh ? "大部晴朗" : "Mainly clear",
            2 => isZh ? "多云" : "Partly cloudy",
            3 => isZh ? "阴" : "Overcast",
            45 or 48 => isZh ? "雾" : "Fog",
            51 or 53 or 55 => isZh ? "毛毛雨" : "Drizzle",
            56 or 57 => isZh ? "冻毛毛雨" : "Freezing drizzle",
            61 => isZh ? "小雨" : "Light rain",
            63 => isZh ? "中雨" : "Moderate rain",
            65 => isZh ? "大雨" : "Heavy rain",
            66 or 67 => isZh ? "冻雨" : "Freezing rain",
            71 => isZh ? "小雪" : "Light snow",
            73 => isZh ? "中雪" : "Moderate snow",
            75 => isZh ? "大雪" : "Heavy snow",
            77 => isZh ? "霰" : "Snow grains",
            80 or 81 or 82 => isZh ? "阵雨" : "Rain showers",
            85 or 86 => isZh ? "阵雪" : "Snow showers",
            95 => isZh ? "雷阵雨" : "Thunderstorm",
            96 or 99 => isZh ? "强雷暴伴冰雹" : "Thunderstorm with hail",
            _ => isZh ? "多云" : "Cloudy"
        };
    }
}
