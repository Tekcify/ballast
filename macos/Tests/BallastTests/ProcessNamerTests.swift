import Foundation
import Testing
@testable import Ballast

/// Checks the Swift namer against shared/naming/samples.json, the same file
/// the Windows and Linux tests run, so a process gets one name everywhere.
struct ProcessNamerTests {
    private static let root = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    struct Sample: Decodable, Sendable, CustomTestStringConvertible {
        var why: String
        var executable: String?
        var argv: [String]
        var name: String?
        var testDescription: String { why }
    }

    struct Samples: Decodable {
        var samples: [Sample]
    }

    static func samples() throws -> [Sample] {
        let data = try Data(contentsOf: root.appendingPathComponent("shared/naming/samples.json"))
        return try JSONDecoder().decode(Samples.self, from: data).samples
    }

    @Test(arguments: try samples())
    func everySampleGetsItsName(_ sample: Sample) {
        #expect(ProcessNamer.name(executable: sample.executable, arguments: sample.argv) == sample.name)
    }

    @Test func theBundledSheetIsTheSharedOne() throws {
        let shared = try String(contentsOf: Self.root.appendingPathComponent("shared/naming/process-names.json"), encoding: .utf8)
        #expect(ProcessNamesSheet.json + "\n" == shared, "run scripts/sync-shared.sh")
        #expect(NamingSpec.standard != nil)
    }

    @Test func argumentsAreReadOnlyForRuntimesAndLaunchers() {
        #expect(ProcessNamer.wantsArguments("/usr/local/bin/node"))
        #expect(ProcessNamer.wantsArguments("/opt/homebrew/bin/python3.12"))
        #expect(!ProcessNamer.wantsArguments("/opt/homebrew/bin/redis-server"))
        #expect(!ProcessNamer.wantsArguments(nil))
    }

    @Test func noArgumentEverBecomesTheName() {
        for secret in ["sk-live-0123456789abcdef", "ghp_0123456789abcdefABCDEF0123456789", "hunter2"] {
            for argv in [
                ["node", "/Users/me/app/dist/index.js", "--token=\(secret)"],
                ["node", "/Users/me/app/dist/index.js", "--api-key", secret],
                ["npm exec some-mcp@latest --token=\(secret)"],
                ["python3", "-m", "uvicorn", "--key", secret],
            ] {
                let name = ProcessNamer.name(executable: "/usr/local/bin/node", arguments: argv) ?? ""
                #expect(!name.contains(secret))
            }
        }
    }

    @Test func onlyNameShapedResultsAreKept() {
        #expect(ProcessNamer.isPlausible("chrome-devtools-mcp"))
        #expect(ProcessNamer.isPlausible("pnpm start:dev"))
        #expect(!ProcessNamer.isPlausible(""))
        #expect(!ProcessNamer.isPlausible("--token=abc"))
        #expect(!ProcessNamer.isPlausible("sk0123456789abcdefABCDEF0123"))
        #expect(!ProcessNamer.isPlausible("a\u{7}b"))
    }

    @Test func aSheetWithABrokenRuleIsRefused() {
        #expect(throws: NamingSpec.SheetError.self) { try NamingSpec.parse(Data(Self.broken(rule: #"{"name":"X"}"#).utf8)) }
        #expect(throws: NamingSpec.SheetError.self) { try NamingSpec.parse(Data(Self.broken(rule: #"{"name":" ","executables":["x"]}"#).utf8)) }
    }

    private static func broken(rule: String) -> String {
        let lists = ["runtimes", "launchers", "packageRunners", "packageCommands", "scriptCommands", "subcommandRuntimes",
                     "subcommandSkips", "moduleFlags", "jarFlags", "valueFlags", "scriptExtensions", "genericFiles", "genericFolders"]
        return "{" + lists.map { "\"\($0)\":[]" }.joined(separator: ",") + #","aliases":{},"rules":["# + rule + "]}"
    }

    @Test func theCommandLineLayoutIsParsed() {
        var buffer: [UInt8] = []
        withUnsafeBytes(of: Int32(3)) { buffer.append(contentsOf: $0) }
        buffer += Array("/usr/local/bin/node".utf8) + [0, 0, 0, 0]
        for argument in ["node", "/Users/me/app/server.js", "--port=3000"] { buffer += Array(argument.utf8) + [0] }
        buffer += Array("PATH=/usr/bin".utf8) + [0]
        #expect(ProcessArguments.parse(buffer) == ["node", "/Users/me/app/server.js", "--port=3000"])
        #expect(ProcessArguments.parse([1, 0]) == nil)
    }

    @Test func ourOwnCommandLineCanBeRead() {
        let own = ProcessArguments.read(pid: getpid())
        #expect(own?.isEmpty == false)
    }
}

@MainActor
struct LabelledGroupingTests {
    private func process(_ pid: pid_t, label: String?, mb: UInt64) -> Probes.RawProcess {
        Probes.RawProcess(
            pid: pid, ppid: 1, uid: 501, name: "node", execPath: "/usr/local/bin/node",
            memoryBytes: mb << 20, memoryIsApproximate: false, cpuNanos: 0,
            startedAt: Date(timeIntervalSince1970: 1_000), startMicros: 1_000_000_000, label: label
        )
    }

    @Test func runtimesAreGroupedByWhatTheyRun() {
        let project = NSHomeDirectory() + "/code/tidemark"
        let groups = Grouping.build(
            from: [
                process(40, label: "chrome-devtools-mcp", mb: 1400),
                process(41, label: "chrome-devtools-mcp", mb: 1300),
                process(42, label: "Next.js", mb: 700),
                process(43, label: nil, mb: 100),
            ],
            cpuPercents: [:],
            workingDirectories: [42: project],
            runningApps: [:],
            frontmostBundlePath: nil
        )
        #expect(groups.map(\.name) == ["chrome-devtools-mcp", "Next.js", "node"])
        #expect(groups[0].pids == [40, 41])
        #expect(groups[1].projectPath == project)
        #expect(!Grouping.isEssential(groups[0]))
    }
}
