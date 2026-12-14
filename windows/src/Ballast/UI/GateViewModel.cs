namespace Ballast.UI;

/// <summary>
/// One limit ballast gate holds heavy jobs to: a stepper showing the value in
/// effect, and whether it follows the mode or was set here.
/// </summary>
public sealed class GateLimitRow : Observable
{
    private readonly double _min, _max, _step;
    private readonly Func<double, string> _format;
    private readonly Action<double?> _write;
    private double _value;
    private bool _own;
    private string _mode = "";

    public GateLimitRow(string label, double min, double max, double step, Func<double, string> format, Action<double?> write, bool first)
    {
        Label = label;
        First = first;
        (_min, _max, _step, _format, _write) = (min, max, step, format, write);
        Down = new Command(() => _write(Math.Max(_min, _value - _step)), _ => _value > _min);
        Up = new Command(() => _write(Math.Min(_max, _value + _step)), _ => _value < _max);
        Follow = new Command(() => _write(null));
    }

    public string Label { get; }

    public bool First { get; }

    public Command Down { get; }

    public Command Up { get; }

    /// <summary>Clears the value set here, so the limit follows the mode again.</summary>
    public Command Follow { get; }

    public string Display => _format(_value);

    public bool IsOwn => _own;

    public string Caption => _own ? "Set by you" : $"Follows {_mode} mode";

    public string DownName => $"Lower {Label.ToLowerInvariant()}";

    public string UpName => $"Raise {Label.ToLowerInvariant()}";

    internal void Show(double value, bool own, TuningMode mode)
    {
        _value = value;
        _own = own;
        _mode = mode.ToString();
        Raise(nameof(Display));
        Raise(nameof(IsOwn));
        Raise(nameof(Caption));
    }
}

/// <summary>
/// The limits ballast gate holds heavy jobs to, read by every gate call from
/// gate.json, and the one-step Claude Code setup. A limit left alone follows
/// the mode; one changed here stays until "Follow the mode".
/// </summary>
public sealed class GateViewModel : Observable
{
    private readonly Func<MachineProfile> _machine;
    private readonly Func<TuningMode> _mode;
    private readonly string _file = GateSettings.DefaultFile();
    private GateSettings _settings;
    private string? _limitsNote;
    private bool _setUp;
    private bool _working;
    private IReadOnlyList<string>? _steps;
    private string? _note;

    public GateViewModel(Func<MachineProfile> machine, Func<TuningMode> mode)
    {
        _machine = machine;
        _mode = mode;
        _settings = GateSettings.Read(_file);
        Jobs = new GateLimitRow("Heavy jobs at once", 1, 8, 1, v => Tuner.Number(Math.Round(v)),
            v => Change(s => s with { Jobs = v is { } j ? (int)Math.Round(j) : null }), first: true);
        Load = new GateLimitRow("Hold them while load is above", 1, 128, 1, Tuner.Number,
            v => Change(s => s with { Load = v }), first: false);
        Memory = new GateLimitRow("Or while free memory is under", 0, 60, 5, v => $"{Tuner.Number(Math.Round(v))}%",
            v => Change(s => s with { MemoryFreePercent = v }), first: false);
        Limits = [Jobs, Load, Memory];
        StartSetup = new Command(() => _ = PreviewAsync(), _ => !_working);
        Cancel = new Command(() => Steps = null);
        Apply = new Command(() => _ = ApplyAsync(), _ => !_working);
        Undo = new Command(() => _ = UndoAsync(), _ => !_working);
        // The rows fill in on Refresh, when Settings opens, so launch doesn't probe the machine for them.
    }

    public GateLimitRow Jobs { get; }

    public GateLimitRow Load { get; }

    public GateLimitRow Memory { get; }

    public IReadOnlyList<GateLimitRow> Limits { get; }

    /// <summary>Shown when gate.json couldn't be written.</summary>
    public string? LimitsNote
    {
        get => _limitsNote;
        private set => Set(ref _limitsNote, value);
    }

