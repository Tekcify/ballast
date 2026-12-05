import Foundation
import Testing
@testable import Ballast

struct StorageGuardScopeTests {
    private let home = "/Users/ballast-scope-test"

    private var guardrail: DeletionGuard {
        DeletionGuard(home: home, targets: CleanupTarget.all(home: home, includeDependencies: true))
    }

    @Test func codexScratchIsAllowedButItsHistoryIsNot() {
        #expect(guardrail.rejection(for: home + "/.codex/generated_images/thread-1") == nil)
        #expect(guardrail.rejection(for: home + "/.codex/visualizations/thread-1") == nil)
        #expect(guardrail.rejection(for: home + "/.codex/tmp/task-1") == nil)
        #expect(guardrail.rejection(for: home + "/.codex/sessions/2026") == "inside .codex, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/.codex/generated_images") == "inside .codex, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/.codex/memories/x") == "inside .codex, which Ballast never deletes from")
    }

    @Test func antigravityConversationFilesAreAllowedButNothingElseInGemini() {
        #expect(guardrail.rejection(for: home + "/.gemini/antigravity/brain/07455120-dec0") == nil)
        #expect(guardrail.rejection(for: home + "/.gemini/antigravity/brain") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/.gemini/antigravity/conversations/x") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/.gemini/oauth_creds.json") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/.gemini/antigravity/brain/x/.git") != nil)
    }

    @Test func claudeCodeSessionsAreOnlyMeasured() {
        #expect(guardrail.rejection(for: home + "/.claude/projects") == "inside .claude, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/.claude/projects/-Users-me-code") == "inside .claude, which Ballast never deletes from")
        let target = CleanupTarget.all(home: home, includeDependencies: true).first { $0.title == "Session history" }
        #expect(target?.risk == .reportOnly)
    }

    @Test func codexTaskWorkFoldersAreAllowedButOutputsStay() {
        #expect(guardrail.rejection(for: home + "/Documents/Codex/2026-10-26/task/work") == nil)
        #expect(guardrail.rejection(for: home + "/Documents/Codex/2026-10-26/task/outputs") == "inside Documents, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Documents/Codex/2026-10-26/task") == "inside Documents, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Documents/Codex/2026-10-26/task/work/.git/work") == "inside Documents, which Ballast never deletes from")
    }

    @Test func projectBuildFoldersNeedTheirPlatformParent() {
        #expect(guardrail.rejection(for: home + "/code/app/ios/build") == nil)
        #expect(guardrail.rejection(for: home + "/code/app/android/app/build") == nil)
        #expect(guardrail.rejection(for: home + "/code/app/android/app/.cxx") == nil)
        #expect(guardrail.rejection(for: home + "/code/app/ios/Pods") == nil)
        #expect(guardrail.rejection(for: home + "/code/app/build") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/code/app/Pods") == "not a path Ballast knows how to clean")
    }

    @Test func appWebCachesAreScopedToApplicationSupport() {
        #expect(guardrail.rejection(for: home + "/Library/Application Support/Cursor/CachedData") == nil)
        #expect(guardrail.rejection(for: home + "/Library/Application Support/Cursor") == "inside Library, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Library/Application Support/Cursor/User/globalStorage") == "inside Library, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/code/Cache") == "not a path Ballast knows how to clean")
    }

    @Test func emulatorsAndSystemImagesHaveExactShapes() {
        #expect(guardrail.rejection(for: home + "/.android/avd/Pixel_8.avd") == nil)
        #expect(guardrail.rejection(for: home + "/.android/avd/Pixel_8.ini") == nil)
        #expect(guardrail.rejection(for: home + "/Library/Android/sdk/system-images/android-29/google_apis/arm64-v8a") == nil)
        #expect(guardrail.rejection(for: home + "/Library/Android/sdk/system-images/android-29") == "inside Library, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Library/Android/sdk/platforms/android-35") == "inside Library, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Library/Containers/com.docker.docker/Data/vms/0/data/Docker.raw") == nil)
    }

