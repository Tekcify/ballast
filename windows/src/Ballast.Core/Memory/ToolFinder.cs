namespace Ballast.Core;

/// <summary>
/// One running copy of a named tool, such as one chrome-devtools-mcp server or
/// one Claude Code session: the root process and the processes that are part of it.
/// </summary>
public sealed record ToolCopy
{
    public required string Label { get; init; }
    public required string Kind { get; init; }
    public required ProcessRef Root { get; init; }
    /// <summary>
    /// The root and its descendants with the same name; for an agent, also its
    /// MCP servers. Never anything else it started, such as a dev server.
    /// </summary>
    public IReadOnlyList<ProcessRef> Processes { get; init; } = [];
    public ulong MemoryBytes { get; init; }
    public double CpuPercent { get; init; }
    public DateTime StartedAt { get; init; }
    /// <summary>The app that started it has gone, and it kept running.</summary>
    public bool IsOrphan { get; init; }
    /// <summary>The editor or terminal it runs under, such as VS Code. Null when none is known.</summary>
    public string? Host { get; init; }
    /// <summary>
    /// The nearest host process above it. Each editor window has its own extension
    /// host, so copies with the same value share a window.
    /// </summary>
    public int? HostProcess { get; init; }
}

/// <summary>Several copies of one tool where one would do.</summary>
public sealed record DuplicateTools(string Label, IReadOnlyList<ToolCopy> Copies)
{
    /// <summary>The newest copy is kept: it belongs to the session started last.</summary>
    public ToolCopy Keep => Copies.MaxBy(c => c.StartedAt)!;

    public IReadOnlyList<ToolCopy> Extra => Copies.Where(c => c.Root != Keep.Root).ToArray();

    public ulong ExtraBytes => Extra.Aggregate(0UL, (sum, c) => sum + c.MemoryBytes);
}

public sealed record ToolReport(IReadOnlyList<ToolCopy> Copies, IReadOnlyList<DuplicateTools> Duplicates, IReadOnlyList<ToolCopy> Orphans)
{
    public static ToolReport Empty { get; } = new([], [], []);
}

/// <summary>
/// Finds the named tools in a process list: every copy, copies of the same MCP
/// server, and tools whose parent app has gone. Pure: it reads only the list.
/// </summary>
public static class ToolFinder
{
    private const int MaxDepth = 64;

    public static ToolReport Find(IReadOnlyList<RawProcess> processes, NamingSpec? spec = null)
    {
        spec ??= NamingSpec.Default;
        var byPid = new Dictionary<int, RawProcess>();
        foreach (var process in processes) byPid.TryAdd(process.Pid, process);

        // A parent counts only if it started first; otherwise the pid was reused.
        RawProcess? ParentOf(RawProcess child) =>
            child.ParentPid != child.Pid && byPid.TryGetValue(child.ParentPid, out var parent) && parent.StartedAt <= child.StartedAt
                ? parent
                : null;

        var children = new Dictionary<int, List<RawProcess>>();
        foreach (var process in byPid.Values)
        {
            if (ParentOf(process) is not { } parent) continue;
            if (!children.TryGetValue(parent.Pid, out var list)) children[parent.Pid] = list = [];
            list.Add(process);
        }

        var copies = new List<ToolCopy>();
        foreach (var root in byPid.Values)
        {
            if (root.Label is not { } label || ToolKind.Of(label, spec) is not { } kind) continue;
            if (ParentOf(root)?.Label == label) continue;

            var members = new List<RawProcess> { root };
            var queue = new Queue<(RawProcess Process, int Depth)>([(root, 0)]);
            var seen = new HashSet<int> { root.Pid };
            while (queue.TryDequeue(out var item))
            {
                if (item.Depth >= MaxDepth || !children.TryGetValue(item.Process.Pid, out var kids)) continue;
                foreach (var kid in kids)
                {
                    if (!seen.Add(kid.Pid)) continue;
                    var belongs = kid.Label == label
                        || (kind == ToolKind.Agent && ToolKind.Of(kid.Label, spec) == ToolKind.Mcp);
                    if (belongs) members.Add(kid);
                    queue.Enqueue((kid, item.Depth + 1));
                }
            }

            var parent = ParentOf(root);
            var orphan = spec.Kinds.OrphanKinds.Contains(kind) && (root.ParentPid <= 1 || parent is null);
            var (host, hostProcess) = HostOf(root, ParentOf, spec);
            copies.Add(new ToolCopy
            {
                Label = label,
                Kind = kind,
                Root = new ProcessRef(root.Pid, root.StartedAt),
                Processes = members.OrderBy(m => m.Pid).Select(m => new ProcessRef(m.Pid, m.StartedAt)).ToArray(),
                MemoryBytes = members.Aggregate(0UL, (sum, m) => sum + m.MemoryBytes),
                CpuPercent = members.Sum(m => m.CpuPercent),
                StartedAt = root.StartedAt,
                IsOrphan = orphan,
                Host = host,
                HostProcess = hostProcess,
            });
        }

        var duplicates = copies
            .Where(c => !c.IsOrphan && spec.Kinds.DuplicateKinds.Contains(c.Kind))
            .GroupBy(c => c.Label, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => new DuplicateTools(g.Key, g.OrderBy(c => c.StartedAt).ToArray()))
            .OrderByDescending(d => d.ExtraBytes)
            .ToArray();
        var orphans = copies.Where(c => c.IsOrphan).OrderByDescending(c => c.MemoryBytes).ToArray();
        return new ToolReport(copies.OrderByDescending(c => c.MemoryBytes).ToArray(), duplicates, orphans);
    }

    private static (string? Host, int? Process) HostOf(RawProcess root, Func<RawProcess, RawProcess?> parentOf, NamingSpec spec)
    {
        var current = parentOf(root);
        for (var depth = 0; current is not null && depth < MaxDepth; depth++, current = parentOf(current))
        {
            if (spec.Kinds.Hosts.FirstOrDefault(h => h.Matches(current.ExecutablePath)) is { } host)
            {
                return (host.Name, current.Pid);
            }
        }
        return (null, null);
    }
}
