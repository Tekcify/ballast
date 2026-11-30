namespace Ballast.Core;

public sealed record DiskNode(string Name, ulong Size, bool IsDir, int Other = 0, IReadOnlyList<DiskNode>? Kids = null)
{
    public IReadOnlyList<DiskNode> Children => Kids ?? [];

    public bool IsOther => Other > 0;
}

public sealed record LargeFile(string Path, ulong Bytes);

public sealed class ScanCounters
{
    private long _files;
    private long _bytes;
    private volatile string _current = "";
    private volatile bool _cancelled;

    public void Add(long files, ulong bytes)
    {
        Interlocked.Add(ref _files, files);
        Interlocked.Add(ref _bytes, (long)bytes);
    }

    public void SetCurrent(string path) => _current = path;

    public void Cancel() => _cancelled = true;

    public bool IsCancelled => _cancelled;

    public (long Files, ulong Bytes, string Current) Snapshot() =>
        (Interlocked.Read(ref _files), (ulong)Interlocked.Read(ref _bytes), _current);
}

/// A size tree of the user's profile, pruned to what matters, plus its largest files.
public static class DiskAnalyzer
{
    public const ulong MinNode = 50_000_000;
    public const int MaxDepth = 6;
    public const int MaxChildren = 20;
    public const ulong LargeFileBytes = 200_000_000;
    public const int MaxLarge = 40;

    public sealed record Result(DiskNode Root, IReadOnlyList<LargeFile> Large);

    public static Result? Scan(string home, ScanCounters counters)
    {
        var large = new List<LargeFile>();
        var top = new List<DiskNode>();
        var gate = new object();
        var info = new DirectoryInfo(home);
        IEnumerable<FileSystemInfo> entries;
        try { entries = info.EnumerateFileSystemInfos().ToList(); }
        catch (Exception) { return null; }

        Parallel.ForEach(entries, new ParallelOptions { MaxDegreeOfParallelism = 4 }, entry =>
        {
            if (counters.IsCancelled) return;
            var node = Visit(entry, 1, large, gate, counters);
            if (node is null) return;
            lock (gate) top.Add(node);
        });
        if (counters.IsCancelled) return null;

        var kids = top.OrderByDescending(n => n.Size).ToList();
        kids = Prune(kids, 0);
        var size = top.Aggregate(0UL, (sum, n) => sum + n.Size);
        var biggest = large.OrderByDescending(f => f.Bytes).Take(MaxLarge).ToList();
        return new Result(new DiskNode("Home", size, true, 0, kids), biggest);
    }

    private static bool IsPlaceholder(FileAttributes a) =>
        (a & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0
        || (a & (FileAttributes)0x00400000) != 0
        || (a & (FileAttributes)0x00040000) != 0;

    private static DiskNode? Visit(FileSystemInfo entry, int depth, List<LargeFile> large, object gate, ScanCounters counters)
    {
        FileAttributes attributes;
        try { attributes = entry.Attributes; }
        catch (Exception) { return null; }

        if (entry is DirectoryInfo dir)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
            if (depth <= 3) counters.SetCurrent(dir.FullName);
            return Walk(dir, depth, large, gate, counters);
        }

        if (entry is not FileInfo file) return null;
        ulong length = 0;
        if (!IsPlaceholder(attributes))
        {
            try { length = (ulong)Math.Max(file.Length, 0); }
            catch (Exception) { length = 0; }
        }
        counters.Add(1, length);
        if (length >= LargeFileBytes) lock (gate) large.Add(new LargeFile(file.FullName, length));
        return new DiskNode(file.Name, length, false);
    }

    private static DiskNode Walk(DirectoryInfo dir, int depth, List<LargeFile> large, object gate, ScanCounters counters)
    {
        var children = new List<DiskNode>();
        try
        {
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (counters.IsCancelled) break;
                var node = Visit(entry, depth + 1, large, gate, counters);
                if (node is not null) children.Add(node);
            }
        }
        catch (Exception) { }

