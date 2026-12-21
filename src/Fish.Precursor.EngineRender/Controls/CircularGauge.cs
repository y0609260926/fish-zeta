using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

public sealed class CircularGauge : FrameworkElement
{
    public static readonly DependencyProperty PercentageProperty = DependencyProperty.Register(
        nameof(Percentage),
        typeof(double),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IndicatorBrushProperty = DependencyProperty.Register(
        nameof(IndicatorBrush),
        typeof(Brush),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(56, 189, 248)), FrameworkPropertyMetadataOptions.AffectsRender));

    public double Percentage
    {
        get => (double)GetValue(PercentageProperty);
        set => SetValue(PercentageProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush IndicatorBrush
    {
        get => (Brush)GetValue(IndicatorBrushProperty);
        set => SetValue(IndicatorBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 6)
            return;

        var thickness = Math.Clamp(StrokeThickness, 2.0, size / 3.0);
        var radius = (size - thickness - 2.0) / 2.0;
        var center = new Point(ActualWidth / 2.0, ActualHeight / 2.0);

        const double startDeg = 135.0;
        const double maxSweepDeg = 270.0;

        // Background track ring
        var trackPen = new Pen(TrackBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        trackPen.Freeze();
        dc.DrawGeometry(null, trackPen, BuildArcGeometry(center, radius, startDeg, maxSweepDeg));

        var pct = Math.Clamp(double.IsFinite(Percentage) ? Percentage : 0.0, 0.0, 100.0);
        if (pct <= 0.3)
            return;

        var sweep = maxSweepDeg * (pct / 100.0);
        var arcGeom = BuildArcGeometry(center, radius, startDeg, sweep);

        // Soft ambient halo beneath the active arc
        if (IndicatorBrush is SolidColorBrush scb)
        {
            var haloColor = Color.FromArgb(46, scb.Color.R, scb.Color.G, scb.Color.B);
            var haloBrush = new SolidColorBrush(haloColor);
            haloBrush.Freeze();
            var haloPen = new Pen(haloBrush, thickness + 4.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            haloPen.Freeze();
            dc.DrawGeometry(null, haloPen, arcGeom);
        }

        // Crisp main value arc
        var indicatorPen = new Pen(IndicatorBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        indicatorPen.Freeze();
        dc.DrawGeometry(null, indicatorPen, arcGeom);
    }

    private static StreamGeometry BuildArcGeometry(Point center, double radius, double startAngleDeg, double sweepAngleDeg)
    {
        var startRad = startAngleDeg * Math.PI / 180.0;
        var endRad = (startAngleDeg + sweepAngleDeg) * Math.PI / 180.0;

        var startPt = new Point(
            center.X + radius * Math.Cos(startRad),
            center.Y + radius * Math.Sin(startRad));
        var endPt = new Point(
            center.X + radius * Math.Cos(endRad),
            center.Y + radius * Math.Sin(endRad));

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(
                endPt,
                new Size(radius, radius),
                rotationAngle: 0,
                isLargeArc: sweepAngleDeg > 180.0,
                sweepDirection: SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }
        geom.Freeze();
        return geom;
    }
}
