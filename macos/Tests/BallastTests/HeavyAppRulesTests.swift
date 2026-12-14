import Foundation
import Testing
@testable import Ballast

/// Heavy apps phase 2b: Lightroom Classic catalog previews, InDesign's cache without
/// its Recovery folder, and caches of JetBrains IDE versions you've moved on from.
struct HeavyAppRulesTests {
    @Test func onlyOlderVersionsOfEachProductAreOffered() {
        let names = [
            "IntelliJIdea2024.3", "IntelliJIdea2025.1", "WebStorm2025.1",
            "PyCharm2024.2", "PyCharm2024.10", "JetBrainsClient2024.3", "JetBrainsClient2024.3.1",
            "Daemon", "log", "Toolbox", "PyCharm2024", "Rider1.2", "GoLand2024.x",
        ]
        #expect(CleanupTarget.olderVersionFolders(names) == ["IntelliJIdea2024.3", "JetBrainsClient2024.3", "PyCharm2024.2"])
        #expect(CleanupTarget.olderVersionFolders(["WebStorm2025.1"]).isEmpty)
    }

    @Test func theGuardAllowsOnlyWhatTheNewRulesName() {
        let home = "/Users/ballast-rules-test"
        let guardrail = DeletionGuard(home: home, targets: CleanupTarget.all(home: home, includeDependencies: true))
        let lightroom = home + "/Pictures/Lightroom"
        #expect(guardrail.rejection(for: lightroom + "/Lightroom Catalog Previews.lrdata") == nil)
        #expect(guardrail.rejection(for: lightroom + "/Lightroom Catalog Smart Previews.lrdata") != nil)
        #expect(guardrail.rejection(for: lightroom + "/Lightroom Catalog.lrcat") != nil)
        #expect(guardrail.rejection(for: lightroom + "/Lightroom Catalog Helper.lrdata") != nil)
        #expect(guardrail.rejection(for: lightroom) != nil)
        #expect(guardrail.rejection(for: lightroom + "/Lightroom Catalog Previews.lrdata/inside") != nil)

        let indesign = home + "/Library/Caches/Adobe InDesign"
        #expect(guardrail.rejection(for: indesign + "/Version 21.0/en_US/Cached Data") == nil)
        #expect(guardrail.rejection(for: indesign + "/Version 21.0/en_US/InDesign Recovery") != nil)
        #expect(guardrail.rejection(for: indesign + "/Version 21.0/en_US") != nil)
        #expect(guardrail.rejection(for: indesign) != nil)

        let jetbrains = home + "/Library/Caches/JetBrains"
        #expect(guardrail.rejection(for: jetbrains + "/WebStorm2024.1") == nil)
        #expect(guardrail.rejection(for: jetbrains) != nil)
        #expect(guardrail.rejection(for: jetbrains + "/Toolbox") != nil)
        #expect(guardrail.rejection(for: jetbrains + "/log") != nil)
        #expect(guardrail.rejection(for: jetbrains + "/WebStorm2024.1/index") != nil)
    }

    @Test func eachNewRuleWaitsForItsAppOrNeedsNone() {
        let targets = CleanupTarget.all(home: "/Users/x", includeDependencies: true)
        let previews = targets.first { $0.title == "Catalog previews" }
        let indesign = targets.first { $0.title == "Cache, keeping Recovery" }
        let jetbrains = targets.first { $0.title == "Old versions' caches" }
        #expect(previews?.risk == .review && previews?.heldWhileRunning == ["/Adobe Lightroom Classic"])
        #expect(indesign?.risk == .review && indesign?.heldWhileRunning == ["/Adobe InDesign"])
        #expect(jetbrains?.risk == .review)
        #expect(targets.first { $0.title == "User caches" }?.excludedChildren.contains("JetBrains") == true)
    }

    /// A real scan of a made-up home folder offers exactly the right paths.
    @Test func aScanOffersPreviewsCacheAndOldVersionsButNothingElse() async throws {
        let home = FileManager.default.temporaryDirectory
            .appendingPathComponent("ballast-rules-\(UUID().uuidString)").path
        defer { try? FileManager.default.removeItem(atPath: home) }
        let folders = [
            "Pictures/Lightroom/Lightroom Catalog Previews.lrdata/1",
            "Pictures/Lightroom/Lightroom Catalog Smart Previews.lrdata/1",
            "Library/Caches/Adobe InDesign/Version 21.0/en_US/InDesign Recovery",
            "Library/Caches/Adobe InDesign/Version 21.0/en_US/Cached Data",
            "Library/Caches/JetBrains/WebStorm2024.1/index",
            "Library/Caches/JetBrains/WebStorm2025.1/index",
        ]
        for folder in folders {
            try FileManager.default.createDirectory(atPath: home + "/" + folder, withIntermediateDirectories: true)
            // The scanner leaves out anything under 1 MB.
            try Data(repeating: 1, count: 1_200_000).write(to: URL(fileURLWithPath: home + "/" + folder + "/blob"))
        }
        try Data("catalog".utf8).write(to: URL(fileURLWithPath: home + "/Pictures/Lightroom/Lightroom Catalog.lrcat"))

        let collected = Collected()
        await StorageScanner(home: home).scan(onProgress: { _ in }, onItems: { items in collected.add(items) })
        let offered = Set(collected.items.filter(\.risk.isSelectable).map(\.path))
            .filter { !$0.hasSuffix("/Library/Caches") && $0.hasPrefix(home) }

        #expect(offered.contains(home + "/Pictures/Lightroom/Lightroom Catalog Previews.lrdata"))
        #expect(offered.contains(home + "/Library/Caches/Adobe InDesign/Version 21.0/en_US/Cached Data"))
        #expect(offered.contains(home + "/Library/Caches/JetBrains/WebStorm2024.1"))
        for path in offered {
            #expect(!path.contains("Smart Previews"), "\(path)")
            #expect(!path.contains("InDesign Recovery"), "\(path)")
            #expect(!path.hasSuffix(".lrcat"), "\(path)")
            #expect(!path.hasSuffix("WebStorm2025.1"), "\(path)")
            #expect(path != home + "/Library/Caches/JetBrains" && path != home + "/Library/Caches/Adobe InDesign", "\(path)")
        }
    }
}

private final class Collected: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: [CleanupItem] = []
    var items: [CleanupItem] { lock.withLock { stored } }
    func add(_ items: [CleanupItem]) { lock.withLock { stored.append(contentsOf: items) } }
}
