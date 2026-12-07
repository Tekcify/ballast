namespace Ballast.Core.Tests;

public class GateTests
{
    private static readonly GateLimits Limits = new(Jobs: 1, Load: 8, MemoryFreePercent: 20);
    private static readonly HashSet<int> None = [];

    private static GateReading Reading(double load = 2, double free = 60, params GateProcess[] processes) => new(load, free, processes);

    [Theory]
    [InlineData("node /app/node_modules/.bin/vitest run", "vitest")]
    [InlineData("npx tsc --noEmit -p tsconfig.json", "tsc --noEmit")]
    [InlineData("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome --headless=new --remote-debugging-port=9222", "--headless")]
    [InlineData("node /Users/me/web/node_modules/next/dist/bin/next build", "next build")]
    [InlineData("docker compose up -d", "docker compose up")]
    [InlineData("node /app/node_modules/jest/bin/jest.js", "jest")]
    [InlineData("node /app/scripts/jester.js", null)]
    [InlineData("vim majestic.txt", null)]
    [InlineData("next dev", null)]
    [InlineData("/Applications/Visual Studio Code.app/Contents/Frameworks/Code Helper (Plugin).app/Contents/MacOS/Code Helper (Plugin) /Users/me/.vscode/extensions/dbaeumer.vscode-eslint-3.0.34/server/out/eslintServer.js", null)]
    [InlineData("java -cp gradle-launcher.jar org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.10", null)]
    [InlineData("ballast gate -- npx vitest", null)]
    public void HeavyCommandsMatchAsWholeWords(string commandLine, string? pattern) =>
        Assert.Equal(pattern, HeavyCommands.Default.Match(commandLine));

    [Theory]
    [InlineData("cd /repo/macos && swift build -j 2 -c release 2>&1 | tail -2", "swift build")]
    [InlineData("F=/x; swift test -j 2 -Xswiftc -F", "swift test")]
    [InlineData("sh -c 'pnpm vitest run'", "vitest")]
    [InlineData("bash -lc \"npx tsc --noEmit\"", "tsc --noEmit")]
    [InlineData("NODE_ENV=test npx jest --silent", "jest")]
    [InlineData("ps -axo pid,command | grep -- '--headless' | grep -v grep", null)]
    [InlineData("pgrep -fl 'tsc --noEmit|vitest|jest|eslint'", null)]
    [InlineData("git commit -m \"run vitest in CI\"", null)]
    [InlineData("echo next build; ls", null)]
    [InlineData("grep -rn webpack src", null)]
    [InlineData("ls -d ~/.cache/puppeteer/chrome*/*/chrome-mac*/*.app", null)]
    [InlineData("find ~/Library/Caches/ms-playwright -maxdepth 3", null)]
    [InlineData("ls ~/.cache/puppeteer; npx playwright test", "playwright")]
    [InlineData("bash --norc vitest.sh", null)]
    [InlineData("ballast gate -- npx vitest", null)]
    public void TheHookReadsCommandsLikeAShell(string command, string? pattern) =>
        Assert.Equal(pattern, HeavyCommands.Default.MatchShell(command));

    [Fact]
    public void ALeftOverIdleProcessDoesNotHoldTheGate()
    {
        var leftOver = new GateProcess(10, 1, "Google Chrome --headless=new", TimeSpan.FromMinutes(30), 0.0);
        var verdict = GatePolicy.Decide(Reading(processes: leftOver), Limits, 0, None, ownPid: 99);
        Assert.True(verdict.CanRun);
        Assert.True(Assert.Single(verdict.Ungated).Idle);
    }

    [Fact]
    public void ABusyOrYoungProcessStillCounts()
    {
        Assert.False(GatePolicy.Decide(Reading(processes: new GateProcess(10, 1, "npx vitest", TimeSpan.FromMinutes(30), 40)), Limits, 0, None, 99).CanRun);
        Assert.False(GatePolicy.Decide(Reading(processes: new GateProcess(10, 1, "npx vitest", TimeSpan.FromMinutes(2), 0)), Limits, 0, None, 99).CanRun);
        Assert.False(GatePolicy.Decide(Reading(processes: new GateProcess(10, 1, "npx vitest")), Limits, 0, None, 99).CanRun);
    }

    [Fact]
    public void ABusyJobUnderAnIdleOneStillCounts()
    {
        var verdict = GatePolicy.Decide(
            Reading(processes: [new GateProcess(10, 1, "npx jest --watch", TimeSpan.FromHours(1), 0.1), new GateProcess(11, 10, "node jest-worker jest", TimeSpan.FromMinutes(1), 90)]),
            Limits, 0, None, 99);
        Assert.False(verdict.CanRun);
        var job = Assert.Single(verdict.Ungated);
        Assert.Equal(10, job.Pid);
        Assert.False(job.Idle, "the watcher is busy through its worker, and counts once");
    }

