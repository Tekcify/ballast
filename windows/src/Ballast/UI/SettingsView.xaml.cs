using System.Windows.Threading;

namespace Ballast.UI;

public partial class SettingsView
{
    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is SettingsViewModel old) old.ChecksRequested -= ShowChecks;
            if (e.NewValue is SettingsViewModel fresh) fresh.ChecksRequested += ShowChecks;
        };
    }

    /// <summary>After the pane switch has laid out and scrolled to the top, scroll the checkup into sight.</summary>
    private void ShowChecks() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            ChecksHeader.BringIntoView(new System.Windows.Rect(0, 0, ChecksHeader.ActualWidth, 320)));
}
