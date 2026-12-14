using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Ballast.Core;

namespace Ballast.Cli;

/// <summary>Reads what the gate needs to know about this machine.</summary>
public interface IGateProbe
{
    GateReading Read();
    MachineProfile Machine();
}

public sealed class LinuxGateProbe(Procfs proc) : IGateProbe
{
    public GateReading Read()
    {
        var meminfo = proc.MemInfo();
        return new GateReading(
            ParseLoad(File.ReadAllText("/proc/loadavg")),
            FreePercent(meminfo),
            proc.Processes().Select(p => Describe(p, proc.UptimeSeconds())).ToList());
    }

    public MachineProfile Machine() => new Machine().Profile(proc.MemInfo(), 0, wsl: false);

    /// <summary>Kernel clock ticks per second; 100 on every mainstream Linux build.</summary>
    private const double TicksPerSecond = 100;

    /// <summary>Age and average processor share from /proc, for telling a left-over process from a working one.</summary>
    public static GateProcess Describe(LinuxProcess p, double? uptimeSeconds)
    {
        if (uptimeSeconds is not { } uptime) return new GateProcess(p.Pid, p.ParentPid, p.CommandLine);
        var age = Math.Max(uptime - p.StartTicks / TicksPerSecond, 0);
        var cpu = age > 0 ? p.CpuTicks / TicksPerSecond / age * 100 : -1;
        return new GateProcess(p.Pid, p.ParentPid, p.CommandLine, TimeSpan.FromSeconds(age), cpu);
    }

    public static double ParseLoad(string text) =>
        double.TryParse(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), CultureInfo.InvariantCulture, out var load)
            ? load
            : 0;

    public static double FreePercent(IReadOnlyDictionary<string, ulong> meminfo)
    {
        var total = meminfo.GetValueOrDefault("MemTotal");
        return total == 0 ? 100 : meminfo.GetValueOrDefault("MemAvailable") * 100.0 / total;
    }
}

/// <summary>
/// The Mac side, for the copy of this tool bundled in Ballast.app. Free
/// memory is the kernel's own figure, the one memory_pressure prints.
/// </summary>
public sealed partial class MacGateProbe : IGateProbe
{
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    [LibraryImport(LibSystem, EntryPoint = "getloadavg")]
    private static unsafe partial int GetLoadAverage(double* loads, int count);

