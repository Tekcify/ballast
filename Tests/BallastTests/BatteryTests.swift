import Foundation
import Testing
@testable import Ballast

struct BatteryTests {
    private let appleSilicon: [String: Any] = [
        "CurrentCapacity": 82, "MaxCapacity": 100, "IsCharging": false, "ExternalConnected": false,
        "FullyCharged": false, "CycleCount": 214, "AppleRawMaxCapacity": 4300, "DesignCapacity": 5000,
        "TimeRemaining": 134, "Temperature": 3012, "Voltage": 12_400,
        "Amperage": NSNumber(value: UInt64.max - 999), "AdapterDetails": ["Watts": 67],
    ]

    @Test func readsAnAppleSiliconBattery() throws {
        let reading = try #require(BatteryReading(properties: appleSilicon))
        #expect(reading.percent == 82)
        #expect(reading.state == .onBattery)
        #expect(reading.healthPercent == 86)
        #expect(reading.cycleCount == 214)
        #expect(reading.minutesRemaining == 134)
        #expect(reading.temperatureCelsius == 30.12)
        #expect(reading.adapterWatts == 67)
        #expect(abs((reading.watts ?? 0) + 12.4) < 0.01)
        #expect(!reading.needsService)
    }

    @Test func scalesAnIntelBatteryReportedInMilliampHours() throws {
        var intel = appleSilicon
        intel["CurrentCapacity"] = 3000
        intel["MaxCapacity"] = 6000
        intel["AppleRawMaxCapacity"] = nil
        intel["DesignCapacity"] = 7000
        let reading = try #require(BatteryReading(properties: intel))
        #expect(reading.percent == 50)
        #expect(reading.healthPercent == 85)
    }

    @Test func unknownTimeIsDropped() throws {
        var p = appleSilicon
        p["TimeRemaining"] = 65535
        #expect(try #require(BatteryReading(properties: p)).minutesRemaining == nil)
    }

    @Test func statesFollowThePowerFlags() throws {
        var p = appleSilicon
        p["ExternalConnected"] = true
        p["IsCharging"] = true
        #expect(try #require(BatteryReading(properties: p)).state == .charging)
        p["IsCharging"] = false
        #expect(try #require(BatteryReading(properties: p)).state == .pluggedIn)
        p["CurrentCapacity"] = 100
        #expect(try #require(BatteryReading(properties: p)).state == .full)
    }

    @Test func wornBatteriesNeedService() throws {
        var p = appleSilicon
        p["AppleRawMaxCapacity"] = 3800
        #expect(try #require(BatteryReading(properties: p)).needsService)
    }

    @Test func aMissingBatteryIsNil() {
        #expect(BatteryReading(properties: [:]) == nil)
    }

    @Test func historyKeepsOnePointAMinute() throws {
        let reading = try #require(BatteryReading(properties: appleSilicon))
        var history = BatteryHistory()
        let start = Date()
        history.record(reading, at: start)
        history.record(reading, at: start.addingTimeInterval(20))
        history.record(reading, at: start.addingTimeInterval(61))
        #expect(history.points.count == 2)
    }
}

struct BatteryNestedTests {
    @Test func readsCapacitiesFromTheNestedBatteryData() throws {
        let p: [String: Any] = [
            "CurrentCapacity": 80, "MaxCapacity": 100, "Voltage": 12_368,
            "BatteryData": ["AppleRawMaxCapacity": 5889, "DesignCapacity": 6249],
        ]
        let reading = try #require(BatteryReading(properties: p))
        #expect(reading.healthPercent == 94)
        #expect(reading.temperatureCelsius == nil)
        #expect(reading.volts == 12.368)
    }
}
