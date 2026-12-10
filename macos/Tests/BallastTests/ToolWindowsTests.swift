import Foundation
import Testing
@testable import Ballast

/// Mirrors ToolWindowsTests in the Windows core.
struct ToolWindowsTests {
    private static let storage = """
        {
          "windowsState": {
            "lastActiveWindow": { "folder": "file:///Users/me/Documents/Job%20Hunt" },
            "openedWindows": [
              { "workspaceIdentifier": { "id": "60c3", "configURIPath": "file:///Users/me/code/shop/shop.code-workspace" } },
              { "folder": "file:///Users/me/Documents/Job%20Hunt" }
            ]
          }
        }
        """

    private static let shopWorkspace = """
        {
          // two folders, the way VS Code writes them
          "folders": [
            { "path": "frontend" },
            { "path": "../shared/api", },
          ],
          "settings": {}
        }
        """

    private func workspaces() -> [OpenWorkspace] {
        ToolWindows.openWorkspaces(Self.storage) { $0 == "/Users/me/code/shop/shop.code-workspace" ? Self.shopWorkspace : nil }
    }

    @Test func fileURIsBecomePaths() {
        #expect(ToolWindows.path(of: "file:///Users/me/Documents/Job%20Hunt") == "/Users/me/Documents/Job Hunt")
        #expect(ToolWindows.path(of: "file:///c%3A/Users/me/code") == "c:\\Users\\me\\code")
        #expect(ToolWindows.path(of: "vscode-remote://wsl+Ubuntu/home/me") == nil)
    }

