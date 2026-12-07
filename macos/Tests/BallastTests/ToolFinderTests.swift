import Foundation
import Testing
@testable import Ballast

/// Mirrors ToolFinderTests in the Windows core, so both apps find the same
/// duplicates and orphans in the same process tree.
@MainActor
struct ToolFinderTests {
    private static let root = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
    private let mb: UInt64 = 1 << 20
    private let gb: UInt64 = 1 << 30
    private static let code = "/Applications/Visual Studio Code.app/Contents/MacOS/Code"
    private static let plugin = "/Applications/Visual Studio Code.app/Contents/Frameworks/Code Helper (Plugin).app/Contents/MacOS/Code Helper (Plugin)"

    private func p(
        _ pid: pid_t, _ parent: pid_t, _ name: String, _ label: String? = nil,
        mb size: UInt64 = 10, minute: UInt64 = 0, path: String? = nil
    ) -> Probes.RawProcess {
        Probes.RawProcess(
            pid: pid, ppid: parent, uid: 501, name: name, execPath: path ?? "/usr/local/bin/\(name)",
            memoryBytes: size * mb, memoryIsApproximate: false, cpuNanos: 0,
            startedAt: Date(timeIntervalSince1970: 1_000 + Double(minute * 60)),
            startMicros: (1_000 + minute * 60) * 1_000_000, label: label
        )
    }

    /// Code with two windows, each with a Claude session that started its own MCP server.
    private func twoWindows() -> [Probes.RawProcess] {
        [
            p(100, 1, "Code", mb: 300, path: Self.code),
            p(110, 100, "Code Helper (Plugin)", mb: 400, minute: 1, path: Self.plugin),
            p(120, 100, "Code Helper (Plugin)", mb: 400, minute: 2, path: Self.plugin),
            p(200, 110, "claude", "Claude Code", mb: 250, minute: 3),
            p(210, 200, "node", "chrome-devtools-mcp", mb: 900, minute: 4),
            p(211, 210, "node", "chrome-devtools-mcp", mb: 400, minute: 4),
            p(212, 211, "Google Chrome for Testing", mb: 600, minute: 5),
            p(300, 120, "claude", "Claude Code", mb: 200, minute: 10),
            p(310, 300, "node", "chrome-devtools-mcp", mb: 1200, minute: 11),
            p(320, 300, "node", "Next.js", mb: 800, minute: 12),
        ]
    }

    struct KindSample: Decodable, Sendable {
        var name: String
        var kind: String?
    }

    struct Samples: Decodable {
        var kinds: [KindSample]
    }

    @Test func everyNameGetsItsKind() throws {
        let data = try Data(contentsOf: Self.root.appendingPathComponent("shared/naming/samples.json"))
        for sample in try JSONDecoder().decode(Samples.self, from: data).kinds {
            #expect(ToolKind.of(sample.name) == sample.kind, "\(sample.name)")
        }
        #expect(NamingSpec.standard?.rules.allSatisfy { $0.kind != nil } == true)
        #expect(ToolKind.rule(for: "Pylance")?.workspaceFiles.contains(".py") == true)
    }

    @Test func desktopAppsKeepTheirOwnNames() {
        #expect(ProcessNamer.name(executable: "/Applications/Claude.app/Contents/MacOS/claude", arguments: []) == nil)
        #expect(ProcessNamer.name(executable: "/Users/me/.local/bin/claude", arguments: []) == "Claude Code")
    }

    @Test func countsEachCopyOnceWithItsOwnHelpers() {
        let copies = ToolFinder.find(twoWindows()).copies
            .filter { $0.label == "chrome-devtools-mcp" }.sorted { $0.startedAt < $1.startedAt }
        #expect(copies.count == 2)
        #expect(copies[0].memoryBytes == 1300 * mb)
        #expect(copies[0].processes.map(\.pid) == [210, 211])
    }

    @Test func anAgentOwnsItsMcpServersButNotWhatElseItStarted() throws {
        let agent = try #require(ToolFinder.find(twoWindows()).copies.first { $0.root.pid == 300 })
        #expect(agent.processes.map(\.pid) == [300, 310])
        #expect(agent.memoryBytes == 1400 * mb)
        #expect(agent.host == "VS Code")
        #expect(agent.hostProcess == 120)
    }

