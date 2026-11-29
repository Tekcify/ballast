using System.Windows;
using Ballast.Platform;
using Ballast.UI;
using Microsoft.Win32;

namespace Ballast;

public partial class App : Application
{
    private const string MutexName = @"Local\Tekcify.Ballast";
    private const string OpenEventName = @"Local\Tekcify.Ballast.Open";

    private Mutex? _single;
    private EventWaitHandle? _openSignal;
    private MonitorViewModel? _monitor;
    private PanelWindow? _panel;
    private HeadsUpWindow? _headsUp;
    private TrayIcon? _tray;
    private const int RenderThreadFailed = unchecked((int)0x88980406);
    private readonly Queue<DateTime> _recentErrors = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        WatchForCrashes();

        // A short-lived copy started by Quitter to send Ctrl+C to a console app.
        if (args.Contains(ConsoleInterrupt.Flag))
        {
            Shutdown(ConsoleInterrupt.RunHelper(args));
            return;
        }

        var diagnostic = Array.IndexOf(args, "--diagnostic");
        if (diagnostic >= 0)
        {
            var mode = diagnostic + 1 < args.Length ? args[diagnostic + 1] : "snapshot";
            Theme.Apply(this);
            _ = RunDiagnosticAsync(mode);
            return;
        }

        _single = new Mutex(true, MutexName, out var first);
        if (!first && args.Contains(UpdatedFlag)) first = WaitForPreviousCopy(_single);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(OpenEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
            }
            Shutdown();
            return;
        }

        Theme.Apply(this);
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            Theme.Apply(this);
            _tray?.Update();
        });

        Directory.CreateDirectory(Probes.DataFolder);
        var settings = Settings.Load(SettingsViewModel.SettingsPath);
        _monitor = new MonitorViewModel(settings);
        _panel = new PanelWindow(_monitor);
        _headsUp = new HeadsUpWindow(_monitor);
        _tray = new TrayIcon(_monitor);

        _monitor.IsHeadsUpVisible = () => _headsUp.IsAlertVisible;
        _monitor.Sampled += () => _tray.Update();
        _monitor.TrayChanged += () => _tray.Update();
        _monitor.OpenPaneRequested += pane => _panel.Open(pane);
        _monitor.HeadsUpRequested += decision =>
        {
            if (decision == HeadsUpDecision.Present && !_panel.IsVisible) _headsUp.Present();
            else if (decision == HeadsUpDecision.Recover) _headsUp.Recover();
        };
        _headsUp.OpenRequested += pane => _panel.Open(pane);
        _panel.QuitRequested += Quit;
        _tray.QuitRequested += Quit;
        _tray.ToggleRequested += () => _panel.Toggle();
        _tray.OpenRequested += pane => _panel.Open(pane);
        _tray.UpdateRequested += () => _ = _monitor.Updates.InstallAsync();
        _monitor.Updates.Announced += release => _tray.Announce(release);
        _monitor.Updates.RestartRequested += Restart;
        _monitor.Updates.PropertyChanged += (_, _) => _tray.ShowUpdate(_monitor.Updates.HasUpdate ? _monitor.Updates.ButtonText : null);

        _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, OpenEventName);
        var signal = _openSignal;
        ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.BeginInvoke(() => _panel.Open()), null, -1, false);

        if (!settings.StartAtLoginDecided && StartupItem.IsInstalledCopy)
        {
            try
            {
                StartupItem.SetEnabled(true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
            }
            settings.StartAtLoginDecided = true;
            settings.Save(SettingsViewModel.SettingsPath);
        }

        _monitor.Start();
        _monitor.Updates.Start();
        if (!args.Contains("--background"))
        {
            Dispatcher.BeginInvoke(async () =>
            {
                await _monitor.SampleAsync();
                _panel.Open();
                if (args.Contains(UpdatedFlag))
                    _monitor.ShowToast($"Updated to Ballast {_monitor.Updates.CurrentLabel}.", ToastTone.Good);
            });
        }

        var autoScan = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        autoScan.Tick += (_, _) =>
        {
            autoScan.Interval = TimeSpan.FromHours(1);
            _monitor.Storage.MaybeAutoScan();
        };
        autoScan.Start();
    }

    private void WatchForCrashes()
    {
        CrashLog.Folder = Probes.DataFolder;

        DispatcherUnhandledException += (_, e) =>
        {
            CrashLog.Write("ui", e.Exception);
            e.Handled = true;
            if (e.Exception is System.Runtime.InteropServices.COMException { HResult: RenderThreadFailed })
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            if (TooManyErrors()) Quit();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) CrashLog.Write("fatal", ex);
            try
            {
                _tray?.Dispose();
            }
            catch (Exception)
            {
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("task", e.Exception);
            e.SetObserved();
        };

        try
        {
            System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
            System.Windows.Forms.Application.ThreadException += (_, e) =>
            {
                CrashLog.Write("tray", e.Exception);
                if (TooManyErrors()) Dispatcher.BeginInvoke(Quit);
            };
        }
        catch (InvalidOperationException)
        {
        }
    }

    private bool TooManyErrors()
    {
        var now = DateTime.UtcNow;
        lock (_recentErrors)
        {
            _recentErrors.Enqueue(now);
            while (_recentErrors.Count > 0 && now - _recentErrors.Peek() > TimeSpan.FromMinutes(1)) _recentErrors.Dequeue();
            return _recentErrors.Count > 30;
        }
    }

    private const string UpdatedFlag = "--updated";

    private static bool WaitForPreviousCopy(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromSeconds(20));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private void Restart()
    {
        var exe = Platform.Updater.ExePath;
        _tray?.Dispose();
        _tray = null;
        try
        {
            _single?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        if (exe is not null)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, UpdatedFlag) { UseShellExecute = false });
        }
        Shutdown();
    }

    private void Quit()
    {
        _tray?.Dispose();
        _tray = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _openSignal?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }

    private async Task RunDiagnosticAsync(string mode)
    {
        var code = await Diagnostics.RunAsync(mode, this);
        Shutdown(code);
    }
}
