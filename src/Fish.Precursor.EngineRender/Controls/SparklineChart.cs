using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

/// <summary>
/// Precision monotonic-spline telemetry sparkline with optional multi-level grid lines,
/// peak reference hairline, dashed secondary styling, and subtle right-edge axis ticks.
/// </summary>
public sealed class SparklineChart : FrameworkElement
{
    private static readonly Typeface AxisTypeface = new(
        new FontFamily("Segoe UI Variable Text, Segoe UI"),
        FontStyles.Normal,
        FontWeights.Medium,
        FontStretches.Normal);

    private static readonly DashStyle GridDash = FreezeDash([1.5, 3.0]);
    private static readonly DashStyle PeakDash = FreezeDash([3.0, 2.5]);
    private static readonly DashStyle SeriesDash = FreezeDash([4.0, 2.5]);

    private static DashStyle FreezeDash(double[] dashes)
    {
        var d = new DashStyle(dashes, 0);
        d.Freeze();
        return d;
    }

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values),
        typeof(IReadOnlyList<double>),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush),
        typeof(Brush),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(56, 189, 248)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(1.5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowAreaFillProperty = DependencyProperty.Register(
        nameof(ShowAreaFill),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AreaOpacityProperty = DependencyProperty.Register(
        nameof(AreaOpacity),
        typeof(double),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(0.16, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowEndpointDotProperty = DependencyProperty.Register(
        nameof(ShowEndpointDot),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsDashedProperty = DependencyProperty.Register(
        nameof(IsDashed),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineBrushProperty = DependencyProperty.Register(
        nameof(GridLineBrush),
        typeof(Brush),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowGridLinesProperty = DependencyProperty.Register(
        nameof(ShowGridLines),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineCountProperty = DependencyProperty.Register(
        nameof(GridLineCount),
        typeof(int),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowPeakLineProperty = DependencyProperty.Register(
        nameof(ShowPeakLine),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowAxisLabelsProperty = DependencyProperty.Register(
        nameof(ShowAxisLabels),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisLabelBrushProperty = DependencyProperty.Register(
        nameof(AxisLabelBrush),
        typeof(Brush),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush StrokeBrush
    {
        get => (Brush)GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool ShowAreaFill
    {
        get => (bool)GetValue(ShowAreaFillProperty);
        set => SetValue(ShowAreaFillProperty, value);
    }

    public double AreaOpacity
    {
        get => (double)GetValue(AreaOpacityProperty);
        set => SetValue(AreaOpacityProperty, value);
    }

    public bool ShowEndpointDot
    {
        get => (bool)GetValue(ShowEndpointDotProperty);
        set => SetValue(ShowEndpointDotProperty, value);
    }

    public bool IsDashed
    {
        get => (bool)GetValue(IsDashedProperty);
        set => SetValue(IsDashedProperty, value);
    }

    public Brush? GridLineBrush
    {
        get => (Brush?)GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    public bool ShowGridLines
    {
        get => (bool)GetValue(ShowGridLinesProperty);
        set => SetValue(ShowGridLinesProperty, value);
    }

    public int GridLineCount
    {
        get => (int)GetValue(GridLineCountProperty);
        set => SetValue(GridLineCountProperty, value);
    }

    public bool ShowPeakLine
    {
        get => (bool)GetValue(ShowPeakLineProperty);
        set => SetValue(ShowPeakLineProperty, value);
    }

    public bool ShowAxisLabels
    {
        get => (bool)GetValue(ShowAxisLabelsProperty);
        set => SetValue(ShowAxisLabelsProperty, value);
    }

    public Brush? AxisLabelBrush
    {
        get => (Brush?)GetValue(AxisLabelBrushProperty);
        set => SetValue(AxisLabelBrushProperty, value);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 8 || height <= 8)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0.1)
            dpi = 1.0;

        var reserveAxis = ShowAxisLabels && AxisLabelBrush is not null && width >= 110 && height >= 42;
        var rightPad = reserveAxis ? 24.0 : 4.5;
        var plotRight = Math.Max(4.0, width - rightPad);

        // 1. Horizontal reference hairlines (DPI-snapped)
        if (ShowGridLines && GridLineBrush is not null)
        {
            var stroke = Math.Max(1.0 / dpi, Math.Round(1.0 * dpi) / dpi);
            var gridPen = new Pen(GridLineBrush, stroke) { DashStyle = GridDash };
            gridPen.Freeze();

            var countLines = Math.Clamp(GridLineCount, 1, 3);
            if (countLines == 1)
            {
                DrawGridLine(dc, gridPen, 50.0, plotRight, height, dpi);
            }
            else
            {
                DrawGridLine(dc, gridPen, 75.0, plotRight, height, dpi);
                DrawGridLine(dc, gridPen, 50.0, plotRight, height, dpi);
                DrawGridLine(dc, gridPen, 25.0, plotRight, height, dpi);
            }

            if (reserveAxis && AxisLabelBrush is not null)
            {
                DrawAxisTick(dc, "100", MapY(100.0, height), width, AxisLabelBrush, dpi, alignTop: true);
                DrawAxisTick(dc, "50", MapY(50.0, height), width, AxisLabelBrush, dpi, alignTop: false);
                if (height >= 64)
                    DrawAxisTick(dc, "0", MapY(0.0, height), width, AxisLabelBrush, dpi, alignBottom: true);
            }
        }

        var values = Values;
        if (values is null || values.Count < 2)
            return;

        var count = values.Count;
        var stepX = Math.Max(1.0, plotRight) / (count - 1);

        var clampedVals = new double[count];
        var pts = new Point[count];
        var peakIdx = 0;
        var peakVal = -1.0;

        for (var i = 0; i < count; i++)
        {
            var v = Math.Clamp(double.IsFinite(values[i]) ? values[i] : 0.0, 0.0, 100.0);
            clampedVals[i] = v;
            pts[i] = new Point(i * stepX, MapY(v, height));
            if (v >= peakVal)
            {
                peakVal = v;
                peakIdx = i;
            }
        }

        // 2. Monotone cubic Hermite tangents (Fritsch-Carlson) so curves stay smooth with zero overshoot
        var secants = new double[count - 1];
        for (var i = 0; i < count - 1; i++)
            secants[i] = (pts[i + 1].Y - pts[i].Y) / stepX;

        var tangents = new double[count];
        tangents[0] = secants[0];
        tangents[count - 1] = secants[count - 2];

        for (var i = 1; i < count - 1; i++)
        {
            if (secants[i - 1] * secants[i] <= 0.0)
            {
                tangents[i] = 0.0;
            }
            else
            {
                tangents[i] = (secants[i - 1] + secants[i]) * 0.5;
            }
        }

        for (var i = 0; i < count - 1; i++)
        {
            if (Math.Abs(secants[i]) < 1e-6)
            {
                tangents[i] = 0.0;
                tangents[i + 1] = 0.0;
            }
            else
            {
                var a = tangents[i] / secants[i];
                var b = tangents[i + 1] / secants[i];
                var h = a * a + b * b;
                if (h > 9.0)
                {
                    var tau = 3.0 / Math.Sqrt(h);
                    tangents[i] = tau * a * secants[i];
                    tangents[i + 1] = tau * b * secants[i];
                }
            }
        }

        var baselineY = MapY(0.0, height) + 1.5;
        var lineGeom = new StreamGeometry();
        StreamGeometry? fillGeom = ShowAreaFill ? new StreamGeometry() : null;

        using (var lineCtx = lineGeom.Open())
        using (var fillCtx = fillGeom?.Open())
        {
            lineCtx.BeginFigure(pts[0], isFilled: false, isClosed: false);
            if (fillCtx is not null)
            {
                fillCtx.BeginFigure(new Point(pts[0].X, baselineY), isFilled: true, isClosed: true);
                fillCtx.LineTo(pts[0], isStroked: false, isSmoothJoin: false);
            }

            var thirdStep = stepX / 3.0;
            for (var i = 0; i < count - 1; i++)
            {
                var p0 = pts[i];
                var p1 = pts[i + 1];
                var ctrl1 = new Point(p0.X + thirdStep, Math.Clamp(p0.Y + tangents[i] * thirdStep, 2.0, baselineY));
                var ctrl2 = new Point(p1.X - thirdStep, Math.Clamp(p1.Y - tangents[i + 1] * thirdStep, 2.0, baselineY));

                lineCtx.BezierTo(ctrl1, ctrl2, p1, isStroked: true, isSmoothJoin: true);
                fillCtx?.BezierTo(ctrl1, ctrl2, p1, isStroked: false, isSmoothJoin: false);
            }

            fillCtx?.LineTo(new Point(pts[count - 1].X, baselineY), isStroked: false, isSmoothJoin: false);
        }

        lineGeom.Freeze();
        fillGeom?.Freeze();

        // 3. Peak horizontal reference hairline (single-channel focus mode)
        if (ShowPeakLine && peakVal > 1.0 && StrokeBrush is SolidColorBrush peakScb)
        {
            var peakStroke = Math.Max(1.0 / dpi, Math.Round(1.0 * dpi) / dpi);
            var peakBrush = new SolidColorBrush(Color.FromArgb(72, peakScb.Color.R, peakScb.Color.G, peakScb.Color.B));
            peakBrush.Freeze();
            var peakPen = new Pen(peakBrush, peakStroke) { DashStyle = PeakDash };
            peakPen.Freeze();

            var peakY = (Math.Round(pts[peakIdx].Y * dpi) + 0.5) / dpi;
            dc.DrawLine(peakPen, new Point(0, peakY), new Point(plotRight, peakY));
        }

        // 4. Translucent area wash
        if (fillGeom is not null && StrokeBrush is SolidColorBrush scb)
        {
            var topAlpha = (byte)Math.Clamp(Math.Round(Math.Clamp(AreaOpacity, 0.04, 0.45) * 255.0), 8, 120);
            var grad = new LinearGradientBrush(
                Color.FromArgb(topAlpha, scb.Color.R, scb.Color.G, scb.Color.B),
                Color.FromArgb(0, scb.Color.R, scb.Color.G, scb.Color.B),
                new Point(0, 0),
                new Point(0, 1));
            grad.Freeze();
            dc.DrawGeometry(grad, null, fillGeom);
        }

        // 5. Primary trace stroke
        var pen = new Pen(StrokeBrush, Math.Clamp(StrokeThickness, 0.8, 3.0))
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        if (IsDashed)
            pen.DashStyle = SeriesDash;
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeom);

        // 6. Subtle peak node indicator (when not the same point as the live endpoint)
        if (ShowPeakLine && peakVal > 1.0 && peakIdx < count - 1)
        {
            var peakPt = pts[peakIdx];
            if (StrokeBrush is SolidColorBrush pScb)
            {
                var ring = new SolidColorBrush(Color.FromArgb(145, pScb.Color.R, pScb.Color.G, pScb.Color.B));
                ring.Freeze();
                dc.DrawEllipse(ring, null, peakPt, 2.0, 2.0);
            }
        }

        // 7. Live endpoint beacon
        if (ShowEndpointDot)
        {
            var last = pts[count - 1];
            if (StrokeBrush is SolidColorBrush dotScb)
            {
                var halo = new SolidColorBrush(Color.FromArgb(56, dotScb.Color.R, dotScb.Color.G, dotScb.Color.B));
                halo.Freeze();
                dc.DrawEllipse(halo, null, last, 4.0, 4.0);
            }
            dc.DrawEllipse(StrokeBrush, null, last, 2.1, 2.1);
        }
    }

    private static void DrawGridLine(DrawingContext dc, Pen pen, double value, double plotRight, double height, double dpi)
    {
        var y = (Math.Round(MapY(value, height) * dpi) + 0.5) / dpi;
        dc.DrawLine(pen, new Point(0, y), new Point(plotRight, y));
    }

    private static void DrawAxisTick(
        DrawingContext dc,
        string label,
        double yCenter,
        double totalWidth,
        Brush brush,
        double dpi,
        bool alignTop = false,
        bool alignBottom = false)
    {
        var ft = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            AxisTypeface,
            8.5,
            brush,
            dpi);

        var x = Math.Max(0, totalWidth - ft.Width);
        var y = alignTop
            ? Math.Max(0, yCenter - 2.0)
            : alignBottom
                ? Math.Max(0, yCenter - ft.Height + 2.0)
                : yCenter - ft.Height * 0.5;
        dc.DrawText(ft, new Point(x, y));
    }

    private static double MapY(double value, double height)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, 100.0);
        const double padTop = 4.5;
        const double padBottom = 3.5;
        var usable = Math.Max(1.0, height - padTop - padBottom);
        return padTop + usable * (1.0 - clamped / 100.0);
    }
}
