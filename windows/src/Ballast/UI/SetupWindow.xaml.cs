using System.Windows;
using System.Windows.Interop;
using Ballast.Platform;

namespace Ballast.UI;

public enum SetupChoice
{
    Cancel,
    RunOnce,
    Installed,
}

public partial class SetupWindow : Window
{
    private bool _busy;

    public SetupWindow(bool updating)
    {
        InitializeComponent();
        if (updating)
        {
            Heading.Text = "Update Ballast";
            InstallButton.Content = "Update";
            Body.Text = "This copy is newer than the one installed. Updating replaces it and keeps your settings.";
        }
        SourceInitialized += (_, _) => WindowStyling.ApplyFrame(this);
        Closing += (_, e) => e.Cancel = _busy;
        Loaded += (_, _) =>
        {
            Activate();
            InstallButton.Focus();
        };
    }

    public SetupChoice Choice { get; private set; } = SetupChoice.Cancel;

    private void OnRun(object sender, RoutedEventArgs e)
    {
        Choice = SetupChoice.RunOnce;
        Close();
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        _busy = true;
        InstallButton.IsEnabled = false;
        RunButton.IsEnabled = false;
        Problem.Visibility = Visibility.Collapsed;
        var label = InstallButton.Content;
        InstallButton.Content = "Installing…";
        try
        {
            await Task.Run(Installer.Install);
            Choice = SetupChoice.Installed;
            _busy = false;
            Close();
        }
        catch (Exception ex)
        {
            CrashLog.Write("install", ex);
            _busy = false;
            Problem.Text = "Couldn't install: " + ex.Message + " You can still run it without installing.";
            Problem.Visibility = Visibility.Visible;
            InstallButton.Content = label;
            InstallButton.IsEnabled = true;
            RunButton.IsEnabled = true;
        }
    }
}
