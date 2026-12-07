namespace Ballast.Core;

public sealed record KnownFolders(string Home, string LocalAppData, string RoamingAppData, string Temp)
{
    public string AndroidSdk { get; init; } = ResolveAndroidSdk(LocalAppData, Environment.GetEnvironmentVariable);

    public string AndroidAvd => WinPath.Join(Home, ".android", "avd");

    public static KnownFolders ForHome(string home)
    {
        var local = WinPath.Join(home, "AppData", "Local");
        return new KnownFolders(home, local, WinPath.Join(home, "AppData", "Roaming"), WinPath.Join(local, "Temp"))
        {
            AndroidSdk = WinPath.Join(local, "Android", "Sdk"),
        };
    }

    public static string ResolveAndroidSdk(string localAppData, Func<string, string?> environment)
    {
        foreach (var name in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var value = environment(name)?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(value) && WinPath.IsDriveRooted(value)) return WinPath.Normalize(value);
        }
        return WinPath.Join(localAppData, "Android", "Sdk");
    }
}

public enum ShapeKind
{
    Directory,
    Children,
    Search,
    Contents,
    RecycleBin,
    File,
    Nested,
    Inventory,
    /// <summary>Immediate child folders whose name ends in <see cref="CleanupTarget.NameSuffix"/>, except those ending in one of <see cref="CleanupTarget.ExcludedSuffixes"/>.</summary>
    NamedChildren,
    /// <summary>Version folders such as WebStorm2025.1: every one except each product's newest.</summary>
    OlderVersions,
}

public enum InventoryKind
{
    AndroidVirtualDevices,
    AndroidSystemImages,
}

public sealed record CleanupTarget
{
    public static readonly IReadOnlyList<string> AppCacheNames =
    [
        "Cache", "Code Cache", "GPUCache", "CachedData", "CachedExtensionVSIXs",
        "DawnGraphiteCache", "DawnWebGPUCache", "ShaderCache",
    ];

    public StorageGroup Group { get; init; } = StorageGroup.Caches;
    public required string Category { get; init; }
    public required string Title { get; init; }
    public required ShapeKind Shape { get; init; }
    public string Path { get; init; } = "";
    public IReadOnlyList<string> SearchNames { get; init; } = [];
    public int MaxDepth { get; init; }
    public int NestedDepth { get; init; }
    public string? NestedLeaf { get; init; }

    /// <summary>
    /// For a nested shape, the name each level must have, one per level: "*" for any
    /// name, "Prefix *" for names starting with Prefix, or an exact name.
    /// </summary>
    public IReadOnlyList<string> NestedSteps { get; init; } = [];

    public string NameSuffix { get; init; } = "";
    public IReadOnlyList<string> ExcludedSuffixes { get; init; } = [];
    public InventoryKind? Inventory { get; init; }
    public required Risk Risk { get; init; }
    public required string Reason { get; init; }
    public bool GuardAgainstLiveProjects { get; init; }
    public string? RequiredSibling { get; init; }
    public IReadOnlySet<string> ExcludedChildren { get; init; } = new HashSet<string>();

    /// <summary>
    /// Folders a search never offers, nor anything inside them, because a rule of
    /// their own covers them more precisely or they hold something to keep.
    /// </summary>
    public IReadOnlyList<string> ExcludedPaths { get; init; } = [];
    public double? DormantAfterDays { get; init; }
    public IReadOnlyList<string> HeldWhileRunning { get; init; } = [];
    public bool HeldByOwningApp { get; init; }
    public TimeSpan? MinimumAge { get; init; }

    public bool Excludes(string path) => ExcludedPaths.Any(excluded => WinPath.IsSameOrInside(path, excluded));

    /// <summary>The Adobe video apps that share the Media Cache, as they appear in a process path.</summary>
    public static readonly IReadOnlyList<string> AdobeVideoApps =
        [@"\Adobe Premiere", @"\AfterFX.exe", @"\Adobe Media Encoder", @"\Adobe Audition"];

    /// <summary>The apps that read and write the Camera Raw cache.</summary>
    public static readonly IReadOnlyList<string> CameraRawApps = [@"\Lightroom.exe", @"\Photoshop.exe", @"\Bridge.exe"];

