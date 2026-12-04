using System.Globalization;
using System.Text.Json;
using Ballast.Core;

namespace Ballast.Cli;

public sealed record CleanResult(ulong FreedBytes, int Deleted, int Trashed, IReadOnlyList<string> Skipped);

public sealed class Storage(string home, Func<IReadOnlyList<LinuxProcess>> processes, Func<IReadOnlyList<string>> mounts)
{
    private const ulong MinimumSize = 1_048_576;
    private const int MaxDepth = 8;

    private static readonly HashSet<string> NeverWalked = new(StringComparer.Ordinal)
    {
        ".git", ".openai", ".claude", ".codex", ".cursor", ".agents", ".pnpm-store",
    };

    private readonly string _home = home.TrimEnd('/');

    private string Trash => _home + "/" + Targets.Trash;

    private Guard NewGuard() => new(_home, Guard.IsLink, mounts());

    public IReadOnlyList<CleanupItem> Scan(bool dependencies, CancellationToken ct = default)
    {
        var guard = NewGuard();
        var running = processes();
        var items = new List<CleanupItem>();

        foreach (var target in Targets.Known)
        {
            var path = _home + "/" + target.Relative;
            if (!Directory.Exists(path) || Guard.IsLink(path)) continue;
            var measured = target.Relative == Targets.Trash ? path + "/files" : path;
            var held = running.FirstOrDefault(p => target.HeldWhileRunning.Any(h => p.CommandLine.Contains(h, StringComparison.Ordinal)));
            Add(items, guard, new CleanupItem
            {
                Path = path,
                Title = target.Title,
                Category = target.Category,
                Group = target.Group,
                Risk = target.Risk,
                Reason = target.Reason,
                SizeBytes = DirectoryMeasure.Size(measured, ct),
                LastTouched = target.Relative == Targets.Trash ? null : DirectoryMeasure.LastTouched(path),
                HeldBy = held is null ? null : Apps.NameOf(held),
            });
        }

        var searches = dependencies ? Targets.Searches.Append(Targets.Dependencies).ToList() : Targets.Searches.ToList();
        foreach (var (path, search) in Walk(searches, mounts(), ct))
        {
            var project = ProjectOf(path, search.Name);
            var holder = running.FirstOrDefault(p => p.WorkingDirectory is { } cwd
                && p.Pid != Environment.ProcessId
                && (cwd == project || Guard.IsInside(cwd, project)));
            var active = DirectoryMeasure.LastTouched(project) is { } touched && DateTime.UtcNow - touched < TimeSpan.FromDays(10);
            Add(items, guard, new CleanupItem
            {
                Path = path,
                Title = $"{project[(project.LastIndexOf('/') + 1)..]} · {search.Name}",
                Category = search.Title,
                Group = search.Group,
                Risk = search.Risk,
                Reason = search.Reason,
                SizeBytes = DirectoryMeasure.Size(path, ct),
                LastTouched = DirectoryMeasure.LastTouched(path),
                ProjectRoot = project,
                ProjectActive = active,
                HeldBy = holder is null ? null : Apps.NameOf(holder),
            });
        }
        return items.OrderByDescending(i => i.SizeBytes).ToList();
    }

    private static string ProjectOf(string path, string name) => path[..^(name.Length + 1)];

    private static void Add(List<CleanupItem> items, Guard guard, CleanupItem item)
    {
        if (item.SizeBytes < MinimumSize) return;
        if (item.Risk.IsSelectable() && guard.Rejection(item.Path) is { } refusal)
        {
            item = item with { Risk = Risk.ReportOnly, Reason = DeletionGuard.KeptReason(refusal) };
        }
        items.Add(item);
    }

