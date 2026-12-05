using System.Text;
using Ballast.Core;

namespace Ballast.Cli;

public sealed class Commands(Version version)
{
    private readonly Procfs _proc = new();
    private readonly string _home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private string DataFolder => Path.Combine(_home, ".local", "state", "ballast");

    public static bool IsWsl(string kernelRelease) =>
        kernelRelease.Contains("microsoft", StringComparison.OrdinalIgnoreCase)
        || kernelRelease.Contains("WSL", StringComparison.OrdinalIgnoreCase);

    private static bool InWsl
    {
        get
        {
            try
            {
                return IsWsl(File.ReadAllText("/proc/sys/kernel/osrelease"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var command = args.Length == 0 ? "status" : args[0];
        // gate passes everything after it to the job, so it reads its own options.
        if (command == "gate")
        {
            IGateProbe probe = OperatingSystem.IsWindows() ? new WindowsGateProbe()
                : OperatingSystem.IsMacOS() ? new MacGateProbe()
                : new LinuxGateProbe(_proc);
            return await GateCommand.RunAsync(args[1..], probe, Console.In, Console.Out, Console.Error);
        }
        var rest = args.Skip(1).ToArray();
        var flags = rest.Where(a => a.StartsWith('-')).ToHashSet(StringComparer.Ordinal);
        var words = rest.Where(a => !a.StartsWith('-')).ToArray();

        bool Only(params string[] allowed)
        {
            var unknown = flags.FirstOrDefault(f => !allowed.Contains(f));
            if (unknown is null) return true;
            Console.Error.WriteLine($"ballast {command}: unknown option {unknown}. Run ballast help.");
            return false;
        }

        switch (command)
        {
            case "status":
                return Only() ? Status(12) : 2;
            case "watch":
                return Only() ? await WatchAsync() : 2;
            case "quit":
                return Only("--force", "--yes") ? await QuitAsync(words, flags) : 2;
            case "scan":
                return Only("--deep") ? Scan(flags.Contains("--deep")) : 2;
            case "clean":
                return Only("--deep", "--rebuilds", "--trash", "--dry-run", "--yes") ? Clean(flags) : 2;
            case "tune":
                if (!Only("--mode")) return 2;
                return Tune(words.FirstOrDefault() ?? (flags.Contains("--mode") ? null : "balanced"));
            case "update":
                return Only("--check") ? await Updates.RunAsync(version, flags.Contains("--check")) : 2;
            case "version" or "--version" or "-v":
                Console.WriteLine($"Ballast {UpdateFeed.Label(version)}");
                return 0;
            case "help" or "--help" or "-h":
                Help();
                return 0;
            default:
                Console.Error.WriteLine($"ballast: unknown command {Screen.Printable(command)}. Run ballast help.");
                return 2;
        }
    }

    private static void Help() => Console.WriteLine("""
        Ballast for Linux and WSL: see where your memory and storage go, and get it back.

          ballast                    memory, disk and the biggest apps
          ballast watch              the same, refreshing every 3 seconds (Ctrl+C to stop)
          ballast quit <app>         ask an app to quit; add --force to end what ignores it
          ballast scan [--deep]      list caches and build output; deletes nothing
          ballast clean              clear the safe items, after showing them and asking
              --rebuilds             also move idle rebuildable items to the Trash
              --trash                also empty the Trash (final)
              --deep                 include node_modules
              --dry-run              show the list and stop
              --yes                  don't ask
          ballast tune [--mode M]    the limits Ballast fits to this machine (M: light, balanced, max)
          ballast gate -- <command>  run a heavy job once the machine has room (ballast gate --help)
          ballast update [--check]   get the latest version
          ballast version
        """);

    private IReadOnlyList<App> CurrentApps() => Apps.Group(_proc.Processes(), Quitter.CurrentUser(), Environment.ProcessId);

    private int Status(int rows)
    {
        var memory = _proc.Memory();
        var sample = memory.Sample;
        var apps = CurrentApps();
        var wsl = InWsl;

        Console.WriteLine($"{Screen.Bold("Memory")}  {Screen.Tone(sample.Pressure, Screen.Bar(sample.UsedFraction, 28))}  "
            + $"{Fmt.Bytes(sample.UsedBytes)} of {Fmt.Bytes(sample.TotalBytes)} ({Fmt.Percent(sample.UsedFraction)})");
        var swap = memory.SwapTotalBytes > 0 ? $", swap {Fmt.Bytes(memory.SwapUsedBytes)} of {Fmt.Bytes(memory.SwapTotalBytes)}" : ", no swap";
        Console.WriteLine($"        {Screen.Tone(sample.Pressure, sample.Pressure.Label())} · {Fmt.Bytes(sample.AvailableBytes)} available, "
            + $"{Fmt.Bytes(sample.VisibleCachedBytes)} cache{swap}");
        if (Disk() is { } disk)
        {
            Console.WriteLine($"{Screen.Bold("Disk")}    {Screen.Bar((double)disk.UsedBytes / Math.Max(disk.TotalBytes, 1), 28)}  "
                + $"{Fmt.Bytes(disk.AvailableBytes)} free of {Fmt.Bytes(disk.TotalBytes)}");
        }
        Console.WriteLine();
        Console.WriteLine(Screen.Dim($"{"APP",-32} {"MEMORY",9} {"PROCS",6}"));
        foreach (var app in apps.Take(rows))
        {
            Console.WriteLine($"{Screen.Clip(Screen.Printable(app.Name), 32)} {Fmt.Bytes(app.MemoryBytes),9} {app.Processes.Count,6}"
                + (app.CanQuit ? "" : Screen.Dim("  kept")));
        }

        var suggestions = Apps.Suggestions(apps, sample);
        if (suggestions.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine(Screen.Bold("The move"));
            foreach (var app in suggestions)
                Console.WriteLine($"  ballast quit {Screen.Printable(app.Name)}   gets back about {Fmt.Bytes(app.MemoryBytes)}");
        }
        if (wsl)
        {
            Console.WriteLine();
            Console.WriteLine(Screen.Dim("WSL: these numbers are for your Linux environment, not the whole PC."));
            Console.WriteLine(Screen.Dim("To hand its memory back to Windows, run wsl --shutdown in PowerShell."));
        }
        return 0;
    }

    public static TuningMode? ParseMode(string? text) => text?.ToLowerInvariant() switch
    {
        "light" => TuningMode.Light,
        "balanced" => TuningMode.Balanced,
        "max" => TuningMode.Max,
        _ => null,
    };

    /// <summary>
    /// Shows the machine as Ballast reads it and every limit tuning would set.
    /// Read only for now: the commands above still use their built-in limits.
    /// </summary>
    private int Tune(string? modeText)
    {
        if (ParseMode(modeText) is not { } mode)
        {
            Console.Error.WriteLine("ballast tune: --mode takes light, balanced or max.");
            return 2;
        }
        var wsl = InWsl;
        var machine = new Machine().Profile(_proc.MemInfo(), Disk()?.TotalBytes ?? 0, wsl);
        Console.Write(TuneReport(machine, mode, wsl));
        return 0;
    }

    public static string TuneReport(MachineProfile machine, TuningMode mode, bool wsl)
    {
        var text = new StringBuilder();
        var cores = machine.EfficiencyCores > 0
            ? $"{machine.PerformanceCores} performance + {machine.EfficiencyCores} efficiency cores"
            : $"{machine.PerformanceCores} cores";
        string Gb(double value) => value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        text.AppendLine($"{Screen.Bold("Machine")}  {Screen.Printable(machine.Model)} · {(machine.IsArm ? "Arm" : "x86")} · {cores}");
        text.AppendLine($"         {Gb(machine.RamGB)} memory, {Gb(machine.ReservedGB)} held by the kernel, {Gb(machine.UsableGB)} usable · "
            + $"{Gb(machine.DiskGB)} disk{(machine.OnBattery ? " · on battery" : "")}");
        var others = string.Join(" or ", Enum.GetValues<TuningMode>().Where(m => m != mode).Select(m => TuningSpec.ModeKey(m)));
        text.AppendLine($"{Screen.Bold("Mode")}     {TuningSpec.ModeKey(mode)}  {Screen.Dim($"(try ballast tune --mode {others})")}");
        text.AppendLine();
        text.AppendLine(Screen.Dim($"{"SETTING",-32} {"VALUE",-11} WHY"));
        var values = Tuner.Derive(machine, mode);
        foreach (var key in TuningSpec.Default.Settings.Keys)
        {
            var value = values[key];
            text.AppendLine($"{Screen.Clip(value.Label, 32)} {value.Display,-11} {Screen.Dim(value.Why)}");
        }
        text.AppendLine();
        text.AppendLine(Screen.Dim("Preview only: Ballast still uses its built-in limits. This is what it will use once tuning is switched on."));
        if (wsl)
        {
            text.AppendLine(Screen.Dim("WSL: memory is this WSL machine's limit, and disk is the size of the Linux virtual disk,"));
            text.AppendLine(Screen.Dim("not free space on Windows."));
        }
        return text.ToString();
    }

    private DiskSample? Disk()
    {
        try
        {
            var drive = new DriveInfo(_home);
            return new DiskSample((ulong)drive.TotalSize, (ulong)drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<int> WatchAsync()
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        var previous = Pressure.Normal;
        while (!stop.IsCancellationRequested)
        {
            if (!Console.IsOutputRedirected) Console.Write("\u001b[H\u001b[2J");
            Status(Console.IsOutputRedirected ? 12 : Math.Clamp(Console.WindowHeight - 14, 5, 20));
            var now = _proc.Memory().Sample.Pressure;
            if (now > previous && !Console.IsOutputRedirected) Console.Write('\a');
            previous = now;
            try
            {
                await Task.Delay(3000, stop.Token);
            }
            catch (TaskCanceledException)
            {
            }
        }
        Console.WriteLine();
        return 0;
    }

    private async Task<int> QuitAsync(string[] words, HashSet<string> flags)
    {
        if (words.Length != 1)
        {
            Console.Error.WriteLine("Usage: ballast quit <app> [--force] [--yes]");
            return 2;
        }
        var apps = CurrentApps();
        var app = apps.FirstOrDefault(a => a.Name == words[0])
            ?? apps.FirstOrDefault(a => a.Name.Equals(words[0], StringComparison.OrdinalIgnoreCase));
        if (app is null)
        {
            Console.Error.WriteLine($"Nothing called {Screen.Printable(words[0])} is running.");
            return 1;
        }
        if (!app.CanQuit)
        {
            Console.Error.WriteLine($"Ballast leaves {Screen.Printable(app.Name)} alone: it is a system or shell process, "
                + "belongs to another user, or is running this command.");
            return 1;
        }
        var count = Fmt.Plural(app.Processes.Count, "process", "processes");
        if (!Confirm($"Quit {Screen.Printable(app.Name)} ({count}, {Fmt.Bytes(app.MemoryBytes)})? Save your work first.", flags)) return 1;

        var result = await Quitter.QuitAsync(_proc, app.Processes, flags.Contains("--force"), TimeSpan.FromSeconds(6));
        if (result.StillRunning == 0)
        {
            Console.WriteLine(result.Forced > 0 ? $"Ended. {result.Forced} needed forcing." : "Quit.");
            return 0;
        }
        Console.WriteLine($"{Fmt.Plural(result.StillRunning, "process is", "processes are")} still running."
            + (flags.Contains("--force") ? "" : " Add --force to end them."));
        return 1;
    }

    private static bool Confirm(string question, HashSet<string> flags)
    {
        if (flags.Contains("--yes")) return true;
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Not a terminal, so nothing was changed. Add --yes to go ahead.");
            return false;
        }
        Console.Write(question + " [y/N] ");
        var answer = Console.ReadLine()?.Trim();
        if (answer is "y" or "Y" or "yes") return true;
        Console.WriteLine("Left as it is.");
        return false;
    }

    private Storage NewStorage() => new(_home, _proc.Processes,
        () => Guard.ParseMounts(File.ReadAllText("/proc/self/mountinfo")));

    private static void Print(IEnumerable<CleanupItem> items)
    {
        foreach (var item in items)
        {
            var held = item.HeldBy is { } by ? $" (in use by {by})" : "";
            Console.WriteLine($"{Fmt.Bytes(item.SizeBytes),9}  {item.Risk.Label(),-8}  {Screen.Printable(item.Title)}{held}");
            Console.WriteLine(Screen.Dim($"                     {Screen.Printable(item.Path)}"));
        }
    }

    private int Scan(bool deep)
    {
        Console.Error.WriteLine("Scanning your home folder…");
        var items = NewStorage().Scan(deep);
        if (items.Count == 0)
        {
            Console.WriteLine("Nothing to clear, you're good.");
            return 0;
        }
        Print(items);
        var now = DateTime.UtcNow;
        var safe = items.Where(i => i.IsDefaultPick(now)).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        Console.WriteLine();
        Console.WriteLine($"{Fmt.Bytes(safe)} is safe to clear now. Nothing was deleted. Run ballast clean.");
        return 0;
    }

    private int Clean(HashSet<string> flags)
    {
        if (Quitter.CurrentUser() == 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUDO_USER")))
        {
            Console.Error.WriteLine("Run ballast clean as yourself, without sudo.");
            return 1;
        }
        Console.Error.WriteLine("Scanning your home folder…");
        var storage = NewStorage();
        var now = DateTime.UtcNow;
        var trash = _home.TrimEnd('/') + "/" + Targets.Trash;
        var picked = storage.Scan(flags.Contains("--deep"))
            .Where(i => i.Path == trash
                ? flags.Contains("--trash") && i.IsSelectable
                : flags.Contains("--rebuilds") ? i.IsSmartPick(now) : i.IsDefaultPick(now))
            .ToList();
        if (picked.Count == 0)
        {
            Console.WriteLine("Nothing to clear with these options.");
            return 0;
        }
        Print(picked);
        Console.WriteLine();
        var gone = picked.Where(i => !i.UsesRecycleBin || i.Path == trash).ToList();
        var moved = picked.Except(gone).ToList();
        if (gone.Count > 0) Console.WriteLine($"Deleted for good: {Fmt.Bytes(gone.Aggregate(0UL, (s, i) => s + i.SizeBytes))}");
        if (moved.Count > 0)
            Console.WriteLine($"Moved to the Trash: {Fmt.Bytes(moved.Aggregate(0UL, (s, i) => s + i.SizeBytes))} (space returns when you empty it)");
        if (flags.Contains("--dry-run"))
        {
            Console.WriteLine("Dry run, nothing was changed.");
            return 0;
        }
        if (!Confirm("Go ahead?", flags)) return 1;

        var result = storage.Clean(picked, Path.Combine(DataFolder, "cleanup.log"));
        Console.WriteLine($"Freed {Fmt.Bytes(result.FreedBytes)} · {result.Deleted} deleted, {result.Trashed} in the Trash");
        foreach (var line in result.Skipped) Console.WriteLine("Skipped " + Screen.Printable(line));
        return result.Skipped.Count == 0 ? 0 : 1;
    }
}
