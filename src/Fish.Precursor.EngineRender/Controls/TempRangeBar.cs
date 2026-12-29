using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Renders a flexible temperature range pill inside a slim rounded track where colors are
/// mapped to actual Celsius temperatures across the track's dynamic [ScaleMinC, ScaleMaxC]
/// domain, and pill position/width reflect exact proportions without artificial clamping.
/// </summary>
public sealed class TempRangeBar : FrameworkElement
{
    public static readonly DependencyProperty OffsetRatioProperty = DependencyProperty.Register(
        nameof(OffsetRatio),
        typeof(double),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WidthRatioProperty = DependencyProperty.Register(
        nameof(WidthRatio),
        typeof(double),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentPositionRatioProperty = DependencyProperty.Register(
        nameof(CurrentPositionRatio),
        typeof(double?),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ScaleMinCProperty = DependencyProperty.Register(
        nameof(ScaleMinC),
        typeof(double),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ScaleMaxCProperty = DependencyProperty.Register(
        nameof(ScaleMaxC),
        typeof(double),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(35.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(44, 0, 0, 0)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly SolidColorBrush CurrentDotFill = CreateFrozen(Color.FromRgb(255, 255, 255));
    private static readonly SolidColorBrush CurrentDotOutlineBrush = CreateFrozen(Color.FromArgb(140, 15, 23, 42));

    private static readonly (double TempC, Color Color)[] ThermalAnchors =
    [
        (-20.0, Color.FromRgb(74, 124, 247)),  // Deep arctic blue
        ( -5.0, Color.FromRgb(74, 163, 248)),  // Frost blue
        (  5.0, Color.FromRgb(78, 198, 238)),  // Cool sky cyan
        ( 14.0, Color.FromRgb(95, 216, 196)),  // Crisp mint-teal
        ( 21.0, Color.FromRgb(244, 206, 89)),  // Sunlit amber
        ( 28.0, Color.FromRgb(245, 142, 73)),  // Warm orange
        ( 36.0, Color.FromRgb(238, 83, 97))    // Scorching coral red
    ];

    private double _cachedTrackWidth = -1.0;
    private double _cachedScaleMin = double.NaN;
    private double _cachedScaleMax = double.NaN;
    private LinearGradientBrush? _cachedSpectrumBrush;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    internal static Color SampleThermalColor(double tempC)
    {
        if (!double.IsFinite(tempC))
            return ThermalAnchors[3].Color;

        if (tempC <= ThermalAnchors[0].TempC)
            return ThermalAnchors[0].Color;

        var last = ThermalAnchors.Length - 1;
        if (tempC >= ThermalAnchors[last].TempC)
            return ThermalAnchors[last].Color;

        for (var i = 0; i < last; i++)
        {
            var a = ThermalAnchors[i];
            var b = ThermalAnchors[i + 1];
            if (tempC <= b.TempC)
            {
                var t = (tempC - a.TempC) / Math.Max(0.001, b.TempC - a.TempC);
                return Color.FromRgb(
                    (byte)Math.Clamp(Math.Round(a.Color.R + (b.Color.R - a.Color.R) * t), 0, 255),
                    (byte)Math.Clamp(Math.Round(a.Color.G + (b.Color.G - a.Color.G) * t), 0, 255),
                    (byte)Math.Clamp(Math.Round(a.Color.B + (b.Color.B - a.Color.B) * t), 0, 255));
            }
        }

        return ThermalAnchors[last].Color;
    }

    private LinearGradientBrush GetThermalSpectrumBrush(double trackWidth, double scaleMinC, double scaleMaxC)
    {
        var safeMin = double.IsFinite(scaleMinC) ? scaleMinC : 0.0;
        var safeMax = double.IsFinite(scaleMaxC) && scaleMaxC > safeMin + 0.1 ? scaleMaxC : safeMin + 10.0;

        if (_cachedSpectrumBrush is not null
            && Math.Abs(_cachedTrackWidth - trackWidth) < 0.25
            && Math.Abs(_cachedScaleMin - safeMin) < 0.05
            && Math.Abs(_cachedScaleMax - safeMax) < 0.05)
        {
            return _cachedSpectrumBrush;
        }

        var g = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(trackWidth, 0)
        };

        const int segments = 6;
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (double)segments;
            var temp = safeMin + (safeMax - safeMin) * t;
            g.GradientStops.Add(new GradientStop(SampleThermalColor(temp), t));
        }

        g.Freeze();

        _cachedTrackWidth = trackWidth;
        _cachedScaleMin = safeMin;
        _cachedScaleMax = safeMax;
        _cachedSpectrumBrush = g;
        return g;
    }

    public double OffsetRatio
    {
        get => (double)GetValue(OffsetRatioProperty);
        set => SetValue(OffsetRatioProperty, value);
    }

    public double WidthRatio
    {
        get => (double)GetValue(WidthRatioProperty);
        set => SetValue(WidthRatioProperty, value);
    }

    public double? CurrentPositionRatio
    {
        get => (double?)GetValue(CurrentPositionRatioProperty);
        set => SetValue(CurrentPositionRatioProperty, value);
    }

    public double ScaleMinC
    {
        get => (double)GetValue(ScaleMinCProperty);
        set => SetValue(ScaleMinCProperty, value);
    }

    public double ScaleMaxC
    {
        get => (double)GetValue(ScaleMaxCProperty);
        set => SetValue(ScaleMaxCProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    private static double SnapToPixel(double value, double dpiScale)
        => Math.Round(value * dpiScale) / dpiScale;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 2)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0.1)
            dpi = 1.0;

        var barH = Math.Max(3.5, SnapToPixel(Math.Min(4.5, Math.Max(3.5, h * 0.44)), dpi));
        var y = SnapToPixel((h - barH) * 0.5, dpi);
        var radius = barH * 0.5;

        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(0, y, w, barH), radius, radius);

        var offset = Math.Clamp(double.IsFinite(OffsetRatio) ? OffsetRatio : 0.0, 0.0, 1.0);
        var ratio = Math.Clamp(double.IsFinite(WidthRatio) ? WidthRatio : 0.0, 0.0, 1.0 - offset);
        var rawW = w * ratio;

        double fillX;
        double fillW;
        if (rawW < barH)
        {
            fillW = Math.Min(w, barH);
            var center = w * (offset + ratio * 0.5);
            fillX = Math.Clamp(center - fillW * 0.5, 0.0, Math.Max(0.0, w - fillW));
        }
        else
        {
            fillW = Math.Min(w, rawW);
            fillX = Math.Clamp(w * offset, 0.0, Math.Max(0.0, w - fillW));
        }

        var spectrumBrush = GetThermalSpectrumBrush(w, ScaleMinC, ScaleMaxC);
        dc.DrawRoundedRectangle(spectrumBrush, null, new Rect(fillX, y, fillW, barH), radius, radius);

        if (CurrentPositionRatio is double cur && double.IsFinite(cur))
        {
            var clampedCur = Math.Clamp(cur, 0.0, 1.0);
            var dotR = Math.Clamp(barH * 0.64, 2.6, 3.4);
            var dotX = Math.Clamp(w * clampedCur, dotR + 0.5, Math.Max(dotR + 0.5, w - dotR - 0.5));
            var dotY = y + barH * 0.5;
            var strokeW = Math.Max(1.0 / dpi, SnapToPixel(1.0, dpi));
            var outlinePen = new Pen(CurrentDotOutlineBrush, strokeW);
            outlinePen.Freeze();
            dc.DrawEllipse(CurrentDotFill, outlinePen, new Point(dotX, dotY), dotR, dotR);
        }
    }
}
