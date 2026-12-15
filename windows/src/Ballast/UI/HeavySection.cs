using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using Ballast.Platform;

namespace Ballast.UI;

/// <summary>
/// The Memory pane's Heavy apps section: running heavy apps and editor windows with
/// their tools, biggest first. Resting on a row slides its detail down; one row is
/// open at a time and it stays open while the pointer is in the section. Mirrors the
/// Mac's heavyBody.
/// </summary>
public sealed class HeavySection : Observable
{
    private static readonly TimeSpan OpenAfter = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan CloseAfter = TimeSpan.FromMilliseconds(400);

    private readonly DispatcherTimer _settle = new();
    private string? _pendingKey;
    private string? _openKey;

    private readonly Func<string, bool> _isBusy;
    private readonly Func<string, IReadOnlyList<ProcessRef>, Task> _quit;

    public HeavySection(Action openStorage, Action openCheckup, Func<string, bool> isBusy, Func<string, IReadOnlyList<ProcessRef>, Task> quit)
    {
        OpenStorage = new Command(openStorage);
        OpenCheckup = new Command(openCheckup);
        _isBusy = isBusy;
        _quit = quit;
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            SetOpen(_pendingKey);
        };
    }

    public ObservableCollection<HeavyEntry> Entries { get; } = [];

    /// <summary>Jupyter's idle kernels, shown in the Jupyter row's detail.</summary>
    public IdleKernelsLine Kernels { get; } = new();

    private readonly Dictionary<string, PylanceOff> _pylance = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The Pylance switch for a project folder or .code-workspace file, kept across
    /// samples so a confirm or an Undo survives the lines being rebuilt.
    /// </summary>
    public PylanceOff PylanceFor(PylanceSwitch target)
    {
        if (!_pylance.TryGetValue(target.Path, out var control)) _pylance[target.Path] = control = new PylanceOff(target);
        control.Recheck();
        return control;
    }
    public bool HasEntries => Entries.Count > 0;
    public Command OpenStorage { get; }
    public Command OpenCheckup { get; }

    /// <summary>The pointer rests on a row: open it after a moment, so sweeping across rows doesn't flicker.</summary>
    public void Hover(HeavyEntry entry) => Settle(entry.Key, OpenAfter);

    /// <summary>The pointer left the section: close the open row after a moment.</summary>
    public void Leave() => Settle(null, CloseAfter);

    public void Toggle(HeavyEntry entry)
    {
        _settle.Stop();
        SetOpen(_openKey == entry.Key ? null : entry.Key);
    }

    public bool IsBusy(string name) => _isBusy(name);

    public void Quit(HeavyQuitTarget target) => _ = _quit(target.Name, target.Processes);

    /// <summary>An app started or finished quitting: rows show it in their Quit slot.</summary>
    public void RefreshBusy()
    {
        foreach (var entry in Entries) entry.RaiseQuit();
    }

    private void Settle(string? key, TimeSpan after)
    {
        _settle.Stop();
        if (key == _openKey) return;
        _pendingKey = key;
        _settle.Interval = after;
        _settle.Start();
    }

    private void SetOpen(string? key)
    {
        _openKey = key;
        foreach (var entry in Entries) entry.IsOpen = entry.Key == key;
        if (key == HeavyAppEntry.JupyterKey) _ = Kernels.LoadAsync();
    }

    /// <summary>
    /// Updates the rows in place, so an open row stays open and its unfold doesn't
    /// replay on every sample.
    /// </summary>
    public void Update(IReadOnlyList<HeavyEntry> fresh)
    {
        var wanted = fresh.OrderByDescending(e => e.MemoryBytes).ToList();
        var keys = wanted.Select(e => e.Key).ToHashSet();
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(Entries[i].Key)) Entries.RemoveAt(i);
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            var existing = Entries.FirstOrDefault(e => e.Key == wanted[i].Key);
            if (existing is null)
            {
                wanted[i].Owner = this;
                if (wanted[i] is HeavyAppEntry { Key: HeavyAppEntry.JupyterKey } jupyter) jupyter.Kernels = Kernels;
                wanted[i].IsOpen = wanted[i].Key == _openKey;
                Entries.Insert(i, wanted[i]);
                continue;
            }
            existing.CopyFrom(wanted[i]);
            var at = Entries.IndexOf(existing);
            if (at != i) Entries.Move(at, i);
        }
        if (_openKey is not null && !keys.Contains(_openKey)) _openKey = null;
        // While Jupyter's row is open, its kernels are read again now and then.
        if (_openKey == HeavyAppEntry.JupyterKey) _ = Kernels.RefreshAsync();
        Raise(nameof(HasEntries));
    }
}

