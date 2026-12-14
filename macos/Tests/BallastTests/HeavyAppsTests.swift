import Foundation
import Testing
@testable import Ballast

@MainActor
struct HeavyAppsTests {
    private let home = "/Users/ballast-heavy-test"
    private var targets: [CleanupTarget] { CleanupTarget.all(home: home, includeDependencies: true) }
    private var guardrail: DeletionGuard { DeletionGuard(home: home, targets: targets) }

    private func group(_ name: String, path: String?, gb: Double) -> AppGroup {
        AppGroup(id: name, name: name, bundleIdentifier: nil, bundlePath: path, projectPath: nil, pids: [1],
                 memoryBytes: UInt64(gb * 1_073_741_824), cpuPercent: 0, isApproximate: false, isSystemOwned: false,
                 isRunningApp: true, isFrontmost: false, isHidden: false, startedAt: Date())
    }

    @Test func theSheetIsTheSharedOne() throws {
        let shared = try String(contentsOf: URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("shared/heavy-apps/heavy-apps.json"), encoding: .utf8)
        #expect(HeavyAppsSheet.json + "\n" == shared, "run scripts/sync-shared.sh")
    }

    @Test func theSheetIsWellFormed() throws {
        let sheet = try #require(HeavyApps.sheet)
        #expect(sheet.apps.count >= 30)
        #expect(Set(sheet.apps.map(\.id)).count == sheet.apps.count)
        for app in sheet.apps {
            #expect(!(app.match.mac + app.match.windows + (app.match.web ?? [])).filter { !$0.isEmpty }.isEmpty, "\(app.id) has no pattern")
            for tip in app.tips {
                switch tip.kind {
                case .show: #expect(!(tip.title ?? "").isEmpty, "\(app.id) show tip needs a title")
                case .know: #expect(!(tip.text ?? "").isEmpty, "\(app.id) know tip needs text")
                }
            }
            #expect(Set(app.checkup).isSubset(of: ["docker", "chrome", "node"]), "\(app.id) names an unknown Checkup line")
        }
    }

