import Foundation
import Testing
@testable import Ballast

struct UpdateFeedTests {
    private let sha = String(repeating: "ab", count: 32)

    private func feed(version: String = "1.1", url: String = "https://cdn.tekcify.com/ballast/1.1/Ballast-1.1-mac.dmg", sha: String? = nil) -> Data {
        let json = """
        {"version": "\(version)", "notes": "Tray fixes.",
         "mac": {"url": "\(url)", "sha256": "\(sha ?? self.sha)"},
         "windows-x64": {"url": "https://cdn.tekcify.com/x.exe", "sha256": "\(self.sha)"}}
        """
        return Data(json.utf8)
    }

    @Test func parsesVersions() {
        #expect(UpdateFeed.parseVersion("1.1") == [1, 1, 0, 0])
        #expect(UpdateFeed.parseVersion("v2.0.3") == [2, 0, 3, 0])
        #expect(UpdateFeed.parseVersion("1.2-beta") == [1, 2, 0, 0])
        #expect(UpdateFeed.parseVersion("beta") == nil)
        #expect(UpdateFeed.parseVersion("1.2.3.4.5") == nil)
        #expect(UpdateFeed.parseVersion(nil) == nil)
    }

    @Test func comparesNumerically() {
        #expect(UpdateFeed.isNewer([1, 10, 0, 0], than: [1, 9, 0, 0]))
        #expect(UpdateFeed.isNewer([1, 1, 0, 0], than: [1, 0, 0, 0]))
        #expect(!UpdateFeed.isNewer([1, 1, 0, 0], than: [1, 1, 0, 0]))
        #expect(!UpdateFeed.isNewer([1, 0, 0, 0], than: [1, 1, 0, 0]))
    }

    @Test func labelsDropTrailingZeros() {
        #expect(UpdateFeed.label([1, 1, 0, 0]) == "1.1")
        #expect(UpdateFeed.label([1, 1, 2, 0]) == "1.1.2")
        #expect(UpdateFeed.label([2, 0, 0, 0]) == "2.0")
    }

    @Test func readsTheMacBuild() throws {
        let release = try #require(UpdateFeed.parse(feed()))
        #expect(release.label == "1.1")
        #expect(release.notes == "Tray fixes.")
        #expect(release.url.lastPathComponent == "Ballast-1.1-mac.dmg")
        #expect(release.sha256 == sha)
    }

    @Test func refusesUnsafeOrBrokenFeeds() {
        #expect(UpdateFeed.parse(feed(url: "http://cdn.tekcify.com/x.dmg")) == nil)
        #expect(UpdateFeed.parse(feed(url: "file:///tmp/x.dmg")) == nil)
        #expect(UpdateFeed.parse(feed(sha: "abc")) == nil)
        #expect(UpdateFeed.parse(feed(version: "soon")) == nil)
        #expect(UpdateFeed.parse(Data("<html>".utf8)) == nil)
        #expect(UpdateFeed.parse(feed(), key: "linux") == nil)
    }

    @Test func allowsPlainHttpOnlyOnThisMachine() {
        #expect(UpdateFeed.parse(feed(url: "http://127.0.0.1:8765/b.dmg")) != nil)
        #expect(UpdateFeed.parse(feed(url: "http://localhost/b.dmg")) != nil)
    }

    @Test func refusesToReplaceFromReadOnlyPlaces() {
        #expect(!Updater.canReplace(URL(fileURLWithPath: "/Volumes/Ballast/Ballast.app")))
        #expect(!Updater.canReplace(URL(fileURLWithPath: "/private/var/folders/x/AppTranslocation/y/d/Ballast.app")))
    }

    @Test func hashesFiles() throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-sha-\(UUID().uuidString)")
        try Data("ballast".utf8).write(to: file)
        defer { try? FileManager.default.removeItem(at: file) }
        #expect(try UpdateFeed.sha256(of: file) == "45ec175171d9c8478fdd14b3f211b3409d647ef3ac51e2d0d8b6f6abe119b891")
    }
}
