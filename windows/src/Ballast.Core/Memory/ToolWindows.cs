using System.Text.Json;

namespace Ballast.Core;

/// <summary>
/// A window an editor has open: a folder, or a .code-workspace with several.
/// <see cref="File"/> is the .code-workspace file, for a window opened from one.
/// </summary>
public sealed record OpenWorkspace(string Name, IReadOnlyList<string> Roots, string? File = null);

/// <summary>
/// One editor window, or one terminal app, with the tools running in it.
/// <see cref="Roots"/> are its project folders when Ballast can tell them.
/// </summary>
public sealed record ToolWindow
{
    public required string Host { get; init; }
    public int? HostProcess { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<string> Roots { get; init; } = [];
    public IReadOnlyList<ToolCopy> Tools { get; init; } = [];

    /// <summary>The .code-workspace file the window was opened from, if any.</summary>
    public string? WorkspaceFile { get; init; }

    public ulong MemoryBytes => Tools.Aggregate(0UL, (sum, t) => sum + t.MemoryBytes);
}

/// <summary>A language server running for projects that have none of its files.</summary>
public sealed record LanguageGap(ToolCopy Server, ToolWindow Window);

/// <summary>
/// Groups tools by the editor window that runs them and works out which
/// projects each window has open. Pure apart from the file reads it is given.
/// </summary>
public static class ToolWindows
{
    /// <summary>Turns a file URI from an editor's state into a path.</summary>
    public static string? PathOf(string? uri)
    {
        if (uri is null || !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var path = Uri.UnescapeDataString(uri["file://".Length..]);
        if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
        {
            return path[1..].Replace('/', '\\');
        }
        return path;
    }

    /// <summary>
    /// The windows listed in an editor's storage.json. A .code-workspace file is
    /// read through <paramref name="readText"/> for its folders.
    /// </summary>
    public static IReadOnlyList<OpenWorkspace> OpenWorkspaces(string storageJson, Func<string, string?> readText)
    {
        var result = new List<OpenWorkspace>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(storageJson, Lenient);
        }
        catch (JsonException)
        {
            return result;
        }
        using (document)
        {
            if (!document.RootElement.TryGetProperty("windowsState", out var state) || state.ValueKind != JsonValueKind.Object) return result;
            var windows = new List<JsonElement>();
            if (state.TryGetProperty("lastActiveWindow", out var last) && last.ValueKind == JsonValueKind.Object) windows.Add(last);
            if (state.TryGetProperty("openedWindows", out var opened) && opened.ValueKind == JsonValueKind.Array) windows.AddRange(opened.EnumerateArray());

            foreach (var window in windows)
            {
                if (window.ValueKind != JsonValueKind.Object) continue;
                if (Text(window, "folder") is { } folderUri && PathOf(folderUri) is { } folder)
                {
                    result.Add(new OpenWorkspace(Leaf(folder), [folder]));
                }
                else if (WorkspaceFile(window) is { } file && readText(file) is { } text)
                {
                    result.Add(new OpenWorkspace(Path.GetFileNameWithoutExtension(Leaf(file)), WorkspaceRoots(file, text), file));
                }
            }
        }
        return result
            .Where(w => w.Roots.Count > 0)
            .DistinctBy(w => string.Join('|', w.Roots))
            .ToArray();
    }

