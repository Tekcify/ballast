using Ballast.Cli;
using Ballast.Core;
using Xunit;

namespace Ballast.Cli.Tests;

public sealed class ProcfsTests
{
    [Fact]
    public void ReadsMemoryFromMeminfo()
    {
        var info = Procfs.ParseMemInfo("MemTotal:       16000 kB\nMemFree: 1000 kB\nMemAvailable:    4000 kB\nSwapTotal: 100 kB\nSwapFree: 40 kB\nCached: 2000 kB\n");
        var memory = Procfs.ToMemory(info, 0);
        Assert.Equal(16000UL * 1024, memory.Sample.TotalBytes);
        Assert.Equal(12000UL * 1024, memory.Sample.UsedBytes);
        Assert.Equal(60UL * 1024, memory.SwapUsedBytes);
        Assert.Equal(Pressure.Normal, memory.Sample.Pressure);
    }

    [Fact]
    public void StallingMemoryIsCritical()
    {
        var info = Procfs.ParseMemInfo("MemTotal: 100 kB\nMemAvailable: 90 kB\n");
        var stall = Procfs.ParseStall("some avg10=30.00 avg60=1.00\nfull avg10=12.50 avg60=1.00\n");
        Assert.Equal(Pressure.Critical, Procfs.ToMemory(info, stall).Sample.Pressure);
    }

    [Fact]
    public void StatSurvivesSpacesAndBracketsInTheName()
    {
        var parsed = Procfs.ParseStat("42 (tmux: ser) ver) S 7 42 42 0 -1 4194304 1 0 0 0 5 6 0 0 20 0 1 0 9999 100 200");
        Assert.NotNull(parsed);
        Assert.Equal("tmux: ser) ver", parsed.Value.Command);
        Assert.Equal(7, parsed.Value.ParentPid);
        Assert.Equal(9999UL, parsed.Value.StartTicks);
    }
}

public sealed class AppsTests
{
    private static LinuxProcess P(int pid, int parent, string name, uint user = 1000, ulong mb = 100) => new()
    {
        Pid = pid, ParentPid = parent, Command = name, Executable = "/usr/bin/" + name, UserId = user, MemoryBytes = mb * 1_048_576,
    };

    [Fact]
    public void NeverOffersItsOwnAncestorsOrOtherUsers()
    {
        var apps = Apps.Group([P(10, 1, "terminal"), P(11, 10, "bash"), P(12, 11, "ballast"), P(20, 1, "chrome"), P(21, 20, "chrome"), P(30, 1, "postgres", 70)], 1000, 12);
        Assert.False(apps.Single(a => a.Name == "terminal").CanQuit);
        Assert.False(apps.Single(a => a.Name == "bash").CanQuit);
        Assert.False(apps.Single(a => a.Name == "postgres").CanQuit);
        var chrome = apps.Single(a => a.Name == "chrome");
        Assert.True(chrome.CanQuit);
        Assert.Equal(200UL * 1_048_576, chrome.MemoryBytes);
    }

    [Fact]
    public void VersionNamedBinariesUseTheCommandName() =>
        Assert.Equal("node", Apps.NameOf(P(1, 0, "node") with { Executable = "/opt/node/22.1.0" }));

    [Fact]
    public void RuntimesAreNamedAndGroupedByWhatTheyRun()
    {
        var mcp = new[] { "npm exec chrome-devtools-mcp@latest --autoConnect" };
        var apps = Apps.Group(
        [
            P(40, 1, "node") with { Arguments = mcp },
            P(41, 1, "node") with { Executable = "/home/sam/.nvm/versions/node/22.1.0", Arguments = mcp },
            P(42, 1, "node") with { Arguments = ["node", "/home/sam/web/node_modules/next/dist/bin/next", "dev"] },
            P(43, 1, "node") with { Arguments = ["node"] },
            P(44, 1, "claude", mb: 250) with { Executable = "/home/sam/.local/share/claude/versions/2.1.325" },
        ], 1000, 99);

        var servers = apps.Single(a => a.Name == "chrome-devtools-mcp");
        Assert.Equal([40, 41], servers.Processes.Select(p => p.Pid));
        Assert.True(servers.CanQuit);
        Assert.Contains(apps, a => a.Name == "Next.js");
        Assert.Contains(apps, a => a.Name == "node");
        Assert.Contains(apps, a => a.Name == "Claude Code");
    }
}