/// <summary>A row in Heavy apps: what it is, a one-line glance, and a detail that slides down.</summary>
public abstract class HeavyEntry : Observable
{
    private bool _isOpen;

    protected HeavyEntry(string key)
    {
        Key = key;
        SlotCommand = new Command(PressSlot);
        FallbackCommand = new Command(PressFallback);
        DismissNote = new Command(() =>
        {
            _closeNote = null;
            _armed = false;
            RaiseQuit();
        });
    }

    public string Key { get; }
    public HeavySection? Owner { get; set; }
    public string Title { get; protected set; } = "";
    public ImageSource? Icon { get; protected set; }
    public bool HasIcon => Icon is not null;
    public ulong MemoryBytes { get; protected set; }
    public string MemoryText => Fmt.Bytes(MemoryBytes);
    public string Glance { get; protected set; } = "";

    /// <summary>
    /// The amber count after the glance, such as " · 1 needs a look". It points a closed
    /// row at its detail; once the row is open the detail says it, so it is hidden.
    /// </summary>
    public string GlanceWarning { get; protected set; } = "";

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            Raise(nameof(IsOpen));
            Raise(nameof(ShowsGlanceWarning));
        }
    }

    public bool ShowsGlanceWarning => GlanceWarning.Length > 0 && !IsOpen;

    private HeavyQuitTarget? _quit;
    private bool _engaged;
    private bool _armed;
    private string? _closeNote;

    /// <summary>The app this row's Quit ends; null when the row can't be quit.</summary>
    public HeavyQuitTarget? Quit
    {
        get => _quit;
        set
        {
            _quit = value;
            if (value is null)
            {
                _armed = false;
                _closeNote = null;
            }
            RaiseQuit();
        }
    }

    public bool IsBusy => _quit is { } quit && Owner?.IsBusy(quit.Name) == true;

    /// <summary>
    /// The slot at the right opens only while the pointer (or keyboard focus) is on
    /// the row, so at rest the figure sits at the card's edge, and eases aside for
    /// Quit or Close. Mirrors the Mac's UnfoldRow.
    /// </summary>
    public bool ShowsQuit => _quit is not null && (_engaged || _armed || IsBusy);

    /// <summary>
    /// The button stays in the slot while it opens and closes, clipped by it, so it
    /// slides in and back out with the slot, as in the Chrome popup, rather than popping.
    /// </summary>
    public bool ShowsSlotButton => _quit is not null && !IsBusy;

    /// <summary>An editor window's row closes just that window; its label stays Close while the slot shuts.</summary>
    private bool ClosesWindow => _quit?.Window is not null;

    public string SlotText => ClosesWindow ? "Close" : _armed ? "Sure?" : "Quit";

    public string SlotHelp => _quit is not { } quit ? ""
        : ClosesWindow ? $"Close the {quit.Window!.Project} window"
        : _armed ? quit.Confirm ?? ""
        : quit.Confirm ?? $"Quit {quit.Name}";

    public string SlotLabel => _quit is not { } quit ? ""
        : ClosesWindow ? $"Close the {quit.Window!.Project} window"
        : quit.Confirm ?? $"Quit {quit.Name}";

    /// <summary>Why Close didn't close, with the fallback to quitting the editor.</summary>
    public string? CloseNote => _closeNote;
    public bool HasCloseNote => _closeNote is not null && _quit is not null;
    public string FallbackText => _armed ? "Sure?" : $"Quit {_quit?.Name}";
    public string FallbackHelp => _quit?.Confirm ?? $"Quit {_quit?.Name}";

    public Command SlotCommand { get; }
    public Command FallbackCommand { get; }
    public Command DismissNote { get; }

    /// <summary>The pointer or keyboard focus came onto the row's line, or left it; leaving disarms.</summary>
    public void Engage(bool inside)
    {
        if (_engaged == inside) return;
        _engaged = inside;
        if (!inside) _armed = false;
        RaiseQuit();
    }

    private void PressSlot()
    {
        if (_quit is not { } quit) return;
        if (ClosesWindow)
        {
            Close(quit, quit.Window!);
            return;
        }
        QuitOrArm(quit);
    }

    private void PressFallback()
    {
        if (_quit is not { } quit) return;
        if (QuitOrArm(quit)) _closeNote = null;
        RaiseQuit();
    }

    /// <summary>When quitting would close more than this row, the first click asks and the second quits.</summary>
    private bool QuitOrArm(HeavyQuitTarget quit)
    {
        if (quit.Confirm is not null && !_armed)
        {
            _armed = true;
            RaiseQuit();
            return false;
        }
        _armed = false;
        RaiseQuit();
        Owner?.Quit(quit);
        return true;
    }

    private void Close(HeavyQuitTarget quit, HeavyWindowTarget window)
    {
        WindowCloseOutcome outcome;
        try { outcome = WindowCloser.Close(window.Pids, window.Project); }
        catch (Exception ex)
        {
            CrashLog.Write("close window", ex);
            outcome = WindowCloseOutcome.Failed;
        }
        _closeNote = outcome switch
        {
            WindowCloseOutcome.Closed => null,
            WindowCloseOutcome.NotFound or WindowCloseOutcome.Ambiguous =>
                $"Couldn't tell which {quit.Name} window is {window.Project}, so nothing was closed.",
            _ => $"{quit.Name} didn't let Ballast close that window.",
        };
        RaiseQuit();
    }

    public void RaiseQuit()
    {
        Raise(nameof(Quit));
        Raise(nameof(IsBusy));
        Raise(nameof(ShowsQuit));
        Raise(nameof(ShowsSlotButton));
        Raise(nameof(SlotText));
        Raise(nameof(SlotHelp));
        Raise(nameof(SlotLabel));
        Raise(nameof(CloseNote));
        Raise(nameof(HasCloseNote));
        Raise(nameof(FallbackText));
        Raise(nameof(FallbackHelp));
    }

    public void CopyFrom(HeavyEntry other)
    {
        _quit = other.Quit;
        if (_quit is null)
        {
            _armed = false;
            _closeNote = null;
        }
        Title = other.Title;
        Icon = other.Icon;
        MemoryBytes = other.MemoryBytes;
        Glance = other.Glance;
        GlanceWarning = other.GlanceWarning;
        CopyDetail(other);
        Raise(string.Empty);
    }

    protected abstract void CopyDetail(HeavyEntry other);
}

