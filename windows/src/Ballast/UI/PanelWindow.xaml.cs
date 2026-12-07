using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ballast.UI;

public partial class PanelWindow : Window
{
    private readonly MemoryView _memory;
    private readonly StorageView _storage;
    private readonly SettingsView _settings;
    private readonly AppsView _apps;
    private readonly AnalyzeView _analyze;
    private readonly BatteryView _battery;
    private readonly MonitorViewModel _monitor;
    private DateTime _hiddenAt = DateTime.MinValue;
    private DateTime _openedAt = DateTime.MinValue;
    private bool _placed;

    public PanelWindow(MonitorViewModel monitor)
    {
        InitializeComponent();
        DataContext = monitor;
        _memory = new MemoryView { DataContext = monitor };
        _storage = new StorageView { DataContext = monitor.Storage };
        _settings = new SettingsView { DataContext = monitor.Preferences };
        _apps = new AppsView { DataContext = monitor.Apps };
        _analyze = new AnalyzeView { DataContext = monitor.Analyze };
        _battery = new BatteryView { DataContext = monitor.Battery };
        _monitor = monitor;
        ShowPane(Pane.Memory);

        SourceInitialized += (_, _) => WindowStyling.Apply(this, noActivate: false);
        Deactivated += (_, _) => OnDeactivated();
        SizeChanged += (_, _) => { if (IsVisible) Place(); };
        PreviewKeyDown += (_, e) => OnShortcut(monitor, e);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                HideNow();
                e.Handled = true;
            }
        };
    }

    public event Action? QuitRequested;

    private void OnShortcut(MonitorViewModel monitor, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F5)
        {
            monitor.Refresh.Execute(null);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (key is >= Key.D1 and <= Key.D6 or >= Key.NumPad1 and <= Key.NumPad6)
        {
            var number = key >= Key.NumPad1 ? key - Key.NumPad1 : key - Key.D1;
            var panes = VisiblePanes();
            if (number < panes.Count) ShowPane(panes[number]);
            e.Handled = true;
            return;
        }
        switch (key)
        {
            case Key.F:
                ShowPane(Pane.Memory);
                Dispatcher.BeginInvoke(_memory.FocusFilter, System.Windows.Threading.DispatcherPriority.Input);
                break;
            case Key.R when CurrentPane == Pane.Storage:
                if (monitor.Storage.Scan.CanExecute(null)) monitor.Storage.Scan.Execute(null);
                break;
            case Key.R:
                monitor.Refresh.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    public Pane CurrentPane { get; private set; }

    private List<Pane> VisiblePanes() =>
        Enum.GetValues<Pane>().Where(p => p != Pane.Battery || _monitor.Battery.Available).ToList();

    public bool JustHidden => DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(350);

    public void ShowPane(Pane pane)
    {
        CurrentPane = pane;
        Host.Content = pane switch
        {
            Pane.Storage => _storage,
            Pane.Apps => _apps,
            Pane.Analyze => _analyze,
            Pane.Battery => _battery,
            Pane.Settings => _settings,
            _ => _memory,
        };
        if (pane == Pane.Apps) _monitor.Apps.EnsureLoaded();
        if (pane == Pane.Analyze) _monitor.Analyze.EnsureLoaded();
        if (pane == Pane.Settings) _monitor.Preferences.Gate.Refresh();
        var tab = pane switch
        {
            Pane.Storage => StorageTab,
            Pane.Apps => AppsTab,
            Pane.Analyze => AnalyzeTab,
            Pane.Battery => BatteryTab,
            Pane.Settings => SettingsTab,
            _ => MemoryTab,
        };
        if (tab.IsChecked != true) tab.IsChecked = true;
        Scroller.ScrollToTop();
    }

    public void Open(Pane? pane = null)
    {
        if (pane is { } p) ShowPane(p);
        _openedAt = DateTime.UtcNow;
        if (!IsVisible) Show();
        Place();
        BringForward();
    }

    private void BringForward()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) Platform.Native.SetForegroundWindow(hwnd);
        Activate();
        Focus();
    }

    private void OnDeactivated()
    {
        if (DateTime.UtcNow - _openedAt < TimeSpan.FromMilliseconds(600))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible && !IsActive) BringForward();
            }, System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        HideNow();
    }

    public void Toggle()
    {
        if (IsVisible) HideNow();
        else if (!JustHidden) Open();
    }

    public void HideNow()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        Hide();
    }

    private void Place()
    {
        var area = WindowStyling.WorkAreaInDips(this);
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
        _placed = true;
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string name } && Enum.TryParse<Pane>(name, out var pane)) ShowPane(pane);
    }

    private void OnQuit(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();

    public bool HasBeenPlaced => _placed;
}

internal static class WindowStyling
{
    public static void Apply(Window window, bool noActivate)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;

        var round = Platform.Native.DwmwcpRound;
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaWindowCornerPreference, ref round, sizeof(int));

        var dark = Theme.IsDark ? 1 : 0;
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        var stroke = (window.TryFindResource("Stroke") as SolidColorBrush)?.Color ?? Colors.Gray;
        var colorRef = stroke.R | (stroke.G << 8) | (stroke.B << 16);
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaBorderColor, ref colorRef, sizeof(int));

        var style = (long)Platform.Native.GetWindowLongPtr(hwnd, Platform.Native.GwlExStyle);
        style |= Platform.Native.WsExToolWindow;
        if (noActivate) style |= Platform.Native.WsExNoActivate;
        Platform.Native.SetWindowLongPtr(hwnd, Platform.Native.GwlExStyle, (nint)style);
    }

    public static void ApplyFrame(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        var dark = Theme.IsDark ? 1 : 0;
        Platform.Native.DwmSetWindowAttribute(hwnd, Platform.Native.DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    public static Rect WorkAreaInDips(Window window)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var area = screen.WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(window);
        return new Rect(area.Left / dpi.DpiScaleX, area.Top / dpi.DpiScaleY, area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
    }
}
