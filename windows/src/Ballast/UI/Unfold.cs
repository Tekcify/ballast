using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Animation;

namespace Ballast.UI;

/// <summary>
/// Reveals its child from the top edge as it opens: the child is laid out at full
/// height and clipped, so the detail is uncovered in place rather than squashed or
/// flown in over the row above. Mirrors the Mac's height unfold and its curve. A row
/// that is already open when it first appears shows at once, with no replay.
/// </summary>
public sealed class Unfold : Decorator
{
    private static readonly Duration Length = new(TimeSpan.FromMilliseconds(360));
    private static readonly KeySpline Curve = new(0.3, 0, 0.1, 1);

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(Unfold), new PropertyMetadata(false, (d, e) => ((Unfold)d).Animate((bool)e.NewValue)));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(Unfold),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure,
            (d, e) => { if (((Unfold)d).Child is { } child) child.Opacity = (double)e.NewValue; }));

    public Unfold()
    {
        ClipToBounds = true;
        Loaded += (_, _) => Snap();
    }

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>0 closed, 1 open.</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    private void Snap()
    {
        BeginAnimation(ProgressProperty, null);
        Progress = IsOpen ? 1 : 0;
    }

    private void Animate(bool open)
    {
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            Snap();
            return;
        }
        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(open ? 1 : 0, KeyTime.FromTimeSpan(Length.TimeSpan), Curve));
        animation.Completed += (_, _) => { if (IsOpen == open) Snap(); };
        BeginAnimation(ProgressProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null) return default;
        Child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        var full = Child.DesiredSize;
        return new Size(full.Width, full.Height * Progress);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        Child?.Arrange(new Rect(0, 0, arrangeSize.Width, Child.DesiredSize.Height));
        return arrangeSize;
    }
}

/// <summary>Multiplies a number by the parameter, such as an unfold's progress into a chevron's angle.</summary>
public sealed class Times : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Convert.ToDouble(value, CultureInfo.InvariantCulture) * System.Convert.ToDouble(parameter, CultureInfo.InvariantCulture);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
