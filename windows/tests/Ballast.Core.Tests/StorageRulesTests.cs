namespace Ballast.Core.Tests;

public class StorageGuardScopeTests
{
    private const string Home = @"C:\Users\scope";
    private static readonly KnownFolders Folders = KnownFolders.ForHome(Home);

    private static DeletionGuard Guard() =>
        new(Home, CleanupTarget.All(Folders, includeDependencies: true), _ => false);

    [Fact]
    public void AntigravityConversationFilesAreAllowedButNothingElseInGemini()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\.gemini\antigravity\brain\07455120-dec0"));
        Assert.NotNull(guard.Rejection(Home + @"\.gemini\antigravity\brain"));
        Assert.NotNull(guard.Rejection(Home + @"\.gemini\antigravity\conversations\x"));
        Assert.NotNull(guard.Rejection(Home + @"\.gemini\oauth_creds.json"));
    }

    [Fact]
    public void ClaudeCodeSessionsAreOnlyMeasured()
    {
        var guard = Guard();
        Assert.Equal("inside .claude, which Ballast never deletes from", guard.Rejection(Home + @"\.claude\projects"));
        Assert.Equal("inside .claude, which Ballast never deletes from", guard.Rejection(Home + @"\.claude\projects\C--code"));
        Assert.Equal(Risk.ReportOnly, CleanupTarget.All(Folders, includeDependencies: true).Single(t => t.Title == "Session history").Risk);
    }

    [Fact]
    public void CodexScratchIsAllowedButItsHistoryIsNot()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\.codex\generated_images\thread-1"));
        Assert.Null(guard.Rejection(Home + @"\.codex\visualizations\thread-1"));
        Assert.Null(guard.Rejection(Home + @"\.codex\tmp\task-1"));
        Assert.Equal("inside .codex, which Ballast never deletes from", guard.Rejection(Home + @"\.codex\sessions\2026"));
        Assert.Equal("inside .codex, which Ballast never deletes from", guard.Rejection(Home + @"\.codex\generated_images"));
        Assert.Equal("inside .codex, which Ballast never deletes from", guard.Rejection(Home + @"\.codex\memories\x"));
    }

    [Fact]
    public void ForbiddenFoldersAreCheckedFromTheExplicitBase()
    {
        var guard = Guard();
        Assert.Equal("inside .git, which Ballast never deletes from", guard.Rejection(Home + @"\.codex\tmp\.git"));
        Assert.Equal("inside .ssh, which Ballast never deletes from", guard.Rejection(Home + @"\.lmstudio\models\.ssh\x"));
    }

    [Fact]
    public void CodexTaskWorkFoldersAreAllowedButOutputsStay()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\Documents\Codex\2026-10-26\task\work"));
        Assert.Equal("inside Documents, which Ballast never deletes from", guard.Rejection(Home + @"\Documents\Codex\2026-10-26\task\outputs"));
        Assert.Equal("inside Documents, which Ballast never deletes from", guard.Rejection(Home + @"\Documents\Codex\2026-10-26\task"));
        Assert.Equal("inside Documents, which Ballast never deletes from", guard.Rejection(Home + @"\Documents\Codex\2026-10-26\task\work\.git\work"));
    }

    [Fact]
    public void ProjectBuildFoldersNeedTheirPlatformParent()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\code\app\android\app\build"));
        Assert.Null(guard.Rejection(Home + @"\code\app\android\app\.cxx"));
        Assert.Null(guard.Rejection(Home + @"\code\app\android\.gradle"));
        Assert.Null(guard.Rejection(Home + @"\code\crate\target"));
        Assert.Null(guard.Rejection(Home + @"\code\web\node_modules"));
        Assert.Equal("not a path Ballast knows how to clean", guard.Rejection(Home + @"\code\app\build"));
        Assert.Equal("not a path Ballast knows how to clean", guard.Rejection(Home + @"\code\app\ios\build"));
        Assert.Equal("inside Desktop, which Ballast never deletes from", guard.Rejection(Home + @"\Desktop\app\android\app\build"));
    }

    [Fact]
    public void AppWebCachesAreScopedToRoamingAppData()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\AppData\Roaming\Cursor\CachedData"));
        Assert.Null(guard.Rejection(Home + @"\AppData\Roaming\Code\Code Cache"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(Home + @"\AppData\Roaming\Cursor"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(Home + @"\AppData\Roaming\Cursor\User\globalStorage"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(Home + @"\AppData\Local\Cursor\Cache"));
        Assert.Equal("not a path Ballast knows how to clean", guard.Rejection(Home + @"\code\Cache"));
    }

    [Fact]
    public void EmulatorsAndSystemImagesHaveExactShapes()
    {
        var guard = Guard();
        var sdk = Home + @"\AppData\Local\Android\Sdk";
        Assert.Null(guard.Rejection(Home + @"\.android\avd\Pixel_8.avd"));
        Assert.Null(guard.Rejection(Home + @"\.android\avd\Pixel_8.ini"));
        Assert.Equal("not a path Ballast knows how to clean", guard.Rejection(Home + @"\.android\avd\Pixel_8.avd\snapshots"));
        Assert.Null(guard.Rejection(sdk + @"\system-images\android-34\google_apis\x86_64"));
        Assert.Null(guard.Rejection(sdk + @"\ndk\26.1.10909125"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(sdk + @"\system-images\android-34"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(sdk + @"\platforms\android-35"));
    }

    [Fact]
    public void SystemImagesFollowACustomSdk()
    {
        var folders = KnownFolders.ForHome(Home) with { AndroidSdk = Home + @"\dev\android-sdk" };
        var guard = new DeletionGuard(Home, CleanupTarget.All(folders, true), _ => false);
        Assert.Null(guard.Rejection(Home + @"\dev\android-sdk\system-images\android-34\google_apis\x86_64"));
        Assert.Equal("inside AppData, which Ballast never deletes from",
            guard.Rejection(Home + @"\AppData\Local\Android\Sdk\system-images\android-34\google_apis\x86_64"));
    }

    [Fact]
    public void AndroidSdkComesFromTheEnvironmentWhenSet()
    {
        var local = Home + @"\AppData\Local";
        Assert.Equal(local + @"\Android\Sdk", KnownFolders.ResolveAndroidSdk(local, _ => null));
        Assert.Equal(@"D:\Android\sdk", KnownFolders.ResolveAndroidSdk(local, n => n == "ANDROID_HOME" ? @"D:\Android\sdk\" : null));
        Assert.Equal(@"E:\sdk", KnownFolders.ResolveAndroidSdk(local, n => n == "ANDROID_SDK_ROOT" ? "\"E:\\sdk\"" : null));
        Assert.Equal(local + @"\Android\Sdk", KnownFolders.ResolveAndroidSdk(local, _ => "relative\\sdk"));
    }

    [Fact]
    public void LocalModelsAreOneFolderPerModel()
    {
        var guard = Guard();
        Assert.Null(guard.Rejection(Home + @"\.lmstudio\models\lmstudio-community\Qwen3-8B-GGUF"));
        Assert.Equal("not a path Ballast knows how to clean", guard.Rejection(Home + @"\.lmstudio\models\lmstudio-community"));
    }

    [Fact]
    public void KeptTargetsAreNeverDeletable()
    {
        var guard = Guard();
        Assert.NotNull(guard.Rejection(Home + @"\.ollama\models"));
        Assert.NotNull(guard.Rejection(Home + @"\AppData\Roaming\Code\User\globalStorage"));
        Assert.NotNull(guard.Rejection(Home + @"\AppData\Roaming\Apple Computer\MobileSync\Backup\device"));
    }

    [Fact]
    public void CachesTheGuardWouldRefuseAreShownButNeverOffered()
    {
        var guard = Guard();
        var refused = guard.Offer(Risk.Safe, "r", Home + @"\Documents\web\.next");
        Assert.Equal(Risk.ReportOnly, refused.Risk);
        Assert.Equal("Inside Documents.", refused.Reason);

        var allowed = guard.Offer(Risk.Safe, "r", Home + @"\code\web\.next");
        Assert.Equal(Risk.Safe, allowed.Risk);
        Assert.Equal("r", allowed.Reason);

        var kept = guard.Offer(Risk.ReportOnly, "yours", Home + @"\Downloads");
        Assert.Equal(Risk.ReportOnly, kept.Risk);
        Assert.Equal("yours", kept.Reason);
    }

    [Fact]
    public void TargetsSortIntoGroups()
    {
        var targets = CleanupTarget.All(Folders, includeDependencies: true);
        Assert.Equal(StorageGroup.Builds, targets.Single(t => t.Title == "Next.js build").Group);
        Assert.Equal(StorageGroup.Dependencies, targets.Single(t => t.Title == "node_modules").Group);
        Assert.Equal(StorageGroup.Devices, targets.Single(t => t.Title == "Emulators").Group);
        Assert.Equal(StorageGroup.Ai, targets.Single(t => t.Title == "Task scratch").Group);
        Assert.Equal(StorageGroup.Files, targets.Single(t => t.Title == "Recycle Bin").Group);
        Assert.DoesNotContain(CleanupTarget.All(Folders), t => t.Group == StorageGroup.Dependencies);
    }
}

public class StoragePlanningTests
{
    private sealed record Entry(string Path, bool Selectable);

    [Fact]
    public void NestedPathsCollapseIntoTheirClearableParent()
    {
        var entries = new List<Entry>
        {
            new(@"C:\h\code\web\.next\cache", true),
            new(@"C:\h\code\web\.next", true),
            new(@"C:\h\Downloads", false),
            new(@"C:\h\Downloads\app\node_modules", true),
            new(@"C:\h\code\webapp", true),
        };
        var kept = ScanPlanning.Outermost(entries, e => e.Path, e => e.Selectable).Select(e => e.Path);
        Assert.Equal([@"C:\h\code\web\.next", @"C:\h\Downloads", @"C:\h\Downloads\app\node_modules", @"C:\h\code\webapp"], kept);
    }

    [Fact]
    public void SearchMatchesAreClassifiedByNameOrPathSuffix()
    {
        string[] patterns = [@"android\app\build", @"android\.gradle", ".next", "node_modules"];
        Assert.Equal(@"android\app\build", ScanPlanning.Classify(@"C:\h\x\android\app\build", patterns));
        Assert.Equal(@"android\.gradle", ScanPlanning.Classify(@"C:\h\x\android\.gradle", patterns));
        Assert.Equal(".next", ScanPlanning.Classify(@"C:\h\x\web\.NEXT", patterns));
        Assert.Null(ScanPlanning.Classify(@"C:\h\x\build", patterns));
        Assert.Null(ScanPlanning.Classify(@"C:\h\.gradle", patterns));
    }

    [Fact]
    public void ProjectRootIsTheNearestRepository()
    {
        var home = @"C:\Users\me";
        var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Users\me\work\shop\.git" };
        bool Exists(string path) => repos.Contains(path);

        Assert.Equal(@"C:\Users\me\work\shop", ProjectActivity.ProjectRoot(@"C:\Users\me\work\shop\mobile\android\app", home, Exists));
        Assert.Equal(@"C:\Users\me\loose", ProjectActivity.ProjectRoot(@"C:\Users\me\loose\app\android", home, Exists));
        Assert.Equal(@"C:\Users\me\loose\web", ProjectActivity.ProjectRoot(@"C:\Users\me\loose\web", home, Exists));
    }

    [Fact]
    public void RecentWorkIgnoresAssistantFilesAndDependencies()
    {
        var root = Path.Combine(Path.GetTempPath(), "ballast-activity-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "node_modules", "pkg"));
        try
        {
            var now = DateTime.UtcNow;
            var old = now.AddDays(-40);
            var index = Path.Combine(root, "index.ts");
            File.WriteAllText(index, "");
            File.SetLastWriteTimeUtc(index, old);
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), "");
            File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "index.js"), "");

            Assert.False(new ProjectActivity(root, 10, now).IsActive(root));

            File.WriteAllText(Path.Combine(root, "app.ts"), "");
            Assert.True(new ProjectActivity(root, 10, now).IsActive(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

public class DeviceInventoryTests
{
    [Fact]
    public void EmulatorConfigAndImageUsage()
    {
        var config = DeviceInventory.ParseConfig("hw.device.name=pixel_8\r\nimage.sysdir.1 = system-images\\android-34\\google_apis_playstore\\x86_64\\\r\n");
        Assert.Equal(@"system-images\android-34\google_apis_playstore\x86_64\", config["image.sysdir.1"]);
        Assert.Equal(@"system-images\android-34\google_apis_playstore\x86_64", DeviceInventory.ImageKey(config["image.sysdir.1"]));

        var device = new DeviceInventory.VirtualDevice("Pixel_8", @"C:\h\.android\avd\Pixel_8.ini", @"C:\h\.android\avd\Pixel_8.avd",
            @"system-images\android-34\google_apis_playstore\x86_64");
        string[] images = [@"system-images\android-34\google_apis_playstore\x86_64", @"system-images\android-29\google_apis\x86"];
        var users = DeviceInventory.ImageUsers(images, [device]);
        Assert.Equal(["Pixel_8"], users[images[0]]);
        Assert.False(users.ContainsKey(images[1]));
        Assert.Equal("Android 29 · google apis · x86", DeviceInventory.ImageTitle(images[1]));
        Assert.Equal("Pixel 8, Pixel 9 and 2 more", DeviceInventory.Names(["Pixel 8", "Pixel 9", "a", "b"]));
    }

    [Fact]
    public void VirtualDevicesNeedTheirFolderBesideTheIni()
    {
        var home = Path.Combine(Path.GetTempPath(), "ballast-avd-" + Guid.NewGuid());
        var avd = Path.Combine(home, ".android", "avd");
        var outside = Path.Combine(home, "elsewhere", "Stray.avd");
        Directory.CreateDirectory(Path.Combine(avd, "Pixel_8.avd"));
        Directory.CreateDirectory(Path.Combine(avd, "Tablet.avd"));
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(avd, "Pixel_8.ini"), $"avd.ini.encoding=UTF-8\npath={Path.Combine(avd, "Pixel_8.avd")}\n");
            File.WriteAllText(Path.Combine(avd, "Pixel_8.avd", "config.ini"), "image.sysdir.1=system-images/android-34/google_apis/x86_64/\n");
            File.WriteAllText(Path.Combine(avd, "Tablet.ini"), "path=\n");
            File.WriteAllText(Path.Combine(avd, "Stray.ini"), $"path={outside}\n");
            File.WriteAllText(Path.Combine(avd, "Gone.ini"), $"path={Path.Combine(avd, "Gone.avd")}\n");

            var devices = DeviceInventory.VirtualDevices(avd);

            Assert.Equal(["Pixel_8", "Tablet"], devices.Select(d => d.Name));
            var pixel = devices[0];
            Assert.Equal(Path.Combine(avd, "Pixel_8.ini"), pixel.Ini);
            Assert.Equal(Path.Combine(avd, "Pixel_8.avd"), pixel.Folder);
            Assert.Equal(@"system-images\android-34\google_apis\x86_64", pixel.SystemImage);
            Assert.Null(devices[1].SystemImage);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void SystemImagesAreListedByApiTagAndAbi()
    {
        var sdk = Path.Combine(Path.GetTempPath(), "ballast-sdk-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(sdk, "system-images", "android-34", "google_apis", "x86_64"));
        Directory.CreateDirectory(Path.Combine(sdk, "system-images", "android-29", "default", "x86"));
        Directory.CreateDirectory(Path.Combine(sdk, "system-images", ".temp", "x", "y"));
        try
        {
            Assert.Equal(
                [@"system-images\android-29\default\x86", @"system-images\android-34\google_apis\x86_64"],
                DeviceInventory.SystemImages(sdk));
        }
        finally
        {
            Directory.Delete(sdk, recursive: true);
        }
    }

    [Fact]
    public void RunningEmulatorsAreFoundByTheirAvdArgument()
    {
        var running = new RunningProcesses(
        [
            new(@"C:\Users\me\AppData\Local\Android\Sdk\emulator\qemu\windows-x86_64\qemu-system-x86_64.exe",
                "\"C:\\sdk\\qemu-system-x86_64.exe\" -netdelay none -avd Pixel_8 -qt-hide-window"),
            new(@"C:\Users\me\AppData\Local\Android\Sdk\emulator\emulator.exe", "emulator.exe @Tablet"),
            new(@"C:\Windows\notepad.exe", "notepad.exe -avd Notes"),
        ]);

        Assert.True(running.IsEmulatorRunning("Pixel_8"));
        Assert.True(running.IsEmulatorRunning("Tablet"));
        Assert.False(running.IsEmulatorRunning("Pixel"));
        Assert.False(running.IsEmulatorRunning("Pixel_8_Pro"));
        Assert.False(running.IsEmulatorRunning("Notes"));
    }

    [Fact]
    public void HoldPatternsNameTheAppThatIsRunning()
    {
        var running = new RunningProcesses(
        [
            new(@"C:\Users\me\AppData\Local\Programs\LM Studio\LM Studio.exe"),
            new(@"C:\Program Files\Java\bin\java.exe", "java -cp gradle.jar org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.10"),
            new("Code.exe"),
        ]);

        Assert.Equal("LM Studio", running.Holder([@"\LM Studio.exe"]));
        Assert.Equal("java", running.Holder(["GradleDaemon"]));
        Assert.Equal("Code", running.Holder(RunningProcesses.AppPatterns("Code")));
        Assert.Null(running.Holder(RunningProcesses.AppPatterns("Cursor")));
        Assert.Null(running.Holder([]));
        Assert.True(RunningProcesses.WantsCommandLine("qemu-system-x86_64.exe"));
        Assert.False(RunningProcesses.WantsCommandLine("chrome.exe"));
    }
}

public class SmartPickRulesTests
{
    private static readonly DateTime Now = new(2033, 5, 18, 3, 33, 20, DateTimeKind.Utc);

    private static CleanupItem Item(Risk risk, double idleDays, bool? projectActive = null, double? dormantAfterDays = null,
        CleanupAction action = CleanupAction.RemovePath, ulong size = 1UL << 30, string? title = null) => new()
    {
        Path = @"C:\Users\me\" + Guid.NewGuid(),
        Title = title ?? "x",
        Category = "c",
        Risk = risk,
        Reason = "r",
        SizeBytes = size,
        LastTouched = Now.AddDays(-idleDays),
        Action = action,
        ProjectActive = projectActive,
        DormantAfterDays = dormantAfterDays,
    };

    [Fact]
    public void BuildOutputInActiveProjectsIsLeftAlone()
    {
        Assert.False(Item(Risk.Safe, 3, projectActive: true).IsDefaultPick(Now));
        Assert.False(Item(Risk.Safe, 3, projectActive: true).IsSmartPick(Now));
        Assert.True(Item(Risk.Safe, 3, projectActive: false).IsSmartPick(Now));
    }

    [Fact]
    public void DependenciesFollowProjectActivityNotFolderAge()
    {
        Assert.True(Item(Risk.Review, 2, projectActive: false).IsSmartPick(Now));
        Assert.False(Item(Risk.Review, 200, projectActive: true).IsSmartPick(Now));
    }

    [Fact]
    public void GeneratedFilesUseTheirOwnWindow()
    {
        Assert.True(Item(Risk.Review, 8, dormantAfterDays: 7).IsSmartPick(Now));
        Assert.False(Item(Risk.Review, 5, dormantAfterDays: 7).IsSmartPick(Now));
        Assert.True(Item(Risk.Review, 0.5, dormantAfterDays: 0).IsSmartPick(Now));
    }

    [Fact]
    public void OutcomesDescribeWhatHappens()
    {
        Assert.Equal("Deleted right away", Item(Risk.Safe, 1).Outcome);
        Assert.Equal("Moved to the Recycle Bin", Item(Risk.Review, 1).Outcome);
        Assert.True(Item(Risk.Caution, 1, action: CleanupAction.AndroidVirtualDevice).UsesRecycleBin);
        var bin = Item(Risk.Caution, 1) with { Path = CleanupItem.RecycleBinPath };
        Assert.Equal("Emptied for good", bin.Outcome);
        Assert.True(bin.IsPermanent);
    }

    [Fact]
    public void BreakdownSplitsRecycleBinAndDelete()
    {
        var line = StorageOrdering.Breakdown([Item(Risk.Safe, 1), Item(Risk.Review, 1, size: 2UL << 30)]);
        Assert.Equal("1.0 GB deleted for good, 2.0 GB to the Recycle Bin", line);
        Assert.Equal("1.0 GB to the Recycle Bin", StorageOrdering.Breakdown([Item(Risk.Caution, 1)]));
    }

    [Fact]
    public void ResultsSortSearchAndGroup()
    {
        var a = Item(Risk.Safe, 3, size: 5UL << 20, title: "web 10") with { Group = StorageGroup.Builds, Category = "Next.js" };
        var b = Item(Risk.Safe, 9, size: 9UL << 20, title: "web 9") with { Group = StorageGroup.Builds, Category = "Next.js" };
        var c = Item(Risk.Review, 1, size: 30UL << 20, title: "Pixel 8") with { Group = StorageGroup.Devices, Category = "Android emulator" };

        Assert.Equal([c, b, a], StorageOrdering.Sorted([a, b, c], StorageSort.Size));
        Assert.Equal([c, b, a], StorageOrdering.Sorted([a, b, c], StorageSort.Name));
        Assert.Equal([b, a, c], StorageOrdering.Sorted([a, b, c], StorageSort.Oldest));
        Assert.Equal([c], StorageOrdering.Filter([a, b, c], " android "));
        Assert.Equal(3, StorageOrdering.Filter([a, b, c], "").Count);

        var sections = StorageOrdering.Sections(StorageOrdering.Sorted([a, b, c], StorageSort.Size));
        Assert.Equal([StorageGroup.Devices, StorageGroup.Builds], sections.Select(s => s.Group));
        Assert.Equal([b, a], sections[1].Items);
    }

    [Fact]
    public void ContentPeekShowsTheBiggestFirstAndCountsTheRest()
    {
        var peek = ContentPeek.Summarize(
        [
            new(@"C:\x\a", "a", 10, true),
            new(@"C:\x\b", "b", 30, false),
            new(@"C:\x\c", "c", 20, true),
            new(@"C:\x\d", "d", 5, false),
        ], 2, []);

        Assert.Equal(["b", "c"], peek.Entries.Select(e => e.Name));
        Assert.Equal(2, peek.HiddenCount);
        Assert.Equal(15UL, peek.HiddenBytes);
    }

    [Fact]
    public void ContentPeekLooksInsideARealFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ballast-peek-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "big", "shots"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "big", "blob"), new byte[40_000]);
            File.WriteAllBytes(Path.Combine(root, "small.txt"), new byte[100]);
            File.WriteAllBytes(Path.Combine(root, "big", "shots", "one.png"), new byte[10]);

            var peek = ContentPeek.Load(root);

            Assert.Equal(["big", "small.txt"], peek.Entries.Select(e => e.Name));
            Assert.True(peek.Entries[0].IsDirectory);
            Assert.Equal(40_010UL, peek.Entries[0].SizeBytes);
            Assert.Equal([Path.Combine(root, "big", "shots", "one.png")], peek.Images);
            Assert.Same(ContentPeek.Empty, ContentPeek.Load(Path.Combine(root, "missing")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ScanCacheKeepsGroupsActionsAndHolds()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ballast-cache-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            var item = Item(Risk.Caution, 4, projectActive: false, dormantAfterDays: 7, action: CleanupAction.AndroidVirtualDevice) with
            {
                Group = StorageGroup.Devices,
                Companion = @"C:\Users\me\.android\avd\Pixel_8.ini",
                HoldPatterns = [@"\LM Studio.exe"],
                Note = "n",
                IsFile = true,
            };
            var file = Path.Combine(folder, "last-scan.json");
            ScanCache.Save([item], file);
            var loaded = Assert.Single(ScanCache.Load(file, _ => true));

            Assert.Equal(StorageGroup.Devices, loaded.Group);
            Assert.Equal(CleanupAction.AndroidVirtualDevice, loaded.Action);
            Assert.Equal(item.Companion, loaded.Companion);
            Assert.Equal(item.HoldPatterns, loaded.HoldPatterns);
            Assert.True(loaded.ProjectActive == false);
            Assert.Equal(7, loaded.DormantAfterDays);
            Assert.True(loaded.IsFile);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

public class CleanerFlowTests
{
    private const string Home = @"C:\Users\me";
    private static readonly KnownFolders Folders = KnownFolders.ForHome(Home);
    private static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Ops : ICleanupFileOps
    {
        public List<string> Deleted { get; } = [];
        public List<string> DeletedFiles { get; } = [];
        public List<string> Recycled { get; } = [];
        public RunningProcesses Processes { get; set; } = RunningProcesses.None;

        public void DeleteDirectory(string path) => Deleted.Add(path);
        public void DeleteFile(string path) => DeletedFiles.Add(path);
        public void Recycle(string path) => Recycled.Add(path);
        public void EmptyRecycleBin() { }
        public bool IsLink(string path) => false;
        public IEnumerable<ContentEntry> ContentsOlderThan(string directory, TimeSpan age) => [];
        public DiskSample? Disk() => new(100, 10);
        public IReadOnlyDictionary<string, string> LiveDirectories() => new Dictionary<string, string>();
        public RunningProcesses Running() => Processes;
    }

    private static CleanupItem Item(string path, Risk risk = Risk.Safe, CleanupAction action = CleanupAction.RemovePath,
        string? companion = null, IReadOnlyList<string>? holds = null, bool isFile = false) => new()
    {
        Path = path, Title = WinPath.Leaf(path), Category = "test", Risk = risk, Reason = "r", SizeBytes = 2048,
        Action = action, Companion = companion, HoldPatterns = holds ?? [], IsFile = isFile,
    };

    private static (CleanReport Report, Ops Ops) Run(Action<Ops> setup, params CleanupItem[] items)
    {
        var ops = new Ops();
        setup(ops);
        var log = Path.Combine(Path.GetTempPath(), "ballast-flow-" + Guid.NewGuid() + ".jsonl");
        try
        {
            return (new Cleaner(Folders, ops, log).Clean(items, _ => { }, CancellationToken.None, Now), ops);
        }
        finally
        {
            File.Delete(log);
        }
    }

    private static Dictionary<string, string> Reasons(CleanReport report) =>
        report.Failures.ToDictionary(f => f.Path, f => f.Reason, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void CleanerDeletesKnownBuildOutputAndRefusesEverythingElse()
    {
        var next = Home + @"\code\web\.next";
        var android = Home + @"\code\app\android\app\build";
        var source = Home + @"\code\web\src";
        var history = Home + @"\.codex\sessions\2026";

        var (report, ops) = Run(_ => { }, Item(next), Item(android), Item(source), Item(history));

        Assert.Equal([next, android], ops.Deleted);
        Assert.Equal(2, report.Removed);
        var reasons = Reasons(report);
        Assert.Equal("not a path Ballast knows how to clean", reasons[source]);
        Assert.Equal("inside .codex, which Ballast never deletes from", reasons[history]);
    }

    [Fact]
    public void EmulatorsGoToTheRecycleBinWithTheirSettings()
    {
        var folder = Home + @"\.android\avd\Pixel_8.avd";
        var ini = Home + @"\.android\avd\Pixel_8.ini";
        var (report, ops) = Run(_ => { }, Item(folder, Risk.Caution, CleanupAction.AndroidVirtualDevice, ini));

        Assert.Equal([folder, ini], ops.Recycled);
        Assert.Equal(1, report.Recycled);
        Assert.Empty(report.Failures);
    }

    [Fact]
    public void SafeEmulatorsAreDeletedWithTheirSettings()
    {
        var folder = Home + @"\.android\avd\Old.avd";
        var ini = Home + @"\.android\avd\Old.ini";
        var (_, ops) = Run(_ => { }, Item(folder, Risk.Safe, CleanupAction.AndroidVirtualDevice, ini));

        Assert.Equal([folder], ops.Deleted);
        Assert.Equal([ini], ops.DeletedFiles);
    }

    [Fact]
    public void ARunningEmulatorIsRefused()
    {
        var folder = Home + @"\.android\avd\Pixel_8.avd";
        var (report, ops) = Run(
            o => o.Processes = new RunningProcesses([new(@"C:\sdk\emulator\qemu\qemu-system-x86_64.exe", "qemu-system-x86_64.exe -avd Pixel_8")]),
            Item(folder, Risk.Caution, CleanupAction.AndroidVirtualDevice, Home + @"\.android\avd\Pixel_8.ini"));

        Assert.Empty(ops.Recycled);
        Assert.Equal("in use by Emulator", Assert.Single(report.Failures).Reason);
    }

    [Fact]
    public void EmulatorSettingsMustSitBesideTheFolder()
    {
        var folder = Home + @"\.android\avd\Pixel_8.avd";
        var (report, ops) = Run(_ => { },
            Item(folder, Risk.Caution, CleanupAction.AndroidVirtualDevice, Home + @"\code\Pixel_8.ini"),
            Item(Home + @"\.android\avd\Tablet.avd", Risk.Caution, CleanupAction.AndroidVirtualDevice, Home + @"\.android\avd\Tablet.txt"),
            Item(Home + @"\.android\avd\Phone.avd", Risk.Caution, CleanupAction.AndroidVirtualDevice));

        Assert.Empty(ops.Recycled);
        Assert.All(report.Failures, f => Assert.Equal("emulator settings sit somewhere unexpected", f.Reason));
        Assert.Equal(3, report.Failures.Count);
    }

    [Fact]
    public void EmulatorsOutsideTheAvdFolderAreRefusedByTheGuard()
    {
        var (report, ops) = Run(_ => { },
            Item(Home + @"\Documents\Pixel_8.avd", Risk.Caution, CleanupAction.AndroidVirtualDevice, Home + @"\Documents\Pixel_8.ini"));

        Assert.Empty(ops.Recycled);
        Assert.Equal("inside Documents, which Ballast never deletes from", Assert.Single(report.Failures).Reason);
    }

    [Fact]
    public void ItemsHeldByARunningAppAreRefused()
    {
        var model = Home + @"\.lmstudio\models\lmstudio-community\Qwen3";
        var (report, ops) = Run(
            o => o.Processes = new RunningProcesses([new(@"C:\Users\me\AppData\Local\Programs\LM Studio\LM Studio.exe")]),
            Item(model, Risk.Caution, holds: [@"\LM Studio.exe"]));

        Assert.Empty(ops.Recycled);
        Assert.Equal("in use by LM Studio", Assert.Single(report.Failures).Reason);
    }

    [Fact]
    public void ExplicitTargetsUnderProtectedFoldersAreCleared()
    {
        var work = Home + @"\Documents\Codex\2026-10-26\task\work";
        var image = Home + @"\AppData\Local\Android\Sdk\system-images\android-34\google_apis\x86_64";
        var (report, ops) = Run(_ => { }, Item(work, Risk.Review), Item(image, Risk.Review));

        Assert.Equal([work, image], ops.Recycled);
        Assert.Empty(report.Failures);
    }

    /// Crash dumps are offered as one folder. A single file inside it is not a
    /// path any target produces, so the guard refuses it and nothing is removed.
    [Fact]
    public void AFileInsideAFolderTargetIsRefused()
    {
        var dump = Home + @"\AppData\Local\CrashDumps\app.exe.1234.dmp";
        var (report, ops) = Run(_ => { }, Item(dump, isFile: true));

        Assert.Empty(ops.DeletedFiles);
        Assert.Empty(ops.Deleted);
        Assert.Equal(dump, Assert.Single(report.Failures).Path);
    }
}

public class HeavyAppRulesTests
{
    private const string Home = @"C:\Users\pro";
    private static readonly KnownFolders Folders = KnownFolders.ForHome(Home);
    private const string Roaming = Home + @"\AppData\Roaming";
    private const string Local = Home + @"\AppData\Local";

    private static IReadOnlyList<CleanupTarget> Targets() => CleanupTarget.All(Folders, includeDependencies: true);

    private static DeletionGuard Guard() => new(Home, Targets(), _ => false);

    public static TheoryData<string, string, string, string> Rules => new()
    {
        { "Media cache files", "Adobe video apps", Roaming + @"\Adobe\Common\Media Cache Files", @"C:\Program Files\Adobe\Adobe Premiere Pro 2026\Adobe Premiere Pro.exe" },
        { "Media cache database", "Adobe video apps", Roaming + @"\Adobe\Common\Media Cache", @"C:\Program Files\Adobe\Adobe After Effects 2026\Support Files\AfterFX.exe" },
        { "Camera Raw cache", "Adobe photo apps", Local + @"\Adobe\CameraRaw\Cache2", @"C:\Program Files\Adobe\Adobe Lightroom Classic\Lightroom.exe" },
        { "Decoding cache", "Ableton Live", Roaming + @"\Ableton\Cache\Cache\Decoding", @"C:\ProgramData\Ableton\Live 12 Suite\Program\Ableton Live 12 Suite.exe" },
        { "Package cache", "Unity", Local + @"\Unity\cache\upm", @"C:\Program Files\Unity\Hub\Editor\6000.0.30f1\Editor\Unity.exe" },
        { "Teams cache", "Microsoft Teams", Local + @"\Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams", @"C:\Program Files\WindowsApps\MSTeams_25290.205.4069.4894_x64__8wekyb3d8bbwe\ms-teams.exe" },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public void HeavyAppCachesAreReviewedAndHeldWhileTheAppRuns(string title, string category, string path, string app)
    {
        var target = Targets().Single(t => t.Title == title);
        Assert.Equal(category, target.Category);
        Assert.Equal(ShapeKind.Directory, target.Shape);
        Assert.Equal(path, target.Path);
        Assert.Equal(Risk.Review, target.Risk);
        Assert.Equal(StorageGroup.Caches, target.Group);

        var running = new RunningProcesses([new(app), new(@"C:\Windows\System32\notepad.exe")]);
        Assert.Equal(RunningProcesses.AppName(app), running.Holder(target.HeldWhileRunning));
        Assert.Null(new RunningProcesses([new(@"C:\Windows\System32\notepad.exe")]).Holder(target.HeldWhileRunning));

        var guard = Guard();
        Assert.Null(guard.Rejection(path));
        Assert.NotNull(guard.Rejection(path + @"\x"));
        Assert.NotNull(guard.Rejection(WinPath.Parent(path)));
    }

    [Fact]
    public void EveryAdobeVideoAppHoldsTheMediaCache()
    {
        var holds = Targets().Single(t => t.Title == "Media cache files").HeldWhileRunning;
        foreach (var app in new[]
        {
            @"C:\Program Files\Adobe\Adobe Premiere Pro 2026\Adobe Premiere Pro.exe",
            @"C:\Program Files\Adobe\Adobe After Effects 2026\Support Files\AfterFX.exe",
            @"C:\Program Files\Adobe\Adobe Media Encoder 2026\Adobe Media Encoder.exe",
            @"C:\Program Files\Adobe\Adobe Audition 2026\Adobe Audition.exe",
        })
        {
            Assert.NotNull(new RunningProcesses([new(app)]).Holder(holds));
        }
        var cameraRaw = Targets().Single(t => t.Title == "Camera Raw cache").HeldWhileRunning;
        Assert.Equal("Photoshop", new RunningProcesses([new(@"C:\Program Files\Adobe\Adobe Photoshop 2026\Photoshop.exe")]).Holder(cameraRaw));
        Assert.Equal("Bridge", new RunningProcesses([new(@"C:\Program Files\Adobe\Adobe Bridge 2026\Bridge.exe")]).Holder(cameraRaw));
        Assert.Equal("Unity Hub", new RunningProcesses([new(@"C:\Program Files\Unity Hub\Unity Hub.exe")])
            .Holder(Targets().Single(t => t.Title == "Package cache").HeldWhileRunning));
    }

    [Fact]
    public void AppWebCachesLeaveAbletonsCacheToItsOwnRule()
    {
        // Roaming\Ableton\Cache is two levels down and named Cache, so the web cache
        // search would offer all of it as safe, unheld (Live is not Ableton.exe), and
        // swallow the Decoding cache rule beneath it.
        var web = Targets().Single(t => t.Title == "App web caches");
        Assert.True(web.Excludes(Roaming + @"\Ableton\Cache"));
        Assert.True(web.Excludes(Roaming + @"\Ableton\Cache\Cache"));
        Assert.False(web.Excludes(Roaming + @"\Code\Cache"));

        var guard = Guard();
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(Roaming + @"\Ableton\Cache"));
        Assert.Equal("inside AppData, which Ballast never deletes from", guard.Rejection(Roaming + @"\Ableton\Cache\Cache"));
        Assert.Null(guard.Rejection(Roaming + @"\Ableton\Cache\Cache\Decoding"));
        Assert.Null(guard.Rejection(Roaming + @"\Code\Cache"));
    }

    [Fact]
    public void InDesignsCacheIsOfferedButNeverItsRecoveryFolder()
    {
        var guard = Guard();
        var caches = Local + @"\Adobe\InDesign\Version 20.0\en_US\Caches";
        Assert.Null(guard.Rejection(caches + @"\InDesign ClipboardScrap1.pdf"));
        Assert.Null(guard.Rejection(caches + @"\Cached Data"));
        foreach (var path in new[]
        {
            caches,
            caches + @"\InDesign Recovery",
            caches + @"\indesign recovery",
            caches + @"\InDesign Recovery\doc.idlk",
            caches + @"\Cached Data\x",
            Local + @"\Adobe\InDesign\Version 20.0\en_US",
            Local + @"\Adobe\InDesign\Version 20.0\en_US\Presets\x",
            Local + @"\Adobe\InDesign\Settings\en_US\Caches\x",
            Local + @"\Adobe\InDesign",
            Roaming + @"\Adobe\InDesign\Version 20.0\en_US\Caches\x",
        })
        {
            Assert.NotNull(guard.Rejection(path));
        }
        var target = Assert.Single(Targets(), t => WinPath.IsSameOrInside(t.Path, Local + @"\Adobe\InDesign")
            || WinPath.IsSameOrInside(t.Path, Roaming + @"\Adobe\InDesign"));
        Assert.Equal("Cache, keeping Recovery", target.Title);
    }
}

/// <summary>
/// Heavy apps phase 2b: Lightroom Classic catalog previews, InDesign's cache without
/// its Recovery folder, and caches of JetBrains IDE versions you've moved on from.
/// </summary>
public class HeavyAppRules2bTests
{
    private const string Home = @"C:\Users\pro";
    private const string Local = Home + @"\AppData\Local";
    private static readonly KnownFolders Folders = KnownFolders.ForHome(Home);

    private static IReadOnlyList<CleanupTarget> Targets() => CleanupTarget.All(Folders, includeDependencies: true);

    private static DeletionGuard Guard() => new(Home, Targets(), _ => false);

    [Fact]
    public void OnlyOlderVersionsOfEachProductAreOffered()
    {
        string[] names =
        [
            "IntelliJIdea2024.3", "IntelliJIdea2025.1", "WebStorm2025.1",
            "PyCharm2024.2", "PyCharm2024.10", "JetBrainsClient2024.3", "JetBrainsClient2024.3.1",
            "Daemon", "log", "Toolbox", "PyCharm2024", "Rider1.2", "GoLand2024.x",
        ];
        Assert.Equal(["IntelliJIdea2024.3", "JetBrainsClient2024.3", "PyCharm2024.2"], CleanupTarget.OlderVersionFolders(names));
        Assert.Empty(CleanupTarget.OlderVersionFolders(["WebStorm2025.1"]));
        Assert.Empty(CleanupTarget.OlderVersionFolders(["Toolbox", "PyCharm1999.1", "PyCharm2101.1", "Py-Charm2024.1", "PyCharm2024.1."]));
    }

    [Fact]
    public void TheGuardAllowsOnlyWhatTheNewRulesName()
    {
        var guard = Guard();
        var lightroom = Home + @"\Pictures\Lightroom";
        Assert.Null(guard.Rejection(lightroom + @"\Lightroom Catalog Previews.lrdata"));
        Assert.NotNull(guard.Rejection(lightroom + @"\Lightroom Catalog Smart Previews.lrdata"));
        Assert.NotNull(guard.Rejection(lightroom + @"\Lightroom Catalog.lrcat"));
        Assert.NotNull(guard.Rejection(lightroom + @"\Lightroom Catalog Helper.lrdata"));
        Assert.NotNull(guard.Rejection(lightroom + @"\Lightroom Catalog.lrcat-data"));
        Assert.NotNull(guard.Rejection(lightroom));
        Assert.NotNull(guard.Rejection(lightroom + @"\Lightroom Catalog Previews.lrdata\inside"));
        Assert.NotNull(guard.Rejection(Home + @"\Pictures\Other\Lightroom Catalog Previews.lrdata"));

        var indesign = Local + @"\Adobe\InDesign";
        Assert.Null(guard.Rejection(indesign + @"\Version 21.0\en_US\Caches\Cached Data"));
        Assert.NotNull(guard.Rejection(indesign + @"\Version 21.0\en_US\Caches\InDesign Recovery"));
        Assert.NotNull(guard.Rejection(indesign + @"\Version 21.0\en_US\Caches"));
        Assert.NotNull(guard.Rejection(indesign + @"\Version 21.0\en_US"));
        Assert.NotNull(guard.Rejection(indesign));

        var jetbrains = Local + @"\JetBrains";
        Assert.Null(guard.Rejection(jetbrains + @"\WebStorm2024.1"));
        Assert.NotNull(guard.Rejection(jetbrains));
        Assert.NotNull(guard.Rejection(jetbrains + @"\WebStorm2024.1\index"));
        Assert.NotNull(guard.Rejection(jetbrains + @"\Toolbox"));
        Assert.NotNull(guard.Rejection(Home + @"\AppData\Roaming\JetBrains\WebStorm2024.1"));
    }

    [Fact]
    public void EachNewRuleWaitsForItsAppOrNeedsNone()
    {
        var targets = Targets();
        var previews = targets.Single(t => t.Title == "Catalog previews");
        var indesign = targets.Single(t => t.Title == "Cache, keeping Recovery");
        var jetbrains = targets.Single(t => t.Title == "Old versions' caches");
        Assert.All([previews, indesign, jetbrains], t =>
        {
            Assert.Equal(Risk.Review, t.Risk);
            Assert.Equal(StorageGroup.Caches, t.Group);
        });
        Assert.Equal("Adobe photo apps", previews.Category);
        Assert.Equal("Adobe InDesign", indesign.Category);
        Assert.Equal("JetBrains IDEs", jetbrains.Category);
        var lightroom = @"C:\Program Files\Adobe\Adobe Lightroom Classic\Lightroom.exe";
        var indesignApp = @"C:\Program Files\Adobe\Adobe InDesign 2026\InDesign.exe";
        Assert.Equal(RunningProcesses.AppName(lightroom), new RunningProcesses([new(lightroom)]).Holder(previews.HeldWhileRunning));
        Assert.Equal(RunningProcesses.AppName(indesignApp), new RunningProcesses([new(indesignApp)]).Holder(indesign.HeldWhileRunning));
        Assert.Null(new RunningProcesses([new(indesignApp)]).Holder(previews.HeldWhileRunning));
        Assert.Empty(jetbrains.HeldWhileRunning);
    }

    [Fact]
    public void NoOtherRuleReachesTheNewFolders()
    {
        // Each folder has one owner: no search or broader rule also covers it.
        foreach (var path in new[]
        {
            Home + @"\Pictures\Lightroom\Lightroom Catalog Previews.lrdata",
            Local + @"\Adobe\InDesign\Version 21.0\en_US\Caches\Cached Data",
            Local + @"\JetBrains\WebStorm2024.1",
        })
        {
            var owners = Targets().Where(t => t.Risk.IsSelectable() && new DeletionGuard(Home, [t], _ => false).Rejection(path) is null);
            Assert.Single(owners);
        }
    }

    [Fact]
    public void NameAndStepMatchingIsExact()
    {
        Assert.True(CleanupTarget.NameMatches("Lightroom Catalog Previews.lrdata", " Previews.lrdata", ["Smart Previews.lrdata"]));
        Assert.True(CleanupTarget.NameMatches("Lightroom Catalog-v13 Previews.lrdata", " Previews.lrdata", ["Smart Previews.lrdata"]));
        Assert.False(CleanupTarget.NameMatches("Lightroom Catalog Smart Previews.lrdata", " Previews.lrdata", ["Smart Previews.lrdata"]));
        Assert.False(CleanupTarget.NameMatches("Previews.lrdata", " Previews.lrdata", []));
        Assert.True(CleanupTarget.StepMatches("Version 20.0", "Version *"));
        Assert.False(CleanupTarget.StepMatches("Version ", "Version *"));
        Assert.False(CleanupTarget.StepMatches("Settings", "Version *"));
        Assert.True(CleanupTarget.StepMatches("caches", "Caches"));
        Assert.False(CleanupTarget.StepMatches("Caches2", "Caches"));
    }

    private sealed class Probe : IStorageProbe
    {
        public IReadOnlyDictionary<string, string> LiveDirectories() => new Dictionary<string, string>();
        public ulong? RecycleBinSize() => 0;
        public bool IsLink(string path) => false;
        public RunningProcesses Running() => RunningProcesses.None;
    }

    /// <summary>A real scan of a made-up home folder offers exactly the right paths.</summary>
    [Fact]
    public async Task AScanOffersPreviewsCacheAndOldVersionsButNothingElse()
    {
        if (!OperatingSystem.IsWindows()) return;

        var home = Path.Combine(Path.GetTempPath(), "ballast-rules-" + Guid.NewGuid());
        var folders = KnownFolders.ForHome(home);
        var lightroom = Path.Combine(home, "Pictures", "Lightroom");
        var caches = Path.Combine(folders.LocalAppData, "Adobe", "InDesign", "Version 21.0", "en_US", "Caches");
        var jetbrains = Path.Combine(folders.LocalAppData, "JetBrains");
        string[] filled =
        [
            Path.Combine(lightroom, "Lightroom Catalog Previews.lrdata", "1"),
            Path.Combine(lightroom, "Lightroom Catalog Smart Previews.lrdata", "1"),
            Path.Combine(caches, "InDesign Recovery"),
            Path.Combine(caches, "Cached Data"),
            Path.Combine(jetbrains, "WebStorm2024.1", "index"),
            Path.Combine(jetbrains, "WebStorm2025.1", "index"),
        ];
        try
        {
            foreach (var folder in filled)
            {
                Directory.CreateDirectory(folder);
                // The scanner leaves out anything under 1 MB.
                await File.WriteAllBytesAsync(Path.Combine(folder, "blob"), new byte[1_200_000]);
            }
            await File.WriteAllBytesAsync(Path.Combine(lightroom, "Lightroom Catalog.lrcat"), new byte[1_200_000]);

            var found = new List<CleanupItem>();
            await new StorageScanner(folders, new Probe())
                .ScanAsync(true, _ => { }, items => { lock (found) found.AddRange(items); }, CancellationToken.None);
            var offered = found.Where(i => i.IsSelectable).Select(i => WinPath.Normalize(i.Path)).ToList();

            Assert.Contains(offered, p => WinPath.SameAs(p, Path.Combine(lightroom, "Lightroom Catalog Previews.lrdata")));
            Assert.Contains(offered, p => WinPath.SameAs(p, Path.Combine(caches, "Cached Data")));
            Assert.Contains(offered, p => WinPath.SameAs(p, Path.Combine(jetbrains, "WebStorm2024.1")));
            Assert.Equal(3, offered.Count);
            Assert.All(offered, p =>
            {
                Assert.DoesNotContain("Smart Previews", p);
                Assert.DoesNotContain("InDesign Recovery", p);
                Assert.False(p.EndsWith(".lrcat", StringComparison.OrdinalIgnoreCase));
                Assert.False(p.EndsWith("WebStorm2025.1", StringComparison.OrdinalIgnoreCase));
            });
            var indesign = Assert.Single(found, i => i.Category == "Adobe InDesign");
            Assert.Equal("en_US · Cached Data", indesign.Title);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }
}
