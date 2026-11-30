import Foundation
import Testing
@testable import Ballast

struct AnalyzeTests {
    private let home = "/Users/ballast-analyze-test"

    private func node(_ name: String, _ size: UInt64, dir: Bool = false, _ kids: [DiskNode] = []) -> DiskNode {
        DiskNode(name: name, size: size, isDir: dir, children: kids)
    }

    @Test func smallChildrenFoldIntoOneBucket() {
        var kids = [node("big", 900_000_000), node("a", 10_000_000), node("b", 5_000_000)]
        DiskAnalyzer.prune(&kids, depth: 1)
        #expect(kids.count == 2)
        #expect(kids[0].name == "big")
        #expect(kids[1].isOther && kids[1].other == 2 && kids[1].size == 15_000_000)
    }

    @Test func theDeepestLevelCollapsesEverything() {
        var kids = [node("x", 900_000_000), node("y", 800_000_000)]
        DiskAnalyzer.prune(&kids, depth: DiskAnalyzer.maxDepth)
        #expect(kids.count == 1 && kids[0].other == 2 && kids[0].size == 1_700_000_000)
    }

    @Test func removingAnItemFixesEveryAncestorSize() {
        var root = node("Home", 1000, dir: true, [
            node("code", 700, dir: true, [node("app", 600, dir: true), node("note", 100)]),
            node("misc", 300),
        ])
        let removed = DiskAnalyzer.remove(["code", "app"], from: &root)
        #expect(removed == 600)
        #expect(root.size == 400)
        #expect(root.children[0].size == 100)
        #expect(root.children[0].children.map(\.name) == ["note"])
        #expect(DiskAnalyzer.remove(["nope"], from: &root) == 0)
    }

    @Test func essentialAndSystemLocationsCannotBeTrashed() {
        for path in ["/Documents", "/Downloads", "/Library", "/.ssh", "/.claude", "/Library/Keychains/x",
                     "/Library/Application Support/AddressBook/db", "/Library/Mail/V10", "/Library/Caches"] {
            #expect(TrashGuard.refusal(for: home + path, home: home) != nil, "\(path)")
        }
        #expect(TrashGuard.refusal(for: home, home: home) != nil)
        #expect(TrashGuard.refusal(for: "/etc/hosts", home: home) == "Outside your home folder")
        #expect(TrashGuard.refusal(for: home + "/a/../b", home: home) == "Unsafe path")
    }

    @Test func insideALibraryPackageIsRefusedButTheWholePackageIsNotByRule() {
        #expect(TrashGuard.refusal(for: home + "/Pictures/Holiday.photoslibrary/originals/x.jpg", home: home)?.hasPrefix("Inside") == true)
    }

    @Test func realFilesAreAllowedAndSymlinksAreNot() throws {
        let dir = NSTemporaryDirectory() + "ballast-trash-\(UUID().uuidString)"
        let real = dir + "/projects/big.bin"
        try FileManager.default.createDirectory(atPath: dir + "/projects", withIntermediateDirectories: true)
        try Data(count: 10).write(to: URL(fileURLWithPath: real))
        try FileManager.default.createSymbolicLink(atPath: dir + "/projects/link", withDestinationPath: real)
        defer { try? FileManager.default.removeItem(atPath: dir) }
        let root = URL(fileURLWithPath: dir).resolvingSymlinksInPath().path
        #expect(TrashGuard.refusal(for: root + "/projects/big.bin", home: root) == nil)
        #expect(TrashGuard.refusal(for: root + "/projects/link", home: root) == "It is a symlink")
        #expect(TrashGuard.refusal(for: root + "/projects/missing", home: root) == "It is already gone")
    }

    @Test func scanningMeasuresARealTree() throws {
        let dir = NSTemporaryDirectory() + "ballast-scan-\(UUID().uuidString)"
        try FileManager.default.createDirectory(atPath: dir + "/sub", withIntermediateDirectories: true)
        try Data(count: 2_000_000).write(to: URL(fileURLWithPath: dir + "/sub/a.bin"))
        defer { try? FileManager.default.removeItem(atPath: dir) }
        let result = try #require(DiskAnalyzer.scan(home: dir, counters: ScanCounters()))
        #expect(result.root.size >= 2_000_000)
        #expect(result.root.children.contains { $0.isOther })
    }
}
