import Foundation

nonisolated enum Risk: Int, Sendable, Codable, Comparable, CaseIterable {
    /// Regenerated automatically. Deleted outright.
    case safe
    /// Regenerated, but at the cost of a download or a rebuild. Moved to Trash.
    case review
    /// Real content. Moved to Trash, and never selected for you.
    case caution
    /// Measured and shown, never offered for deletion.
    case reportOnly

    static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }

    var label: String {
        switch self {
        case .safe: "Safe"
        case .review: "Rebuilds"
        case .caution: "Careful"
        case .reportOnly: "Kept"
        }
    }

    var isSelectable: Bool { self != .reportOnly }
    var defaultsOn: Bool { self == .safe }
    var usesTrash: Bool { self == .review || self == .caution }
}

nonisolated enum StorageGroup: String, Sendable, Codable, CaseIterable, Identifiable {
    case caches
    case builds
    case dependencies
    case devices
    case ai
    case apps
    case files

    var id: String { rawValue }

    var title: String {
        switch self {
        case .caches: "Caches"
        case .builds: "Build output"
        case .dependencies: "Dependencies"
        case .devices: "Simulators & VMs"
        case .ai: "AI tools"
        case .apps: "App data"
        case .files: "Your files"
        }
    }

    var symbol: String {
        switch self {
        case .caches: "archivebox"
        case .builds: "hammer"
        case .dependencies: "shippingbox"
        case .devices: "iphone.gen3"
        case .ai: "sparkles"
        case .apps: "square.stack.3d.up"
        case .files: "folder"
        }
    }
}

nonisolated enum CleanupAction: Sendable, Codable, Hashable {
    case removePath
    case simulatorDevice(udid: String)
    case simulatorRuntime(identifier: String)
    case androidVirtualDevice(ini: String)
}

nonisolated struct CleanupItem: Identifiable, Sendable, Codable {
    var id: String { path }
    var path: String
    var title: String
    var category: String
    var risk: Risk
    var reason: String
    var sizeBytes: UInt64
    /// Set when a live process is working inside this path, which makes it unsafe
    /// to remove no matter how reclaimable it looks.
    var heldBy: String?
    /// Newest modification time of the folder and its immediate children.
    var lastTouched: Date?
    /// The project a build cache belongs to, so the live-process check can be
    /// repeated right before cleaning.
    var projectRoot: String?
    var group: StorageGroup = .caches
    var action: CleanupAction = .removePath
    var note: String?
    var projectActive: Bool?
    var dormantAfterDays: Double?
    var holdPatterns: [String] = []

    var isProtected: Bool { heldBy != nil }
    var isSelectable: Bool { risk.isSelectable && !isProtected && sizeBytes > 0 }

    static let busyWindow: TimeInterval = 10 * 60
    static let dormantAfter: TimeInterval = 30 * 86_400

    func idle(at now: Date) -> TimeInterval? {
        lastTouched.map { now.timeIntervalSince($0) }
    }

    /// Something wrote here in the last few minutes, so an app is probably using it.
    func isBusy(at now: Date) -> Bool {
        (idle(at: now) ?? .infinity) < Self.busyWindow
    }

    func isDormant(at now: Date) -> Bool {
        if let projectActive { return !projectActive }
        let window = dormantAfterDays.map { $0 * 86_400 } ?? Self.dormantAfter
        return (idle(at: now) ?? 0) >= window
    }

    /// Picked on a fresh scan: safe tier only, skipping anything being written to.
    func isDefaultPick(at now: Date) -> Bool {
        isSelectable && risk.defaultsOn && !isBusy(at: now) && projectActive != true
    }

    /// Smart pick adds rebuildable caches that have sat untouched for a month.
    /// Careful items are never picked for you.
    func isSmartPick(at now: Date) -> Bool {
        guard isSelectable, !isBusy(at: now) else { return false }
        switch risk {
        case .safe: return projectActive != true
        case .review: return isDormant(at: now)
        case .caution, .reportOnly: return false
        }
    }

    var isTrashFolder: Bool {
        path == NSHomeDirectory() + "/.Trash"
    }

    var usesTrash: Bool {
        guard risk.usesTrash, !isTrashFolder else { return false }
        switch action {
        case .removePath, .androidVirtualDevice: return true
        case .simulatorDevice, .simulatorRuntime: return false
        }
    }

    var outcome: String {
        if isTrashFolder { return "Emptied for good" }
        switch action {
        case .simulatorDevice: return "Deleted with simctl, apps and data included"
        case .simulatorRuntime: return "Removed with simctl. Xcode can download it again"
        case .removePath, .androidVirtualDevice:
            return usesTrash ? "Moved to the Trash" : "Deleted right away"
        }
    }

    var isPermanent: Bool {
        !usesTrash
    }
}