public sealed class GuardTests
{
    private static Guard Make(Func<string, bool>? link = null, params string[] mounts) => new("/home/sam", link ?? (_ => false), mounts);

    [Theory]
    [InlineData("/home/sam/.npm/_cacache")]
    [InlineData("/home/sam/.local/share/pnpm/store")]
    [InlineData("/home/sam/code/site/.next")]
    [InlineData("/home/sam/code/site/node_modules")]
    [InlineData("/home/sam/.local/share/Trash")]
    public void AllowsKnownCaches(string path) => Assert.Null(Make().Rejection(path));

    [Theory]
    [InlineData("")]
    [InlineData("code/site/.next")]
    [InlineData("/")]
    [InlineData("/home/sam")]
    [InlineData("/home/samuel/code/.next")]
    [InlineData("/usr/lib/node_modules")]
    [InlineData("/home/sam/.npm")]
    [InlineData("/home/sam/Downloads")]
    [InlineData("/home/sam/.ollama/models")]
    [InlineData("/home/sam/code")]
    [InlineData("/home/sam/code/../.ssh/.next")]
    [InlineData("/home/sam/code//.next")]
    [InlineData("/home/sam/Documents/site/.next")]
    [InlineData("/home/sam/.config/app/node_modules")]
    [InlineData("/home/sam/code/.git/target")]
    [InlineData("/home/sam/code/.claude/node_modules")]
    [InlineData("/home/sam/node_modules")]
    public void RefusesEverythingElse(string path) => Assert.NotNull(Make().Rejection(path));

    [Fact]
    public void RefusesAPathThroughALink() =>
        Assert.NotNull(Make(p => p == "/home/sam/code").Rejection("/home/sam/code/site/.next"));

    [Theory]
    [InlineData("/home/sam/code/site/.next")]
    [InlineData("/home/sam/code/site/.next/cache")]
    [InlineData("/home/sam/code")]
    public void RefusesMountedDrives(string mount) => Assert.NotNull(Make(null, mount).Rejection("/home/sam/code/site/.next"));

    [Fact]
    public void AHomeThatIsItselfAMountIsFine() =>
        Assert.Null(Make(null, "/", "/home", "/home/sam").Rejection("/home/sam/.npm/_cacache"));

    [Fact]
    public void ReadsMountPoints() =>
        Assert.Equal("/mnt/my drive", Guard.ParseMounts("36 35 0:31 / /mnt/my\\040drive rw - drvfs C rw\n").Single());

    [Fact]
    public void KnowsWsl()
    {
        Assert.True(Commands.IsWsl("5.15.167.4-microsoft-standard-WSL2"));
        Assert.False(Commands.IsWsl("6.8.0-45-generic"));
    }
}