    private List<(string Path, SearchTarget Target)> Walk(IReadOnlyList<SearchTarget> searches, IReadOnlyList<string> mounted, CancellationToken ct)
    {
        var found = new List<(string, SearchTarget)>();
        var dependencies = searches.Contains(Targets.Dependencies);
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((_home, 0));
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (directory, depth) = queue.Dequeue();
            List<string> children;
            try
            {
                children = Directory.EnumerateDirectories(directory, "*", DirectoryMeasure.Shallow).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var child in children)
            {
                var name = child[(child.LastIndexOf('/') + 1)..];
                if (depth == 0 && (name.StartsWith('.') || name == "snap")) continue;
                if (NeverWalked.Contains(name) || mounted.Contains(child) || Guard.IsLink(child)) continue;
                var match = searches.FirstOrDefault(s => child.EndsWith("/" + s.Name, StringComparison.Ordinal)
                    && (s.RequiredSibling is null || File.Exists(ProjectOf(child, s.Name) + "/" + s.RequiredSibling)));
                if (match is not null && ProjectOf(child, match.Name) != _home)
                {
                    found.Add((child, match));
                    continue;
                }
                if (!dependencies && name == "node_modules") continue;
                if (depth + 1 < MaxDepth) queue.Enqueue((child, depth + 1));
            }
        }
        return found;
    }

    public CleanResult Clean(IReadOnlyList<CleanupItem> items, string logPath)
    {
        var guard = NewGuard();
        var running = processes();
        var skipped = new List<string>();
        var log = new List<string>();
        ulong freed = 0;
        int deleted = 0, trashed = 0;

        foreach (var item in items.OrderBy(i => i.Path == Trash ? 0 : 1))
        {
            if (!item.IsSelectable)
            {
                skipped.Add($"{item.Path}: {(item.HeldBy is { } by ? "in use by " + by : "kept")}");
                continue;
            }
            if (guard.Rejection(item.Path) is { } refusal)
            {
                skipped.Add($"{item.Path}: {refusal}");
                continue;
            }
            if (item.ProjectRoot is { } project && running.Any(p => p.Pid != Environment.ProcessId
                    && p.WorkingDirectory is { } cwd && (cwd == project || Guard.IsInside(cwd, project))))
            {
                skipped.Add($"{item.Path}: the project is in use");
                continue;
            }
            try
            {
                string method;
                if (item.Path == Trash)
                {
                    EmptyTrash();
                    method = "emptied";
                    deleted++;
                    freed += item.SizeBytes;
                }
                else if (item.UsesRecycleBin)
                {
                    MoveToTrash(item.Path);
                    method = "trashed";
                    trashed++;
                }
                else
                {
                    Directory.Delete(item.Path, recursive: true);
                    method = "deleted";
                    deleted++;
                    freed += item.SizeBytes;
                }
                log.Add(JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["path"] = item.Path,
                    ["bytes"] = item.SizeBytes.ToString(CultureInfo.InvariantCulture),
                    ["method"] = method,
                }, CliJson.Default.DictionaryStringString));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{item.Path}: {ex.Message}");
            }
        }

        if (log.Count > 0)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                File.AppendAllLines(logPath, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"cleanup log: {ex.Message}");
            }
        }
        return new CleanResult(freed, deleted, trashed, skipped);
    }

    private void EmptyTrash()
    {
        foreach (var name in new[] { "files", "info" })
        {
            var folder = new DirectoryInfo(Trash + "/" + name);
            if (!folder.Exists || folder.LinkTarget is not null) continue;
            foreach (var entry in folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                if (entry is DirectoryInfo directory && entry.LinkTarget is null) directory.Delete(recursive: true);
                else entry.Delete();
            }
        }
    }

    private void MoveToTrash(string path)
    {
        var files = Trash + "/files";
        var info = Trash + "/info";
        if (Guard.IsLink(Trash) || Guard.IsLink(files) || Guard.IsLink(info)) throw new IOException("the Trash folder is a link");
        Directory.CreateDirectory(files);
        Directory.CreateDirectory(info);
        var leaf = path[(path.LastIndexOf('/') + 1)..];
        var name = leaf;
        for (var n = 2; Path.Exists($"{files}/{name}") || File.Exists($"{info}/{name}.trashinfo"); n++) name = $"{leaf}.{n}";
        var record = $"{info}/{name}.trashinfo";
        var escaped = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        File.WriteAllText(record,
            $"[Trash Info]\nPath={escaped}\nDeletionDate={DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}\n");
        try
        {
            Directory.Move(path, $"{files}/{name}");
        }
        catch
        {
            File.Delete(record);
            throw;
        }
    }
}
