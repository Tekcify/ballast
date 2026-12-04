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
