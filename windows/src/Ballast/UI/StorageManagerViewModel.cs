using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ballast.Platform;

namespace Ballast.UI;

public static class StorageGlyphs
{
    public const string Everything = "";

    public static string For(StorageGroup group) => group switch
    {
        StorageGroup.Caches => "",
        StorageGroup.Builds => "",
        StorageGroup.Dependencies => "",
        StorageGroup.Devices => "",
        StorageGroup.Ai => "",
        StorageGroup.Apps => "",
        _ => "",
    };
}

public sealed record SortOption(StorageSort Value, string Label);

public sealed class StorageGroupRow : Observable
{
    private string _totalText = "";
    private string? _pickedText;
    private bool _hasItems;

    public StorageGroupRow(StorageGroup? group)
    {
        Group = group;
        Title = group?.Title() ?? "Everything";
        Glyph = group is { } g ? StorageGlyphs.For(g) : StorageGlyphs.Everything;
    }

    public StorageGroup? Group { get; }
    public string Key => Group?.ToString() ?? "all";
    public string Title { get; }
    public string Glyph { get; }

    public string TotalText
    {
        get => _totalText;
        private set => Set(ref _totalText, value);
    }

    public string? PickedText
    {
        get => _pickedText;
        private set => Set(ref _pickedText, value);
    }

    public bool HasItems
    {
        get => _hasItems;
        private set => Set(ref _hasItems, value);
    }

    public string AccessibleName => PickedText is { } picked ? $"{Title}, {TotalText}, {picked}" : $"{Title}, {TotalText}";

    public void Update(IReadOnlyList<CleanupItem> items, Func<CleanupItem, bool> picked)
    {
        var members = items.Where(i => Group is null || i.Group == Group).ToList();
        HasItems = members.Count > 0;
        TotalText = HasItems ? Fmt.Bytes(members.Aggregate(0UL, (s, i) => s + i.SizeBytes)) : "None";
        var pickedBytes = members.Where(picked).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        PickedText = pickedBytes > 0 ? $"{Fmt.Bytes(pickedBytes)} picked" : null;
        Raise(nameof(AccessibleName));
    }
}

public interface IStorageEntry
{
    string Key { get; }
    bool IsHeader { get; }
}

public sealed class StorageSectionRow(StorageGroup group) : Observable, IStorageEntry
{
    private string _totalText = "";

    public StorageGroup Group { get; } = group;
    public string Key => "section:" + Group;
    public bool IsHeader => true;
    public string Title => Group.Title();
    public string AccessibleName => $"{Title}, {TotalText}";
    public string Glyph => StorageGlyphs.For(Group);

    public string TotalText
    {
        get => _totalText;
        set
        {
            if (Set(ref _totalText, value)) Raise(nameof(AccessibleName));
        }
    }
}

public sealed class StorageManagerRow : Observable, IStorageEntry
{
    private readonly StorageManagerViewModel _owner;
    private CleanupItem _item;
    private bool _isPicked;
    private double _share;

    public StorageManagerRow(StorageManagerViewModel owner, CleanupItem item, bool picked, double share)
    {
        _owner = owner;
        _item = item;
        _isPicked = picked;
        _share = share;
    }

    public CleanupItem Item => _item;
    public string Key => _item.Path;
    public bool IsHeader => false;
    public string Title => _item.Title;
    public string RiskLabel => _item.Risk.Label();
    public Brush RiskBrush => Palette.Risk(_item.Risk);
    public Brush RiskFill => Palette.Tint(Palette.Risk(_item.Risk), 0x26);
    public bool IsActiveProject => _item.ProjectActive == true;
    public string SizeText => Fmt.Bytes(_item.SizeBytes);
    public bool IsSelectable => _item.IsSelectable;
    public double RowOpacity => _item.IsSelectable || _item.IsProtected ? 1 : 0.72;
    public Brush? SubtitleBrush => _item.IsProtected ? Palette.Warning : null;
    public bool IsHeld => _item.IsProtected;

    public IReadOnlyList<MeterSegment> Bar =>
        [new(_item.IsSelectable ? Palette.Risk(_item.Risk) : Palette.Tint(Palette.Risk(_item.Risk), 0x5A), Math.Max(_share, 0.03))];

    public string Subtitle
    {
        get
        {
            if (_item.HeldBy is { } holder) return $"{holder} is using this right now";
            var parts = new List<string> { _item.Category };
            var now = DateTime.UtcNow;
            if (_item.IsBusy(now)) parts.Add("written to a few minutes ago");
            else if (_item.Idle(now) is { } idle) parts.Add(idle < TimeSpan.FromDays(1) ? "used today" : $"last used {Fmt.Duration(idle)} ago");
            return string.Join(" · ", parts);
        }
    }