    @Test func readsFoldersAndWorkspaceFilesWithComments() {
        let found = workspaces()
        #expect(found == [
            OpenWorkspace(name: "Job Hunt", roots: ["/Users/me/Documents/Job Hunt"]),
            OpenWorkspace(name: "shop", roots: ["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"],
                          file: "/Users/me/code/shop/shop.code-workspace"),
        ])
        #expect(ToolWindows.openWorkspaces("{ not json") { _ in nil }.isEmpty)
    }

    private func copy(_ pid: pid_t, _ label: String, _ kind: String, host: pid_t, mb: UInt64) -> ToolCopy {
        let ref = ProcessRef(pid: pid, started: 1)
        return ToolCopy(
            label: label, kind: kind, root: ref, processes: [ref], memoryBytes: mb << 20, cpuNanos: 0,
            startedAt: Date(timeIntervalSince1970: 1), isOrphan: false, host: "VS Code", hostProcess: host
        )
    }

    private func twoWindows() -> [ToolWindow] {
        let report = ToolReport(copies: [
            copy(10, "Claude Code", ToolKind.agent, host: 110, mb: 250),
            copy(11, "Pylance", ToolKind.languageServer, host: 110, mb: 650),
            copy(12, "tsserver", ToolKind.languageServer, host: 110, mb: 400),
            copy(20, "Claude Code", ToolKind.agent, host: 120, mb: 200),
            copy(21, "tsserver", ToolKind.languageServer, host: 120, mb: 300),
        ])
        let cwd: [pid_t: String] = [
            10: "/Users/me/code/shop/frontend",
            11: "/Users/me/.vscode/extensions/ms-python.vscode-pylance-2026.4.1/dist",
            12: "/",
            20: "/Users/me/code/scratch",
        ]
        return ToolWindows.build(report, workingDirectories: cwd, workspaces: workspaces())
    }

    @Test func eachWindowGetsItsProjects() throws {
        let windows = twoWindows()
        let shop = try #require(windows.first { $0.hostProcess == 110 })
        #expect(shop.title == "shop")
        #expect(shop.roots == ["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"])
        #expect(shop.memoryBytes == 1300 << 20)
        let scratch = try #require(windows.first { $0.hostProcess == 120 })
        #expect(scratch.title == "scratch")
        #expect(scratch.roots == ["/Users/me/code/scratch"])
    }

    @Test func flagsALanguageServerOnlyWhenEveryProjectLacksItsFiles() {
        let gaps = ToolWindows.languageGaps(twoWindows()) { root, patterns in
            patterns.contains(".ts") ? root.hasSuffix("frontend") : false
        }
        let shopGaps = gaps.filter { $0.window.hostProcess == 110 }
        #expect(shopGaps.map(\.server.label) == ["Pylance"])
        #expect(ToolWindows.languageGaps(twoWindows()) { _, _ in nil }.isEmpty)
    }

    @Test func fileScanFindsByExtensionAndNameAndSkipsDependencies() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-scan-\(UUID().uuidString)").path
        defer { try? FileManager.default.removeItem(atPath: root) }
        let manager = FileManager.default
        try manager.createDirectory(atPath: root + "/node_modules/x", withIntermediateDirectories: true)
        manager.createFile(atPath: root + "/node_modules/x/setup.py", contents: Data())
        try manager.createDirectory(atPath: root + "/.venv", withIntermediateDirectories: true)
        manager.createFile(atPath: root + "/.venv/site.py", contents: Data())
        try manager.createDirectory(atPath: root + "/src", withIntermediateDirectories: true)
        manager.createFile(atPath: root + "/src/App.TSX", contents: Data())

        #expect(ToolWindows.hasFiles(root, [".py", "pyproject.toml"]) == false)
        #expect(ToolWindows.hasFiles(root, [".tsx"]) == true)
        manager.createFile(atPath: root + "/pyproject.toml", contents: Data())
        #expect(ToolWindows.hasFiles(root, [".py", "pyproject.toml"]) == true)
        #expect(ToolWindows.hasFiles(root, [".rs"], maxEntries: 2) == nil)
        #expect(ToolWindows.hasFiles(root + "/missing", [".py"]) == nil)
    }

    @Test func idleRunsFromTheLastBusySample() {
        var activity = ToolActivity()
        var agent = copy(10, "Claude Code", ToolKind.agent, host: 110, mb: 250)
        let start = Date(timeIntervalSince1970: 1_000)
        activity.record([agent], at: start)
        agent.cpuNanos = 5_000_000_000                                   // 5 s of CPU in a minute: busy
        activity.record([agent], at: start.addingTimeInterval(60))
        #expect(activity.idleFor(agent.root, at: start.addingTimeInterval(60)) == nil)
        activity.record([agent], at: start.addingTimeInterval(1_860))    // no CPU for 30 min
        #expect(activity.idleFor(agent.root, at: start.addingTimeInterval(1_860)) == 1_800)
        activity.record([], at: start.addingTimeInterval(1_900))
        #expect(activity.idleFor(agent.root, at: start.addingTimeInterval(1_900)) == nil)
    }

    @Test func summaryCountsIdleSessions() {
        #expect(ToolLines.agents("Claude Code", idle: [nil], idleAfter: 1_200) == "1 session")
        #expect(ToolLines.agents("Claude Code", idle: [nil, 2_400, 3_300, 7_200], idleAfter: 1_200)
            == "4 sessions, 3 idle for 40m or more")
        #expect(ToolLines.agents("Codex", idle: [3_600, 10_800], idleAfter: 1_200) == "2 sessions, all idle for 60m or more")
    }

    @Test func linesPutAgentsTogetherAndWarnAboutUnneededServers() throws {
        let shop = try #require(twoWindows().first { $0.hostProcess == 110 })
        let pylance = try #require(shop.tools.first { $0.label == "Pylance" })
        let lines = ToolLines.lines(for: shop, gaps: [LanguageGap(server: pylance, window: shop)], idleFor: { _ in 2_700 }, idleAfter: 1_200)
        #expect(lines.map(\.name) == ["Pylance", "tsserver", "Claude Code"])
        #expect(lines[0].isWarning)
        #expect(lines[0].detail.contains("Nothing in shop needs it"))
        #expect(lines[2].detail == "1 session, idle for 45m")
        #expect(ToolLines.title(shop) == "VS Code · shop")
    }

    @Test func copiesOfOneServerAreOneLine() {
        let window = ToolWindow(host: "VS Code", hostProcess: 7, title: "setup", roots: ["/Users/me/setup"], tools: [
            copy(1, "tsserver", ToolKind.languageServer, host: 7, mb: 300),
            copy(2, "tsserver", ToolKind.languageServer, host: 7, mb: 275),
            copy(3, "ESLint", ToolKind.languageServer, host: 7, mb: 120),
        ])
        let lines = ToolLines.lines(for: window, gaps: [], idleFor: { _ in nil }, idleAfter: 1_200)
        #expect(lines.map(\.name) == ["tsserver", "ESLint"])
        #expect(lines[0].detail == "Language server, 2 copies")
        #expect(lines[0].memoryBytes == 575 << 20)
        #expect(Set(lines.map(\.id)).count == lines.count, "each line has its own id")
    }

    @Test func pylanceCanBeTurnedOffInTheFolderHoldingTheOthers() {
        #expect(ToolLines.projectRoot(["/Users/me/setup"]) == "/Users/me/setup")
        #expect(ToolLines.projectRoot(["/Users/me/setup/frontend", "/Users/me/setup", "/Users/me/setup/api/"]) == "/Users/me/setup")
        #expect(ToolLines.projectRoot(["/Users/me/setup", "/Users/me/setupold"]) == nil)
        #expect(ToolLines.projectRoot(["/Users/me/shop/frontend", "/Users/me/shared/api"]) == nil)
        #expect(ToolLines.projectRoot([]) == nil)

        let pylance = copy(4, "Pylance", ToolKind.languageServer, host: 8, mb: 500)
        let window = ToolWindow(host: "VS Code", hostProcess: 8, title: "setup",
                                roots: ["/Users/me/setup/frontend", "/Users/me/setup"], tools: [pylance])
        let lines = ToolLines.lines(for: window, gaps: [LanguageGap(server: pylance, window: window)], idleFor: { _ in nil }, idleAfter: 1_200)
        #expect(lines.first?.turnOff == PylanceSwitch(path: "/Users/me/setup", isWorkspaceFile: false, name: "setup"))
    }

    @Test func aWorkspaceWindowTurnsPylanceOffInItsWorkspaceFile() {
        let found = workspaces()
        #expect(found.last?.file == "/Users/me/code/shop/shop.code-workspace")
        #expect(found.first?.file == nil)

        let pylance = copy(5, "Pylance", ToolKind.languageServer, host: 9, mb: 500)
        let window = ToolWindow(host: "VS Code", hostProcess: 9, title: "shop",
                                roots: ["/Users/me/code/shop/frontend", "/Users/me/code/shared/api"], tools: [pylance],
                                workspaceFile: "/Users/me/code/shop/shop.code-workspace")
        let lines = ToolLines.lines(for: window, gaps: [LanguageGap(server: pylance, window: window)], idleFor: { _ in nil }, idleAfter: 1_200)
        #expect(lines.first?.turnOff == PylanceSwitch(path: "/Users/me/code/shop/shop.code-workspace", isWorkspaceFile: true, name: "shop"))
    }
}
