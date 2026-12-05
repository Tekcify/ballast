using Ballast.Core;

namespace Ballast.Platform;

/// <summary>Reads the hardware facts tuning is worked out from. The probe itself lives in Core, shared with the gate.</summary>
internal static class MachineProbe
{
    public static MachineProfile Read() => WindowsMachineProbe.Read();
}
