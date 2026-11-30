import Foundation
import Testing
@testable import Ballast

struct AppCatalogTests {
    private let home = "/Users/ballast-apps-test"

    private func app(
        id: String = "com.example.Notable", name: String = "Notable",
        path: String = "/Applications/Notable.app", locked: String? = nil
    ) -> InstalledApp {
        InstalledApp(path: path, name: name, bundleID: id, version: "1", bytes: 10, leftovers: [],
                     lastUsed: nil, isMenuBarApp: false, lockedReason: locked)
    }

    @Test func bundleIdentifiersMustLookLikeBundleIdentifiers() {
        #expect(AppCatalog.isValidBundleID("com.example.Notable"))
        #expect(!AppCatalog.isValidBundleID("Notable"))
        #expect(!AppCatalog.isValidBundleID("com.example/../x"))
        #expect(!AppCatalog.isValidBundleID("com.exa mple.x"))
    }

    @Test func systemAndManagedAppsAreLocked() {
        #expect(AppCatalog.lockedReason(bundleID: "com.apple.Safari", path: "/Applications/Safari.app") != nil)
        #expect(AppCatalog.lockedReason(bundleID: "com.apple.dt.Xcode", path: "/System/Applications/X.app") != nil)
        #expect(AppCatalog.lockedReason(bundleID: "com.crowdstrike.falcon.UI", path: "/Applications/Falcon.app") != nil)
        #expect(AppCatalog.lockedReason(bundleID: "com.example.Notable", path: "/Applications/Notable.app") == nil)
    }

    @Test func genericNamesNeverMatchFoldersByName() {
        #expect(AppCatalog.matchableNames(name: "Music", path: "/Applications/Music.app", bundleID: "com.example.m").isEmpty)
        #expect(AppCatalog.matchableNames(name: "Notable", path: "/Applications/Notable.app", bundleID: "com.example.n") == ["Notable"])
        #expect(AppCatalog.matchableNames(name: "Notable", path: "/Applications/Notable.app", bundleID: "com.apple.n").isEmpty)
    }

    @Test func onlyKnownLocationsAreAllowedAsLeftovers() {
        let a = app()
        #expect(AppRemoval.allows(leftover: home + "/Library/Caches/com.example.Notable", of: a, home: home))
        #expect(AppRemoval.allows(leftover: home + "/Library/Preferences/com.example.Notable.plist", of: a, home: home))
        #expect(AppRemoval.allows(leftover: home + "/Library/Application Support/Notable", of: a, home: home))
        #expect(!AppRemoval.allows(leftover: home + "/Library/Application Support/Other", of: a, home: home))
        #expect(!AppRemoval.allows(leftover: home + "/Documents/Notable", of: a, home: home))
        #expect(!AppRemoval.allows(leftover: home + "/Library/Caches/com.example.Notable/../../Mail", of: a, home: home))
        #expect(!AppRemoval.allows(leftover: "/Library/Caches/com.example.Notable", of: a, home: home))
    }

    @Test func removalRefusesLockedAndMisplacedApps() {
        #expect(AppRemoval.refusal(for: app(locked: "Part of macOS"), home: home) == "Part of macOS")
        #expect(AppRemoval.refusal(for: app(path: "/Users/other/Notable.app"), home: home) == "Not in an Applications folder")
        #expect(AppRemoval.refusal(for: app(path: "/Applications/Notable"), home: home) == "Not in an Applications folder")
        #expect(AppRemoval.refusal(for: app(path: "/Applications/Missing.app"), home: home)?.contains("changed since the scan") == true)
    }

    @Test func spotlightDatesParse() {
        #expect(AppCatalog.parseSpotlightDate("1970-01-02 00:00:00 +0000") == Date(timeIntervalSince1970: 86_400))
        #expect(AppCatalog.parseSpotlightDate("(null)") == nil)
    }

    @Test func unusedMeansNotOpenedForTheWholePeriod() {
        var a = app()
        let now = Date()
        a.lastUsed = now.addingTimeInterval(-200 * 86_400)
        #expect(a.isUnused(since: 90, now: now))
        a.lastUsed = now.addingTimeInterval(-10 * 86_400)
        #expect(!a.isUnused(since: 90, now: now))
        a.lastUsed = nil
        #expect(!a.isUnused(since: 90, now: now))
    }

    @Test func realBundlesAreDiscoveredAndSized() throws {
        let dir = NSTemporaryDirectory() + "ballast-apps-\(UUID().uuidString)"
        let bundle = dir + "/Applications/Demo.app/Contents"
        try FileManager.default.createDirectory(atPath: bundle, withIntermediateDirectories: true)
        let plist: [String: Any] = ["CFBundleIdentifier": "com.example.demo", "CFBundleName": "Demo", "LSUIElement": true]
        try PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0)
            .write(to: URL(fileURLWithPath: bundle + "/Info.plist"))
        try Data(count: 50_000).write(to: URL(fileURLWithPath: bundle + "/blob"))
        defer { try? FileManager.default.removeItem(atPath: dir) }

        let found = AppCatalog.appBundles(home: dir).filter { $0.hasPrefix(dir) }
        #expect(found == [dir + "/Applications/Demo.app"])
        let info = try #require(AppCatalog.info(at: found[0]))
        #expect(info.bundleID == "com.example.demo")
        #expect(info.isMenuBarApp)
        #expect(DiskSize.bytes(at: found[0]) >= 50_000)
    }
}
