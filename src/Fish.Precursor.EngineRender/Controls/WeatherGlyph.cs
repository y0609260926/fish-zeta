using System.Windows;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Minimalist, layered Fluent weather iconography rendered via DrawingContext.
/// Supports both atmospheric dark surfaces and light Fluent neutral glass.
/// </summary>
public sealed class WeatherGlyph : FrameworkElement
{
    public static readonly DependencyProperty IconKindProperty = DependencyProperty.Register(
        nameof(IconKind),
        typeof(WeatherIconKind),
        typeof(WeatherGlyph),
        new FrameworkPropertyMetadata(WeatherIconKind.PartlyCloudy, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UseLightSurfaceContrastProperty = DependencyProperty.Register(
        nameof(UseLightSurfaceContrast),
        typeof(bool),
        typeof(WeatherGlyph),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public WeatherIconKind IconKind
    {
        get => (WeatherIconKind)GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    public bool UseLightSurfaceContrast
    {
        get => (bool)GetValue(UseLightSurfaceContrastProperty);
        set => SetValue(UseLightSurfaceContrastProperty, value);
    }

    private static readonly RadialGradientBrush SunAura = CreateRadial(
        Color.FromArgb(74, 254, 224, 130),
        Color.FromArgb(0, 251, 191, 36),
        new Point(0.5, 0.5),
        0.52);

    private static readonly RadialGradientBrush SunCoreBrush = CreateRadial3(
        Color.FromRgb(255, 249, 214),
        Color.FromRgb(253, 210, 92),
        Color.FromRgb(245, 158, 36),
        new Point(0.35, 0.28));

    private static readonly RadialGradientBrush MoonAura = CreateRadial(
        Color.FromArgb(62, 165, 184, 255),
        Color.FromArgb(0, 129, 140, 248),
        new Point(0.5, 0.5),
        0.52);

    private static readonly LinearGradientBrush MoonBodyBrush = CreateLinear(
        Color.FromRgb(248, 250, 255),
        Color.FromRgb(192, 206, 255));

    private static readonly LinearGradientBrush MoonLightSurfaceBrush = CreateLinear(
        Color.FromRgb(99, 102, 241),
        Color.FromRgb(79, 70, 229));

    private static readonly LinearGradientBrush CloudFrontBrush = CreateLinear(
        Color.FromArgb(250, 255, 255, 255),
        Color.FromArgb(236, 222, 234, 248));

    private static readonly LinearGradientBrush CloudBackBrush = CreateLinear(
        Color.FromArgb(182, 236, 244, 252),
        Color.FromArgb(156, 186, 204, 224));

    private static readonly LinearGradientBrush CloudStormBrush = CreateLinear(
        Color.FromArgb(245, 235, 242, 250),
        Color.FromArgb(230, 178, 194, 214));

    // High-legibility cloud palette for Light Fluent Neutral surfaces
    private static readonly LinearGradientBrush CloudLightFrontBrush = CreateLinear(
        Color.FromArgb(248, 188, 204, 222),
        Color.FromArgb(245, 138, 158, 184));

    private static readonly LinearGradientBrush CloudLightBackBrush = CreateLinear(
        Color.FromArgb(230, 160, 176, 196),
        Color.FromArgb(220, 118, 136, 160));

    private static readonly LinearGradientBrush CloudLightStormBrush = CreateLinear(
        Color.FromArgb(248, 142, 158, 178),
        Color.FromArgb(244, 96, 112, 134));

    private static readonly Pen CloudLightStrokePen = CreateStrokePen(Color.FromArgb(68, 64, 84, 108), 1.8);

    private static readonly SolidColorBrush RainStreakBrush = Freeze(Color.FromArgb(232, 147, 218, 253));
    private static readonly SolidColorBrush RainLightStreakBrush = Freeze(Color.FromArgb(232, 2, 132, 199));
    private static readonly SolidColorBrush SnowCrystalBrush = Freeze(Color.FromArgb(235, 240, 249, 255));
    private static readonly SolidColorBrush SnowLightCrystalBrush = Freeze(Color.FromArgb(225, 56, 142, 214));
    private static readonly SolidColorBrush StarBrush = Freeze(Color.FromArgb(224, 254, 249, 206));
    private static readonly SolidColorBrush StarLightBrush = Freeze(Color.FromArgb(210, 129, 140, 248));

    private static readonly LinearGradientBrush BoltBrush = CreateLinear(
        Color.FromRgb(254, 243, 156),
        Color.FromRgb(245, 166, 35));

    private static readonly SolidColorBrush FogBar1Brush = Freeze(Color.FromArgb(196, 236, 244, 252));
    private static readonly SolidColorBrush FogBar2Brush = Freeze(Color.FromArgb(156, 224, 235, 248));
    private static readonly SolidColorBrush FogBar3Brush = Freeze(Color.FromArgb(116, 214, 228, 244));

    private static readonly SolidColorBrush FogLightBar1Brush = Freeze(Color.FromArgb(196, 120, 136, 156));
    private static readonly SolidColorBrush FogLightBar2Brush = Freeze(Color.FromArgb(156, 134, 150, 170));
    private static readonly SolidColorBrush FogLightBar3Brush = Freeze(Color.FromArgb(116, 148, 163, 184));

    private static readonly Geometry NormalizedCloudGeom = BuildNormalizedCloudGeometry();

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen CreateStrokePen(Color c, double thickness)
    {
        var p = new Pen(Freeze(c), thickness) { LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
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
            RadiusX = 0.64,
            RadiusY = 0.64
        };
        g.GradientStops.Add(new GradientStop(c0, 0.0));
        g.GradientStops.Add(new GradientStop(c1, 0.56));
        g.GradientStops.Add(new GradientStop(c2, 1.0));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush CreateLinear(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0.35, 0), new Point(0.65, 1));
        g.Freeze();
        return g;
    }

    private static Geometry BuildNormalizedCloudGeometry()
    {
        var geom = Geometry.Parse(
            "M 24,54 L 77,54 " +
            "C 87.5,54 95,46.2 95,36.8 " +
            "C 95,28.2 88.4,21.2 79.8,20.2 " +
            "C 77.6,8.8 67.6,1.5 55.6,1.5 " +
            "C 44.4,1.5 35.0,8.8 32.0,19.2 " +
            "C 30.0,18.5 27.8,18.2 25.6,18.2 " +
            "C 14.4,18.2 5,26.6 5,37.0 " +
            "C 5,46.6 13.4,54 24,54 Z");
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
        var lightSurface = UseLightSurfaceContrast;

        var frontCloud = lightSurface ? CloudLightFrontBrush : CloudFrontBrush;
        var backCloud = lightSurface ? CloudLightBackBrush : CloudBackBrush;
        var stormCloud = lightSurface ? CloudLightStormBrush : CloudStormBrush;
        var cloudStroke = lightSurface ? CloudLightStrokePen : null;

        dc.PushTransform(new TranslateTransform(ox, oy));
        try
        {
            switch (IconKind)
            {
                case WeatherIconKind.ClearDay:
                    DrawSun(dc, new Point(s * 0.5, s * 0.5), s * 0.27);
                    break;

                case WeatherIconKind.ClearNight:
                    DrawMoon(dc, s, lightSurface);
                    break;

                case WeatherIconKind.PartlyCloudy:
                    DrawSun(dc, new Point(s * 0.63, s * 0.34), s * 0.20);
                    DrawCloud(dc, s * 0.08, s * 0.35, s * 0.78, frontCloud, cloudStroke);
                    break;

                case WeatherIconKind.Cloudy:
                    DrawCloud(dc, s * 0.26, s * 0.22, s * 0.64, backCloud, cloudStroke);
                    DrawCloud(dc, s * 0.07, s * 0.35, s * 0.78, frontCloud, cloudStroke);
                    break;

                case WeatherIconKind.Fog:
                    DrawCloud(dc, s * 0.11, s * 0.16, s * 0.76, frontCloud, cloudStroke);
                    DrawFogBars(dc, s, lightSurface);
                    break;

                case WeatherIconKind.Drizzle:
                case WeatherIconKind.Rain:
                    DrawCloud(dc, s * 0.11, s * 0.14, s * 0.76, stormCloud, cloudStroke);
                    DrawRainStreaks(dc, s, heavy: IconKind == WeatherIconKind.Rain, lightSurface);
                    break;

                case WeatherIconKind.Snow:
                    DrawCloud(dc, s * 0.11, s * 0.14, s * 0.76, frontCloud, cloudStroke);
                    DrawSnowFlakes(dc, s, lightSurface);
                    break;

                case WeatherIconKind.Thunderstorm:
                    DrawCloud(dc, s * 0.11, s * 0.13, s * 0.76, stormCloud, cloudStroke);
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
        dc.DrawEllipse(SunAura, null, center, radius * 1.48, radius * 1.48);
        dc.DrawEllipse(SunCoreBrush, null, center, radius, radius);
    }

    private static void DrawMoon(DrawingContext dc, double s, bool lightSurface)
    {
        var center = new Point(s * 0.47, s * 0.52);
        var r = s * 0.28;

        dc.DrawEllipse(MoonAura, null, center, r * 1.48, r * 1.48);

        var outer = new EllipseGeometry(center, r, r);
        var cutout = new EllipseGeometry(new Point(center.X + r * 0.46, center.Y - r * 0.32), r * 0.85, r * 0.85);
        var crescent = new CombinedGeometry(GeometryCombineMode.Exclude, outer, cutout);
        crescent.Freeze();
        dc.DrawGeometry(lightSurface ? MoonLightSurfaceBrush : MoonBodyBrush, null, crescent);

        var starBrush = lightSurface ? StarLightBrush : StarBrush;
        DrawSparkle(dc, new Point(s * 0.74, s * 0.28), s * 0.056, starBrush);
        DrawSparkle(dc, new Point(s * 0.80, s * 0.44), s * 0.036, starBrush);
    }

    private static void DrawSparkle(DrawingContext dc, Point c, double r, Brush brush)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            var inner = r * 0.26;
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
        dc.DrawGeometry(brush, null, g);
    }

    private static void DrawCloud(DrawingContext dc, double x, double y, double width, Brush fill, Pen? stroke = null)
    {
        var scale = width / 100.0;
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(scale, scale));
        transform.Children.Add(new TranslateTransform(x, y));
        transform.Freeze();
        dc.PushTransform(transform);
        dc.DrawGeometry(fill, stroke, NormalizedCloudGeom);
        dc.Pop();
    }

    private static void DrawRainStreaks(DrawingContext dc, double s, bool heavy, bool lightSurface)
    {
        var pen = new Pen(lightSurface ? RainLightStreakBrush : RainStreakBrush, Math.Max(1.4, s * 0.048))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        var streaks = heavy
            ? new[] { (0.33, 0.66, 0.27, 0.81), (0.51, 0.69, 0.45, 0.86), (0.69, 0.66, 0.63, 0.81) }
            : new[] { (0.41, 0.67, 0.36, 0.80), (0.61, 0.67, 0.56, 0.80) };

        foreach (var (x1, y1, x2, y2) in streaks)
            dc.DrawLine(pen, new Point(s * x1, s * y1), new Point(s * x2, s * y2));
    }

    private static void DrawSnowFlakes(DrawingContext dc, double s, bool lightSurface)
    {
        var snowBrush = lightSurface ? SnowLightCrystalBrush : SnowCrystalBrush;
        var r = Math.Max(1.8, s * 0.056);
        var pen = new Pen(snowBrush, Math.Max(1.0, s * 0.028))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        if (s < 24)
        {
            var dotR = Math.Max(1.3, s * 0.05);
            dc.DrawEllipse(snowBrush, null, new Point(s * 0.33, s * 0.74), dotR, dotR);
            dc.DrawEllipse(snowBrush, null, new Point(s * 0.50, s * 0.81), dotR, dotR);
            dc.DrawEllipse(snowBrush, null, new Point(s * 0.67, s * 0.74), dotR, dotR);
            return;
        }

        DrawSnowCrystal(dc, pen, new Point(s * 0.32, s * 0.74), r * 0.9);
        DrawSnowCrystal(dc, pen, new Point(s * 0.51, s * 0.82), r);
        DrawSnowCrystal(dc, pen, new Point(s * 0.69, s * 0.74), r * 0.9);
    }

    private static void DrawSnowCrystal(DrawingContext dc, Pen pen, Point c, double r)
    {
        const double cos30 = 0.8660254;
        const double sin30 = 0.5;
        dc.DrawLine(pen, new Point(c.X, c.Y - r), new Point(c.X, c.Y + r));
        dc.DrawLine(pen, new Point(c.X - r * cos30, c.Y - r * sin30), new Point(c.X + r * cos30, c.Y + r * sin30));
        dc.DrawLine(pen, new Point(c.X - r * cos30, c.Y + r * sin30), new Point(c.X + r * cos30, c.Y - r * sin30));
    }

    private static void DrawFogBars(DrawingContext dc, double s, bool lightSurface)
    {
        var h = Math.Max(1.6, s * 0.048);
        var rad = h * 0.5;
        dc.DrawRoundedRectangle(lightSurface ? FogLightBar1Brush : FogBar1Brush, null, new Rect(s * 0.16, s * 0.66, s * 0.68, h), rad, rad);
        dc.DrawRoundedRectangle(lightSurface ? FogLightBar2Brush : FogBar2Brush, null, new Rect(s * 0.24, s * 0.76, s * 0.54, h), rad, rad);
        dc.DrawRoundedRectangle(lightSurface ? FogLightBar3Brush : FogBar3Brush, null, new Rect(s * 0.32, s * 0.86, s * 0.36, h), rad, rad);
    }

    private static void DrawLightning(DrawingContext dc, double s)
    {
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(s * 0.53, s * 0.56), true, true);
            ctx.LineTo(new Point(s * 0.41, s * 0.74), false, false);
            ctx.LineTo(new Point(s * 0.50, s * 0.74), false, false);
            ctx.LineTo(new Point(s * 0.45, s * 0.91), false, false);
            ctx.LineTo(new Point(s * 0.61, s * 0.70), false, false);
            ctx.LineTo(new Point(s * 0.52, s * 0.70), false, false);
        }
        geom.Freeze();
        dc.DrawGeometry(BoltBrush, null, geom);
    }
}
