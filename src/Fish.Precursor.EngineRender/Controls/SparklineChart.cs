using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

public sealed class SparklineChart : FrameworkElement
{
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

    public static readonly DependencyProperty ShowEndpointDotProperty = DependencyProperty.Register(
        nameof(ShowEndpointDot),
        typeof(bool),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public bool ShowEndpointDot
    {
        get => (bool)GetValue(ShowEndpointDotProperty);
        set => SetValue(ShowEndpointDotProperty, value);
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
        if (width <= 6 || height <= 6)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0.1)
            dpi = 1.0;

        if (ShowGridLines && GridLineBrush is not null)
        {
            var stroke = Math.Max(1.0 / dpi, Math.Round(1.0 * dpi) / dpi);
            var gridPen = new Pen(GridLineBrush, stroke) { DashStyle = DashStyles.Dot };
            gridPen.Freeze();
            var midY = (Math.Round(MapY(50.0, height) * dpi) + 0.5) / dpi;
            dc.DrawLine(gridPen, new Point(0, midY), new Point(width, midY));
        }

        var values = Values;
        if (values is null || values.Count < 2)
            return;

        var count = values.Count;
        var rightPad = 4.0;
        var usableWidth = Math.Max(2.0, width - rightPad);
        var stepX = usableWidth / (count - 1);

        var pts = new Point[count];
        for (var i = 0; i < count; i++)
            pts[i] = new Point(i * stepX, MapY(values[i], height));

        var lineGeom = new StreamGeometry();
        StreamGeometry? fillGeom = ShowAreaFill ? new StreamGeometry() : null;

        using (var lineCtx = lineGeom.Open())
        using (var fillCtx = fillGeom?.Open())
        {
            lineCtx.BeginFigure(pts[0], isFilled: false, isClosed: false);
            if (fillCtx is not null)
            {
                fillCtx.BeginFigure(new Point(pts[0].X, height), isFilled: true, isClosed: true);
                fillCtx.LineTo(pts[0], isStroked: false, isSmoothJoin: false);
            }

            for (var i = 1; i < count; i++)
            {
                var prev = pts[i - 1];
                var curr = pts[i];
                var midX = (prev.X + curr.X) * 0.5;
                var ctrl1 = new Point(midX, prev.Y);
                var ctrl2 = new Point(midX, curr.Y);

                lineCtx.BezierTo(ctrl1, ctrl2, curr, isStroked: true, isSmoothJoin: true);
                fillCtx?.BezierTo(ctrl1, ctrl2, curr, isStroked: false, isSmoothJoin: false);
            }

            fillCtx?.LineTo(new Point(pts[count - 1].X, height), isStroked: false, isSmoothJoin: false);
        }

        lineGeom.Freeze();
        fillGeom?.Freeze();

        if (fillGeom is not null && StrokeBrush is SolidColorBrush scb)
        {
            var grad = new LinearGradientBrush(
                Color.FromArgb(34, scb.Color.R, scb.Color.G, scb.Color.B),
                Color.FromArgb(0, scb.Color.R, scb.Color.G, scb.Color.B),
                new Point(0, 0),
                new Point(0, 1));
            grad.Freeze();
            dc.DrawGeometry(grad, null, fillGeom);
        }

        var pen = new Pen(StrokeBrush, Math.Clamp(StrokeThickness, 0.8, 3.0))
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeom);

        if (ShowEndpointDot)
        {
            var last = pts[count - 1];
            if (StrokeBrush is SolidColorBrush dotScb)
            {
                var halo = new SolidColorBrush(Color.FromArgb(52, dotScb.Color.R, dotScb.Color.G, dotScb.Color.B));
                halo.Freeze();
                dc.DrawEllipse(halo, null, last, 3.5, 3.5);
            }
            dc.DrawEllipse(StrokeBrush, null, last, 1.9, 1.9);
        }
    }

    private static double MapY(double value, double height)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, 100.0);
        const double padTop = 4.0;
        const double padBottom = 3.0;
        var usable = Math.Max(1.0, height - padTop - padBottom);
        return padTop + usable * (1.0 - clamped / 100.0);
    }
}
