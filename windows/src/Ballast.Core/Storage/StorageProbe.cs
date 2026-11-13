namespace Ballast.Core;

public interface IStorageProbe
{
    IReadOnlyDictionary<string, string> LiveDirectories();
    ulong? RecycleBinSize();
    bool IsLink(string path);
    RunningProcesses Running();
}

public static class LiveProjects
{
    public static string? Holder(string projectRoot, IReadOnlyDictionary<string, string> live) =>
        live.FirstOrDefault(pair => WinPath.IsSameOrInside(pair.Key, projectRoot)).Value;
}

public static class DirectoryMeasure
{
    private static readonly EnumerationOptions Deep = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    public static readonly EnumerationOptions Shallow = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    public static ulong Size(string path, CancellationToken ct = default)
    {
        ulong total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", Deep))
            {
                ct.ThrowIfCancellationRequested();
                total += (ulong)Math.Max(file.Length, 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return total;
    }

    public static DateTime? LastTouched(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return null;
            var newest = info.LastWriteTimeUtc;
            foreach (var entry in info.EnumerateFileSystemInfos("*", Shallow))
            {
                if (entry.LastWriteTimeUtc > newest) newest = entry.LastWriteTimeUtc;
            }
            return newest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IEnumerable<ContentEntry> ContentsOlderThan(string directory, TimeSpan age, DateTime nowUtc, CancellationToken ct = default)
    {
        DirectoryInfo root;
        List<FileSystemInfo> entries;
        try
        {
            root = new DirectoryInfo(directory);
            entries = root.Exists ? root.EnumerateFileSystemInfos("*", Shallow).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var isDirectory = entry is DirectoryInfo;
            var touched = isDirectory ? LastTouched(entry.FullName) ?? entry.LastWriteTimeUtc : entry.LastWriteTimeUtc;
            if (nowUtc - touched < age) continue;
            var size = entry is FileInfo file ? (ulong)Math.Max(file.Length, 0) : Size(entry.FullName, ct);
            yield return new ContentEntry(entry.FullName, isDirectory, touched, size);
        }
    }
}

public readonly record struct ContentEntry(string Path, bool IsDirectory, DateTime LastTouchedUtc, ulong SizeBytes);

