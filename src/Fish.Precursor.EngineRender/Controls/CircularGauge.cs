using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Precision 270° open radial telemetry gauge with optional scale ticks and luminous arc tip.
/// </summary>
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
        new FrameworkPropertyMetadata(5.0, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public static readonly DependencyProperty ShowTicksProperty = DependencyProperty.Register(
        nameof(ShowTicks),
        typeof(bool),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TickBrushProperty = DependencyProperty.Register(
        nameof(TickBrush),
        typeof(Brush),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowHeadGlowProperty = DependencyProperty.Register(
        nameof(ShowHeadGlow),
        typeof(bool),
        typeof(CircularGauge),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public bool ShowHeadGlow
    {
        get => (bool)GetValue(ShowHeadGlowProperty);
        set => SetValue(ShowHeadGlowProperty, value);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 8)
            return;

        var thickness = Math.Clamp(StrokeThickness, 2.0, size / 3.5);
        var outerPad = ShowHeadGlow ? 2.5 : 1.5;
        var radius = Math.Max(3.0, (size - thickness - outerPad * 2.0) / 2.0);
        var center = new Point(ActualWidth / 2.0, ActualHeight / 2.0);

        const double startDeg = 135.0;
        const double maxSweepDeg = 270.0;

        // 1. Optional radial instrument scale ticks inset inside the arc
        if (ShowTicks && radius >= 14.0)
        {
            var tickInk = TickBrush ?? TrackBrush;
            var majorPen = new Pen(tickInk, 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            majorPen.Freeze();
            var minorPen = new Pen(tickInk, 0.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            minorPen.Freeze();

            var tickOuterR = radius - thickness * 0.5 - 2.2;
            const int tickSegments = 12; // 0, 25, 50, 75, 100% are major ticks (every 3 steps)
            for (var i = 0; i <= tickSegments; i++)
            {
                var isMajor = i % 3 == 0;
                var tickLen = isMajor ? 3.2 : 1.8;
                var tickInnerR = tickOuterR - tickLen;
                if (tickInnerR <= 4.0)
                    continue;

                var rad = (startDeg + maxSweepDeg * (i / (double)tickSegments)) * Math.PI / 180.0;
                var cos = Math.Cos(rad);
                var sin = Math.Sin(rad);

                dc.DrawLine(
                    isMajor ? majorPen : minorPen,
                    new Point(center.X + tickInnerR * cos, center.Y + tickInnerR * sin),
                    new Point(center.X + tickOuterR * cos, center.Y + tickOuterR * sin));
            }
        }

        // 2. Background track ring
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

        // 3. Soft translucent bloom directly underneath active arc for optical depth
        if (ShowHeadGlow && IndicatorBrush is SolidColorBrush glowScb)
        {
            var bloomBrush = new SolidColorBrush(Color.FromArgb(40, glowScb.Color.R, glowScb.Color.G, glowScb.Color.B));
            bloomBrush.Freeze();
            var bloomPen = new Pen(bloomBrush, thickness + 3.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            bloomPen.Freeze();
            dc.DrawGeometry(null, bloomPen, arcGeom);
        }

        // 4. Crisp main value arc
        var indicatorPen = new Pen(IndicatorBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        indicatorPen.Freeze();
        dc.DrawGeometry(null, indicatorPen, arcGeom);

        // 5. Specular precision tip highlight on active head
        if (ShowHeadGlow && pct >= 2.0 && IndicatorBrush is SolidColorBrush tipScb)
        {
            var endRad = (startDeg + sweep) * Math.PI / 180.0;
            var tipPt = new Point(
                center.X + radius * Math.Cos(endRad),
                center.Y + radius * Math.Sin(endRad));

            var coreHighlight = new SolidColorBrush(Color.FromArgb(
                175,
                (byte)Math.Min(255, tipScb.Color.R + 90),
                (byte)Math.Min(255, tipScb.Color.G + 90),
                (byte)Math.Min(255, tipScb.Color.B + 90)));
            coreHighlight.Freeze();
            var dotR = Math.Max(1.0, thickness * 0.28);
            dc.DrawEllipse(coreHighlight, null, tipPt, dotR, dotR);
        }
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
