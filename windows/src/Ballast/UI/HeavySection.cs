using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;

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

    public HeavySection(Action openStorage, Action openCheckup)
    {
        OpenStorage = new Command(openStorage);
        OpenCheckup = new Command(openCheckup);
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            SetOpen(_pendingKey);
        };
    }

    public ObservableCollection<HeavyEntry> Entries { get; } = [];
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
                wanted[i].IsOpen = wanted[i].Key == _openKey;
                Entries.Insert(i, wanted[i]);
                continue;
            }
            existing.CopyFrom(wanted[i]);
            var at = Entries.IndexOf(existing);
            if (at != i) Entries.Move(at, i);
        }
        if (_openKey is not null && !keys.Contains(_openKey)) _openKey = null;
        Raise(nameof(HasEntries));
    }
}

/// <summary>A row in Heavy apps: what it is, a one-line glance, and a detail that slides down.</summary>
public abstract class HeavyEntry : Observable
{
    private bool _isOpen;

    protected HeavyEntry(string key) => Key = key;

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

    public void CopyFrom(HeavyEntry other)
    {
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
        HasStorage = app.Storage.Count > 0;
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

public sealed record HeavyCacheLine(string Title, string SizeText);

/// <summary>A tip: a setting with where to find it (show), or a note (know), with an optional caution.</summary>
public sealed record HeavyTipLine(bool IsSetting, string Title, string Body, string? Warning)
{
    public bool HasWarning => !string.IsNullOrEmpty(Warning);
}
