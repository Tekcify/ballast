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
    /// <summary>Programs whose arguments are only text, such as grep and echo.</summary>
    public List<string> TextTools { get; set; } = [];
    /// <summary>Shells whose <c>-c</c> argument is itself a command to read.</summary>
    public List<string> Shells { get; set; } = [];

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
    /// The pattern a shell command would run, or null. Each part between ;, &amp;&amp;,
    /// ||, | and new lines is read on its own; quoted text and the arguments of
    /// text tools are skipped, so <c>grep vitest</c> or <c>git commit -m "fix jest"</c>
    /// is not a heavy job, while <c>sh -c 'pnpm vitest'</c> is.
    /// </summary>
    public string? MatchShell(string command, int depth = 0)
    {
        if (depth > 3) return null;
        foreach (var segment in ShellSegments(command))
        {
            var words = segment.SkipWhile(w => !w.Quoted && IsAssignment(w.Text)).ToList();
            if (words.Count == 0) continue;
            var program = ProgramName(words[0].Text);
            if (TextTools.Contains(program, StringComparer.OrdinalIgnoreCase)) continue;
            if (Shells.Contains(program, StringComparer.OrdinalIgnoreCase))
            {
                var flag = words.FindIndex(1, w => !w.Quoted && w.Text.StartsWith('-') && !w.Text.StartsWith("--") && w.Text.Contains('c'));
                if (flag > 0 && flag + 1 < words.Count && MatchShell(words[flag + 1].Text, depth + 1) is { } inner) return inner;
                continue;
            }
            if (Match(string.Join(' ', words.Where(w => !w.Quoted).Select(w => w.Text))) is { } found) return found;
        }
        return null;
    }

    private static bool IsAssignment(string word)
    {
        var equals = word.IndexOf('=');
        return equals > 0 && word[..equals].All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static string ProgramName(string word)
    {
        var cut = word.LastIndexOfAny(['/', '\\']);
        return cut < 0 ? word : word[(cut + 1)..];
    }

    /// <summary>Splits a shell command into parts, each a list of words, the way a POSIX shell quotes.</summary>
    internal static List<List<(string Text, bool Quoted)>> ShellSegments(string command)
    {
        var segments = new List<List<(string Text, bool Quoted)>> { new() };
        var word = new System.Text.StringBuilder();
        var inWord = false;
        var quotedWord = false;
        void EndWord()
        {
            if (inWord) segments[^1].Add((word.ToString(), quotedWord));
            word.Clear();
            inWord = false;
            quotedWord = false;
        }
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c is '\'' or '"')
            {
                var close = command.IndexOf(c, i + 1);
                if (close < 0) close = command.Length;
                word.Append(command, i + 1, close - i - 1);
                inWord = true;
                quotedWord = true;
                i = close;
            }
            else if (c == '\\' && i + 1 < command.Length)
            {
                word.Append(command[++i]);
                inWord = true;
            }
            else if (c is ';' or '|' or '&' or '\n' or '(' or ')')
            {
                EndWord();
                if (segments[^1].Count > 0) segments.Add([]);
            }
            else if (char.IsWhiteSpace(c))
            {
                EndWord();
            }
            else
            {
                word.Append(c);
                inWord = true;
            }
        }
        EndWord();
        return segments.Where(s => s.Count > 0).ToList();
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
/// <param name="Age">How long it has run; zero when unknown.</param>
/// <param name="CpuPercent">Share of one core it uses, or a negative number when unknown.</param>
public sealed record GateProcess(int Pid, int ParentPid, string CommandLine, TimeSpan Age = default, double CpuPercent = -1)
{
    public static readonly TimeSpan IdleAge = TimeSpan.FromMinutes(10);

    /// <summary>Running for a while and barely using the processor, such as a browser a script forgot to close.</summary>
    public bool IsIdle => CpuPercent is >= 0 and < 1 && Age >= IdleAge;
}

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
/// <param name="Idle">Left running but doing nothing, so it is not counted.</param>
public sealed record HeavyJob(int Pid, string Name, bool Idle = false);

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

        var running = ungated.Where(j => !j.Idle).ToList();
        var busy = gatedJobs + running.Count;
        if (busy >= limits.Jobs)
        {
            var names = running.Select(j => j.Name).ToList();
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

        // A match is idle only when everything under it is idle too: the shell that
        // started a test run sits still while its workers do the work.
        var children = processes.GroupBy(p => p.ParentPid).ToDictionary(g => g.Key, g => g.ToList());
        bool TreeIdle(GateProcess process)
        {
            var seen = new HashSet<int>();
            var stack = new Stack<GateProcess>([process]);
            while (stack.TryPop(out var next))
            {
                if (!seen.Add(next.Pid)) continue;
                if (!next.IsIdle) return false;
                foreach (var child in children.GetValueOrDefault(next.Pid) ?? []) stack.Push(child);
            }
            return true;
        }

        // An idle match is listed but never swallows a busy one below it.
        var busy = new Dictionary<int, string>();
        var idle = new Dictionary<int, string>();
        foreach (var process in processes)
        {
            if (own.Contains(process.Pid)) continue;
            if (heavy.Match(process.CommandLine) is not { } pattern) continue;
            (TreeIdle(process) ? idle : busy)[process.Pid] = pattern;
        }

        bool PartOfAnother(int pid, IReadOnlyDictionary<int, string> others)
        {
            var seen = new HashSet<int> { pid };
            for (var parent = parents.GetValueOrDefault(pid); parent > 1 && seen.Add(parent); parent = parents.GetValueOrDefault(parent))
            {
                if (gatedPids.Contains(parent) || others.ContainsKey(parent)) return true;
            }
            return false;
        }

        var jobs = new List<HeavyJob>();
        foreach (var (pid, pattern) in busy.OrderBy(m => m.Key))
        {
            if (!PartOfAnother(pid, busy) && !gatedPids.Contains(pid)) jobs.Add(new HeavyJob(pid, pattern));
        }
        var all = busy.Concat(idle).ToDictionary(p => p.Key, p => p.Value);
        foreach (var (pid, pattern) in idle.OrderBy(m => m.Key))
        {
            if (!PartOfAnother(pid, all) && !gatedPids.Contains(pid)) jobs.Add(new HeavyJob(pid, pattern, Idle: true));
        }
        return jobs;
    }
}
