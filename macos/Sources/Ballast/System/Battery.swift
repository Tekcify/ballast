import Foundation
import IOKit

nonisolated struct BatteryReading: Sendable, Equatable {
    var percent: Int
    var isCharging: Bool
    var isPluggedIn: Bool
    var isFull: Bool
    var cycleCount: Int?
    var healthPercent: Int?
    var minutesRemaining: Int?
    var temperatureCelsius: Double?
    var watts: Double?
    var volts: Double?
    var adapterWatts: Int?
    var maxCapacitymAh: Int?
    var designCapacitymAh: Int?

    enum State: Sendable { case charging, full, pluggedIn, onBattery }

    var state: State {
        if isFull && isPluggedIn { return .full }
        if isCharging { return .charging }
        if isPluggedIn { return .pluggedIn }
        return .onBattery
    }

    var needsService: Bool { (healthPercent ?? 100) < 80 }

    init?(properties p: [String: Any]) {
        let nested = p["BatteryData"] as? [String: Any] ?? [:]
        func int(_ key: String) -> Int? {
            guard let n = (p[key] ?? nested[key]) as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() else { return nil }
            return Int(Int64(bitPattern: n.uint64Value))
        }
        func flag(_ key: String) -> Bool { (p[key] as? NSNumber)?.boolValue ?? false }

        guard let current = int("CurrentCapacity"), let max = int("MaxCapacity"), max > 0 else { return nil }
        percent = Swift.min(Swift.max(max == 100 ? current : current * 100 / max, 0), 100)
        isCharging = flag("IsCharging")
        isPluggedIn = flag("ExternalConnected")
        isFull = flag("FullyCharged") || (percent >= 100 && isPluggedIn)
        cycleCount = int("CycleCount")

        let design = int("DesignCapacity").flatMap { $0 > 0 ? $0 : nil }
        let raw = int("AppleRawMaxCapacity") ?? int("NominalChargeCapacity") ?? (max > 100 ? max : nil)
        designCapacitymAh = design
        maxCapacitymAh = raw.flatMap { $0 > 0 ? $0 : nil }
        if let design, let raw, raw > 0 {
            healthPercent = Swift.min(raw * 100 / design, 100)
        }

        if let minutes = int("TimeRemaining"), minutes > 0, minutes < 6000 {
            minutesRemaining = minutes
        }
        if let centi = int("Temperature"), centi > 0, centi < 20_000 {
            temperatureCelsius = Double(centi) / 100
        }
        if let millivolts = int("Voltage"), millivolts > 0 { volts = Double(millivolts) / 1000 }
        if let amps = int("Amperage"), let millivolts = int("Voltage"), millivolts > 0 {
            watts = Double(amps) * Double(millivolts) / 1_000_000
        }
        if let adapter = p["AdapterDetails"] as? [String: Any],
           let w = (adapter["Watts"] as? NSNumber)?.intValue, w > 0 {
            adapterWatts = w
        }
    }
}

nonisolated enum BatteryProbe {
    nonisolated static func read() -> BatteryReading? {
        let service = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSmartBattery"))
        guard service != 0 else { return nil }
        defer { IOObjectRelease(service) }
        var unmanaged: Unmanaged<CFMutableDictionary>?
        guard IORegistryEntryCreateCFProperties(service, &unmanaged, kCFAllocatorDefault, 0) == KERN_SUCCESS,
              let properties = unmanaged?.takeRetainedValue() as? [String: Any]
        else { return nil }
        return BatteryReading(properties: properties)
    }
}

/// A few hours of charge, one point a minute, kept in memory only.
nonisolated struct BatteryHistory: Sendable {
    struct Point: Sendable { var at: Date; var percent: Int; var charging: Bool }

    private(set) var points: [Point] = []
    static let capacity = 240

    mutating func record(_ reading: BatteryReading, at date: Date) {
        if let last = points.last, date.timeIntervalSince(last.at) < 60 { return }
        points.append(Point(at: date, percent: reading.percent, charging: reading.isCharging))
        if points.count > Self.capacity { points.removeFirst(points.count - Self.capacity) }
    }
}
