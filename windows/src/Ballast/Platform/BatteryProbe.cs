using System.Management;
using System.Runtime.InteropServices;
using Ballast.Core;

namespace Ballast.Platform;

internal static class BatteryProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private static DateTime _detailsAt = DateTime.MinValue;
    private static (int? Full, int? Design, int? Cycles, double? Watts, double? Volts) _details;

    public static BatteryReading? Read()
    {
        if (!GetSystemPowerStatus(out var status)) return null;
        var basic = BatteryReading.FromPowerStatus(status.ACLineStatus, status.BatteryFlag, status.BatteryLifePercent, status.BatteryLifeTime);
        if (basic is null) return null;

        if (DateTime.UtcNow - _detailsAt > TimeSpan.FromMinutes(2))
        {
            _details = ReadDetails();
            _detailsAt = DateTime.UtcNow;
        }
        return basic with
        {
            FullChargeMilliwattHours = _details.Full,
            DesignMilliwattHours = _details.Design,
            CycleCount = _details.Cycles,
            Watts = _details.Watts,
            Volts = _details.Volts,
        };
    }

    private static (int? Full, int? Design, int? Cycles, double? Watts, double? Volts) ReadDetails()
    {
        int? full = null, design = null, cycles = null;
        double? watts = null, volts = null;
        try
        {
            using (var search = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                foreach (ManagementBaseObject item in search.Get())
                    full ??= ToInt(item["FullChargedCapacity"]);
            using (var search = new ManagementObjectSearcher(@"root\WMI", "SELECT DesignedCapacity, CycleCount FROM BatteryStaticData"))
                foreach (ManagementBaseObject item in search.Get())
                {
                    design ??= ToInt(item["DesignedCapacity"]);
                    cycles ??= ToInt(item["CycleCount"]);
                }
            using (var search = new ManagementObjectSearcher(@"root\WMI", "SELECT Voltage, DischargeRate, ChargeRate FROM BatteryStatus"))
                foreach (ManagementBaseObject item in search.Get())
                {
                    if (ToInt(item["Voltage"]) is > 0 and var mv) volts ??= mv / 1000.0;
                    var rate = ToInt(item["DischargeRate"]) is > 0 and var d ? d : ToInt(item["ChargeRate"]);
                    if (rate is > 0 and var r) watts ??= r / 1000.0;
                }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException)
        {
        }
        if (cycles is 0) cycles = null;
        return (full, design, cycles, watts, volts);
    }

    private static int? ToInt(object? value) => value switch
    {
        null => null,
        uint u => (int)Math.Min(u, int.MaxValue),
        int i => i,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        _ => int.TryParse(value.ToString(), out var n) ? n : null,
    };
}
