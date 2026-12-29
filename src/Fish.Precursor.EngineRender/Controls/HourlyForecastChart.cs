using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Fish.Precursor.EngineRender.Controls;

public sealed record HourlyChartPoint(
    string TimeLabel,
    double TemperatureValue,
    string TemperatureLabel,
    int PrecipitationProbability);

/// <summary>
/// Renders an upcoming hourly temperature spline with subtle rain-chance columns
/// and crisp tabular time/temperature labels directly via DrawingContext.
/// </summary>
public sealed class HourlyForecastChart : FrameworkElement
{
    private static readonly Typeface LabelTypeface = new(
        new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.Medium,
        FontStretches.Normal);

    private static readonly Typeface TempTypeface = new(
        new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items),
        typeof(IReadOnlyList<HourlyChartPoint>),
        typeof(HourlyForecastChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush),
        typeof(Brush),
        typeof(HourlyForecastChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(125, 211, 252)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush),
        typeof(Brush),
        typeof(HourlyForecastChart),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MutedTextBrushProperty = DependencyProperty.Register(
        nameof(MutedTextBrush),
        typeof(Brush),
        typeof(HourlyForecastChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RainBrushProperty = DependencyProperty.Register(
        nameof(RainBrush),
        typeof(Brush),
        typeof(HourlyForecastChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(96, 189, 255)), FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<HourlyChartPoint>? Items
    {
        get => (IReadOnlyList<HourlyChartPoint>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    public Brush MutedTextBrush
    {
        get => (Brush)GetValue(MutedTextBrushProperty);
        set => SetValue(MutedTextBrushProperty, value);
    }

    public Brush RainBrush
    {
        get => (Brush)GetValue(RainBrushProperty);
        set => SetValue(RainBrushProperty, value);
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
        var items = Items;
        if (w <= 24 || h <= 36 || items is null || items.Count < 2)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0)
            dpi = 1.0;

        var count = items.Count;
        var padX = 16.0;
        var usableW = Math.Max(10.0, w - padX * 2.0);
        var stepX = usableW / (count - 1);

        var compact = h < 66.0;
        var topLabelZone = compact ? 13.0 : 16.0;
        var bottomLabelZone = compact ? 12.0 : 14.0;
        var curveTop = topLabelZone + (compact ? 4.0 : 6.0);
        var curveBottom = Math.Max(curveTop + 8.0, h - bottomLabelZone - (compact ? 3.0 : 4.0));
        var curveH = curveBottom - curveTop;

        var minT = items.Min(p => p.TemperatureValue);
        var maxT = items.Max(p => p.TemperatureValue);
        var span = Math.Max(2.0, maxT - minT);

        var pts = new Point[count];
        for (var i = 0; i < count; i++)
        {
            var x = padX + i * stepX;
            var norm = (items[i].TemperatureValue - minT) / span;
            var y = curveBottom - norm * curveH;
            pts[i] = new Point(x, y);
        }

        // 1. Subtle rain probability columns along baseline (only for notable >= 20% probability)
        var rainColor = RainBrush is SolidColorBrush rscb ? rscb.Color : Color.FromRgb(96, 189, 255);
        var rainFill = new SolidColorBrush(Color.FromArgb(62, rainColor.R, rainColor.G, rainColor.B));
        rainFill.Freeze();

        var maxRainBarH = Math.Min(16.0, curveH * 0.55);
        for (var i = 0; i < count; i++)
        {
            var p = items[i].PrecipitationProbability;
            if (p < 20)
                continue;

            var barH = Math.Max(3.0, maxRainBarH * (Math.Clamp(p, 0, 100) / 100.0));
            dc.DrawRoundedRectangle(
                rainFill,
                null,
                new Rect(pts[i].X - 2.5, curveBottom - barH, 5.0, barH),
                2.0,
                2.0);
        }

        // 2. Smooth cubic Bezier curve + delicate gradient wash
        var lineGeom = new StreamGeometry();
        var fillGeom = new StreamGeometry();

        using (var lineCtx = lineGeom.Open())
        using (var fillCtx = fillGeom.Open())
        {
            lineCtx.BeginFigure(pts[0], isFilled: false, isClosed: false);
            fillCtx.BeginFigure(new Point(pts[0].X, curveBottom), isFilled: true, isClosed: true);
            fillCtx.LineTo(pts[0], isStroked: false, isSmoothJoin: false);

            for (var i = 1; i < count; i++)
            {
                var prev = pts[i - 1];
                var curr = pts[i];
                var midX = (prev.X + curr.X) * 0.5;
                var c1 = new Point(midX, prev.Y);
                var c2 = new Point(midX, curr.Y);

                lineCtx.BezierTo(c1, c2, curr, isStroked: true, isSmoothJoin: true);
                fillCtx.BezierTo(c1, c2, curr, isStroked: false, isSmoothJoin: false);
            }

            fillCtx.LineTo(new Point(pts[count - 1].X, curveBottom), isStroked: false, isSmoothJoin: false);
        }

        lineGeom.Freeze();
        fillGeom.Freeze();

        if (LineBrush is SolidColorBrush lscb)
        {
            var wash = new LinearGradientBrush(
                Color.FromArgb(44, lscb.Color.R, lscb.Color.G, lscb.Color.B),
                Color.FromArgb(0, lscb.Color.R, lscb.Color.G, lscb.Color.B),
                new Point(0, 0),
                new Point(0, 1));
            wash.Freeze();
            dc.DrawGeometry(wash, null, fillGeom);
        }

        var pen = new Pen(LineBrush, 1.7)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeom);

        // 3. Nodes + adaptive non-overlapping labels
        var labelStride = stepX < 36.0 ? 2 : 1;
        for (var i = 0; i < count; i++)
        {
            var isFirst = i == 0;
            var isLast = i == count - 1;
            var showLabel = isFirst || isLast || (i % labelStride == 0 && (count - 1 - i) >= labelStride);

            dc.DrawEllipse(LineBrush, null, pts[i], isFirst ? 2.6 : 1.9, isFirst ? 2.6 : 1.9);

            if (!showLabel)
                continue;

            var tempFt = new FormattedText(
                items[i].TemperatureLabel,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                TempTypeface,
                10.0,
                TextBrush,
                dpi);

            var tempX = Math.Clamp(pts[i].X - tempFt.Width * 0.5, 0, Math.Max(0, w - tempFt.Width));
            var tempY = Math.Max(0, Math.Min(pts[i].Y - tempFt.Height - 4.0, topLabelZone - tempFt.Height + 2.0));
            dc.DrawText(tempFt, new Point(tempX, tempY));

            var timeFt = new FormattedText(
                items[i].TimeLabel,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                9.5,
                MutedTextBrush,
                dpi);

            var timeX = Math.Clamp(pts[i].X - timeFt.Width * 0.5, 0, Math.Max(0, w - timeFt.Width));
            var timeY = Math.Max(curveBottom + 2.0, h - timeFt.Height);
            dc.DrawText(timeFt, new Point(timeX, timeY));
        }
    }
}
