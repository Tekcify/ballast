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
