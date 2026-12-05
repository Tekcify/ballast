using System.Runtime.InteropServices;
using Ballast.Core;
using Microsoft.Win32;

namespace Ballast.Platform;

/// <summary>Reads the hardware facts tuning is worked out from.</summary>
internal static class MachineProbe
{
    private const double Gigabyte = 1_073_741_824;
    private const int RelationProcessorCore = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref int length);

    public static MachineProfile Read()
    {
        var status = new Native.MemoryStatusEx { Length = (uint)Marshal.SizeOf<Native.MemoryStatusEx>() };
        var visible = Native.GlobalMemoryStatusEx(ref status) ? status.TotalPhys : 0;
        var installed = GetPhysicallyInstalledSystemMemory(out var kilobytes) ? kilobytes * 1024 : visible;
        if (installed < visible) installed = visible;

        ulong nonpaged = 0;
        if (Native.GetPerformanceInfo(out var perf, (uint)Marshal.SizeOf<Native.PerformanceInformation>()))
        {
            nonpaged = (ulong)perf.KernelNonpaged * (ulong)perf.PageSize;
        }

        var (performance, efficiency) = WindowsMachine.CountCores(EfficiencyClasses());
        return new MachineProfile(
            RamGB: installed / Gigabyte,
            ReservedGB: WindowsMachine.ReservedBytes(installed, visible, nonpaged) / Gigabyte,
            PerformanceCores: performance,
            EfficiencyCores: efficiency,
            DiskGB: (Probes.Disk()?.TotalBytes ?? 0) / Gigabyte,
            OnBattery: BatteryProbe.Read() is { IsPluggedIn: false },
            IsArm: RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm,
            Model: Model());
    }

    /// <summary>The efficiency class of each physical core.</summary>
    private static List<byte> EfficiencyClasses()
    {
        var classes = new List<byte>();
        var length = 0;
        GetLogicalProcessorInformationEx(RelationProcessorCore, 0, ref length);
        if (length <= 0) return classes;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length)) return classes;
            // Each record: Relationship (4), Size (4), then PROCESSOR_RELATIONSHIP,
            // whose second byte is the efficiency class.
            for (var offset = 0; offset + 10 <= length;)
            {
                var size = Marshal.ReadInt32(buffer, offset + 4);
                if (size <= 0) break;
                if (Marshal.ReadInt32(buffer, offset) == RelationProcessorCore)
                {
                    classes.Add(Marshal.ReadByte(buffer, offset + 9));
                }
                offset += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return classes;
    }

    private static string Model()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            var product = (key?.GetValue("SystemProductName") as string)?.Trim();
            return string.IsNullOrEmpty(product) || product.Contains("To Be Filled", StringComparison.OrdinalIgnoreCase)
                ? Environment.MachineName
                : product;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return Environment.MachineName;
        }
    }
}