    @Test func keptTargetsAreNeverDeletable() {
        #expect(guardrail.rejection(for: home + "/Library/Application Support/Claude/vm_bundles") != nil)
        #expect(guardrail.rejection(for: home + "/.ollama/models") != nil)
    }
}

struct StoragePlanningTests {
    private struct Entry { var path: String; var selectable: Bool }

    @Test func nestedPathsCollapseIntoTheirClearableParent() {
        let entries = [
            Entry(path: "/h/code/web/.next/cache", selectable: true),
            Entry(path: "/h/code/web/.next", selectable: true),
            Entry(path: "/h/Downloads", selectable: false),
            Entry(path: "/h/Downloads/app/node_modules", selectable: true),
            Entry(path: "/h/code/webapp", selectable: true),
        ]
        let kept = ScanPlanning.outermost(entries, path: \.path, swallows: \.selectable).map(\.path)
        #expect(kept == ["/h/code/web/.next", "/h/Downloads", "/h/Downloads/app/node_modules", "/h/code/webapp"])
    }

    @Test func searchMatchesAreClassifiedByNameOrPathSuffix() {
        let patterns = ["ios/build", "android/app/build", ".next", "node_modules"]
        #expect(ScanPlanning.classify("/h/x/ios/build", patterns: patterns) == "ios/build")
        #expect(ScanPlanning.classify("/h/x/android/app/build", patterns: patterns) == "android/app/build")
        #expect(ScanPlanning.classify("/h/x/web/.next", patterns: patterns) == ".next")
        #expect(ScanPlanning.classify("/h/x/build", patterns: patterns) == nil)
    }

    @Test func projectRootIsTheNearestRepository() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-root-\(UUID().uuidString)").path
        defer { try? FileManager.default.removeItem(atPath: home) }
        let repo = home + "/work/shop"
        try FileManager.default.createDirectory(atPath: repo + "/.git", withIntermediateDirectories: true)
        try FileManager.default.createDirectory(atPath: repo + "/mobile/ios", withIntermediateDirectories: true)
        try FileManager.default.createDirectory(atPath: home + "/loose/app/ios", withIntermediateDirectories: true)

        #expect(ProjectActivity.projectRoot(startingAt: repo + "/mobile/ios", home: home) == repo)
        #expect(ProjectActivity.projectRoot(startingAt: home + "/loose/app/ios", home: home) == home + "/loose")
    }

    @Test func recentWorkIgnoresAssistantFilesAndDependencies() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-activity-\(UUID().uuidString)").path
        defer { try? FileManager.default.removeItem(atPath: root) }
        try FileManager.default.createDirectory(atPath: root + "/node_modules/pkg", withIntermediateDirectories: true)
        let old = Date().addingTimeInterval(-40 * 86_400)
        FileManager.default.createFile(atPath: root + "/index.ts", contents: Data())
        try FileManager.default.setAttributes([.modificationDate: old], ofItemAtPath: root + "/index.ts")
        FileManager.default.createFile(atPath: root + "/AGENTS.md", contents: Data())
        FileManager.default.createFile(atPath: root + "/node_modules/pkg/index.js", contents: Data())

        let quiet = ProjectActivity(home: root, activeDays: 10)
        #expect(!quiet.isActive(root))

        FileManager.default.createFile(atPath: root + "/app.ts", contents: Data())
        let busy = ProjectActivity(home: root, activeDays: 10)
        #expect(busy.isActive(root))
    }
}

