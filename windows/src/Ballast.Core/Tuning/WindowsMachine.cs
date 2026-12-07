namespace Ballast.Core;

/// <summary>
/// The arithmetic behind the Windows machine probe. The probe reads the system;
/// these take plain numbers so they can be checked against real machines.
/// </summary>
public static class WindowsMachine
{
    /// <summary>
    /// Physical performance and efficiency cores from the efficiency class of each
    /// physical core, as GetLogicalProcessorInformationEx reports it. On a hybrid
    /// chip the performance cores have the highest class; when every core has the
    /// same class there are no efficiency cores.
    /// </summary>
    public static (int Performance, int Efficiency) CountCores(IReadOnlyList<byte> efficiencyClasses)
    {
        if (efficiencyClasses.Count == 0) return (Math.Max(Environment.ProcessorCount, 1), 0);
        var top = efficiencyClasses.Max();
        var performance = efficiencyClasses.Count(c => c == top);
        return (performance, efficiencyClasses.Count - performance);
    }

    /// <summary>
    /// Memory apps can never use: what the firmware and graphics keep before
    /// Windows starts (installed minus visible) plus the kernel's nonpaged pool.
    /// </summary>
    public static ulong ReservedBytes(ulong installedBytes, ulong visibleBytes, ulong nonpagedBytes)
    {
        var hidden = installedBytes > visibleBytes ? installedBytes - visibleBytes : 0;
        return hidden + nonpagedBytes;
    }

    /// <summary>The machine card's chip line, such as "x64 · 6 performance + 8 efficiency cores".</summary>
    public static string ChipLine(MachineProfile machine)
    {
        var cores = machine.EfficiencyCores > 0
            ? $"{machine.PerformanceCores} performance + {machine.EfficiencyCores} efficiency cores"
            : $"{machine.PerformanceCores} cores";
        return $"{(machine.IsArm ? "Arm" : "x64")} · {cores}";
    }

    /// <summary>The machine card's memory line.</summary>
    public static string MemoryLine(MachineProfile machine) =>
        $"{Tuner.Number(machine.RamGB)} GB memory, {Tuner.Number(machine.ReservedGB)} GB held by Windows, "
        + $"{Tuner.Number(machine.UsableGB)} GB for apps";

    /// <summary>One line per mode, shown under the mode picker.</summary>
    public static string ModeDetail(TuningMode mode) => mode switch
    {
        TuningMode.Light => "Warns late and stays out of the way.",
        TuningMode.Balanced => "Warns when it matters. The default.",
        _ => "Warns early, so you can act before your PC slows down.",
    };
}
