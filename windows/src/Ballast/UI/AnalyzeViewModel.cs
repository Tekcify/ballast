using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using Ballast.Core;
using Ballast.Platform;

namespace Ballast.UI;

public sealed record Crumb(string Title, bool IsCurrent, Command Jump);

public sealed class NodeRowViewModel : Observable
{
    private readonly AnalyzeViewModel _owner;
    private bool _confirming;

    public NodeRowViewModel(AnalyzeViewModel owner, string path, string title, ulong size, ulong parentSize, bool isDir, bool isOther, bool canOpen, string? subtitle = null)
    {
        _owner = owner;
        Path = path;
        Title = title;
        Subtitle = subtitle ?? "";
        SizeText = Fmt.Bytes(size);
        IsDir = isDir;
        IsOther = isOther;
        CanOpen = canOpen;
        Share = [new MeterSegment(Palette.AppMemory, parentSize == 0 ? 0 : Math.Min((double)size / parentSize, 1))];
        Glyph = isOther ? "" : isDir ? "" : "";
        GlyphBrush = isOther ? Palette.Wired : isDir ? Palette.AppMemory : Palette.Cached;
        CanTrash = !isOther && RecycleGuard.Refusal(path, owner.Home) is null;
        Size = size;
        Open = new Command(() => _owner.Open(this), _ => CanOpen);
        Reveal = new Command(() => SystemShell.Reveal(Path), _ => !IsOther);
        AskTrash = new Command(() => Confirming = true);
        CancelTrash = new Command(() => Confirming = false);
        ConfirmTrash = new Command(() =>
        {
            Confirming = false;
            _ = _owner.TrashAsync(this);
        });
    }

    public string Path { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string SizeText { get; }

    public ulong Size { get; }

    public bool IsDir { get; }

    public bool IsOther { get; }

    public bool CanOpen { get; }

    public bool CanTrash { get; }

    public bool CanReveal => !IsOther;

    public string Glyph { get; }

    public Brush GlyphBrush { get; }

    public IReadOnlyList<MeterSegment> Share { get; }

    public string ConfirmText => $"Move {Title}{(IsDir ? " and everything in it" : "")} ({SizeText}) to the Recycle Bin? You can restore it from there.";

    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (Set(ref _confirming, value)) Raise(nameof(ShowActions));
        }
    }

    public bool ShowActions => !_confirming;

    public Command Open { get; }

    public Command Reveal { get; }

    public Command AskTrash { get; }

    public Command CancelTrash { get; }

    public Command ConfirmTrash { get; }
}

public sealed class AnalyzeViewModel : Observable
{
    private readonly MonitorViewModel _monitor;
    private readonly DispatcherTimer _poll;
    private ScanCounters? _counters;
    private DiskAnalyzer.Result? _result;
    private DiskNode _root = new("Home", 0, true);
    private IReadOnlyList<LargeFile> _large = [];
    private readonly List<string> _trail = [];
    private string _mode = "folders";
    private string _progress = "";
    private bool _scanning;
    private bool _loaded;

    public AnalyzeViewModel(MonitorViewModel monitor)
    {
        _monitor = monitor;
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _poll.Tick += (_, _) => UpdateProgress();
        Scan = new Command(StartScan, _ => !_scanning);
        Stop = new Command(() => _counters?.Cancel());
    }

    public string Home { get; }

    public ObservableCollection<NodeRowViewModel> Rows { get; } = [];

    public ObservableCollection<NodeRowViewModel> LargeRows { get; } = [];

    public ObservableCollection<Crumb> Crumbs { get; } = [];

    public Command Scan { get; }

    public Command Stop { get; }

    public bool HasResult => _result is not null;

    public bool IsScanning => _scanning;

    public bool ShowIntro => !_scanning && _result is null;

    public string ProgressText => _progress;

    public string TotalText => _result is null ? "" : Fmt.Bytes(_root.Size);

    public string ScanButtonText => _scanning ? "Stop" : "Rescan";

    public Command ScanOrStop => _scanning ? Stop : Scan;

    public bool ShowFolders => _mode == "folders";