struct DeviceInventoryTests {
    private let devicesJSON = """
    {"devices": {
      "com.apple.CoreSimulator.SimRuntime.iOS-26-5": [
        {"udid": "42E94736-D06D-4374-93BF-955BF6134875", "name": "iPhone 17 Pro", "state": "Shutdown",
         "isAvailable": true, "dataPath": "/Users/x/Library/Developer/CoreSimulator/Devices/42E94736-D06D-4374-93BF-955BF6134875/data",
         "dataPathSize": 19271602176, "lastUsedAt": "2026-11-06T07:32:50Z"}
      ],
      "com.apple.CoreSimulator.SimRuntime.iOS-27-2": [
        {"udid": "C4AE4229-955F-486F-9F9E-2A2CCD9E50D9", "name": "iPhone 18 Pro", "state": "Booted",
         "isAvailable": true, "dataPath": "/Users/x/Library/Developer/CoreSimulator/Devices/C4AE4229-955F-486F-9F9E-2A2CCD9E50D9/data",
         "dataPathSize": 17825792}
      ]
    }}
    """

    private let runtimesJSON = """
    {
      "A1A9B875-73EB-4946-91B9-95208F775DE8": {"identifier": "A1A9B875-73EB-4946-91B9-95208F775DE8", "runtimeIdentifier": "com.apple.CoreSimulator.SimRuntime.iOS-26-5",
        "version": "26.5", "build": "23F77", "sizeBytes": 8494282293, "deletable": true, "lastUsedAt": "2026-11-06T07:32:50Z", "path": "/System/a.dmg"},
      "AE41939B-553D-4D93-AED2-391EFC8A7A94": {"identifier": "AE41939B-553D-4D93-AED2-391EFC8A7A94", "runtimeIdentifier": "com.apple.CoreSimulator.SimRuntime.iOS-27-2",
        "version": "27.2", "build": "24B8117", "sizeBytes": 8000000000, "deletable": true, "lastUsedAt": "2026-11-05T07:00:00Z", "path": "/System/b.dmg"},
      "DC28CDFA-9861-4D01-B29A-06E012BEC9BB": {"identifier": "DC28CDFA-9861-4D01-B29A-06E012BEC9BB", "runtimeIdentifier": "com.apple.CoreSimulator.SimRuntime.iOS-27-2",
        "version": "27.2", "build": "24B91016s", "sizeBytes": 8000000000, "deletable": true, "lastUsedAt": "2026-10-01T07:00:00Z", "path": "/System/c.dmg"},
      "11111111-2222-3333-4444-555555555555": {"identifier": "11111111-2222-3333-4444-555555555555", "runtimeIdentifier": "com.apple.CoreSimulator.SimRuntime.iOS-18-0",
        "version": "18.0", "build": "22A", "sizeBytes": 7000000000, "deletable": true, "path": "/System/d.dmg"}
    }
    """

    @Test func simulatorDevicesParseWithSizeAndLastUse() throws {
        let devices = DeviceInventory.parseDevices(Data(devicesJSON.utf8))
        #expect(devices.count == 2)
        let pro = try #require(devices.first)
        #expect(pro.name == "iPhone 17 Pro")
        #expect(pro.sizeBytes == 19_271_602_176)
        #expect(pro.folder.hasSuffix("/Devices/42E94736-D06D-4374-93BF-955BF6134875"))
        #expect(pro.lastUsedAt != nil)
        #expect(devices.last?.isBooted == true)
        #expect(DeviceInventory.runtimeName(pro.runtime) == "iOS 26.5")
    }

    @Test func runtimesInUseAreTiedToTheMostRecentlyUsedCopy() {
        let devices = DeviceInventory.parseDevices(Data(devicesJSON.utf8))
        let runtimes = DeviceInventory.parseRuntimes(Data(runtimesJSON.utf8))
        let users = DeviceInventory.runtimeUsers(runtimes, devices: devices)
        #expect(users["A1A9B875-73EB-4946-91B9-95208F775DE8"] == ["iPhone 17 Pro"])
        #expect(users["AE41939B-553D-4D93-AED2-391EFC8A7A94"] == ["iPhone 18 Pro"])
        #expect(users["DC28CDFA-9861-4D01-B29A-06E012BEC9BB"] == nil)
        #expect(users["11111111-2222-3333-4444-555555555555"] == nil)
    }