    [LibraryImport(LibSystem, EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int SysctlByName(string name, void* value, nint* length, void* newValue, nint newLength);

    public GateReading Read()
    {
        double load;
        unsafe
        {
            var loads = stackalloc double[3];
            load = GetLoadAverage(loads, 3) > 0 ? loads[0] : 0;
        }
        var free = Sysctl("kern.memorystatus_level") is { } level and > 0 ? level : 100;
        var ps = Run("/bin/ps", "-axww", "-o", "pid=,ppid=,etime=,pcpu=,args=") ?? "";
        return new GateReading(load, free, ParsePs(ps));
    }

    public MachineProfile Machine()
    {
        const double Gigabyte = 1_073_741_824;
        var performance = Sysctl("hw.perflevel0.physicalcpu") ?? Sysctl("hw.physicalcpu") ?? Environment.ProcessorCount;
        var efficiency = Sysctl("hw.perflevel1.physicalcpu") ?? 0;
        return new MachineProfile(
            RamGB: (Sysctl("hw.memsize") ?? 0) / Gigabyte,
            ReservedGB: WiredBytes(Run("/usr/bin/vm_stat") ?? "") / Gigabyte,
            PerformanceCores: (int)performance,
            EfficiencyCores: (int)efficiency,
            DiskGB: 0,
            OnBattery: false,
            IsArm: RuntimeInformation.OSArchitecture == Architecture.Arm64,
            Model: "Mac");
    }

    /// <summary>Parses <c>ps -axww -o pid=,ppid=,etime=,pcpu=,args=</c>.</summary>
    public static IReadOnlyList<GateProcess> ParsePs(string text)
    {
        var processes = new List<GateProcess>();
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Trim().Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4) continue;
            if (!int.TryParse(fields[0], CultureInfo.InvariantCulture, out var pid)) continue;
            if (!int.TryParse(fields[1], CultureInfo.InvariantCulture, out var parent)) continue;
            var age = ParseElapsed(fields[2]);
            var cpu = double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var share) ? share : -1;
            processes.Add(new GateProcess(pid, parent, fields.Length > 4 ? fields[4] : "", age ?? TimeSpan.Zero, age is null ? -1 : cpu));
        }
        return processes;
    }

    /// <summary>Parses ps's elapsed time: [[dd-]hh:]mm:ss.</summary>
    public static TimeSpan? ParseElapsed(string text)
    {
        var days = 0;
        var dash = text.IndexOf('-');
        if (dash > 0)
        {
            if (!int.TryParse(text[..dash], CultureInfo.InvariantCulture, out days)) return null;
            text = text[(dash + 1)..];
        }
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3) return null;
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        var (hours, minutes, seconds) = parts.Length == 3 ? (numbers[0], numbers[1], numbers[2]) : (0, numbers[0], numbers[1]);
        return new TimeSpan(days, hours, minutes, seconds);
    }

    /// <summary>Wired memory from vm_stat: what apps can never use.</summary>
    public static double WiredBytes(string vmStat)
    {
        double page = 4096;
        double wired = 0;
        foreach (var line in vmStat.Split('\n'))
        {
            if (line.Contains("page size of", StringComparison.Ordinal))
            {
                var digits = new string(line.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit).ToArray());
                if (double.TryParse(digits, CultureInfo.InvariantCulture, out var size)) page = size;
            }
            else if (line.StartsWith("Pages wired down:", StringComparison.Ordinal)
                && double.TryParse(line["Pages wired down:".Length..].Trim().TrimEnd('.'), CultureInfo.InvariantCulture, out var pages))
            {
                wired = pages;
            }
        }
        return wired * page;
    }

    private static unsafe long? Sysctl(string name)
    {
        long value = 0;
        nint length = sizeof(long);
        if (SysctlByName(name, &value, &length, null, 0) != 0) return null;
        return length == sizeof(int) ? (int)value : value;
    }

    private static string? Run(string file, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            return output;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// Holds heavy jobs back until the machine has room, so parallel agents and
/// terminals stop piling type checks, test runs and builds on top of each other.
/// </summary>
public sealed class Gate(IGateProbe probe, GateStore store, GateLimits limits, TextWriter log)
{
    /// <summary>Set for the job's own process tree, so a gated job that runs another passes straight through.</summary>
    public const string HeldVariable = "BALLAST_GATE_HELD";

    /// <summary>How long the hook keeps a slot for a job it let through, until the job shows up as running.</summary>
    public static readonly TimeSpan LeaseLength = TimeSpan.FromSeconds(60);

    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    /// <summary>Why the last check held the job back.</summary>
    public string LastReasons { get; private set; } = "";

    public GateVerdict Check()
    {
        var reading = probe.Read();
        var holders = store.Holders();
        var gatedPids = holders.Select(h => h.Pid).Where(p => p > 0).ToHashSet();
        var leases = LiveLeases(reading, gatedPids);
        return GatePolicy.Decide(reading, limits, holders.Count + leases.Count, gatedPids, Environment.ProcessId);
    }

    /// <summary>
    /// Leases whose job hasn't shown up yet. A lease whose job is now running is
    /// ended, so the job counts once, as itself, and drops off when it finishes.
    /// </summary>
    private IReadOnlyList<GateStore.Lease> LiveLeases(GateReading reading, IReadOnlySet<int> gatedPids)
    {
        var leases = store.Leases(Clock());
        if (leases.Count == 0) return leases;
        var running = GatePolicy.Ungated(reading.Processes, gatedPids, Environment.ProcessId, HeavyCommands.Default)
            .Where(j => !j.Idle).Select(j => j.Name).ToList();
        var ended = false;
        foreach (var lease in leases)
        {
            if (running.Remove(lease.Name)) ended |= store.EndLease(lease.Name);
        }
        return ended ? store.Leases(Clock()) : leases;
    }

    /// <summary>Runs <paramref name="command"/> once there is room, and returns its exit code.</summary>
    public async Task<int> RunAsync(IReadOnlyList<string> command, TimeSpan? timeout, CancellationToken token = default)
    {
        if (command.Count == 0)
        {
            log.WriteLine("ballast gate: nothing to run. Usage: ballast gate -- <command>");
            return 2;
        }
        if (Environment.GetEnvironmentVariable(HeldVariable) == "1") return await RunChildAsync(command, null);

        var name = HeavyCommands.Default.Match(string.Join(' ', command))
            ?? ProcessNamer.Name(command[0], command)
            ?? Path.GetFileName(command[0]);
        using var slot = await WaitAsync(() => store.TryClaim(limits.Jobs, Environment.ProcessId, name), timeout, token);
        if (slot is null)
        {
            log.WriteLine($"ballast gate: gave up waiting after {Describe(timeout ?? TimeSpan.Zero)}; nothing was run.");
            return 75;
        }
        return await RunChildAsync(command, slot);
    }

    /// <summary>
    /// The Claude Code PreToolUse hook. A heavy Bash command waits here until
    /// there is room, then runs unchanged, so permission rules still apply to
    /// the command as written. If it waits too long, Claude is told why.
    /// </summary>
    public async Task<int> HookAsync(TextReader input, TextWriter output, TimeSpan maxWait, CancellationToken token = default)
    {
        string? command;
        try
        {
            using var document = JsonDocument.Parse(await input.ReadToEndAsync(token));
            var root = document.RootElement;
            if (root.TryGetProperty("tool_name", out var tool) && tool.GetString() != "Bash") return 0;
            command = root.GetProperty("tool_input").GetProperty("command").GetString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return 0;
        }
        if (command is null || HeavyCommands.Default.MatchShell(command) is not { } name) return 0;

        var reserved = await WaitAsync(() =>
        {
            store.AddLease(name, LeaseLength, Clock());
            return name;
        }, maxWait, token);
        if (reserved is not null) return 0;

        var reply = new HookReply(new HookDecision(
            "PreToolUse",
            "deny",
            $"Ballast held this heavy job ({name}) for {Describe(maxWait)} because {LastReasons}. "
                + "Wait for the running jobs to finish, then run it again. `ballast gate status` shows what is running."));
        await output.WriteAsync(JsonSerializer.Serialize(reply, CliJson.Default.HookReply));
        return 0;
    }

    /// <summary>Everything the gate knows, as the machine-state table.</summary>
    public string Status(string modeLabel)
    {
        var reading = probe.Read();
        var holders = store.Holders();
        var waiting = store.Waiting();
        var gatedPids = holders.Select(h => h.Pid).Where(p => p > 0).ToHashSet();
        var leases = LiveLeases(reading, gatedPids);
        var verdict = GatePolicy.Decide(reading, limits, holders.Count + leases.Count, gatedPids, Environment.ProcessId);

        string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        text.AppendLine($"{Screen.Bold("Limits")}   {limits.Jobs} heavy {(limits.Jobs == 1 ? "job" : "jobs")} at once · load {N(limits.Load)} · "
            + $"{N(limits.MemoryFreePercent)}% memory free  {Screen.Dim($"({modeLabel})")}");
        text.AppendLine($"{Screen.Bold("Now")}      load {N(reading.Load1)} · {N(Math.Round(reading.MemoryFreePercent))}% memory free");
        text.AppendLine();
        text.AppendLine(Screen.Dim($"{"JOB",-28} {"PID",8} {"RUNNING",9}  HOW"));
        foreach (var holder in holders)
        {
            text.AppendLine($"{Screen.Clip(Screen.Printable(holder.Name), 28)} {holder.Pid,8} {Describe(Clock() - holder.StartedUtc),9}  gated");
        }
        foreach (var lease in leases)
        {
            text.AppendLine($"{Screen.Clip(Screen.Printable(lease.Name), 28)} {"",8} {"starting",9}  let through by the Claude Code hook, not seen running yet");
        }
        foreach (var job in verdict.Ungated.Where(j => j.Idle))
        {
            text.AppendLine(Screen.Dim($"{Screen.Clip(job.Name, 28)} {job.Pid,8} {"",9}  idle for 10m+, not counted"));
        }
        foreach (var job in verdict.Ungated.Where(j => !j.Idle))
        {
            text.AppendLine($"{Screen.Clip(job.Name, 28)} {job.Pid,8} {"",9}  outside the gate");
        }
        if (holders.Count + leases.Count + verdict.Ungated.Count == 0) text.AppendLine(Screen.Dim("no heavy jobs running"));
        text.AppendLine();
        if (waiting.Count > 0) text.AppendLine($"{waiting.Count} waiting");
        text.AppendLine(verdict.CanRun
            ? "A heavy job would start now."
            : "A heavy job would wait: " + string.Join("; ", verdict.Reasons) + ".");
        return text.ToString();
    }

    private async Task<T?> WaitAsync<T>(Func<T?> claim, TimeSpan? timeout, CancellationToken token) where T : class
    {
        using var ticket = store.Enqueue(Environment.ProcessId, Clock());
        var deadline = timeout is { } limit ? Clock() + limit : (DateTime?)null;
        var announced = "";
        while (true)
        {
            using (store.Lock())
            {
                var queue = store.Waiting();
                var ahead = queue.ToList().FindIndex(f => Path.GetFileName(f) == Path.GetFileName(ticket.File));
                if (ahead <= 0)
                {
                    var verdict = Check();
                    if (verdict.CanRun && claim() is { } claimed) return claimed;
                    LastReasons = verdict.CanRun ? "every slot is taken" : string.Join("; ", verdict.Reasons);
                }
                else
                {
                    LastReasons = ahead == 1 ? "1 job is ahead in the queue" : $"{ahead} jobs are ahead in the queue";
                }
            }
            if (LastReasons != announced)
            {
                log.WriteLine($"ballast gate: waiting, {LastReasons}");
                announced = LastReasons;
            }
            var pause = Poll;
            if (deadline is { } end)
            {
                var left = end - Clock();
                if (left <= TimeSpan.Zero) return null;
                if (left < pause) pause = left;
            }
            await Task.Delay(pause, token);
        }
    }

    private async Task<int> RunChildAsync(IReadOnlyList<string> command, GateStore.Slot? slot)
    {
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (var arg in command.Skip(1)) start.ArgumentList.Add(arg);
        start.Environment[HeldVariable] = "1";

        Process? child;
        try
        {
            child = Process.Start(start);
        }
        catch (Win32Exception)
        {
            log.WriteLine($"ballast gate: cannot run {Screen.Printable(command[0])}");
            return 127;
        }
        if (child is null) return 127;
        using (child)
        {
            slot?.Started(child.Id);
            // Ctrl+C already reaches the job from the terminal; the gate waits for it to stop.
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                Signals.Terminate(child.Id);
            });
            await child.WaitForExitAsync();
            return child.ExitCode;
        }
    }

    public static string Describe(TimeSpan span) => span.TotalSeconds switch
    {
        < 60 => $"{Math.Max(0, (int)span.TotalSeconds)}s",
        < 3600 => $"{(int)span.TotalMinutes}m",
        _ => $"{(int)span.TotalHours}h {span.Minutes}m",
    };

    /// <summary>Reads 90, 90s, 30m or 2h.</summary>
    public static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var unit = char.IsAsciiLetter(text[^1]) ? char.ToLowerInvariant(text[^1]) : 's';
        var number = char.IsAsciiLetter(text[^1]) ? text[..^1] : text;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0) return null;
        return unit switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            _ => null,
        };
    }
}

