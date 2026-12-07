namespace Ballast.Core;

public sealed record AdvisorInput
{
    public required MemorySample Memory { get; init; }
    public DiskSample? Disk { get; init; }
    public IReadOnlyList<AppGroup> Groups { get; init; } = [];
    public GrowthTracker Growth { get; init; } = new();
    public IReadOnlyDictionary<string, DateTime> LastActive { get; init; } = new Dictionary<string, DateTime>();
    public ulong? ReclaimableStorage { get; init; }
    public DiskForecast? DiskForecast { get; init; }
    /// <summary>Named tools found in the same process list as <see cref="Groups"/>.</summary>
    public ToolReport Tools { get; init; } = ToolReport.Empty;
    /// <summary>Compression and hard-fault rates over the last minute, once there is a minute to read.</summary>
    public ChurnRate? Churn { get; init; }
}

public static class Advisor
{
    private const ulong Gigabyte = 1_073_741_824;
    private const ulong Megabyte = 1_048_576;

    public static IReadOnlyList<Advice> Advise(AdvisorInput input, Settings settings, DateTime now)
    {
        var advice = new List<Advice>();
        advice.AddRange(SystemAdvice(input, settings));
        advice.AddRange(ProcessAdvice(input, settings, now));
        advice.AddRange(ToolAdvice(input, settings));

        return advice
            .OrderByDescending(a => a.Severity)
            .ThenByDescending(a => a.IsSystemWide)
            .ThenByDescending(a => a.ReclaimBytes)
            .ToArray();
    }

    /// <summary>
    /// The pressure level can read normal while Windows spends its time squeezing
    /// and unpacking memory or reading pages back from disk. Only said when the
    /// pressure card is not.
    /// </summary>
    internal static Advice? ChurnAdvice(AdvisorInput input)
    {
        if (input.Memory.Pressure != Pressure.Normal || input.Churn is not { IsThrashing: true } churn) return null;
        var parts = new List<string>();
        if (churn.CompressionCpuShare >= ChurnRate.CompressionLimit)
            parts.Add($"spending {Fmt.Percent(churn.CompressionCpuShare)} of a CPU squeezing and unpacking memory");
        if (churn.HardFaultBytesPerSecond >= ChurnRate.HardFaultLimit)
            parts.Add($"reading {Fmt.Rate(churn.HardFaultBytesPerSecond)} back from disk");
        return new Advice
        {
            Id = "churn",
            Headline = "Your PC is slow from compression, even though pressure looks fine",
            Detail = $"Windows is {string.Join(" and ", parts)}. Apps wait while it does. Quitting the biggest app gives it room.",
            Severity = Severity.Warning,
            IsSystemWide = true,
        };
    }

    private static IEnumerable<Advice> SystemAdvice(AdvisorInput input, Settings settings)
    {
        var memory = input.Memory;
        var pressure = memory.Pressure;

        if (pressure > Pressure.Normal)
        {
            var squeezed = memory.CompressedBytes > 0 ? $"{Fmt.Bytes(memory.CompressedBytes)} squeezed, " : "";
            yield return new Advice
            {
                Id = "pressure",
                Headline = pressure == Pressure.Critical ? "Memory is fully cooked" : "Memory is getting cooked",
                Detail = $"{squeezed}{Fmt.Bytes(memory.AvailableBytes)} left and {Fmt.Percent(memory.CommitFraction)} of commit used. Windows is sweating to keep up.",
                Severity = pressure == Pressure.Critical ? Severity.Critical : Severity.Warning,
                IsSystemWide = true,
            };
        }

        if (ChurnAdvice(input) is { } churn) yield return churn;

        if (input.Disk is { } disk && disk.AvailableBytes <= settings.LowDiskBytes)
        {
            var reclaim = input.ReclaimableStorage;
            yield return new Advice
            {
                Id = "disk",
                Headline = $"Only {Fmt.Bytes(disk.AvailableBytes)} free. Disk is down bad",
                Detail = reclaim is { } r
                    ? $"A scan found {Fmt.Bytes(r)} of caches you can clear."
                    : "Run a storage scan to see what can go.",
                Severity = disk.AvailableBytes <= settings.LowDiskBytes / 2 ? Severity.Critical : Severity.Warning,
                Kind = AdviceKind.OpenStorage,
                ReclaimBytes = reclaim ?? 0,
                IsSystemWide = true,
            };
        }

        var lowDisk = input.Disk is { } d && d.AvailableBytes <= settings.LowDiskBytes;
        if (!lowDisk && input.DiskForecast is { DaysUntilFull: { } days } forecast && days < 14)
        {
            var when = days < 1.5 ? "about a day" : $"about {Math.Round(days):0} days";
            var reclaim = input.ReclaimableStorage;
            yield return new Advice
            {
                Id = "disk-forecast",
                Headline = $"Disk fills up in {when} at this rate",
                Detail = $"You're losing {Fmt.Bytes(forecast.BytesPerDay)} a day. "
                    + (reclaim is { } r ? $"A scan found {Fmt.Bytes(r)} you can clear." : "A storage scan shows what can go."),
                Severity = days < 3 ? Severity.Warning : Severity.Info,
                Kind = AdviceKind.OpenStorage,
                ReclaimBytes = reclaim ?? 0,
                IsSystemWide = true,
            };
        }
    }