    /// Every one-click fix confirmed for the Mac is a Storage rule this Mac has, rebuildable, and locked while the app runs.
    @Test func everyStorageLinkIsAMacRuleHeldByItsApp() throws {
        let sheet = try #require(HeavyApps.sheet)
        for app in sheet.apps where !app.match.mac.isEmpty {
            for title in app.macStorage {
                guard let target = targets.first(where: { $0.title == title }) else {
                    Issue.record("\(app.id) confirms \(title) for the Mac, which no Mac rule has")
                    continue
                }
                #expect(target.risk == .safe || target.risk == .review, "\(title) must rebuild")
                if target.risk == .review {
                    #expect(!target.heldWhileRunning.isEmpty || title == "Derived data" || title == "Xcode cache" || title == "Old versions' caches",
                            "\(title) must wait for its app to quit")
                }
            }
        }
    }

    /// Support grows by release: everything confirmed says when it arrived and where it was confirmed.
    @Test func everyConfirmationNamesItsReleaseAndSource() throws {
        let sheet = try #require(HeavyApps.sheet)
        let platforms: Set<String> = ["mac", "windows", "web"]
        func release(_ text: String) -> Bool { text.wholeMatch(of: /\d+\.\d+/) != nil }
        func valid(_ proofs: [String: HeavyApp.Proof], _ what: String) {
            #expect(Set(proofs.keys).isSubset(of: platforms), "\(what) names an unknown platform")
            for (platform, proof) in proofs {
                #expect(release(proof.since), "\(what) on \(platform): since must be a release such as 1.6")
                #expect(!proof.source.isEmpty, "\(what) on \(platform) needs a source")
            }
        }
        for app in sheet.apps {
            #expect(release(app.since), "\(app.id): since must be a release")
            valid(app.checked, app.id)
            for rule in app.storage { valid(rule.checked, "\(app.id) \(rule.title)") }
            for tip in app.tips {
                let what = "\(app.id) tip \(tip.title ?? tip.text ?? "")"
                valid(tip.checked ?? [:], what)
                // A setting can only be confirmed where it has a menu path; a note anywhere it applies.
                for platform in (tip.checked ?? [:]).keys where tip.kind == .show {
                    let path = platform == "mac" ? tip.mac : platform == "windows" ? tip.windows : tip.web
                    #expect(!(path ?? "").isEmpty, "\(what) is confirmed on \(platform) without a path there")
                }
                if tip.checked?["web"] != nil { #expect(!(tip.web ?? "").isEmpty, "\(what) is confirmed for the web without web wording") }
            }
        }
    }

    @Test func unconfirmedTipsAndFixesStayHidden() throws {
        let sheet = try #require(HeavyApps.sheet)
        for app in sheet.apps {
            #expect(app.macTips.allSatisfy { $0.checked?["mac"] != nil }, "\(app.id) shows an unconfirmed tip")
            #expect(Set(app.macStorage).isSubset(of: Set(app.storage.filter { $0.checked["mac"] != nil }.map(\.title))))
        }
        // InDesign's Windows cache layout and Camera Raw's Windows folder are still to confirm.
        let photoshop = try #require(sheet.apps.first { $0.id == "photoshop" })
        #expect(photoshop.macStorage == ["Camera Raw cache"])
        #expect(photoshop.storage.first?.checked["windows"] == nil)
    }

    @Test func runningAppsAreMatchedByPathOrName() throws {
        let groups = [
            group("Adobe Photoshop 2026", path: "/Applications/Adobe Photoshop 2026/Adobe Photoshop 2026.app", gb: 6),
            group("Figma", path: "/Applications/Figma.app", gb: 2),
            group("TextEdit", path: "/System/Applications/TextEdit.app", gb: 0.1),
            group("Jupyter", path: nil, gb: 3),
        ]
        let running = HeavyApps.running(in: groups)
        // Figma is confirmed in the browser only, so on a Mac its row waits.
        #expect(running.map(\.app.id) == ["photoshop", "jupyter"])
        #expect(running.first?.group.name == "Adobe Photoshop 2026")
    }

    @Test func aRowWaitsUntilTheAppOrOneOfItsFixesIsConfirmed() throws {
        let sheet = try #require(HeavyApps.sheet)
        for app in sheet.apps {
            #expect(app.shownOnMac == (app.checked["mac"] != nil || !app.macStorage.isEmpty), "\(app.id)")
        }
        // Photoshop shows for its confirmed Camera Raw fix; Illustrator has nothing confirmed yet.
        #expect(try #require(sheet.apps.first { $0.id == "photoshop" }).shownOnMac)
        #expect(try #require(sheet.apps.first { $0.id == "illustrator" }).shownOnMac == false)
        // A hidden entry still claims its app, so nothing else is listed in its place.
        let groups = [group("Adobe Illustrator 2026", path: "/Applications/Adobe Illustrator 2026/Adobe Illustrator.app", gb: 5)]
        #expect(HeavyApps.running(in: groups).isEmpty)
    }

    @Test func anAppIsListedOnceEvenWithTwoCopies() {
        let groups = [
            group("Unity", path: "/Applications/Unity/Hub/Editor/6000.0/Unity.app", gb: 4),
            group("Unity Hub", path: "/Applications/Unity Hub.app", gb: 1),
        ]
        #expect(HeavyApps.running(in: groups).map(\.app.id) == ["unity"])
    }

    @Test func theNewCachesHaveExactPathsAndLocks() {
        let expected: [(String, String, String)] = [
            ("Media cache files", "Library/Application Support/Adobe/Common/Media Cache Files", "/Applications/Adobe Premiere 2026/Adobe Premiere 2026.app/Contents/MacOS/Adobe Premiere 2026"),
            ("Media cache database", "Library/Application Support/Adobe/Common/Media Cache", "/Applications/Adobe After Effects 2026/Adobe After Effects 2026.app/Contents/MacOS/After Effects"),
            ("Camera Raw cache", "Library/Caches/Adobe Camera Raw 2", "/Applications/Adobe Lightroom Classic/Adobe Lightroom Classic.app/Contents/MacOS/Adobe Lightroom Classic"),
            ("Decoding cache", "Library/Caches/Ableton/Cache/Decoding", "/Applications/Ableton Live 12 Suite.app/Contents/MacOS/Live"),
            ("Package cache", "Library/Caches/Unity/upm", "/Applications/Unity Hub.app/Contents/MacOS/Unity Hub"),
        ]
        for (title, path, holder) in expected {
            let target = targets.first { $0.title == title }
            guard case .directory(let found)? = target?.shape else {
                Issue.record("\(title) is not a single folder")
                continue
            }
            #expect(found == home + "/" + path)
            #expect(target?.risk == .review)
            #expect(target?.heldWhileRunning.contains { holder.contains($0) } == true, "\(title) not held by \(holder)")
            #expect(guardrail.rejection(for: found) == nil)
            #expect(guardrail.rejection(for: found + "/inside") != nil)
        }
    }

    /// The generic Library/Caches list leaves these to their own rules, and never
    /// offers InDesign's folder, which holds its Recovery files. The guard refuses
    /// them too, so no other route can delete them.
    @Test func genericCachesLeaveAppFoldersToTheirOwnRules() {
        let user = targets.first { $0.title == "User caches" }
        #expect(user?.excludedChildren.isSuperset(of: ["Adobe Camera Raw 2", "Ableton", "Unity", "Adobe InDesign"]) == true)
        #expect(guardrail.rejection(for: home + "/Library/Caches/Adobe InDesign") != nil)
        #expect(guardrail.rejection(for: home + "/Library/Caches/Adobe InDesign/Version 21.0/en_US/InDesign Recovery") != nil)
        #expect(guardrail.rejection(for: home + "/Library/Caches/Ableton") != nil)
        #expect(guardrail.rejection(for: home + "/Library/Caches/Unity") != nil)
        #expect(guardrail.rejection(for: home + "/Library/Caches/com.example.app") == nil)
    }
}