public sealed class StorageTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("ballast-home-").FullName;

    private Storage Make(params LinuxProcess[] running) => new(_home, () => running, () => []);

    private string Fill(string relative)
    {
        var folder = Path.Combine(_home, relative);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "blob"), new byte[2 * 1_048_576]);
        return folder;
    }

    private void Age()
    {
        var old = DateTime.UtcNow.AddDays(-40);
        foreach (var file in Directory.EnumerateFiles(_home, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, old);
        foreach (var folder in Directory.EnumerateDirectories(_home, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            Directory.SetLastWriteTimeUtc(folder, old);
    }

    [Fact]
    public void FindsCachesAndBuildsAndClearsOnlyThose()
    {
        var cache = Fill(".npm/_cacache");
        var next = Fill("code/site/.next");
        var source = Fill("code/site/src");
        var documents = Fill("Documents/app/.next");
        var loose = Fill("code/notes/target");
        Age();

        var storage = Make();
        var items = storage.Scan(false);
        Assert.Contains(items, i => i.Path == cache && i.Risk == Risk.Safe);
        Assert.Contains(items, i => i.Path == next && i.Risk == Risk.Safe);
        Assert.Contains(items, i => i.Path == documents && i.Risk == Risk.ReportOnly);
        Assert.DoesNotContain(items, i => i.Path == loose);

        var result = storage.Clean(items.Where(i => i.IsDefaultPick(DateTime.UtcNow)).ToList(), Path.Combine(_home, "log"));
        Assert.Equal(2, result.Deleted);
        Assert.False(Directory.Exists(cache));
        Assert.False(Directory.Exists(next));
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(documents));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_home, "log")).Length);
    }

    [Fact]
    public void RebuildableItemsGoToTheTrash()
    {
        var store = Fill(".m2/repository");
        Age();
        var storage = Make();
        var result = storage.Clean(storage.Scan(false), Path.Combine(_home, "log"));
        Assert.Equal(1, result.Trashed);
        Assert.False(Directory.Exists(store));
        Assert.True(File.Exists(Path.Combine(_home, ".local/share/Trash/files/repository/blob")));
        Assert.Contains("Path=" + store, File.ReadAllText(Path.Combine(_home, ".local/share/Trash/info/repository.trashinfo")));
    }

    [Fact]
    public void EmptyingTheTrashRemovesItsContentsOnly()
    {
        Fill(".local/share/Trash/files/old");
        var storage = Make();
        var items = storage.Scan(false);
        storage.Clean(items, Path.Combine(_home, "log"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_home, ".local/share/Trash/files")));
        Assert.True(Directory.Exists(Path.Combine(_home, ".local/share/Trash")));
    }

    [Fact]
    public void AProjectInUseIsLeftAlone()
    {
        var next = Fill("code/site/.next");
        Age();
        var server = new LinuxProcess { Pid = 999999, ParentPid = 1, Command = "node", WorkingDirectory = Path.Combine(_home, "code/site") };
        var storage = Make(server);
        var item = storage.Scan(false).Single(i => i.Path == next);
        Assert.Equal("node", item.HeldBy);
        storage.Clean([item], Path.Combine(_home, "log"));
        Assert.True(Directory.Exists(next));
    }

    [Fact]
    public void LinksAreNeverFollowed()
    {
        var outside = Directory.CreateTempSubdirectory("ballast-outside-").FullName;
        File.WriteAllBytes(Path.Combine(outside, "keep"), new byte[2 * 1_048_576]);
        Directory.CreateDirectory(Path.Combine(_home, "code/site"));
        Directory.CreateSymbolicLink(Path.Combine(_home, "code/site/.next"), outside);
        var cache = Fill(".cache/pip");
        Directory.CreateSymbolicLink(Path.Combine(cache, "link"), outside);
        Age();
        var storage = Make();
        storage.Clean(storage.Scan(false), Path.Combine(_home, "log"));
        Assert.True(File.Exists(Path.Combine(outside, "keep")));
        Assert.False(Directory.Exists(cache));
        Directory.Delete(outside, true);
    }

    public void Dispose()
    {
        if (Directory.Exists(_home)) Directory.Delete(_home, true);
    }
}

public sealed class MachineTests : IDisposable
{
    private readonly string _sys = Path.Combine(Path.GetTempPath(), "ballast-sys-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_sys)) Directory.Delete(_sys, recursive: true);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_sys, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text + "\n");
    }

    /// <summary>Lays out /sys/devices/system/cpu the way the kernel does.</summary>
    private void Cpus(params (int Id, int Core, int? Capacity)[] cpus)
    {
        Write("devices/system/cpu/online", $"0-{cpus.Length - 1}");
        foreach (var (id, core, capacity) in cpus)
        {
            Write($"devices/system/cpu/cpu{id}/topology/physical_package_id", "0");
            Write($"devices/system/cpu/cpu{id}/topology/core_id", core.ToString());
            if (capacity is { } c) Write($"devices/system/cpu/cpu{id}/cpu_capacity", c.ToString());
        }
    }

    [Fact]
    public void CpuListsExpandRanges()
    {
        Assert.Equal([0, 1, 2, 3, 8, 10, 11], Machine.ParseCpuList("0-3,8,10-11\n").Order());
        Assert.Empty(Machine.ParseCpuList(null));
        Assert.Empty(Machine.ParseCpuList("garbage"));
    }