    @Test func emulatorConfigAndImageUsage() {
        let config = DeviceInventory.parseConfig("hw.device.name=pixel_8\nimage.sysdir.1 = system-images/android-37.0/google_apis_playstore_ps16k/arm64-v8a/\n")
        #expect(config["image.sysdir.1"] == "system-images/android-37.0/google_apis_playstore_ps16k/arm64-v8a/")

        let device = DeviceInventory.VirtualDevice(
            name: "Pixel_8", ini: "/h/.android/avd/Pixel_8.ini", folder: "/h/.android/avd/Pixel_8.avd",
            systemImage: "system-images/android-37.0/google_apis_playstore_ps16k/arm64-v8a"
        )
        let images = [
            "system-images/android-37.0/google_apis_playstore_ps16k/arm64-v8a",
            "system-images/android-29/google_apis/arm64-v8a",
        ]
        let users = DeviceInventory.imageUsers(images, devices: [device])
        #expect(users[images[0]] == ["Pixel_8"])
        #expect(users[images[1]] == nil)
        #expect(DeviceInventory.imageTitle(images[1]) == "Android 29 · google apis · arm64-v8a")
    }
}

struct SmartPickRulesTests {
    private let now = Date(timeIntervalSince1970: 2_000_000_000)

    private func item(
        _ risk: Risk, idleDays: Double, projectActive: Bool? = nil, dormantAfterDays: Double? = nil,
        action: CleanupAction = .removePath
    ) -> CleanupItem {
        CleanupItem(
            path: "/tmp/\(UUID().uuidString)", title: "x", category: "c", risk: risk, reason: "r",
            sizeBytes: 1 << 30, lastTouched: now.addingTimeInterval(-idleDays * 86_400),
            action: action, projectActive: projectActive, dormantAfterDays: dormantAfterDays
        )
    }

    @Test func buildOutputInActiveProjectsIsLeftAlone() {
        #expect(!item(.safe, idleDays: 3, projectActive: true).isDefaultPick(at: now))
        #expect(!item(.safe, idleDays: 3, projectActive: true).isSmartPick(at: now))
        #expect(item(.safe, idleDays: 3, projectActive: false).isSmartPick(at: now))
    }

    @Test func dependenciesFollowProjectActivityNotFolderAge() {
        #expect(item(.review, idleDays: 2, projectActive: false).isSmartPick(at: now))
        #expect(!item(.review, idleDays: 200, projectActive: true).isSmartPick(at: now))
    }

    @Test func generatedFilesUseTheirOwnWindow() {
        #expect(item(.review, idleDays: 8, dormantAfterDays: 7).isSmartPick(at: now))
        #expect(!item(.review, idleDays: 5, dormantAfterDays: 7).isSmartPick(at: now))
    }

    @Test func outcomesDescribeWhatHappens() {
        #expect(item(.safe, idleDays: 1).outcome == "Deleted right away")
        #expect(item(.review, idleDays: 1).outcome == "Moved to the Trash")
        #expect(item(.caution, idleDays: 1, action: .simulatorDevice(udid: "x")).outcome.hasPrefix("Deleted with simctl"))
        #expect(!item(.caution, idleDays: 1, action: .simulatorDevice(udid: "x")).usesTrash)
        #expect(item(.caution, idleDays: 1, action: .androidVirtualDevice(ini: "/x.ini")).usesTrash)
    }

    @Test func breakdownSplitsTrashDeleteAndSimctl() {
        let items = [
            item(.safe, idleDays: 1),
            item(.review, idleDays: 1),
            item(.caution, idleDays: 1, action: .simulatorDevice(udid: "x")),
        ]
        let line = StorageWindowView.breakdown(items)
        #expect(line.contains("deleted for good"))
        #expect(line.contains("to the Trash"))
        #expect(line.contains("1 simulator item removed with simctl"))
    }
}
