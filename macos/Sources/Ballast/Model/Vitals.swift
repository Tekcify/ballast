import Foundation

/// How hard macOS is working to fit everything in memory, per second.
nonisolated struct ChurnRate: Sendable, Equatable {
    var compressBytesPerSecond: Double
    var decompressBytesPerSecond: Double
    var swapInBytesPerSecond: Double
    var swapOutBytesPerSecond: Double

    /// Unpacking compressed memory and reading swap back are what you feel as
    /// lag: an app waits for its own memory. Steady figures above these mean the
    /// Mac is slow from memory even when the pressure level still reads normal.
    static let decompressLimit: Double = 100 * 1_048_576
    static let swapInLimit: Double = 5 * 1_048_576

    var isThrashing: Bool { decompressBytesPerSecond >= Self.decompressLimit || swapInBytesPerSecond >= Self.swapInLimit }
}

/// Turns the running totals in each VM sample into rates, averaged over the
/// last minute so one burst does not raise a card.
nonisolated struct ChurnTracker: Sendable {
    private var samples: [(at: Date, compress: UInt64, decompress: UInt64, swapIn: UInt64, swapOut: UInt64)] = []
    static let window: TimeInterval = 60
    static let minimumSpan: TimeInterval = 30

    mutating func record(_ vm: Probes.VMSample, at now: Date) {
        if let last = samples.last, vm.decompressionsBytes < last.decompress { samples.removeAll() }   // counters reset
        samples.append((now, vm.compressionsBytes, vm.decompressionsBytes, vm.swapInsBytes, vm.swapOutsBytes))
        samples.removeAll { now.timeIntervalSince($0.at) > Self.window }
    }

    /// Nil until at least 30 seconds have been seen.
    var rate: ChurnRate? {
        guard let first = samples.first, let last = samples.last else { return nil }
        let span = last.at.timeIntervalSince(first.at)
        guard span >= Self.minimumSpan else { return nil }
        func per(_ a: UInt64, _ b: UInt64) -> Double { Double(b &- min(a, b)) / span }
        return ChurnRate(
            compressBytesPerSecond: per(first.compress, last.compress),
            decompressBytesPerSecond: per(first.decompress, last.decompress),
            swapInBytesPerSecond: per(first.swapIn, last.swapIn),
            swapOutBytesPerSecond: per(first.swapOut, last.swapOut)
        )
    }
}

/// The processor's queue and the Mac's temperature, as one reading.
nonisolated struct LoadReading: Sendable, Equatable {
    var one: Double
    var five: Double
    var cores: Int
    var thermal: ProcessInfo.ThermalState

    /// More work waiting than twice the cores can run: everything slows down.
    var isOverloaded: Bool { one > Double(max(cores, 1)) * 2 }
    var isHot: Bool { thermal == .serious || thermal == .critical }

    var thermalLabel: String? {
        switch thermal {
        case .nominal: nil
        case .fair: "Warm"
        case .serious: "Hot, slowing down"
        case .critical: "Too hot, throttled"
        @unknown default: nil
        }
    }

    var value: String { String(format: "%.1f", one) }
    var note: String { thermalLabel ?? "on \(cores) CPUs" }
}

nonisolated enum Headroom {
    /// "Apps have 12.2 GB of it; macOS holds 3.8 GB."
    static func line(_ vm: Probes.VMSample) -> String {
        "Apps have \(Fmt.bytes(vm.headroomBytes)) of it; macOS holds \(Fmt.bytes(vm.wiredBytes))."
    }
}

/// Saves what the Mac looked like when it got into trouble, so a slowdown can
/// be explained afterwards. Names and figures only: never a command line.
nonisolated struct SpikeSnapshot: Codable, Sendable {
    struct App: Codable, Sendable {
        var name: String
        var memoryBytes: UInt64
        var cpuPercent: Double
        var processes: Int
    }

    struct Tool: Codable, Sendable {
        var window: String
        var name: String
        var detail: String
        var memoryBytes: UInt64
    }

    var at: Date
    var reasons: [String]
    var pressure: String
    var load1: Double?
    var thermal: String?
    var usedBytes: UInt64
    var totalBytes: UInt64
    var wiredBytes: UInt64
    var compressedBytes: UInt64
    var swapUsedBytes: UInt64?
    var decompressBytesPerSecond: Double?
    var swapInBytesPerSecond: Double?
    var apps: [App]
    var tools: [Tool]
}

nonisolated struct SpikeRecorder: Sendable {
    static let cooldown: TimeInterval = 15 * 60
    static let keep = 20
    private(set) var lastSavedAt: Date?

    /// Why now is worth a snapshot, or nothing.
    static func reasons(pressure: Probes.Pressure, load: LoadReading?, churn: ChurnRate?) -> [String] {
        var reasons: [String] = []
        if pressure > .normal { reasons.append(pressure == .critical ? "memory pressure critical" : "memory pressure warning") }
        if let load, load.isOverloaded { reasons.append("load \(load.value) on \(load.cores) CPUs") }
        if let load, load.isHot, let label = load.thermalLabel { reasons.append(label.lowercased()) }
        if let churn, churn.isThrashing {
            reasons.append("unpacking \(Fmt.rate(churn.decompressBytesPerSecond)), swap reads \(Fmt.rate(churn.swapInBytesPerSecond))")
        }
        return reasons
    }

    /// True when a snapshot should be saved now; marks it saved.
    mutating func shouldSave(reasons: [String], at now: Date) -> Bool {
        guard !reasons.isEmpty else { return false }
        if let last = lastSavedAt, now.timeIntervalSince(last) < Self.cooldown { return false }
        lastSavedAt = now
        return true
    }

    static var folder: URL {
        URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support/Ballast/spikes")
    }

    /// Writes the snapshot and keeps only the newest twenty.
    @discardableResult
    static func save(_ snapshot: SpikeSnapshot, in folder: URL = folder) -> URL? {
        let manager = FileManager.default
        try? manager.createDirectory(at: folder, withIntermediateDirectories: true)
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withFullDate, .withTime, .withColonSeparatorInTime]
        let name = "spike-" + formatter.string(from: snapshot.at).replacingOccurrences(of: ":", with: "") + ".json"
        let url = folder.appendingPathComponent(name)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        guard let data = try? encoder.encode(snapshot), (try? data.write(to: url, options: .atomic)) != nil else { return nil }

        let old = ((try? manager.contentsOfDirectory(atPath: folder.path)) ?? [])
            .filter { $0.hasPrefix("spike-") && $0.hasSuffix(".json") }
            .sorted()
            .dropLast(keep)
        for file in old { try? manager.removeItem(at: folder.appendingPathComponent(file)) }
        return url
    }

    static func count(in folder: URL = folder) -> Int {
        ((try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []).filter { $0.hasPrefix("spike-") }.count
    }
}
