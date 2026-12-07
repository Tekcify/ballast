using System.Globalization;
using Ballast.Core;

namespace Ballast.Cli;

public sealed record LinuxMemory(MemorySample Sample, ulong SwapTotalBytes, ulong SwapUsedBytes, double StallPercent);

public sealed record LinuxProcess
{
    public required int Pid { get; init; }
    public required int ParentPid { get; init; }
    public required string Command { get; init; }
    public string? Executable { get; init; }
    public string? WorkingDirectory { get; init; }
    public string CommandLine { get; init; } = "";
    /// <summary>The command line as the kernel keeps it, one entry per argument.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public uint UserId { get; init; }
    public ulong MemoryBytes { get; init; }
    public ulong StartTicks { get; init; }
    /// <summary>User plus system time, in clock ticks.</summary>
    public ulong CpuTicks { get; init; }
}

public sealed class Procfs(string root = "/proc")
{
    public Dictionary<string, ulong> MemInfo() => ParseMemInfo(File.ReadAllText(Path.Combine(root, "meminfo")));

    public LinuxMemory Memory()
    {
        var info = MemInfo();
        var stall = ParseStall(TryRead(Path.Combine(root, "pressure", "memory")));
        return ToMemory(info, stall);
    }

    public static LinuxMemory ToMemory(IReadOnlyDictionary<string, ulong> info, double stallPercent)
    {
        ulong Get(string name) => info.GetValueOrDefault(name);
        var available = info.ContainsKey("MemAvailable")
            ? Get("MemAvailable")
            : Get("MemFree") + Get("Buffers") + Get("Cached");
        var sample = new MemorySample
        {
            TotalBytes = Get("MemTotal"),
            AvailableBytes = available,
            CachedBytes = Get("Cached") + Get("Buffers") + Get("SReclaimable"),
            KernelBytes = Get("SUnreclaim") + Get("KernelStack") + Get("PageTables"),
            CompressedBytes = Get("Zswap"),
            LowMemorySignaled = stallPercent >= 10,
        };
        var swapTotal = Get("SwapTotal");
        var swapFree = Get("SwapFree");
        return new LinuxMemory(sample, swapTotal, swapTotal > swapFree ? swapTotal - swapFree : 0, stallPercent);
    }

    public static Dictionary<string, ulong> ParseMemInfo(string text)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var fields = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || !ulong.TryParse(fields[0], CultureInfo.InvariantCulture, out var value)) continue;
            result[line[..colon]] = fields.Length > 1 && fields[1] == "kB" ? value * 1024 : value;
        }
        return result;
    }

    public static double ParseStall(string? text)
    {
        var full = text?.Split('\n').FirstOrDefault(l => l.StartsWith("full ", StringComparison.Ordinal));
        var field = full?.Split(' ').FirstOrDefault(f => f.StartsWith("avg10=", StringComparison.Ordinal));
        return field is not null && double.TryParse(field[6..], CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    public static (string Command, int ParentPid, ulong StartTicks)? ParseStat(string text)
    {
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        var rest = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length < 20) return null;
        if (!int.TryParse(rest[1], CultureInfo.InvariantCulture, out var parent)) return null;
        if (!ulong.TryParse(rest[19], CultureInfo.InvariantCulture, out var start)) return null;
        return (text[(open + 1)..close], parent, start);
    }

    /// <summary>User plus system time from a stat line, in clock ticks.</summary>
    public static ulong ParseCpuTicks(string text)
    {
        var close = text.LastIndexOf(')');
        if (close < 0) return 0;
        var rest = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length < 13) return 0;
        return (ulong.TryParse(rest[11], CultureInfo.InvariantCulture, out var user) ? user : 0)
            + (ulong.TryParse(rest[12], CultureInfo.InvariantCulture, out var system) ? system : 0);
    }

    /// <summary>Seconds since boot, or null when /proc/uptime cannot be read.</summary>
    public double? UptimeSeconds()
    {
        var text = TryRead(Path.Combine(root, "uptime"));
        var first = text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public ulong? StartTicks(int pid)
    {
        var stat = TryRead(Path.Combine(root, pid.ToString(CultureInfo.InvariantCulture), "stat"));
        return stat is null ? null : ParseStat(stat)?.StartTicks;
    }

    public IReadOnlyList<LinuxProcess> Processes()
    {
        var result = new List<LinuxProcess>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!int.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out var pid)) continue;
            var stat = TryRead(Path.Combine(directory, "stat"));
            if (stat is null || ParseStat(stat) is not { } parsed) continue;
            var status = TryRead(Path.Combine(directory, "status"));
            if (status is null) continue;
            var fields = ParseStatus(status);
            if (fields.ResidentBytes == 0) continue;
            var rollup = TryRead(Path.Combine(directory, "smaps_rollup"));
            var cmdline = TryRead(Path.Combine(directory, "cmdline")) ?? "";
            var proportional = rollup is null ? 0 : ParseMemInfo(rollup).GetValueOrDefault("Pss");
            result.Add(new LinuxProcess
            {
                Pid = pid,
                ParentPid = parsed.ParentPid,
                Command = parsed.Command,
                StartTicks = parsed.StartTicks,
                CpuTicks = ParseCpuTicks(stat),
                UserId = fields.UserId,
                MemoryBytes = proportional > 0 ? proportional : fields.ResidentBytes,
                Executable = Executable(LinkTarget(Path.Combine(directory, "exe"))),
                WorkingDirectory = LinkTarget(Path.Combine(directory, "cwd")),
                CommandLine = cmdline.Replace('\0', ' ').Trim(),
                Arguments = cmdline.Split('\0', StringSplitOptions.RemoveEmptyEntries),
            });
        }
        return result;
    }

    public static (uint UserId, ulong ResidentBytes) ParseStatus(string text)
    {
        uint user = uint.MaxValue;
        ulong resident = 0;
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            if (fields[0] == "Uid:") uint.TryParse(fields[1], CultureInfo.InvariantCulture, out user);
            else if (fields[0] == "VmRSS:" && ulong.TryParse(fields[1], CultureInfo.InvariantCulture, out var kb)) resident = kb * 1024;
        }
        return (user, resident);
    }

    private static string? Executable(string? target)
    {
        const string Deleted = " (deleted)";
        if (target is null) return null;
        return target.EndsWith(Deleted, StringComparison.Ordinal) ? target[..^Deleted.Length] : target;
    }

    private static string? LinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
