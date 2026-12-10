namespace Ballast.Core.Tests;

public class ToolWindowsTests
{
    private static readonly DateTime Boot = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private const string Storage = """
        {
          "windowsState": {
            "lastActiveWindow": { "folder": "file:///Users/me/Documents/Job%20Hunt" },
            "openedWindows": [
              { "workspaceIdentifier": { "id": "60c3", "configURIPath": "file:///Users/me/code/shop/shop.code-workspace" } },
              { "folder": "file:///Users/me/Documents/Job%20Hunt" }
            ]
          }
        }
        """;

    private const string ShopWorkspace = """
        {
          // two folders, the way VS Code writes them
          "folders": [
            { "path": "frontend" },
            { "path": "../shared/api", },
          ],
          "settings": {}
        }
        """;

    private static IReadOnlyList<OpenWorkspace> Workspaces() =>
        ToolWindows.OpenWorkspaces(Storage, file => file == "/Users/me/code/shop/shop.code-workspace" ? ShopWorkspace : null);

    [Fact]
    public void FileUrisBecomePaths()
    {
        Assert.Equal("/Users/me/Documents/Job Hunt", ToolWindows.PathOf("file:///Users/me/Documents/Job%20Hunt"));
        Assert.Equal(@"c:\Users\me\code", ToolWindows.PathOf("file:///c%3A/Users/me/code"));
        Assert.Null(ToolWindows.PathOf("vscode-remote://wsl+Ubuntu/home/me"));
    }

    [Fact]
    public void ReadsFoldersAndWorkspaceFilesWithComments()
    {
        var workspaces = Workspaces();
        Assert.Equal(2, workspaces.Count);
        Assert.Equal(new OpenWorkspace("Job Hunt", ["/Users/me/Documents/Job Hunt"]), workspaces[0], new WorkspaceComparer());
        var shop = workspaces[1];
        Assert.Equal("shop", shop.Name);
        Assert.Equal(["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"], shop.Roots);
        Assert.Equal("/Users/me/code/shop/shop.code-workspace", shop.File);
        Assert.Null(workspaces[0].File);
    }

    [Fact]
    public void BrokenStateGivesNoWindows()
    {
        Assert.Empty(ToolWindows.OpenWorkspaces("{ not json", _ => null));
        Assert.Empty(ToolWindows.OpenWorkspaces("""{ "windowsState": { "openedWindows": [ { "workspaceIdentifier": { "configURIPath": "file:///gone.code-workspace" } } ] } }""", _ => null));
    }

    private static ToolCopy Copy(int pid, string label, string kind, int host, ulong mb) => new()
    {
        Label = label,
        Kind = kind,
        Root = new ProcessRef(pid, Boot),
        Processes = [new ProcessRef(pid, Boot)],
        MemoryBytes = mb << 20,
        StartedAt = Boot,
        Host = "VS Code",
        HostProcess = host,
    };

    private static IReadOnlyList<ToolWindow> TwoWindows()
    {
        var report = new ToolReport(
            [
                Copy(10, "Claude Code", ToolKind.Agent, 110, 250),
                Copy(11, "Pylance", ToolKind.LanguageServer, 110, 650),
                Copy(12, "tsserver", ToolKind.LanguageServer, 110, 400),
                Copy(20, "Claude Code", ToolKind.Agent, 120, 200),
                Copy(21, "tsserver", ToolKind.LanguageServer, 120, 300),
            ],
            [], []);
        var cwd = new Dictionary<int, string>
        {
            [10] = "/Users/me/code/shop/frontend",
            [11] = "/Users/me/.vscode/extensions/ms-python.vscode-pylance-2026.4.1/dist",
            [12] = "/",
            [20] = "/Users/me/code/scratch",
        };
        return ToolWindows.Build(report, cwd, Workspaces());
    }

    [Fact]
    public void EachWindowGetsItsProjects()
    {
        var windows = TwoWindows();
        var shop = windows.Single(w => w.HostProcess == 110);
        Assert.Equal("shop", shop.Title);
        Assert.Equal(["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"], shop.Roots);
        Assert.Equal(1300UL << 20, shop.MemoryBytes);

        var scratch = windows.Single(w => w.HostProcess == 120);
        Assert.Equal("scratch", scratch.Title);
        Assert.Equal(["/Users/me/code/scratch"], scratch.Roots);
    }

    [Fact]
    public void FlagsALanguageServerOnlyWhenEveryProjectLacksItsFiles()
    {
        // The shop has TypeScript in one folder and Python nowhere.
        bool? HasFiles(string root, IReadOnlyList<string> patterns) =>
            patterns.Contains(".ts") ? root.EndsWith("frontend") : false;
        var gap = Assert.Single(ToolWindows.LanguageGaps(TwoWindows(), HasFiles), g => g.Window.HostProcess == 110);
        Assert.Equal("Pylance", gap.Server.Label);
    }

    [Fact]
    public void UnknownAnswersNeverFlag()
    {
        Assert.Empty(ToolWindows.LanguageGaps(TwoWindows(), (_, _) => null));
    }

