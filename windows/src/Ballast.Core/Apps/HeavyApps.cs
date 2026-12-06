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
    public HeavyAppMatch Match { get; set; } = new();
    /// <summary>Titles of Storage rules that clear this app's caches.</summary>
    public List<string> Storage { get; set; } = [];
    /// <summary>Ids of Checkup lines about this app, such as docker or chrome.</summary>
    public List<string> Checkup { get; set; } = [];
    public List<HeavyAppTip> Tips { get; set; } = [];
}

public sealed class HeavyAppMatch
{
    public List<string> Mac { get; set; } = [];
    public List<string> Windows { get; set; } = [];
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
}