/// <summary>Passes SIGTERM on to the job, on Linux and macOS.</summary>
internal static partial class Signals
{
    [LibraryImport("libc.so.6", EntryPoint = "kill")]
    private static partial int KillLinux(int pid, int signal);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "kill")]
    private static partial int KillMac(int pid, int signal);

    public static void Terminate(int pid)
    {
        const int SigTerm = 15;
        if (OperatingSystem.IsLinux()) KillLinux(pid, SigTerm);
        else if (OperatingSystem.IsMacOS()) KillMac(pid, SigTerm);
    }
}

/// <summary>Parses <c>ballast gate …</c> and runs it.</summary>
public static class GateCommand
{
    public const string Usage = """
        ballast gate: run heavy jobs one at a time, so agents and terminals don't freeze the machine.

          ballast gate [options] -- <command>   wait until there is room, then run the command
          ballast gate status                   what is running, waiting and why
          ballast gate hook                     Claude Code PreToolUse hook (reads the tool call on stdin)
          ballast gate setup                    set the hook up in Claude Code (--dry-run to see how, --undo to take it back)

          --mode M        light, balanced or max; sets the limits below (default: Ballast's setting)
          --jobs N        heavy jobs at once
          --load N        hold jobs while the 1-minute load is above N
          --free N        hold jobs while less than N% of memory is free
          --timeout T     give up after T (90s, 30m, 2h); exits 75 without running anything
          --wait T        for hook: longest to hold a job before telling Claude to retry (default 9m)

        The limits are read on every run from Ballast's settings: the mode's limits for this
        machine, as ballast tune shows them, with any limit you set in the app in place of its
        own. The flags above win over both. ballast gate setup adds this to ~/.claude/settings.json:
          "hooks": { "PreToolUse": [ { "matcher": "Bash",
            "hooks": [ { "type": "command", "command": "ballast gate hook", "timeout": 600 } ] } ] }
        """;

