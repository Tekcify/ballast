using Ballast.Core;

namespace Ballast.Cli;

public sealed record LinuxTarget(string Category, string Title, string Relative, Risk Risk, string Reason)
{
    public StorageGroup Group { get; init; } = StorageGroup.Caches;
    public IReadOnlyList<string> HeldWhileRunning { get; init; } = [];
}

public sealed record SearchTarget(string Title, string Name, Risk Risk, string Reason)
{
    public StorageGroup Group { get; init; } = StorageGroup.Builds;
    public string? RequiredSibling { get; init; }
}

public static class Targets
{
    public const string Trash = ".local/share/Trash";

    public static readonly IReadOnlyList<LinuxTarget> Known =
    [
        new("Package managers", "npm cache", ".npm/_cacache", Risk.Safe, "Tarball cache. npm refetches anything it needs."),
        new("Package managers", "pnpm store", ".local/share/pnpm/store", Risk.Review, "Shared package store. Existing installs relink from it, so expect a refetch."),
        new("Package managers", "Yarn cache", ".cache/yarn", Risk.Safe, "Yarn refetches on the next install."),
        new("Package managers", "Bun cache", ".bun/install/cache", Risk.Safe, "Bun refetches on the next install."),
        new("Package managers", "pip cache", ".cache/pip", Risk.Safe, "Wheel cache. pip refetches when needed."),
        new("Package managers", "uv cache", ".cache/uv", Risk.Safe, "uv refetches on the next sync."),
        new("Package managers", "Go build cache", ".cache/go-build", Risk.Safe, "Go rebuilds these objects on demand."),
        new("Package managers", "Go module downloads", "go/pkg/mod/cache/download", Risk.Review, "Module zips. Re-downloaded on the next build."),
        new("Package managers", "Cargo registry cache", ".cargo/registry/cache", Risk.Review, "Crate archives. Re-downloaded on the next build."),
        new("Package managers", "Gradle caches", ".gradle/caches", Risk.Review, "Re-downloaded and rebuilt on the next Gradle run.") { HeldWhileRunning = ["GradleDaemon", "gradle-launcher"] },
        new("Package managers", "Maven repository", ".m2/repository", Risk.Review, "Re-downloaded on the next Maven build."),
        new("Package managers", "NuGet packages", ".nuget/packages", Risk.Review, "Restored again on the next dotnet build."),
        new("Package managers", "NuGet HTTP cache", ".local/share/NuGet/v3-cache", Risk.Safe, "Download cache. NuGet refetches what it needs."),
        new("Package managers", "Playwright browsers", ".cache/ms-playwright", Risk.Review, "Browser binaries. Reinstall with playwright install."),
        new("Package managers", "Puppeteer browsers", ".cache/puppeteer", Risk.Review, "Browser binaries. Re-downloaded on the next install."),
        new("Expo", "Android APK downloads", ".expo/android-apk-cache", Risk.Safe, "Expo Go APKs. Downloaded again when you open an emulator."),
        new("App caches", "Thumbnails", ".cache/thumbnails", Risk.Safe, "Image previews. Your file manager makes them again."),
        new("Ollama", "Ollama models", ".ollama/models", Risk.ReportOnly, "Remove models with ollama rm so Ollama's index stays right.") { Group = StorageGroup.Ai },
        new("Downloads", "Downloads", "Downloads", Risk.ReportOnly, "Your own files. Shown so you know what the space is for.") { Group = StorageGroup.Files },
        new("Trash", "Trash", Trash, Risk.Caution, "Emptying this is final. Check it first.") { Group = StorageGroup.Files },
    ];

    public static readonly IReadOnlyList<SearchTarget> Searches =
    [
        new("Next.js build", ".next", Risk.Safe, "Build output and cache. Next.js recreates it on the next dev or build."),
        new("Turbo cache", ".turbo", Risk.Safe, "Turborepo task cache. Rebuilt on the next run."),
        new("Dev server cache", ".svelte-kit", Risk.Safe, "Dev server cache. Rebuilt on the next start."),
        new("Dev server cache", ".vite", Risk.Safe, "Dev server cache. Rebuilt on the next start."),
        new("Dev server cache", ".parcel-cache", Risk.Safe, "Dev server cache. Rebuilt on the next start."),
        new("Dev server cache", ".nuxt", Risk.Safe, "Dev server cache. Rebuilt on the next start."),
        new("Dev server cache", ".angular", Risk.Safe, "Dev server cache. Rebuilt on the next start."),
        new("Android build", "android/app/build", Risk.Safe, "Gradle build output. The next build makes it again."),
        new("Android build", "android/app/.cxx", Risk.Safe, "Native build objects. The next build makes them again."),
        new("Android build", "android/.gradle", Risk.Safe, "Gradle project cache. The next build makes it again."),
        new("Android build", "android/build", Risk.Safe, "Gradle build output. The next build makes it again."),
        new("Rust target", "target", Risk.Safe, "Cargo build output. The next cargo build makes it again.") { RequiredSibling = "Cargo.toml" },
    ];

    public static readonly SearchTarget Dependencies =
        new("node_modules", "node_modules", Risk.Review, "Installed packages. Run your package manager's install before that project runs again.")
        {
            Group = StorageGroup.Dependencies,
        };
}
