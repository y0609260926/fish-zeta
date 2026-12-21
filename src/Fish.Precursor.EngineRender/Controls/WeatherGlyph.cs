using System.Windows;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Layered Fluent / Apple-style weather artwork rendered directly via DrawingContext.
/// Uses smooth cubic Bezier clouds with top-to-bottom lighting, soft drop shadows,
/// glowing radial sun/moon, and teardrop rain geometry.
/// </summary>
public sealed class WeatherGlyph : FrameworkElement
{
    public static readonly DependencyProperty IconKindProperty = DependencyProperty.Register(
        nameof(IconKind),
        typeof(WeatherIconKind),
        typeof(WeatherGlyph),
        new FrameworkPropertyMetadata(WeatherIconKind.PartlyCloudy, FrameworkPropertyMetadataOptions.AffectsRender));

    public WeatherIconKind IconKind
    {
        get => (WeatherIconKind)GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    private static readonly RadialGradientBrush SunOuterGlow = CreateRadial(
        Color.FromArgb(135, 254, 215, 102),
        Color.FromArgb(0, 251, 191, 36),
        new Point(0.5, 0.5),
        0.52);

    private static readonly RadialGradientBrush SunCoreBrush = CreateRadial3(
        Color.FromRgb(255, 248, 196),
        Color.FromRgb(253, 204, 65),
        Color.FromRgb(245, 142, 11),
        new Point(0.36, 0.30));

    private static readonly RadialGradientBrush MoonGlow = CreateRadial(
        Color.FromArgb(95, 165, 180, 252),
        Color.FromArgb(0, 129, 140, 248),
        new Point(0.5, 0.5),
        0.52);

    private static readonly LinearGradientBrush MoonBodyBrush = CreateLinear(
        Color.FromRgb(245, 247, 255),
        Color.FromRgb(180, 196, 255));

    private static readonly LinearGradientBrush CloudBrightBrush = CreateLinear(
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(219, 232, 246));

    private static readonly LinearGradientBrush CloudSoftBackBrush = CreateLinear(
        Color.FromArgb(220, 232, 242, 252),
        Color.FromArgb(200, 178, 198, 222));

    private static readonly LinearGradientBrush CloudStormBrush = CreateLinear(
        Color.FromRgb(226, 235, 245),
        Color.FromRgb(156, 174, 196));

    private static readonly SolidColorBrush CloudShadowBrush = Freeze(Color.FromArgb(46, 10, 20, 40));

    private static readonly LinearGradientBrush RainDropBrush = CreateLinear(
        Color.FromRgb(186, 230, 253),
        Color.FromRgb(56, 189, 248));

    private static readonly SolidColorBrush SnowOrbBrush = Freeze(Color.FromArgb(240, 240, 249, 255));
    private static readonly SolidColorBrush StarBrush = Freeze(Color.FromArgb(230, 254, 249, 195));

    private static readonly LinearGradientBrush BoltBrush = CreateLinear(
        Color.FromRgb(254, 240, 138),
        Color.FromRgb(245, 158, 11));

    private static readonly SolidColorBrush BoltGlowBrush = Freeze(Color.FromArgb(75, 251, 191, 36));
    private static readonly SolidColorBrush FogBarBrush = Freeze(Color.FromArgb(190, 226, 236, 248));

    // Smooth sculpted cloud silhouette normalized to a 100x60 viewbox
    private static readonly Geometry NormalizedCloudGeom = BuildNormalizedCloudGeometry();

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush CreateRadial(Color inner, Color outer, Point origin, double radius)
    {
        var g = new RadialGradientBrush(inner, outer)
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = origin,
            RadiusX = radius,
            RadiusY = radius
        };
        g.Freeze();
        return g;
    }

