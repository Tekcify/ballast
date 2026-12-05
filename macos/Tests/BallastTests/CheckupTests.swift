import Foundation
import Testing
@testable import Ballast

struct CheckupTests {
    private let gb: UInt64 = 1 << 30

    @Test func readsDockerDesktopLimits() {
        #expect(Checkup.dockerLimits(settingsJSON: #"{"Cpus": 3, "MemoryMiB": 3064, "AutoStart": false}"#)
            == Checkup.DockerLimits(memoryMiB: 3064, cpus: 3))
        #expect(Checkup.dockerLimits(settingsJSON: #"{"AutoStart": false}"#) == Checkup.DockerLimits(memoryMiB: nil, cpus: nil))
        #expect(Checkup.dockerLimits(settingsJSON: "not json") == nil)
    }

    @Test func dockerIsCappedAtHalfTheMemoryWithACoreFree() {
        let capped = Checkup.docker(.init(memoryMiB: 3064, cpus: 3), ramBytes: 16 * gb, cores: 8)
        #expect(capped.passed == true)
        #expect(Checkup.docker(.init(memoryMiB: 12_288, cpus: 4), ramBytes: 16 * gb, cores: 8).passed == false)
        #expect(Checkup.docker(.init(memoryMiB: 4_096, cpus: 8), ramBytes: 16 * gb, cores: 8).detail.contains("Leave at least one CPU"))
        #expect(Checkup.docker(.init(memoryMiB: nil, cpus: nil), ramBytes: 16 * gb, cores: 8).passed == false)
        #expect(Checkup.docker(nil, ramBytes: 16 * gb, cores: 8).passed == nil)
    }

    @Test func readsDockerReclaimedSpace() {
        let output = "Deleted build cache objects:\nabc\n\nTotal reclaimed space: 1.25GB\nTotal reclaimed space: 512kB\n"
        #expect(Checkup.reclaimed(output) == 1_250_512_000)
        #expect(Checkup.parseSize("0B") == 0)
        #expect(Checkup.parseSize("lots") == nil)
    }

    @Test func readsChromeMemorySaver() {
        #expect(Checkup.chromeMemorySaver(localStateJSON: #"{"performance_tuning": {"high_efficiency_mode": {"state": 2}}}"#) == true)
        #expect(Checkup.chromeMemorySaver(localStateJSON: #"{"performance_tuning": {"high_efficiency_mode": {"state": 0}}}"#) == false)
        #expect(Checkup.chromeMemorySaver(localStateJSON: #"{"performance_tuning": {}}"#) == false)
        #expect(Checkup.chromeMemorySaver(localStateJSON: #"{"browser": {}}"#) == nil)
        #expect(Checkup.chrome(nil, installed: false).passed == nil)
    }

    @Test func findsTheNodeCapInShellFiles() {
        #expect(Checkup.nodeCap(shellFiles: ["export PATH=x\nexport NODE_OPTIONS=\"--max-old-space-size=2048 --no-warnings\"\n"]) == 2048)
        #expect(Checkup.nodeCap(shellFiles: ["# export NODE_OPTIONS=--max-old-space-size=4096"]) == nil)
        #expect(Checkup.node(nil, environment: "--max-old-space-size=3072", installed: true).passed == true)
        #expect(Checkup.node(nil, environment: nil, installed: true).detail.contains("NODE_OPTIONS=--max-old-space-size=4096"))
        #expect(Checkup.node(nil, environment: nil, installed: false).passed == nil)
    }

    @Test func spotlightOffersOnlyTheFoldersStillIndexed() {
        let item = Checkup.spotlight(roots: ["/Users/me/code/a", "/Users/me/code/b"]) { $0.hasSuffix("/a") }
        #expect(item.passed == false)
        #expect(item.action == .keepSpotlightOut(["/Users/me/code/b"]))
        #expect(Checkup.spotlight(roots: ["/Users/me/code/a"]) { _ in true }.passed == true)
        #expect(Checkup.spotlight(roots: []) { _ in false }.passed == nil)
    }

    @Test func projectRootsAreCodeProjectsUnderHome() {
        let workspaces = [
            OpenWorkspace(name: "shop", roots: ["/Users/me/code/shop", "/Users/me", "/Users/me/code/api"]),
            OpenWorkspace(name: "x", roots: ["/Volumes/Work/x", "/Users/me/code/shop", "/Users/me/Documents/Job Hunt"]),
        ]
        let entries: [String: [String]] = [
            "/Users/me/code/shop": [".git", "src"],
            "/Users/me": [".git"],
            "/Users/me/code/api": ["Api.csproj"],
            "/Volumes/Work/x": ["package.json"],
            "/Users/me/Documents/Job Hunt": ["cv.pdf", "letter.docx"],
        ]
        #expect(Checkup.projectRoots(workspaces, home: "/Users/me") { entries[$0] ?? [] } == ["/Users/me/code/api", "/Users/me/code/shop"])
    }

    @Test func markerIsCreatedAndNothingElseChanges() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-spot-\(UUID().uuidString)").path
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: folder) }
        #expect(Checkup.keepSpotlightOut([folder, folder + "/missing"]) == [folder])
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder) == [".metadata_never_index"])
        #expect(Checkup.keepSpotlightOut([folder]) == [folder])
    }

    @Test func scoreCountsOnlyInstalledTools() {
        let items = [
            CheckItem(id: "a", title: "", passed: true, detail: ""),
            CheckItem(id: "b", title: "", passed: false, detail: ""),
            CheckItem(id: "c", title: "", passed: nil, detail: ""),
        ]
        #expect(Checkup.score(items) == "1 of 2 set up")
    }
}
