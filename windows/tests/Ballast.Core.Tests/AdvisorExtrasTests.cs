namespace Ballast.Core.Tests;

public class AdvisorExtrasTests
{
    private const ulong GB = 1UL << 30;
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static AppGroup Group(string name, double gb, bool app = true) => new()
    {
        Id = name.ToLowerInvariant(),
        Name = name,
        ProcessName = name,
        ExecutablePath = $@"C:\Program Files\{name}\{name}.exe",
        Pids = [1, 2],
        Processes = [new ProcessRef(1, Now.AddHours(-1)), new ProcessRef(2, Now.AddHours(-1))],
        MemoryBytes = (ulong)(gb * GB),
        IsRunningApp = app,
    };

    private static AdvisorInput Input(
        IReadOnlyList<AppGroup> groups, GrowthTracker? growth = null, DiskSample? disk = null, DiskForecast? forecast = null) => new()
    {
        Memory = new MemorySample { TotalBytes = 32 * GB, AvailableBytes = 12 * GB, CommitBytes = 16 * GB, CommitLimitBytes = 48 * GB },
        Groups = groups,
        Growth = growth ?? new GrowthTracker(),
        Disk = disk,
        DiskForecast = forecast,
    };

    [Fact]
    public void BigAppsGetAQuitThatMakeRoomCanUse()
    {
        var advice = Assert.Single(Advisor.Advise(Input([Group("Chrome", 8)]), new Settings(), Now));
        Assert.Equal(AdviceKind.Quit, advice.Kind);
        Assert.True(advice.IsAppTarget);
        Assert.False(advice.HoldsLiveState);
    }

    [Fact]
    public void IgnoredAppsAreNeverSuggested()
    {
        var settings = new Settings();
        settings.SetIgnored("chrome", true);
        Assert.Empty(Advisor.Advise(Input([Group("Chrome", 8)]), settings, Now));
        settings.SetIgnored("CHROME", false);
        Assert.Empty(settings.IgnoredApps);
    }

    [Fact]
    public void LeakingWindowedAppsGetARestartInsteadOfAQuit()
    {
        var growth = new GrowthTracker();
        for (var step = 0; step < 8; step++) growth.Record([Group("Chrome", 2 + step * 0.3)], Now.AddSeconds(step * 15));
        var advice = Assert.Single(Advisor.Advise(Input([Group("Chrome", 4.1)], growth), new Settings(), Now));
        Assert.Equal(AdviceKind.Restart, advice.Kind);
        Assert.Equal(@"C:\Program Files\Chrome\Chrome.exe", advice.RestartPath);
        Assert.True(advice.IsAppTarget);
    }

    [Fact]
    public void LeakingBackgroundToolsAreQuitNotRestarted()
    {
        var growth = new GrowthTracker();
        for (var step = 0; step < 8; step++) growth.Record([Group("node", 2 + step * 0.3, app: false)], Now.AddSeconds(step * 15));
        var advice = Assert.Single(Advisor.Advise(Input([Group("node", 4.1, app: false)], growth), new Settings(), Now));
        Assert.Equal(AdviceKind.Quit, advice.Kind);
        Assert.Null(advice.RestartPath);
    }

    [Fact]
    public void GrowingDevServersGetTheirTip()
    {
        var growth = new GrowthTracker();
        for (var step = 0; step < 8; step++) growth.Record([Group("Next.js", 2 + step * 0.3, app: false)], Now.AddSeconds(step * 15));
        var advice = Assert.Single(Advisor.Advise(Input([Group("Next.js", 4.1, app: false)], growth), new Settings(), Now));
        Assert.Contains("NODE_OPTIONS=--max-old-space-size", advice.Detail);
    }

    [Fact]
    public void DevServersThatOnlyRunBigGetNoTip()
    {
        var advice = Assert.Single(Advisor.Advise(Input([Group("Next.js", 8, app: false)]), new Settings(), Now));
        Assert.DoesNotContain("NODE_OPTIONS", advice.Detail);
    }

    [Fact]
    public void LiveStateAppsAreFlaggedSoMakeRoomSkipsThem()
    {
        var advice = Assert.Single(Advisor.Advise(Input([Group("vmmem", 8, app: false)]), new Settings(), Now));
        Assert.True(advice.HoldsLiveState);
    }

    [Fact]
    public void DiskForecastShowsUpTwoWeeksOutAndWarnsInTheLastDays()
    {
        var disk = new DiskSample(500 * GB, 50 * GB);
        var soon = Assert.Single(Advisor.Advise(Input([], disk: disk, forecast: new DiskForecast(10.0 * GB, 5)), new Settings(), Now));
        Assert.Equal("disk-forecast", soon.Id);
        Assert.Equal(Severity.Info, soon.Severity);
        Assert.Equal(AdviceKind.OpenStorage, soon.Kind);
        Assert.Equal("Disk fills up in about 5 days at this rate", soon.Headline);

        var imminent = Assert.Single(Advisor.Advise(Input([], disk: disk, forecast: new DiskForecast(20.0 * GB, 2.5)), new Settings(), Now));
        Assert.Equal(Severity.Warning, imminent.Severity);
    }

    [Fact]
    public void DiskForecastStaysQuietWhenFarAway()
    {
        var disk = new DiskSample(500 * GB, 90 * GB);
        Assert.Empty(Advisor.Advise(Input([], disk: disk, forecast: new DiskForecast(GB, 90)), new Settings(), Now));
    }

    [Fact]
    public void LowDiskAdviceWinsOverTheForecast()
    {
        var disk = new DiskSample(500 * GB, 4 * GB);
        var ids = Advisor.Advise(Input([], disk: disk, forecast: new DiskForecast(GB, 3)), new Settings(), Now).Select(a => a.Id);
        Assert.Equal(["disk"], ids);
    }

    [Fact]
    public void SettingsKeepTheIgnoreListAndTrayStyle()
    {
        var path = Path.Combine(Path.GetTempPath(), "ballast-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new Settings { TrayStyle = TrayStyle.Graph };
            settings.SetIgnored("Slack", true);
            settings.Save(path);
            var loaded = Settings.Load(path);
            Assert.Equal(TrayStyle.Graph, loaded.TrayStyle);
            Assert.True(loaded.IsIgnored("slack"));
            Assert.Contains("\"Graph\"", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