    public string AccessibleName
    {
        get
        {
            var state = !_item.IsSelectable ? "not offered" : _isPicked ? "picked" : "not picked";
            return $"{Title}, {SizeText}, {RiskLabel}, {state}";
        }
    }

    public bool IsPicked
    {
        get => _isPicked;
        set
        {
            if (value == _isPicked || !IsSelectable) return;
            _owner.Toggle(this);
            Raise();
            Raise(nameof(AccessibleName));
        }
    }

    public void Update(CleanupItem item, bool picked, double share)
    {
        _item = item;
        _isPicked = picked;
        _share = share;
        Raise(string.Empty);
    }
}

public sealed class PeekRow(ContentPeek.Entry entry, ulong largest)
{
    public string Name => entry.Name;
    public string Glyph => entry.IsDirectory ? "" : "";
    public string SizeText => Fmt.Bytes(entry.SizeBytes);
    public IReadOnlyList<MeterSegment> Bar => [new(Palette.Tint(Palette.AppMemory, 0x99), largest == 0 ? 0 : Math.Max((double)entry.SizeBytes / largest, 0.04))];
    public string AccessibleName => $"{Name}, {SizeText}";
}

public sealed class ThumbnailRow : Observable
{
    private ImageSource? _image;

    public ThumbnailRow(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
    }

    public string Path { get; }
    public string Name { get; }
    public string AccessibleName => $"Open {Name}";

    public ImageSource? Image
    {
        get => _image;
        set => Set(ref _image, value);
    }
}

public sealed class StorageInspector : Observable
{
    private readonly StorageManagerViewModel _owner;
    private bool _isLoading;
    private string? _moreText;

    public StorageInspector(StorageManagerViewModel owner, CleanupItem item, bool picked)
    {
        _owner = owner;
        Item = item;
        IsPicked = picked;
    }

    public CleanupItem Item { get; }
    public bool IsPicked { get; }
    public string GroupLine => $"{Item.Group.Title()} · {Item.Category}";
    public string GroupGlyph => StorageGlyphs.For(Item.Group);
    public string Title => Item.Title;
    public string SizeText => Fmt.Bytes(Item.SizeBytes);
    public string RiskLabel => Item.Risk.Label();
    public Brush RiskBrush => Palette.Risk(Item.Risk);
    public Brush RiskFill => Palette.Tint(Palette.Risk(Item.Risk), 0x26);
    public string? HeldText => Item.HeldBy is { } holder ? $"{holder} is using this right now, so Ballast leaves it alone." : null;
    public string OutcomeText => Item.Risk.IsSelectable() ? Item.Outcome : "Not offered";
    public Brush OutcomeBrush => !Item.Risk.IsSelectable() ? Palette.TextNeutral : Item.UsesRecycleBin ? Palette.TextAccent : Palette.TextCritical;
    public string Reason => Item.Reason;
    public string? Note => Item.Note;
    public string Location => Item.IsRecycleBin ? "Recycle Bin on every drive" : Item.Path;
    public bool CanPick => Item.IsSelectable;
    public string PickText => IsPicked ? "Unpick" : "Pick";
    public bool CanReveal => !Item.IsRecycleBin;

    public string LastUsed
    {
        get
        {
            if (Item.Idle(DateTime.UtcNow) is not { } idle) return "Unknown";
            return idle < TimeSpan.FromDays(1) ? "Today" : $"{Fmt.Duration(idle)} ago";
        }
    }

    public string? ProjectLine
    {
        get
        {
            if (Item.ProjectRoot is not { } root) return null;
            var name = WinPath.IsInside(root, Probes.Home) ? string.Join("\\", WinPath.RelativeComponents(root, Probes.Home)) : root;
            var days = (int)_owner.ActiveProjectDays;
            return Item.ProjectActive switch
            {
                true => $"{name}, worked on in the last {days} days",
                false => $"{name}, quiet for {days}+ days",
                _ => name,
            };
        }
    }

    public ObservableCollection<PeekRow> Entries { get; } = [];
    public ObservableCollection<ThumbnailRow> Thumbnails { get; } = [];

    public bool IsLoading
    {
        get => _isLoading;
        set => Set(ref _isLoading, value);
    }

    public string? MoreText
    {
        get => _moreText;
        set => Set(ref _moreText, value);
    }

    public bool HasEntries => Entries.Count > 0;
    public bool HasThumbnails => Thumbnails.Count > 0;

