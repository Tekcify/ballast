using System.Text.Json;

namespace Ballast.Core;

/// <summary>
/// The shared sheet of heavy professional apps, <c>shared/heavy-apps/heavy-apps.json</c>,
/// as bundled into this library: how to spot each app, what helps it, and the
/// Storage rules that clear its caches.
/// </summary>
public sealed class HeavyAppsSheet
{
    public int Version { get; set; }
    public List<HeavyApp> Apps { get; set; } = [];
}

public sealed class HeavyApp
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Field { get; set; } = "";
    /// <summary>The release the app first appeared in.</summary>
    public string Since { get; set; } = "";
    public HeavyAppMatch Match { get; set; } = new();
    /// <summary>Platforms (mac, windows, web) whose identifiers in Match have been confirmed.</summary>
    public Dictionary<string, HeavyAppProof> Checked { get; set; } = [];
    /// <summary>Storage rules that clear this app's caches, each confirmed per platform.</summary>
    public List<HeavyAppStorage> Storage { get; set; } = [];
    /// <summary>Ids of Checkup lines about this app, such as docker or chrome.</summary>
    public List<string> Checkup { get; set; } = [];
    public List<HeavyAppTip> Tips { get; set; } = [];
}

/// <summary>That something was confirmed for a platform: the release it arrived in, and where it was confirmed.</summary>
public sealed class HeavyAppProof
{
    public string Since { get; set; } = "";
    public string Source { get; set; } = "";
}

/// <summary>A Storage rule, by its title, confirmed per platform.</summary>
public sealed class HeavyAppStorage
{
    public string Title { get; set; } = "";
    public Dictionary<string, HeavyAppProof> Checked { get; set; } = [];
}

public sealed class HeavyAppMatch
{
    public List<string> Mac { get; set; } = [];
    public List<string> Windows { get; set; } = [];
    /// <summary>Tab hosts and paths, for the Chrome extension; some apps only run there.</summary>
    public List<string> Web { get; set; } = [];
}

public sealed class HeavyAppTip
{
    /// <summary>show: a setting the user changes; know: why the app is heavy.</summary>
    public string Kind { get; set; } = "";
    public string? Title { get; set; }
    public string? Text { get; set; }
    public string? Mac { get; set; }
    public string? Windows { get; set; }
    public string? Warning { get; set; }
    /// <summary>How the tip reads in a browser; the Chrome extension shows only tips that have one.</summary>
    public string? Web { get; set; }
    /// <summary>Platforms the tip has been confirmed on. It shows only there.</summary>
    public Dictionary<string, HeavyAppProof> Checked { get; set; } = [];
}

public static class HeavyApps
{
    internal const string ResourceName = "Ballast.Core.heavy-apps.json";

