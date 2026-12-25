import Foundation
import Testing
@testable import Ballast

/// A stand-in for the system that records every signal and lets a test decide
/// which process holds each pid at each moment.
@MainActor
private final class FakeSystem {
    /// Start time of whatever holds each pid right now. Missing means no process.
    var holders: [pid_t: UInt64] = [:]
    var apps: Set<pid_t> = []
    var sent: [(pid: pid_t, signal: String)] = []
    /// Runs when Ballast sends a polite quit or SIGTERM, so a test can make the
    /// process leave, or make its pid change hands.
    var onPolite: (pid_t) -> Void = { _ in }

    var system: QuitSystem {
        QuitSystem(
            startTime: { [unowned self] in self.holders[$0] },
            terminateApp: { [unowned self] pid in
                guard self.apps.contains(pid) else { return false }
                self.sent.append((pid, "terminate"))
                self.onPolite(pid)
                return true
            },
            forceTerminateApp: { [unowned self] pid in
                if self.apps.contains(pid) { self.sent.append((pid, "forceTerminate")) }
            },
            signal: { [unowned self] pid, signal in
                self.sent.append((pid, signal == SIGKILL ? "SIGKILL" : signal == SIGTERM ? "SIGTERM" : "\(signal)"))
                if signal == SIGTERM { self.onPolite(pid) }
                if signal == SIGKILL { self.holders[pid] = nil }
            },
            sleep: { _ in },
            isApp: { [unowned self] in self.apps.contains($0) }
        )
    }
}

