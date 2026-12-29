using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Views;

/// <summary>
/// Translucent, desaturated atmospheric glass gradients matching WMO weather states.
/// Designed to blend softly over Windows 11 Acrylic blur with crisp white-ink legibility.
/// Overall translucency is modulated by the widget's Opacity setting via the backdrop layer.
/// </summary>
internal sealed class WeatherSkyBackgroundConverter : IValueConverter
{
    private static readonly LinearGradientBrush ClearDaySky = CreateSky(
        Color.FromRgb(26, 72, 128),
        Color.FromRgb(42, 100, 162),
        Color.FromRgb(68, 130, 186));

    private static readonly LinearGradientBrush ClearNightSky = CreateSky(
        Color.FromRgb(13, 21, 38),
        Color.FromRgb(22, 35, 62),
        Color.FromRgb(34, 49, 82));

    private static readonly LinearGradientBrush PartlyCloudySky = CreateSky(
        Color.FromRgb(32, 68, 106),
        Color.FromRgb(50, 90, 130),
        Color.FromRgb(76, 114, 152));

    private static readonly LinearGradientBrush CloudySky = CreateSky(
        Color.FromRgb(42, 55, 72),
        Color.FromRgb(58, 72, 90),
        Color.FromRgb(76, 92, 110));

    private static readonly LinearGradientBrush FogSky = CreateSky(
        Color.FromRgb(56, 68, 82),
        Color.FromRgb(74, 88, 102),
        Color.FromRgb(94, 108, 122));

    private static readonly LinearGradientBrush RainSky = CreateSky(
        Color.FromRgb(22, 42, 62),
        Color.FromRgb(33, 58, 84),
        Color.FromRgb(46, 76, 106));

    private static readonly LinearGradientBrush SnowSky = CreateSky(
        Color.FromRgb(46, 78, 112),
        Color.FromRgb(68, 104, 140),
        Color.FromRgb(96, 132, 166));

    private static readonly LinearGradientBrush StormSky = CreateSky(
        Color.FromRgb(23, 24, 46),
        Color.FromRgb(35, 36, 68),
        Color.FromRgb(52, 50, 90));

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
    private static readonly RadialGradientBrush SunGlow = CreateGlow(Color.FromArgb(46, 255, 224, 138));
    private static readonly RadialGradientBrush MoonGlow = CreateGlow(Color.FromArgb(36, 148, 163, 255));
    private static readonly RadialGradientBrush SoftGlow = CreateGlow(Color.FromArgb(24, 180, 210, 245));
    private static readonly RadialGradientBrush StormGlow = CreateGlow(Color.FromArgb(36, 167, 139, 250));

    private static RadialGradientBrush CreateGlow(Color c)
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.50, 0.22),
            GradientOrigin = new Point(0.50, 0.22),
            RadiusX = 0.58,
            RadiusY = 0.52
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
