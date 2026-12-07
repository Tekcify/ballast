import Foundation
import Testing
@testable import Ballast

@MainActor
struct AdvisorTests {
    private let gb: UInt64 = 1 << 30
    private let now = Date(timeIntervalSince1970: 2_000_000_000)

    private func prefs() -> Preferences {
        let suite = "ballast.tests.advisor.\(UUID().uuidString)"
        return Preferences(defaults: UserDefaults(suiteName: suite)!)
    }

    private func group(_ name: String, gb size: UInt64, bundle: String? = nil, running: Bool = true) -> AppGroup {
        AppGroup(
            id: bundle ?? name, name: name, bundleIdentifier: nil, bundlePath: bundle, projectPath: nil,
            pids: [pid_t(size + 100)], memoryBytes: size * gb, cpuPercent: 0, isApproximate: false,
            isSystemOwned: false, isRunningApp: running, isFrontmost: false, isHidden: false,
            startedAt: now.addingTimeInterval(-3600), startTimes: [pid_t(size + 100): 1_000]
        )
    }

    private func input(
        _ groups: [AppGroup], growth: GrowthTracker = GrowthTracker(),
        disk: Probes.DiskSample? = nil, forecast: DiskHistory.Forecast? = nil
    ) -> AdvisorInput {
        AdvisorInput(
            vm: Probes.VMSample(
                pageSize: 16384, totalBytes: 24 * gb, wiredBytes: 4 * gb, compressedBytes: 2 * gb,
                appBytes: 12 * gb, cachedBytes: 3 * gb, freeBytes: 1 * gb, pageInsBytes: 0, pageOutsBytes: 0
            ),
            swap: nil, pressure: .normal, disk: disk, groups: groups, growth: growth,
            lastActive: [:], reclaimableStorage: nil, diskForecast: forecast
        )
    }

    @Test func bigAppsGetAQuitSuggestion() {
        let advice = Advisor.advise(input([group("Chrome", gb: 8, bundle: "/Applications/Chrome.app")]), prefs: prefs(), now: now)
        #expect(advice.count == 1)
        #expect(advice[0].action == .quit(name: "Chrome", processes: [ProcessRef(pid: 108, started: 1_000)]))
    }

    @Test func ignoredAppsAreNeverSuggested() {
        let prefs = prefs()
        prefs.setIgnored("chrome", true)
        let advice = Advisor.advise(input([group("Chrome", gb: 8, bundle: "/Applications/Chrome.app")]), prefs: prefs, now: now)
        #expect(advice.isEmpty)
        prefs.setIgnored("CHROME", false)
        #expect(prefs.ignoredApps.isEmpty)
    }

    @Test func leakingAppsGetARestartInsteadOfAQuit() {
        let bundle = "/Applications/Chrome.app"
        var growth = GrowthTracker()
        for step in 0..<8 {
            var leaking = group("Chrome", gb: 2, bundle: bundle)
            leaking.memoryBytes += UInt64(step) * 300 * 1_048_576
            growth.record([leaking], at: now.addingTimeInterval(Double(step) * 15))
        }
        var current = group("Chrome", gb: 2, bundle: bundle)
        current.memoryBytes += 7 * 300 * 1_048_576
        let advice = Advisor.advise(input([current], growth: growth), prefs: prefs(), now: now)
        #expect(advice.first?.action == .relaunch(name: "Chrome", processes: current.processes, bundlePath: bundle))
        #expect(advice.first?.appTarget?.name == "Chrome")
    }

    @Test func growingDevServersGetTheirTip() {
        var growth = GrowthTracker()
        for step in 0..<8 {
            var leaking = group("Next.js", gb: 2, running: false)
            leaking.memoryBytes += UInt64(step) * 300 * 1_048_576
            growth.record([leaking], at: now.addingTimeInterval(Double(step) * 15))
        }
        var current = group("Next.js", gb: 2, running: false)
        current.memoryBytes += 7 * 300 * 1_048_576
        let advice = Advisor.advise(input([current], growth: growth), prefs: prefs(), now: now)
        #expect(advice.first?.detail.contains("NODE_OPTIONS=--max-old-space-size") == true)
    }

    @Test func devServersThatOnlyRunBigGetNoTip() {
        let advice = Advisor.advise(input([group("Next.js", gb: 8, running: false)]), prefs: prefs(), now: now)
        #expect(advice.first?.detail.contains("NODE_OPTIONS") == false)
    }

    @Test func liveStateAppsAreFlaggedSoMakeRoomSkipsThem() {
        let advice = Advisor.advise(input([group("colima", gb: 8)]), prefs: prefs(), now: now)
        #expect(advice.first?.holdsLiveState == true)
    }

    @Test func diskForecastShowsUpTwoWeeksOutAndWarnsInTheLastDays() {
        let disk = Probes.DiskSample(total: 500 * gb, available: 50 * gb)
        let soon = DiskHistory.Forecast(bytesPerDay: Double(10 * gb), daysUntilFull: 5)
        let advice = Advisor.advise(input([], disk: disk, forecast: soon), prefs: prefs(), now: now)
        #expect(advice.first?.id == "disk-forecast")
        #expect(advice.first?.severity == .info)
        #expect(advice.first?.action == .openStorage)
        let imminent = DiskHistory.Forecast(bytesPerDay: Double(20 * gb), daysUntilFull: 2.5)
        #expect(Advisor.advise(input([], disk: disk, forecast: imminent), prefs: prefs(), now: now).first?.severity == .warning)
    }

    @Test func diskForecastStaysQuietWhenFarAway() {
        let forecast = DiskHistory.Forecast(bytesPerDay: Double(gb), daysUntilFull: 90)
        let disk = Probes.DiskSample(total: 500 * gb, available: 90 * gb)
        #expect(Advisor.advise(input([], disk: disk, forecast: forecast), prefs: prefs(), now: now).isEmpty)
    }

    @Test func lowDiskAdviceWinsOverTheForecast() {
        let forecast = DiskHistory.Forecast(bytesPerDay: Double(gb), daysUntilFull: 3)
        let disk = Probes.DiskSample(total: 500 * gb, available: 4 * gb)
        let ids = Advisor.advise(input([], disk: disk, forecast: forecast), prefs: prefs(), now: now).map(\.id)
        #expect(ids == ["disk"])
    }

    @Test func legacyPercentSwitchCarriesOver() {
        let suite = "ballast.tests.legacy.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set(false, forKey: "showPercentInMenuBar")
        #expect(Preferences(defaults: defaults).menuBarStyle == .icon)
        defaults.removeObject(forKey: "showPercentInMenuBar")
        #expect(Preferences(defaults: defaults).menuBarStyle == .percent)
    }
}
