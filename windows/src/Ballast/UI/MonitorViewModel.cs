using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ballast.Platform;

namespace Ballast.UI;

public enum Pane
{
    Memory,
    Storage,
    Apps,
    Analyze,
    Battery,
    Settings,
}

public enum ToastTone
{
    Neutral,
    Good,
    Bad,
}

public sealed record LegendItem(Brush Brush, string Label, string Value);

public sealed record Vital(string Label, string Value, Brush Brush);

public sealed class AdviceItem : Observable
{
    private readonly MonitorViewModel _monitor;
    private Advice _advice = null!;

    public AdviceItem(Advice advice, MonitorViewModel monitor)
    {
        _monitor = monitor;
        Act = new Command(() => monitor.Act(_advice));
        Update(advice);
    }

    public string Id => _advice.Id;
    public string Headline => _advice.Headline;
    public string Detail => _advice.Detail;
    public Brush SeverityBrush => Palette.Severity(_advice.Severity);
    public bool HasAction => _advice.Kind != AdviceKind.None;
    public bool IsBusy => _advice.QuitName is { } name && _monitor.IsBusy(name);
    public bool ShowAction => HasAction && !IsBusy;

    public string ActionText => _advice.Kind switch
    {
        AdviceKind.OpenStorage => "Storage",
        AdviceKind.Restart => "Restart",
        _ => "Quit",
    };

    public Brush ActionBrush => _advice.Kind switch
    {
        AdviceKind.OpenStorage => Palette.TextAccent,
        AdviceKind.Restart => Palette.TextWarning,
        _ => Palette.TextCritical,
    };

    public Brush ActionFill => Palette.Tint(_advice.Kind switch
    {
        AdviceKind.OpenStorage => Palette.AppMemory,
        AdviceKind.Restart => Palette.Warning,
        _ => Palette.Critical,
    }, 0x24);
    public Command Act { get; }

    public void Update(Advice advice)
    {
        _advice = advice;
        Raise(string.Empty);
    }

    public void Refresh() => Raise(string.Empty);
}

public sealed class GroupItem : Observable
{
    private readonly MonitorViewModel _monitor;
    private AppGroup _group = null!;
    private double _share;

    public GroupItem(AppGroup group, double share, MonitorViewModel monitor)
    {
        _monitor = monitor;
        Quit = new Command(() => _ = monitor.QuitAsync(_group.Name, _group.Processes), _ => CanQuit);
        Restart = new Command(() => _ = monitor.RestartAsync(_group.Name, _group.Processes, _group.ExecutablePath!), _ => CanRestart && !IsBusy);
        ToggleIgnored = new Command(() => monitor.SetIgnored(_group.Name, !IsIgnored));
        OpenLocation = new Command(() => SystemShell.Reveal(_group.ExecutablePath!), _ => _group.ExecutablePath is not null);
        CopyIds = new Command(() => SystemShell.Copy(string.Join(" ", _group.Pids)));
        Update(group, share);
    }

    public string Id => _group.Id;
    public string Name => _group.Name;
    public ImageSource? Icon => IconCache.For(_group.ExecutablePath);
    public bool CanQuit => _group.CanQuit && !IsBusy;
    public bool CanRestart => _group.CanQuit && _group.IsRunningApp && _group.ExecutablePath is not null
        && !Grouping.HoldsLiveState.Contains(_group.ProcessName);
    public bool IsSystem => Grouping.IsEssential(_group);
    public bool IsBusy => _monitor.IsBusy(_group.Name);
    public bool IsIgnored => _monitor.Settings.IsIgnored(_group.Name);
    public string IgnoreText => IsIgnored ? "Suggest quitting again" : "Never suggest quitting";
    public string MemoryText => Fmt.Bytes(_group.MemoryBytes);
    public double Share => _share;
    public IReadOnlyList<MeterSegment> ShareSegments => [new(Palette.Tint(Palette.AppMemory, 0xB0), _share)];
    public bool ShowCpu => _group.CpuPercent >= 15;
    public string CpuText => $"{_group.CpuPercent:0}% CPU";
    public Brush CpuBrush => _group.CpuPercent >= 90 ? Palette.TextWarning : Palette.TextNeutral;
    public string QuitLabel => $"Quit {_group.Name}";
    public string RestartLabel => $"Restart {_group.Name}";
    public bool HasLocation => _group.ExecutablePath is not null;
    public Command Quit { get; }
    public Command Restart { get; }
    public Command ToggleIgnored { get; }
    public Command OpenLocation { get; }
    public Command CopyIds { get; }

    public string? GrowthText =>
        _monitor.GrowthRate(_group.Id) is { } rate && rate * 60 >= 20 * 1_048_576 ? $"+{Fmt.Rate(rate)}" : null;

    public string? Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (_group.ProcessCount > 1) parts.Add(Fmt.Plural(_group.ProcessCount, "process", "processes"));
            if (_group.IsApproximate) parts.Add("working set");
            if (IsIgnored) parts.Add("never suggested");
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public void Update(AppGroup group, double share)
    {
        _group = group;
        _share = share;
        Raise(string.Empty);
    }

    public void Refresh() => Raise(string.Empty);
}

