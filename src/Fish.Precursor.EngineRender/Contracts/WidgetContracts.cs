using System.Windows;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Contracts;

public readonly record struct WidgetRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public sealed class WidgetInstanceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public PrecursorWidgetKind Kind { get; set; } = PrecursorWidgetKind.SystemPerf;
    public string Title { get; set; } = string.Empty;
    public int PageIndex { get; set; }

    public double X { get; set; } = 120;
    public double Y { get; set; } = 120;
    public double Width { get; set; } = 320;
    public double Height { get; set; } = 210;

    public double Opacity { get; set; } = 0.80;
    public bool EnableBlur { get; set; } = true;
    public bool IsLocked { get; set; }

    // SystemPerf options
    public int SamplingIntervalMs { get; set; } = 1000;

    // Weather options
    public string? WeatherCityName { get; set; }
    public string? WeatherAdminRegion { get; set; }
    public string? WeatherCountry { get; set; }
    public string? WeatherTimezone { get; set; }
    public double? WeatherLatitude { get; set; }
    public double? WeatherLongitude { get; set; }
    public bool WeatherAutoDetect { get; set; } = true;
    public int WeatherRefreshMinutes { get; set; } = 20;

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
                Width = 324,
                Height = 256,
                Opacity = 0.84,
                EnableBlur = true,
                WeatherAutoDetect = true,
                WeatherRefreshMinutes = 20
            },
            _ => new WidgetInstanceConfig
            {
                Kind = PrecursorWidgetKind.SystemPerf,
                Title = isZh ? "系统性能" : "System Performance",
                PageIndex = pageIndex,
                X = x,
                Y = y,
                Width = 348,
                Height = 246,
                Opacity = 0.82,
                EnableBlur = true,
                SamplingIntervalMs = 1000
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

    void AttachToDesktopLayer(Window window);
    void SendToDesktopLayer(Window window);
    void ApplyBackdrop(Window window, bool enableBlur);
    void ApplyDragBackdrop(Window window, bool enableBlur, bool isDragging);
    bool TryGetPhysicalCursorPos(out double x, out double y);
    WidgetRect SnapMove(string widgetId, WidgetRect moving);
    WidgetRect SnapResize(string widgetId, WidgetRect resized, double minWidth, double minHeight);
    WidgetRect ClampToVisibleMonitors(WidgetRect box);
    bool IsFullScreenPaused();
    void NotifyConfigChanged();
    void RequestRemoveWidget(string widgetId);
}
