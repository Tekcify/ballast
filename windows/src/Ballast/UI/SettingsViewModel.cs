using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using Ballast.Platform;

namespace Ballast.UI;

public sealed record IgnoredItem(string Name, Command Remove);

public sealed record TunedRow(string Label, string Why, string Display, bool First);

public sealed class SettingsViewModel : Observable
{
    private readonly MonitorViewModel _monitor;
    private string? _loginNote;

    public SettingsViewModel(MonitorViewModel monitor)
    {
        _monitor = monitor;
        OpenData = new Command(() =>
        {
            Directory.CreateDirectory(Probes.DataFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Probes.DataFolder}\"") { UseShellExecute = true });
        });
        OpenUpdates = new Command(() =>
            Process.Start(new ProcessStartInfo("https://ballast.tekcify.com/updates") { UseShellExecute = true }));
        monitor.WinsChanged += () =>
        {
            Raise(nameof(HasWins));
            Raise(nameof(WinsText));
            Raise(nameof(WinsSinceText));
        };
        IgnoredChanged();
        Gate = new GateViewModel(() => Machine, () => S.TuningMode);
    }

    /// <summary>The Heavy jobs limits and the Claude Code setup.</summary>
    public GateViewModel Gate { get; }

    public ObservableCollection<IgnoredItem> Ignored { get; } = [];

    public bool HasIgnored => Ignored.Count > 0;

    public void IgnoredChanged()
    {
        Ignored.Clear();
        foreach (var name in S.IgnoredApps)
        {
            Ignored.Add(new IgnoredItem(name, new Command(() => _monitor.SetIgnored(name, false))));
        }
        Raise(nameof(HasIgnored));
    }

    public string TrayStyleName
    {
        get => S.TrayStyle.ToString();
        set
        {
            if (!Enum.TryParse<TrayStyle>(value, out var style) || style == S.TrayStyle) return;
            S.TrayStyle = style;
            Save();
            _monitor.RedrawTray();
            Raise();
        }
    }

    public bool HasWins => !_monitor.Wins.IsEmpty;

    public string WinsText
    {
        get
        {
            var w = _monitor.Wins;
            var parts = new List<string>();
            if (w.Quits > 0) parts.Add($"{Fmt.Bytes(w.MemoryBytes)} of memory from {Fmt.Plural(w.Quits, "quit")}");
            if (w.Cleans > 0) parts.Add($"{Fmt.Bytes(w.DiskBytes)} of disk from {Fmt.Plural(w.Cleans, "cleanup")}");
            return parts.Count == 0 ? "" : string.Join(", ", parts) + ".";
        }
    }

    public string WinsSinceText => _monitor.Wins.Since is { } since
        ? $"Counting since {since.ToLocalTime():d MMM yyyy}."
        : "";

    public static string SettingsPath => Path.Combine(Probes.DataFolder, "settings.json");

    private Settings S => _monitor.Settings;

    public Command OpenData { get; }

    public Command OpenUpdates { get; }

    public UpdateViewModel Updates => _monitor.Updates;

    public string Version => "Version " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

    public string? LoginNote
    {
        get => _loginNote;
        private set => Set(ref _loginNote, value);
    }

    public bool StartAtLogin
    {
        get => StartupItem.IsEnabled;
        set
        {
            try
            {
                StartupItem.SetEnabled(value);
                S.StartAtLoginDecided = true;
                Save();
                LoginNote = null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                LoginNote = "Windows said no. Check Startup apps in Settings.";
            }
            Raise();
        }
    }

    public bool HeadsUpEnabled
    {
        get => S.HeadsUpEnabled;
        set { S.HeadsUpEnabled = value; Save(); Raise(); }
    }

    public double RefreshSeconds
    {
        get => S.RefreshSeconds;
        set { S.RefreshSeconds = value; Save(); _monitor.ApplyRefreshInterval(); Raise(); }
    }

    public double PerAppThresholdGB
    {
        get => S.PerAppThresholdGB;
        set { S.PerAppThresholdGB = value; Save(); Raise(); }
    }

    public double LowDiskGB
    {
        get => S.LowDiskGB;
        set { S.LowDiskGB = value; Save(); Raise(); }
    }

    public double IdleMinutes
    {
        get => S.IdleMinutes;
        set { S.IdleMinutes = value; Save(); Raise(); }
    }

    public double ActiveProjectDays
    {
        get => S.ActiveProjectDays;
        set { S.ActiveProjectDays = value; Save(); Raise(); }
    }

    public bool AutoScanEnabled
    {
        get => S.AutoScanEnabled;
        set { S.AutoScanEnabled = value; Save(); Raise(); }
    }

    private MachineProfile? _machine;

    /// <summary>Read once per open of the settings page; the hardware does not change underneath it.</summary>
    private MachineProfile Machine => _machine ??= MachineProbe.Read();

    public void RefreshMachine()
    {
        _machine = null;
        Raise(nameof(MachineTitle));
        Raise(nameof(MachineMemory));
        Raise(nameof(MachineDisk));
        RaiseTuning();
        Gate.Refresh();
    }

    public string MachineTitle => $"{Machine.Model} · {WindowsMachine.ChipLine(Machine)}";

    public string MachineMemory => WindowsMachine.MemoryLine(Machine);

    public string MachineDisk => $"{Tuner.Number(Machine.DiskGB)} GB disk{(Machine.OnBattery ? " · on battery" : "")}";

    public string TuningModeName
    {
        get => S.TuningMode.ToString();
        set
        {
            if (!Enum.TryParse<TuningMode>(value, out var mode) || mode == S.TuningMode) return;
            S.TuningMode = mode;
            Save();
            Gate.ModeChanged();
            Raise();
            RaiseTuning();
        }
    }

    public string TuningModeDetail => WindowsMachine.ModeDetail(S.TuningMode);

    public string TunedTitle => $"WHAT {S.TuningMode.ToString().ToUpperInvariant()} WOULD SET";

    public IReadOnlyList<TunedRow> TunedRows =>
        Tuner.Derive(Machine, S.TuningMode).Values
            .Select((v, i) => new TunedRow(v.Label, v.Why, v.Display, i == 0))
            .ToList();

    private void RaiseTuning()
    {
        Raise(nameof(TuningModeDetail));
        Raise(nameof(TunedTitle));
        Raise(nameof(TunedRows));
    }

    private IReadOnlyList<CheckItem>? _checks;

    /// <summary>The setup checkup, read once per open of settings. Reads other apps' settings only.</summary>
    public IReadOnlyList<CheckItem> Checks => _checks ??= GatherChecks().Where(c => c.Passed is not null).ToArray();

    public string ChecksTitle => Checkup.Score(Checks).ToUpperInvariant();

    /// <summary>Asks the view to bring the checkup into sight, after Heavy apps sends the user here.</summary>
    public event Action? ChecksRequested;

    public void RequestChecks()
    {
        _checks = null;
        Raise(nameof(Checks));
        Raise(nameof(ChecksTitle));
        ChecksRequested?.Invoke();
    }

    internal static IEnumerable<CheckItem> GatherChecks()
    {
        static string? Read(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var status = new Native.MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MemoryStatusEx>() };
        var ram = Native.GlobalMemoryStatusEx(ref status) ? status.TotalPhys : 0;

        var docker = Read(Path.Combine(roaming, "Docker", "settings-store.json")) is { } json ? Checkup.DockerSettings(json) : null;
        var limits = docker is { Wsl: true } ? Checkup.WslLimits(Read(Path.Combine(home, ".wslconfig"))) : docker?.Limits;
        yield return Checkup.Docker(limits, ram, Environment.ProcessorCount, docker?.Wsl ?? false);

        var chrome = Read(Path.Combine(local, "Google", "Chrome", "User Data", "Local State"));
        yield return Checkup.Chrome(chrome is null ? null : Checkup.ChromeMemorySaver(chrome), chrome is not null);

        var nodeOptions = Environment.GetEnvironmentVariable("NODE_OPTIONS", EnvironmentVariableTarget.User)
            ?? Environment.GetEnvironmentVariable("NODE_OPTIONS");
        var nodeInstalled = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Any(dir => dir.Length > 0 && File.Exists(Path.Combine(dir.Trim(), "node.exe")));
        yield return Checkup.Node(Checkup.NodeCap(nodeOptions), nodeInstalled);
    }

    public void Save() => S.Save(SettingsPath);
}