/// <summary>An editor window or terminal with its agents, MCP servers and language servers.</summary>
public sealed class ToolWindowEntry : HeavyEntry
{
    public ToolWindowEntry(string title, ulong memoryBytes, IReadOnlyList<ToolLineItem> lines) : base("window:" + title)
    {
        Title = title;
        MemoryBytes = memoryBytes;
        Lines = lines;
        var names = lines.Select(l => l.Name).ToList();
        Glance = names.Count switch
        {
            0 => "",
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
        };
        var flagged = lines.Count(l => l.IsWarning);
        GlanceWarning = flagged == 0 ? "" : $" · {flagged} {(flagged == 1 ? "needs" : "need")} a look";
    }

    public IReadOnlyList<ToolLineItem> Lines { get; private set; }

    protected override void CopyDetail(HeavyEntry other) => Lines = ((ToolWindowEntry)other).Lines;
}

/// <summary>A heavy app from the shared sheet: its clearable caches, Checkup lines and tips.</summary>
public sealed class HeavyAppEntry : HeavyEntry
{
    public const string JupyterKey = "app:jupyter";

    public HeavyAppEntry(RunningHeavyApp running, IReadOnlyList<CleanupItem> scanned, IReadOnlyList<CheckItem> checks)
        : base("app:" + running.App.Id)
    {
        var app = running.App;
        Title = app.Name;
        Icon = IconCache.For(running.Group.ExecutablePath);
        MemoryBytes = running.Group.MemoryBytes;
        var caches = HeavyApps.Caches(app, scanned);
        Glance = HeavyApps.Glance(app, caches);
        Checks = checks.Where(c => app.Checkup.Contains(c.Id) && c.Passed is not null).ToList();
        var failing = Checks.Count(c => c.Passed == false);
        GlanceWarning = failing == 0 ? "" : $" · {failing} to fix";
        HasStorage = HeavyApps.WindowsStorage(app).Count > 0;
        Caches = caches.Select(c => new HeavyCacheLine(c.Title, Fmt.Bytes(c.Bytes))).ToList();
        StorageNote = HeavyApps.StorageNote(app, caches, scanned.Count > 0);
        ShowsOpenStorage = scanned.Count == 0 || caches.Count > 0;
        Tips = HeavyApps.WindowsTips(app)
            .Select(t => new HeavyTipLine(t.Kind == "show", t.Title ?? "", t.Kind == "show" ? t.Windows ?? "" : t.Text ?? "", t.Warning))
            .ToList();
    }