    [Fact]
    public void AStillShellWhoseWorkersAreBusyIsNotIdle()
    {
        // As seen live: the shell that ran "pnpm exec jest" matched and sat still for
        // 12 minutes while two workers it started used the processor.
        var verdict = GatePolicy.Decide(
            Reading(processes: [
                new GateProcess(5190, 1, "/bin/zsh -c pnpm exec jest --maxWorkers=2", TimeSpan.FromMinutes(12), 0),
                new GateProcess(5202, 5190, "node pnpm.cjs exec", TimeSpan.FromMinutes(12), 0.2),
                new GateProcess(5250, 5202, "node processChild.js", TimeSpan.FromMinutes(12), 79),
            ]),
            Limits, 0, None, 99);
        Assert.False(verdict.CanRun);
        Assert.False(Assert.Single(verdict.Ungated).Idle);
    }

    [Fact]
    public void AQuietMachineLetsAJobStart()
    {
        var verdict = GatePolicy.Decide(Reading(), Limits, 0, None, ownPid: 99);
        Assert.True(verdict.CanRun);
        Assert.Empty(verdict.Reasons);
    }

    [Fact]
    public void AJobStartedOutsideTheGateStillCounts()
    {
        var verdict = GatePolicy.Decide(Reading(processes: new GateProcess(10, 1, "npx vitest run")), Limits, 0, None, 99);
        Assert.False(verdict.CanRun);
        Assert.Equal([new HeavyJob(10, "vitest")], verdict.Ungated);
        Assert.Contains("1 heavy job is running (vitest)", verdict.Reasons.Single());
    }

    [Fact]
    public void GatedJobsCountAndTheirWorkersAreNotCountedAgain()
    {
        var reading = Reading(processes:
        [
            new GateProcess(50, 1, "ballast gate -- npx vitest"),
            new GateProcess(51, 50, "node /app/node_modules/.bin/vitest run"),
            new GateProcess(52, 51, "node /app/node_modules/vitest/dist/workers/forks.js"),
        ]);
        var verdict = GatePolicy.Decide(reading, Limits with { Jobs = 2 }, gatedJobs: 1, gatedPids: new HashSet<int> { 50 }, ownPid: 99);
        Assert.Empty(verdict.Ungated);
        Assert.True(verdict.CanRun);
    }

    [Fact]
    public void AJobsOwnWorkersCountOnce()
    {
        var reading = Reading(processes:
        [
            new GateProcess(10, 1, "npx vitest run"),
            new GateProcess(11, 10, "node /app/node_modules/vitest/dist/workers/forks.js vitest"),
            new GateProcess(12, 10, "node /app/node_modules/vitest/dist/workers/forks.js vitest"),
            new GateProcess(20, 1, "npx tsc --noEmit"),
        ]);
        var jobs = GatePolicy.Decide(reading, Limits with { Jobs = 4 }, 0, None, 99).Ungated;
        Assert.Equal([10, 20], jobs.Select(j => j.Pid));
    }

    [Fact]
    public void TheAskingProcessAndItsParentsAreNeverJobs()
    {
        var reading = Reading(processes:
        [
            new GateProcess(30, 1, "zsh -c npx vitest run"),
            new GateProcess(31, 30, "ballast hook vitest"),
        ]);
        Assert.True(GatePolicy.Decide(reading, Limits, 0, None, ownPid: 31).CanRun);
    }

    [Fact]
    public void HighLoadAndLowMemoryHoldJobsBack()
    {
        var verdict = GatePolicy.Decide(Reading(load: 34.2, free: 12), Limits, 0, None, 99);
        Assert.False(verdict.CanRun);
        Assert.Equal(["load is 34.2, above this machine's limit of 8", "12% of memory is free, below the 20% it needs"], verdict.Reasons);
    }

    [Fact]
    public void TheLimitsComeFromTuning()
    {
        var intel = new MachineProfile(16, 3.6, 4, 0, 466, false, false);
        Assert.Equal(new GateLimits(1, 8, 20), GateLimits.From(Tuner.Derive(intel, TuningMode.Balanced)));
        Assert.Equal(new GateLimits(2, 12, 15), GateLimits.From(Tuner.Derive(intel, TuningMode.Light)));
        var big = new MachineProfile(64, 4, 12, 4, 2000, false, true);
        Assert.Equal(3, GateLimits.From(Tuner.Derive(big, TuningMode.Balanced)).Jobs);
    }

