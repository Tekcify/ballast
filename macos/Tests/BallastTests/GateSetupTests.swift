import Foundation
import Testing
@testable import Ballast

struct GateSetupTests {
    private let machine = MachineProfile(ramGB: 16, reservedGB: 3.6, performanceCores: 8, efficiencyCores: 0, diskGB: 466, onBattery: false, isArm: false)

    @Test func settingsReadWhatTheCLIWrites() {
        let cli = "{\n  \"mode\": \"max\",\n  \"load\": 32,\n  \"memoryFreePercent\": 20\n}\n"
        let settings = GateSettingsFile.parse(Data(cli.utf8))
        #expect(settings == GateSettingsFile(mode: .max, jobs: nil, load: 32, memoryFreePercent: 20))
        #expect(settings.json == cli, "the same bytes the CLI writes")
        #expect(GateSettingsFile.parse(Data("nope".utf8)) == GateSettingsFile())
        #expect(GateSettingsFile.parse(Data(#"{"mode":"turbo","load":-1,"jobs":0}"#.utf8)) == GateSettingsFile())
    }

    @Test func aLimitSetByHandReplacesOnlyItself() {
        let tuned = GateSettingsFile().limits(machine)
        let own = GateSettingsFile(load: 32).limits(machine)
        #expect(own.load == 32)
        #expect(own.jobs == tuned.jobs && own.memoryFreePercent == tuned.memoryFreePercent)
    }

    @Test func updateWritesOnlyWhenSomethingChanged() throws {
        let path = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-gate-\(UUID().uuidString)/gate.json").path
        defer { try? FileManager.default.removeItem(atPath: (path as NSString).deletingLastPathComponent) }
        GateSettingsFile.update(at: path) { _ in }
        #expect(!FileManager.default.fileExists(atPath: path))
        GateSettingsFile.update(at: path) { $0.load = 24 }
        #expect(GateSettingsFile.read(from: path).load == 24)
    }

    @Test func theHookIsFoundInClaudeCodesSettings() {
        let settings = #"{"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"/Users/me/.local/bin/ballast gate hook","timeout":600}]}]}}"#
        #expect(GateTool.hookCommands(in: Data(settings.utf8)) == ["/Users/me/.local/bin/ballast gate hook"])
        #expect(GateTool.hookCommands(in: Data("{}".utf8)).isEmpty)
    }
}
