using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Ballast.Core;

/// <summary>
/// Reads the hardware facts tuning works from, on Windows. Shared by the tray
/// app's settings page and the command line tool's gate.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsMachineProbe
{
    private const double Gigabyte = 1_073_741_824;
    private const int RelationProcessorCore = 0;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
        public nuint KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    /// <summary>Total and available physical memory, or null when Windows will not say.</summary>
    public static (ulong Total, ulong Available)? Memory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (status.TotalPhys, status.AvailPhys) : null;
    }

    public static MachineProfile Read()
    {
        var visible = Memory()?.Total ?? 0;
        var installed = GetPhysicallyInstalledSystemMemory(out var kilobytes) ? kilobytes * 1024 : visible;
        if (installed < visible) installed = visible;

        ulong nonpaged = 0;
        if (GetPerformanceInfo(out var perf, (uint)Marshal.SizeOf<PerformanceInformation>()))
        {
            nonpaged = (ulong)perf.KernelNonpaged * (ulong)perf.PageSize;
        }

        var (performance, efficiency) = WindowsMachine.CountCores(EfficiencyClasses());
        return new MachineProfile(
            RamGB: installed / Gigabyte,
            ReservedGB: WindowsMachine.ReservedBytes(installed, visible, nonpaged) / Gigabyte,
            PerformanceCores: performance,
            EfficiencyCores: efficiency,
            DiskGB: DiskBytes() / Gigabyte,
            OnBattery: GetSystemPowerStatus(out var power) && power.ACLineStatus == 0 && power.BatteryFlag != 128,
            IsArm: RuntimeInformation.OSArchitecture is Architecture.Arm64 or Architecture.Arm,
            Model: Model());
    }

    private static ulong DiskBytes()
    {
        try
        {
            var system = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System)) ?? @"C:\";
            return (ulong)new DriveInfo(system).TotalSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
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
                if (Marshal.ReadInt32(buffer, offset) == RelationProcessorCore) classes.Add(Marshal.ReadByte(buffer, offset + 9));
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
