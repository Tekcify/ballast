import Foundation
import Testing
@testable import Ballast

struct VitalsTests {
    private let mb: UInt64 = 1 << 20
    private let gb: UInt64 = 1 << 30

    private func vm(decompressed: UInt64 = 0, swappedIn: UInt64 = 0, wired: UInt64 = 4) -> Probes.VMSample {
        Probes.VMSample(
            pageSize: 16384, totalBytes: 16 * gb, wiredBytes: wired * gb, compressedBytes: 2 * gb,
            appBytes: 8 * gb, cachedBytes: 1 * gb, freeBytes: 1 * gb, pageInsBytes: 0, pageOutsBytes: 0,
            decompressionsBytes: decompressed, swapInsBytes: swappedIn
        )
    }

    @Test func churnNeedsHalfAMinuteBeforeItSpeaks() {
        var tracker = ChurnTracker()
        let start = Date(timeIntervalSince1970: 1_000)
        tracker.record(vm(), at: start)
        tracker.record(vm(decompressed: 3_000 * mb), at: start.addingTimeInterval(20))
        #expect(tracker.rate == nil)
        tracker.record(vm(decompressed: 6_000 * mb), at: start.addingTimeInterval(40))
        let rate = tracker.rate
        #expect(rate?.decompressBytesPerSecond == Double(150 * mb))
        #expect(rate?.isThrashing == true)
    }

    @Test func quietCompressionIsNotThrashing() {
        var tracker = ChurnTracker()
        let start = Date(timeIntervalSince1970: 1_000)
        tracker.record(vm(), at: start)
        tracker.record(vm(decompressed: 600 * mb, swappedIn: 30 * mb), at: start.addingTimeInterval(60))
        #expect(tracker.rate?.isThrashing == false)
    }

    @Test func swapReadsAloneCountAsThrashing() {
        #expect(ChurnRate(compressBytesPerSecond: 0, decompressBytesPerSecond: 0, swapInBytesPerSecond: 6 * 1_048_576, swapOutBytesPerSecond: 0).isThrashing)
    }

    @Test func oldSamplesFallOutOfTheWindow() {
        var tracker = ChurnTracker()
        let start = Date(timeIntervalSince1970: 1_000)
        tracker.record(vm(), at: start)
        tracker.record(vm(decompressed: 9_000 * mb), at: start.addingTimeInterval(30))     // a burst
        tracker.record(vm(decompressed: 9_000 * mb), at: start.addingTimeInterval(100))
        tracker.record(vm(decompressed: 9_000 * mb), at: start.addingTimeInterval(140))
        #expect(tracker.rate?.decompressBytesPerSecond == 0)
    }

    @MainActor
    @Test func churnCardOnlyWhenPressureLooksFine() {
        let churn = ChurnRate(compressBytesPerSecond: 0, decompressBytesPerSecond: Double(200 * mb), swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0)
        func input(_ pressure: Probes.Pressure) -> AdvisorInput {
            AdvisorInput(vm: vm(), swap: nil, pressure: pressure, disk: nil, groups: [], growth: GrowthTracker(),
                         lastActive: [:], reclaimableStorage: nil, diskForecast: nil, churn: churn)
        }
        let card = Advisor.churnAdvice(input(.normal))
        #expect(card?.headline == "Your Mac is slow from compression, even though pressure looks fine")
        #expect(card?.detail.contains("unpacking") == true)
        #expect(Advisor.churnAdvice(input(.warning)) == nil)
    }

    @Test func headroomIsTotalLessWired() {
        #expect(vm(wired: 4).headroomBytes == 12 * gb)
        #expect(Headroom.line(vm(wired: 4)).hasPrefix("Apps have 12"))
    }

    @Test func loadReadsAgainstTheCores() {
        let calm = LoadReading(one: 3.2, five: 3, cores: 4, thermal: .nominal)
        #expect(!calm.isOverloaded)
        #expect(calm.note == "on 4 CPUs")
        let busy = LoadReading(one: 12, five: 9, cores: 4, thermal: .serious)
        #expect(busy.isOverloaded && busy.isHot)
        #expect(busy.note == "Hot, slowing down")
    }

    @Test func spikesAreSavedOncePerCooldown() {
        let reasons = SpikeRecorder.reasons(pressure: .warning, load: LoadReading(one: 12, five: 9, cores: 4, thermal: .nominal), churn: nil)
        #expect(reasons == ["memory pressure warning", "load 12.0 on 4 CPUs"])
        #expect(SpikeRecorder.reasons(pressure: .normal, load: nil, churn: nil).isEmpty)
        var recorder = SpikeRecorder()
        let start = Date(timeIntervalSince1970: 1_000)
        let answers = [
            recorder.shouldSave(reasons: reasons, at: start),
            recorder.shouldSave(reasons: reasons, at: start.addingTimeInterval(600)),
            recorder.shouldSave(reasons: reasons, at: start.addingTimeInterval(901)),
            recorder.shouldSave(reasons: [], at: start.addingTimeInterval(5_000)),
        ]
        #expect(answers == [true, false, true, false])
    }

    @Test func snapshotsAreWrittenAndTrimmedToTwenty() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-spikes-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        for minute in 0..<23 {
            let snapshot = SpikeSnapshot(
                at: Date(timeIntervalSince1970: 1_800_000_000 + Double(minute * 60)), reasons: ["test"], pressure: "warning",
                load1: 4, thermal: nil, usedBytes: 1, totalBytes: 2, wiredBytes: 1, compressedBytes: 0, swapUsedBytes: nil,
                decompressBytesPerSecond: nil, swapInBytesPerSecond: nil,
                apps: [.init(name: "Chrome", memoryBytes: 1, cpuPercent: 2, processes: 3)], tools: []
            )
            #expect(SpikeRecorder.save(snapshot, in: folder) != nil)
        }
        #expect(SpikeRecorder.count(in: folder) == 20)
        let files = try FileManager.default.contentsOfDirectory(atPath: folder.path).sorted()
        let first = try String(contentsOf: folder.appendingPathComponent(files[0]), encoding: .utf8)
        #expect(first.contains("\"name\" : \"Chrome\""))
    }
}