@MainActor
struct QuitterTests {
    @Test func aPidNowHeldByAnotherProcessIsNeverSignalled() async {
        let fake = FakeSystem()
        fake.holders[500] = 2_000

        let outcome = await Quitter.quit(
            name: "Chrome", processes: [ProcessRef(pid: 500, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.isEmpty)
        #expect(outcome.alreadyGone == 1)
        #expect(outcome.stillRunning == 0)
        #expect(outcome.summary == "Chrome already left.")
    }

    @Test func anExitedProcessIsCountedAsGone() async {
        let fake = FakeSystem()

        let outcome = await Quitter.quit(
            name: "node", processes: [ProcessRef(pid: 501, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.isEmpty)
        #expect(outcome.alreadyGone == 1)
    }

    @Test func aMatchingAppIsAskedPolitelyAndLeftAloneOnceItQuits() async {
        let fake = FakeSystem()
        fake.holders[502] = 1_000
        fake.apps = [502]
        fake.onPolite = { fake.holders[$0] = nil }

        let outcome = await Quitter.quit(
            name: "Slack", processes: [ProcessRef(pid: 502, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.map(\.signal) == ["terminate"])
        #expect(outcome.stillRunning == 0)
        #expect(outcome.forced == false)
        #expect(outcome.summary == "Slack has left the chat.")
    }

    @Test func aCommandLineToolGetsSigtermInsteadOfAnAppQuit() async {
        let fake = FakeSystem()
        fake.holders[503] = 1_000
        fake.onPolite = { fake.holders[$0] = nil }

        _ = await Quitter.quit(
            name: "node", processes: [ProcessRef(pid: 503, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.map(\.signal) == ["SIGTERM"])
    }

    @Test func aProcessThatIgnoresTheQuitIsForceKilled() async {
        let fake = FakeSystem()
        fake.holders[504] = 1_000

        let outcome = await Quitter.quit(
            name: "stuck", processes: [ProcessRef(pid: 504, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.map(\.signal) == ["SIGTERM", "SIGKILL"])
        #expect(outcome.forced)
        #expect(outcome.stillRunning == 0)
    }

    @Test func anAppStillOpenAfterTheGracePeriodIsNotForceQuit() async {
        let fake = FakeSystem()
        fake.holders = [508: 1_000, 509: 1_000]
        fake.apps = [508]

        let outcome = await Quitter.quit(
            name: "Pages",
            processes: [ProcessRef(pid: 508, started: 1_000), ProcessRef(pid: 509, started: 1_000)],
            system: fake.system
        )

        #expect(fake.sent.map(\.signal) == ["terminate", "SIGTERM"])
        #expect(outcome.leftOpen)
        #expect(outcome.forced == false)
        #expect(outcome.stillRunning == 2)
        #expect(outcome.summary == "Pages is still open. It may be waiting for you to save.")
    }

    /// The case the start time exists for: the app quits during the grace
    /// period and macOS hands its pid to something new before the check.
    @Test func aPidReusedDuringTheGracePeriodIsNotForceKilled() async {
        let fake = FakeSystem()
        fake.holders[505] = 1_000
        fake.onPolite = { fake.holders[$0] = 9_999 }

        let outcome = await Quitter.quit(
            name: "Chrome", processes: [ProcessRef(pid: 505, started: 1_000)], system: fake.system
        )

        #expect(fake.sent.map(\.signal) == ["SIGTERM"])
        #expect(outcome.forced == false)
        #expect(outcome.stillRunning == 0)
        #expect(fake.holders[505] == 9_999)
    }

    @Test func onlyTheProcessesStillPresentAreSignalled() async {
        let fake = FakeSystem()
        fake.holders = [506: 1_000, 507: 5_000]
        fake.onPolite = { fake.holders[$0] = nil }

        let outcome = await Quitter.quit(
            name: "Chrome",
            processes: [ProcessRef(pid: 506, started: 1_000), ProcessRef(pid: 507, started: 1_000)],
            system: fake.system
        )

        #expect(fake.sent.map(\.pid) == [506])
        #expect(outcome.requested == 2)
        #expect(outcome.alreadyGone == 1)
        #expect(outcome.summary == "Chrome has left the chat.")
    }

    // MARK: Real processes

    @Test func theStartTimeOfARealProcessIsReadable() throws {
        let child = try spawnSleep()
        defer { child.terminate(); child.waitUntilExit() }

        let first = Probes.startTime(of: child.processIdentifier)
        #expect(first != nil)
        #expect(first == Probes.startTime(of: child.processIdentifier))
        #expect(Probes.startTime(of: -1) == nil)
    }

    @Test func aRealProcessIsLeftRunningWhenItsStartTimeDoesNotMatch() async throws {
        let child = try spawnSleep()
        defer { child.terminate(); child.waitUntilExit() }
        let started = try #require(Probes.startTime(of: child.processIdentifier))

        let outcome = await Quitter.quit(
            name: "sleep",
            processes: [ProcessRef(pid: child.processIdentifier, started: started + 1)],
            grace: .milliseconds(50)
        )

        #expect(outcome.alreadyGone == 1)
        #expect(child.isRunning)
    }

    @Test func aRealProcessIsQuitWhenItsStartTimeMatches() async throws {
        let child = try spawnSleep()
        defer { if child.isRunning { child.terminate() }; child.waitUntilExit() }
        let started = try #require(Probes.startTime(of: child.processIdentifier))

        let outcome = await Quitter.quit(
            name: "sleep",
            processes: [ProcessRef(pid: child.processIdentifier, started: started)],
            grace: .milliseconds(500)
        )

        child.waitUntilExit()
        #expect(outcome.alreadyGone == 0)
        #expect(child.terminationReason == .uncaughtSignal)
        #expect(child.terminationStatus == SIGTERM)
    }

    private func spawnSleep() throws -> Process {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sleep")
        process.arguments = ["30"]
        try process.run()
        return process
    }

    // MARK: Grouping and notifications

    @Test func groupsKeepEachProcessStartTime() {
        let start = Date(timeIntervalSince1970: 1_700_000_000)
        let raw = [
            Probes.RawProcess(
                pid: 600, ppid: 1, uid: 501, name: "Google Chrome",
                execPath: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                memoryBytes: 1 << 30, memoryIsApproximate: false, cpuNanos: nil,
                startedAt: start, startMicros: 1_700_000_000_000_001
            ),
            Probes.RawProcess(
                pid: 601, ppid: 600, uid: 501, name: "Google Chrome Helper",
                execPath: "/Applications/Google Chrome.app/Contents/Frameworks/Helper.app/Contents/MacOS/Helper",
                memoryBytes: 1 << 29, memoryIsApproximate: false, cpuNanos: nil,
                startedAt: start, startMicros: 1_700_000_000_000_002
            ),
        ]

        let groups = Grouping.build(
            from: raw, cpuPercents: [:], workingDirectories: [:], runningApps: [:], frontmostBundlePath: nil
        )

        #expect(groups.count == 1)
        #expect(Set(groups[0].processes) == [
            ProcessRef(pid: 600, started: 1_700_000_000_000_001),
            ProcessRef(pid: 601, started: 1_700_000_000_000_002),
        ])
    }

    @Test func aGroupWithoutStartTimesOffersNothingToSignal() {
        let group = AppGroup(
            id: "x", name: "x", bundleIdentifier: nil, bundlePath: nil, projectPath: nil,
            pids: [700, 701], memoryBytes: 0, cpuPercent: 0, isApproximate: false,
            isSystemOwned: false, isRunningApp: false, isFrontmost: false, isHidden: false,
            startedAt: Date(), startTimes: [700: 42]
        )
        #expect(group.processes == [ProcessRef(pid: 700, started: 42)])
    }

    @Test func aNotificationCarriesStartTimesBothWays() {
        let processes = [ProcessRef(pid: 800, started: 1_700_000_000_123_456)]
        let info = Alerter.userInfo(name: "Chrome", processes: processes)
        let decoded = Alerter.quitTarget(from: info)
        #expect(decoded?.name == "Chrome")
        #expect(decoded?.processes == processes)
    }

    @Test func aNotificationFromAnOlderBuildIsNotTrusted() {
        #expect(Alerter.quitTarget(from: ["name": "Chrome", "pids": [800]]) == nil)
        #expect(Alerter.quitTarget(from: ["name": "Chrome", "pids": [800, 801], "starts": [1]]) == nil)
    }
}