    [Fact]
    public void ThreadsOfOneCoreCountOnce()
    {
        Cpus((0, 0, null), (1, 0, null), (2, 1, null), (3, 1, null), (4, 2, null), (5, 2, null), (6, 3, null), (7, 3, null));
        var cpus = new Machine(_sys).LogicalCpus();
        Assert.Equal(8, cpus.Count);
        Assert.Equal((4, 0), Machine.CountCores(cpus, new HashSet<int>()));
    }

    /// <summary>An i5-1235U: two hyperthreaded performance cores and eight efficiency cores.</summary>
    [Fact]
    public void IntelHybridEfficiencyCoresComeFromCpuAtom()
    {
        Cpus((0, 0, null), (1, 0, null), (2, 4, null), (3, 4, null),
            (4, 8, null), (5, 9, null), (6, 10, null), (7, 11, null), (8, 12, null), (9, 13, null), (10, 14, null), (11, 15, null));
        Write("devices/cpu_atom/cpus", "4-11");
        var profile = new Machine(_sys).Profile(new Dictionary<string, ulong> { ["MemTotal"] = 8UL << 30 }, 256UL << 30, wsl: false);
        Assert.Equal(2, profile.PerformanceCores);
        Assert.Equal(8, profile.EfficiencyCores);
        Assert.Equal(6, profile.EffectiveCores);
    }

    [Fact]
    public void ArmLittleCoresHaveALowerCapacity()
    {
        Cpus((0, 0, 446), (1, 1, 446), (2, 2, 446), (3, 3, 446), (4, 0, 1024), (5, 1, 1024), (6, 2, 1024), (7, 3, 1024));
        // big.LITTLE reuses core ids per cluster, so give each cluster its own package.
        for (var id = 4; id < 8; id++) Write($"devices/system/cpu/cpu{id}/topology/physical_package_id", "1");
        Assert.Equal((4, 4), Machine.CountCores(new Machine(_sys).LogicalCpus(), new HashSet<int>()));
    }

    [Fact]
    public void ABatteryCountsOnlyWhileDischarging()
    {
        Assert.True(Machine.IsDischarging([("Mains", "Unknown"), ("Battery\n", "Discharging\n")]));
        Assert.False(Machine.IsDischarging([("Battery", "Charging")]));
        Assert.False(Machine.IsDischarging([]));
    }

    [Fact]
    public void AProfileReadsEveryFact()
    {
        Cpus((0, 0, null), (1, 1, null), (2, 2, null), (3, 3, null));
        Write("class/power_supply/BAT0/type", "Battery");
        Write("class/power_supply/BAT0/status", "Discharging");
        Write("devices/virtual/dmi/id/product_name", "XPS 13 9310");
        var meminfo = Procfs.ParseMemInfo("MemTotal: 16777216 kB\nSUnreclaim: 524288 kB\nKernelStack: 32768 kB\nPageTables: 491520 kB\n");

        var profile = new Machine(_sys).Profile(meminfo, 500UL << 30, wsl: false);

        Assert.Equal(16, profile.RamGB);
        Assert.Equal(1, profile.ReservedGB);
        Assert.Equal(4, profile.PerformanceCores);
        Assert.Equal(500, profile.DiskGB);
        Assert.True(profile.OnBattery);
        Assert.Equal("XPS 13 9310", profile.Model);
    }

    [Fact]
    public void WslIsNamedAndNeverOnBattery()
    {
        Cpus((0, 0, null), (1, 1, null));
        Write("class/power_supply/BAT0/type", "Battery");
        Write("class/power_supply/BAT0/status", "Discharging");
        var profile = new Machine(_sys).Profile(new Dictionary<string, ulong> { ["MemTotal"] = 8UL << 30 }, 1024UL << 30, wsl: true);
        Assert.Equal("WSL", profile.Model);
        Assert.False(profile.OnBattery);
    }

    [Fact]
    public void WithoutTopologyEveryLogicalCpuIsACore()
    {
        Assert.Equal(Environment.ProcessorCount, new Machine(_sys).LogicalCpus().Count);
    }

    [Theory]
    [InlineData("light", TuningMode.Light)]
    [InlineData("BALANCED", TuningMode.Balanced)]
    [InlineData("max", TuningMode.Max)]
    [InlineData("turbo", null)]
    [InlineData(null, null)]
    public void ModesAreReadFromTheCommandLine(string? text, TuningMode? mode) => Assert.Equal(mode, Commands.ParseMode(text));

