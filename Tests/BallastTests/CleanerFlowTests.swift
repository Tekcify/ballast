import Foundation
import Testing
@testable import Ballast

struct CleanerFlowTests {
    @Test func cleanerDeletesKnownBuildOutputAndRefusesEverythingElse() async throws {
        let manager = FileManager.default
        let home = manager.temporaryDirectory.appendingPathComponent("ballast-clean-\(UUID().uuidString)").path
        defer { try? manager.removeItem(atPath: home) }

        let next = home + "/code/web/.next"
        let iosBuild = home + "/code/app/ios/build"
        let source = home + "/code/web/src"
        let history = home + "/.codex/sessions/2026"
        for folder in [next, iosBuild, source, history] {
            try manager.createDirectory(atPath: folder, withIntermediateDirectories: true)
            manager.createFile(atPath: folder + "/file", contents: Data(repeating: 1, count: 2048))
        }

        func item(_ path: String, action: CleanupAction = .removePath) -> CleanupItem {
            CleanupItem(
                path: path, title: (path as NSString).lastPathComponent, category: "test", risk: .safe,
                reason: "r", sizeBytes: 2048, lastTouched: Date().addingTimeInterval(-86_400), action: action
            )
        }

        let report = await Cleaner(home: home).clean([
            item(next),
            item(iosBuild),
            item(source),
            item(history),
            item(home + "/whatever", action: .simulatorDevice(udid: "not-a-uuid")),
        ]) { _ in }

        #expect(!manager.fileExists(atPath: next))
        #expect(!manager.fileExists(atPath: iosBuild))
        #expect(manager.fileExists(atPath: source))
        #expect(manager.fileExists(atPath: history))
        #expect(report.removed == 2)

        let reasons = Dictionary(uniqueKeysWithValues: report.failures.map { ($0.path, $0.reason) })
        #expect(reasons[source] == "not a path Ballast knows how to clean")
        #expect(reasons[history] == "inside .codex, which Ballast never deletes from")
        #expect(reasons[home + "/whatever"] == "not a simulator identifier")
    }
}