    public bool HasStorage { get; private set; }
    public IReadOnlyList<HeavyCacheLine> Caches { get; private set; } = [];
    public string StorageNote { get; private set; } = "";
    public bool ShowsOpenStorage { get; private set; }
    public IReadOnlyList<CheckItem> Checks { get; private set; } = [];
    public IReadOnlyList<HeavyTipLine> Tips { get; private set; } = [];

    /// <summary>Idle kernels, for Jupyter only. Kept when the row's detail is refreshed.</summary>
    public IdleKernelsLine? Kernels { get; set; }

    protected override void CopyDetail(HeavyEntry other)
    {
        var app = (HeavyAppEntry)other;
        HasStorage = app.HasStorage;
        Caches = app.Caches;
        StorageNote = app.StorageNote;
        ShowsOpenStorage = app.ShowsOpenStorage;
        Checks = app.Checks;
        Tips = app.Tips;
    }
}

/// <summary>
/// The app a Heavy apps row's Quit ends, and the question to ask first when
/// quitting it closes more than the row shows. Mirrors the Mac's HeavyQuitTarget.
/// </summary>
public sealed record HeavyQuitTarget(string Name, IReadOnlyList<ProcessRef> Processes, string? Confirm = null, HeavyWindowTarget? Window = null);

/// <summary>For an editor window: the editor's processes and the project the window shows, so Close can close just that window.</summary>
public sealed record HeavyWindowTarget(IReadOnlyList<int> Pids, string Project);

public sealed record HeavyCacheLine(string Title, string SizeText);

/// <summary>A tip: a setting with where to find it (show), or a note (know), with an optional caution.</summary>
public sealed record HeavyTipLine(bool IsSetting, string Title, string Body, string? Warning)
{
    public bool HasWarning => !string.IsNullOrEmpty(Warning);
}

/// <summary>
/// Jupyter's idle kernels, with a confirmed one-click shutdown through Jupyter's own
/// API. Read off the UI thread when the row opens, and again while it stays open;
/// nothing runs while it's closed. Mirrors the Mac's IdleKernelsLine.
/// </summary>
public sealed class IdleKernelsLine : Observable
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(30);

    private IReadOnlyList<IdleKernel>? _idle;
    private bool _confirming;
    private bool _busy;
    private bool _loading;
    private string? _result;
    private DateTime _loadedAt = DateTime.MinValue;

    public IdleKernelsLine()
    {
        Ask = new Command(() => { if (!_busy) Confirming = true; });
        Cancel = new Command(() => Confirming = false);
        Confirm = new Command(() => _ = ShutDownAsync());
    }

    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Confirm { get; }

    public bool IsLooking => _idle is null;
    public bool HasIdle => _idle is { Count: > 0 };
    public bool ShowsEmpty => _idle is { Count: 0 };
    public int Count => _idle?.Count ?? 0;

    public string EmptyText => _result ?? $"No kernel has sat idle for over {(int)JupyterKernels.IdleAfter.TotalMinutes} minutes.";

    public string Summary
    {
        get
        {
            if (_idle is not { Count: > 0 } idle) return "";
            var longest = idle.Max(i => i.IdleFor);
            var kernels = idle.Count == 1 ? "1 kernel" : $"{idle.Count} kernels";
            return $"{kernels} idle with no notebook open, up to {Fmt.Duration(longest)}";
        }
    }

    public string AskText => _busy ? "Shutting down…" : $"Shut down {Count}";
    public bool CanAsk => !_busy;
    public bool ShowsAsk => HasIdle && !_confirming;
    public string ConfirmText => $"Variables held in {(Count == 1 ? "that kernel" : "those kernels")} are lost; the notebook files stay.";
    public string ConfirmButton => $"Shut down {Count}";

    public bool Confirming
    {
        get => _confirming;
        private set
        {
            if (_confirming == value) return;
            _confirming = value;
            Raise(string.Empty);
        }
    }

    /// <summary>Reads the kernels now, unless a read or a shutdown is under way.</summary>
    public async Task LoadAsync()
    {
        if (_loading || _busy) return;
        _loading = true;
        try
        {
            var idle = await Task.Run(() => JupyterKernels.FindIdleAsync());
            _loadedAt = DateTime.UtcNow;
            // Don't swap the list out from under an open confirm.
            if (!_confirming) _idle = idle;
        }
        catch (Exception ex)
        {
            CrashLog.Write("jupyter kernels", ex);
            _idle ??= [];
        }
        finally
        {
            _loading = false;
            Raise(string.Empty);
        }
    }

    /// <summary>Reads the kernels again when the last read is a while old.</summary>
    public Task RefreshAsync() => DateTime.UtcNow - _loadedAt < RefreshAfter ? Task.CompletedTask : LoadAsync();

    private async Task ShutDownAsync()
    {
        if (_busy || _idle is not { Count: > 0 } targets) return;
        _confirming = false;
        _busy = true;
        Raise(string.Empty);
        var done = 0;
        IReadOnlyList<IdleKernel> left = [];
        try
        {
            done = await Task.Run(async () =>
            {
                var count = 0;
                foreach (var target in targets)
                {
                    if (await JupyterKernels.ShutDownAsync(target)) count++;
                }
                return count;
            });
            left = await Task.Run(() => JupyterKernels.FindIdleAsync());
        }
        catch (Exception ex)
        {
            CrashLog.Write("jupyter shutdown", ex);
        }
        _busy = false;
        _result = done == 0 ? "Jupyter didn't shut any down." : $"Shut down {(done == 1 ? "1 kernel" : $"{done} kernels")}.";
        _idle = left;
        _loadedAt = DateTime.UtcNow;
        Raise(string.Empty);
    }
}