    @Test func duplicatesKeepTheNewestCopy() throws {
        let report = ToolFinder.find(twoWindows())
        #expect(report.duplicates.count == 1)
        let set = try #require(report.duplicates.first)
        #expect(set.label == "chrome-devtools-mcp")
        #expect(set.keep.root.pid == 310)
        #expect(set.extra.map(\.root.pid) == [210])
        #expect(set.extraBytes == 1300 * mb)
    }

    @Test func toolWhoseParentIsGoneIsAnOrphan() {
        let report = ToolFinder.find(twoWindows().filter { $0.pid != 300 })
        #expect(report.orphans.map(\.root.pid) == [310])
        #expect(report.duplicates.isEmpty)
    }

    @Test func adoptedByLaunchdIsAnOrphan() {
        let report = ToolFinder.find([p(1, 0, "launchd"), p(400, 1, "node", "chrome-devtools-mcp", mb: 300, minute: 5)])
        #expect(report.orphans.map(\.root.pid) == [400])
    }

    @Test func reusedParentPidStillMeansOrphan() {
        var processes = twoWindows()
        processes[processes.firstIndex { $0.pid == 300 }!] = p(300, 1, "TextEdit", minute: 30)
        #expect(ToolFinder.find(processes).orphans.contains { $0.root.pid == 310 })
    }

    @Test func devServersAndUnnamedProcessesAreNeverOrphans() {
        #expect(ToolFinder.find([p(500, 9999, "node", "Next.js", mb: 800), p(501, 9999, "node", mb: 800)]).orphans.isEmpty)
    }

    private func prefs() -> Preferences {
        Preferences(defaults: UserDefaults(suiteName: "ballast.tests.tools.\(UUID().uuidString)")!)
    }

    private func input(_ processes: [Probes.RawProcess]) -> AdvisorInput {
        AdvisorInput(
            vm: Probes.VMSample(
                pageSize: 16384, totalBytes: 24 * gb, wiredBytes: 4 * gb, compressedBytes: 2 * gb,
                appBytes: 12 * gb, cachedBytes: 3 * gb, freeBytes: 1 * gb, pageInsBytes: 0, pageOutsBytes: 0
            ),
            swap: nil, pressure: .normal, disk: nil,
            groups: Grouping.build(from: processes, cpuPercents: [:], workingDirectories: [:], runningApps: [:], frontmostBundlePath: nil),
            growth: GrowthTracker(), lastActive: [:], reclaimableStorage: nil, diskForecast: nil,
            tools: ToolFinder.find(processes)
        )
    }

    @Test func duplicateCardQuitsOnlyTheExtraCopies() throws {
        let advice = Advisor.advise(input(twoWindows()), prefs: prefs(), now: Date(timeIntervalSince1970: 5_000))
        let card = try #require(advice.first { $0.id == "duplicates:chrome-devtools-mcp" })
        guard case .quit(let name, let processes) = card.action else { Issue.record("not a quit"); return }
        #expect(name == "1 extra chrome-devtools-mcp copy")
        #expect(processes.map(\.pid) == [210, 211])
        #expect(!advice.contains { $0.id.hasPrefix("quit:") && $0.headline.contains("chrome-devtools-mcp") })
    }

    @Test func ignoredToolsGetNoCards() {
        let prefs = prefs()
        prefs.setIgnored("chrome-devtools-mcp", true)
        let advice = Advisor.advise(input(twoWindows()), prefs: prefs, now: Date(timeIntervalSince1970: 5_000))
        #expect(!advice.contains { $0.id.hasPrefix("duplicates:") })
    }

    @Test func orphanCardForAnAgentWarnsItMayBeWorking() throws {
        let advice = Advisor.advise(input([p(700, 9999, "claude", "Claude Code", mb: 300)]), prefs: prefs(), now: Date(timeIntervalSince1970: 5_000))
        let card = try #require(advice.first { $0.id.hasPrefix("orphan:") })
        #expect(card.detail.contains("on purpose"))
    }

    @Test func smallOrphansStayQuiet() {
        let advice = Advisor.advise(
            input([p(700, 9999, "node", "chrome-devtools-mcp", mb: 20)]), prefs: prefs(), now: Date(timeIntervalSince1970: 5_000)
        )
        #expect(!advice.contains { $0.id.hasPrefix("orphan:") })
    }
}