/// Declarative description of somewhere worth measuring.
nonisolated struct CleanupTarget: Sendable {
    enum Inventory: Sendable {
        case simulatorDevices
        case simulatorRuntimes
        case androidVirtualDevices
        case androidSystemImages
    }

    enum Shape: Sendable {
        /// One directory, measured whole.
        case directory(String)
        case file(String)
        /// Each immediate child measured separately, so one stale project can be
        /// cleared without touching the rest.
        case children(String)
        case nested(base: String, depth: Int, leaf: String?)
        /// Directories matching `names` found beneath `roots`.
        case search(roots: [String], names: [String], maxDepth: Int)
        case inventory(Inventory)
        /// Immediate children whose name ends in `suffix`, except those ending in one
        /// of `excludingSuffixes`; nothing else in the folder, such as a catalog file.
        case namedChildren(base: String, suffix: String, excludingSuffixes: [String])
        /// Version folders such as WebStorm2025.1, one per product release: every one
        /// except each product's newest, which belongs to the version in use.
        case olderVersions(String)
    }

    /// A product and year-based version, such as IntelliJIdea and [2024, 3], or nil
    /// for any other name. The guard refuses names this doesn't read.
    static func versionFolder(_ name: String) -> (product: String, version: [Int])? {
        guard let digit = name.firstIndex(where: \.isNumber), digit != name.startIndex else { return nil }
        let product = String(name[..<digit])
        let parts = name[digit...].split(separator: ".", omittingEmptySubsequences: false)
        guard product.allSatisfy(\.isLetter), parts.count >= 2, let year = parts.first, year.count == 4 else { return nil }
        let numbers = parts.compactMap { Int($0) }
        guard numbers.count == parts.count, (2000...2100).contains(numbers[0]) else { return nil }
        return (product, numbers)
    }

    /// Of folder names like IntelliJIdea2024.3, those an older release left behind:
    /// for each product, every version but the newest. Names that aren't a product
    /// followed by a year-based version are never offered.
    static func olderVersionFolders(_ names: [String]) -> [String] {
        let parse = versionFolder
        var newest: [String: [Int]] = [:]
        let parsed = names.compactMap { name in parse(name).map { (name, $0) } }
        for (_, info) in parsed where newest[info.product].map({ info.version.lexicographicallyPrecedes($0) == false }) ?? true {
            newest[info.product] = info.version
        }
        return parsed.filter { $0.1.version != newest[$0.1.product] }.map(\.0).sorted()
    }

    var group: StorageGroup
    var category: String
    var title: String
    var shape: Shape
    var risk: Risk
    var reason: String
    /// When true, a running process whose working directory sits inside the
    /// enclosing project marks the item protected.
    var guardAgainstLiveProjects = false
    var requiredSibling: String?
    var excludedChildren: Set<String> = []
    var dormantAfterDays: Double?
    var heldWhileRunning: [String] = []
    var heldByOwningApp = false

    static func androidSDK(home: String) -> String {
        home + "/Library/Android/sdk"
    }

    /// Adobe's video and audio apps share one media cache.
    static let adobeVideoApps = ["/Adobe Premiere", "/Adobe After Effects", "/Adobe Media Encoder", "/Adobe Audition"]

    /// Folders in ~/Library/Caches the generic list leaves out: those with a rule of
    /// their own that waits for the app to quit, and InDesign's, which holds Recovery files.
    static let userCachesWithTheirOwnRule: Set<String> = ["Adobe Camera Raw 2", "Ableton", "Unity", "Adobe InDesign", "JetBrains"]

    static let appCacheNames = [
        "Cache", "Code Cache", "GPUCache", "CachedData", "CachedExtensionVSIXs",
        "DawnGraphiteCache", "DawnWebGPUCache", "ShaderCache",
    ]

    /// Dependency folders are measured only on request. There are typically
    /// hundreds of them and walking every one dominates the scan, while they are
    /// never selected for you anyway.
    static func all(home: String, includeDependencies: Bool = false) -> [CleanupTarget] {
        let h = { (suffix: String) in home + "/" + suffix }
        let sdk = androidSDK(home: home)

        var targets: [CleanupTarget] = [
            CleanupTarget(
                group: .builds, category: "Xcode", title: "Derived data",
                shape: .children(h("Library/Developer/Xcode/DerivedData")), risk: .safe,
                reason: "Build intermediates. Xcode regenerates them on the next build."
            ),
            CleanupTarget(
                group: .caches, category: "Xcode", title: "Simulator caches",
                shape: .directory(h("Library/Developer/CoreSimulator/Caches")), risk: .safe,
                reason: "Simulator scratch data. Your installed simulators stay."
            ),
            CleanupTarget(
                group: .caches, category: "Xcode", title: "Xcode cache",
                shape: .directory(h("Library/Caches/com.apple.dt.Xcode")), risk: .safe,
                reason: "Index and module cache. Rebuilt when you open a project."
            ),

            CleanupTarget(
                group: .caches, category: "Package managers", title: "npm cache",
                shape: .directory(h(".npm/_cacache")), risk: .safe,
                reason: "Tarball cache. npm refetches anything it needs."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "pnpm store",
                shape: .directory(h("Library/pnpm/store")), risk: .review,
                reason: "Shared package store. Existing installs relink from it, so expect a refetch."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Yarn cache",
                shape: .directory(h("Library/Caches/Yarn")), risk: .safe,
                reason: "Yarn refetches on the next install."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Bun cache",
                shape: .directory(h(".bun/install/cache")), risk: .safe,
                reason: "Bun refetches on the next install."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "SwiftPM cache",
                shape: .directory(h("Library/Caches/org.swift.swiftpm")), risk: .safe,
                reason: "Cloned dependencies. Re-resolved on the next build."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Homebrew downloads",
                shape: .directory(h("Library/Caches/Homebrew")), risk: .safe,
                reason: "Downloaded bottles. Installed formulae are unaffected."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "CocoaPods cache",
                shape: .directory(h("Library/Caches/CocoaPods")), risk: .safe,
                reason: "Downloaded pod sources. Fetched again on the next pod install."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "pip cache",
                shape: .directory(h("Library/Caches/pip")), risk: .safe,
                reason: "Wheel cache. pip refetches when needed."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "uv cache",
                shape: .directory(h(".cache/uv")), risk: .safe,
                reason: "uv refetches on the next sync."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Go build cache",
                shape: .directory(h("Library/Caches/go-build")), risk: .safe,
                reason: "Go rebuilds these objects on demand."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Go module downloads",
                shape: .directory(h("go/pkg/mod/cache/download")), risk: .review,
                reason: "Module zips. Re-downloaded on the next build."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Cargo registry cache",
                shape: .directory(h(".cargo/registry/cache")), risk: .review,
                reason: "Crate archives. Re-downloaded on the next build."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Gradle caches",
                shape: .directory(h(".gradle/caches")), risk: .review,
                reason: "Re-downloaded and rebuilt on the next Gradle run.",
                heldWhileRunning: ["GradleDaemon", "gradle-launcher"]
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Maven repository",
                shape: .directory(h(".m2/repository")), risk: .review,
                reason: "Re-downloaded on the next Maven build."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Playwright browsers",
                shape: .directory(h("Library/Caches/ms-playwright")), risk: .review,
                reason: "Browser binaries. Reinstall with playwright install."
            ),
            CleanupTarget(
                group: .caches, category: "Package managers", title: "Puppeteer browsers",
                shape: .directory(h(".cache/puppeteer")), risk: .review,
                reason: "Browser binaries. Re-downloaded on the next install."
            ),
            CleanupTarget(
                group: .caches, category: "Expo", title: "Simulator app downloads",
                shape: .directory(h(".expo/ios-simulator-app-cache")), risk: .safe,
                reason: "Expo Go and dev client builds. Downloaded again when you open a simulator."
            ),
            CleanupTarget(
                group: .caches, category: "Expo", title: "Android APK downloads",
                shape: .directory(h(".expo/android-apk-cache")), risk: .safe,
                reason: "Expo Go APKs. Downloaded again when you open an emulator."
            ),

            CleanupTarget(
                group: .caches, category: "App caches", title: "User caches",
                shape: .children(h("Library/Caches")), risk: .safe,
                reason: "Per-app scratch data. Apps rebuild what they need.",
                // Listed below under their app, held while it runs. InDesign's
                // folder holds its Recovery files, so it is only offered by its own
                // rule, which leaves Recovery alone.
                excludedChildren: userCachesWithTheirOwnRule
            ),
            CleanupTarget(
                group: .caches, category: "App caches", title: "App web caches",
                shape: .search(roots: [h("Library/Application Support")], names: appCacheNames, maxDepth: 2),
                risk: .safe,
                reason: "Browser engine caches inside desktop apps. Rebuilt the next time the app opens.",
                heldByOwningApp: true
            ),
            CleanupTarget(
                group: .caches, category: "Adobe video apps", title: "Media cache files",
                shape: .directory(h("Library/Application Support/Adobe/Common/Media Cache Files")), risk: .review,
                reason: "Conformed audio and waveforms Premiere, After Effects, Media Encoder and Audition rebuild. Projects open slower the first time after.",
                heldWhileRunning: adobeVideoApps
            ),
            CleanupTarget(
                group: .caches, category: "Adobe video apps", title: "Media cache database",
                shape: .directory(h("Library/Application Support/Adobe/Common/Media Cache")), risk: .review,
                reason: "The index of the media cache. Adobe's video apps rebuild it with the cache.",
                heldWhileRunning: adobeVideoApps
            ),
            CleanupTarget(
                group: .caches, category: "Adobe photo apps", title: "Camera Raw cache",
                shape: .directory(h("Library/Caches/Adobe Camera Raw 2")), risk: .review,
                reason: "Previews Camera Raw rebuilds for Lightroom Classic and Photoshop. Photos load slower in Develop the first time after.",
                heldWhileRunning: ["/Adobe Lightroom Classic", "/Adobe Photoshop", "/Adobe Bridge"]
            ),
            CleanupTarget(
                group: .caches, category: "Adobe photo apps", title: "Catalog previews",
                shape: .namedChildren(base: h("Pictures/Lightroom"), suffix: " Previews.lrdata", excludingSuffixes: ["Smart Previews.lrdata"]),
                risk: .review,
                reason: "Previews Lightroom Classic rebuilds as you browse, so the Library is slower for a while. Previews of photos on a disconnected drive can't be rebuilt until it's back. Smart Previews and the catalog are never touched.",
                heldWhileRunning: ["/Adobe Lightroom Classic"]
            ),
            CleanupTarget(
                group: .caches, category: "Adobe InDesign", title: "Cache, keeping Recovery",
                shape: .nested(base: h("Library/Caches/Adobe InDesign"), depth: 3, leaf: nil), risk: .review,
                reason: "Fonts, thumbnails and previews InDesign rebuilds. InDesign Recovery, which holds unsaved work, is never touched.",
                excludedChildren: ["InDesign Recovery"],
                heldWhileRunning: ["/Adobe InDesign"]
            ),
            CleanupTarget(
                group: .caches, category: "JetBrains IDEs", title: "Old versions' caches",
                shape: .olderVersions(h("Library/Caches/JetBrains")), risk: .review,
                reason: "Indexes from IDE versions you've moved on from. The newest version of each IDE keeps its caches."
            ),
            CleanupTarget(
                group: .caches, category: "Ableton Live", title: "Decoding cache",
                shape: .directory(h("Library/Caches/Ableton/Cache/Decoding")), risk: .review,
                reason: "Compressed audio Live decoded to WAV. It decodes it again when a Set loads.",
                heldWhileRunning: ["/Ableton Live"]
            ),
            CleanupTarget(
                group: .caches, category: "Unity", title: "Package cache",
                shape: .directory(h("Library/Caches/Unity/upm")), risk: .review,
                reason: "Packages Unity downloaded. Downloaded again when a project needs them, so offline installs need a connection until then.",
                heldWhileRunning: ["/Unity.app/", "/Unity Hub.app/"]
            ),
            CleanupTarget(
                group: .caches, category: "App caches", title: "Logs",
                shape: .children(h("Library/Logs")), risk: .safe,
                reason: "Diagnostic logs. Only useful while chasing a specific bug."
            ),

            CleanupTarget(
                group: .builds, category: "Next.js", title: "Next.js build",
                shape: .search(roots: [home], names: [".next"], maxDepth: 7), risk: .safe,
                reason: "Build output and cache. Next.js recreates it on the next dev or build.",
                guardAgainstLiveProjects: true
            ),
            CleanupTarget(
                group: .builds, category: "Turborepo", title: "Turbo cache",
                shape: .search(roots: [home], names: [".turbo"], maxDepth: 7), risk: .safe,
                reason: "Turborepo task cache. Rebuilt on the next run.",
                guardAgainstLiveProjects: true
            ),
            CleanupTarget(
                group: .builds, category: "Web", title: "Dev server cache",
                shape: .search(roots: [home], names: [".svelte-kit", ".vite", ".parcel-cache", ".nuxt", ".angular"], maxDepth: 7),
                risk: .safe,
                reason: "Dev server caches. Rebuilt on the next start.",
                guardAgainstLiveProjects: true
            ),
            CleanupTarget(
                group: .builds, category: "iOS", title: "iOS build",
                shape: .search(roots: [home], names: ["ios/build"], maxDepth: 7), risk: .safe,
                reason: "Local Xcode build products. The next build makes them again.",
                guardAgainstLiveProjects: true
            ),
            CleanupTarget(
                group: .builds, category: "Android", title: "Android build",
                shape: .search(roots: [home], names: ["android/app/build", "android/app/.cxx", "android/.gradle", "android/build"], maxDepth: 8),
                risk: .safe,
                reason: "Gradle build output and native objects. The next build makes them again.",
                guardAgainstLiveProjects: true
            ),
            CleanupTarget(
                group: .builds, category: "Rust", title: "Rust target",
                shape: .search(roots: [home], names: ["target"], maxDepth: 7), risk: .safe,
                reason: "Cargo build output. The next cargo build makes it again.",
                guardAgainstLiveProjects: true,
                requiredSibling: "Cargo.toml"
            ),

            CleanupTarget(
                group: .dependencies, category: "CocoaPods", title: "Pods",
                shape: .search(roots: [home], names: ["ios/Pods"], maxDepth: 7), risk: .review,
                reason: "Installed pods. Run pod install before the next iOS build.",
                guardAgainstLiveProjects: true
            ),

            CleanupTarget(
                group: .devices, category: "iOS Simulator", title: "Simulators",
                shape: .inventory(.simulatorDevices), risk: .caution,
                reason: "A simulator with its installed apps and data."
            ),
            CleanupTarget(
                group: .devices, category: "iOS Simulator", title: "Simulator runtimes",
                shape: .inventory(.simulatorRuntimes), risk: .review,
                reason: "An iOS runtime image. Xcode can download it again."
            ),
            CleanupTarget(
                group: .devices, category: "Xcode", title: "Device support symbols",
                shape: .children(h("Library/Developer/Xcode/iOS DeviceSupport")), risk: .review,
                reason: "Re-downloaded from the device the next time you attach it."
            ),
            CleanupTarget(
                group: .devices, category: "Android emulator", title: "Emulators",
                shape: .inventory(.androidVirtualDevices), risk: .caution,
                reason: "An Android emulator with its installed apps and data."
            ),
            CleanupTarget(
                group: .devices, category: "Android SDK", title: "System images",
                shape: .inventory(.androidSystemImages), risk: .review,
                reason: "An emulator system image. Android Studio can download it again."
            ),
            CleanupTarget(
                group: .devices, category: "Android SDK", title: "NDK",
                shape: .children(sdk + "/ndk"), risk: .caution,
                reason: "A native toolchain. Projects pin a version in build.gradle, so check before removing."
            ),
            CleanupTarget(
                group: .devices, category: "Docker", title: "Docker disk",
                shape: .file(h("Library/Containers/com.docker.docker/Data/vms/0/data/Docker.raw")), risk: .caution,
                reason: "Every image, container and volume, local databases included. Docker makes a fresh empty disk next launch.",
                heldWhileRunning: ["/Docker.app/Contents/MacOS/"]
            ),

            CleanupTarget(
                group: .ai, category: "Codex", title: "Generated images",
                shape: .children(h(".codex/generated_images")), risk: .review,
                reason: "Images Codex made in a past thread.",
                dormantAfterDays: 7
            ),
            CleanupTarget(
                group: .ai, category: "Codex", title: "Visualizations",
                shape: .children(h(".codex/visualizations")), risk: .review,
                reason: "Charts and pages Codex made in a past thread.",
                dormantAfterDays: 7
            ),
            CleanupTarget(
                group: .ai, category: "Codex", title: "Temp files",
                shape: .children(h(".codex/tmp")), risk: .review,
                reason: "Scratch files from finished Codex tasks.",
                excludedChildren: ["arg0", "arg0-macos"],
                dormantAfterDays: 3
            ),
            CleanupTarget(
                group: .ai, category: "Codex", title: "Task scratch",
                shape: .nested(base: h("Documents/Codex"), depth: 3, leaf: "work"), risk: .review,
                reason: "Working files from a Codex task. The task's outputs folder stays.",
                dormantAfterDays: 7
            ),
            CleanupTarget(
                group: .ai, category: "LM Studio", title: "Models",
                shape: .nested(base: h(".lmstudio/models"), depth: 2, leaf: nil), risk: .caution,
                reason: "A local model. Download it again in LM Studio if you need it.",
                heldWhileRunning: ["/LM Studio.app/"]
            ),
            CleanupTarget(
                group: .ai, category: "Ollama", title: "Ollama models",
                shape: .directory(h(".ollama/models")), risk: .reportOnly,
                reason: "Remove models with ollama rm so Ollama's index stays right."
            ),
            CleanupTarget(
                group: .ai, category: "Antigravity", title: "Conversation files",
                shape: .children(h(".gemini/antigravity/brain")), risk: .review,
                reason: "A past Antigravity conversation's screen recordings, screenshots and plans. The chat stays, but these no longer open from it.",
                dormantAfterDays: 14
            ),
            CleanupTarget(
                group: .ai, category: "Claude Code", title: "Session history",
                shape: .directory(h(".claude/projects")), risk: .reportOnly,
                reason: "Claude Code's saved sessions, which /resume and --continue read. Ballast only measures them; remove old ones from Claude Code."
            ),
            CleanupTarget(
                group: .ai, category: "Claude", title: "Claude VM bundles",
                shape: .directory(h("Library/Application Support/Claude/vm_bundles")), risk: .reportOnly,
                reason: "Claude's sandbox images. Claude manages these itself."
            ),

            CleanupTarget(
                group: .apps, category: "Cursor", title: "Cursor state",
                shape: .directory(h("Library/Application Support/Cursor/User/globalStorage")), risk: .reportOnly,
                reason: "Cursor's chat and agent history. Deleting it wipes that history."
            ),
            CleanupTarget(
                group: .apps, category: "VS Code", title: "VS Code state",
                shape: .directory(h("Library/Application Support/Code/User/globalStorage")), risk: .reportOnly,
                reason: "Extension state for VS Code."
            ),
            CleanupTarget(
                group: .apps, category: "Codex", title: "Codex history",
                shape: .directory(h(".codex/sessions")), risk: .reportOnly,
                reason: "Your past Codex conversations."
            ),
            CleanupTarget(
                group: .apps, category: "Backups", title: "Device backups",
                shape: .children(h("Library/Application Support/MobileSync/Backup")), risk: .reportOnly,
                reason: "Local iPhone and iPad backups. Cannot be recovered from Apple."
            ),

            CleanupTarget(
                group: .files, category: "Trash", title: "Trash",
                shape: .directory(h(".Trash")), risk: .caution,
                reason: "Emptying this is final. Check it first."
            ),
            CleanupTarget(
                group: .files, category: "Xcode", title: "Build archives",
                shape: .children(h("Library/Developer/Xcode/Archives")), risk: .caution,
                reason: "Shipped builds with their dSYMs. Keep the ones you may need for crash reports."
            ),
            CleanupTarget(
                group: .files, category: "Downloads", title: "Downloads",
                shape: .directory(h("Downloads")), risk: .reportOnly,
                reason: "Your own files. Shown so you know what the space is for."
            ),
        ]

        if includeDependencies {
            targets.append(CleanupTarget(
                group: .dependencies, category: "node_modules", title: "node_modules",
                shape: .search(roots: [home], names: ["node_modules"], maxDepth: 7), risk: .review,
                reason: "Installed packages. Run your package manager's install before that project runs again.",
                guardAgainstLiveProjects: true
            ))
        }
        return targets
    }
}
