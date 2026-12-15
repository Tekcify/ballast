using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Ballast.Platform;

namespace Ballast.UI;

public sealed class StorageRow : Observable
{
    private readonly StorageViewModel _owner;
    private bool _isPicked;

    public StorageRow(StorageViewModel owner, CleanupItem item, bool picked, ulong largest)
    {
        _owner = owner;
        Item = item;
        _isPicked = picked;
        Fraction = largest == 0 ? 0 : (double)item.SizeBytes / largest;
        Reveal = new Command(() => StorageManagerViewModel.Reveal(Item.Path), _ => !Item.IsRecycleBin);
    }

    public Command Reveal { get; }
    public bool IsLocked => !Item.IsSelectable;
    public string LockedTip => Item.HeldBy is { } holder
        ? $"{holder} is using this right now. Click to show it in Explorer."
        : "Ballast won't clear this one. Click to show it in Explorer.";

    public CleanupItem Item { get; }
    public string Id => Item.Path;
    public string Title => Item.Title;
    public string RiskLabel => Item.Risk.Label();
    public Brush RiskBrush => Palette.Risk(Item.Risk);
    public Brush RiskFill => Palette.Tint(Palette.Risk(Item.Risk), 0x26);
    public string SizeText => Fmt.Bytes(Item.SizeBytes);
    public double Fraction { get; }
    public IReadOnlyList<MeterSegment> Bar => [new(RiskBrush, Fraction)];
    public bool IsSelectable => Item.IsSelectable;
    public string Reason
    {
        get
        {
            var why = Item.HeldBy is { } holder ? $"In use by {holder}." : Item.Reason;
            return IsLocked ? $"{Item.Category} · {why}" : why;
        }
    }
    public Brush? ReasonBrush => Item.IsProtected ? Palette.Warning : null;
    public bool IsHeld => Item.IsProtected;
    public string Path => Item.IsRecycleBin ? "Recycle Bin on every drive" : Item.Path;

    public string Meta
    {
        get
        {
            if (IsLocked) return "";
            var now = DateTime.UtcNow;
            var parts = new List<string> { Item.Category };
            if (Item.IsBusy(now)) parts.Add("busy rn");
            else if (Item.ProjectActive == true) parts.Add("active project");
            else if (Item.Idle(now) is { } idle && idle >= TimeSpan.FromDays(1)) parts.Add($"untouched for {Fmt.Duration(idle)}");
            return string.Join(" · ", parts);
        }
    }

    public bool IsPicked
    {
        get => _isPicked;
        set
        {
            if (!IsSelectable) value = false;
            if (Set(ref _isPicked, value)) _owner.PickChanged(this);
        }
    }
}

public sealed class StorageViewModel : Observable
{
    private readonly MonitorViewModel _monitor;
    private readonly StorageSystem _system = new();
    private readonly List<CleanupItem> _items = [];
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _isScanning;
    private bool _isCleaning;
    private bool _confirming;
    private string _progressText = "";
    private string? _resultText;
    private DateTime? _scanStartedAt;
    private TimeSpan? _lastScanTook;
    private bool _fromCache;
    private ScanProgress? _progress;

    public double ActiveProjectDays => Math.Clamp(_monitor.Settings.ActiveProjectDays, 1, 60);

    public StorageViewModel(MonitorViewModel monitor)
    {
        _monitor = monitor;
        Scan = new Command(() => { if (IsScanning) StopScan(); else _ = ScanAsync(); });
        SmartPick = new Command(() => SmartPickIn(_items), _ => !IsBusy && _items.Count > 0);
        ClearPicks = new Command(() => { _picked.Clear(); Refresh(); }, _ => !IsBusy && _picked.Count > 0);
        Clean = new Command(() => Confirming = true, _ => !IsBusy && PickedBytes > 0);
        Confirm = new Command(() => _ = CleanAsync(), _ => !IsBusy && PickedBytes > 0);
        Cancel = new Command(() => Confirming = false);
        OpenLog = new Command(() =>
        {
            if (File.Exists(LogPath)) Process.Start(new ProcessStartInfo(LogPath) { UseShellExecute = true });
        });
        OpenManager = new Command(() => StorageWindow.Open(this));

        var cached = ScanCache.Load(CachePath, p => Directory.Exists(p) || File.Exists(p));
        if (cached.Count > 0)
        {
            _items.AddRange(cached);
            _fromCache = true;
            foreach (var item in cached.Where(i => i.IsDefaultPick(DateTime.UtcNow))) _picked.Add(item.Path);
        }
        Refresh();
    }

    public static string CachePath => System.IO.Path.Combine(Probes.DataFolder, "last-scan-v2.json");
    public static string LogPath => System.IO.Path.Combine(Probes.DataFolder, "cleanup-log.jsonl");

