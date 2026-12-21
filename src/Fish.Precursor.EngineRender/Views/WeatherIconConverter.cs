using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Views;

internal sealed class WeatherIconGeometryConverter : IValueConverter
{
    private static readonly Geometry ClearDayGeom = Geometry.Parse(
        "M12,7 A5,5 0 1,0 12,17 A5,5 0 1,0 12,7 Z M12,2 V4.2 M12,19.8 V22 M4.2,12 H2 M22,12 H19.8 M5.6,5.6 L7.2,7.2 M16.8,16.8 L18.4,18.4 M18.4,5.6 L16.8,7.2 M7.2,16.8 L5.6,18.4");

    private static readonly Geometry ClearNightGeom = Geometry.Parse(
        "M19.5,14.5 A7.5,7.5 0 0,1 9.5,4.5 A8,8 0 1,0 19.5,14.5 Z");

    private static readonly Geometry PartlyCloudyGeom = Geometry.Parse(
        "M8.5,10 A3.5,3.5 0 1,1 12.8,7.1 M6.5,19 H17.5 A3.5,3.5 0 0,0 17.8,12 A5,5 0 0,0 8.2,10.8 A3.8,3.8 0 0,0 6.5,19 Z");

    private static readonly Geometry CloudyGeom = Geometry.Parse(
        "M6.5,18.5 H17.5 A4,4 0 0,0 17.8,10.5 A5.5,5.5 0 0,0 7.2,9.2 A4.2,4.2 0 0,0 6.5,18.5 Z");

    private static readonly Geometry FogGeom = Geometry.Parse(
        "M5,12 H19 M3.5,15.5 H20.5 M6,19 H18 M7,8.5 A4.5,4.5 0 0,1 16.5,8.5");

    private static readonly Geometry RainGeom = Geometry.Parse(
        "M6.5,14.5 H17.5 A3.5,3.5 0 0,0 17.8,7.5 A5,5 0 0,0 8,6.5 A3.8,3.8 0 0,0 6.5,14.5 Z M8.5,17.5 L7.5,21 M12.5,17.5 L11.5,21 M16.5,17.5 L15.5,21");

    private static readonly Geometry SnowGeom = Geometry.Parse(
        "M6.5,14 H17.5 A3.5,3.5 0 0,0 17.8,7 A5,5 0 0,0 8,6 A3.8,3.8 0 0,0 6.5,14 Z M8.5,18 A1,1 0 1,0 8.5,20 A1,1 0 1,0 8.5,18 Z M12.5,18.5 A1,1 0 1,0 12.5,20.5 A1,1 0 1,0 12.5,18.5 Z M16.5,18 A1,1 0 1,0 16.5,20 A1,1 0 1,0 16.5,18 Z");

    private static readonly Geometry ThunderGeom = Geometry.Parse(
        "M6.5,14 H17.5 A3.5,3.5 0 0,0 17.8,7 A5,5 0 0,0 8,6 A3.8,3.8 0 0,0 6.5,14 Z M13,14 L10,18.5 H12.8 L11.2,22 L15.5,17 H12.6 Z");

    static WeatherIconGeometryConverter()
    {
        ClearDayGeom.Freeze();
        ClearNightGeom.Freeze();
        PartlyCloudyGeom.Freeze();
        CloudyGeom.Freeze();
        FogGeom.Freeze();
        RainGeom.Freeze();
        SnowGeom.Freeze();
        ThunderGeom.Freeze();
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not WeatherIconKind kind)
            return CloudyGeom;

        return kind switch
        {
            WeatherIconKind.ClearDay => ClearDayGeom,
            WeatherIconKind.ClearNight => ClearNightGeom,
            WeatherIconKind.PartlyCloudy => PartlyCloudyGeom,
            WeatherIconKind.Fog => FogGeom,
            WeatherIconKind.Drizzle or WeatherIconKind.Rain => RainGeom,
            WeatherIconKind.Snow => SnowGeom,
            WeatherIconKind.Thunderstorm => ThunderGeom,
            _ => CloudyGeom
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal sealed class WeatherIconBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SunBrush = Freeze(Color.FromRgb(255, 196, 61));
    private static readonly SolidColorBrush MoonBrush = Freeze(Color.FromRgb(165, 180, 252));
    private static readonly SolidColorBrush CloudBrush = Freeze(Color.FromRgb(148, 197, 255));
    private static readonly SolidColorBrush RainBrush = Freeze(Color.FromRgb(79, 195, 247));
    private static readonly SolidColorBrush SnowBrush = Freeze(Color.FromRgb(186, 230, 253));
    private static readonly SolidColorBrush StormBrush = Freeze(Color.FromRgb(192, 132, 252));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not WeatherIconKind kind)
            return CloudBrush;

        return kind switch
        {
            WeatherIconKind.ClearDay => SunBrush,
            WeatherIconKind.ClearNight => MoonBrush,
            WeatherIconKind.PartlyCloudy => SunBrush,
            WeatherIconKind.Drizzle or WeatherIconKind.Rain => RainBrush,
            WeatherIconKind.Snow => SnowBrush,
            WeatherIconKind.Thunderstorm => StormBrush,
            _ => CloudBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