    private static IEnumerable<Advice> ProcessAdvice(AdvisorInput input, Settings settings, DateTime now)
    {
        var pressure = input.Memory.Pressure;
        var candidates = new List<(AppGroup Group, double Score, List<string> Clauses, bool IsLeak, bool LivesInside)>();

        foreach (var group in input.Groups)
        {
            if (Grouping.IsEssential(group)) continue;
            if (settings.IsIgnored(group.Name)) continue;
            if (group.MemoryBytes <= 512 * Megabyte) continue;
            // The duplicates card already covers it, and quits only the extra copies.
            if (input.Tools.Duplicates.Any(d => d.Label == group.Name && d.ExtraBytes >= DuplicateFloor)) continue;

            var growth = input.Growth.GrowthRate(group.Id);
            var isLeak = (growth ?? 0) >= settings.GrowthBytesPerSecond;
            var meetsThreshold = group.MemoryBytes >= settings.PerAppThresholdBytes;
            var pressureRelevant = pressure > Pressure.Normal && group.MemoryBytes >= Gigabyte;
            if (!meetsThreshold && !pressureRelevant && !isLeak) continue;

            if (group.IsFrontmost && pressure != Pressure.Critical) continue;

            var score = (double)group.MemoryBytes / Gigabyte;
            var clauses = new List<string>
            {
                $"{Fmt.Bytes(group.MemoryBytes)} across {Fmt.Plural(group.ProcessCount, "process", "processes")}",
            };

            if (group.IsFrontmost)
            {
                score *= 0.5;
                clauses.Add("you're on it rn, so save your work first");
            }
            else if (input.LastActive.TryGetValue(group.Id, out var last))
            {
                var idle = now - last;
                if (idle.TotalMinutes >= settings.IdleMinutes)
                {
                    score *= 1.6;
                    clauses.Add($"you haven't touched it in {Fmt.Duration(idle)}");
                }
            }
            else if (group.IsRunningApp)
            {
                score *= 1.4;
                clauses.Add("you haven't opened it since Ballast started");
            }

            if (group.IsHidden)
            {
                score *= 1.2;
                clauses.Add("it's sitting minimized");
            }

            if (Grouping.Transient.Contains(group.ProcessName))
            {
                score *= 0.3;
                clauses.Add("it usually wraps up on its own");
            }

            if (isLeak && growth is { } rate)
            {
                score *= 1.5;
                clauses.Add($"it grew {Fmt.Rate(rate)} for the last {Fmt.Duration(input.Growth.ObservedSpan(group.Id))}");
            }

            if (group.IsSystemOwned && !group.IsRunningApp) score *= 0.4;

            if (!group.CanQuit)
            {
                clauses.Add("it runs as a Windows service, so stop it from the Services app if you don't need it");
            }

            var livesInside = Grouping.HoldsLiveState.Contains(group.ProcessName);
            if (livesInside)
            {
                score *= 0.5;
                clauses.Add("it holds live state, so shut it down from inside instead of force quitting");
            }

            candidates.Add((group, score, clauses, isLeak, livesInside));
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .Take(3)
            .Select(c =>
            {
                var canRestart = c.IsLeak && c.Group.IsRunningApp && !c.LivesInside && c.Group.CanQuit;
                return new Advice
                {
                    Id = "quit:" + c.Group.Id,
                    Headline = c.IsLeak ? $"{c.Group.Name} keeps growing, kinda sus" : $"{c.Group.Name} is hogging RAM",
                    Detail = Sentence(c.Clauses) + (c.IsLeak ? ". Restart it and you get that memory back." : ".")
                        + (c.IsLeak && ToolKind.RuleFor(c.Group.Name)?.Tip is { } tip ? " " + tip : ""),
                    Severity = c.IsLeak || pressure > Pressure.Normal ? Severity.Warning : Severity.Info,
                    Kind = !c.Group.CanQuit ? AdviceKind.None : canRestart ? AdviceKind.Restart : AdviceKind.Quit,
                    QuitName = c.Group.Name,
                    QuitProcesses = c.Group.Processes,
                    RestartPath = canRestart ? c.Group.ExecutablePath : null,
                    ReclaimBytes = c.Group.MemoryBytes,
                    HoldsLiveState = c.LivesInside,
                };
            })
            .ToArray();
    }

    /// <summary>Below these a duplicate or orphan is not worth a card.</summary>
    internal const ulong DuplicateFloor = 100 * Megabyte;
    internal const ulong OrphanFloor = 50 * Megabyte;

    private static IEnumerable<Advice> ToolAdvice(AdvisorInput input, Settings settings)
    {
        var severity = input.Memory.Pressure > Pressure.Normal ? Severity.Warning : Severity.Info;

        foreach (var set in input.Tools.Duplicates)
        {
            if (set.ExtraBytes < DuplicateFloor || settings.IsIgnored(set.Label)) continue;
            var extra = set.Extra;
            var total = set.Copies.Aggregate(0UL, (sum, c) => sum + c.MemoryBytes);
            yield return new Advice
            {
                Id = "duplicates:" + set.Label,
                Headline = $"{set.Copies.Count} copies of {set.Label} are running",
                Detail = $"{Fmt.Bytes(total)} across {Fmt.Plural(set.Copies.Count, "copy", "copies")}, because each session started its own. "
                    + $"Keep the newest and quit the rest to get {Fmt.Bytes(set.ExtraBytes)} back. "
                    + "A session that used one of them starts it again when it needs it.",
                Severity = severity,
                Kind = AdviceKind.Quit,
                QuitName = $"{extra.Count} extra {set.Label} {(extra.Count == 1 ? "copy" : "copies")}",
                QuitProcesses = extra.SelectMany(c => c.Processes).ToArray(),
                ReclaimBytes = set.ExtraBytes,
            };
        }

        foreach (var orphan in input.Tools.Orphans)
        {
            if (orphan.MemoryBytes < OrphanFloor || settings.IsIgnored(orphan.Label)) continue;
            var purpose = orphan.Kind == ToolKind.Agent
                ? "Nothing can type to it any more. Quit it unless you left it working on purpose."
                : "Nothing is left to use it, so quitting it loses nothing.";
            yield return new Advice
            {
                Id = $"orphan:{orphan.Label}:{orphan.Root.Pid}",
                Headline = $"{orphan.Label} kept running after its app closed",
                Detail = $"It holds {Fmt.Bytes(orphan.MemoryBytes)}. {purpose}",
                Severity = severity,
                Kind = AdviceKind.Quit,
                QuitName = orphan.Label,
                QuitProcesses = orphan.Processes,
                ReclaimBytes = orphan.MemoryBytes,
            };
        }
    }

    private static string Sentence(IReadOnlyList<string> clauses) =>
        clauses.Count <= 1
            ? clauses.FirstOrDefault() ?? ""
            : string.Join(", ", clauses.Take(clauses.Count - 1)) + " and " + clauses[^1];
}
