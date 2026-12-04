using System.Globalization;
using System.Runtime.InteropServices;
using Ballast.Core;

namespace Ballast.Cli;

/// <summary>
/// Reads the hardware facts tuning needs from /proc and /sys. Every parser takes
/// plain text so it can be checked against files captured from real machines;
/// <paramref name="sys"/> points somewhere else in tests.
/// </summary>
public sealed class Machine(string sys = "/sys")
{
    /// <summary>Unreclaimable kernel memory: what apps can never get back.</summary>
    public static ulong ReservedBytes(IReadOnlyDictionary<string, ulong> meminfo) =>
        meminfo.GetValueOrDefault("SUnreclaim") + meminfo.GetValueOrDefault("KernelStack") + meminfo.GetValueOrDefault("PageTables");

    /// <summary>Parses a kernel CPU list such as "0-3,8,10-11".</summary>
    public static IReadOnlySet<int> ParseCpuList(string? text)
    {
        var cpus = new HashSet<int>();
        foreach (var part in (text ?? "").Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split('-');
            if (!int.TryParse(range[0], CultureInfo.InvariantCulture, out var first)) continue;
            var last = range.Length > 1 && int.TryParse(range[1], CultureInfo.InvariantCulture, out var end) ? end : first;
            for (var cpu = first; cpu <= last && cpu - first < 4096; cpu++) cpus.Add(cpu);
        }
        return cpus;
    }

    /// <summary>One logical CPU as the kernel describes it.</summary>
    /// <param name="Capacity">Arm's relative core size; null on x86.</param>
    public sealed record LogicalCpu(int Id, int Package, int Core, int? Capacity);

    /// <summary>
    /// Physical performance and efficiency cores. Threads of one core count once.
    /// Intel hybrid chips list their efficiency cores in /sys/devices/cpu_atom;
    /// Arm big.LITTLE chips give smaller cores a lower cpu_capacity.
    /// </summary>
    public static (int Performance, int Efficiency) CountCores(IReadOnlyList<LogicalCpu> cpus, IReadOnlySet<int> atomCpus)
    {
        var maxCapacity = cpus.Max(c => c.Capacity) ?? 0;
        bool IsEfficiency(LogicalCpu cpu) =>
            atomCpus.Contains(cpu.Id) || (cpu.Capacity is { } capacity && capacity < maxCapacity);

        var performance = new HashSet<(int, int)>();
        var efficiency = new HashSet<(int, int)>();
        foreach (var cpu in cpus) (IsEfficiency(cpu) ? efficiency : performance).Add((cpu.Package, cpu.Core));
        return (performance.Count, efficiency.Count);
    }

    /// <summary>True when any battery reports that it is discharging.</summary>
    public static bool IsDischarging(IEnumerable<(string Type, string Status)> supplies) =>
        supplies.Any(s => s.Type.Trim() == "Battery" && s.Status.Trim() == "Discharging");

    public IReadOnlyList<LogicalCpu> LogicalCpus()
    {
        var root = Path.Combine(sys, "devices", "system", "cpu");
        var online = ParseCpuList(TryRead(Path.Combine(root, "online")));
        var result = new List<LogicalCpu>();
        foreach (var id in online.Order())
        {
            var folder = Path.Combine(root, $"cpu{id}");
            int? Number(string relative) =>
                int.TryParse(TryRead(Path.Combine(folder, relative))?.Trim(), CultureInfo.InvariantCulture, out var n) ? n : null;
            result.Add(new LogicalCpu(
                id,
                Number("topology/physical_package_id") ?? 0,
                Number("topology/core_id") ?? id,
                Number("cpu_capacity")));
        }
        if (result.Count == 0)
        {
            // No topology visible, as in some containers: every logical CPU is a core.
            result.AddRange(Enumerable.Range(0, Environment.ProcessorCount).Select(i => new LogicalCpu(i, 0, i, null)));
        }
        return result;
    }

    public bool OnBattery()
    {
        var root = Path.Combine(sys, "class", "power_supply");
        if (!Directory.Exists(root)) return false;
        return IsDischarging(Directory.EnumerateDirectories(root)
            .Select(d => (TryRead(Path.Combine(d, "type")) ?? "", TryRead(Path.Combine(d, "status")) ?? "")));
    }

    public string Model(bool wsl)
    {
        if (wsl) return "WSL";
        var product = TryRead(Path.Combine(sys, "devices", "virtual", "dmi", "id", "product_name"))?.Trim();
        return string.IsNullOrEmpty(product) ? "Linux" : product;
    }

    public MachineProfile Profile(IReadOnlyDictionary<string, ulong> meminfo, ulong diskBytes, bool wsl)
    {
        const double Gigabyte = 1_073_741_824;
        var (performance, efficiency) = CountCores(
            LogicalCpus(), ParseCpuList(TryRead(Path.Combine(sys, "devices", "cpu_atom", "cpus"))));
        return new MachineProfile(
            RamGB: meminfo.GetValueOrDefault("MemTotal") / Gigabyte,
            ReservedGB: ReservedBytes(meminfo) / Gigabyte,
            PerformanceCores: performance,
            EfficiencyCores: efficiency,
            DiskGB: diskBytes / Gigabyte,
            OnBattery: !wsl && OnBattery(),
            IsArm: RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm,
            Model: Model(wsl));
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