    /// <summary>The folders a .code-workspace file lists, relative paths resolved against it.</summary>
    public static IReadOnlyList<string> WorkspaceRoots(string file, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text, Lenient);
            if (!document.RootElement.TryGetProperty("folders", out var folders) || folders.ValueKind != JsonValueKind.Array) return [];
            var windowsStyle = file.Contains('\\');
            var separator = windowsStyle ? '\\' : '/';
            var baseFolder = file[..Math.Max(file.LastIndexOfAny(['/', '\\']), 0)];
            var roots = new List<string>();
            foreach (var entry in folders.EnumerateArray())
            {
                if (Text(entry, "uri") is { } uri && PathOf(uri) is { } fromUri)
                {
                    roots.Add(fromUri);
                }
                else if (Text(entry, "path") is { } relative)
                {
                    var rooted = relative.StartsWith('/') || (relative.Length >= 2 && relative[1] == ':');
                    roots.Add(Normalize(rooted ? relative : baseFolder + separator + relative, separator));
                }
            }
            return roots;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Groups the tools by window. A window's projects come from the working
    /// folders of its tools (an agent works in its project) and grow to every
    /// folder of the open workspace that contains one of them.
    /// </summary>
    public static IReadOnlyList<ToolWindow> Build(
        ToolReport report,
        IReadOnlyDictionary<int, string> workingDirectories,
        IReadOnlyList<OpenWorkspace> workspaces)
    {
        var windows = new List<ToolWindow>();
        foreach (var group in report.Copies.GroupBy(c => (Host: c.Host ?? "", c.HostProcess)))
        {
            var folders = group
                .Select(c => workingDirectories.GetValueOrDefault(c.Root.Pid))
                .Where(IsProjectFolder)
                .Select(f => f!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var workspace = workspaces.FirstOrDefault(w => folders.Any(f => w.Roots.Any(r => IsInside(f, r))));
            var roots = workspace is not null ? workspace.Roots.ToList() : folders;
            windows.Add(new ToolWindow
            {
                Host = group.Key.Host.Length == 0 ? "Other" : group.Key.Host,
                HostProcess = group.Key.HostProcess,
                Title = workspace?.Name ?? (roots.Count > 0 ? Leaf(roots[0]) : null),
                Roots = roots,
                Tools = group.OrderByDescending(c => c.MemoryBytes).ToArray(),
                WorkspaceFile = workspace?.File,
            });
        }
        return windows.OrderByDescending(w => w.MemoryBytes).ToArray();
    }

    /// <summary>
    /// Language servers whose window's projects have none of their files.
    /// <paramref name="hasFiles"/> answers null when it cannot tell, and then
    /// nothing is flagged.
    /// </summary>
    public static IReadOnlyList<LanguageGap> LanguageGaps(
        IReadOnlyList<ToolWindow> windows,
        Func<string, IReadOnlyList<string>, bool?> hasFiles,
        NamingSpec? spec = null)
    {
        var gaps = new List<LanguageGap>();
        foreach (var window in windows)
        {
            if (window.Roots.Count == 0) continue;
            foreach (var server in window.Tools.Where(t => t.Kind == ToolKind.LanguageServer))
            {
                var files = ToolKind.RuleFor(server.Label, spec)?.WorkspaceFiles ?? [];
                if (files.Count == 0) continue;
                var answers = window.Roots.Select(r => hasFiles(r, files)).ToArray();
                if (answers.All(a => a == false)) gaps.Add(new LanguageGap(server, window));
            }
        }
        return gaps;
    }

    /// <summary>
    /// Looks for any file with one of the extensions (".py") or names in a
    /// project, a few folders deep, skipping hidden folders and node_modules.
    /// Null when the folder cannot be read or is too big to finish.
    /// </summary>
    public static bool? HasFiles(string root, IReadOnlyList<string> patterns, int maxDepth = 4, int maxEntries = 20_000)
    {
        if (!Directory.Exists(root)) return null;
        var seen = 0;
        var queue = new Queue<(string Folder, int Depth)>([(root, 0)]);
        while (queue.TryDequeue(out var item))
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(item.Folder).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (item.Depth == 0) return null;
                continue;
            }
            foreach (var entry in entries)
            {
                if (++seen > maxEntries) return null;
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (item.Depth + 1 < maxDepth && !name.StartsWith('.') && name != "node_modules") queue.Enqueue((entry, item.Depth + 1));
                    continue;
                }
                if (patterns.Any(p => p.StartsWith('.') ? name.EndsWith(p, StringComparison.OrdinalIgnoreCase) : name.Equals(p, StringComparison.OrdinalIgnoreCase))) return true;
            }
        }
        return false;
    }

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? WorkspaceFile(JsonElement window)
    {
        foreach (var (outer, inner) in new[] { ("workspaceIdentifier", "configURIPath"), ("workspace", "configPath") })
        {
            if (window.TryGetProperty(outer, out var id) && PathOf(Text(id, inner)) is { } path) return path;
        }
        return null;
    }

    /// <summary>A working folder that names a project: not the disk root and not inside an editor's own files.</summary>
    private static bool IsProjectFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || folder is "/" || (folder.Length <= 3 && folder.Contains(':'))) return false;
        var slashed = folder.Replace('\\', '/');
        return !slashed.Contains("/extensions/", StringComparison.OrdinalIgnoreCase)
            && !slashed.Contains(".app/", StringComparison.OrdinalIgnoreCase)
            && !slashed.Contains("/resources/app", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInside(string path, string root)
    {
        var a = path.Replace('\\', '/').TrimEnd('/');
        var b = root.Replace('\\', '/').TrimEnd('/');
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string Leaf(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    private static string Normalize(string path, char separator)
    {
        var parts = new List<string>();
        var rooted = path.StartsWith(separator);
        foreach (var part in path.Split(['/', '\\']))
        {
            if (part is "" or ".") continue;
            if (part == ".." && parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            else if (part != "..") parts.Add(part);
        }
        return (rooted ? separator.ToString() : "") + string.Join(separator, parts);
    }
}

/// <summary>
/// How long each tool has sat idle. A tool counts as busy in a sample when it
/// used a noticeable share of a core; idle time runs from its last busy sample,
/// or from when Ballast first saw it.
/// </summary>
public sealed class ToolActivity
{
    private readonly Dictionary<ProcessRef, (DateTime FirstSeen, DateTime? LastBusy)> _seen = [];

    public void Record(IEnumerable<(ProcessRef Root, bool Busy)> samples, DateTime now)
    {
        var live = new HashSet<ProcessRef>();
        foreach (var (root, busy) in samples)
        {
            live.Add(root);
            var entry = _seen.TryGetValue(root, out var known) ? known : (now, null);
            if (busy) entry.LastBusy = now;
            _seen[root] = entry;
        }
        foreach (var gone in _seen.Keys.Where(k => !live.Contains(k)).ToArray()) _seen.Remove(gone);
    }

    /// <summary>Idle time, or null when the tool was busy in the last sample or is unknown.</summary>
    public TimeSpan? IdleFor(ProcessRef root, DateTime now)
    {
        if (!_seen.TryGetValue(root, out var entry)) return null;
        var since = entry.LastBusy ?? entry.FirstSeen;
        return since == now ? null : now - since;
    }

    /// <summary>True when the idle time is only a lower bound, because the tool was never seen busy.</summary>
    public bool NeverSeenBusy(ProcessRef root) => _seen.TryGetValue(root, out var entry) && entry.LastBusy is null;
}

/// <summary>Plain-words summaries for the tools view.</summary>
public static class ToolSummary
{
    /// <summary>Such as "3 sessions, 2 idle for 40m or more"; the line's name says which agent.</summary>
    public static string Agents(string label, IReadOnlyList<TimeSpan?> idle, TimeSpan idleAfter)
    {
        var count = idle.Count;
        var sleeping = idle.Where(i => i is { } span && span >= idleAfter).Select(i => i!.Value).ToArray();
        var head = count == 1 ? "1 session" : $"{count} sessions";
        if (sleeping.Length == 0) return head;
        var least = sleeping.Min();
        var tail = sleeping.Length == count
            ? (count == 1 ? $"idle for {Fmt.Duration(least)}" : $"all idle for {Fmt.Duration(least)} or more")
            : $"{sleeping.Length} idle for {Fmt.Duration(least)} or more";
        return $"{head}, {tail}";
    }
}

/// <summary>
/// One line in the tools view. <see cref="TurnOff"/> is where Ballast can turn this
/// language server off, when it can: Pylance.
/// </summary>
public sealed record ToolLine(string Name, string Detail, ulong MemoryBytes, bool IsWarning, PylanceSwitch? TurnOff = null);

/// <summary>
/// Where Pylance can be switched off for one window: a project folder, whose
/// .vscode\settings.json gets the line, or a .code-workspace file, whose
/// "settings" get it.
/// </summary>
public sealed record PylanceSwitch(string Path, bool IsWorkspaceFile, string Name);

public static class ToolLines
{
    /// <summary>
    /// The lines for one window: agents of one kind on one line, then each
    /// language server, MCP server and dev server, biggest first.
    /// </summary>
    public static IReadOnlyList<ToolLine> For(
        ToolWindow window,
        IReadOnlyList<LanguageGap> gaps,
        Func<ProcessRef, TimeSpan?> idleFor,
        TimeSpan idleAfter)
    {
        var lines = new List<ToolLine>();
        foreach (var agents in window.Tools.Where(t => t.Kind == ToolKind.Agent).GroupBy(t => t.Label))
        {
            var idle = agents.Select(a => idleFor(a.Root)).ToArray();
            lines.Add(new ToolLine(agents.Key, ToolSummary.Agents(agents.Key, idle, idleAfter), Sum(agents), false));
        }
        foreach (var servers in window.Tools.Where(t => t.Kind == ToolKind.Mcp).GroupBy(t => t.Label))
        {
            var count = servers.Count();
            lines.Add(new ToolLine(servers.Key, count == 1 ? "MCP server" : $"MCP server, {count} copies", Sum(servers), count > 1));
        }
        // Copies of one server, such as the two tsserver processes VS Code runs per
        // window, are one line, as MCP servers are.
        foreach (var copies in window.Tools.Where(t => t.Kind is not ToolKind.Agent and not ToolKind.Mcp).GroupBy(t => (t.Kind, t.Label)))
        {
            var tool = copies.First();
            var count = copies.Count();
            var gap = copies.Any(c => gaps.Any(g => g.Server.Root == c.Root));
            var plain = tool.Kind switch
            {
                ToolKind.LanguageServer => "Language server",
                ToolKind.DevServer => "Dev server",
                _ => "Helper",
            };
            if (count > 1) plain += $", {count} copies";
            var detail = gap
                ? $"Nothing in {window.Title ?? "this window"} needs it. Turn its extension off for this workspace."
                : plain;
            // Pylance has a documented off switch in the window's settings; others don't.
            var off = gap && tool.Label == "Pylance" ? PylanceSwitchFor(window) : null;
            lines.Add(new ToolLine(tool.Label, detail, Sum(copies), gap, off));
        }
        return lines.OrderByDescending(l => l.MemoryBytes).ToArray();
    }

    /// <summary>
    /// Where a window's settings live. A window opened from a .code-workspace file
    /// reads its settings from that file, and VS Code ignores this kind of setting
    /// in the folders' own settings there. Any other window reads its folder's
    /// .vscode\settings.json.
    /// </summary>
    public static PylanceSwitch? PylanceSwitchFor(ToolWindow window)
    {
        if (window.WorkspaceFile is { } file)
        {
            return new PylanceSwitch(file, true, window.Title ?? Path.GetFileNameWithoutExtension(ToolWindows.Leaf(file)));
        }
        return ProjectRoot(window.Roots) is { } root ? new PylanceSwitch(root, false, ToolWindows.Leaf(root)) : null;
    }

    /// <summary>
    /// The one project folder a window shows: its only folder, or the folder that
    /// holds all the others (tools often run in a project's subfolders). Null for a
    /// window with unrelated folders, where one settings file can't cover them all.
    /// </summary>
    public static string? ProjectRoot(IReadOnlyList<string> roots)
    {
        var cleaned = roots
            .Select(r => r.Length > 1 && r[^1] is ('/' or '\\') && !(r.Length == 3 && r[1] == ':') ? r[..^1] : r)
            .ToArray();
        return cleaned.FirstOrDefault(candidate => cleaned.All(r =>
            r.Equals(candidate, StringComparison.OrdinalIgnoreCase)
            || r.StartsWith(candidate + "/", StringComparison.OrdinalIgnoreCase)
            || r.StartsWith(candidate + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>"VS Code · shop", or the host alone when the project is unknown.</summary>
    public static string Title(ToolWindow window) => window.Title is { } title ? $"{window.Host} · {title}" : window.Host;

    private static ulong Sum(IEnumerable<ToolCopy> copies) => copies.Aggregate(0UL, (sum, c) => sum + c.MemoryBytes);
}

/// <summary>Reads the open windows of every editor the naming sheet knows.</summary>
public static class EditorState
{
    /// <param name="settingsBase">Application Support on the Mac, AppData\Roaming on Windows.</param>
    public static IReadOnlyList<OpenWorkspace> Read(string settingsBase, NamingSpec? spec = null)
    {
        spec ??= NamingSpec.Default;
        var all = new List<OpenWorkspace>();
        foreach (var folder in spec.Kinds.Hosts.SelectMany(h => h.SettingsFolders))
        {
            var storage = Path.Combine(settingsBase, folder, "User", "globalStorage", "storage.json");
            if (ReadText(storage) is { } json) all.AddRange(ToolWindows.OpenWorkspaces(json, ReadText));
        }
        return all;
    }

    private static string? ReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length < 8_000_000 ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