    [Fact]
    public async Task AnUnknownModeIsRefused()
    {
        Assert.Equal(2, await new Commands(new Version(1, 0)).RunAsync(["tune", "--mode", "turbo"]));
        Assert.Equal(2, await new Commands(new Version(1, 0)).RunAsync(["tune", "--mode"]));
        Assert.Equal(2, await new Commands(new Version(1, 0)).RunAsync(["tune", "--fast"]));
    }

    [Fact]
    public void TheReportShowsWhatTheEngineComputes()
    {
        Screen.Color = false;
        var machine = new MachineProfile(16, 3.6, 4, 0, 466, true, false, "ThinkPad X1");
        var report = Commands.TuneReport(machine, TuningMode.Balanced, wsl: false);
        var values = Tuner.Derive(machine, TuningMode.Balanced);

        Assert.Contains("ThinkPad X1 · x86 · 4 cores", report);
        Assert.Contains("16 GB memory, 3.6 GB held by the kernel, 12.4 GB usable · 466 GB disk · on battery", report);
        Assert.Contains("try ballast tune --mode light or max", report);
        foreach (var value in values.Values)
        {
            Assert.Contains($"{value.Label}", report);
            Assert.Contains($" {value.Display}", report);
            Assert.Contains(value.Why, report);
        }
        Assert.Contains($"{"Flag an app at",-32} {"4.3 GB",-11} 35% of your usable 12.4 GB", report);
        Assert.DoesNotContain("WSL:", report);
        Assert.Contains("WSL: memory is this WSL machine's limit", Commands.TuneReport(machine, TuningMode.Max, wsl: true));
    }
}

