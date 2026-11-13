using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ballast.UI;

public partial class StorageWindow : Window
{
    private static StorageWindow? _open;
    private readonly StorageManagerViewModel _model;

    private StorageWindow(StorageViewModel storage)
    {
        InitializeComponent();
        _model = new StorageManagerViewModel(storage);
        DataContext = _model;
        SourceInitialized += (_, _) => StyleTitleBar();
        Closed += (_, _) => _model.Dispose();
        PreviewKeyDown += OnWindowKey;
        Loaded += (_, _) => GroupList.Focus();
    }

    public static void Open(StorageViewModel storage)
    {
        if (_open is null)
        {
            _open = new StorageWindow(storage);
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    private void StyleTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var dark = Theme.IsDark ? 1 : 0;
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        var stroke = (TryFindResource("Stroke") as SolidColorBrush)?.Color ?? Colors.Gray;
        var colorRef = stroke.R | (stroke.G << 8) | (stroke.B << 16);
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaBorderColor, ref colorRef, sizeof(int));
    }

    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchField.Focus();
            SearchField.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _model.Confirming)
        {
            _model.Cancel.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _model.Query.Length > 0)
        {
            _model.Query = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down && Results.IsVisible)
        {
            FocusResults();
            e.Handled = true;
        }
    }

    private void OnResultsKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None) return;
        _model.ToggleEntry(Results.SelectedItem as IStorageEntry);
        e.Handled = true;
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: IStorageEntry entry })
        {
            _model.ToggleEntry(entry);
            e.Handled = true;
        }
    }

    private void FocusResults()
    {
        if (Results.SelectedItem is null)
        {
            Results.SelectedItem = _model.Entries.FirstOrDefault(entry => !entry.IsHeader);
        }
        if (Results.SelectedItem is { } selected)
        {
            Results.ScrollIntoView(selected);
            Results.UpdateLayout();
            (Results.ItemContainerGenerator.ContainerFromItem(selected) as ListBoxItem)?.Focus();
        }
    }

    private void OnSortButtonKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down || (e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            SortPopup.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSortOpened(object? sender, EventArgs e)
    {
        SortList.SelectedItem = _model.Sort;
        SortList.UpdateLayout();
        if (SortList.ItemContainerGenerator.ContainerFromItem(_model.Sort) is ListBoxItem item) item.Focus();
        else SortList.Focus();
    }

    private void OnSortClosed(object? sender, EventArgs e)
    {
        if (SortList.IsKeyboardFocusWithin || Keyboard.FocusedElement is null) SortButton.Focus();
    }

    private void OnSortListKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
            case Key.Space:
                CommitSort();
                e.Handled = true;
                break;
            case Key.Escape:
            case Key.Tab:
                SortPopup.IsOpen = false;
                SortButton.Focus();
                e.Handled = true;
                break;
        }
    }

    private void OnSortOptionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: SortOption option })
        {
            SortList.SelectedItem = option;
            CommitSort();
            e.Handled = true;
        }
    }

    private void CommitSort()
    {
        if (SortList.SelectedItem is SortOption option) _model.Sort = option;
        SortPopup.IsOpen = false;
        SortButton.Focus();
    }
}
