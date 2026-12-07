using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Ballast.Core;

namespace Ballast.Cli;

/// <summary>The arithmetic behind the Windows probe, free of Windows calls so it is tested anywhere.</summary>
public static class WindowsGateMath
{
    /// <param name="idle">Idle time over the interval.</param>
    /// <param name="total">Kernel plus user time over the interval; kernel time includes idle.</param>
    public static double LoadFrom(long idle, long total, int cpus) =>
        total <= 0 ? 0 : Math.Clamp(1 - (double)idle / total, 0, 1) * cpus;

    /// <summary>Share of one CPU a process has used over its life, as ps reports it.</summary>
    public static double CpuPercent(long kernel100ns, long user100ns, TimeSpan age) =>
        age.TotalSeconds <= 0 ? -1 : (kernel100ns + user100ns) / 1e7 / age.TotalSeconds * 100;
}

/// <summary>
/// The Windows side of ballast gate. Windows keeps no load average, so load is
/// the share of the processor in use times the CPU count, sampled over a
/// quarter of a second: 100% busy on 8 CPUs reads as 8, as a full queue would.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGateProbe : IGateProbe
{
    private const uint SnapProcess = 0x2;
    private const uint QueryLimited = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, nint buffer, int length, out int returnLength);

    public GateReading Read()
    {
        var memory = WindowsMachineProbe.Memory();
        var free = memory is { Total: > 0 } m ? m.Available * 100.0 / m.Total : 100;
        return new GateReading(Load(), free, Processes());
    }

    public MachineProfile Machine() => WindowsMachineProbe.Read();

    /// <summary>Busy share times the CPU count, from two GetSystemTimes readings.</summary>
    private static double Load()
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return 0;
        Thread.Sleep(250);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return 0;
        return WindowsGateMath.LoadFrom(idle2 - idle1, kernel2 - kernel1 + user2 - user1, Environment.ProcessorCount);
    }


    private static List<GateProcess> Processes()
    {
        var list = new List<GateProcess>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1) return list;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!Process32FirstW(snapshot, ref entry)) return list;
            var now = DateTime.UtcNow;
            do
            {
                list.Add(Describe(entry.ProcessId, entry.ParentProcessId, entry.ExeFile, now));
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return list;
    }

    private static GateProcess Describe(uint pid, uint parent, string exe, DateTime now)
    {
        var handle = pid <= 4 ? 0 : OpenProcess(QueryLimited, false, pid);
        if (handle == 0) return new GateProcess((int)pid, (int)parent, exe);
        try
        {
            var line = CommandLine(handle) ?? exe;
            if (!GetProcessTimes(handle, out var creation, out _, out var kernel, out var user) || creation <= 0)
                return new GateProcess((int)pid, (int)parent, line);
            var age = now - DateTime.FromFileTimeUtc(creation);
            return new GateProcess((int)pid, (int)parent, line, age, WindowsGateMath.CpuPercent(kernel, user, age));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>The command line from ProcessCommandLineInformation, which only needs limited query rights.</summary>
    private static string? CommandLine(nint handle)
    {
        NtQueryInformationProcess(handle, ProcessCommandLineInformation, 0, 0, out var needed);
        if (needed <= 0 || needed > 1 << 20) return null;
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, needed, out _) != 0) return null;
            // The result starts with a UNICODE_STRING pointing into the same buffer.
            var length = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return length == 0 || text == 0 ? null : Marshal.PtrToStringUni(text, length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
