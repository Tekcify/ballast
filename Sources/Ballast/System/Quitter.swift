import AppKit
import Foundation

/// One process as it was when Ballast saw it. macOS reuses pids, so a pid on
/// its own can name a different process by the time anything is sent to it.
/// The start time tells the two apart.
nonisolated struct ProcessRef: Sendable, Hashable {
    var pid: pid_t
    /// Start time in microseconds since 1970, as the kernel reports it.
    var started: UInt64
}

struct QuitOutcome: Sendable {
    var name: String
    var requested: Int
    var stillRunning: Int
    var forced: Bool
    /// Processes that had already exited, or whose pid now belongs to another
    /// process, before Ballast sent anything.
    var alreadyGone = 0

    var summary: String {
        if alreadyGone == requested {
            return "\(name) already left."
        }
        if stillRunning == 0 {
            return forced ? "\(name) got force quit." : "\(name) has left the chat."
        }
        return "\(name) won't leave. \(stillRunning) process\(stillRunning == 1 ? "" : "es") still running."
    }
}

/// The calls a quit makes on the system, held apart so tests can stand in a
/// process whose pid has been reused.
struct QuitSystem {
    /// Start time of whatever process holds this pid now, nil when none does.
    var startTime: (pid_t) -> UInt64?
    /// Asks a running application to quit. False when the pid is not one.
    var terminateApp: (pid_t) -> Bool
    var forceTerminateApp: (pid_t) -> Void
    var signal: (pid_t, Int32) -> Void
    var sleep: (Duration) async -> Void

    static let live = QuitSystem(
        startTime: { Probes.startTime(of: $0) },
        terminateApp: { pid in
            guard let app = NSRunningApplication(processIdentifier: pid) else { return false }
            app.terminate()
            return true
        },
        forceTerminateApp: { pid in
            NSRunningApplication(processIdentifier: pid)?.forceTerminate()
        },
        signal: { pid, signal in _ = kill(pid, signal) },
        sleep: { try? await Task.sleep(for: $0) }
    )
}

enum Quitter {
    /// Asks an application to quit the way the Dock does, so it gets the chance to
    /// save open work. Falls back to SIGTERM for plain command line processes, and
    /// only escalates after the grace period.
    ///
    /// Every signal is preceded by a check that the pid still belongs to the
    /// process Ballast saw, so a pid handed to a new process in the meantime is
    /// never touched.
    static func quit(
        name: String,
        processes: [ProcessRef],
        grace: Duration = .seconds(6),
        system: QuitSystem = .live
    ) async -> QuitOutcome {
        func isCurrent(_ process: ProcessRef) -> Bool {
            system.startTime(process.pid) == process.started
        }

        let present = processes.filter(isCurrent)
        for process in present where isCurrent(process) {
            if !system.terminateApp(process.pid) {
                system.signal(process.pid, SIGTERM)
            }
        }

        await system.sleep(grace)

        var forced = false
        var remaining = present.filter(isCurrent)
        if !remaining.isEmpty {
            forced = true
            for process in remaining where isCurrent(process) {
                system.forceTerminateApp(process.pid)
                if isCurrent(process) { system.signal(process.pid, SIGKILL) }
            }
            await system.sleep(.seconds(1))
            remaining = remaining.filter(isCurrent)
        }

        return QuitOutcome(
            name: name,
            requested: processes.count,
            stillRunning: remaining.count,
            forced: forced,
            alreadyGone: processes.count - present.count
        )
    }
}
