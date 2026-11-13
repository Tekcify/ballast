namespace Ballast.Core;

public sealed record ContentPeek(
    IReadOnlyList<ContentPeek.Entry> Entries,
    int HiddenCount,
    ulong HiddenBytes,
    IReadOnlyList<string> Images)
{
    public sealed record Entry(string Path, string Name, ulong SizeBytes, bool IsDirectory);

    public static readonly ContentPeek Empty = new([], 0, 0, []);

    public static readonly IReadOnlySet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff",
    };

    private const int MaxChildren = 400;
    private const int MaxImageVisits = 3_000;

    public static ContentPeek Load(string path, int limit = 8, CancellationToken ct = default)
    {
        if (!Directory.Exists(path)) return Empty;
        var entries = Children(path, ct);
        return Summarize(entries, limit, FindImages(path, ct));
    }

    public static ContentPeek Summarize(IEnumerable<Entry> entries, int limit, IReadOnlyList<string> images)
    {
        var sorted = entries.OrderByDescending(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var rest = sorted.Skip(limit).ToList();
        return new ContentPeek(
            sorted.Take(limit).ToList(),
            rest.Count,
            rest.Aggregate(0UL, (sum, e) => sum + e.SizeBytes),
            images);
    }

    private static List<Entry> Children(string path, CancellationToken ct)
    {
        List<FileSystemInfo> children;
        try
        {
            children = new DirectoryInfo(path).EnumerateFileSystemInfos("*", DirectoryMeasure.Shallow).Take(MaxChildren).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var entries = new List<Entry>(children.Count);
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            var isDirectory = child is DirectoryInfo;
            ulong size;
            try
            {
                size = isDirectory ? DirectoryMeasure.Size(child.FullName, ct) : (ulong)Math.Max(((FileInfo)child).Length, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                size = 0;
            }
            entries.Add(new Entry(child.FullName, child.Name, size, isDirectory));
        }
        return entries;
    }

    private static List<string> FindImages(string path, CancellationToken ct, int limit = 9)
    {
        var found = new List<(string Path, DateTime Date)>();
        var visited = 0;
        var pending = new Queue<(string Folder, int Depth)>();
        pending.Enqueue((path, 0));

        while (pending.Count > 0 && visited < MaxImageVisits)
        {
            ct.ThrowIfCancellationRequested();
            var (folder, depth) = pending.Dequeue();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", DirectoryMeasure.Shallow).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (++visited > MaxImageVisits) break;
                if (entry.Name.StartsWith('.') || (entry.Attributes & FileAttributes.Hidden) != 0) continue;
                if (entry is DirectoryInfo)
                {
                    if (depth + 1 < 4) pending.Enqueue((entry.FullName, depth + 1));
                    continue;
                }
                if (ImageExtensions.Contains(Path.GetExtension(entry.Name))) found.Add((entry.FullName, entry.LastWriteTimeUtc));
            }
        }

        return found.OrderByDescending(f => f.Date).Take(limit).Select(f => f.Path).ToList();
    }
}
