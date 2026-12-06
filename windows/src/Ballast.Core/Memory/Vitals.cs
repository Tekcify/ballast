using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ballast.Core;

/// <summary>
/// Running totals read on every sample. Windows keeps no load average and no
/// count of bytes unpacked from its compressed store, so these are the nearest
/// signals it does give without admin rights.
/// </summary>
/// <param name="PageReads">Pages read from disk to satisfy hard faults (wraps at 2^32).</param>
/// <param name="CompressionCpu">CPU time of the Memory Compression process, in 100 ns units.</param>
/// <param name="Idle">System idle time, in 100 ns units.</param>
/// <param name="Busy">Kernel plus user time, idle included, in 100 ns units.</param>
public readonly record struct VitalsCounters(
    DateTime At, uint PageReads, ulong PageSize, long CompressionCpu, long Idle, long Busy);

/// <summary>How hard Windows is working to fit everything in memory.</summary>
public sealed record ChurnRate(double CompressionCpuShare, double HardFaultBytesPerSecond)
{
    /// <summary>
    /// A quarter of one CPU spent only on squeezing and unpacking memory, held for a
    /// minute: apps are waiting on their own memory even if pressure reads normal.
    /// </summary>
    public const double CompressionLimit = 0.25;

    /// <summary>
    /// Hard faults read pages back from disk. Windows counts mapped files here as
    /// well as the page file, so the bar sits above the Mac's 5 MB/s of swap reads.
    /// </summary>
    public const double HardFaultLimit = 10 * 1_048_576;

    public bool IsThrashing => CompressionCpuShare >= CompressionLimit || HardFaultBytesPerSecond >= HardFaultLimit;
}

/// <summary>
/// How busy the processor has been over the last minute. Busy share times the CPU
/// count is the figure ballast gate uses on Windows, so the card and the gate agree.
/// </summary>
public sealed record LoadReading(double BusyFraction, int Cores)
{
    /// <summary>Busy nine tenths of the last minute: everything queues behind everything else.</summary>
    public const double OverloadedBusy = 0.9;

    public bool IsOverloaded => BusyFraction >= OverloadedBusy;

    /// <summary>Busy share times the CPU count: 100% on 8 CPUs reads as 8.</summary>
    public double Equivalent => BusyFraction * Math.Max(Cores, 1);

    public string Value => Fmt.Percent(BusyFraction);

    public string Note => $"on {Cores} CPUs";
}

/// <summary>Turns the running totals into rates over the last minute, so one burst does not raise a card.</summary>
public sealed class VitalsTracker
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinimumSpan = TimeSpan.FromSeconds(30);

    private readonly List<VitalsCounters> _samples = [];

    public void Record(VitalsCounters counters)
    {
        // The compression process restarted, or the clock went back: start over.
        if (_samples.Count > 0)
        {
            var last = _samples[^1];
            if (counters.CompressionCpu < last.CompressionCpu || counters.Busy < last.Busy || counters.At <= last.At)
                _samples.Clear();
        }
        _samples.Add(counters);
        _samples.RemoveAll(s => counters.At - s.At > Window);
    }

    /// <summary>Null until at least 30 seconds have been seen.</summary>
    public ChurnRate? Churn
    {
        get
        {
            if (Span() is not { } span) return null;
            var first = _samples[0];
            var last = _samples[^1];
            var pages = unchecked(last.PageReads - first.PageReads);
            var seconds = span.TotalSeconds;
            return new ChurnRate(
                (last.CompressionCpu - first.CompressionCpu) / 1e7 / seconds,
                pages * (double)last.PageSize / seconds);
        }
    }

    /// <summary>Null until at least 30 seconds have been seen.</summary>
    public LoadReading? Load(int cores)
    {
        if (Span() is null) return null;
        var first = _samples[0];
        var last = _samples[^1];
        var total = last.Busy - first.Busy;
        if (total <= 0) return null;
        var busy = Math.Clamp(1 - (double)(last.Idle - first.Idle) / total, 0, 1);
        return new LoadReading(busy, cores);
    }

    private TimeSpan? Span()
    {
        if (_samples.Count < 2) return null;
        var span = _samples[^1].At - _samples[0].At;
        return span >= MinimumSpan ? span : null;
    }
}

/// <summary>
/// What the PC looked like when it got into trouble, so a slowdown can be
/// explained afterwards. Names and figures only: never a command line.
/// </summary>
public sealed record SpikeSnapshot
{
    public sealed record App(string Name, ulong MemoryBytes, double CpuPercent, int Processes);

    public sealed record Tool(string Window, string Name, string Detail, ulong MemoryBytes);

    public DateTime At { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public string Pressure { get; init; } = "";
    public double? BusyPercent { get; init; }
    public int? Cores { get; init; }
    public ulong UsedBytes { get; init; }
    public ulong TotalBytes { get; init; }
    public ulong KernelBytes { get; init; }
    public ulong CompressedBytes { get; init; }
    public ulong CommitBytes { get; init; }
    public ulong CommitLimitBytes { get; init; }
    public double? CompressionCpuPercent { get; init; }
    public double? HardFaultBytesPerSecond { get; init; }
    public IReadOnlyList<App> Apps { get; init; } = [];
    public IReadOnlyList<Tool> Tools { get; init; } = [];
}

/// <summary>Saves a snapshot when pressure, load or churn spike, at most every 15 minutes, keeping the newest 20.</summary>
public sealed class SpikeRecorder
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(15);
    public const int Keep = 20;

    public DateTime? LastSavedAt { get; private set; }

    /// <summary>Why now is worth a snapshot, or nothing.</summary>
    public static IReadOnlyList<string> Reasons(Pressure pressure, LoadReading? load, ChurnRate? churn)
    {
        var reasons = new List<string>();
        if (pressure > Pressure.Normal)
            reasons.Add(pressure == Pressure.Critical ? "memory pressure critical" : "memory pressure warning");
        if (load is { IsOverloaded: true })
            reasons.Add($"processor {load.Value} busy on {load.Cores} CPUs");
        if (churn is { IsThrashing: true })
            reasons.Add($"compression using {Fmt.Percent(churn.CompressionCpuShare)} of a CPU, hard faults reading {Fmt.Rate(churn.HardFaultBytesPerSecond)}");
        return reasons;
    }

    /// <summary>True when a snapshot should be saved now; marks it saved.</summary>
    public bool ShouldSave(IReadOnlyList<string> reasons, DateTime now)
    {
        if (reasons.Count == 0) return false;
        if (LastSavedAt is { } last && now - last < Cooldown) return false;
        LastSavedAt = now;
        return true;
    }

    /// <summary>Writes the snapshot and keeps only the newest twenty. Returns the file, or null when it could not be written.</summary>
    public static string? Save(SpikeSnapshot snapshot, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var name = "spike-" + snapshot.At.ToUniversalTime().ToString("yyyy-MM-dd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + ".json";
            var path = Path.Combine(folder, name);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, SpikeJson.Default.SpikeSnapshot));
            File.Move(temp, path, overwrite: true);

            foreach (var old in Files(folder).OrderBy(f => f, StringComparer.Ordinal).SkipLast(Keep))
                File.Delete(Path.Combine(folder, old));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static int Count(string folder) => Files(folder).Count();

    private static IEnumerable<string> Files(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "spike-*.json").Select(f => Path.GetFileName(f)!);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SpikeSnapshot))]
internal sealed partial class SpikeJson : JsonSerializerContext;
