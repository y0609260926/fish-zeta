using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Renders a compact Apple/Win11-style daily temperature range bar inside a rounded track.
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

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly LinearGradientBrush RangeGradient = CreateRangeGradient();

    private static LinearGradientBrush CreateRangeGradient()
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        g.GradientStops.Add(new GradientStop(Color.FromRgb(56, 189, 248), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromRgb(251, 191, 36), 0.65));
        g.GradientStops.Add(new GradientStop(Color.FromRgb(249, 115, 22), 1.0));
        g.Freeze();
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

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 2)
            return;

        var barH = Math.Min(4.5, h);
        var y = (h - barH) * 0.5;
        var radius = barH * 0.5;

        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(0, y, w, barH), radius, radius);

        var offset = Math.Clamp(double.IsFinite(OffsetRatio) ? OffsetRatio : 0.0, 0.0, 0.9);
        var ratio = Math.Clamp(double.IsFinite(WidthRatio) ? WidthRatio : 0.2, 0.1, 1.0 - offset);
        var fillX = w * offset;
        var fillW = Math.Max(barH, w * ratio);
        if (fillX + fillW > w)
            fillX = Math.Max(0, w - fillW);

        dc.DrawRoundedRectangle(RangeGradient, null, new Rect(fillX, y, fillW, barH), radius, radius);
    }
}
