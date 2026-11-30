namespace Ballast.Core.Tests;

public class BatteryTests
{
    [Fact]
    public void ReadsPowerStatus()
    {
        var r = BatteryReading.FromPowerStatus(0, 1, 82, 8040);
        Assert.NotNull(r);
        Assert.Equal(82, r.Percent);
        Assert.Equal(BatteryState.OnBattery, r.State);
        Assert.Equal(134, r.MinutesRemaining);
    }

    [Fact]
    public void DesktopsAndUnknownLevelsHaveNoReading()
    {
        Assert.Null(BatteryReading.FromPowerStatus(1, 128, 255, -1));
        Assert.Null(BatteryReading.FromPowerStatus(1, 255, 255, -1));
        Assert.Null(BatteryReading.FromPowerStatus(1, 1, 255, -1));
    }

    [Fact]
    public void StatesFollowThePowerFlags()
    {
        Assert.Equal(BatteryState.Charging, BatteryReading.FromPowerStatus(1, 8, 50, -1)!.State);
        Assert.Equal(BatteryState.PluggedIn, BatteryReading.FromPowerStatus(1, 1, 90, -1)!.State);
        Assert.Equal(BatteryState.Full, BatteryReading.FromPowerStatus(1, 1, 100, -1)!.State);
        Assert.Null(BatteryReading.FromPowerStatus(1, 1, 50, -1)!.MinutesRemaining);
    }

    [Fact]
    public void HealthComesFromCapacityAndWearNeedsService()
    {
        var ok = new BatteryReading(80, false, false, FullChargeMilliwattHours: 47_000, DesignMilliwattHours: 50_000);
        Assert.Equal(94, ok.HealthPercent);
        Assert.False(ok.NeedsService);
        var worn = ok with { FullChargeMilliwattHours = 38_000 };
        Assert.True(worn.NeedsService);
        Assert.Null((ok with { DesignMilliwattHours = null }).HealthPercent);
    }

    [Fact]
    public void HistoryKeepsOnePointAMinute()
    {
        var h = new BatteryHistory();
        var r = new BatteryReading(50, false, false);
        var t = DateTime.UtcNow;
        h.Record(r, t);
        h.Record(r, t.AddSeconds(20));
        h.Record(r, t.AddSeconds(61));
        Assert.Equal(2, h.Points.Count);
    }
}

public class AppEntryTests
{
    private static Dictionary<string, object?> Values(params (string, object?)[] pairs) =>
        pairs.ToDictionary(p => p.Item1, p => p.Item2);

    [Fact]
    public void ReadsARegularApp()
    {
        var app = AppEntries.FromRegistry("Notable", Values(
            ("DisplayName", "Notable"), ("DisplayVersion", "1.2"), ("Publisher", "Acme"),
            ("EstimatedSize", 2048), ("InstallDate", "20260301"),
            ("UninstallString", "\"C:\\Program Files\\Notable\\unins000.exe\"")));
        Assert.NotNull(app);
        Assert.Equal(2048UL * 1024, app.Bytes);
        Assert.Equal(new DateTime(2026, 3, 1), app.Installed);
        Assert.Null(app.LockedReason);
    }

    [Theory]
    [InlineData("SystemComponent", 1)]
    [InlineData("ParentKeyName", "Office")]
    [InlineData("ReleaseType", "Security Update")]
    public void SkipsSystemPartsAndUpdates(string key, object value)
    {
        Assert.Null(AppEntries.FromRegistry("x", Values(("DisplayName", "Thing"), (key, value))));
    }

    [Fact]
    public void SkipsKbPatchesAndNamelessEntries()
    {
        Assert.Null(AppEntries.FromRegistry("x", Values(("DisplayName", "KB5012345"))));
        Assert.Null(AppEntries.FromRegistry("x", Values(("UninstallString", "x.exe"))));
    }

    [Fact]
    public void LocksVendorManagedAndUnremovableApps()
    {
        var edr = AppEntries.FromRegistry("x", Values(("DisplayName", "CrowdStrike Sensor"), ("UninstallString", "x.exe")));
        Assert.Equal("Use the vendor's own uninstaller", edr!.LockedReason);
        var none = AppEntries.FromRegistry("x", Values(("DisplayName", "Mystery")));
        Assert.Equal("No uninstaller is registered", none!.LockedReason);
    }

    [Fact]
    public void SharedRuntimesCarryAWarning()
    {
        var app = AppEntries.FromRegistry("x", Values(
            ("DisplayName", "Microsoft Visual C++ 2022 Redistributable"), ("UninstallString", "MsiExec.exe /X{ABC}")));
        Assert.Equal("Other apps may depend on this", app!.Caution);
        Assert.Null(app.LockedReason);
    }

