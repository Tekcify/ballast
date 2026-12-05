namespace Ballast.Core.Tests;

public class ToolFinderTests
{
    private const ulong MB = 1UL << 20;
    private const ulong GB = 1UL << 30;
    private static readonly DateTime Boot = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private const string Code = @"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe";
    private const string Node = @"C:\Program Files\nodejs\node.exe";

    private static RawProcess P(int pid, int parent, string image, string? label = null, ulong mb = 10, int minute = 0, string? path = null) => new()
    {
        Pid = pid,
        ParentPid = parent,
        ImageName = image,
        ExecutablePath = path ?? (image == "node.exe" ? Node : null),
        Label = label,
        MemoryBytes = mb * MB,
        StartedAt = Boot.AddMinutes(minute),
        SessionId = 1,
    };

    /// <summary>Code with two windows, each with a Claude session that started its own MCP server.</summary>
    private static List<RawProcess> TwoWindows() =>
    [
        P(100, 4, "Code.exe", path: Code, mb: 300),
        P(110, 100, "Code.exe", path: Code, mb: 400, minute: 1),          // extension host, window 1
        P(120, 100, "Code.exe", path: Code, mb: 400, minute: 2),          // extension host, window 2
        P(200, 110, "claude.exe", "Claude Code", mb: 250, minute: 3),
        P(210, 200, "node.exe", "chrome-devtools-mcp", mb: 900, minute: 4),
        P(211, 210, "node.exe", "chrome-devtools-mcp", mb: 400, minute: 4),
        P(212, 211, "chrome.exe", mb: 600, minute: 5),                     // its browser: not part of the copy
        P(300, 120, "claude.exe", "Claude Code", mb: 200, minute: 10),
        P(310, 300, "node.exe", "chrome-devtools-mcp", mb: 1200, minute: 11),
        P(320, 300, "node.exe", "next-server", mb: 800, minute: 12),        // a dev server the agent started
    ];

    [Fact]
    public void CountsEachCopyOnceWithItsOwnHelpers()
    {
        var report = ToolFinder.Find(TwoWindows());
        var mcp = report.Copies.Where(c => c.Label == "chrome-devtools-mcp").OrderBy(c => c.StartedAt).ToArray();
        Assert.Equal(2, mcp.Length);
        Assert.Equal(1300 * MB, mcp[0].MemoryBytes);
        Assert.Equal([210, 211], mcp[0].Processes.Select(p => p.Pid));
    }

    [Fact]
    public void AnAgentOwnsItsMcpServersButNotWhatElseItStarted()
    {
        var agent = ToolFinder.Find(TwoWindows()).Copies.Single(c => c.Root.Pid == 300);
        Assert.Equal([300, 310], agent.Processes.Select(p => p.Pid));
        Assert.Equal(1400 * MB, agent.MemoryBytes);
        Assert.Equal("VS Code", agent.Host);
        Assert.Equal(120, agent.HostProcess);
    }

    [Fact]
    public void DuplicatesKeepTheNewestCopy()
    {
        var set = Assert.Single(ToolFinder.Find(TwoWindows()).Duplicates);
        Assert.Equal("chrome-devtools-mcp", set.Label);
        Assert.Equal(310, set.Keep.Root.Pid);
        Assert.Equal(210, Assert.Single(set.Extra).Root.Pid);
        Assert.Equal(1300 * MB, set.ExtraBytes);
    }

    [Fact]
    public void AgentsAreNeverDuplicates()
    {
        Assert.DoesNotContain(ToolFinder.Find(TwoWindows()).Duplicates, d => d.Label == "Claude Code");
    }

    [Fact]
    public void ToolWhoseParentIsGoneIsAnOrphan()
    {
        var processes = TwoWindows();
        processes.RemoveAll(p => p.Pid == 300);               // the second session closed uncleanly
        var report = ToolFinder.Find(processes);
        var orphan = Assert.Single(report.Orphans);
        Assert.Equal(310, orphan.Root.Pid);
        Assert.Empty(report.Duplicates);                      // an orphan is not also a duplicate
    }

    [Fact]
    public void ReusedParentPidStillMeansOrphan()
    {
        // pid 300 now belongs to something that started after the MCP server.
        var processes = TwoWindows();
        processes[processes.FindIndex(p => p.Pid == 300)] = P(300, 4, "notepad.exe", minute: 30);
        Assert.Contains(ToolFinder.Find(processes).Orphans, o => o.Root.Pid == 310);
    }

    [Fact]
    public void DevServersAndUnnamedProcessesAreNeverOrphans()
    {
        List<RawProcess> processes = [P(500, 9999, "node.exe", "next-server", mb: 800), P(501, 9999, "node.exe", mb: 800)];
        Assert.Empty(ToolFinder.Find(processes).Orphans);
    }

    private static AdvisorInput Input(IReadOnlyList<RawProcess> processes) => new()
    {
        Memory = new MemorySample { TotalBytes = 32 * GB, AvailableBytes = 12 * GB, CommitBytes = 16 * GB, CommitLimitBytes = 48 * GB },
        Groups = Grouping.Build(processes, new Dictionary<int, WindowPresence>(), null, _ => null, Boot.AddHours(1)),
        Tools = ToolFinder.Find(processes),
    };

    [Fact]
    public void DuplicateCardQuitsOnlyTheExtraCopies()
    {
        var advice = Advisor.Advise(Input(TwoWindows()), new Settings { PerAppThresholdGB = 2 }, Boot.AddHours(1));
        var card = Assert.Single(advice, a => a.Id == "duplicates:chrome-devtools-mcp");
        Assert.Equal(AdviceKind.Quit, card.Kind);
        Assert.Equal("1 extra chrome-devtools-mcp copy", card.QuitName);
        Assert.Equal([210, 211], card.QuitProcesses.Select(p => p.Pid));
        // The group card would quit every copy, so it gives way.
        Assert.DoesNotContain(advice, a => a.Id == "quit:label:chrome-devtools-mcp");
    }

    [Fact]
    public void IgnoredToolsGetNoCards()
    {
        var settings = new Settings();
        settings.SetIgnored("chrome-devtools-mcp", true);
        Assert.DoesNotContain(Advisor.Advise(Input(TwoWindows()), settings, Boot.AddHours(1)), a => a.Id.StartsWith("duplicates:"));
    }

    [Fact]
    public void OrphanCardForAnAgentWarnsItMayBeWorking()
    {
        List<RawProcess> processes = [P(700, 9999, "claude.exe", "Claude Code", mb: 300)];
        var card = Assert.Single(Advisor.Advise(Input(processes), new Settings(), Boot.AddHours(1)), a => a.Id.StartsWith("orphan:"));
        Assert.Contains("on purpose", card.Detail);
        Assert.Equal([700], card.QuitProcesses.Select(p => p.Pid));
    }

    [Fact]
    public void SmallOrphansStayQuiet()
    {
        List<RawProcess> processes = [P(700, 9999, "node.exe", "chrome-devtools-mcp", mb: 20)];
        Assert.DoesNotContain(Advisor.Advise(Input(processes), new Settings(), Boot.AddHours(1)), a => a.Id.StartsWith("orphan:"));
    }
}
