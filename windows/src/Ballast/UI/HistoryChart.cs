using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;

namespace Ballast.UI;

public sealed class HistoryChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<HistoryPoint>), typeof(HistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPointsChanged));

    public IReadOnlyList<HistoryPoint>? Points
    {
        get => (IReadOnlyList<HistoryPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HistoryChart chart) AutomationProperties.SetName(chart, Describe(chart.Points));
    }

    public static string Describe(IReadOnlyList<HistoryPoint>? points)
    {
        if (points is not { Count: > 0 }) return "Memory history";
        var span = points[^1].At - points[0].At;
        var peak = points.Max(p => p.UsedFraction);
        return $"Memory over the last {Fmt.Duration(span)}. Now {Fmt.Percent(points[^1].UsedFraction)}, peak {Fmt.Percent(peak)}.";
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 100 : availableSize.Width, double.IsNaN(Height) ? 40 : Height);

    protected override void OnRender(DrawingContext dc)
    {
        var points = Points;
        var width = ActualWidth - 3;
        var height = ActualHeight;
        if (points is not { Count: >= 2 } || width <= 0 || height <= 0) return;

        var first = points[0].At;
        var span = Math.Max((points[^1].At - first).TotalSeconds, 1);
        var (lower, upper) = MemoryHistory.Range(points);

        Point Position(HistoryPoint p)
        {
            var value = Math.Clamp((p.UsedFraction - lower) / (upper - lower), 0, 1);
            return new Point(width * (p.At - first).TotalSeconds / span, 3 + (height - 6) * (1 - value));
        }

        for (var i = 1; i < points.Count; i++)
        {
            var a = Position(points[i - 1]);
            var b = Position(points[i]);
            var line = points[i].Pressure == Pressure.Normal ? Palette.AppMemory : Palette.Pressure(points[i].Pressure);

            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(a.X, height), true, true);
                ctx.LineTo(a, false, false);
                ctx.LineTo(b, false, false);
                ctx.LineTo(new Point(b.X, height), false, false);
            }
            area.Freeze();
            dc.DrawGeometry(Palette.Tint(line, 0x29), null, area);

            var pen = new Pen(line, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pen.Freeze();
            dc.DrawLine(pen, a, b);
        }

        var end = Position(points[^1]);
        var dot = points[^1].Pressure == Pressure.Normal ? Palette.AppMemory : Palette.Pressure(points[^1].Pressure);
        dc.DrawEllipse(dot, null, end, 3, 3);
    }
}
