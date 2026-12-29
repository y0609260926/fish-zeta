using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Renders a temperature range pill inside a slim rounded track where the color spectrum
/// spans the entire track frame from cool blue (left) to warm red (right), so each day's
/// pill reflects the exact color slice of its temperature interval.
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

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(TempRangeBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(44, 0, 0, 0)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly SolidColorBrush CurrentDotFill = CreateFrozen(Color.FromRgb(255, 255, 255));
    private static readonly Pen CurrentDotOutline = CreateOutlinePen();

    private double _cachedTrackWidth = -1.0;
    private LinearGradientBrush? _cachedSpectrumBrush;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen CreateOutlinePen()
    {
        var p = new Pen(CreateFrozen(Color.FromArgb(128, 15, 23, 42)), 1.0);
        p.Freeze();
        return p;
    }

    private LinearGradientBrush GetFullTrackSpectrumBrush(double trackWidth)
    {
        if (_cachedSpectrumBrush is not null && Math.Abs(_cachedTrackWidth - trackWidth) < 0.25)
            return _cachedSpectrumBrush;

        var g = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(trackWidth, 0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromRgb(74, 163, 248), 0.00));  // Cool blue (coldest end)
        g.GradientStops.Add(new GradientStop(Color.FromRgb(96, 209, 232), 0.30));  // Crisp cyan
        g.GradientStops.Add(new GradientStop(Color.FromRgb(247, 206, 94), 0.62));  // Warm amber
        g.GradientStops.Add(new GradientStop(Color.FromRgb(245, 140, 78), 0.84));  // Warm orange
        g.GradientStops.Add(new GradientStop(Color.FromRgb(239, 92, 102), 1.00));  // Coral red (warmest end)
        g.Freeze();

        _cachedTrackWidth = trackWidth;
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

        var barH = Math.Min(4.0, h);
        var y = (h - barH) * 0.5;
        var radius = barH * 0.5;

        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(0, y, w, barH), radius, radius);

        var offset = Math.Clamp(double.IsFinite(OffsetRatio) ? OffsetRatio : 0.0, 0.0, 0.9);
        var ratio = Math.Clamp(double.IsFinite(WidthRatio) ? WidthRatio : 0.2, 0.1, 1.0 - offset);
        var fillX = w * offset;
        var fillW = Math.Max(barH, w * ratio);
        if (fillX + fillW > w)
            fillX = Math.Max(0, w - fillW);

        var spectrumBrush = GetFullTrackSpectrumBrush(w);
        dc.DrawRoundedRectangle(spectrumBrush, null, new Rect(fillX, y, fillW, barH), radius, radius);

        if (CurrentPositionRatio is double cur && double.IsFinite(cur))
        {
            var clampedCur = Math.Clamp(cur, offset, Math.Min(1.0, offset + ratio));
            var dotX = Math.Clamp(w * clampedCur, 3.0, Math.Max(3.0, w - 3.0));
            dc.DrawEllipse(CurrentDotFill, CurrentDotOutline, new Point(dotX, h * 0.5), 2.8, 2.8);
        }
    }
}
