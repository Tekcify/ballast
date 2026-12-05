using System.Globalization;
using System.Text.Json;

namespace Ballast.Core;

/// <summary>
/// One line of the setup checkup. <see cref="Passed"/> is null when the tool is
/// not installed, so the line does not count.
/// </summary>
public sealed record CheckItem(string Id, string Title, bool? Passed, string Detail);

/// <summary>
/// Reads other apps' settings, never writes them. Mirrors the Mac's Checkup;
/// every parser takes text so it can be checked against real files.
/// </summary>
public static class Checkup
{
    public sealed record DockerLimits(int? MemoryMiB, int? Cpus);

    /// <summary>Docker Desktop's settings-store.json, and whether it runs on WSL 2.</summary>
    public static (DockerLimits Limits, bool Wsl)? DockerSettings(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            int? Number(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            var wsl = root.TryGetProperty("wslEngineEnabled", out var engine) && engine.ValueKind == JsonValueKind.True;
            return (new DockerLimits(Number("MemoryMiB"), Number("Cpus")), wsl);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The [wsl2] memory and processors lines of .wslconfig, which cap Docker on WSL 2.</summary>
    public static DockerLimits WslLimits(string? ini)
    {
        int? memory = null, cpus = null;
        var inWsl2 = false;
        foreach (var raw in (ini ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inWsl2 = line.Equals("[wsl2]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inWsl2 || line.StartsWith('#') || line.StartsWith(';')) continue;
            var equals = line.IndexOf('=');
            if (equals < 0) continue;
            var key = line[..equals].Trim().ToLowerInvariant();
            var value = line[(equals + 1)..].Trim();
            if (key == "memory") memory = ParseMiB(value);
            else if (key == "processors" && int.TryParse(value, CultureInfo.InvariantCulture, out var n)) cpus = n;
        }
        return new DockerLimits(memory, cpus);
    }

    /// <summary>"8GB", "4096MB", "512kB" as MiB.</summary>
    public static int? ParseMiB(string text)
    {
        var t = text.Trim().ToUpperInvariant();
        (string Suffix, double Scale)[] units = [("TB", 1024 * 1024), ("GB", 1024), ("MB", 1), ("KB", 1.0 / 1024), ("B", 1.0 / 1048576)];
        foreach (var (suffix, scale) in units)
        {
            if (t.EndsWith(suffix) && double.TryParse(t[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                return (int)Math.Round(n * scale);
        }
        return null;
    }

    /// <summary>Docker is capped when its VM may use at most half the memory and leaves a CPU free.</summary>
    public static CheckItem Docker(DockerLimits? limits, ulong ramBytes, int cores, bool wsl)
    {
        if (limits is null) return new CheckItem("docker", "Docker", null, "Docker Desktop is not installed.");
        var where = wsl ? "the [wsl2] section of .wslconfig in your user folder" : "Docker Desktop, Settings, Resources";
        var ramMiB = (int)(ramBytes / 1_048_576);
        if (limits.MemoryMiB is not { } memory)
        {
            return new CheckItem("docker", "Docker is capped", false,
                wsl ? "No memory limit is set, so WSL takes up to half your memory and keeps it. Add memory=8GB to " + where + "."
                    : "No memory limit is set, so Docker takes its default share. Set one in " + where + ".");
        }
        var memoryOk = memory <= ramMiB / 2;
        var cpuOk = (limits.Cpus ?? cores) < cores;
        var cap = $"{Fmt.Bytes((ulong)memory * 1_048_576)} and {(limits.Cpus is { } c ? $"{c} of {cores}" : $"all {cores}")} CPUs";
        if (memoryOk && cpuOk) return new CheckItem("docker", "Docker is capped", true, $"Its VM may use {cap}.");
        var advice = memoryOk ? "Leave at least one CPU for everything else" : $"Keep it to half your memory or less ({Fmt.Bytes((ulong)(ramMiB / 2) * 1_048_576)})";
        return new CheckItem("docker", "Docker is capped", false, $"Its VM may use {cap}. {advice}, in {where}.");
    }

    /// <summary>Memory Saver from Chrome's Local State; null when the file says nothing about it.</summary>
    public static bool? ChromeMemorySaver(string localStateJson)
    {
        try
        {
            using var document = JsonDocument.Parse(localStateJson);
            if (!document.RootElement.TryGetProperty("performance_tuning", out var tuning)) return null;
            return tuning.TryGetProperty("high_efficiency_mode", out var mode)
                && mode.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Number && state.GetInt32() != 0;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static CheckItem Chrome(bool? memorySaver, bool installed) =>
        !installed ? new CheckItem("chrome", "Chrome", null, "Chrome is not installed.")
        : memorySaver == true ? new CheckItem("chrome", "Chrome Memory Saver is on", true, "Tabs you are not using give their memory back.")
        : new CheckItem("chrome", "Chrome Memory Saver is on", false,
            "Turn it on in Chrome, Settings, Performance, so tabs you are not using give their memory back.");

    /// <summary>The MB that --max-old-space-size sets in a NODE_OPTIONS value.</summary>
    public static int? NodeCap(string? nodeOptions)
    {
        const string flag = "--max-old-space-size=";
        var at = nodeOptions?.IndexOf(flag, StringComparison.Ordinal) ?? -1;
        if (at < 0) return null;
        var digits = new string(nodeOptions![(at + flag.Length)..].TakeWhile(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, CultureInfo.InvariantCulture, out var mb) ? mb : null;
    }

    public static CheckItem Node(int? capMB, bool installed) =>
        !installed ? new CheckItem("node", "Node", null, "Node is not installed.")
        : capMB is { } mb ? new CheckItem("node", "Node's memory is capped", true, $"NODE_OPTIONS stops each Node process at {Fmt.Bytes((ulong)mb * 1_048_576)}.")
        : new CheckItem("node", "Node's memory is capped", false,
            "Set a user environment variable NODE_OPTIONS to --max-old-space-size=4096 so one dev server cannot grow past 4 GB.");

    public static string Score(IEnumerable<CheckItem> items)
    {
        var counted = items.Where(i => i.Passed is not null).ToArray();
        return $"{counted.Count(i => i.Passed == true)} of {counted.Length} set up";
    }
}
