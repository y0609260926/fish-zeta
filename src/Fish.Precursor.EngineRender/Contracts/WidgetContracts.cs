using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<WidgetCornerStyle>))]
public enum WidgetCornerStyle
{
    Round = 0,
    RoundSmall = 1,
    Sharp = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<WidgetSizePreset>))]
public enum WidgetSizePreset
{
    Compact = 0,
    Standard = 1,
    Expanded = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<WeatherTemperatureUnit>))]
public enum WeatherTemperatureUnit
{
    Celsius = 0,
    Fahrenheit = 1
}

[JsonConverter(typeof(JsonStringEnumConverter<WeatherBackdropMode>))]
public enum WeatherBackdropMode
{
    Atmospheric = 0,
    FluentNeutral = 1
}

public readonly record struct WidgetRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public readonly record struct WidgetDisplayMetrics(
    double DpiScaleX,
    double DpiScaleY,
    double WorkAreaWidthDips,
    double WorkAreaHeightDips)
{
    public static readonly WidgetDisplayMetrics Default = new(1.0, 1.0, 1920.0, 1040.0);

    public double MaxDpiScale => Math.Max(DpiScaleX > 0.1 ? DpiScaleX : 1.0, DpiScaleY > 0.1 ? DpiScaleY : 1.0);
}

public sealed class WidgetInstanceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public PrecursorWidgetKind Kind { get; set; } = PrecursorWidgetKind.SystemPerf;
    public string Title { get; set; } = string.Empty;
    public int PageIndex { get; set; }

    public double X { get; set; } = 120;
    public double Y { get; set; } = 120;
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 238;

    public double Opacity { get; set; } = 0.82;
    public bool EnableBlur { get; set; } = true;
    public bool IsLocked { get; set; }
    public WidgetCornerStyle CornerStyle { get; set; } = WidgetCornerStyle.Round;
    public WidgetSizePreset SizePreset { get; set; } = WidgetSizePreset.Standard;

    /// <summary>
    /// Content element scale factor. Values &lt;= 0 mean automatic high-resolution display adaptation;
    /// explicit values are clamped to [0.75, 1.50].
    /// </summary>
    public double ElementScale { get; set; }

    // SystemPerf options
    public int SamplingIntervalMs { get; set; } = 1000;
    public bool ShowMemoryTrend { get; set; } = true;
    public bool ShowIoMetrics { get; set; } = true;

    // Weather options
    public string? WeatherCityName { get; set; }
    public string? WeatherAdminRegion { get; set; }
    public string? WeatherCountry { get; set; }
    public string? WeatherTimezone { get; set; }
    public double? WeatherLatitude { get; set; }
    public double? WeatherLongitude { get; set; }
    public bool WeatherAutoDetect { get; set; } = true;
    public int WeatherRefreshMinutes { get; set; } = 30;
    public WeatherTemperatureUnit WeatherTempUnit { get; set; } = WeatherTemperatureUnit.Celsius;
    public WeatherBackdropMode WeatherBackdropMode { get; set; } = WeatherBackdropMode.Atmospheric;

    public GeoLocation? TryGetSavedLocation()
    {
        if (WeatherLatitude is null || WeatherLongitude is null || string.IsNullOrWhiteSpace(WeatherCityName))
            return null;

        return new GeoLocation(
            Name: WeatherCityName.Trim(),
            AdminRegion: WeatherAdminRegion?.Trim(),
            Country: WeatherCountry?.Trim(),
            Latitude: WeatherLatitude.Value,
            Longitude: WeatherLongitude.Value,
            Timezone: WeatherTimezone?.Trim(),
            Source: LocationSource.Manual);
    }

    public void SetSavedLocation(GeoLocation location)
    {
        WeatherCityName = location.Name;
        WeatherAdminRegion = location.AdminRegion;
        WeatherCountry = location.Country;
        WeatherTimezone = location.Timezone;
        WeatherLatitude = location.Latitude;
        WeatherLongitude = location.Longitude;
    }

    public static WidgetInstanceConfig CreateDefault(PrecursorWidgetKind kind, int pageIndex, double x, double y, bool isZh)
    {
        return kind switch
        {
            PrecursorWidgetKind.Weather => new WidgetInstanceConfig
            {
                Kind = PrecursorWidgetKind.Weather,
                Title = isZh ? "天气" : "Weather",
                PageIndex = pageIndex,
                X = x,
                Y = y,
                Width = 344,
                Height = 276,
                Opacity = 0.84,
                EnableBlur = true,
                CornerStyle = WidgetCornerStyle.Round,
                SizePreset = WidgetSizePreset.Standard,
                ElementScale = 0.0,
                WeatherAutoDetect = true,
                WeatherRefreshMinutes = 30,
                WeatherTempUnit = WeatherTemperatureUnit.Celsius,
                WeatherBackdropMode = WeatherBackdropMode.Atmospheric
            },
            _ => new WidgetInstanceConfig
            {
                Kind = PrecursorWidgetKind.SystemPerf,
                Title = isZh ? "系统性能" : "System Performance",
                PageIndex = pageIndex,
                X = x,
                Y = y,
                Width = 360,
                Height = 252,
                Opacity = 0.82,
                EnableBlur = true,
                CornerStyle = WidgetCornerStyle.Round,
                SizePreset = WidgetSizePreset.Standard,
                SamplingIntervalMs = 1000,
                ShowMemoryTrend = true,
                ShowIoMetrics = true
            }
        };
    }
}

public interface IWidgetHostContext
{
    bool IsLightTheme { get; }
    bool IsChineseUi { get; }
    int ActivePageIndex { get; }
    bool AreWidgetsVisible { get; }
    Color? SystemAccentColor => null;

    void AttachToDesktopLayer(Window window);
    void SendToDesktopLayer(Window window);
    void ApplyBackdrop(Window window, bool enableBlur) => ApplyBackdrop(window, enableBlur, WidgetCornerStyle.Round);
    void ApplyBackdrop(Window window, bool enableBlur, WidgetCornerStyle cornerStyle) => ApplyBackdrop(window, enableBlur);
    void ApplyDragBackdrop(Window window, bool enableBlur, bool isDragging);
    bool TryGetPhysicalCursorPos(out double x, out double y);
    WidgetRect SnapMove(string widgetId, WidgetRect moving);
    WidgetRect SnapResize(string widgetId, WidgetRect resized, double minWidth, double minHeight);
    WidgetRect ClampToVisibleMonitors(WidgetRect box);
    WidgetDisplayMetrics GetDisplayMetricsForRect(WidgetRect rect) => WidgetDisplayMetrics.Default;
    bool IsFullScreenPaused();
    void NotifyConfigChanged();
    void RequestRemoveWidget(string widgetId);
}
