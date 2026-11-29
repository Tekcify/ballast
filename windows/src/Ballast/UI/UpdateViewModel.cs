using System.Diagnostics;
using System.Net.Http;
using System.Windows.Threading;
using Ballast.Platform;

namespace Ballast.UI;

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Failed,
}

public sealed class UpdateViewModel : Observable
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    private readonly MonitorViewModel _monitor;
    private readonly DispatcherTimer _timer;
    private UpdateState _state;
    private UpdateRelease? _release;
    private double _progress;
    private string? _error;

    public UpdateViewModel(MonitorViewModel monitor)
    {
        _monitor = monitor;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = Every;
            if (_monitor.Settings.CheckForUpdates) await CheckAsync(manual: false);
        };
        Check = new Command(() => _ = CheckAsync(manual: true), _ => !IsWorking);
        Install = new Command(() => _ = InstallAsync(), _ => HasUpdate && !IsWorking);
    }

    public event Action<UpdateRelease>? Announced;
    public event Action? RestartRequested;

    public Command Check { get; }
    public Command Install { get; }

    public UpdateState State
    {
        get => _state;
        private set
        {
            _state = value;
            Raise(string.Empty);
        }
    }

    public UpdateRelease? Release => _release;
    public bool HasUpdate => _release is not null;
    public bool IsWorking => _state is UpdateState.Checking or UpdateState.Downloading;
    public bool CanInstall => HasUpdate && !IsWorking;
    public string CurrentLabel => UpdateFeed.Label(Updater.Current);

    public string ButtonText => _state == UpdateState.Downloading
        ? $"Updating {Math.Round(_progress * 100)}%"
        : $"Update to {_release?.Label}";

    public string StatusText => _state switch
    {
        UpdateState.Checking => "Checking for updates…",
        UpdateState.UpToDate => $"Ballast {CurrentLabel} is the latest.",
        UpdateState.Available => string.IsNullOrEmpty(_release?.Notes)
            ? $"Ballast {_release?.Label} is out."
            : $"Ballast {_release?.Label} is out. {_release?.Notes}",
        UpdateState.Downloading => $"Downloading {_release?.Label}… {Math.Round(_progress * 100)}%",
        UpdateState.Failed => $"Couldn't update. {_error}",
        _ => $"Ballast {CurrentLabel}",
    };

    public bool CheckAutomatically
    {
        get => _monitor.Settings.CheckForUpdates;
        set
        {
            _monitor.Settings.CheckForUpdates = value;
            _monitor.Preferences.Save();
            Raise();
            if (value && _release is null) _ = CheckAsync(manual: false);
        }
    }

    public void Start()
    {
        Updater.CleanUp();
        _timer.Start();
    }

    public async Task CheckAsync(bool manual)
    {
        if (IsWorking) return;
        if (manual) State = UpdateState.Checking;
        try
        {
            var release = await Updater.CheckAsync(CancellationToken.None);
            _release = release;
            State = release is null ? (manual ? UpdateState.UpToDate : UpdateState.Idle) : UpdateState.Available;
            if (release is not null && _monitor.Settings.AnnouncedUpdate != release.Label)
            {
                _monitor.Settings.AnnouncedUpdate = release.Label;
                _monitor.Preferences.Save();
                Announced?.Invoke(release);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (manual) Fail("Ballast couldn't reach the update server.");
            else State = _release is null ? UpdateState.Idle : UpdateState.Available;
        }
    }

    public async Task InstallAsync()
    {
        if (_release is not { } release || IsWorking) return;

        if (!Updater.CanReplaceSelf)
        {
            Process.Start(new ProcessStartInfo(release.Asset.Url.AbsoluteUri) { UseShellExecute = true });
            _monitor.ShowToast($"Downloading Ballast {release.Label}. Run it to finish updating.");
            return;
        }

        _progress = 0;
        State = UpdateState.Downloading;
        try
        {
            var progress = new Progress<double>(p =>
            {
                _progress = p;
                Raise(nameof(ButtonText));
                Raise(nameof(StatusText));
            });
            var file = await Updater.DownloadAsync(release, progress, CancellationToken.None);
            Updater.Install(file);
            RestartRequested?.Invoke();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Fail("The download stopped. Try again in a bit.");
        }
        catch (InvalidDataException ex)
        {
            Fail(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write("update install", ex);
            Fail("Windows wouldn't let Ballast replace itself.");
        }
    }

    private void Fail(string message)
    {
        _error = message;
        State = UpdateState.Failed;
        _monitor.ShowToast($"Couldn't update. {message}", ToastTone.Bad);
    }
}
