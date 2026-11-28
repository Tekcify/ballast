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

    private void OnFilterKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Filter.Text.Length == 0) return;
        Filter.Clear();
        e.Handled = true;
    }
}
