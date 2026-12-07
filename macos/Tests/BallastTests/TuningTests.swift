import Foundation
import Testing
@testable import Ballast

/// Checks the Swift tuning engine against shared/tuning/machines.json, the
/// same file the Windows, Linux and Chrome engines are tested against.
struct TuningTests {
    static let root = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    struct Case: Sendable, CustomTestStringConvertible {
        var id: String
        var machine: MachineProfile
        var mode: TuningMode
        var expected: [String: Double]
        var testDescription: String { "\(id) \(mode.rawValue)" }
    }

    static func cases() throws -> [Case] {
        let data = try Data(contentsOf: root.appendingPathComponent("shared/tuning/machines.json"))
        let json = try JSONSerialization.jsonObject(with: data) as? [String: Any] ?? [:]
        var cases: [Case] = []
        for entry in json["machines"] as? [[String: Any]] ?? [] {
            let machine = MachineProfile(
                ramGB: (entry["ramGB"] as? NSNumber)?.doubleValue ?? 0,
                reservedGB: (entry["reservedGB"] as? NSNumber)?.doubleValue ?? 0,
                performanceCores: (entry["performanceCores"] as? NSNumber)?.intValue ?? 0,
                efficiencyCores: (entry["efficiencyCores"] as? NSNumber)?.intValue ?? 0,
                diskGB: (entry["diskGB"] as? NSNumber)?.doubleValue ?? 0,
                onBattery: entry["battery"] as? Bool ?? false,
                isArm: entry["arm"] as? Bool ?? false
            )
            let expected = entry["expected"] as? [String: [String: Any]] ?? [:]
            for mode in TuningMode.allCases {
                var values: [String: Double] = [:]
                for (key, value) in expected[mode.rawValue] ?? [:] {
                    if let flag = value as? Bool, CFGetTypeID(value as CFTypeRef) == CFBooleanGetTypeID() {
                        values[key] = flag ? 1 : 0
                    } else {
                        values[key] = (value as? NSNumber)?.doubleValue
                    }
                }
                cases.append(Case(id: entry["id"] as? String ?? "?", machine: machine, mode: mode, expected: values))
            }
        }
        return cases
    }

    @Test(arguments: try cases())
    func everySampleMachineGetsTheExpectedValues(_ sample: Case) {
        let actual = Dictionary(uniqueKeysWithValues: Tuner.derive(sample.machine, sample.mode).map { ($0.key, $0.value) })
        #expect(Set(actual.keys) == Set(sample.expected.keys))
        for (key, want) in sample.expected {
            #expect(abs((actual[key] ?? .nan) - want) < 1e-9, "\(key): expected \(want), got \(actual[key] ?? .nan)")
        }
    }

    @Test func theMachinesCoverTheWholeRange() throws {
        #expect(try Self.cases().count == 27)
    }

    @Test func reasonsSayWhereEachNumberCameFrom() throws {
        let intel = try #require(try Self.cases().first { $0.id == "mbp-2019-intel-16" }).machine
        let values = Dictionary(uniqueKeysWithValues: Tuner.derive(intel, .balanced).map { ($0.key, $0) })
        #expect(values["appFlagGB"]?.value == 4.3)
        #expect(values["appFlagGB"]?.why == "35% of your usable 12.4 GB")
        #expect(values["appFlagGB"]?.display == "4.3 GB")
        #expect(values["swapWarningGB"]?.why == "15% of your 16 GB of memory")
        #expect(values["loadLimit"]?.why == "2 × your 4 effective cores")
        #expect(values["loadLimit"]?.display == "8")
        #expect(values["leakMBPerMinute"]?.why == "8 MB/min for each GB of your usable 12.4 GB")
        #expect(values["leakMBPerMinute"]?.display == "99 MB/min")
        #expect(values["scanJobs"]?.why == "One per 2 effective cores, fewer on battery")
        #expect(values["idleMinutes"]?.why == "Set by Balanced mode")
        #expect(values["gateMemoryFreePercent"]?.display == "20%")
        #expect(values["autoScanOnBattery"]?.display == "yes")
    }

    @Test func valuesOutsideTheLimitsSayTheyWereHeld() throws {
        let all = try Self.cases()
        let mini = try #require(all.first { $0.id == "mac-mini-intel-8" }).machine
        let floor = Tuner.derive(mini, .balanced).first { $0.key == "adviceFloorMB" }
        #expect(floor?.value == 256)
        #expect(floor?.why == "4% of your usable 6 GB, raised to the 256 MB minimum")
        let studio = try #require(all.first { $0.id == "studio-m2ultra-192" }).machine
        let flag = Tuner.derive(studio, .light).first { $0.key == "appFlagGB" }
        #expect(flag?.value == 64)
        #expect(flag?.why.hasSuffix("held at the 64 GB maximum") == true)
    }

    @Test func settingsKeepTheSheetsOrder() {
        let keys = Tuner.derive(MachineProfile(ramGB: 16, reservedGB: 3, performanceCores: 4, efficiencyCores: 0, diskGB: 500, onBattery: false, isArm: false), .balanced).map(\.key)
        #expect(keys.first == "appFlagGB")
        #expect(keys.last == "autoScanOnBattery")
        #expect(keys.count == TuningSheet.standard?.settings.count)
    }

    @Test func exactMidpointsRoundUp() {
        #expect(Tuner.roundToStep(10.75, 0.1) == 10.8)
        #expect(Tuner.roundToStep(107.5, 1) == 108)
        #expect(Tuner.roundToStep(3.25, 0.1) == 3.3)
        #expect(Tuner.roundToStep(4.34, 0.1) == 4.3)
        #expect(Tuner.number(12.4) == "12.4")
        #expect(Tuner.number(16) == "16")
    }

    @Test func theBundledSheetIsTheSharedOne() throws {
        let shared = try String(contentsOf: Self.root.appendingPathComponent("shared/tuning/tuning.json"), encoding: .utf8)
        #expect(TuningSheetJSON.json + "\n" == shared, "run scripts/sync-shared.sh")
        #expect(TuningSheet.standard != nil)
    }

    @Test func aSheetTheEngineCannotApplyIsRefused() {
        #expect(throws: TuningSheet.SheetError.self) {
            try TuningSheet.parse(#"{"modes":["light","balanced"],"settings":{}}"#)
        }
        #expect(throws: TuningSheet.SheetError.self) {
            try TuningSheet.parse(#"{"modes":["light","balanced","max"],"settings":{"x":{"label":"X","kind":"bogus"}}}"#)
        }
        #expect(throws: TuningSheet.SheetError.self) {
            try TuningSheet.parse(#"{"modes":["light","balanced","max"],"settings":{"x":{"kind":"fixed","value":{"light":1,"balanced":1,"max":1}}}}"#)
        }
    }

    @Test func thisMacIsReadSensibly() {
        let machine = Probes.machineProfile()
        #expect(machine.ramGB >= 4)
        #expect(machine.reservedGB > 0 && machine.reservedGB < machine.ramGB)
        #expect(machine.performanceCores >= 1)
        #expect(machine.diskGB > 50)
        #expect(!machine.model.isEmpty)
    }
}