public sealed record EpisodeItem(DateTime Start, string TimeText, string DurationText, string PeakText, Brush PeakBrush, string CulpritsText);

public static class IconCache
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? For(string? path)
    {
        if (path is null) return null;
        if (Cache.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is not null)
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                image = source;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
        }
        Cache[path] = image;
        return image;
    }
}

public static class SystemShell
{
    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    public static void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    public static bool Launch(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }
}

public sealed class MonitorViewModel : Observable
{
    private const ulong ListFloor = 50UL << 20;
    private const int TopCount = 10;

    private readonly ProcessSampler _sampler = new();
    private readonly GrowthTracker _growth = new();
    private readonly VitalsTracker _vitalsTracker = new();
    private readonly SpikeRecorder _spikeRecorder = new();
    private ChurnRate? _churn;
    private LoadReading? _load;
    private IReadOnlyList<SpikeSnapshot.Tool> _spikeTools = [];
    private readonly Dictionary<string, DateTime> _lastActive = [];
    private readonly HeadsUpPolicy _policy = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _toastTimer;
    private readonly Ledger _ledger;
    private readonly MemoryHistory _history = new();
    private readonly PressureJournal _journal;
    private readonly DiskHistory _diskHistory;
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private bool _sampling;
    private DateTime _journalSavedAt = DateTime.MinValue;

    private MemorySample? _memory;
    private DiskSample? _disk;
    private IReadOnlyList<AppGroup> _groups = [];

    /// <summary>Named tools from the last sample: agents, MCP servers, language servers.</summary>
    public ToolReport Tools { get; private set; } = ToolReport.Empty;

    private readonly ToolActivity _toolActivity = new();
    private readonly Dictionary<string, (DateTime At, bool? Found)> _fileChecks = [];
    private (DateTime At, IReadOnlyList<OpenWorkspace> Workspaces) _editorState = (DateTime.MinValue, []);
    private static readonly string RoamingFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Running heavy apps and editor windows with their tools, biggest first.</summary>
    public HeavySection Heavy { get; }

    private IReadOnlyList<(ToolWindow Window, ToolWindowEntry Entry)> _toolEntries = [];
    private IReadOnlyList<RunningHeavyApp> _heavyApps = [];

    /// <summary>The app groups of the sample the Heavy apps rows come from, for their Quit targets.</summary>
    private IReadOnlyList<AppGroup> _heavyGroups = [];
    private IReadOnlyList<CheckItem> _checks = [];
    private DateTime _checksAt = DateTime.MinValue;

    /// <summary>
    /// Runs on the sampling thread. Checkup lines are read only while a running heavy
    /// app refers to one, and at most once a minute; they read other apps' settings files.
    /// </summary>
    private IReadOnlyList<CheckItem> ChecksFor(IReadOnlyList<RunningHeavyApp> running, DateTime now)
    {
        if (!running.Any(r => r.App.Checkup.Count > 0)) return _checks;
        if (now - _checksAt < TimeSpan.FromMinutes(1)) return _checks;
        _checksAt = now;
        try { return SettingsViewModel.GatherChecks().ToArray(); }
        catch (Exception ex) { CrashLog.Write("heavy checkup", ex); return _checks; }
    }

    /// <summary>
    /// Heavy apps and editor windows together; only those using at least a gigabyte,
    /// so the section holds what is actually heavy. Mirrors the Mac's heavyEntries.
    /// </summary>
    private void RebuildHeavy()
    {
        var scanned = Storage.Items;
        foreach (var (window, entry) in _toolEntries) entry.Quit = QuitTarget(window);
        IEnumerable<HeavyEntry> entries =
        [
            .. _toolEntries.Select(t => t.Entry),
            .. _heavyApps.Select(r => new HeavyAppEntry(r, scanned, _checks) { Quit = QuitTarget(r) }),
        ];
        Heavy.Update(entries.Where(e => HeavyApps.IsHeavy(e.MemoryBytes)).ToList());
    }

    /// <summary>Quitting an app row quits that app.</summary>
    private static HeavyQuitTarget? QuitTarget(RunningHeavyApp running) =>
        running.Group.CanQuit ? new HeavyQuitTarget(running.Group.Name, running.Group.Processes) : null;

    /// <summary>
    /// An editor window's row closes just that window (picked by its title); its
    /// fallback quits the editor, and asks first when that would close other
    /// windows too.
    /// </summary>
    private HeavyQuitTarget? QuitTarget(ToolWindow window)
    {
        if (window.HostProcess is not { } pid) return null;
        var group = _heavyGroups.FirstOrDefault(g => g.Pids.Contains(pid));
        if (group is not { CanQuit: true }) return null;
        var windows = _toolEntries.Count(t => t.Window.Host == window.Host);
        return new HeavyQuitTarget(
            group.Name,
            group.Processes,
            windows > 1 ? $"Quits {group.Name} and all {windows} of its windows" : null,
            window.Title is { Length: > 0 } project ? new HeavyWindowTarget(group.Pids, project) : null);
    }

