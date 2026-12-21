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
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(96, 205, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(SparklineChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 96, 205, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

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

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 4 || height <= 4)
            return;

        var values = Values;
        if (values is null || values.Count < 2)
            return;

        var count = values.Count;
        var stepX = width / (count - 1);

        var lineGeom = new StreamGeometry();
        var fillGeom = new StreamGeometry();

        using (var lineCtx = lineGeom.Open())
        using (var fillCtx = fillGeom.Open())
        {
            var firstY = MapY(values[0], height);
            lineCtx.BeginFigure(new Point(0, firstY), isFilled: false, isClosed: false);
            fillCtx.BeginFigure(new Point(0, height), isFilled: true, isClosed: true);
            fillCtx.LineTo(new Point(0, firstY), isStroked: false, isSmoothJoin: false);

            for (var i = 1; i < count; i++)
            {
                var pt = new Point(i * stepX, MapY(values[i], height));
                lineCtx.LineTo(pt, isStroked: true, isSmoothJoin: true);
                fillCtx.LineTo(pt, isStroked: false, isSmoothJoin: false);
            }

            fillCtx.LineTo(new Point(width, height), isStroked: false, isSmoothJoin: false);
        }

        lineGeom.Freeze();
        fillGeom.Freeze();

        dc.DrawGeometry(FillBrush, null, fillGeom);

        var pen = new Pen(StrokeBrush, 1.6)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeom);
    }

    private static double MapY(double value, double height)
    {
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, 100.0);
        const double pad = 2.0;
        var usable = Math.Max(1.0, height - pad * 2);
        return pad + usable * (1.0 - clamped / 100.0);
    }
}