    /// <summary>Whether a name passes a nested step: "*" is any name, "Prefix *" a name starting with Prefix.</summary>
    public static bool StepMatches(string name, string step)
    {
        if (step == "*") return name.Length > 0;
        return step.EndsWith('*')
            ? name.Length > step.Length - 1 && name.StartsWith(step[..^1], StringComparison.OrdinalIgnoreCase)
            : name.Equals(step, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a child's name ends in the suffix and in none of the excluded ones.</summary>
    public static bool NameMatches(string name, string suffix, IReadOnlyList<string> excludedSuffixes) =>
        suffix.Length > 0
        && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
        && !excludedSuffixes.Any(excluded => name.EndsWith(excluded, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A folder name such as IntelliJIdea2024.3 or JetBrainsClient2024.3.1 split into
    /// its product and version, or null when it is not letters followed by a year
    /// (2000 to 2100) and at least one more dot-separated number.
    /// </summary>
    public static (string Product, int[] Version)? ParseVersionFolder(string name)
    {
        var digit = name.TakeWhile(c => !char.IsAsciiDigit(c)).Count();
        if (digit == 0 || digit == name.Length) return null;
        var product = name[..digit];
        if (!product.All(char.IsAsciiLetter)) return null;
        var parts = name[digit..].Split('.');
        if (parts.Length < 2 || parts[0].Length != 4) return null;
        var version = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit)) return null;
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out version[i]))
                return null;
        }
        if (version[0] is < 2000 or > 2100) return null;
        return (product, version);
    }

    /// <summary>
    /// Of folder names like IntelliJIdea2024.3, those an older release left behind:
    /// for each product, every version but the newest, compared number by number.
    /// Names that are not a product followed by a year-based version are never offered.
    /// </summary>
    public static IReadOnlyList<string> OlderVersionFolders(IEnumerable<string> names)
    {
        var parsed = names
            .Select(name => (Name: name, Parsed: ParseVersionFolder(name)))
            .Where(p => p.Parsed is not null)
            .Select(p => (p.Name, p.Parsed!.Value.Product, p.Parsed!.Value.Version))
            .ToList();
        var newest = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, product, version) in parsed)
        {
            if (!newest.TryGetValue(product, out var best) || CompareVersions(version, best) > 0) newest[product] = version;
        }
        return parsed
            .Where(p => CompareVersions(p.Version, newest[p.Product]) < 0)
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static int CompareVersions(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return a.Length.CompareTo(b.Length);
    }

    public static IReadOnlyList<CleanupTarget> All(KnownFolders f, bool includeDependencies = false)
    {
        string H(params string[] p) => WinPath.Join(f.Home, p);
        string L(params string[] p) => WinPath.Join(f.LocalAppData, p);
        string R(params string[] p) => WinPath.Join(f.RoamingAppData, p);
        var sdk = f.AndroidSdk;

        var targets = new List<CleanupTarget>
        {
            Dir("Package managers", "npm cache", L("npm-cache", "_cacache"), Risk.Safe,
                "Tarball cache. npm refetches anything it needs."),
            Dir("Package managers", "pnpm store", L("pnpm", "store"), Risk.Review,
                "Shared package store. Existing installs relink from it, so expect a refetch."),
            Dir("Package managers", "Yarn cache", L("Yarn", "Cache"), Risk.Safe,
                "Yarn refetches on the next install."),
            Dir("Package managers", "Bun cache", H(".bun", "install", "cache"), Risk.Safe,
                "Bun refetches on the next install."),
            Dir("Package managers", "pip cache", L("pip", "cache"), Risk.Safe,
                "Wheel cache. pip refetches when needed."),
            Dir("Package managers", "uv cache", L("uv", "cache"), Risk.Safe,
                "uv refetches on the next sync."),
            Dir("Package managers", "Go build cache", L("go-build"), Risk.Safe,
                "Go rebuilds these objects on demand."),
            Dir("Package managers", "Go module downloads", H("go", "pkg", "mod", "cache", "download"), Risk.Review,
                "Module zips. Re-downloaded on the next build."),
            Dir("Package managers", "Cargo registry cache", H(".cargo", "registry", "cache"), Risk.Review,
                "Crate archives. Re-downloaded on the next build."),
            Dir("Package managers", "Gradle caches", H(".gradle", "caches"), Risk.Review,
                "Re-downloaded and rebuilt on the next Gradle run.") with
            {
                HeldWhileRunning = ["GradleDaemon", "gradle-launcher"],
            },
            Dir("Package managers", "Maven repository", H(".m2", "repository"), Risk.Review,
                "Re-downloaded on the next Maven build."),
            Dir("Package managers", "NuGet packages", H(".nuget", "packages"), Risk.Review,
                "Restored again on the next dotnet build."),
            Dir("Package managers", "NuGet HTTP cache", L("NuGet", "v3-cache"), Risk.Safe,
                "Download cache. NuGet refetches what it needs."),
            Dir("Package managers", "Playwright browsers", L("ms-playwright"), Risk.Review,
                "Browser binaries. Reinstall with playwright install."),
            Dir("Package managers", "Puppeteer browsers", H(".cache", "puppeteer"), Risk.Review,
                "Browser binaries. Re-downloaded on the next install."),
            Dir("Expo", "Android APK downloads", H(".expo", "android-apk-cache"), Risk.Safe,
                "Expo Go APKs. Downloaded again when you open an emulator."),

            new()
            {
                Category = "App caches", Title = "Temp files", Shape = ShapeKind.Contents, Path = f.Temp,
                Risk = Risk.Safe, MinimumAge = TimeSpan.FromDays(1),
                Reason = "Leftovers from installers and apps. Only files older than a day, and anything in use is skipped.",
            },
            Dir("App caches", "Crash dumps", L("CrashDumps"), Risk.Safe,
                "Memory dumps from apps that crashed. Only useful while chasing that crash."),
            Dir("App caches", "Error reports", L("Microsoft", "Windows", "WER", "ReportArchive"), Risk.Safe,
                "Crash reports Windows already handled."),
            Dir("App caches", "DirectX shader cache", L("D3DSCache"), Risk.Safe,
                "Compiled shaders. Games and apps rebuild them on the next launch."),
            Dir("App caches", "NVIDIA shader cache", L("NVIDIA", "DXCache"), Risk.Safe,
                "Compiled shaders. Rebuilt on the next launch."),
            Search(StorageGroup.Caches, "App caches", "App web caches", f.RoamingAppData, AppCacheNames, Risk.Safe,
                "Browser engine caches inside desktop apps. Rebuilt the next time the app opens.",
                maxDepth: 2, guardProjects: false) with
            {
                HeldByOwningApp = true,
                // Ableton's whole cache, not a browser cache, and its executable is not
                // Ableton.exe, so the owning-app hold would miss it. Its Decoding cache
                // has a rule of its own below.
                ExcludedPaths = [R("Ableton", "Cache")],
            },

            Dir("Adobe video apps", "Media cache files", R("Adobe", "Common", "Media Cache Files"), Risk.Review,
                "Conformed audio and peak files that Premiere, After Effects, Media Encoder and Audition rebuild. The first open of a project is slower.") with
            {
                HeldWhileRunning = AdobeVideoApps,
            },
            Dir("Adobe video apps", "Media cache database", R("Adobe", "Common", "Media Cache"), Risk.Review,
                "The index of the media cache that Premiere, After Effects, Media Encoder and Audition rebuild. The first open of a project is slower.") with
            {
                HeldWhileRunning = AdobeVideoApps,
            },
            Dir("Adobe photo apps", "Camera Raw cache", L("Adobe", "CameraRaw", "Cache2"), Risk.Review,
                "Previews that Camera Raw rebuilds for Lightroom Classic, Photoshop and Bridge. The first load in Develop is slower.") with
            {
                HeldWhileRunning = CameraRawApps,
            },
            new()
            {
                Category = "Adobe photo apps", Title = "Catalog previews", Shape = ShapeKind.NamedChildren,
                Path = H("Pictures", "Lightroom"), NameSuffix = " Previews.lrdata", ExcludedSuffixes = ["Smart Previews.lrdata"],
                Risk = Risk.Review,
                Reason = "Previews Lightroom Classic rebuilds as you browse, so the Library is slower for a while. Previews of photos on a disconnected drive can't be rebuilt until it's back. Smart Previews and the catalog are never touched.",
                HeldWhileRunning = [@"\Lightroom.exe"],
            },
            new()
            {
                Category = "Adobe InDesign", Title = "Cache, keeping Recovery", Shape = ShapeKind.Nested,
                Path = L("Adobe", "InDesign"), NestedDepth = 4, NestedSteps = ["Version *", "*", "Caches", "*"],
                ExcludedChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "InDesign Recovery" },
                Risk = Risk.Review,
                Reason = "Fonts, thumbnails and previews InDesign rebuilds. InDesign Recovery, which holds unsaved work, is never touched.",
                HeldWhileRunning = [@"\InDesign.exe"],
            },
            new()
            {
                Category = "JetBrains IDEs", Title = "Old versions' caches", Shape = ShapeKind.OlderVersions,
                Path = L("JetBrains"), Risk = Risk.Review,
                Reason = "Indexes from IDE versions you've moved on from. The newest version of each IDE keeps its caches.",
            },
            Dir("Ableton Live", "Decoding cache", R("Ableton", "Cache", "Cache", "Decoding"), Risk.Review,
                "Compressed audio that Live decoded to WAV. It is decoded again when a set loads it.") with
            {
                HeldWhileRunning = [@"\Ableton Live"],
            },
            Dir("Unity", "Package cache", L("Unity", "cache", "upm"), Risk.Review,
                "Packages Unity downloaded. They download again, and offline installs need a connection until then.") with
            {
                HeldWhileRunning = [@"\Unity.exe", @"\Unity Hub.exe"],
            },
            Dir("Microsoft Teams", "Teams cache", L("Packages", "MSTeams_8wekyb3d8bbwe", "LocalCache", "Microsoft", "MSTeams"), Risk.Review,
                "Teams' local cache. Microsoft documents clearing it with Teams quit. The first start afterwards is slower.") with
            {
                HeldWhileRunning = [@"\ms-teams.exe"],
            },

            Search(StorageGroup.Builds, "Next.js", "Next.js build", f.Home, [".next"], Risk.Safe,
                "Build output and cache. Next.js recreates it on the next dev or build."),
            Search(StorageGroup.Builds, "Turborepo", "Turbo cache", f.Home, [".turbo"], Risk.Safe,
                "Turborepo task cache. Rebuilt on the next run."),
            Search(StorageGroup.Builds, "Web", "Dev server cache", f.Home,
                [".svelte-kit", ".vite", ".parcel-cache", ".nuxt", ".angular"], Risk.Safe,
                "Dev server caches. Rebuilt on the next start."),
            Search(StorageGroup.Builds, "Android", "Android build", f.Home,
                [@"android\app\build", @"android\app\.cxx", @"android\.gradle", @"android\build"], Risk.Safe,
                "Gradle build output and native objects. The next build makes them again.", maxDepth: 8),
            Search(StorageGroup.Builds, "Rust", "Rust target", f.Home, ["target"], Risk.Safe,
                "Cargo build output. The next cargo build makes it again.") with { RequiredSibling = "Cargo.toml" },

            new()
            {
                Group = StorageGroup.Devices, Category = "Android emulator", Title = "Emulators",
                Shape = ShapeKind.Inventory, Inventory = InventoryKind.AndroidVirtualDevices, Path = f.AndroidAvd,
                Risk = Risk.Caution, Reason = "An Android emulator with its installed apps and data.",
            },
            new()
            {
                Group = StorageGroup.Devices, Category = "Android SDK", Title = "System images",
                Shape = ShapeKind.Inventory, Inventory = InventoryKind.AndroidSystemImages,
                Path = WinPath.Join(sdk, "system-images"),
                Risk = Risk.Review, Reason = "An emulator system image. Android Studio can download it again.",
            },
            new()
            {
                Group = StorageGroup.Devices, Category = "Android SDK", Title = "NDK", Shape = ShapeKind.Children,
                Path = WinPath.Join(sdk, "ndk"), Risk = Risk.Caution,
                Reason = "A native toolchain. Projects pin a version in build.gradle, so check before removing.",
            },

            Children(StorageGroup.Ai, "Codex", "Generated images", H(".codex", "generated_images"), Risk.Review,
                "Images Codex made in a past thread.") with { DormantAfterDays = 7 },
            Children(StorageGroup.Ai, "Codex", "Visualizations", H(".codex", "visualizations"), Risk.Review,
                "Charts and pages Codex made in a past thread.") with { DormantAfterDays = 7 },
            Children(StorageGroup.Ai, "Codex", "Temp files", H(".codex", "tmp"), Risk.Review,
                "Scratch files from finished Codex tasks.") with
            {
                ExcludedChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "arg0" },
                DormantAfterDays = 3,
            },
            new()
            {
                Group = StorageGroup.Ai, Category = "Codex", Title = "Task scratch", Shape = ShapeKind.Nested,
                Path = H("Documents", "Codex"), NestedDepth = 3, NestedLeaf = "work", Risk = Risk.Review,
                Reason = "Working files from a Codex task. The task's outputs folder stays.", DormantAfterDays = 7,
            },
            new()
            {
                Group = StorageGroup.Ai, Category = "LM Studio", Title = "Models", Shape = ShapeKind.Nested,
                Path = H(".lmstudio", "models"), NestedDepth = 2, Risk = Risk.Caution,
                Reason = "A local model. Download it again in LM Studio if you need it.",
                HeldWhileRunning = [@"\LM Studio.exe"],
            },
            Children(StorageGroup.Ai, "Antigravity", "Conversation files", H(".gemini", "antigravity", "brain"), Risk.Review,
                "A past Antigravity conversation's screen recordings, screenshots and plans. The chat stays, but these no longer open from it.") with { DormantAfterDays = 14 },
            Dir("Claude Code", "Session history", H(".claude", "projects"), Risk.ReportOnly,
                "Claude Code's saved sessions, which /resume and --continue read. Ballast only measures them; remove old ones from Claude Code.") with { Group = StorageGroup.Ai },
            Dir("Ollama", "Ollama models", H(".ollama", "models"), Risk.ReportOnly,
                "Remove models with ollama rm so Ollama's index stays right.") with { Group = StorageGroup.Ai },

            Dir("Cursor", "Cursor state", R("Cursor", "User", "globalStorage"), Risk.ReportOnly,
                "Cursor's chat and agent history. Deleting it wipes that history.") with { Group = StorageGroup.Apps },
            Dir("VS Code", "VS Code state", R("Code", "User", "globalStorage"), Risk.ReportOnly,
                "Extension state for VS Code.") with { Group = StorageGroup.Apps },
            Dir("Codex", "Codex history", H(".codex", "sessions"), Risk.ReportOnly,
                "Your past Codex conversations.") with { Group = StorageGroup.Apps },
            Children(StorageGroup.Apps, "Backups", "Device backups", R("Apple Computer", "MobileSync", "Backup"), Risk.ReportOnly,
                "Local iPhone and iPad backups. Cannot be recovered from Apple."),
            Children(StorageGroup.Apps, "Backups", "Device backups", H("Apple", "MobileSync", "Backup"), Risk.ReportOnly,
                "Local iPhone and iPad backups. Cannot be recovered from Apple."),

            new()
            {
                Group = StorageGroup.Files, Category = "Recycle Bin", Title = "Recycle Bin", Shape = ShapeKind.RecycleBin,
                Path = CleanupItem.RecycleBinPath, Risk = Risk.Caution,
                Reason = "Emptying this is final. Check it first.",
            },
            Dir("Downloads", "Downloads", H("Downloads"), Risk.ReportOnly,
                "Your own files. Shown so you know what the space is for.") with { Group = StorageGroup.Files },
        };

        if (includeDependencies)
        {
            targets.Add(Search(StorageGroup.Dependencies, "node_modules", "node_modules", f.Home, ["node_modules"], Risk.Review,
                "Installed packages. Run your package manager's install before that project runs again."));
        }

        return targets;
    }

    private static CleanupTarget Dir(string category, string title, string path, Risk risk, string reason) => new()
    {
        Category = category, Title = title, Shape = ShapeKind.Directory, Path = path, Risk = risk, Reason = reason,
    };

    private static CleanupTarget Children(StorageGroup group, string category, string title, string path, Risk risk, string reason) => new()
    {
        Group = group, Category = category, Title = title, Shape = ShapeKind.Children, Path = path, Risk = risk, Reason = reason,
    };

    private static CleanupTarget Search(
        StorageGroup group, string category, string title, string root, IReadOnlyList<string> names, Risk risk, string reason,
        int maxDepth = 7, bool guardProjects = true) => new()
    {
        Group = group,
        Category = category,
        Title = title,
        Shape = ShapeKind.Search,
        Path = root,
        SearchNames = names,
        MaxDepth = maxDepth,
        Risk = risk,
        Reason = reason,
        GuardAgainstLiveProjects = guardProjects,
    };
}