    public bool ShowLarge => _mode == "large";

    public bool NoFolders => Rows.Count == 0 && HasResult;

    public bool NoLarge => LargeRows.Count == 0 && HasResult;

    public string Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value)) return;
            Raise(nameof(ShowFolders));
            Raise(nameof(ShowLarge));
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
        var counters = _counters = new ScanCounters();
        _scanning = true;
        _progress = "Measuring your user folder";
        _poll.Start();
        Raise(string.Empty);
        _ = Task.Run(() => DiskAnalyzer.Scan(Home, counters)).ContinueWith(task =>
        {
            _poll.Stop();
            _scanning = false;
            _progress = "";
            if (task.Status == TaskStatus.RanToCompletion && task.Result is { } result)
            {
                _result = result;
                _root = result.Root;
                _large = result.Large;
                _trail.Clear();
                Rebuild();
            }
            Raise(string.Empty);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void UpdateProgress()
    {
        if (_counters is null) return;
        var (files, bytes, current) = _counters.Snapshot();
        _progress = current.Length == 0
            ? "Measuring your user folder"
            : $"{Tilde(current)} · {files:N0} files · {Fmt.Bytes(bytes)}";
        Raise(nameof(ProgressText));
    }

    private string Tilde(string path) => path.StartsWith(Home, StringComparison.OrdinalIgnoreCase) ? "~" + path[Home.Length..] : path;

    private DiskNode Current()
    {
        var node = _root;
        foreach (var name in _trail)
        {
            var next = node.Children.FirstOrDefault(c => !c.IsOther && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (next is null) break;
            node = next;
        }
        return node;
    }

    private string PathOf(string name) => System.IO.Path.Combine([Home, .. _trail, name]);

    private void Rebuild()
    {
        var node = Current();
        Rows.Clear();
        foreach (var child in node.Children)
        {
            Rows.Add(new NodeRowViewModel(this, child.IsOther ? "" : PathOf(child.Name),
                child.IsOther ? $"{child.Other} smaller items" : child.Name,
                child.Size, node.Size, child.IsDir, child.IsOther, child.IsDir && !child.IsOther && child.Children.Count > 0));
        }

        LargeRows.Clear();
        foreach (var file in _large)
        {
            var folder = System.IO.Path.GetDirectoryName(file.Path) ?? "";
            LargeRows.Add(new NodeRowViewModel(this, file.Path, System.IO.Path.GetFileName(file.Path), file.Bytes, _root.Size, false, false, false, Tilde(folder)));
        }

        Crumbs.Clear();
        Crumbs.Add(new Crumb("Home", _trail.Count == 0, new Command(() => JumpTo(0))));
        for (var i = 0; i < _trail.Count; i++)
        {
            var depth = i + 1;
            Crumbs.Add(new Crumb(_trail[i], depth == _trail.Count, new Command(() => JumpTo(depth))));
        }
        Raise(string.Empty);
    }

    public void Open(NodeRowViewModel row)
    {
        if (!row.CanOpen) return;
        _trail.Add(row.Title);
        Rebuild();
    }

    private void JumpTo(int depth)
    {
        _trail.RemoveRange(depth, _trail.Count - depth);
        Rebuild();
    }

    public async Task TrashAsync(NodeRowViewModel row)
    {
        if (RecycleGuard.Refusal(row.Path, Home) is { } reason)
        {
            _monitor.ShowToast(reason + ".", ToastTone.Bad);
            return;
        }
        try
        {
            await Task.Run(() => new StorageSystem().Recycle(row.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _monitor.ShowToast($"{row.Title} couldn't be moved to the Recycle Bin.", ToastTone.Bad);
            return;
        }

        var relative = row.Path[(Home.Length + 1)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var (root, removed) = DiskAnalyzer.Remove(_root, relative);
        _root = root;
        _large = _large.Where(f => !f.Path.StartsWith(row.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        Rebuild();
        _monitor.ShowToast($"{row.Title} is in the Recycle Bin. {Fmt.Bytes(removed)} set aside.", ToastTone.Good);
    }
}
