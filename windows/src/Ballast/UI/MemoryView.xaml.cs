using System.Windows;
using System.Windows.Input;

namespace Ballast.UI;

public partial class MemoryView
{
    public MemoryView() => InitializeComponent();

    public void FocusFilter()
    {
        Filter.Focus();
        Filter.SelectAll();
    }

    private HeavySection? Heavy => (DataContext as MonitorViewModel)?.Heavy;

    private void OnHeavyEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HeavyEntry entry }) Heavy?.Hover(entry);
    }

    private void OnHeavyLeave(object sender, MouseEventArgs e) => Heavy?.Leave();

    private void OnHeavyLineEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HeavyEntry entry }) entry.Engage(true);
    }

    /// <summary>
    /// The slot stays open while keyboard focus is on the row, but focus a click left
    /// behind doesn't hold it open: as on the Mac, the pointer leaving closes it.
    /// </summary>
    private void OnHeavyLineLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HeavyEntry entry } line) entry.Engage(line.IsKeyboardFocusWithin && FromKeyboard);
    }

    private void OnHeavyLineFocus(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HeavyEntry entry } line) entry.Engage(line.IsMouseOver || ((bool)e.NewValue && FromKeyboard));
    }

    private static bool FromKeyboard => InputManager.Current.MostRecentInputDevice is KeyboardDevice;

    private void OnHeavyToggle(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HeavyEntry entry }) Heavy?.Toggle(entry);
    }

    private void OnFilterKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Filter.Text.Length == 0) return;
        Filter.Clear();
        e.Handled = true;
    }
}