    [Theory]
    [InlineData("""{"patterns":[]}""", "no patterns")]
    [InlineData("""{"patterns":["vitest", " "]}""", "blank entry")]
    public void ABrokenHeavyListIsRefused(string json, string reason) =>
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => HeavyCommands.Parse(json)).Message);

    [Fact]
    public void TheBundledListIsTheSharedOne()
    {
        var shared = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../shared/gate/heavy-commands.json"));
        using var stream = typeof(HeavyCommands).Assembly.GetManifestResourceStream(HeavyCommands.ResourceName)!;
        Assert.Equal(File.ReadAllText(shared), new StreamReader(stream).ReadToEnd());
    }
}

public sealed class GateStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ballast-gate-" + Guid.NewGuid());
    private readonly DateTime _now = new(2026, 12, 4, 18, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void SlotsStopAtTheLimitAndFreeWhenReleased()
    {
        var store = new GateStore(_folder);
        using var first = store.TryClaim(2, 100, "vitest");
        var second = store.TryClaim(2, 101, "tsc --noEmit");
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(store.TryClaim(2, 102, "next build"));
        Assert.Equal(["vitest", "tsc --noEmit"], store.Holders().Select(h => h.Name));

        second!.Dispose();
        Assert.Equal(["vitest"], store.Holders().Select(h => h.Name));
        using var third = store.TryClaim(2, 102, "next build");
        Assert.Equal(1, third!.Holder.Slot);
    }

    [Fact]
    public void AStartedJobRecordsItsOwnPid()
    {
        var store = new GateStore(_folder);
        using var slot = store.TryClaim(1, 100, "vitest")!;
        slot.Started(4242);
        Assert.Equal(4242, store.Holders().Single().Pid);
    }

    [Fact]
    public void LeasesExpire()
    {
        var store = new GateStore(_folder);
        store.AddLease("vitest", TimeSpan.FromSeconds(60), _now);
        Assert.Single(store.Leases(_now.AddSeconds(59)));
        Assert.Empty(store.Leases(_now.AddSeconds(61)));
        Assert.Empty(Directory.GetFiles(_folder, "lease-*"));
    }

    [Fact]
    public void WaitersGoInArrivalOrderAndExitedOnesDropOut()
    {
        var store = new GateStore(_folder);
        var alive = new HashSet<int> { 1, 3 };
        using var first = store.Enqueue(1, _now);
        using var gone = store.Enqueue(2, _now.AddSeconds(1));
        using var third = store.Enqueue(3, _now.AddSeconds(2));

        Assert.True(store.IsFirst(first, alive.Contains));
        Assert.False(store.IsFirst(third, alive.Contains));
        Assert.Equal(2, store.Waiting(alive.Contains).Count);

        first.Dispose();
        Assert.True(store.IsFirst(third, alive.Contains));
    }

    [Fact]
    public void TheFolderLockIsExclusive()
    {
        var store = new GateStore(_folder);
        using (store.Lock())
        {
            Assert.Throws<IOException>(() => store.Lock(TimeSpan.FromMilliseconds(200)));
        }
        using var again = store.Lock(TimeSpan.FromMilliseconds(200));
    }
}

public class SheetDefaultsTests
{
    /// <summary>
    /// The sheets are read by generated code. A key left out must keep its
    /// default; a rule without "max" must not end up capped at zero.
    /// </summary>
    [Fact]
    public void MissingKeysKeepTheirDefaults()
    {
        var tuning = TuningSpec.Parse("""
            {"modes":["light","balanced","max"],"settings":{"x":{"label":"X","kind":"share","basis":"ramGB","step":1,
             "factor":{"light":1,"balanced":1,"max":1}}}}
            """);
        Assert.Equal(double.MaxValue, tuning.Settings["x"].Max);
        Assert.Equal(1, tuning.Settings["x"].GbPerJob);
        Assert.Equal("", tuning.Settings["x"].Unit);

        var naming = NamingSpec.Parse("""{"rules":[{"name":"X","executables":["x"]}]}""");
        Assert.Empty(naming.Rules[0].Contains);
        Assert.Empty(naming.Rules[0].Names);
        Assert.Empty(naming.Runtimes);
        Assert.Null(ProcessNamer.Name("/usr/bin/node", ["node", "x.js"], naming));

        Assert.Empty(HeavyCommands.Parse("""{"patterns":["vitest"]}""").Excludes);
    }
}
