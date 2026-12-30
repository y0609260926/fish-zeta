using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Precision vector telemetry meter bar with optional quartile tick notches and luminous leading cap.
/// </summary>
public sealed class TelemetryBar : FrameworkElement
{
    public static readonly DependencyProperty PercentageProperty = DependencyProperty.Register(
        nameof(Percentage),
        typeof(double),
        typeof(TelemetryBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(TelemetryBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(TelemetryBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(76, 194, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowTicksProperty = DependencyProperty.Register(
        nameof(ShowTicks),
        typeof(bool),
        typeof(TelemetryBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TickBrushProperty = DependencyProperty.Register(
        nameof(TickBrush),
        typeof(Brush),
        typeof(TelemetryBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Percentage
    {
        get => (double)GetValue(PercentageProperty);
        set => SetValue(PercentageProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public bool ShowTicks
    {
        get => (bool)GetValue(ShowTicksProperty);
        set => SetValue(ShowTicksProperty, value);
    }

    public Brush? TickBrush
    {
        get => (Brush?)GetValue(TickBrushProperty);
        set => SetValue(TickBrushProperty, value);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 1.5)
            return;

        var radius = Math.Min(h * 0.5, 2.5);
        var trackRect = new Rect(0, 0, w, h);

        // 1. Recessed precision track
        dc.DrawRoundedRectangle(TrackBrush, null, trackRect, radius, radius);

        // 2. Active fill with subtle directional gradient & leading highlight
        var pct = Math.Clamp(double.IsFinite(Percentage) ? Percentage : 0.0, 0.0, 100.0);
        var fillW = pct > 0.2 ? Math.Max(h, w * (pct / 100.0)) : 0.0;
        fillW = Math.Min(w, fillW);

        if (fillW > 0.0)
        {
            Brush effectiveFill = FillBrush;
            if (FillBrush is SolidColorBrush scb)
            {
                var startColor = Color.FromArgb(205, scb.Color.R, scb.Color.G, scb.Color.B);
                var grad = new LinearGradientBrush(startColor, scb.Color, new Point(0, 0.5), new Point(1, 0.5));
                grad.Freeze();
                effectiveFill = grad;
            }

            dc.DrawRoundedRectangle(effectiveFill, null, new Rect(0, 0, fillW, h), radius, radius);

            // Crisp bright tip specular highlight when bar is clearly active
            if (fillW >= h * 2.0 && FillBrush is SolidColorBrush tipScb)
            {
                var tipBrush = new SolidColorBrush(Color.FromArgb(
                    160,
                    (byte)Math.Min(255, tipScb.Color.R + 85),
                    (byte)Math.Min(255, tipScb.Color.G + 85),
                    (byte)Math.Min(255, tipScb.Color.B + 85)));
                tipBrush.Freeze();
                var tipW = Math.Min(3.0, fillW * 0.25);
                dc.DrawRoundedRectangle(tipBrush, null, new Rect(fillW - tipW, 0, tipW, h), radius, radius);
            }
        }

        // 3. Optional subtle quartile ticks (25%, 50%, 75%)
        if (ShowTicks && w >= 48)
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (dpi <= 0.1)
                dpi = 1.0;

            var notchInk = TickBrush ?? new SolidColorBrush(Color.FromArgb(42, 0, 0, 0));
            var stroke = Math.Max(1.0 / dpi, Math.Round(1.0 * dpi) / dpi);
            var pen = new Pen(notchInk, stroke);
            pen.Freeze();

            foreach (var ratio in new[] { 0.25, 0.50, 0.75 })
            {
                var x = (Math.Round(w * ratio * dpi) + 0.5) / dpi;
                dc.DrawLine(pen, new Point(x, 0.5), new Point(x, h - 0.5));
            }
        }
    }
}