    private static readonly Lazy<HeavyAppsSheet> Bundled = new(() =>
    {
        using var stream = typeof(HeavyApps).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"{ResourceName} is not bundled");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    public static HeavyAppsSheet Sheet => Bundled.Value;

    /// <summary>
    /// What "heavy" means in the section: an app or editor window listed there is
    /// using at least this much. Lower than the per-app quit threshold, which is
    /// about when to suggest quitting, not when an app is worth a look. Mirrors
    /// <c>HeavyApps.floorBytes</c> on the Mac.
    /// </summary>
    public const ulong FloorBytes = 1_073_741_824;

    /// <summary>Whether a row using this much memory belongs in Heavy apps.</summary>
    public static bool IsHeavy(ulong memoryBytes) => memoryBytes >= FloorBytes;

    public static HeavyAppsSheet Parse(string json) =>
        JsonSerializer.Deserialize(json, CoreJson.Default.HeavyAppsSheet)
        ?? throw new InvalidDataException("heavy apps sheet is empty");

    /// <summary>
    /// Whether a process is this app: a Windows pattern found, ignoring case, in its
    /// executable path or, when the path is unknown, in its image name.
    /// </summary>
    public static bool Matches(HeavyApp app, string? executablePath, string imageName)
    {
        var haystack = string.IsNullOrEmpty(executablePath) ? "\\" + imageName : WinPath.Normalize(executablePath);
        return app.Match.Windows.Any(p => p.Length > 0 && haystack.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The sheet's apps that are running, in sheet order, each once.</summary>
    public static IReadOnlyList<HeavyApp> Find(IEnumerable<(string? ExecutablePath, string ImageName)> processes, HeavyAppsSheet? sheet = null)
    {
        var running = processes.ToList();
        return (sheet ?? Sheet).Apps
            .Where(app => running.Any(p => Matches(app, p.ExecutablePath, p.ImageName)))
            .ToList();
    }

    public static IReadOnlyList<HeavyApp> Find(IEnumerable<RawProcess> processes) =>
        Find(processes.Select(p => (p.ExecutablePath, p.ImageName)));

    /// <summary>App groups carry their name without .exe, so it is put back for name patterns.</summary>
    public static IReadOnlyList<HeavyApp> Find(IEnumerable<AppGroup> groups) =>
        Find(groups.Select(g => (g.ExecutablePath, g.ProcessName + ".exe")));

    /// <summary>
    /// The sheet's apps that are running and shown on Windows, each with the biggest
    /// app group it matched, biggest first, one entry per app. An entry not shown yet
    /// still claims its app, so the app never turns up under a broader entry's name
    /// and tips. Mirrors <c>HeavyApps.running(in:)</c> on the Mac.
    /// </summary>
    public static IReadOnlyList<RunningHeavyApp> Running(IEnumerable<AppGroup> groups, HeavyAppsSheet? sheet = null)
    {
        var apps = (sheet ?? Sheet).Apps;
        var found = new List<RunningHeavyApp>();
        foreach (var group in groups.OrderByDescending(g => g.MemoryBytes))
        {
            var app = apps.FirstOrDefault(a => Matches(a, group.ExecutablePath, group.ProcessName + ".exe"));
            if (app is null || !ShownOnWindows(app) || found.Any(f => f.App.Id == app.Id)) continue;
            found.Add(new RunningHeavyApp(app, group));
        }
        return found;
    }

    /// <summary>
    /// Tips shown on Windows: confirmed there, and either a note or a setting with a
    /// Windows menu path. Support grows by release: an unconfirmed tip stays hidden
    /// rather than risk being wrong.
    /// </summary>
    public static IReadOnlyList<HeavyAppTip> WindowsTips(HeavyApp app) =>
        app.Tips.Where(t => t.Checked.ContainsKey("windows") && (t.Kind == "know" || !string.IsNullOrEmpty(t.Windows))).ToList();

    /// <summary>
    /// Whether the app gets a row on Windows: its identifiers are confirmed there, or
    /// one of its one-click fixes is. The rest wait, hidden, for a later release.
    /// </summary>
    public static bool ShownOnWindows(HeavyApp app) =>
        app.Checked.ContainsKey("windows") || WindowsStorage(app).Count > 0;

    /// <summary>Titles of the Storage rules confirmed on Windows.</summary>
    public static IReadOnlyList<string> WindowsStorage(HeavyApp app) =>
        app.Storage.Where(s => s.Checked.ContainsKey("windows")).Select(s => s.Title).ToList();

    /// <summary>The app's one-click caches as the last storage scan found them, empty ones left out.</summary>
    public static IReadOnlyList<HeavyAppCache> Caches(HeavyApp app, IEnumerable<CleanupItem> scanned)
    {
        var items = scanned.ToList();
        return WindowsStorage(app)
            .Select(title => new HeavyAppCache(title, items.Where(i => i.Title == title).Aggregate(0UL, (sum, i) => sum + i.SizeBytes)))
            .Where(c => c.Bytes > 0)
            .ToList();
    }

    /// <summary>"Media cache files 12 GB · 2 tips", or the app's field when there is nothing to show.</summary>
    public static string Glance(HeavyApp app, IReadOnlyList<HeavyAppCache> caches)
    {
        var parts = new List<string>();
        if (caches.MaxBy(c => c.Bytes) is { } biggest) parts.Add($"{biggest.Title} {Fmt.Bytes(biggest.Bytes)}");
        var tips = WindowsTips(app).Count;
        if (tips > 0) parts.Add(Fmt.Plural(tips, "tip"));
        return parts.Count > 0 ? string.Join(" · ", parts)
            : app.Field.Length == 0 ? "" : char.ToUpperInvariant(app.Field[0]) + app.Field[1..];
    }

    /// <summary>The line under an app's caches: what to do, or why nothing is listed.</summary>
    public static string StorageNote(HeavyApp app, IReadOnlyList<HeavyAppCache> caches, bool scanned) =>
        !scanned ? "Scan Storage to see how big its caches are."
        : caches.Count == 0 ? "Its caches are empty right now."
        : $"Quit {app.Name}, then clear {(caches.Count == 1 ? "it" : "them")} in Storage.";
}

public sealed record RunningHeavyApp(HeavyApp App, AppGroup Group);

public sealed record HeavyAppCache(string Title, ulong Bytes);