/// <summary>
/// One click, confirmed, to stop Pylance in a window with no Python in it: adds one
/// line to the window's settings (the project's .vscode\settings.json, or the
/// .code-workspace file it was opened from), with Undo. Mirrors the Mac's PylanceOffControl.
/// </summary>
public sealed class PylanceOff : Observable
{
    private static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(30);

    private bool _confirming;
    private WorkspaceSettings.Change? _change;
    private string? _note;
    private bool _isOff;
    private DateTime _checkedAt = DateTime.MinValue;

    public PylanceOff(PylanceSwitch target)
    {
        Target = target;
        Project = target.Name is { Length: > 0 } name ? name : target.Path;
        Ask = new Command(() => { _confirming = true; Raise(string.Empty); });
        Cancel = new Command(() => { _confirming = false; Raise(string.Empty); });
        Confirm = new Command(TurnOff);
        Undo = new Command(UndoChange);
    }

    public PylanceSwitch Target { get; }
    public string Project { get; }
    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Confirm { get; }
    public Command Undo { get; }

    public bool IsDone => _change is not null;
    public bool Confirming => _change is null && _confirming;
    public bool ShowsAsk => _change is null && !_confirming && !_isOff;
    public string AskText => $"Turn off for {Project}";
    public string ConfirmText => $"Adds \"python.languageServer\": \"None\" to {Place}. Nothing else in the file changes, and Undo takes it out.";
    public string DoneText => $"Off for {Project}. Reload the VS Code window to free its memory.";
    public string? Note => _note;

    /// <summary>The file the line goes in, as the confirmation names it.</summary>
    private string Place => Target.IsWorkspaceFile
        ? $"the settings in {Path.GetFileName(Target.Path)}"
        : $".vscode/settings.json in {Project}";

    private bool ReadIsOff() => Target.IsWorkspaceFile
        ? WorkspaceSettings.IsOffInFile(Target.Path)
        : WorkspaceSettings.IsOff(Target.Path);

    /// <summary>Reads whether the project already has Pylance off, at most every half minute.</summary>
    public void Recheck()
    {
        var now = DateTime.UtcNow;
        if (now - _checkedAt < RecheckAfter) return;
        _checkedAt = now;
        var off = ReadIsOff();
        if (off == _isOff) return;
        _isOff = off;
        Raise(string.Empty);
    }

    private void TurnOff()
    {
        _confirming = false;
        try
        {
            _change = Target.IsWorkspaceFile
                ? WorkspaceSettings.TurnPylanceOffInWorkspaceFile(Target.Path)
                : WorkspaceSettings.TurnPylanceOff(Target.Path);
            _note = null;
        }
        catch (WorkspaceSettings.RefusedException ex) when (ex.Failure == WorkspaceSettings.Failure.AlreadySet)
        {
            _note = $"{Project} already picks a Python language server, so Ballast left its settings alone.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceSettings.RefusedException)
        {
            _note = $"Couldn't change {Project}'s settings: {ex.Message}";
        }
        _isOff = ReadIsOff();
        _checkedAt = DateTime.UtcNow;
        Raise(string.Empty);
    }

    private void UndoChange()
    {
        if (_change is not { } change) return;
        try
        {
            WorkspaceSettings.Undo(change);
            _change = null;
            _note = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _note = $"Couldn't undo: {ex.Message}";
        }
        _isOff = ReadIsOff();
        _checkedAt = DateTime.UtcNow;
        Raise(string.Empty);
    }
}
