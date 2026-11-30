using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media;
using Ballast.Core;
using Ballast.Platform;

namespace Ballast.UI;

public sealed class AppRowViewModel : Observable
{
    private readonly AppsViewModel _owner;
    private bool _open;
    private bool _confirming;

    public AppRowViewModel(AppsViewModel owner, InstalledApp app)
    {
        _owner = owner;
        App = app;
        Toggle = new Command(() =>
        {
            Confirming = false;
            IsOpen = !IsOpen;
        });
        AskUninstall = new Command(() => Confirming = true);
        CancelUninstall = new Command(() => Confirming = false);
        ConfirmUninstall = new Command(() =>
        {
            Confirming = false;
            _owner.Uninstall(this);
        });
        Reveal = new Command(() =>
        {
            if (App.InstallLocation is { } path && Directory.Exists(path)) SystemShell.Reveal(path);
        });
    }

    public InstalledApp App { get; }

    public string Name => App.Name;

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (App.LockedReason is { } locked) parts.Add(locked);
            else if (App.Installed is { } at) parts.Add("Installed " + Ago(at));
            if (App.Version.Length > 0) parts.Add("v" + App.Version);
            if (App.Publisher.Length > 0) parts.Add(App.Publisher);
            return string.Join(" · ", parts);
        }
    }

    public string SizeText => App.Bytes > 0 ? Fmt.Bytes(App.Bytes) : "n/a";

    public ImageSource? Icon => IconCache.For(IconPath(App.DisplayIcon));

    public string Detail => App.InstallLocation ?? "Install location not recorded";

    public string Caution => App.Caution ?? "";

    public bool CanUninstall => App.LockedReason is null;

    public bool CanReveal => App.InstallLocation is { } p && Directory.Exists(p);

    public string ConfirmText => $"Open the uninstaller for {App.Name}? Windows or the app's own uninstaller does the removal, so you can stop there if you change your mind.";

    public bool IsOpen
    {
        get => _open;
        set => Set(ref _open, value);
    }

    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (Set(ref _confirming, value)) Raise(nameof(ShowActions));
        }
    }

    public bool ShowActions => !_confirming;

    public Command Toggle { get; }

    public Command AskUninstall { get; }

    public Command CancelUninstall { get; }

    public Command ConfirmUninstall { get; }

    public Command Reveal { get; }

    private static string? IconPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var path = raw.Trim().Trim('"');
        var comma = path.LastIndexOf(',');
        if (comma > 0 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma].Trim('"');
        return File.Exists(path) ? path : null;
    }

    private static string Ago(DateTime at)
    {
        var days = (int)(DateTime.Now - at).TotalDays;
        return days switch
        {
            < 1 => "today",
            < 31 => Fmt.Plural(days, "day") + " ago",
            < 365 => Fmt.Plural(days / 30, "month") + " ago",
            _ => Fmt.Plural(days / 365, "year") + " ago",
        };
    }
}

public sealed class AppsViewModel : Observable
{
    private readonly MonitorViewModel _monitor;
    private IReadOnlyList<InstalledApp> _apps = [];
    private CancellationTokenSource? _cancel;
    private string _query = "";
    private string _sort = "size";
    private bool _scanning;
    private bool _loaded;

    public AppsViewModel(MonitorViewModel monitor)
    {
        _monitor = monitor;
        Scan = new Command(StartScan, _ => !_scanning);
    }

    public ObservableCollection<AppRowViewModel> Rows { get; } = [];

    public Command Scan { get; }

    public bool IsScanning
    {
        get => _scanning;
        private set
        {
            if (Set(ref _scanning, value))
            {
                Raise(nameof(ScanButtonText));
                Raise(nameof(ShowScanning));
            }
        }
    }

    public bool ShowScanning => _scanning && _apps.Count == 0;

    public string ScanButtonText => _scanning ? "Scanning…" : "Rescan";

    public string TotalText => _apps.Count == 0 ? "" : Fmt.Bytes(_apps.Aggregate(0UL, (s, a) => s + a.Bytes));

    public string CountText => _apps.Count == 0 ? "" : $"across {_apps.Count} apps";

    public bool HasApps => _apps.Count > 0;

    public bool NoMatches => HasApps && Rows.Count == 0;

    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value)) Rebuild();
        }
    }

    public string SortKey
    {
        get => _sort;
        set
        {
            if (Set(ref _sort, value)) Rebuild();
        }
    }

    public void EnsureLoaded()
    {
        if (!_loaded) StartScan();
    }

    private void StartScan()
    {
        if (_scanning) return;
        _loaded = true;
        IsScanning = true;
        _cancel?.Cancel();
        var cancel = _cancel = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            var apps = InstalledAppsProbe.Scan(cancel.Token);
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                if (cancel.IsCancellationRequested) return;
                _apps = apps;
                IsScanning = false;
                Rebuild();
            });
        });
    }

    private void Rebuild()
    {
        var sort = _sort switch
        {
            "recent" => AppList.Sort.Recent,
            "name" => AppList.Sort.Name,
            _ => AppList.Sort.Size,
        };
        var visible = AppList.Visible(_apps, _query, sort);
        CollectionSync.Sync(Rows, visible, a => a.Id, r => r.App.Id, a => new AppRowViewModel(this, a), (_, _) => { });
        Raise(nameof(TotalText));
        Raise(nameof(CountText));
        Raise(nameof(HasApps));
        Raise(nameof(NoMatches));
        Raise(nameof(ShowScanning));
    }

    public void Uninstall(AppRowViewModel row)
    {
        Process? process;
        try { process = InstalledAppsProbe.Launch(row.App); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _monitor.ShowToast($"Couldn't start the uninstaller for {row.Name}.", ToastTone.Bad);
            return;
        }
        if (process is null)
        {
            _monitor.ShowToast($"{row.Name} can't be uninstalled from here.", ToastTone.Bad);
            return;
        }
        _monitor.ShowToast($"Opened the uninstaller for {row.Name}. Finish it there.", ToastTone.Good);
        _ = Task.Run(async () =>
        {
            await process.WaitForExitAsync();
            process.Dispose();
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(StartScan);
        });
    }
}
