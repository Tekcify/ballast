namespace Ballast.Core;

public static class ScanPlanning
{
    public static IReadOnlyList<T> Outermost<T>(IReadOnlyList<T> items, Func<T, string> path, Func<T, bool> swallows)
    {
        var ordered = items
            .Select((item, index) => (Item: item, Index: index, Path: WinPath.Normalize(path(item))))
            .OrderBy(p => p.Path.Length)
            .ToList();
        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<(T Item, int Index)>();

        foreach (var (item, index, itemPath) in ordered)
        {
            var current = itemPath;
            var covered = false;
            while (true)
            {
                var parent = WinPath.Parent(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                if (owners.Contains(parent))
                {
                    covered = true;
                    break;
                }
                current = parent;
            }
            if (covered) continue;
            kept.Add((item, index));
            if (swallows(item)) owners.Add(itemPath);
        }
        return kept.OrderBy(k => k.Index).Select(k => k.Item).ToList();
    }

    public static string PatternKey(string root, string pattern) => WinPath.Normalize(root) + "|" + pattern;

    public static string? Classify(string path, IReadOnlyCollection<string> patterns)
    {
        var leaf = WinPath.Leaf(path);
        var byName = patterns.FirstOrDefault(p => !p.Contains('\\') && p.Equals(leaf, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;
        var normalized = WinPath.Normalize(path);
        return patterns.FirstOrDefault(p => p.Contains('\\') && normalized.EndsWith("\\" + p, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class StorageScanner(KnownFolders folders, IStorageProbe probe)
{
    private const ulong MinimumSize = 1_048_576;

    /// <summary>
    /// The same guard the cleaner uses. A cache the guard would refuse, such as a
    /// project under Desktop or Documents, is still measured but listed as kept,
    /// so it is never ticked and then refused at clean time.
    /// </summary>
    private readonly DeletionGuard _guard =
        new(folders.Home, CleanupTarget.All(folders, includeDependencies: true), probe.IsLink);

    private static readonly HashSet<string> SkipAtTop = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", "Pictures", "Music", "Videos", "Saved Games", "Favorites", "Contacts", "Links",
        "Searches", "Application Data", "Local Settings", "Cookies",
    };

    private static readonly HashSet<string> AlwaysSkipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".openai", ".pnpm-store", ".claude", ".codex", ".cursor", ".agents",
        "$Recycle.Bin", "System Volume Information",
    };

    private sealed record Context(IReadOnlyDictionary<string, string> Live, RunningProcesses Running, ProjectActivity Activity);

    private sealed record Candidate(string Path, CleanupTarget Target)
    {
        public string? ProjectRoot { get; init; }
        public string? Title { get; init; }
        public string? Category { get; init; }
        public Risk? Risk { get; init; }
        public string? Reason { get; init; }
        public CleanupAction Action { get; init; } = CleanupAction.RemovePath;
        public string? Companion { get; init; }
        public string? HeldBy { get; init; }
        public double? DormantAfterDays { get; init; }
        public IReadOnlyList<string> HoldPatterns { get; init; } = [];
        public bool IsFile { get; init; }

        public Risk EffectiveRisk => Risk ?? Target.Risk;
    }

    public async Task ScanAsync(
        bool includeDependencies,
        Action<ScanProgress> onProgress,
        Action<IReadOnlyList<CleanupItem>> onItems,
        CancellationToken ct,
        double activeProjectDays = 10)
    {
        var targets = CleanupTarget.All(folders, includeDependencies);
        onProgress(new ScanProgress("Hunting for build caches", 0, 1));

        var (context, candidates) = await Task.Run(() =>
        {
            var ctx = new Context(
                probe.LiveDirectories(),
                probe.Running(),
                new ProjectActivity(folders.Home, activeProjectDays, DateTime.UtcNow));
            var matches = RunSearches(targets, ct);
            onProgress(new ScanProgress("Checking emulators", 0, 1));
            var expanded = targets.SelectMany(t => Expand(t, matches, ctx)).ToList();
            var planned = ScanPlanning.Outermost(Dedupe(expanded), c => c.Path, c => c.EffectiveRisk.IsSelectable());
            return (ctx, planned);
        }, ct).ConfigureAwait(false);

        var total = candidates.Count;
        var completed = 0;
        onProgress(new ScanProgress("Sizing things up", 0, total));

        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        await Parallel.ForEachAsync(candidates, options, (candidate, token) =>
        {
            var item = Measure(candidate, context, token);
            var done = Interlocked.Increment(ref completed);
            onProgress(new ScanProgress("Sizing things up", done, total));
            if (item is not null) onItems([item]);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        onProgress(new ScanProgress("Done", total, total));
    }

    private static List<Candidate> Dedupe(IEnumerable<Candidate> candidates)
    {
        var best = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (!best.TryGetValue(candidate.Path, out var existing) || Rank(candidate) > Rank(existing))
            {
                best[candidate.Path] = candidate;
            }
        }
        return best.Values.ToList();
    }

    private static int Rank(Candidate candidate)
    {
        var specificity = candidate.Target.Shape switch
        {
            ShapeKind.Inventory => 5,
            ShapeKind.Directory or ShapeKind.File or ShapeKind.Contents or ShapeKind.RecycleBin => 4,
            ShapeKind.Nested or ShapeKind.NamedChildren or ShapeKind.OlderVersions => 3,
            ShapeKind.Search => 2,
            _ => 1,
        };
        return (int)candidate.EffectiveRisk * 10 + specificity;
    }

    private Dictionary<string, List<string>> RunSearches(IReadOnlyList<CleanupTarget> targets, CancellationToken ct)
    {
        var patternsByRoot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var depthByRoot = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets.Where(t => t.Shape == ShapeKind.Search))
        {
            var root = WinPath.Normalize(target.Path);
            if (!patternsByRoot.TryGetValue(root, out var patterns))
            {
                patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                patternsByRoot[root] = patterns;
            }
            patterns.UnionWith(target.SearchNames);
            depthByRoot[root] = Math.Max(depthByRoot.GetValueOrDefault(root), target.MaxDepth);
        }

        var grouped = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, patterns) in patternsByRoot)
        {
            foreach (var match in Search(root, patterns, depthByRoot[root], ct))
            {
                if (ScanPlanning.Classify(match, patterns) is not { } pattern) continue;
                var key = ScanPlanning.PatternKey(root, pattern);
                if (!grouped.TryGetValue(key, out var list))
                {
                    list = [];
                    grouped[key] = list;
                }
                list.Add(match);
            }
        }
        return grouped;
    }

    private List<string> Search(string root, IReadOnlyCollection<string> patterns, int maxDepth, CancellationToken ct)
    {
        var found = new List<string>();
        if (patterns.Count == 0 || !Directory.Exists(root)) return found;

        var isHome = WinPath.SameAs(root, folders.Home);
        var pruneDependencies = !patterns.Contains("node_modules");
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));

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
                var name = WinPath.Leaf(child);
                if (isHome && depth == 0 && (SkipAtTop.Contains(name) || name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (AlwaysSkipped.Contains(name)) continue;
                if (pruneDependencies && name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                if (ScanPlanning.Classify(child, patterns) is not null)
                {
                    found.Add(child);
                    continue;
                }
                if (depth + 1 < maxDepth) queue.Enqueue((child, depth + 1));
            }
        }
        return found;
    }

    private IReadOnlyList<Candidate> Expand(CleanupTarget target, Dictionary<string, List<string>> matches, Context context)
    {
        switch (target.Shape)
        {
            case ShapeKind.RecycleBin:
                return [new Candidate(target.Path, target)];

            case ShapeKind.Directory:
            case ShapeKind.Contents:
                return Directory.Exists(target.Path) && !probe.IsLink(target.Path) ? [new Candidate(target.Path, target)] : [];

            case ShapeKind.File:
                return File.Exists(target.Path) && !probe.IsLink(target.Path) ? [new Candidate(target.Path, target) { IsFile = true }] : [];

            case ShapeKind.Children:
                return Subfolders(target.Path)
                    .Where(child => !target.ExcludedChildren.Contains(WinPath.Leaf(child)))
                    .Select(child => new Candidate(child, target) { Title = WinPath.Leaf(child) })
                    .ToList();

            case ShapeKind.Nested:
                return NestedPaths(target.Path, target.NestedDepth, target.NestedLeaf, target.NestedSteps)
                    .Where(path => !target.ExcludedChildren.Contains(WinPath.Leaf(path)))
                    .Select(path => new Candidate(path, target) { Title = NestedTitle(path, target) })
                    .ToList();

            // Only the named folders, never the rest of the folder, such as a catalog.
            case ShapeKind.NamedChildren:
                return Subfolders(target.Path)
                    .Where(child => CleanupTarget.NameMatches(WinPath.Leaf(child), target.NameSuffix, target.ExcludedSuffixes))
                    .Select(child => new Candidate(child, target) { Title = WinPath.Leaf(child) })
                    .ToList();

            case ShapeKind.OlderVersions:
                return CleanupTarget.OlderVersionFolders(Subfolders(target.Path).Select(WinPath.Leaf))
                    .Select(name => new Candidate(WinPath.Join(target.Path, name), target) { Title = name })
                    .ToList();

            case ShapeKind.Search:
                return SearchCandidates(target, matches, context);

            case ShapeKind.Inventory when target.Inventory == InventoryKind.AndroidVirtualDevices:
                return VirtualDevices(target, context);

            case ShapeKind.Inventory when target.Inventory == InventoryKind.AndroidSystemImages:
                return SystemImages(target);

            default:
                return [];
        }
    }

    private static List<Candidate> SearchCandidates(CleanupTarget target, Dictionary<string, List<string>> matches, Context context)
    {
        var found = new List<Candidate>();
        var root = WinPath.Normalize(target.Path);
        var rootDepth = WinPath.Components(root).Length;
        foreach (var name in target.SearchNames)
        {
            if (!matches.TryGetValue(ScanPlanning.PatternKey(root, name), out var list)) continue;
            foreach (var match in list)
            {
                if (WinPath.Components(match).Length - rootDepth > target.MaxDepth) continue;
                if (target.Excludes(match)) continue;
                if (target.RequiredSibling is { } sibling && !File.Exists(WinPath.Join(WinPath.Parent(match), sibling))) continue;

                var candidate = new Candidate(match, target);
                if (target.GuardAgainstLiveProjects)
                {
                    candidate = candidate with { ProjectRoot = context.Activity.Root(match) };
                }
                if (target.HeldByOwningApp)
                {
                    var relative = WinPath.RelativeComponents(match, root);
                    if (relative.Length > 0)
                    {
                        candidate = candidate with
                        {
                            HoldPatterns = RunningProcesses.AppPatterns(relative[0]),
                            Title = $"{relative[0]} · {string.Join("\\", relative.Skip(1))}",
                        };
                    }
                }
                found.Add(candidate);
            }
        }
        return found;
    }

    private static List<string> Subfolders(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? Directory.EnumerateDirectories(path, "*", DirectoryMeasure.Shallow).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<string> NestedPaths(string basePath, int depth, string? leaf, IReadOnlyList<string> steps)
    {
        var level = new List<string> { basePath };
        for (var step = 1; step <= Math.Max(depth, 1); step++)
        {
            var next = new List<string>();
            foreach (var folder in level)
            {
                foreach (var child in Subfolders(folder))
                {
                    var name = WinPath.Leaf(child);
                    if (name.StartsWith('.')) continue;
                    if (step == depth && leaf is not null && !name.Equals(leaf, StringComparison.OrdinalIgnoreCase)) continue;
                    if (steps.Count >= step && !CleanupTarget.StepMatches(name, steps[step - 1])) continue;
                    next.Add(child);
                }
            }
            level = next;
        }
        return level;
    }

    private static string NestedTitle(string path, CleanupTarget target)
    {
        var parts = WinPath.RelativeComponents(path, target.Path);
        // Levels with a fixed name, such as Caches, say nothing about the item.
        var meaningful = target.NestedSteps.Count == parts.Length
            ? parts.Where((_, i) => target.NestedSteps[i].Contains('*')).ToArray()
            : target.NestedLeaf is null || parts.Length == 0 ? parts : parts[..^1];
        return string.Join(" · ", meaningful.TakeLast(2));
    }

    private static List<Candidate> VirtualDevices(CleanupTarget target, Context context) =>
        DeviceInventory.VirtualDevices(target.Path).Select(device => new Candidate(device.Folder, target)
        {
            Title = DeviceInventory.DisplayName(device.Name),
            Category = "Android emulator",
            Action = CleanupAction.AndroidVirtualDevice,
            Companion = device.Ini,
            HeldBy = context.Running.IsEmulatorRunning(device.Name) ? "Emulator" : null,
            Reason = device.SystemImage is { } image
                ? $"Emulator with its installed apps and data. Runs {DeviceInventory.ImageTitle(image)}."
                : null,
        }).ToList();

    private List<Candidate> SystemImages(CleanupTarget target)
    {
        var sdk = WinPath.Parent(target.Path);
        var images = DeviceInventory.SystemImages(sdk);
        var users = DeviceInventory.ImageUsers(images, DeviceInventory.VirtualDevices(folders.AndroidAvd));
        return images.Select(image =>
        {
            var candidate = new Candidate(WinPath.Join(sdk, image), target) { Title = DeviceInventory.ImageTitle(image) };
            return users.TryGetValue(image, out var names)
                ? candidate with
                {
                    Risk = Core.Risk.ReportOnly,
                    Reason = $"Used by {DeviceInventory.Names(names.Select(DeviceInventory.DisplayName).ToList())}.",
                }
                : candidate with
                {
                    DormantAfterDays = 0,
                    Reason = "No emulator uses it. Android Studio can download it again.",
                };
        }).ToList();
    }

    private CleanupItem? Measure(Candidate candidate, Context context, CancellationToken ct)
    {
        var target = candidate.Target;
        ulong size;
        DateTime? touched;

        switch (target.Shape)
        {
            case ShapeKind.RecycleBin:
                size = probe.RecycleBinSize() ?? 0;
                touched = null;
                break;
            case ShapeKind.Contents:
                var entries = DirectoryMeasure
                    .ContentsOlderThan(candidate.Path, target.MinimumAge ?? TimeSpan.Zero, DateTime.UtcNow, ct)
                    .ToList();
                size = entries.Aggregate(0UL, (sum, e) => sum + e.SizeBytes);
                touched = entries.Count == 0 ? null : entries.Max(e => e.LastTouchedUtc);
                break;
            case ShapeKind.File:
                try
                {
                    var file = new FileInfo(candidate.Path);
                    size = file.Exists ? (ulong)Math.Max(file.Length, 0) : 0;
                    touched = file.Exists ? file.LastWriteTimeUtc : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
                break;
            default:
                size = DirectoryMeasure.Size(candidate.Path, ct);
                touched = DirectoryMeasure.LastTouched(candidate.Path);
                break;
        }

        if (size < MinimumSize) return null;

        var risk = candidate.EffectiveRisk;
        var reason = candidate.Reason ?? target.Reason;
        if (target.Shape != ShapeKind.RecycleBin) (risk, reason) = _guard.Offer(risk, reason, candidate.Path);

        var projectRoot = target.GuardAgainstLiveProjects ? candidate.ProjectRoot : null;
        var patterns = candidate.HoldPatterns.Count == 0 ? target.HeldWhileRunning : candidate.HoldPatterns;
        var heldBy = candidate.HeldBy
            ?? (projectRoot is null ? null : LiveProjects.Holder(projectRoot, context.Live))
            ?? context.Running.Holder(patterns);

        return new CleanupItem
        {
            Path = candidate.Path,
            Title = candidate.Title ?? DisplayTitle(candidate),
            Category = candidate.Category ?? target.Category,
            Risk = risk,
            Reason = reason,
            SizeBytes = size,
            HeldBy = heldBy,
            LastTouched = touched,
            ProjectRoot = projectRoot,
            MinimumAge = target.MinimumAge,
            Group = target.Group,
            Action = candidate.Action,
            Companion = candidate.Companion,
            Note = Note(candidate),
            ProjectActive = projectRoot is null ? null : context.Activity.IsActive(projectRoot),
            DormantAfterDays = candidate.DormantAfterDays ?? target.DormantAfterDays,
            HoldPatterns = patterns,
            IsFile = candidate.IsFile,
        };
    }

    private static string? Note(Candidate candidate)
    {
        if (WinPath.Leaf(candidate.Path).Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(WinPath.Join(candidate.Path, ".pnpm")))
        {
            return "Mostly linked from the pnpm store, so the space you get back can be a lot smaller.";
        }
        return null;
    }

    private string DisplayTitle(Candidate candidate)
    {
        switch (candidate.Target.Shape)
        {
            case ShapeKind.Children:
            case ShapeKind.Nested:
            case ShapeKind.NamedChildren:
            case ShapeKind.OlderVersions:
                return WinPath.Leaf(candidate.Path);
            case ShapeKind.Search:
                var root = candidate.ProjectRoot ?? WinPath.Parent(candidate.Path);
                var leaf = string.Join("\\", WinPath.RelativeComponents(candidate.Path, root));
                return $"{ProjectLabel(candidate.ProjectRoot)} · {leaf}";
            default:
                return candidate.Target.Title;
        }
    }

    private string ProjectLabel(string? projectRoot)
    {
        if (projectRoot is null) return "project";
        var parts = WinPath.IsInside(projectRoot, folders.Home)
            ? WinPath.RelativeComponents(projectRoot, folders.Home)
            : WinPath.Components(projectRoot);
        return parts.Length == 0 ? "project" : string.Join("/", parts.TakeLast(2));
    }
}
