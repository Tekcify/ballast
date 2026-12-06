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
            Assert.True(app.Match.Mac.Count + app.Match.Windows.Count > 0, $"{app.Id} has no match pattern");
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
        // An app with no Windows patterns is Mac-only, so its links name Mac rules.
        var links = Sheet.Apps.Where(a => a.Match.Windows.Count > 0).SelectMany(a => a.Storage.Select(s => (a.Id, Title: s)));
        Assert.All(links, link => Assert.True(titles.Contains(link.Title), $"{link.Id} links to \"{link.Title}\", which no Windows rule has"));
    }

    [Fact]
    public void LinkedRulesAreOnlyClearedWithTheirAppQuit()
    {
        var targets = CleanupTarget.All(KnownFolders.ForHome(@"C:\Users\me"));
        foreach (var app in Sheet.Apps.Where(a => a.Match.Windows.Count > 0))
        {
            foreach (var title in app.Storage)
            {
                var target = targets.Single(t => t.Title == title);
                Assert.Equal(Risk.Review, target.Risk);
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
}