public sealed class GateCommandTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ballast-gate-" + Guid.NewGuid());
    private static readonly GateLimits One = new(1, 8, 20);

    private sealed class Probe(GateReading reading) : IGateProbe
    {
        public GateReading Read() => reading;
        public MachineProfile Machine() => new(16, 3.6, 4, 0, 466, false, false);
    }

    private static readonly Probe Quiet = new(new GateReading(1, 70, []));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private Gate Make(IGateProbe? probe = null, TextWriter? log = null) =>
        new(probe ?? Quiet, new GateStore(_folder), One, log ?? TextWriter.Null) { Poll = TimeSpan.FromMilliseconds(50) };

    [Fact]
    public async Task TheJobRunsAndItsExitCodeComesBack()
    {
        Assert.Equal(3, await Make().RunAsync(["/bin/sh", "-c", "exit 3"], timeout: null));
        Assert.Empty(new GateStore(_folder).Holders());
    }

    [Fact]
    public async Task AJobThatCannotStartSaysSo()
    {
        var log = new StringWriter();
        Assert.Equal(127, await Make(log: log).RunAsync(["/no/such/program"], timeout: null));
        Assert.Contains("cannot run /no/such/program", log.ToString());
    }

    [Fact]
    public async Task AJobSeesThatItIsGated()
    {
        var output = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt");
        try
        {
            await Make().RunAsync(["/bin/sh", "-c", $"echo \"${Gate.HeldVariable}\" > {output}"], timeout: null);
            Assert.Equal("1", File.ReadAllText(output).Trim());
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public async Task ABusyMachineHoldsTheJobUntilTheTimeout()
    {
        var busy = new Probe(new GateReading(1, 70, [new GateProcess(10, 1, "npx vitest run")]));
        var log = new StringWriter();
        var marker = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt");
        Assert.Equal(75, await Make(busy, log).RunAsync(["/usr/bin/touch", marker], TimeSpan.FromMilliseconds(200)));
        Assert.False(File.Exists(marker));
        Assert.Contains("waiting, 1 heavy job is running (vitest)", log.ToString());
        Assert.Contains("gave up waiting", log.ToString());
    }

    [Fact]
    public async Task TheSecondJobWaitsForTheFirst()
    {
        var first = Make().RunAsync(["/bin/sleep", "1"], timeout: null);
        await Task.Delay(300);
        var log = new StringWriter();
        var started = DateTime.UtcNow;
        Assert.Equal(0, await Make(log: log).RunAsync(["/usr/bin/true"], timeout: null));
        Assert.True(DateTime.UtcNow - started > TimeSpan.FromMilliseconds(400));
        Assert.Contains("1 gated job", log.ToString());
        Assert.Equal(0, await first);
    }

    [Fact]
    public async Task TheHookLetsLightCommandsThroughAtOnce()
    {
        var output = new StringWriter();
        var busy = new Probe(new GateReading(90, 5, []));
        Assert.Equal(0, await Make(busy).HookAsync(new StringReader("""{"tool_name":"Bash","tool_input":{"command":"ls -la"}}"""), output, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, await Make(busy).HookAsync(new StringReader("""{"tool_name":"Read","tool_input":{"file_path":"/x"}}"""), output, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, await Make(busy).HookAsync(new StringReader("not json"), output, TimeSpan.FromSeconds(5)));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task TheHookReservesASlotForTheJobItLetsThrough()
    {
        var output = new StringWriter();
        await Make().HookAsync(new StringReader("""{"tool_name":"Bash","tool_input":{"command":"npx vitest run"}}"""), output, TimeSpan.FromSeconds(5));
        Assert.Equal("", output.ToString());
        Assert.Equal("vitest", new GateStore(_folder).Leases(DateTime.UtcNow).Single().Name);
        Assert.False(Make().Check().CanRun);
    }

    [Fact]
    public async Task AReservationEndsOnceItsJobIsRunningSoTheJobCountsOnce()
    {
        await Make().HookAsync(new StringReader("""{"tool_name":"Bash","tool_input":{"command":"npx vitest run"}}"""), new StringWriter(), TimeSpan.FromSeconds(5));
        var running = new Probe(new GateReading(1, 70, [new GateProcess(4242, 1, "node node_modules/.bin/vitest run")]));
        var gate = new Gate(running, new GateStore(_folder), new GateLimits(2, 8, 20), TextWriter.Null);

        Assert.True(gate.Check().CanRun, "vitest counts once, not as a reservation and a running job");
        Assert.Empty(new GateStore(_folder).Leases(DateTime.UtcNow));
        Assert.DoesNotContain("starting", gate.Status("balanced mode"));
    }

    [Fact]
    public async Task TheHookTellsClaudeWhyItHeldAJob()
    {
        var output = new StringWriter();
        var busy = new Probe(new GateReading(30, 70, []));
        await Make(busy).HookAsync(new StringReader("""{"tool_name":"Bash","tool_input":{"command":"npx tsc --noEmit"}}"""), output, TimeSpan.FromMilliseconds(200));
        using var reply = System.Text.Json.JsonDocument.Parse(output.ToString());
        var hook = reply.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", hook.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", hook.GetProperty("permissionDecision").GetString());
        Assert.Contains("tsc --noEmit", hook.GetProperty("permissionDecisionReason").GetString());
        Assert.Contains("load is 30", hook.GetProperty("permissionDecisionReason").GetString());
    }

    [Fact]
    public void StatusShowsEveryJobAndTheVerdict()
    {
        Screen.Color = false;
        var store = new GateStore(_folder);
        using var slot = store.TryClaim(1, 100, "next build")!;
        slot.Started(4242);
        var busy = new Probe(new GateReading(3, 70, [new GateProcess(10, 1, "npx tsc --noEmit")]));
        var status = Make(busy).Status("balanced mode");
        Assert.Contains("1 heavy job at once · load 8 · 20% memory free  (balanced mode)", status);
        Assert.Contains("next build", status);
        Assert.Contains("4242", status);
        Assert.Contains("tsc --noEmit", status);
        Assert.Contains("outside the gate", status);
        Assert.Contains("A heavy job would wait: 2 heavy jobs are running", status);
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("90s", 90)]
    [InlineData("30m", 1800)]
    [InlineData("2h", 7200)]
    [InlineData("1.5m", 90)]
    public void DurationsAreRead(string text, double seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), Gate.ParseDuration(text));

    [Theory]
    [InlineData("soon")]
    [InlineData("-5")]
    [InlineData("3d")]
    [InlineData("")]
    public void BadDurationsAreRefused(string text) => Assert.Null(Gate.ParseDuration(text));

    [Theory]
    [InlineData("--mode", "turbo")]
    [InlineData("--jobs", "0")]
    [InlineData("--free", "120")]
    [InlineData("--timeout", "soon")]
    [InlineData("--sideways", "x")]
    public async Task BadOptionsAreRefused(string option, string value) =>
        Assert.Equal(2, await GateCommand.RunAsync([option, value, "--", "true"], Quiet, TextReader.Null, TextWriter.Null, TextWriter.Null));

    [Fact]
    public void LinuxReadingsAreParsed()
    {
        Assert.Equal(3.42, LinuxGateProbe.ParseLoad("3.42 2.10 1.05 2/812 4242\n"));
        Assert.Equal(25, LinuxGateProbe.FreePercent(new Dictionary<string, ulong> { ["MemTotal"] = 16, ["MemAvailable"] = 4 }));
    }

    [Fact]
    public void LinuxProcessesGetTheirAgeAndShare()
    {
        Assert.Equal(11UL, Procfs.ParseCpuTicks("42 (tmux: ser) ver) S 7 42 42 0 -1 4194304 1 0 0 0 5 6 0 0 20 0 1 0 9999 100 200"));
        var process = new LinuxProcess { Pid = 5, ParentPid = 1, Command = "chrome", StartTicks = 100_000, CpuTicks = 600 };
        var described = LinuxGateProbe.Describe(process, uptimeSeconds: 4_000);   // 3,000 s old, 6 s of CPU
        Assert.Equal(TimeSpan.FromSeconds(3_000), described.Age);
        Assert.Equal(0.2, described.CpuPercent, 3);
        Assert.True(described.IsIdle);
        Assert.False(LinuxGateProbe.Describe(process, null).IsIdle);
    }

    [Fact]
    public void WindowsLoadIsTheBusyShareTimesTheCpus()
    {
        Assert.Equal(6, WindowsGateMath.LoadFrom(idle: 250, total: 1_000, cpus: 8), 6);
        Assert.Equal(0, WindowsGateMath.LoadFrom(idle: 0, total: 0, cpus: 8));
        Assert.Equal(8, WindowsGateMath.LoadFrom(idle: -5, total: 100, cpus: 8));
        Assert.Equal(50, WindowsGateMath.CpuPercent(kernel100ns: 100_000_000, user100ns: 200_000_000, TimeSpan.FromMinutes(1)), 6);
        Assert.Equal(-1, WindowsGateMath.CpuPercent(1, 1, TimeSpan.Zero));
    }

    [Fact]
    public void MacReadingsAreParsed()
    {
        var processes = MacGateProbe.ParsePs(
            "  101     1 3-04:05:06   0.0 /usr/sbin/syslogd\n 2200   900      01:30  97.5 node /app/node_modules/.bin/vitest run --reporter dot\n\n");
        Assert.Equal(
            [
                new GateProcess(101, 1, "/usr/sbin/syslogd", new TimeSpan(3, 4, 5, 6), 0),
                new GateProcess(2200, 900, "node /app/node_modules/.bin/vitest run --reporter dot", TimeSpan.FromSeconds(90), 97.5),
            ],
            processes);
        Assert.True(processes[0].IsIdle);
        Assert.Null(MacGateProbe.ParseElapsed("soon"));
        const string vmStat = "Mach Virtual Memory Statistics: (page size of 4096 bytes)\nPages free:  1000.\nPages wired down:  262144.\n";
        Assert.Equal(1_073_741_824, MacGateProbe.WiredBytes(vmStat));
    }

    [Fact]
    public void OnAMacTheRealReadingsMakeSense()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var probe = new MacGateProbe();
        var reading = probe.Read();
        Assert.InRange(reading.MemoryFreePercent, 1, 100);
        Assert.True(reading.Load1 >= 0);
        Assert.Contains(reading.Processes, p => p.Pid == Environment.ProcessId);
        var machine = probe.Machine();
        Assert.True(machine.RamGB >= 4);
        Assert.InRange(machine.ReservedGB, 0.1, machine.RamGB);
        Assert.True(machine.PerformanceCores >= 1);
    }
}