    public Command TogglePick => _owner.ToggleFocused;
    public Command Reveal => _owner.RevealFocused;
    public Command OpenImage => _owner.OpenImage;

    public void Show(ContentPeek peek)
    {
        var largest = peek.Entries.Count == 0 ? 0 : peek.Entries.Max(e => e.SizeBytes);
        foreach (var entry in peek.Entries) Entries.Add(new PeekRow(entry, largest));
        foreach (var image in peek.Images) Thumbnails.Add(new ThumbnailRow(image));
        MoreText = peek.HiddenCount > 0 ? $"and {peek.HiddenCount} more · {Fmt.Bytes(peek.HiddenBytes)}" : null;
        IsLoading = false;
        Raise(nameof(HasEntries));
        Raise(nameof(HasThumbnails));
    }
}

public sealed class StorageManagerViewModel : Observable, IDisposable
{
    public double ActiveProjectDays => _storage.ActiveProjectDays;

    private readonly StorageViewModel _storage;
    private StorageGroupRow _selectedGroup;
    private string _query = "";
    private SortOption _sort;
    private IStorageEntry? _focused;
    private StorageInspector? _inspector;
    private CancellationTokenSource? _peekCts;
    private List<CleanupItem> _visible = [];

    public StorageManagerViewModel(StorageViewModel storage)
    {
        _storage = storage;
        Groups = new ObservableCollection<StorageGroupRow>(
            new[] { new StorageGroupRow(null) }.Concat(StorageGroups.All.Select(g => new StorageGroupRow(g))));
        _selectedGroup = Groups[0];
        SortOptions = Enum.GetValues<StorageSort>().Select(s => new SortOption(s, s.Label())).ToList();
        _sort = SortOptions[0];

        SmartPick = new Command(() => _storage.SmartPickIn(_visible), _ => CanPick);
        PickSafe = new Command(() => _storage.PickSafeIn(_visible), _ => CanPick);
        Unpick = new Command(() => _storage.UnpickIn(_visible), _ => CanPick);
        Scan = new Command(() =>
        {
            if (_storage.IsScanning) _storage.StopScan();
            else _ = _storage.ScanAsync();
        }, _ => !_storage.IsCleaning);
        Clear = new Command(() => _storage.Confirming = true, _ => !_storage.IsBusy && _storage.PickedBytes > 0);
        Cancel = new Command(() => _storage.Confirming = false);
        Confirm = new Command(() => _ = _storage.CleanAsync(), _ => !_storage.IsBusy && _storage.PickedBytes > 0);
        ClearSearch = new Command(() => Query = "");
        ToggleFocused = new Command(() =>
        {
            if (_inspector is { } inspector) _storage.Toggle(inspector.Item);
        });
        RevealFocused = new Command(() =>
        {
            if (_inspector is { CanReveal: true } inspector) Reveal(inspector.Item.Path);
        });
        OpenImage = new Command(p =>
        {
            if (p is string path && File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        });

        _storage.Changed += Rebuild;
        _storage.ProgressChanged += OnProgress;
        Rebuild();
    }

    public ObservableCollection<StorageGroupRow> Groups { get; }
    public ObservableCollection<IStorageEntry> Entries { get; } = [];
    public IReadOnlyList<SortOption> SortOptions { get; }

    public Command SmartPick { get; }
    public Command PickSafe { get; }
    public Command Unpick { get; }
    public Command Scan { get; }
    public Command Clear { get; }
    public Command Cancel { get; }
    public Command Confirm { get; }
    public Command ClearSearch { get; }
    public Command ToggleFocused { get; }
    public Command RevealFocused { get; }
    public Command OpenImage { get; }

    private bool CanPick => _storage.Items.Count > 0 && !_storage.IsCleaning;

    public StorageGroupRow SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (value is null || !Set(ref _selectedGroup, value)) return;
            _storage.Confirming = false;
            Rebuild();
        }
    }

    public string Query
    {
        get => _query;
        set
        {
            if (!Set(ref _query, value ?? "")) return;
            Rebuild();
        }
    }

    public SortOption Sort
    {
        get => _sort;
        set
        {
            if (value is null || !Set(ref _sort, value)) return;
            Rebuild();
        }
    }

    public IStorageEntry? Focused
    {
        get => _focused;
        set
        {
            if (value is StorageSectionRow) return;
            if (!Set(ref _focused, value)) return;
            LoadInspector();
        }
    }

    public StorageInspector? Inspector
    {
        get => _inspector;
        private set
        {
            if (Set(ref _inspector, value)) Raise(nameof(HasInspector));
        }
    }

    public bool HasInspector => _inspector is not null;

    public string HeaderTitle => _selectedGroup.Title;

    public string HeaderCaption
    {
        get
        {
            var items = Scoped().ToList();
            if (items.Count == 0) return _storage.IsScanning ? "Measuring…" : "Nothing here";
            var found = items.Where(i => i.IsSelectable).Aggregate(0UL, (s, i) => s + i.SizeBytes);
            return $"{Fmt.Plural(items.Count, "spot")} · {Fmt.Bytes(found)} you could clear";
        }
    }

    public bool HasItems => _storage.Items.Count > 0;
    public bool ShowList => HasItems && _visible.Count > 0;
    public bool ShowNoMatches => HasItems && _visible.Count == 0;
    public bool ShowEmpty => !HasItems;
    public string NoMatchesDetail => _query.Trim().Length == 0 ? "Nothing in this group yet." : "Try a different search.";
    public bool IsScanning => _storage.IsScanning;
    public bool IsIdle => !_storage.IsBusy;
    public string EmptyTitle => _storage.IsScanning ? "Scanning" : "Haven't scanned yet";

    public string EmptyDetail => _storage.IsScanning
        ? "Results land here as they're measured, biggest first."
        : "Ballast checks caches, build output, dependencies, emulators, AI tool files and the Recycle Bin, then sorts them into groups. Nothing gets deleted unless you pick it.";

    public bool IncludeDependencies
    {
        get => _storage.IncludeDependencies;
        set
        {
            _storage.IncludeDependencies = value;
            Raise();
        }
    }

    public string ScanText => _storage.IsScanning ? "Stop scan" : _storage.Items.Count == 0 ? "Scan now" : "Rescan";

    public string? LastScanText => _storage.LastScanAt is { } last
        ? $"Last scan {Fmt.Duration(DateTime.UtcNow - last)} ago"
        : null;

    public string DiskFreeText => _storage.Disk is { } disk ? Fmt.Bytes(disk.AvailableBytes) : "";
    public string DiskOfText => _storage.Disk is { } disk ? $"free of {Fmt.Bytes(disk.TotalBytes)}" : "";
    public bool HasDisk => _storage.Disk is not null;

    public IReadOnlyList<MeterSegment> DiskSegments
    {
        get
        {
            if (_storage.Disk is not { } disk || disk.TotalBytes == 0) return [];
            var total = (double)disk.TotalBytes;
            var used = disk.UsedBytes / total;
            var share = Math.Min((_storage.Reclaimable ?? 0) / total, used);
            return [new(Palette.DiskUsed, Math.Max(used - share, 0)), new(Palette.AppMemory, share)];
        }
    }

    public string? ReclaimableText => _storage.Reclaimable is { } bytes && bytes > 0 ? $"{Fmt.Bytes(bytes)} could be cleared" : null;

    public bool ShowProgress => _storage.Progress is not null;

    public string? StatusText
    {
        get
        {
            if (_storage.Progress is { } progress)
                return progress.Total > 1 && _storage.IsScanning ? $"{progress.Stage} · {progress.Completed} of {progress.Total}" : progress.Stage;
            return _storage.ResultText;
        }
    }

    public IReadOnlyList<MeterSegment> ProgressSegments => _storage.Progress is { Total: > 1 } p
        ? [new(Palette.AppMemory, (double)p.Completed / p.Total)]
        : [];

    public bool Confirming => _storage.Confirming;
    public bool NotConfirming => !_storage.Confirming;

    public string PickedCaption
    {
        get
        {
            var picked = _storage.PickedItems;
            if (picked.Count == 0) return "Nothing picked";
            var groups = picked.Select(i => i.Group).Distinct().Count();
            return $"{picked.Count} picked across {Fmt.Plural(groups, "group")}";
        }
    }

    public string ClearText => _storage.IsCleaning ? "Clearing…" : _storage.PickedBytes == 0 ? "Clear" : $"Clear {Fmt.Bytes(_storage.PickedBytes)}";
    public string ConfirmTitle => $"Clear {Fmt.Bytes(_storage.PickedBytes)}?";
    public string ConfirmDetail => StorageOrdering.Breakdown(_storage.PickedItems);

    public void Toggle(StorageManagerRow row) => _storage.Toggle(row.Item);

    public void ToggleEntry(IStorageEntry? entry)
    {
        if (entry is StorageManagerRow row) _storage.Toggle(row.Item);
    }

    public void Dispose()
    {
        _storage.Changed -= Rebuild;
        _storage.ProgressChanged -= OnProgress;
        _peekCts?.Cancel();
        _peekCts?.Dispose();
        _peekCts = null;
    }

    private IEnumerable<CleanupItem> Scoped() =>
        _storage.Items.Where(i => _selectedGroup.Group is null || i.Group == _selectedGroup.Group);

    private void Rebuild()
    {
        foreach (var group in Groups) group.Update(_storage.Items, _storage.IsPicked);

        _visible = StorageOrdering.Sorted(StorageOrdering.Filter(Scoped(), _query), _sort.Value).ToList();
        var wanted = new List<object>();
        if (_selectedGroup.Group is null)
        {
            foreach (var (group, items) in StorageOrdering.Sections(_visible))
            {
                wanted.Add(new SectionModel(group, items.Aggregate(0UL, (s, i) => s + i.SizeBytes)));
                wanted.AddRange(RowsFor(items));
            }
        }
        else
        {
            wanted.AddRange(RowsFor(_visible));
        }

        CollectionSync.Sync<IStorageEntry, object>(
            Entries,
            wanted,
            model => model is SectionModel section ? "section:" + section.Group : ((RowModel)model).Item.Path,
            entry => entry.Key,
            model => model is SectionModel section
                ? new StorageSectionRow(section.Group) { TotalText = Fmt.Bytes(section.Total) }
                : new StorageManagerRow(this, ((RowModel)model).Item, ((RowModel)model).Picked, ((RowModel)model).Share),
            (entry, model) =>
            {
                if (entry is StorageSectionRow header && model is SectionModel section) header.TotalText = Fmt.Bytes(section.Total);
                else if (entry is StorageManagerRow row && model is RowModel next) row.Update(next.Item, next.Picked, next.Share);
            });

        if (_focused is not null && !Entries.Contains(_focused)) Focused = null;
        else if (_focused is StorageManagerRow row && _inspector is { } inspector
                 && (!ReferenceEquals(inspector.Item, row.Item) || inspector.IsPicked != row.IsPicked))
        {
            RefreshInspector(row);
        }

        Raise(string.Empty);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private sealed record SectionModel(StorageGroup Group, ulong Total);

    private sealed record RowModel(CleanupItem Item, bool Picked, double Share);

    private IEnumerable<object> RowsFor(IReadOnlyList<CleanupItem> items)
    {
        var largest = Math.Max(items.Count == 0 ? 1 : items.Max(i => i.SizeBytes), 1);
        return items.Select(i => (object)new RowModel(i, _storage.IsPicked(i), (double)i.SizeBytes / largest));
    }

    private void OnProgress()
    {
        Raise(nameof(StatusText));
        Raise(nameof(ShowProgress));
        Raise(nameof(ProgressSegments));
    }

    private void RefreshInspector(StorageManagerRow row)
    {
        var previous = _inspector;
        var next = new StorageInspector(this, row.Item, row.IsPicked);
        if (previous is not null && previous.Item.Path == row.Item.Path)
        {
            foreach (var entry in previous.Entries) next.Entries.Add(entry);
            foreach (var thumb in previous.Thumbnails) next.Thumbnails.Add(thumb);
            next.MoreText = previous.MoreText;
            next.IsLoading = previous.IsLoading;
            Inspector = next;
            return;
        }
        Inspector = next;
    }

    private void LoadInspector()
    {
        _peekCts?.Cancel();
        _peekCts?.Dispose();
        _peekCts = null;

        if (_focused is not StorageManagerRow row)
        {
            Inspector = null;
            return;
        }

        var inspector = new StorageInspector(this, row.Item, row.IsPicked);
        Inspector = inspector;
        if (row.Item.IsRecycleBin || row.Item.IsFile) return;

        inspector.IsLoading = true;
        var cts = new CancellationTokenSource();
        _peekCts = cts;
        var path = row.Item.Path;
        var dispatcher = Application.Current.Dispatcher;
        _ = Task.Run(() =>
        {
            try
            {
                var peek = ContentPeek.Load(path, 8, cts.Token);
                var images = peek.Images.Select(p => (Path: p, Image: Thumbnail(p))).ToList();
                dispatcher.BeginInvoke(() =>
                {
                    if (cts.IsCancellationRequested || _inspector?.Item.Path != path) return;
                    _inspector.Show(peek);
                    foreach (var thumb in _inspector.Thumbnails)
                    {
                        thumb.Image = images.FirstOrDefault(i => i.Path == thumb.Path).Image;
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private static ImageSource? Thumbnail(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = 160;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException
                                       or ArgumentException or InvalidOperationException or FileFormatException)
        {
            return null;
        }
    }

    internal static void Reveal(string path)
    {
        try
        {
            var target = File.Exists(path) || Directory.Exists(path) ? path : WinPath.Parent(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
