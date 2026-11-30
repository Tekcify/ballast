using System.Windows;
using System.Windows.Media;
using Ballast.Core;

namespace Ballast.UI;

public sealed class BatteryChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<BatteryHistory.Point>), typeof(BatteryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<BatteryHistory.Point>? Points
    {
        get => (IReadOnlyList<BatteryHistory.Point>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 100 : availableSize.Width, double.IsNaN(Height) ? 54 : Height);

    protected override void OnRender(DrawingContext dc)
    {
        var points = Points;
        if (points is null || points.Count < 2 || ActualWidth <= 0 || ActualHeight <= 0) return;
        var width = ActualWidth;
        var height = ActualHeight;
        var hairline = TryFindResource("Hairline") as Brush ?? Brushes.Gray;
        var pen = new Pen(hairline, 1);
        foreach (var mark in new[] { 25, 50, 75 })
        {
            var y = height - height * mark / 100.0;
            dc.DrawLine(pen, new Point(0, y), new Point(width, y));
        }

        var start = points[0].At;
        var span = Math.Max((points[^1].At - start).TotalSeconds, 1);
        Point At(BatteryHistory.Point p) => new(width * (p.At - start).TotalSeconds / span, height - height * p.Percent / 100.0);

        var figure = new PathFigure { StartPoint = At(points[0]) };
        for (var i = 1; i < points.Count; i++) figure.Segments.Add(new LineSegment(At(points[i]), true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        var line = new Pen(Palette.AppMemory, 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, line, geometry);
    }
}