    [Fact]
    public void WindowsWithoutKnownProjectsAreNeverFlagged()
    {
        var report = new ToolReport([Copy(30, "Pylance", ToolKind.LanguageServer, 130, 600)], [], []);
        var windows = ToolWindows.Build(report, new Dictionary<int, string>(), []);
        Assert.Null(windows[0].Title);
        Assert.Empty(ToolWindows.LanguageGaps(windows, (_, _) => false));
    }

    [Fact]
    public void FileScanFindsByExtensionAndNameAndSkipsDependencies()
    {
        var root = Directory.CreateTempSubdirectory("ballast-scan-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "node_modules", "x"));
            File.WriteAllText(Path.Combine(root, "node_modules", "x", "setup.py"), "");
            Directory.CreateDirectory(Path.Combine(root, ".venv"));
            File.WriteAllText(Path.Combine(root, ".venv", "site.py"), "");
            Directory.CreateDirectory(Path.Combine(root, "src"));
            File.WriteAllText(Path.Combine(root, "src", "App.TSX"), "");

            Assert.Equal(false, ToolWindows.HasFiles(root, [".py", "pyproject.toml"]));
            Assert.Equal(true, ToolWindows.HasFiles(root, [".tsx"]));
            File.WriteAllText(Path.Combine(root, "pyproject.toml"), "");
            Assert.Equal(true, ToolWindows.HasFiles(root, [".py", "pyproject.toml"]));
            Assert.Null(ToolWindows.HasFiles(root, [".rs"], maxEntries: 2));
            Assert.Null(ToolWindows.HasFiles(Path.Combine(root, "missing"), [".py"]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IdleRunsFromTheLastBusySample()
    {
        var activity = new ToolActivity();
        var root = new ProcessRef(10, Boot);
        activity.Record([(root, true)], Boot);
        Assert.Null(activity.IdleFor(root, Boot));
        activity.Record([(root, false)], Boot.AddMinutes(30));
        Assert.Equal(TimeSpan.FromMinutes(30), activity.IdleFor(root, Boot.AddMinutes(30)));
        Assert.False(activity.NeverSeenBusy(root));
        activity.Record([], Boot.AddMinutes(31));
        Assert.Null(activity.IdleFor(root, Boot.AddMinutes(31)));
    }

    [Fact]
    public void SummaryCountsIdleSessions()
    {
        var idleAfter = TimeSpan.FromMinutes(20);
        Assert.Equal("1 session", ToolSummary.Agents("Claude Code", [null], idleAfter));
        Assert.Equal("4 sessions, 3 idle for 40m or more",
            ToolSummary.Agents("Claude Code", [null, TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(55), TimeSpan.FromHours(2)], idleAfter));
        Assert.Equal("2 sessions, all idle for 60m or more",
            ToolSummary.Agents("Codex", [TimeSpan.FromHours(1), TimeSpan.FromHours(3)], idleAfter));
    }

    [Fact]
    public void LinesPutAgentsTogetherAndWarnAboutUnneededServers()
    {
        var shop = TwoWindows().Single(w => w.HostProcess == 110);
        var gaps = new[] { new LanguageGap(shop.Tools.Single(t => t.Label == "Pylance"), shop) };
        var lines = ToolLines.For(shop, gaps, _ => TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(20));
        Assert.Equal(["Pylance", "tsserver", "Claude Code"], lines.Select(l => l.Name));
        Assert.True(lines[0].IsWarning);
        Assert.Contains("Nothing in shop needs it", lines[0].Detail);
        Assert.Equal("Language server", lines[1].Detail);
        Assert.Equal("1 session, idle for 45m", lines[2].Detail);
        Assert.Equal("VS Code · shop", ToolLines.Title(shop));
        // Opened from shop.code-workspace: the switch goes in that file, and only for Pylance.
        Assert.Equal(new PylanceSwitch("/Users/me/code/shop/shop.code-workspace", true, "shop"), lines[0].TurnOff);
        Assert.All(lines.Skip(1), l => Assert.Null(l.TurnOff));
    }

    [Fact]
    public void PylanceCanBeTurnedOffOnlyInAOneFolderWindowThatDoesntNeedIt()
    {
        var shop = TwoWindows().Single(w => w.HostProcess == 110);
        var single = shop with { Roots = [shop.Roots[0]], WorkspaceFile = null };
        var pylance = single.Tools.Single(t => t.Label == "Pylance");
        var tsserver = single.Tools.Single(t => t.Label == "tsserver");
        var gaps = new[] { new LanguageGap(pylance, single), new LanguageGap(tsserver, single) };
        var lines = ToolLines.For(single, gaps, _ => null, TimeSpan.FromMinutes(20));
        Assert.Equal(new PylanceSwitch(shop.Roots[0], false, "frontend"), lines.Single(l => l.Name == "Pylance").TurnOff);
        Assert.Null(lines.Single(l => l.Name == "tsserver").TurnOff);

        var needed = ToolLines.For(single, [], _ => null, TimeSpan.FromMinutes(20));
        Assert.All(needed, l => Assert.Null(l.TurnOff));

        // Unrelated folders and no workspace file: one settings file can't cover them all.
        var unrelated = shop with { WorkspaceFile = null };
        var split = ToolLines.For(unrelated, [new LanguageGap(pylance, unrelated)], _ => null, TimeSpan.FromMinutes(20));
        Assert.Null(split.Single(l => l.Name == "Pylance").TurnOff);
    }

    [Fact]
    public void CopiesOfOneServerAreOneLine()
    {
        var window = new ToolWindow
        {
            Host = "VS Code",
            HostProcess = 7,
            Title = "setup",
            Roots = ["/Users/me/setup"],
            Tools =
            [
                Copy(1, "tsserver", ToolKind.LanguageServer, 7, 300),
                Copy(2, "tsserver", ToolKind.LanguageServer, 7, 275),
                Copy(3, "ESLint", ToolKind.LanguageServer, 7, 120),
            ],
        };
        var lines = ToolLines.For(window, [], _ => null, TimeSpan.FromMinutes(20));
        Assert.Equal(["tsserver", "ESLint"], lines.Select(l => l.Name));
        Assert.Equal("Language server, 2 copies", lines[0].Detail);
        Assert.Equal(575UL << 20, lines[0].MemoryBytes);
        Assert.Equal("Language server", lines[1].Detail);

        // A gap on any copy warns on the line.
        var gapped = ToolLines.For(window, [new LanguageGap(window.Tools[1], window)], _ => null, TimeSpan.FromMinutes(20));
        Assert.True(gapped[0].IsWarning);
        Assert.Contains("Nothing in setup needs it", gapped[0].Detail);
    }

    [Fact]
    public void PylanceCanBeTurnedOffInTheFolderHoldingTheOthers()
    {
        Assert.Equal("/Users/me/setup", ToolLines.ProjectRoot(["/Users/me/setup"]));
        Assert.Equal("/Users/me/setup", ToolLines.ProjectRoot(["/Users/me/setup/frontend", "/Users/me/setup", "/Users/me/setup/api/"]));
        Assert.Equal(@"c:\code\setup", ToolLines.ProjectRoot([@"C:\code\setup\frontend", @"c:\code\setup\"]));
        Assert.Null(ToolLines.ProjectRoot(["/Users/me/setup", "/Users/me/setupold"]));
        Assert.Null(ToolLines.ProjectRoot(["/Users/me/shop/frontend", "/Users/me/shared/api"]));
        Assert.Null(ToolLines.ProjectRoot([]));

        var pylance = Copy(4, "Pylance", ToolKind.LanguageServer, 8, 500);
        var window = new ToolWindow
        {
            Host = "VS Code",
            HostProcess = 8,
            Title = "setup",
            Roots = ["/Users/me/setup/frontend", "/Users/me/setup"],
            Tools = [pylance],
        };
        var lines = ToolLines.For(window, [new LanguageGap(pylance, window)], _ => null, TimeSpan.FromMinutes(20));
        Assert.Equal(new PylanceSwitch("/Users/me/setup", false, "setup"), lines[0].TurnOff);
    }

    [Fact]
    public void AWorkspaceWindowTurnsPylanceOffInItsWorkspaceFile()
    {
        var found = Workspaces();
        Assert.Equal("/Users/me/code/shop/shop.code-workspace", found[^1].File);
        Assert.Null(found[0].File);

        var pylance = Copy(5, "Pylance", ToolKind.LanguageServer, 9, 500);
        var window = new ToolWindow
        {
            Host = "VS Code",
            HostProcess = 9,
            Title = "shop",
            Roots = ["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"],
            Tools = [pylance],
            WorkspaceFile = "/Users/me/code/shop/shop.code-workspace",
        };
        var lines = ToolLines.For(window, [new LanguageGap(pylance, window)], _ => null, TimeSpan.FromMinutes(20));
        Assert.Equal(new PylanceSwitch("/Users/me/code/shop/shop.code-workspace", true, "shop"), lines[0].TurnOff);

        // Build carries the file from the open workspace to the window.
        Assert.Equal("/Users/me/code/shop/shop.code-workspace", TwoWindows().Single(w => w.HostProcess == 110).WorkspaceFile);
        Assert.Null(TwoWindows().Single(w => w.HostProcess == 120).WorkspaceFile);
    }

    [Fact]
    public void ReadsEveryKnownEditorsState()
    {
        var home = Directory.CreateTempSubdirectory("ballast-editors-").FullName;
        try
        {
            var state = Path.Combine(home, "Cursor", "User", "globalStorage");
            Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(state, "storage.json"), Storage);
            Assert.Contains(EditorState.Read(home), w => w.Name == "Job Hunt");
            Assert.Empty(EditorState.Read(Path.Combine(home, "nothing")));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private sealed class WorkspaceComparer : IEqualityComparer<OpenWorkspace>
    {
        public bool Equals(OpenWorkspace? a, OpenWorkspace? b) => a!.Name == b!.Name && a.Roots.SequenceEqual(b.Roots);
        public int GetHashCode(OpenWorkspace w) => w.Name.GetHashCode();
    }
}
