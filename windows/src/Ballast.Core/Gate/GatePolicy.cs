using System.Globalization;
using System.Text.Json;

namespace Ballast.Core;

/// <summary>
/// The shared list of heavy commands, <c>shared/gate/heavy-commands.json</c>.
/// </summary>
public sealed class HeavyCommands
{
    public List<string> Patterns { get; set; } = [];
    public List<string> Excludes { get; set; } = [];

    internal const string ResourceName = "Ballast.Core.heavy-commands.json";

    private static readonly Lazy<HeavyCommands> Bundled = new(() =>
    {
        using var stream = typeof(HeavyCommands).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"{ResourceName} is not bundled");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    public static HeavyCommands Default => Bundled.Value;

    public static HeavyCommands Parse(string json)
    {
        var list = JsonSerializer.Deserialize(json, CoreJson.Default.HeavyCommands)
            ?? throw new InvalidDataException("heavy command list is empty");
        if (list.Patterns.Count == 0) throw new InvalidDataException("heavy command list has no patterns");
        if (list.Patterns.Concat(list.Excludes).Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("heavy command list has a blank entry");
        return list;
    }

    /// <summary>The pattern a command line matches, or null when it is not a heavy job.</summary>
    public string? Match(string commandLine)
    {
        if (Excludes.Any(e => commandLine.Contains(e, StringComparison.OrdinalIgnoreCase))) return null;
        return Patterns.FirstOrDefault(p => ContainsWord(commandLine, p));
    }

    /// <summary>
    /// True when <paramref name="pattern"/> appears as a whole word: "jest" in
    /// "node_modules/.bin/jest" but not in "jester" or "majestic".
    /// </summary>
    public static bool ContainsWord(string text, string pattern)
    {
        var from = 0;
        while (true)
        {
            var at = text.IndexOf(pattern, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            var end = at + pattern.Length;
            var startOk = at == 0 || text[at - 1] is ' ' or '/' or '\\' or '"' or '\'' or '\t';
            var endOk = end == text.Length || text[end] is ' ' or '=' or '"' or '\'' or '.' or '/' or '\\' or '\t' or ':';
            if (startOk && endOk) return true;
            from = at + 1;
        }
    }
}

/// <summary>One process as the gate sees it. The command line is used for matching and then dropped.</summary>
public sealed record GateProcess(int Pid, int ParentPid, string CommandLine);

/// <summary>What the machine looks like right now.</summary>
public sealed record GateReading(double Load1, double MemoryFreePercent, IReadOnlyList<GateProcess> Processes);

/// <summary>How much the gate lets run at once.</summary>
public sealed record GateLimits(int Jobs, double Load, double MemoryFreePercent)
{
    /// <summary>The limits tuning fits to this machine.</summary>
    public static GateLimits From(IReadOnlyDictionary<string, TunedValue> tuned) => new(
        (int)tuned["heavyJobs"].Value,
        tuned["loadLimit"].Value,
        tuned["gateMemoryFreePercent"].Value);
}

/// <summary>A heavy job running outside the gate, named by the pattern it matched.</summary>
public sealed record HeavyJob(int Pid, string Name);

public sealed record GateVerdict(bool CanRun, IReadOnlyList<string> Reasons, IReadOnlyList<HeavyJob> Ungated);

/// <summary>
/// Decides whether a heavy job may start. Pure: the same reading and limits
/// always give the same verdict.
/// </summary>
public static class GatePolicy
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <param name="gatedJobs">Jobs holding a gate slot or a hook reservation.</param>
    /// <param name="gatedPids">Processes holding a slot; their children are already counted.</param>
    /// <param name="ownPid">The asking process; it and its parents are never a job.</param>
    public static GateVerdict Decide(
        GateReading reading, GateLimits limits, int gatedJobs, IReadOnlySet<int> gatedPids, int ownPid,
        HeavyCommands? heavy = null)
    {
        var ungated = Ungated(reading.Processes, gatedPids, ownPid, heavy ?? HeavyCommands.Default);
        var reasons = new List<string>();

        var busy = gatedJobs + ungated.Count;
        if (busy >= limits.Jobs)
        {
            var names = ungated.Select(j => j.Name).ToList();
            if (gatedJobs > 0) names.Insert(0, gatedJobs == 1 ? "1 gated job" : $"{gatedJobs} gated jobs");
            reasons.Add($"{busy} heavy {(busy == 1 ? "job is" : "jobs are")} running ({string.Join(", ", names)}); "
                + $"this machine runs {limits.Jobs} at once");
        }
        if (reading.Load1 > limits.Load)
        {
            reasons.Add($"load is {reading.Load1.ToString("0.#", Invariant)}, above this machine's limit of {limits.Load.ToString("0.#", Invariant)}");
        }
        if (reading.MemoryFreePercent < limits.MemoryFreePercent)
        {
            reasons.Add($"{reading.MemoryFreePercent.ToString("0", Invariant)}% of memory is free, "
                + $"below the {limits.MemoryFreePercent.ToString("0", Invariant)}% it needs");
        }
        return new GateVerdict(reasons.Count == 0, reasons, ungated);
    }

    /// <summary>
    /// Heavy processes the gate did not start. A job's own workers count once:
    /// a match whose parent chain already has a match is part of that job.
    /// </summary>
    public static IReadOnlyList<HeavyJob> Ungated(
        IReadOnlyList<GateProcess> processes, IReadOnlySet<int> gatedPids, int ownPid, HeavyCommands heavy)
    {
        var parents = new Dictionary<int, int>();
        foreach (var process in processes) parents[process.Pid] = process.ParentPid;

        var own = new HashSet<int>();
        for (var pid = ownPid; pid > 1 && own.Add(pid);) pid = parents.GetValueOrDefault(pid);

        var matches = new Dictionary<int, string>();
        foreach (var process in processes)
        {
            if (own.Contains(process.Pid)) continue;
            if (heavy.Match(process.CommandLine) is { } pattern) matches[process.Pid] = pattern;
        }

        var jobs = new List<HeavyJob>();
        foreach (var (pid, pattern) in matches.OrderBy(m => m.Key))
        {
            var partOfAnother = false;
            var seen = new HashSet<int> { pid };
            for (var parent = parents.GetValueOrDefault(pid); parent > 1 && seen.Add(parent); parent = parents.GetValueOrDefault(parent))
            {
                if (gatedPids.Contains(parent) || matches.ContainsKey(parent))
                {
                    partOfAnother = true;
                    break;
                }
            }
            if (!partOfAnother && !gatedPids.Contains(pid)) jobs.Add(new HeavyJob(pid, pattern));
        }
        return jobs;
    }
}