    public static async Task<int> RunAsync(string[] args, IGateProbe probe, TextReader input, TextWriter output, TextWriter error)
    {
        TuningMode? mode = null;
        bool dryRun = false, undo = false;
        int? jobs = null;
        double? load = null, free = null;
        TimeSpan? timeout = null;
        var wait = TimeSpan.FromMinutes(9);
        var i = 0;
        string? subcommand = null;

        int Fail(string message)
        {
            error.WriteLine($"ballast gate: {message}. Run ballast gate --help.");
            return 2;
        }
        string? Value() => i + 1 < args.Length ? args[++i] : null;

        for (; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--") break;
            if (!arg.StartsWith('-'))
            {
                // status and hook take options after them; anything else is the job.
                if (subcommand is null && arg is "status" or "hook" or "setup")
                {
                    subcommand = arg;
                    continue;
                }
                break;
            }
            switch (arg)
            {
                case "--help" or "-h":
                    output.WriteLine(Usage);
                    return 0;
                case "--dry-run" when subcommand == "setup":
                    dryRun = true;
                    break;
                case "--undo" when subcommand == "setup":
                    undo = true;
                    break;
                case "--mode":
                    if (Commands.ParseMode(Value()) is not { } parsed) return Fail("--mode takes light, balanced or max");
                    mode = parsed;
                    break;
                case "--jobs":
                    if (!int.TryParse(Value(), CultureInfo.InvariantCulture, out var n) || n < 1) return Fail("--jobs takes a number from 1");
                    jobs = n;
                    break;
                case "--load":
                    if (!double.TryParse(Value(), CultureInfo.InvariantCulture, out var l) || l <= 0) return Fail("--load takes a positive number");
                    load = l;
                    break;
                case "--free":
                    if (!double.TryParse(Value(), CultureInfo.InvariantCulture, out var f) || f is < 0 or > 100) return Fail("--free takes a percentage");
                    free = f;
                    break;
                case "--timeout":
                    if (ParseTime(Value()) is not { } t) return Fail("--timeout takes a time such as 90s, 30m or 2h");
                    timeout = t;
                    break;
                case "--wait":
                    if (ParseTime(Value()) is not { } w) return Fail("--wait takes a time such as 90s, 30m or 2h");
                    wait = w;
                    break;
                default:
                    return Fail($"unknown option {Screen.Printable(arg)}");
            }
        }

        var rest = args.Skip(i < args.Length && args[i] == "--" ? i + 1 : i).ToArray();
        if (subcommand == "setup")
        {
            return rest.Length == 0 ? Setup(ClaudeCodeSetup.Default(), dryRun, undo, output, error) : Fail("setup takes no command");
        }

        // Ballast's settings, read fresh each run, so a change in the app applies to the next job.
        var settings = GateSettings.Read(GateSettings.DefaultFile());
        if (mode is { } picked) settings = settings with { Mode = picked };
        var fromSettings = settings.Resolve(probe.Machine());
        var limits = new GateLimits(jobs ?? fromSettings.Jobs, load ?? fromSettings.Load, free ?? fromSettings.MemoryFreePercent);
        var gate = new Gate(probe, new GateStore(GateStore.DefaultFolder()), limits, error);

        switch (subcommand)
        {
            case "status" when rest.Length == 0:
                output.Write(gate.Status(jobs is null && load is null && free is null ? settings.Label : "set by hand"));
                output.WriteLine($"{Screen.Bold("Claude")}   {(ClaudeCodeSetup.Default().IsSetUp ? "the hook is set up" : "no hook set up; ballast gate setup adds it")}");
                return 0;
            case "hook" when rest.Length == 0:
                return await gate.HookAsync(input, output, wait);
            case null:
                return await gate.RunAsync(rest, timeout);
            default:
                return Fail($"{subcommand} takes no command");
        }
    }

    private static TimeSpan? ParseTime(string? text) => Gate.ParseDuration(text);

    /// <summary>ballast gate setup: shows, makes or takes back the Claude Code setup.</summary>
    internal static int Setup(ClaudeCodeSetup setup, bool dryRun, bool undo, TextWriter output, TextWriter error)
    {
        if (undo)
        {
            output.WriteLine(setup.Undo() ? "Took the Claude Code setup back." : "Nothing to undo: ballast gate setup hasn't been run here.");
            return 0;
        }
        var executable = Environment.ProcessPath ?? "ballast";
        try
        {
            var plan = dryRun ? setup.Preview(executable) : setup.Apply(executable);
            if (dryRun)
            {
                if (plan.Done) output.WriteLine("Already set up: Claude Code's Bash commands go through the gate.");
                else foreach (var step in plan.Steps) output.WriteLine(step);
                return 0;
            }
            output.WriteLine($"Set up. Claude Code's Bash commands now go through \"{plan.Command}\", which reads its limits from Ballast's settings each time.");
            return 0;
        }
        catch (FormatException ex)
        {
            error.WriteLine($"ballast gate setup: {ex.Message}, so nothing was changed.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"ballast gate setup: {ex.Message}");
            return 1;
        }
    }
}