    /// <summary>Runs on the sampling thread: reads working folders, editor state and project files.</summary>
    private (IReadOnlyList<ToolWindow> Windows, IReadOnlyList<LanguageGap> Gaps) BuildToolWindows(ToolReport tools, DateTime now)
    {
        if (tools.Copies.Count == 0) return ([], []);
        var folders = new Dictionary<int, string>();
        foreach (var copy in tools.Copies)
        {
            if (Probes.WorkingDirectoryOf(copy.Root.Pid) is { } cwd) folders[copy.Root.Pid] = cwd;
        }
        if (now - _editorState.At > TimeSpan.FromSeconds(30)) _editorState = (now, EditorState.Read(RoamingFolder));
        var windows = ToolWindows.Build(tools, folders, _editorState.Workspaces);
        var gaps = ToolWindows.LanguageGaps(windows, (root, patterns) =>
        {
            // A project's files change slowly, and the walk is not free.
            var key = root + "|" + string.Join(',', patterns);
            lock (_fileChecks)
            {
                if (_fileChecks.TryGetValue(key, out var known) && now - known.At < TimeSpan.FromMinutes(10)) return known.Found;
            }
            var found = ToolWindows.HasFiles(root, patterns);
            lock (_fileChecks) _fileChecks[key] = (now, found);
            return found;
        });
        return (windows, gaps);
    }

    private void ApplyToolWindows(IReadOnlyList<ToolWindow> windows, IReadOnlyList<LanguageGap> gaps, DateTime now)
    {
        _toolActivity.Record(Tools.Copies.Select(c => (c.Root, c.CpuPercent >= 1.0)), now);
        var idleAfter = TimeSpan.FromMinutes(Settings.IdleMinutes);
        var shown = windows
            .Where(w => w.Tools.Any(t => t.Kind is ToolKind.Agent or ToolKind.LanguageServer or ToolKind.Mcp))
            .Select(w => (Title: ToolLines.Title(w), Window: w,
                Lines: ToolLines.For(w, gaps, root => _toolActivity.IdleFor(root, now), idleAfter)))
            .ToArray();
        _toolEntries = shown
            .Select(e => (e.Window, new ToolWindowEntry(
                e.Title,
                e.Window.MemoryBytes,
                e.Lines.Select(l => new ToolLineItem(l.Name, l.Detail, Fmt.Bytes(l.MemoryBytes), l.IsWarning,
                    l.TurnOff is { } target ? Heavy.PylanceFor(target) : null)).ToArray())))
            .ToArray();
        _spikeTools = shown
            .SelectMany(e => e.Lines.Select(l => new SpikeSnapshot.Tool(e.Title, l.Name, l.Detail, l.MemoryBytes)))
            .ToArray();
    }
    private IReadOnlyList<MeterSegment> _segments = [];
    private IReadOnlyList<LegendItem> _legend = [];
    private IReadOnlyList<Vital> _vitals = [];
    private IReadOnlyList<Advice> _advice = [];
    private string _lastSampledText = "";
    private Pressure? _pressureOverride;
    private Wins _wins;
    private string? _toast;
    private ToastTone _toastTone;
    private bool _makingRoom;
    private bool _confirmingRoom;
    private bool _logExpanded;
    private bool _showAll;
    private string _query = "";
    private int _listedCount;

