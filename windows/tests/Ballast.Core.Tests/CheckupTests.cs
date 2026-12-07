namespace Ballast.Core.Tests;

public class CheckupTests
{
    private const ulong GB = 1UL << 30;

    [Fact]
    public void ReadsDockerDesktopSettings()
    {
        var (limits, wsl) = Checkup.DockerSettings("""{ "Cpus": 3, "MemoryMiB": 3064, "wslEngineEnabled": true }""")!.Value;
        Assert.Equal(new Checkup.DockerLimits(3064, 3), limits);
        Assert.True(wsl);
        Assert.Null(Checkup.DockerSettings("not json"));
    }

    [Fact]
    public void ReadsWslConfig()
    {
        const string ini = "[boot]\nsystemd=true\n[wsl2]\n# a comment\nmemory = 8GB\nprocessors=6\n[experimental]\nmemory=1GB\n";
        Assert.Equal(new Checkup.DockerLimits(8192, 6), Checkup.WslLimits(ini));
        Assert.Equal(new Checkup.DockerLimits(null, null), Checkup.WslLimits(null));
        Assert.Equal(4096, Checkup.ParseMiB("4096MB"));
        Assert.Null(Checkup.ParseMiB("lots"));
    }

    [Fact]
    public void DockerIsCappedAtHalfTheMemoryWithACoreFree()
    {
        Assert.True(Checkup.Docker(new(3064, 3), 16 * GB, 8, wsl: false).Passed);
        Assert.False(Checkup.Docker(new(12_288, 4), 16 * GB, 8, wsl: false).Passed);
        Assert.Contains("Leave at least one CPU", Checkup.Docker(new(4096, 8), 16 * GB, 8, wsl: false).Detail);
        Assert.Contains(".wslconfig", Checkup.Docker(new(null, null), 16 * GB, 8, wsl: true).Detail);
        Assert.Null(Checkup.Docker(null, 16 * GB, 8, wsl: false).Passed);
    }

    [Fact]
    public void ReadsChromeMemorySaver()
    {
        Assert.True(Checkup.ChromeMemorySaver("""{"performance_tuning": {"high_efficiency_mode": {"state": 2}}}"""));
        Assert.False(Checkup.ChromeMemorySaver("""{"performance_tuning": {"high_efficiency_mode": {"state": 0}}}"""));
        Assert.False(Checkup.ChromeMemorySaver("""{"performance_tuning": {}}"""));
        Assert.Null(Checkup.ChromeMemorySaver("""{"browser": {}}"""));
        Assert.Null(Checkup.Chrome(null, installed: false).Passed);
    }

    [Fact]
    public void ReadsTheNodeCap()
    {
        Assert.Equal(2048, Checkup.NodeCap("--max-old-space-size=2048 --no-warnings"));
        Assert.Null(Checkup.NodeCap("--no-warnings"));
        Assert.True(Checkup.Node(3072, installed: true).Passed);
        Assert.Contains("--max-old-space-size=4096", Checkup.Node(null, installed: true).Detail);
        Assert.Null(Checkup.Node(null, installed: false).Passed);
    }

    [Fact]
    public void ScoreCountsOnlyInstalledTools() =>
        Assert.Equal("1 of 2 set up", Checkup.Score([new("a", "", true, ""), new("b", "", false, ""), new("c", "", null, "")]));
}
