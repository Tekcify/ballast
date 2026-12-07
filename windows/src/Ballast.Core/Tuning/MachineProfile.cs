namespace Ballast.Core;

/// <summary>
/// How eager Ballast is. Light stays quiet and light on the machine, Max warns
/// and acts early. Safety rules never change with the mode.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<TuningMode>))]
public enum TuningMode
{
    Light,
    Balanced,
    Max,
}

/// <summary>
/// The hardware facts every tuned value is worked out from. Each platform
/// fills this in from its own probes; the arithmetic never reads the system.
/// </summary>
/// <param name="RamGB">Installed memory.</param>
/// <param name="ReservedGB">
/// Memory apps can never use: wired kernel memory, graphics carved out of RAM
/// and the window server. Measured by the platform, learned over time later.
/// </param>
/// <param name="PerformanceCores">
/// Physical performance cores. A processor without efficiency cores reports
/// every physical core here.
/// </param>
/// <param name="EfficiencyCores">Physical efficiency cores, zero when there are none.</param>
/// <param name="DiskGB">Size of the system disk.</param>
/// <param name="OnBattery">Running from a battery right now.</param>
/// <param name="IsArm">Arm processor rather than x86.</param>
/// <param name="Model">Shown on the machine card only.</param>
public sealed record MachineProfile(
    double RamGB,
    double ReservedGB,
    int PerformanceCores,
    int EfficiencyCores,
    double DiskGB,
    bool OnBattery,
    bool IsArm,
    string Model = "")
{
    public double UsableGB => Math.Max(RamGB - ReservedGB, 0);

    /// <summary>An efficiency core counts as half a performance core.</summary>
    public double EffectiveCores => Math.Max(PerformanceCores, 0) + 0.5 * Math.Max(EfficiencyCores, 0);
}