    public MonitorViewModel(Settings settings, Ledger? ledger = null)
    {
        Settings = settings;
        Grouping.WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        _ledger = ledger ?? new Ledger(Probes.DataFolder);
        _journal = _ledger.Journal();
        _journal.CloseDangling();
        _diskHistory = _ledger.DiskHistory();
        _wins = _ledger.Wins();
        Storage = new StorageViewModel(this);
        Storage.Changed += RebuildHeavy;
        Apps = new AppsViewModel(this);
        Analyze = new AnalyzeViewModel(this);
        Battery = new BatteryViewModel();
        Preferences = new SettingsViewModel(this);
        Heavy = new HeavySection(
            openStorage: () => RequestPane(Pane.Storage),
            openCheckup: () =>
            {
                RequestPane(Pane.Settings);
                Preferences.RequestChecks();
            },
            isBusy: IsBusy,
            quit: QuitAsync);
        Updates = new UpdateViewModel(this);
        _policy.Cooldown = TimeSpan.FromMinutes(settings.CooldownMinutes);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(settings.RefreshSeconds, 1)) };
        _timer.Tick += async (_, _) => await SampleAsync();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick += (_, _) => DismissToast();

        MakeRoom = new Command(() => ConfirmingRoom = true, _ => CanMakeRoom);
        ConfirmRoom = new Command(() => _ = MakeRoomAsync());
        CancelRoom = new Command(() => ConfirmingRoom = false);
        CloseToast = new Command(DismissToast);
        ToggleLog = new Command(() => LogExpanded = !LogExpanded);
        ToggleShowAll = new Command(() =>
        {
            _showAll = !_showAll;
            SyncGroups();
        });
        Refresh = new Command(() => _ = SampleAsync());
        OpenSpikes = new Command(() =>
        {
            Directory.CreateDirectory(Probes.SpikeFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Probes.SpikeFolder}\"") { UseShellExecute = true });
        });
    }

    public Settings Settings { get; }
    public StorageViewModel Storage { get; }

    public AppsViewModel Apps { get; }

    public AnalyzeViewModel Analyze { get; }

    public BatteryViewModel Battery { get; }
    public SettingsViewModel Preferences { get; }
    public UpdateViewModel Updates { get; }

    public ObservableCollection<AdviceItem> Advice { get; } = [];
    public ObservableCollection<GroupItem> Groups { get; } = [];
    public ObservableCollection<EpisodeItem> Episodes { get; } = [];

    public Command MakeRoom { get; }
    public Command ConfirmRoom { get; }
    public Command CancelRoom { get; }
    public Command CloseToast { get; }
    public Command ToggleLog { get; }
    public Command ToggleShowAll { get; }
    public Command Refresh { get; }
    public Command OpenSpikes { get; }

    public event Action<Pane>? OpenPaneRequested;
    public event Action<HeadsUpDecision>? HeadsUpRequested;
    public event Action? Sampled;
    public event Action? WinsChanged;
    public event Action? TrayChanged;

    public Func<bool> IsHeadsUpVisible { get; set; } = () => false;

    public MemorySample? Memory => _memory;
    public DiskSample? Disk => _disk;
    public IReadOnlyList<AppGroup> AllGroups => _groups;
    public MemoryHistory History => _history;
    public PressureJournal Journal => _journal;
    public Wins Wins => _wins;
    public Pressure Pressure => _pressureOverride ?? _memory?.Pressure ?? Pressure.Normal;
    public string PressureLabel => Pressure.Label();
    public Brush PressureBrush => Palette.Pressure(Pressure);
    public bool IsStrained => Pressure > Pressure.Normal;
    public bool HasMemory => _memory is not null;
    public string UsedText => _memory is null ? "" : Fmt.Bytes(_memory.UsedBytes);
    public string OfText => _memory is null ? "" : $"of {Fmt.Bytes(_memory.TotalBytes)} in use";
    public string HeadroomText => _memory is null || _memory.KernelBytes == 0 ? "" : _memory.HeadroomLine;
    public IReadOnlyList<MeterSegment> Segments => _segments;
    public IReadOnlyList<LegendItem> Legend => _legend;
    public IReadOnlyList<Vital> Vitals => _vitals;
    public bool HasAdvice => Advice.Count > 0;
    public string LastSampledText => _lastSampledText;
    public double UsedFraction => _memory?.UsedFraction ?? 0;

    public IReadOnlyList<HistoryPoint> ChartPoints => _history.Points.ToArray();
    public bool IsChartable => _history.IsChartable;
    public string ChartSpanText => $"Last {Fmt.Duration(_history.Span)}";

    public string ChartPeakText => _history.Peak is { } peak
        ? $"Peak {Fmt.Percent(peak.UsedFraction)} at {peak.At.ToLocalTime():t}"
        : "";

    public DiskForecast? DiskForecast => _diskHistory.Forecast(DateTime.UtcNow, floor: 2UL << 30);
    public string? DiskForecastText => DiskForecast is { } f ? ForecastText.Line(f) : null;

    /// How urgent the forecast line reads. The view maps it to the theme's
    /// InkCritical / InkWarning text brushes, which clear 4.5:1 in both themes.
    public Core.Severity DiskForecastTone => DiskForecast?.DaysUntilFull switch
    {
        < 7 => Core.Severity.Critical,
        < 21 => Core.Severity.Warning,
        _ => Core.Severity.Info,
    };

    public string? Toast
    {
        get => _toast;
        private set => Set(ref _toast, value);
    }

    public Brush ToastBrush => _toastTone switch
    {
        ToastTone.Good => Palette.Positive,
        ToastTone.Bad => Palette.Critical,
        _ => Palette.AppMemory,
    };

    public Brush ToastFill => Palette.Tint((SolidColorBrush)ToastBrush, 0x1F);

    public IReadOnlyList<Advice> RoomTargets => _advice.Where(a => a.IsAppTarget && !a.HoldsLiveState).ToArray();
    public ulong RoomBytes => RoomTargets.Aggregate(0UL, (sum, a) => sum + a.ReclaimBytes);
    public bool CanMakeRoom => RoomTargets.Count >= 2 && !_makingRoom;
    public bool ShowMakeRoom => CanMakeRoom || _makingRoom;
    public string MakeRoomText => _makingRoom ? "Making room…" : $"Make room · {Fmt.Bytes(RoomBytes)}";

    public string ConfirmRoomText =>
        $"Quit {ListOf(RoomTargets.Select(a => a.QuitName!).ToList())}? Anything unsaved in them could be lost.";

    public string ConfirmRoomButton => $"Quit {Fmt.Plural(RoomTargets.Count, "app")}";

    public bool ConfirmingRoom
    {
        get => _confirmingRoom && CanMakeRoom;
        private set
        {
            _confirmingRoom = value;
            Raise();
        }
    }

    public bool LogExpanded
    {
        get => _logExpanded;
        private set
        {
            _logExpanded = value;
            Raise();
            Raise(nameof(LogChevron));
        }
    }

    public string LogChevron => _logExpanded ? "" : "";

    public PressureSummary? RecentPressure => _journal.Summary(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
    public bool HasRecentPressure => RecentPressure is not null;

    public string RecentPressureText
    {
        get
        {
            if (RecentPressure is not { } s) return "";
            var times = s.Count == 1 ? "Once" : $"{s.Count} times";
            var line = $"{times}, {Fmt.Duration(s.Total)} in total";
            if (s.Critical > 0) line += $", {s.Critical} fully cooked";
            line += ".";
            if (s.UsualSuspect is { } who)
                line += s.Count == 1 ? $" {who} was the biggest." : $" {who} was the biggest in {s.SuspectCount}.";
            return line;
        }
    }

    public string Query
    {
        get => _query;
        set
        {
            if (!Set(ref _query, value ?? "")) return;
            SyncGroups();
        }
    }

    public bool ShowAllVisible => string.IsNullOrWhiteSpace(_query) && _listedCount > TopCount;
    public string ShowAllText => _showAll ? "Show top 10" : $"Show all {_listedCount} over 50 MB";
    public bool NoMatches => !string.IsNullOrWhiteSpace(_query) && Groups.Count == 0;
    public string NoMatchesText => $"Nothing over 50 MB matches \"{_query.Trim()}\".";

    public string ListedText => string.IsNullOrWhiteSpace(_query)
        ? $"{_listedCount} over 50 MB"
        : $"{Groups.Count} of {_listedCount}";

    public string Tooltip => _memory is null
        ? "Ballast"
        : $"Ballast · {Fmt.Percent(_memory.UsedFraction)} memory in use · {PressureLabel}";

    public void Start()
    {
        _timer.Start();
        _ = SampleAsync();
    }

    public void ApplyRefreshInterval() => _timer.Interval = TimeSpan.FromSeconds(Math.Max(Settings.RefreshSeconds, 1));

    public void FakePressure(Pressure? pressure)
    {
        _pressureOverride = pressure;
        Raise(string.Empty);
    }

    public void RequestPane(Pane pane) => OpenPaneRequested?.Invoke(pane);

    public void Snooze(TimeSpan duration) => _policy.Snooze(duration, DateTime.UtcNow);

    public void HeadsUpDismissed() => _policy.Dismissed(Pressure, DateTime.UtcNow);

    public bool IsBusy(string name) => _busy.Contains(name);

    public void RedrawTray() => TrayChanged?.Invoke();

    public double? GrowthRate(string groupId) => _growth.GrowthRate(groupId);

    public void ShowToast(string message, ToastTone tone = ToastTone.Neutral)
    {
        _toastTone = tone;
        Toast = message;
        Raise(nameof(ToastBrush));
        Raise(nameof(ToastFill));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void DismissToast()
    {
        _toastTimer.Stop();
        Toast = null;
    }

    public void AddCleanWin(ulong deletedBytes)
    {
        _wins = _wins.AddClean(deletedBytes, DateTime.UtcNow);
        _ledger.Save(_wins);
        WinsChanged?.Invoke();
    }

    public void SetIgnored(string name, bool ignored)
    {
        Settings.SetIgnored(name, ignored);
        Preferences.Save();
        Preferences.IgnoredChanged();
        if (ignored) ShowToast($"Won't suggest quitting {name} again. Undo in Settings.");
        RebuildAdvice(DateTime.UtcNow);
        SyncGroups();
    }

    public async Task SampleAsync()
    {
        if (_sampling) return;
        _sampling = true;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var now = DateTime.UtcNow;
                var processes = _sampler.Sample();
                var windows = Probes.Windows(out var foreground);
                var groups = Grouping.Build(processes, windows, foreground, _sampler.Describe, now);
                var tools = ToolFinder.Find(processes);
                var windowsOfTools = BuildToolWindows(tools, now);
                var heavy = HeavyApps.Running(groups);
                return (Memory: Probes.Memory(_sampler.CompressedBytes), Disk: Probes.Disk(), Groups: groups, Tools: tools,
                    ToolWindows: windowsOfTools, Heavy: heavy, Checks: ChecksFor(heavy, now),
                    Counters: Probes.Counters(now, _sampler.CompressionCpuTime), At: now);
            });
            Tools = snapshot.Tools;
            if (snapshot.Counters is { } counters) _vitalsTracker.Record(counters);
            _churn = _vitalsTracker.Churn;
            _load = _vitalsTracker.Load(Environment.ProcessorCount);
            ApplyToolWindows(snapshot.ToolWindows.Windows, snapshot.ToolWindows.Gaps, snapshot.At);
            _heavyApps = snapshot.Heavy;
            _heavyGroups = snapshot.Groups;
            _checks = snapshot.Checks;
            RebuildHeavy();
            Apply(snapshot.Memory, snapshot.Disk, snapshot.Groups, snapshot.At);
        }
        catch (Exception ex)
        {
            CrashLog.Write("sample", ex);
        }
        finally
        {
            _sampling = false;
        }
    }

    private void Apply(MemorySample? memory, DiskSample? disk, IReadOnlyList<AppGroup> groups, DateTime now)
    {
        _memory = memory;
        _disk = disk;
        _groups = groups;
        _growth.Record(groups, now);

        var front = groups.FirstOrDefault(g => g.IsFrontmost && g.ProcessName != "Ballast");
        if (front is not null) _lastActive[front.Id] = now;

        if (memory is not null)
        {
            RecordTimeline(memory, disk, groups, now);

            var total = (double)Math.Max(memory.TotalBytes, 1);
            _segments =
            [
                new(Palette.AppMemory, memory.AppBytes / total),
                new(Palette.Wired, memory.KernelBytes / total),
                new(Palette.Compressed, memory.CompressedBytes / total),
                new(Palette.Cached, memory.VisibleCachedBytes / total),
            ];
            _legend =
            [
                new(Palette.AppMemory, "Apps", Fmt.Bytes(memory.AppBytes)),
                new(Palette.Wired, "Kernel", Fmt.Bytes(memory.KernelBytes)),
                new(Palette.Compressed, "Compressed", Fmt.Bytes(memory.CompressedBytes)),
                new(Palette.Cached, "Cached", Fmt.Bytes(memory.VisibleCachedBytes)),
            ];
            _vitals = BuildVitals(memory, disk, groups);
            RebuildAdvice(now);
            RecordSpike(memory, now);
        }

        SyncGroups();
        RebuildEpisodes(now);
        Storage.DiskSampled();
        Battery.Update(BatteryProbe.Read(), _groups, now);

        _lastSampledText = DateTime.Now.ToShortTimeString();
        Raise(string.Empty);
        Sampled?.Invoke();

        if (Settings.HeadsUpEnabled && memory is not null)
        {
            var decision = _policy.Observe(Pressure, IsHeadsUpVisible(), now);
            if (decision != HeadsUpDecision.None) HeadsUpRequested?.Invoke(decision);
        }
    }

    private void RecordTimeline(MemorySample memory, DiskSample? disk, IReadOnlyList<AppGroup> groups, DateTime now)
    {
        var cpu = Math.Min(groups.Sum(g => g.CpuPercent), 100);
        var pressure = Pressure;
        _history.Record(new HistoryPoint(now, Math.Min(memory.UsedFraction, 1), pressure, memory.CommitFraction, cpu));

        var culprits = groups
            .Where(g => !Grouping.IsEssential(g))
            .Take(3)
            .Select(g => new Culprit(g.Name, g.ExecutablePath, g.MemoryBytes))
            .ToArray();
        var changed = _journal.Observe(pressure, memory.UsedFraction, culprits, now);
        var stale = _journal.Open is not null && now - _journalSavedAt > TimeSpan.FromSeconds(60);
        if (changed || stale)
        {
            _ledger.Save(_journal);
            _journalSavedAt = now;
        }

        if (disk is not null && _diskHistory.Record(disk.AvailableBytes, now)) _ledger.Save(_diskHistory);
    }

    /// <summary>Processor busy share over the last minute, once there is a minute to read.</summary>
    public LoadReading? Load => _load;

    /// <summary>Compression and hard-fault rates over the last minute.</summary>
    public ChurnRate? Churn => _churn;

    public int SpikeCount { get; private set; } = SpikeRecorder.Count(Probes.SpikeFolder);

    public string SpikeText => SpikeCount == 0 ? "" : $"{Fmt.Plural(SpikeCount, "saved snapshot")} of what was running";

    /// <summary>Saves a snapshot when pressure, load or churn spike, at most every 15 minutes.</summary>
    private void RecordSpike(MemorySample memory, DateTime now)
    {
        var reasons = SpikeRecorder.Reasons(memory.Pressure, _load, _churn);   // measured, never the forced test pressure
        if (!_spikeRecorder.ShouldSave(reasons, now)) return;
        var snapshot = new SpikeSnapshot
        {
            At = now,
            Reasons = reasons,
            Pressure = memory.Pressure.ToString().ToLowerInvariant(),
            BusyPercent = _load is { } load ? Math.Round(load.BusyFraction * 100, 1) : null,
            Cores = _load?.Cores,
            UsedBytes = memory.UsedBytes,
            TotalBytes = memory.TotalBytes,
            KernelBytes = memory.KernelBytes,
            CompressedBytes = memory.CompressedBytes,
            CommitBytes = memory.CommitBytes,
            CommitLimitBytes = memory.CommitLimitBytes,
            CompressionCpuPercent = _churn is { } churn ? Math.Round(churn.CompressionCpuShare * 100, 1) : null,
            HardFaultBytesPerSecond = _churn?.HardFaultBytesPerSecond,
            Apps = _groups.Take(40).Select(g => new SpikeSnapshot.App(g.Name, g.MemoryBytes, g.CpuPercent, g.ProcessCount)).ToArray(),
            Tools = _spikeTools,
        };
        _ = Task.Run(() =>
        {
            SpikeRecorder.Save(snapshot, Probes.SpikeFolder);
            var count = SpikeRecorder.Count(Probes.SpikeFolder);
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                SpikeCount = count;
                Raise(nameof(SpikeCount));
                Raise(nameof(SpikeText));
            });
        });
    }

    private IReadOnlyList<Vital> BuildVitals(MemorySample memory, DiskSample? disk, IReadOnlyList<AppGroup> groups)
    {
        // Once a minute has been seen, the CPU card is the minute's busy share: the
        // figure ballast gate calls load on Windows. Until then, this sample's.
        var cpu = Math.Min(groups.Sum(g => g.CpuPercent), 100);
        var busy = _load is { } load ? load.Value : Fmt.Percent(cpu / 100);
        var hot = _load?.IsOverloaded ?? cpu >= 90;
        var vitals = new List<Vital>
        {
            new("CPU", busy, hot ? Palette.TextWarning : Palette.TextNeutral),
            new("Commit", Fmt.Percent(memory.CommitFraction),
                memory.CommitFraction >= MemorySample.CriticalCommit ? Palette.TextCritical
                : memory.CommitFraction >= MemorySample.WarningCommit ? Palette.TextWarning : Palette.TextNeutral),
        };
        if (disk is not null)
        {
            var low = disk.AvailableBytes <= Settings.LowDiskBytes;
            vitals.Add(new("Disk", $"{Fmt.Bytes(disk.AvailableBytes)} free", low ? Palette.TextWarning : Palette.TextNeutral));
        }
        return vitals;
    }

    private void RebuildAdvice(DateTime now)
    {
        if (_memory is not { } memory) return;
        var effective = _pressureOverride is { } forced
            ? memory with { AvailableBytes = forced == Pressure.Critical ? memory.TotalBytes / 50 : memory.TotalBytes / 10 }
            : memory;

        _advice = Advisor.Advise(new AdvisorInput
        {
            Memory = effective,
            Disk = _disk,
            Groups = _groups,
            Growth = _growth,
            LastActive = _lastActive,
            ReclaimableStorage = Storage.Reclaimable,
            DiskForecast = DiskForecast,
            Tools = Tools,
            Churn = _churn,
        }, Settings, now);

        CollectionSync.Sync(Advice, _advice, a => a.Id, vm => vm.Id, a => new AdviceItem(a, this), (vm, a) => vm.Update(a));
        RaiseRoom();
    }

    private void SyncGroups()
    {
        var listed = _groups.Where(g => g.MemoryBytes >= ListFloor).ToList();
        _listedCount = listed.Count;
        var query = _query.Trim();
        IEnumerable<AppGroup> shown = listed;
        if (query.Length > 0)
        {
            shown = listed.Where(g =>
                g.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || g.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        else if (!_showAll)
        {
            shown = listed.Take(TopCount);
        }
        var rows = shown.Take(80).ToList();
        var top = (double)Math.Max(listed.Count > 0 ? listed[0].MemoryBytes : 1, 1);
        CollectionSync.Sync(Groups, rows, g => g.Id, vm => vm.Id,
            g => new GroupItem(g, g.MemoryBytes / top, this), (vm, g) => vm.Update(g, g.MemoryBytes / top));
        Raise(nameof(ListedText));
        Raise(nameof(ShowAllVisible));
        Raise(nameof(ShowAllText));
        Raise(nameof(NoMatches));
        Raise(nameof(NoMatchesText));
    }

    private void RebuildEpisodes(DateTime now)
    {
        var since = now.AddDays(-1);
        var today = DateTime.Now.Date;
        var items = _journal.Episodes
            .Where(e => (e.End ?? now) >= since)
            .OrderByDescending(e => e.Start)
            .Select(e =>
            {
                var local = e.Start.ToLocalTime();
                var time = local.Date == today ? local.ToString("t") : $"{local:ddd} {local:t}";
                var duration = e.End is null ? $"{Fmt.Duration(e.Duration(now))} so far" : Fmt.Duration(e.Duration(now));
                var culprits = e.Culprits.Count == 0
                    ? "No one app stood out"
                    : string.Join(", ", e.Culprits.Select(c => $"{c.Name} {Fmt.Bytes(c.Bytes)}"));
                return new EpisodeItem(e.Start, time, duration, e.Peak.Label(), Palette.Pressure(e.Peak), culprits);
            })
            .ToList();
        CollectionSync.Sync(Episodes, items, e => e.Start.Ticks.ToString(), vm => vm.Start.Ticks.ToString(),
            e => e, (_, _) => { });
        for (var i = 0; i < items.Count; i++)
        {
            if (Episodes[i] != items[i]) Episodes[i] = items[i];
        }
    }

    private void RaiseRoom()
    {
        Raise(nameof(CanMakeRoom));
        Raise(nameof(ShowMakeRoom));
        Raise(nameof(MakeRoomText));
        Raise(nameof(ConfirmRoomText));
        Raise(nameof(ConfirmRoomButton));
        Raise(nameof(ConfirmingRoom));
    }

    public void Act(Advice advice)
    {
        switch (advice.Kind)
        {
            case AdviceKind.Quit:
                _ = QuitAsync(advice.QuitName ?? "That app", advice.QuitProcesses);
                break;
            case AdviceKind.Restart when advice.RestartPath is { } path:
                _ = RestartAsync(advice.QuitName ?? "That app", advice.QuitProcesses, path);
                break;
            case AdviceKind.OpenStorage:
                RequestPane(Pane.Storage);
                break;
        }
    }

    private ulong Footprint(IReadOnlyList<ProcessRef> processes)
    {
        var wanted = processes.Select(p => p.Pid).ToHashSet();
        return _groups.Where(g => g.Pids.Any(wanted.Contains)).Aggregate(0UL, (sum, g) => sum + g.MemoryBytes);
    }

    private void SetBusy(IEnumerable<string> names, bool busy)
    {
        foreach (var name in names)
        {
            if (busy) _busy.Add(name);
            else _busy.Remove(name);
        }
        foreach (var item in Groups) item.Refresh();
        foreach (var item in Advice) item.Refresh();
        Heavy.RefreshBusy();
    }

    public async Task QuitAsync(string name, IReadOnlyList<ProcessRef> processes)
    {
        if (_busy.Contains(name)) return;
        SetBusy([name], true);
        try
        {
            var holding = Footprint(processes);
            ShowToast($"Asking {name} to dip…");
            var outcome = await Quitter.QuitAsync(name, processes, TimeSpan.FromSeconds(6));
            if (outcome.StillRunning == 0)
            {
                RecordQuit(holding, 1);
                ShowToast(holding > 0 ? $"{outcome.Summary} Got back {Fmt.Bytes(holding)}." : outcome.Summary, ToastTone.Good);
            }
            else
            {
                ShowToast(outcome.Summary, ToastTone.Bad);
            }
        }
        finally
        {
            SetBusy([name], false);
        }
        await SampleAsync();
    }

    public async Task RestartAsync(string name, IReadOnlyList<ProcessRef> processes, string path)
    {
        if (_busy.Contains(name)) return;
        SetBusy([name], true);
        try
        {
            var holding = Footprint(processes);
            ShowToast($"Restarting {name}…");
            var outcome = await Quitter.QuitAsync(name, processes, TimeSpan.FromSeconds(6));
            if (outcome.StillRunning > 0)
            {
                ShowToast(outcome.Summary, ToastTone.Bad);
                return;
            }
            if (!SystemShell.Launch(path))
            {
                RecordQuit(holding, 1);
                ShowToast($"{name} quit, but Windows wouldn't open it again. Start it yourself when you need it.", ToastTone.Bad);
                return;
            }
            ShowToast($"{name} restarted fresh. It was holding {Fmt.Bytes(holding)}.", ToastTone.Good);
            await Task.Delay(TimeSpan.FromSeconds(8));
            await SampleAsync();
            var now = _groups
                .Where(g => string.Equals(g.ExecutablePath, path, StringComparison.OrdinalIgnoreCase))
                .Aggregate(0UL, (sum, g) => sum + g.MemoryBytes);
            RecordQuit(holding > now ? holding - now : 0, 1);
        }
        finally
        {
            SetBusy([name], false);
        }
        await SampleAsync();
    }

    private async Task MakeRoomAsync()
    {
        var targets = RoomTargets;
        if (_makingRoom || targets.Count == 0) return;
        _makingRoom = true;
        _confirmingRoom = false;
        RaiseRoom();
        var names = targets.Select(t => t.QuitName!).ToList();
        SetBusy(names, true);
        try
        {
            var usedBefore = _memory?.UsedBytes ?? 0;
            var holding = targets.ToDictionary(t => t.QuitName!, t => Footprint(t.QuitProcesses), StringComparer.OrdinalIgnoreCase);
            ShowToast($"Clearing out {ListOf(names)}…");

            var outcomes = await Task.WhenAll(targets.Select(t => Quitter.QuitAsync(t.QuitName!, t.QuitProcesses, TimeSpan.FromSeconds(6))));

            var gone = outcomes.Where(o => o.StillRunning == 0).Select(o => o.Name).ToList();
            var freed = gone.Aggregate(0UL, (sum, n) => sum + holding.GetValueOrDefault(n));
            if (gone.Count > 0) RecordQuit(freed, gone.Count);

            SetBusy(names, false);
            await SampleAsync();
            var usedAfter = _memory?.UsedBytes ?? usedBefore;
            var measured = usedBefore > usedAfter ? usedBefore - usedAfter : 0;
            var stubborn = outcomes.Where(o => o.StillRunning > 0).Select(o => o.Name).ToList();
            var line = gone.Count == 0
                ? "Nobody left."
                : $"Made room. Got back {Fmt.Bytes(Math.Max(freed, measured))} from {Fmt.Plural(gone.Count, "app")}.";
            if (stubborn.Count > 0) line += $" {ListOf(stubborn)} wouldn't leave.";
            ShowToast(line, stubborn.Count == 0 ? ToastTone.Good : ToastTone.Bad);
        }
        finally
        {
            SetBusy(names, false);
            _makingRoom = false;
            RaiseRoom();
        }
    }

    private void RecordQuit(ulong freed, int apps)
    {
        _wins = _wins.AddQuit(freed, apps, DateTime.UtcNow);
        _ledger.Save(_wins);
        WinsChanged?.Invoke();
    }

    private static string ListOf(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}

/// <summary>A tool line; <see cref="TurnOff"/> is set when Ballast can turn it off for the window's project.</summary>
public sealed record ToolLineItem(string Name, string Detail, string MemoryText, bool IsWarning, PylanceOff? TurnOff = null);