        var size = children.Aggregate(0UL, (sum, n) => sum + n.Size);
        var sorted = children.OrderByDescending(n => n.Size).ToList();
        return new DiskNode(dir.Name, size, true, 0, Prune(sorted, depth));
    }

    /// Keeps the biggest children and folds the rest into one "smaller items" node.
    public static List<DiskNode> Prune(List<DiskNode> children, int depth)
    {
        if (depth >= MaxDepth)
        {
            if (children.Count == 0) return [];
            return [new DiskNode("", children.Aggregate(0UL, (s, n) => s + n.Size), false, children.Count)];
        }

        var keep = 0;
        foreach (var child in children.Take(MaxChildren))
        {
            if (child.Size < MinNode) break;
            keep++;
        }
        var result = children.Take(keep).ToList();
        var rest = children.Skip(keep).ToList();
        if (rest.Count > 0)
            result.Add(new DiskNode("", rest.Aggregate(0UL, (s, n) => s + n.Size), false, rest.Count));
        return result;
    }

    /// Removes the item at the path (relative to the profile) and fixes every ancestor size.
    public static (DiskNode Root, ulong Removed) Remove(DiskNode node, IReadOnlyList<string> components)
    {
        if (components.Count == 0) return (node, 0);
        var kids = node.Children.ToList();
        var index = kids.FindIndex(k => !k.IsOther && string.Equals(k.Name, components[0], StringComparison.OrdinalIgnoreCase));
        if (index < 0) return (node, 0);

        ulong removed;
        if (components.Count == 1)
        {
            removed = kids[index].Size;
            kids.RemoveAt(index);
        }
        else
        {
            var (child, inner) = Remove(kids[index], components.Skip(1).ToList());
            kids[index] = child;
            removed = inner;
        }
        return (node with { Size = node.Size > removed ? node.Size - removed : 0, Kids = kids }, removed);
    }
}

public static class RecycleGuard
{
    private static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> Essentials = new(Ci)
    {
        "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music", "Favorites", "Contacts", "Links",
        "Saved Games", "Searches", "AppData", "OneDrive", "Dropbox",
        ".ssh", ".gnupg", ".aws", ".config", ".kube", ".docker", ".gitconfig", ".npmrc", ".claude", ".codex",
        ".cursor", ".agents", ".openai", "NTUSER.DAT", "ntuser.ini", "ntuser.dat.LOG1", "ntuser.dat.LOG2",
    };

    private static readonly HashSet<string> AppDataSystem = new(Ci)
    {
        "Microsoft", "Packages", "Temp", "Programs", "Google", "Mozilla",
    };

    /// Why this path may not be moved to the Recycle Bin, or null when it may.
    public static string? Refusal(string path, string profile, Func<string, FileAttributes?>? attributes = null)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || path.Contains("..")) return "Unsafe path";
        var full = path.Replace('/', '\\').TrimEnd('\\');
        var root = profile.Replace('/', '\\').TrimEnd('\\');
        if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return "Outside your user folder";
        var parts = full[(root.Length + 1)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "Too close to your user folder";

        if (parts.Length == 1 && Essentials.Contains(parts[0])) return $"{parts[0]} is an essential folder";
        if (parts[0].StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase) && parts.Length == 1)
            return "OneDrive syncs to the cloud";
        if (Ci.Equals(parts[0], "AppData"))
        {
            if (parts.Length == 2) return "Top-level AppData folders are managed by Windows";
            if (parts.Length == 3 && AppDataSystem.Contains(parts[2])) return $"AppData\\{parts[1]}\\{parts[2]} holds app and system data";
        }

        var probe = attributes ?? (p => { try { return File.GetAttributes(p); } catch (Exception) { return null; } });
        if (probe(path) is not { } found) return "It is already gone";
        if ((found & FileAttributes.ReparsePoint) != 0) return "It is a link";
        return null;
    }
}
