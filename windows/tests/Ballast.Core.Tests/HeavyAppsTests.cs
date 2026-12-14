namespace Ballast.Core.Tests;

public class HeavyAppsTests
{
    private static readonly HeavyAppsSheet Sheet = HeavyApps.Sheet;

    [Fact]
    public void TheSheetLoadsWithUniqueApps()
    {
        Assert.True(Sheet.Version >= 1);
        Assert.NotEmpty(Sheet.Apps);
        Assert.Empty(Sheet.Apps.GroupBy(a => a.Id).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.All(Sheet.Apps, app =>
        {
            Assert.False(string.IsNullOrWhiteSpace(app.Id));
            Assert.False(string.IsNullOrWhiteSpace(app.Name));
            Assert.True(app.Match.Mac.Count + app.Match.Windows.Count + app.Match.Web.Count > 0, $"{app.Id} has no match pattern");
            Assert.DoesNotContain(app.Match.Windows, string.IsNullOrWhiteSpace);
        });
    }

    [Fact]
    public void TipsAreShowOrKnowAndShowTipsHaveATitle()
    {
        foreach (var tip in Sheet.Apps.SelectMany(a => a.Tips))
        {
            Assert.Contains(tip.Kind, new[] { "show", "know" });
            if (tip.Kind == "show") Assert.False(string.IsNullOrWhiteSpace(tip.Title));
            else Assert.False(string.IsNullOrWhiteSpace(tip.Text));
        }
    }

    [Fact]
    public void EveryWindowsStorageLinkIsAWindowsRule()
    {
        var titles = CleanupTarget.All(KnownFolders.ForHome(@"C:\Users\me"), includeDependencies: true)
            .Select(t => t.Title)
            .ToHashSet(StringComparer.Ordinal);
        // Every rule confirmed for Windows must exist here; one confirmed only for the Mac names a Mac rule.
        var links = Sheet.Apps.SelectMany(a => HeavyApps.WindowsStorage(a).Select(s => (a.Id, Title: s)));
        Assert.All(links, link => Assert.True(titles.Contains(link.Title), $"{link.Id} confirms \"{link.Title}\" for Windows, which no Windows rule has"));
    }

    [Fact]
    public void UnconfirmedTipsAndFixesStayHiddenOnWindows()
    {
        foreach (var app in Sheet.Apps)
        {
            Assert.All(HeavyApps.WindowsTips(app), t => Assert.True(t.Checked.ContainsKey("windows"), $"{app.Id} shows an unconfirmed tip"));
        }
        // Camera Raw's Windows folder name is still to confirm, so Photoshop offers no fix on Windows yet.
        var photoshop = Sheet.Apps.Single(a => a.Id == "photoshop");
        Assert.Empty(HeavyApps.WindowsStorage(photoshop));
        Assert.Equal("1.5", photoshop.Since);
    }

    [Fact]
    public void LinkedRulesAreOnlyClearedWithTheirAppQuit()
    {
        var targets = CleanupTarget.All(KnownFolders.ForHome(@"C:\Users\me"));
        foreach (var app in Sheet.Apps.Where(a => a.Match.Windows.Count > 0))
        {
            foreach (var title in HeavyApps.WindowsStorage(app))
            {
                var target = targets.Single(t => t.Title == title);
                Assert.Equal(Risk.Review, target.Risk);
                // Old versions' caches belong to IDE versions that are not the newest, so
                // they need no hold; the newest version's caches are never offered.
                if (title == "Old versions' caches") continue;
                // Every Windows pattern of a linked app must hold the rule, so it is never cleared under the app.
                Assert.All(app.Match.Windows, pattern => Assert.Contains(pattern, target.HeldWhileRunning));
            }
        }
    }

    [Fact]
    public void CheckupLinksAreLinesTheWindowsCheckupMakes()
    {
        var ids = new[]
        {
            Checkup.Docker(null, 0, 1, wsl: false).Id,
            Checkup.Chrome(null, installed: false).Id,
            Checkup.Node(null, installed: false).Id,
        };
        Assert.All(Sheet.Apps.SelectMany(a => a.Checkup), id => Assert.Contains(id, ids));
        Assert.Contains(Sheet.Apps, a => a.Checkup.Count > 0);
    }

    [Fact]
    public void FindsRunningAppsByPathOrName()
    {
        var found = HeavyApps.Find(new[]
        {
            new RawProcess { ImageName = "Photoshop.exe", ExecutablePath = @"C:\Program Files\Adobe\Adobe Photoshop 2026\Photoshop.exe" },
            new RawProcess { ImageName = "notepad.exe", ExecutablePath = @"C:\Windows\System32\notepad.exe" },
        });
        Assert.Equal(["photoshop"], found.Select(a => a.Id));

        Assert.Empty(HeavyApps.Find(new[] { new RawProcess { ImageName = "notepad.exe", ExecutablePath = @"C:\Windows\notepad.exe" } }));
        Assert.Equal(["photoshop"], HeavyApps.Find(new[] { new RawProcess { ImageName = "PHOTOSHOP.EXE" } }).Select(a => a.Id));
        Assert.Equal(["premiere"], HeavyApps.Find(new[]
        {
            new RawProcess { ImageName = "Adobe Premiere Pro.exe", ExecutablePath = @"C:\Program Files\Adobe\Adobe Premiere Pro 2026\Adobe Premiere Pro.exe" },
        }).Select(a => a.Id));
        Assert.Equal(["unity"], HeavyApps.Find(new[]
        {
            new AppGroup { Id = "x", Name = "Unity Hub", ProcessName = "Unity Hub" },
        }).Select(a => a.Id));
    }

    [Fact]
    public void AnAppRunningTwiceIsFoundOnce()
    {
        var path = @"C:\Program Files\Adobe\Adobe Photoshop 2026\Photoshop.exe";
        var found = HeavyApps.Find(new[]
        {
            new RawProcess { Pid = 1, ImageName = "Photoshop.exe", ExecutablePath = path },
            new RawProcess { Pid = 2, ImageName = "Photoshop.exe", ExecutablePath = path },
        });
        Assert.Single(found);
    }

    private static AppGroup Group(string name, string? path, double gb) => new()
    {
        Id = name, Name = name, ProcessName = name, ExecutablePath = path,
        MemoryBytes = (ulong)(gb * 1024 * 1024 * 1024),
    };

    private static CleanupItem Item(string title, ulong bytes) => new()
    {
        Path = @"C:\cache\" + title, Title = title, Category = "Caches", Reason = "test", SizeBytes = bytes,
    };

    [Fact]
    public void RunningListsEachAppOnceBiggestFirst()
    {
        var groups = new[]
        {
            Group("Teams", @"C:\Program Files\WindowsApps\MSTeams_8wekyb3d8bbwe\ms-teams.exe", 1),
            Group("Photoshop", @"C:\Program Files\Adobe\Adobe Photoshop 2026\Photoshop.exe", 6),
            Group("notepad", @"C:\Windows\System32\notepad.exe", 0.1),
        };
        var running = HeavyApps.Running(groups);
        // Photoshop has nothing confirmed on Windows yet, so its row waits.
        Assert.Equal(new[] { "teams" }, running.Select(r => r.App.Id));
        Assert.Equal("Teams", running[0].Group.Name);
    }

    [Fact]
    public void ARowWaitsUntilTheAppOrOneOfItsFixesIsConfirmed()
    {
        foreach (var app in HeavyApps.Sheet.Apps)
            Assert.Equal(app.Checked.ContainsKey("windows") || HeavyApps.WindowsStorage(app).Count > 0, HeavyApps.ShownOnWindows(app));
        var premiere = HeavyApps.Sheet.Apps.Single(a => a.Id == "premiere");
        Assert.True(HeavyApps.ShownOnWindows(premiere), "its media cache fix is confirmed on Windows");
        // A hidden entry still claims its app, so nothing else is listed in its place.
        var groups = new[] { Group("Photoshop", @"C:\Program Files\Adobe\Adobe Photoshop 2026\Photoshop.exe", 6) };
        Assert.Empty(HeavyApps.Running(groups));
    }

    [Fact]
    public void CachesAddUpMatchingRulesAndDropEmptyOnes()
    {
        var premiere = Sheet.Apps.Single(a => a.Id == "premiere");
        var caches = HeavyApps.Caches(premiere, [Item("Media cache files", 5UL << 30), Item("Media cache database", 0), Item("Other", 9)]);
        Assert.Equal(new[] { new HeavyAppCache("Media cache files", 5UL << 30) }, caches);
        Assert.StartsWith("Media cache files 5", HeavyApps.Glance(premiere, caches));
        Assert.Equal($"Quit {premiere.Name}, then clear it in Storage.", HeavyApps.StorageNote(premiere, caches, scanned: true));
        Assert.Equal("Scan Storage to see how big its caches are.", HeavyApps.StorageNote(premiere, caches, scanned: false));
        Assert.Equal("Its caches are empty right now.", HeavyApps.StorageNote(premiere, [], scanned: true));
    }

    [Fact]
    public void WindowsTipsSkipMacOnlySettings()
    {
        foreach (var app in Sheet.Apps)
            Assert.All(HeavyApps.WindowsTips(app), t => Assert.True(t.Kind == "know" || !string.IsNullOrEmpty(t.Windows)));
        // Nothing to clear and no tips: the glance falls back to the app's field.
        Assert.Equal("Code", HeavyApps.Glance(Sheet.Apps.Single(a => a.Id == "docker-desktop"), []));
    }

    [Fact]
    public void OnlyRowsUsingAGigabyteOrMoreAreHeavy()
    {
        Assert.Equal(1UL << 30, HeavyApps.FloorBytes);
        Assert.True(HeavyApps.IsHeavy(1UL << 30));
        Assert.True(HeavyApps.IsHeavy(3UL << 30));
        Assert.False(HeavyApps.IsHeavy((1UL << 30) - 1));
        Assert.False(HeavyApps.IsHeavy(0));
    }
}
