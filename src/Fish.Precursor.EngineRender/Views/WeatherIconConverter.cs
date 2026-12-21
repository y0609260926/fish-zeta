using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Views;

/// <summary>
/// Rich translucent atmospheric sky gradient matching each WMO weather condition
/// so the Weather widget renders like an authentic Apple/Win11 weather card on top of Acrylic glass.
/// </summary>
internal sealed class WeatherSkyBackgroundConverter : IValueConverter
{
    private static readonly LinearGradientBrush ClearDaySky = CreateSky(
        Color.FromArgb(218, 20, 96, 184),
        Color.FromArgb(212, 42, 138, 224),
        Color.FromArgb(204, 86, 174, 240));

    private static readonly LinearGradientBrush ClearNightSky = CreateSky(
        Color.FromArgb(228, 13, 21, 46),
        Color.FromArgb(224, 24, 37, 74),
        Color.FromArgb(218, 43, 52, 98));

    private static readonly LinearGradientBrush PartlyCloudySky = CreateSky(
        Color.FromArgb(218, 34, 92, 158),
        Color.FromArgb(212, 62, 122, 182),
        Color.FromArgb(206, 98, 148, 194));

    private static readonly LinearGradientBrush CloudySky = CreateSky(
        Color.FromArgb(222, 52, 68, 88),
        Color.FromArgb(216, 74, 92, 114),
        Color.FromArgb(210, 96, 114, 136));

    private static readonly LinearGradientBrush FogSky = CreateSky(
        Color.FromArgb(222, 64, 78, 94),
        Color.FromArgb(216, 86, 101, 118),
        Color.FromArgb(210, 110, 124, 140));

    private static readonly LinearGradientBrush RainSky = CreateSky(
        Color.FromArgb(226, 26, 48, 72),
        Color.FromArgb(222, 39, 68, 98),
        Color.FromArgb(216, 54, 88, 118));

    private static readonly LinearGradientBrush SnowSky = CreateSky(
        Color.FromArgb(220, 56, 94, 134),
        Color.FromArgb(214, 84, 126, 166),
        Color.FromArgb(208, 118, 156, 190));

    private static readonly LinearGradientBrush StormSky = CreateSky(
        Color.FromArgb(230, 26, 24, 54),
        Color.FromArgb(226, 42, 38, 78),
        Color.FromArgb(220, 62, 54, 102));

    private static LinearGradientBrush CreateSky(Color top, Color mid, Color bottom)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0.0),
            EndPoint = new Point(0.85, 1.0)
        };
        g.GradientStops.Add(new GradientStop(top, 0.0));
        g.GradientStops.Add(new GradientStop(mid, 0.52));
        g.GradientStops.Add(new GradientStop(bottom, 1.0));
        g.Freeze();
        return g;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not WeatherIconKind kind)
            return PartlyCloudySky;

        return kind switch
        {
            WeatherIconKind.ClearDay => ClearDaySky,
            WeatherIconKind.ClearNight => ClearNightSky,
            WeatherIconKind.PartlyCloudy => PartlyCloudySky,
            WeatherIconKind.Cloudy => CloudySky,
            WeatherIconKind.Fog => FogSky,
            WeatherIconKind.Drizzle or WeatherIconKind.Rain => RainSky,
            WeatherIconKind.Snow => SnowSky,
            WeatherIconKind.Thunderstorm => StormSky,
            _ => PartlyCloudySky
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal sealed class WeatherAmbientBrushConverter : IValueConverter
{
    private static readonly RadialGradientBrush SunGlow = CreateGlow(Color.FromArgb(72, 255, 224, 130));
    private static readonly RadialGradientBrush MoonGlow = CreateGlow(Color.FromArgb(56, 129, 140, 248));
    private static readonly RadialGradientBrush SoftGlow = CreateGlow(Color.FromArgb(40, 255, 255, 255));
    private static readonly RadialGradientBrush StormGlow = CreateGlow(Color.FromArgb(56, 168, 85, 247));

    private static RadialGradientBrush CreateGlow(Color c)
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.84, 0.18),
            GradientOrigin = new Point(0.84, 0.18),
            RadiusX = 0.65,
            RadiusY = 0.65
        };
        g.GradientStops.Add(new GradientStop(c, 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
        g.Freeze();
        return g;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not WeatherIconKind kind)
            return SoftGlow;

        return kind switch
        {
            WeatherIconKind.ClearDay or WeatherIconKind.PartlyCloudy => SunGlow,
            WeatherIconKind.ClearNight => MoonGlow,
            WeatherIconKind.Thunderstorm => StormGlow,
            _ => SoftGlow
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

internal sealed class EmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
