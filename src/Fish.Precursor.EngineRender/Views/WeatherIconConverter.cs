using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Views;

/// <summary>
/// Translucent, desaturated atmospheric glass gradients matching WMO weather states.
/// Designed to blend softly over Windows 11 Acrylic blur with effortless white-ink legibility.
/// </summary>
internal sealed class WeatherSkyBackgroundConverter : IValueConverter
{
    private static readonly LinearGradientBrush ClearDaySky = CreateSky(
        Color.FromArgb(196, 26, 72, 128),
        Color.FromArgb(188, 42, 100, 162),
        Color.FromArgb(180, 68, 130, 186));

    private static readonly LinearGradientBrush ClearNightSky = CreateSky(
        Color.FromArgb(214, 13, 21, 38),
        Color.FromArgb(208, 22, 35, 62),
        Color.FromArgb(200, 34, 49, 82));

    private static readonly LinearGradientBrush PartlyCloudySky = CreateSky(
        Color.FromArgb(200, 32, 68, 106),
        Color.FromArgb(192, 50, 90, 130),
        Color.FromArgb(184, 76, 114, 152));

    private static readonly LinearGradientBrush CloudySky = CreateSky(
        Color.FromArgb(204, 42, 55, 72),
        Color.FromArgb(196, 58, 72, 90),
        Color.FromArgb(188, 76, 92, 110));

    private static readonly LinearGradientBrush FogSky = CreateSky(
        Color.FromArgb(204, 56, 68, 82),
        Color.FromArgb(196, 74, 88, 102),
        Color.FromArgb(188, 94, 108, 122));

    private static readonly LinearGradientBrush RainSky = CreateSky(
        Color.FromArgb(210, 22, 42, 62),
        Color.FromArgb(204, 33, 58, 84),
        Color.FromArgb(196, 46, 76, 106));

    private static readonly LinearGradientBrush SnowSky = CreateSky(
        Color.FromArgb(200, 46, 78, 112),
        Color.FromArgb(192, 68, 104, 140),
        Color.FromArgb(184, 96, 132, 166));

    private static readonly LinearGradientBrush StormSky = CreateSky(
        Color.FromArgb(216, 23, 24, 46),
        Color.FromArgb(210, 35, 36, 68),
        Color.FromArgb(202, 52, 50, 90));

    private static LinearGradientBrush CreateSky(Color top, Color mid, Color bottom)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        g.GradientStops.Add(new GradientStop(top, 0.0));
        g.GradientStops.Add(new GradientStop(mid, 0.54));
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
    private static readonly RadialGradientBrush SunGlow = CreateGlow(Color.FromArgb(42, 255, 230, 158));
    private static readonly RadialGradientBrush MoonGlow = CreateGlow(Color.FromArgb(34, 148, 163, 255));
    private static readonly RadialGradientBrush SoftGlow = CreateGlow(Color.FromArgb(24, 255, 255, 255));
    private static readonly RadialGradientBrush StormGlow = CreateGlow(Color.FromArgb(34, 167, 139, 250));

    private static RadialGradientBrush CreateGlow(Color c)
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.82, 0.20),
            GradientOrigin = new Point(0.82, 0.20),
            RadiusX = 0.62,
            RadiusY = 0.62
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