    private static RadialGradientBrush CreateRadial3(Color c0, Color c1, Color c2, Point origin)
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = origin,
            RadiusX = 0.62,
            RadiusY = 0.62
        };
        g.GradientStops.Add(new GradientStop(c0, 0.0));
        g.GradientStops.Add(new GradientStop(c1, 0.55));
        g.GradientStops.Add(new GradientStop(c2, 1.0));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush CreateLinear(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0.3, 0), new Point(0.7, 1));
        g.Freeze();
        return g;
    }

    private static Geometry BuildNormalizedCloudGeometry()
    {
        var geom = Geometry.Parse(
            "M 24,54 L 76,54 " +
            "C 87,54 95,46 95,36.5 " +
            "C 95,27.8 88.2,20.8 79.4,19.8 " +
            "C 77.2,8.5 67.4,1 55.5,1 " +
            "C 44.2,1 34.8,8.4 31.8,18.8 " +
            "C 29.8,18.1 27.6,17.8 25.4,17.8 " +
            "C 14.2,17.8 5,26.2 5,36.8 " +
            "C 5,46.4 13.4,54 24,54 Z");
        geom.Freeze();
        return geom;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var s = Math.Min(ActualWidth, ActualHeight);
        if (s <= 4)
            return;

        var ox = (ActualWidth - s) * 0.5;
        var oy = (ActualHeight - s) * 0.5;

        dc.PushTransform(new TranslateTransform(ox, oy));
        try
        {
            switch (IconKind)
            {
                case WeatherIconKind.ClearDay:
                    DrawSun(dc, new Point(s * 0.5, s * 0.5), s * 0.28);
                    break;

                case WeatherIconKind.ClearNight:
                    DrawMoon(dc, s);
                    break;

                case WeatherIconKind.PartlyCloudy:
                    DrawSun(dc, new Point(s * 0.62, s * 0.34), s * 0.21);
                    DrawCloud(dc, s * 0.08, s * 0.34, s * 0.80, CloudBrightBrush, withShadow: true);
                    break;

                case WeatherIconKind.Cloudy:
                    DrawCloud(dc, s * 0.24, s * 0.22, s * 0.68, CloudSoftBackBrush, withShadow: false);
                    DrawCloud(dc, s * 0.06, s * 0.34, s * 0.82, CloudBrightBrush, withShadow: true);
                    break;

                case WeatherIconKind.Fog:
                    DrawCloud(dc, s * 0.10, s * 0.18, s * 0.80, CloudBrightBrush, withShadow: true);
                    DrawFogBars(dc, s);
                    break;

                case WeatherIconKind.Drizzle:
                case WeatherIconKind.Rain:
                    DrawCloud(dc, s * 0.10, s * 0.14, s * 0.80, CloudStormBrush, withShadow: true);
                    DrawRainDrops(dc, s, heavy: IconKind == WeatherIconKind.Rain);
                    break;

                case WeatherIconKind.Snow:
                    DrawCloud(dc, s * 0.10, s * 0.14, s * 0.80, CloudBrightBrush, withShadow: true);
                    DrawSnowFlakes(dc, s);
                    break;

                case WeatherIconKind.Thunderstorm:
                    DrawCloud(dc, s * 0.10, s * 0.13, s * 0.80, CloudStormBrush, withShadow: true);
                    DrawLightning(dc, s);
                    break;
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawSun(DrawingContext dc, Point center, double radius)
    {
        dc.DrawEllipse(SunOuterGlow, null, center, radius * 1.85, radius * 1.85);
        dc.DrawEllipse(SunCoreBrush, null, center, radius, radius);
    }

    private static void DrawMoon(DrawingContext dc, double s)
    {
        var center = new Point(s * 0.48, s * 0.52);
        var r = s * 0.29;

        dc.DrawEllipse(MoonGlow, null, center, r * 1.75, r * 1.75);

        var outer = new EllipseGeometry(center, r, r);
        var cutout = new EllipseGeometry(new Point(center.X + r * 0.48, center.Y - r * 0.34), r * 0.86, r * 0.86);
        var crescent = new CombinedGeometry(GeometryCombineMode.Exclude, outer, cutout);
        crescent.Freeze();
        dc.DrawGeometry(MoonBodyBrush, null, crescent);

        // Two subtle crisp star sparkles
        DrawSparkle(dc, new Point(s * 0.74, s * 0.28), s * 0.065);
        DrawSparkle(dc, new Point(s * 0.81, s * 0.45), s * 0.042);
    }

    private static void DrawSparkle(DrawingContext dc, Point c, double r)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            var inner = r * 0.28;
            ctx.BeginFigure(new Point(c.X, c.Y - r), true, true);
            ctx.LineTo(new Point(c.X + inner, c.Y - inner), false, false);
            ctx.LineTo(new Point(c.X + r, c.Y), false, false);
            ctx.LineTo(new Point(c.X + inner, c.Y + inner), false, false);
            ctx.LineTo(new Point(c.X, c.Y + r), false, false);
            ctx.LineTo(new Point(c.X - inner, c.Y + inner), false, false);
            ctx.LineTo(new Point(c.X - r, c.Y), false, false);
            ctx.LineTo(new Point(c.X - inner, c.Y - inner), false, false);
        }
        g.Freeze();
        dc.DrawGeometry(StarBrush, null, g);
    }

    private static void DrawCloud(DrawingContext dc, double x, double y, double width, Brush fill, bool withShadow)
    {
        var scale = width / 100.0;
        if (withShadow)
        {
            var shadowTransform = new TransformGroup();
            shadowTransform.Children.Add(new ScaleTransform(scale, scale));
            shadowTransform.Children.Add(new TranslateTransform(x, y + width * 0.05));
            shadowTransform.Freeze();
            dc.PushTransform(shadowTransform);
            dc.DrawGeometry(CloudShadowBrush, null, NormalizedCloudGeom);
            dc.Pop();
        }

        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(scale, scale));
        transform.Children.Add(new TranslateTransform(x, y));
        transform.Freeze();
        dc.PushTransform(transform);
        dc.DrawGeometry(fill, null, NormalizedCloudGeom);
        dc.Pop();
    }

    private static void DrawRainDrops(DrawingContext dc, double s, bool heavy)
    {
        var drops = heavy
            ? new[] { (0.31, 0.72), (0.50, 0.77), (0.69, 0.72) }
            : new[] { (0.39, 0.74), (0.61, 0.74) };

        var r = s * 0.052;
        foreach (var (rx, ry) in drops)
        {
            var tipX = s * rx + r * 0.4;
            var tipY = s * ry - r * 1.3;
            var bulbX = s * rx;
            var bulbY = s * ry + r * 0.5;

            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(tipX, tipY), true, true);
                ctx.QuadraticBezierTo(new Point(bulbX + r * 1.15, bulbY - r * 0.1), new Point(bulbX, bulbY + r), false, false);
                ctx.QuadraticBezierTo(new Point(bulbX - r * 1.15, bulbY - r * 0.1), new Point(tipX, tipY), false, false);
            }
            g.Freeze();
            dc.DrawGeometry(RainDropBrush, null, g);
        }
    }

    private static void DrawSnowFlakes(DrawingContext dc, double s)
    {
        var r = Math.Max(1.6, s * 0.046);
        dc.DrawEllipse(SnowOrbBrush, null, new Point(s * 0.32, s * 0.75), r, r);
        dc.DrawEllipse(SnowOrbBrush, null, new Point(s * 0.50, s * 0.82), r * 1.1, r * 1.1);
        dc.DrawEllipse(SnowOrbBrush, null, new Point(s * 0.68, s * 0.75), r, r);
    }

    private static void DrawFogBars(DrawingContext dc, double s)
    {
        var h = Math.Max(2.0, s * 0.06);
        dc.DrawRoundedRectangle(FogBarBrush, null, new Rect(s * 0.18, s * 0.70, s * 0.64, h), h * 0.5, h * 0.5);
        dc.DrawRoundedRectangle(FogBarBrush, null, new Rect(s * 0.27, s * 0.82, s * 0.46, h), h * 0.5, h * 0.5);
    }

    private static void DrawLightning(DrawingContext dc, double s)
    {
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(s * 0.54, s * 0.55), true, true);
            ctx.LineTo(new Point(s * 0.40, s * 0.75), false, false);
            ctx.LineTo(new Point(s * 0.49, s * 0.75), false, false);
            ctx.LineTo(new Point(s * 0.44, s * 0.93), false, false);
            ctx.LineTo(new Point(s * 0.62, s * 0.70), false, false);
            ctx.LineTo(new Point(s * 0.52, s * 0.70), false, false);
        }
        geom.Freeze();

        var glowPen = new Pen(BoltGlowBrush, Math.Max(2.0, s * 0.06)) { LineJoin = PenLineJoin.Round };
        glowPen.Freeze();
        dc.DrawGeometry(null, glowPen, geom);
        dc.DrawGeometry(BoltBrush, null, geom);
    }
}