    [Theory]
    [InlineData("MsiExec.exe /X{ABC-123}", true)]
    [InlineData("\"C:\\Program Files\\A & B\\unins.exe\" /silent", true)]
    [InlineData("a.exe && del /s C:\\", false)]
    [InlineData("a.exe | b.exe", false)]
    [InlineData("a.exe > out.txt", false)]
    [InlineData("\"unterminated.exe", false)]
    [InlineData("", false)]
    public void ScreensUninstallCommands(string command, bool safe) =>
        Assert.Equal(safe, UninstallCommand.IsSafe(command));

    [Fact]
    public void ListFiltersSortsAndDedupes()
    {
        InstalledApp Make(string name, ulong bytes, DateTime? at = null) =>
            new(name, name, "1", "P", null, bytes, at, "x.exe", null, null, null);
        var apps = new[] { Make("Alpha", 10), Make("Beta", 30, new DateTime(2026, 1, 1)), Make("Gamma", 20, new DateTime(2026, 6, 1)) };
        Assert.Equal(["Beta", "Gamma", "Alpha"], AppList.Visible(apps, "", AppList.Sort.Size).Select(a => a.Name));
        Assert.Equal(["Gamma", "Beta", "Alpha"], AppList.Visible(apps, "", AppList.Sort.Recent).Select(a => a.Name));
        Assert.Equal(["Alpha"], AppList.Visible(apps, "alp", AppList.Sort.Name).Select(a => a.Name));
        Assert.Single(AppList.Dedupe([Make("Alpha", 5), Make("alpha", 9)]));
    }
}

public class AnalyzeTests
{
    private const string Profile = @"C:\Users\me";

    private static DiskNode Node(string name, ulong size, bool dir = false, params DiskNode[] kids) =>
        new(name, size, dir, 0, kids);

    [Fact]
    public void SmallChildrenFoldIntoOneBucket()
    {
        var kids = DiskAnalyzer.Prune([Node("big", 900_000_000), Node("a", 10_000_000), Node("b", 5_000_000)], 1);
        Assert.Equal(2, kids.Count);
        Assert.True(kids[1].IsOther);
        Assert.Equal(2, kids[1].Other);
        Assert.Equal(15_000_000UL, kids[1].Size);
    }

    [Fact]
    public void TheDeepestLevelCollapsesEverything()
    {
        var kids = DiskAnalyzer.Prune([Node("x", 900_000_000), Node("y", 800_000_000)], DiskAnalyzer.MaxDepth);
        Assert.Single(kids);
        Assert.Equal(1_700_000_000UL, kids[0].Size);
    }

    [Fact]
    public void RemovingAnItemFixesEveryAncestorSize()
    {
        var root = Node("Home", 1000, true,
            Node("code", 700, true, Node("app", 600, true), Node("note", 100)),
            Node("misc", 300));
        var (next, removed) = DiskAnalyzer.Remove(root, ["code", "app"]);
        Assert.Equal(600UL, removed);
        Assert.Equal(400UL, next.Size);
        Assert.Equal(100UL, next.Children[0].Size);
        Assert.Equal(["note"], next.Children[0].Children.Select(c => c.Name));
        Assert.Equal(0UL, DiskAnalyzer.Remove(next, ["nope"]).Removed);
    }

    [Theory]
    [InlineData(@"C:\Users\me\Documents")]
    [InlineData(@"C:\Users\me\Downloads")]
    [InlineData(@"C:\Users\me\AppData")]
    [InlineData(@"C:\Users\me\AppData\Roaming")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft")]
    [InlineData(@"C:\Users\me\AppData\Local\Packages")]
    [InlineData(@"C:\Users\me\.ssh")]
    [InlineData(@"C:\Users\me\.claude")]
    [InlineData(@"C:\Users\me\NTUSER.DAT")]
    [InlineData(@"C:\Users\me")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Users\me\a\..\b")]
    public void EssentialAndSystemLocationsCannotBeRecycled(string path) =>
        Assert.NotNull(RecycleGuard.Refusal(path, Profile, _ => FileAttributes.Directory));

    [Fact]
    public void OrdinaryProjectsAreAllowedButLinksAndMissingPathsAreNot()
    {
        Assert.Null(RecycleGuard.Refusal(@"C:\Users\me\code\big-project", Profile, _ => FileAttributes.Directory));
        Assert.Equal("It is a link", RecycleGuard.Refusal(@"C:\Users\me\code\link", Profile, _ => FileAttributes.ReparsePoint));
        Assert.Equal("It is already gone", RecycleGuard.Refusal(@"C:\Users\me\code\gone", Profile, _ => null));
    }
}