    public ObservableCollection<StorageRow> Rows { get; } = [];

    public Command Scan { get; }
    public Command SmartPick { get; }
    public Command ClearPicks { get; }
    public Command Clean { get; }
    public Command Confirm { get; }
    public Command Cancel { get; }
    public Command OpenLog { get; }
    public Command OpenManager { get; }

    public event Action? Changed;
    public event Action? ProgressChanged;

    public IReadOnlyList<CleanupItem> Items => _items;
    public bool IsPicked(CleanupItem item) => _picked.Contains(item.Path);
    public IReadOnlyList<CleanupItem> PickedItems => _items.Where(i => _picked.Contains(i.Path) && i.IsSelectable).ToList();
    public ScanProgress? Progress => IsBusy ? _progress : null;
    public DateTime? LastScanAt => _monitor.Settings.LastScanAt;
    public DiskSample? Disk => _monitor.Disk;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!Set(ref _isScanning, value)) return;
            Raise(string.Empty);
            Changed?.Invoke();
        }
    }

    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (!Set(ref _isCleaning, value)) return;
            Raise(string.Empty);
            Changed?.Invoke();
        }
    }

    public bool IsBusy => IsScanning || IsCleaning;

    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (!Set(ref _confirming, value)) return;
            Raise(string.Empty);
            Changed?.Invoke();
        }
    }

    public string ProgressText
    {
        get => _progressText;
        private set => Set(ref _progressText, value);
    }

    public string? ResultText
    {
        get => _resultText;
        private set => Set(ref _resultText, value);
    }

    public bool IncludeDependencies
    {
        get => _monitor.Settings.IncludeDependencyFolders;
        set
        {
            if (_monitor.Settings.IncludeDependencyFolders == value) return;
            _monitor.Settings.IncludeDependencyFolders = value;
            _monitor.Preferences.Save();
            Raise();
        }
    }

    public bool SortBySize
    {
        get => _monitor.Settings.RankStorageBySize;
        set
        {
            if (_monitor.Settings.RankStorageBySize == value) return;
            _monitor.Settings.RankStorageBySize = value;
            _monitor.Preferences.Save();
            Refresh();
        }
    }

    public string ScanButtonText => IsScanning ? "Stop" : (_items.Count == 0 ? "Scan" : "Rescan");
    public ulong FoundBytes => _items.Where(i => i.Risk.IsSelectable()).Aggregate(0UL, (s, i) => s + i.SizeBytes);
    public ulong PickedBytes => _items.Where(i => _picked.Contains(i.Path) && i.IsSelectable).Aggregate(0UL, (s, i) => s + i.SizeBytes);
    public ulong? Reclaimable => _items.Count == 0 ? null : _items.Where(i => i.IsSmartPick(DateTime.UtcNow)).Aggregate(0UL, (s, i) => s + i.SizeBytes);
    public string PickedText => Fmt.Bytes(PickedBytes);
    public string FoundText => $"picked · {Fmt.Bytes(FoundBytes)} found";
    public bool HasItems => _items.Count > 0;
    public string PickCountText => $"{Rows.Count(r => r.IsPicked)} of {Rows.Count(r => r.IsSelectable)} picked";
    public string CleanButtonText => PickedBytes == 0 ? "Pick something" : $"Clear {Fmt.Bytes(PickedBytes)}";
    public string ConfirmText => ConfirmSentence();
    public bool HasRecycleBound => _items.Any(i => _picked.Contains(i.Path) && i.UsesRecycleBin);

    public IReadOnlyList<MeterSegment> DiskSegments
    {
        get
        {
            if (_monitor.Disk is not { } disk || disk.TotalBytes == 0) return [];
            var total = (double)disk.TotalBytes;
            var picked = Math.Min(PickedBytes, disk.UsedBytes);
            return
            [
                new(Palette.DiskUsed, (disk.UsedBytes - picked) / total),
                new(Palette.AppMemory, picked / total),
            ];
        }
    }

    public string DiskText => _monitor.Disk is { } disk
        ? $"{Fmt.Bytes(disk.AvailableBytes)} free of {Fmt.Bytes(disk.TotalBytes)}"
        : "";

    public string StatusText
    {
        get
        {
            if (IsScanning) return ProgressText;
            if (IsCleaning) return ProgressText;
            if (_items.Count == 0) return "Nothing measured yet. Scan to see what's taking space.";
            var order = SortBySize ? "Biggest ones up top." : "Grouped by type.";
            if (_fromCache) return $"From your last scan. {order}";
            var took = _lastScanTook is { } t ? $" in {Fmt.Duration(t)}" : "";
            return $"Found {Fmt.Plural(_items.Count, "spot")}{took}. {order}";
        }
    }

    public string? LeftAloneText
    {
        get
        {
            var held = _items.Count(i => i.IsProtected);
            return held == 0 ? null : $"Left {Fmt.Plural(held, "spot")} alone since something's running in there.";
        }
    }

    private string ConfirmSentence()
    {
        var picked = PickedItems;
        var recycled = picked.Where(i => i.UsesRecycleBin).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        var deleted = PickedBytes - recycled;
        if (recycled == 0) return $"Delete {Fmt.Bytes(deleted)}? This can't be undone.";
        if (deleted == 0) return $"Move {Fmt.Bytes(recycled)} to the Recycle Bin?";
        return $"Delete {Fmt.Bytes(deleted)} and move {Fmt.Bytes(recycled)} to the Recycle Bin?";
    }

    public void PickChanged(StorageRow row)
    {
        if (row.IsPicked) _picked.Add(row.Id);
        else _picked.Remove(row.Id);
        Confirming = false;
        RaiseTotals();
    }

    public void MaybeAutoScan()
    {
        var settings = _monitor.Settings;
        if (!settings.AutoScanEnabled || IsBusy) return;
        if (settings.LastScanAt is { } last && DateTime.UtcNow - last < TimeSpan.FromHours(settings.AutoScanHours)) return;
        _ = ScanAsync();
    }

    public async Task ScanAsync()
    {
        if (IsBusy) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var found = new List<CleanupItem>();
        var dispatcher = Application.Current.Dispatcher;

        ResultText = null;
        Confirming = false;
        _scanStartedAt = DateTime.UtcNow;
        ProgressText = "Hunting for build caches";
        _progress = new ScanProgress(ProgressText, 0, 1);
        IsScanning = true;

        try
        {
            var scanner = new StorageScanner(Probes.Folders, _system);
            var gate = new object();
            ScanProgress? latest = null;
            var pending = new List<CleanupItem>();
            var progressQueued = false;
            var itemsQueued = false;
            await scanner.ScanAsync(
                IncludeDependencies,
                progress =>
                {
                    lock (gate)
                    {
                        latest = progress;
                        if (progressQueued) return;
                        progressQueued = true;
                    }
                    dispatcher.BeginInvoke(() =>
                    {
                        ScanProgress current;
                        lock (gate)
                        {
                            current = latest.GetValueOrDefault();
                            progressQueued = false;
                        }
                        ProgressText = current.Total > 1 ? $"{current.Stage} · {current.Completed} of {current.Total}" : current.Stage;
                        _progress = current;
                        Raise(nameof(StatusText));
                        ProgressChanged?.Invoke();
                    }, DispatcherPriority.Background);
                },
                items =>
                {
                    lock (gate)
                    {
                        pending.AddRange(items);
                        if (itemsQueued) return;
                        itemsQueued = true;
                    }
                    dispatcher.BeginInvoke(() =>
                    {
                        lock (gate)
                        {
                            found.AddRange(pending);
                            pending.Clear();
                            itemsQueued = false;
                        }
                        Merge(found, final: false);
                    }, DispatcherPriority.Background);
                },
                token,
                ActiveProjectDays);

            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            lock (gate)
            {
                found.AddRange(pending);
                pending.Clear();
            }
            Merge(found, final: true);
            _lastScanTook = DateTime.UtcNow - _scanStartedAt;
            _monitor.Settings.LastScanAt = DateTime.UtcNow;
            _monitor.Preferences.Save();
            ScanCache.Save(_items, CachePath);
        }
        catch (OperationCanceledException)
        {
            ResultText = "Scan stopped. What it measured so far is below.";
        }
        finally
        {
            IsScanning = false;
            _cts.Dispose();
            _cts = null;
            Refresh();
        }
    }

    public void StopScan() => _cts?.Cancel();

    private void Merge(List<CleanupItem> found, bool final)
    {
        var now = DateTime.UtcNow;
        if (_fromCache || final)
        {
            var keep = _picked.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _items.Clear();
            _picked.Clear();
            _fromCache = false;
            foreach (var item in found)
            {
                if (keep.Contains(item.Path) ? item.IsSelectable && !item.IsBusy(now) : item.IsDefaultPick(now))
                    _picked.Add(item.Path);
            }
            _items.AddRange(found);
        }
        else
        {
            var known = _items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in found)
            {
                if (!known.Add(item.Path)) continue;
                _items.Add(item);
                if (item.IsDefaultPick(now)) _picked.Add(item.Path);
            }
        }
        Refresh();
    }

    internal void Preview(IReadOnlyList<CleanupItem> items)
    {
        _items.Clear();
        _items.AddRange(items);
        _picked.Clear();
        foreach (var item in items.Where(i => i.IsDefaultPick(DateTime.UtcNow))) _picked.Add(item.Path);
        _fromCache = true;
        Refresh();
    }

    public void Toggle(CleanupItem item)
    {
        if (!item.IsSelectable || IsBusy) return;
        if (!_picked.Remove(item.Path)) _picked.Add(item.Path);
        Confirming = false;
        Refresh();
    }

    public void SmartPickIn(IReadOnlyList<CleanupItem> items)
    {
        var now = DateTime.UtcNow;
        var picks = items.Where(i => i.IsSmartPick(now)).ToList();
        foreach (var item in items) _picked.Remove(item.Path);
        foreach (var item in picks) _picked.Add(item.Path);

        var dormant = picks.Count(i => i.Risk == Risk.Review);
        var skippedActive = items.Count(i => i.IsSelectable && i.ProjectActive == true);
        var line = picks.Count == 0
            ? "Nothing's safe to auto pick rn. Tick what you want by hand."
            : dormant > 0
                ? $"Picked the safe stuff plus {Fmt.Plural(dormant, "rebuildable thing")} nobody's touched in a while."
                : "Picked the safe stuff. Nothing else has been sitting long enough.";
        if (skippedActive > 0) line += $" Left {skippedActive} alone in projects you worked on lately.";
        ResultText = line;
        Confirming = false;
        Refresh();
    }

    public void PickSafeIn(IReadOnlyList<CleanupItem> items)
    {
        var now = DateTime.UtcNow;
        foreach (var item in items) _picked.Remove(item.Path);
        foreach (var item in items.Where(i => i.IsDefaultPick(now))) _picked.Add(item.Path);
        Confirming = false;
        Refresh();
    }

    public void UnpickIn(IReadOnlyList<CleanupItem> items)
    {
        foreach (var item in items) _picked.Remove(item.Path);
        Confirming = false;
        Refresh();
    }

    public async Task CleanAsync()
    {
        if (IsBusy) return;
        var chosen = PickedItems;
        if (chosen.Count == 0) return;
        var dispatcher = Application.Current.Dispatcher;
        Confirming = false;
        ResultText = null;
        _progress = new ScanProgress("Clearing", 0, chosen.Count);
        IsCleaning = true;
        ProgressText = "Clearing";

        try
        {
            var report = await Task.Run(() => new Cleaner(Probes.Folders, _system, LogPath).Clean(
                chosen,
                p => dispatcher.BeginInvoke(() =>
                {
                    ProgressText = p.Stage == "Done" ? "Done" : $"Clearing {p.Stage} · {p.Completed + 1} of {p.Total}";
                    _progress = p with { Stage = ProgressText };
                    Raise(nameof(StatusText));
                    ProgressChanged?.Invoke();
                }),
                CancellationToken.None,
                DateTime.UtcNow));

            var failed = report.Failures.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _items.RemoveAll(i => chosen.Contains(i) && !failed.Contains(i.Path));
            _picked.RemoveWhere(p => !failed.Contains(p));
            var note = report.Failures.Count > 0 ? $" Skipped: {report.Failures[0].Reason}." : "";
            ResultText = report.Summary + "." + note;
            ScanCache.Save(_items, CachePath);
            _monitor.AddCleanWin(report.FreedBytes - Math.Min(report.RecycledBytes, report.FreedBytes));
        }
        finally
        {
            IsCleaning = false;
            Refresh();
            await _monitor.SampleAsync();
        }
    }

    private void Refresh()
    {
        var largest = _items.Count == 0 ? 0 : _items.Max(i => i.SizeBytes);
        var bySize = StorageOrdering.Sorted(_items, StorageSort.Size);
        var ordered = SortBySize ? bySize : StorageOrdering.Sections(bySize).SelectMany(s => s.Items);

        Rows.Clear();
        foreach (var item in ordered)
        {
            Rows.Add(new StorageRow(this, item, _picked.Contains(item.Path), largest));
        }
        Raise(string.Empty);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        Changed?.Invoke();
    }

    private void RaiseTotals()
    {
        Raise(nameof(PickedText));
        Raise(nameof(PickCountText));
        Raise(nameof(CleanButtonText));
        Raise(nameof(ConfirmText));
        Raise(nameof(DiskSegments));
        Raise(nameof(Confirming));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        Changed?.Invoke();
    }

    public string? DiskForecastText => _monitor.DiskForecastText;
    public Core.Severity DiskForecastTone => _monitor.DiskForecastTone;

    public void DiskSampled()
    {
        Raise(nameof(DiskSegments));
        Raise(nameof(DiskText));
        Raise(nameof(DiskForecastText));
        Raise(nameof(DiskForecastTone));
    }

    public void DiskChanged()
    {
        Raise(nameof(DiskSegments));
        Raise(nameof(DiskText));
        Raise(nameof(DiskForecastText));
        Raise(nameof(DiskForecastTone));
        Changed?.Invoke();
    }
}
