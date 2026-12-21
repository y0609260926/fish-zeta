using System.Windows;
using System.Windows.Media;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Multi-layer Fluent weather icon rendered directly via DrawingContext for crisp scaling at any DPI.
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

    private static readonly RadialGradientBrush SunBodyBrush = CreateRadial(
        Color.FromRgb(255, 232, 117),
        Color.FromRgb(245, 158, 11),
        new Point(0.35, 0.35));

    private static readonly RadialGradientBrush SunGlowBrush = CreateRadial(
        Color.FromArgb(110, 251, 191, 36),
        Color.FromArgb(0, 251, 191, 36),
        new Point(0.5, 0.5));

    private static readonly LinearGradientBrush MoonBodyBrush = CreateLinear(
        Color.FromRgb(224, 231, 255),
        Color.FromRgb(129, 140, 248));

    private static readonly LinearGradientBrush CloudLightBrush = CreateLinear(
        Color.FromRgb(248, 250, 252),
        Color.FromRgb(203, 213, 225));

    private static readonly LinearGradientBrush CloudDarkBrush = CreateLinear(
        Color.FromRgb(203, 213, 225),
        Color.FromRgb(148, 163, 184));

    private static readonly SolidColorBrush RainDropBrush = Freeze(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush SnowFlakeBrush = Freeze(Color.FromRgb(224, 242, 254));
    private static readonly SolidColorBrush BoltBrush = Freeze(Color.FromRgb(250, 204, 21));
    private static readonly SolidColorBrush FogBrush = Freeze(Color.FromArgb(200, 203, 213, 225));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush CreateRadial(Color inner, Color outer, Point origin)
    {
        var g = new RadialGradientBrush(inner, outer)
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = origin,
            RadiusX = 0.55,
            RadiusY = 0.55
        };
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush CreateLinear(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0.2, 0), new Point(0.8, 1));
        g.Freeze();
        return g;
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
                    DrawSun(dc, new Point(s * 0.5, s * 0.5), s * 0.30, drawGlow: true);
                    break;

                case WeatherIconKind.ClearNight:
                    DrawMoon(dc, s);
                    break;

                case WeatherIconKind.PartlyCloudy:
                    DrawSun(dc, new Point(s * 0.62, s * 0.34), s * 0.21, drawGlow: true);
                    DrawCloud(dc, s, yOffset: s * 0.08, scale: 0.92, dark: false);
                    break;

                case WeatherIconKind.Cloudy:
                    DrawCloud(dc, s, yOffset: -s * 0.02, scale: 0.78, dark: true, xOffset: s * 0.12);
                    DrawCloud(dc, s, yOffset: s * 0.08, scale: 0.92, dark: false, xOffset: -s * 0.04);
                    break;

                case WeatherIconKind.Fog:
                    DrawCloud(dc, s, yOffset: -s * 0.06, scale: 0.86, dark: false);
                    DrawFogBars(dc, s);
                    break;

                case WeatherIconKind.Drizzle:
                case WeatherIconKind.Rain:
                    DrawCloud(dc, s, yOffset: -s * 0.08, scale: 0.88, dark: true);
                    DrawRainDrops(dc, s, count: IconKind == WeatherIconKind.Rain ? 3 : 2);
                    break;

                case WeatherIconKind.Snow:
                    DrawCloud(dc, s, yOffset: -s * 0.08, scale: 0.88, dark: false);
                    DrawSnowFlakes(dc, s);
                    break;

                case WeatherIconKind.Thunderstorm:
                    DrawCloud(dc, s, yOffset: -s * 0.08, scale: 0.88, dark: true);
                    DrawBolt(dc, s);
                    break;
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawSun(DrawingContext dc, Point center, double radius, bool drawGlow)
    {
        if (drawGlow)
            dc.DrawEllipse(SunGlowBrush, null, center, radius * 1.65, radius * 1.65);

        dc.DrawEllipse(SunBodyBrush, null, center, radius, radius);
    }

    private static void DrawMoon(DrawingContext dc, double s)
    {
        var center = new Point(s * 0.52, s * 0.5);
        var r = s * 0.32;

        var glow = CreateRadial(Color.FromArgb(72, 129, 140, 248), Color.FromArgb(0, 129, 140, 248), new Point(0.5, 0.5));
        dc.DrawEllipse(glow, null, center, r * 1.5, r * 1.5);

        var outer = new EllipseGeometry(center, r, r);
        var cutout = new EllipseGeometry(new Point(center.X + r * 0.42, center.Y - r * 0.28), r * 0.85, r * 0.85);
        var crescent = new CombinedGeometry(GeometryCombineMode.Exclude, outer, cutout);
        crescent.Freeze();
        dc.DrawGeometry(MoonBodyBrush, null, crescent);
    }

    private static void DrawCloud(DrawingContext dc, double s, double yOffset, double scale, bool dark, double xOffset = 0)
    {
        var w = s * 0.74 * scale;
        var h = s * 0.30 * scale;
        var left = (s - w) * 0.5 + xOffset;
        var bottom = s * 0.72 + yOffset;

        var baseRect = new RectangleGeometry(new Rect(left, bottom - h, w, h), h * 0.5, h * 0.5);
        var leftPuff = new EllipseGeometry(new Point(left + w * 0.34, bottom - h * 0.92), w * 0.24, w * 0.24);
        var rightPuff = new EllipseGeometry(new Point(left + w * 0.62, bottom - h * 1.06), w * 0.28, w * 0.28);

        var combined1 = new CombinedGeometry(GeometryCombineMode.Union, baseRect, leftPuff);
        var cloud = new CombinedGeometry(GeometryCombineMode.Union, combined1, rightPuff);
        cloud.Freeze();

        dc.DrawGeometry(dark ? CloudDarkBrush : CloudLightBrush, null, cloud);
    }

    private static void DrawRainDrops(DrawingContext dc, double s, int count)
    {
        var pen = new Pen(RainDropBrush, Math.Max(1.6, s * 0.065))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        var startX = count == 3 ? s * 0.34 : s * 0.40;
        var gap = count == 3 ? s * 0.16 : s * 0.20;
        for (var i = 0; i < count; i++)
        {
            var x = startX + i * gap;
            var yTop = s * (i % 2 == 1 ? 0.75 : 0.72);
            dc.DrawLine(pen, new Point(x, yTop), new Point(x - s * 0.05, yTop + s * 0.14));
        }
    }

    private static void DrawSnowFlakes(DrawingContext dc, double s)
    {
        var r = Math.Max(1.4, s * 0.048);
        dc.DrawEllipse(SnowFlakeBrush, null, new Point(s * 0.34, s * 0.78), r, r);
        dc.DrawEllipse(SnowFlakeBrush, null, new Point(s * 0.50, s * 0.84), r, r);
        dc.DrawEllipse(SnowFlakeBrush, null, new Point(s * 0.66, s * 0.78), r, r);
    }

    private static void DrawFogBars(DrawingContext dc, double s)
    {
        var pen = new Pen(FogBrush, Math.Max(1.6, s * 0.065))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        dc.DrawLine(pen, new Point(s * 0.22, s * 0.74), new Point(s * 0.78, s * 0.74));
        dc.DrawLine(pen, new Point(s * 0.30, s * 0.85), new Point(s * 0.70, s * 0.85));
    }

    private static void DrawBolt(DrawingContext dc, double s)
    {
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(s * 0.53, s * 0.60), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(s * 0.42, s * 0.78), false, false);
            ctx.LineTo(new Point(s * 0.50, s * 0.78), false, false);
            ctx.LineTo(new Point(s * 0.45, s * 0.93), false, false);
            ctx.LineTo(new Point(s * 0.61, s * 0.73), false, false);
            ctx.LineTo(new Point(s * 0.52, s * 0.73), false, false);
        }
        geom.Freeze();
        dc.DrawGeometry(BoltBrush, null, geom);
    }
}