    /// <summary>
    /// Keeps gate.json's mode on the app's, leaving the limits set by hand alone,
    /// so ballast gate follows the mode picked in Ballast.
    /// </summary>
    public static void SyncMode(TuningMode mode, string? file = null)
    {
        file ??= GateSettings.DefaultFile();
        try
        {
            var settings = GateSettings.Read(file);
            if (settings.Mode != mode) (settings with { Mode = mode }).Save(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ballast gate keeps the last mode it read; the next change tries again.
        }
    }

    /// <summary>Reads gate.json and the Claude Code setup again, for when Settings opens.</summary>
    public async void Refresh()
    {
        SyncMode(_mode(), _file);
        _settings = GateSettings.Read(_file);
        ShowLimits();
        if (HasTool && !_working && _steps is null) SetUp = await Task.Run(ReadSetUp);
    }

    /// <summary>The mode changed in the app: gate.json follows it, keeping the limits set here.</summary>
    public void ModeChanged()
    {
        SyncMode(_mode(), _file);
        _settings = GateSettings.Read(_file);
        ShowLimits();
    }

    private void Change(Func<GateSettings, GateSettings> edit)
    {
        try
        {
            var onDisk = GateSettings.Read(_file);
            var next = edit(onDisk with { Mode = _mode() });
            if (next != onDisk) next.Save(_file);
            _settings = next;
            LimitsNote = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LimitsNote = $"Couldn't save the limits: {ex.Message}";
        }
        ShowLimits();
    }

    private void ShowLimits()
    {
        var mode = _mode();
        var limits = (_settings with { Mode = mode }).Resolve(_machine());
        Jobs.Show(limits.Jobs, _settings.Jobs is not null, mode);
        Load.Show(limits.Load, _settings.Load is not null, mode);
        Memory.Show(limits.MemoryFreePercent, _settings.MemoryFreePercent is not null, mode);
    }

    // Claude Code

    /// <summary>
    /// The ballast tool bundled with the app. build.ps1 puts it in bin\ beside
    /// Ballast.exe, since Windows sees ballast.exe and Ballast.exe as one name.
    /// </summary>
    public static string? Tool
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "bin", "ballast.exe");
            return File.Exists(path) ? path : null;
        }
    }

    public bool HasTool => Tool is not null;

    public bool SetUp
    {
        get => _setUp;
        private set
        {
            if (!Set(ref _setUp, value)) return;
            Raise(nameof(StatusTitle));
            Raise(nameof(StatusDetail));
        }
    }

    public bool Working
    {
        get => _working;
        private set
        {
            if (!Set(ref _working, value)) return;
            Raise(nameof(SetupText));
            Raise(nameof(ApplyText));
            Raise(nameof(UndoText));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>What setting up would do, while the user decides; null otherwise.</summary>
    public IReadOnlyList<string>? Steps
    {
        get => _steps;
        private set
        {
            if (!Set(ref _steps, value)) return;
            Raise(nameof(Confirming));
        }
    }

    public bool Confirming => _steps is not null;

    public string? Note
    {
        get => _note;
        private set => Set(ref _note, value);
    }

    public string StatusTitle => _setUp ? "Its Bash commands go through the gate" : "Not set up";

    public string StatusDetail => _setUp
        ? "Heavy jobs wait their turn with the limits above. Undo puts Claude Code's settings back."
        : "Adds one hook to Claude Code's settings, so the heavy jobs it starts wait their turn with the limits above.";

    public string SetupText => _working ? "Checking…" : "Set up…";

    public string ApplyText => _working ? "Setting up…" : "Set up";

    public string UndoText => _working ? "Undoing…" : "Undo";

    public Command StartSetup { get; }

    public Command Cancel { get; }

    public Command Apply { get; }

    public Command Undo { get; }

    /// <summary>Whether Claude Code's settings carry the hook this app wrote; false when they can't be read.</summary>
    private static bool ReadSetUp()
    {
        try
        {
            return ClaudeCodeSetup.Default().IsSetUp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException)
        {
            return false;
        }
    }

    private async Task PreviewAsync()
    {
        if (Tool is not { } tool) return;
        Working = true;
        try
        {
            var plan = await Task.Run(() => ClaudeCodeSetup.Default().Preview(tool));
            Note = null;
            if (plan.Done) SetUp = await Task.Run(ReadSetUp);
            else Steps = plan.Steps;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Note = string.IsNullOrEmpty(ex.Message) ? "Couldn't check Claude Code's settings." : ex.Message;
        }
        finally
        {
            Working = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (Tool is not { } tool) return;
        Working = true;
        try
        {
            await Task.Run(() => ClaudeCodeSetup.Default().Apply(tool));
            Note = null;
        }
        catch (FormatException ex)
        {
            Note = $"{ex.Message}, so nothing was changed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Note = string.IsNullOrEmpty(ex.Message) ? "Couldn't set Claude Code up." : ex.Message;
        }
        finally
        {
            Steps = null;
            SetUp = await Task.Run(ReadSetUp);
            _settings = GateSettings.Read(_file);
            ShowLimits();
            Working = false;
        }
    }

    private async Task UndoAsync()
    {
        Working = true;
        try
        {
            await Task.Run(() => ClaudeCodeSetup.Default().Undo());
            Note = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Note = string.IsNullOrEmpty(ex.Message) ? "Couldn't undo." : ex.Message;
        }
        finally
        {
            SetUp = await Task.Run(ReadSetUp);
            Working = false;
        }
    }
}
