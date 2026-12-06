import Foundation
import os

nonisolated enum Shell {
    /// Runs a tool and returns stdout, or nil if it could not be launched or
    /// outlived `timeout`. Reads to end of file rather than polling, so a large
    /// listing cannot fill the pipe and deadlock.
    ///
    /// A tool that exits non-zero still returns its output, because `du` and
    /// `find` exit 1 over a single unreadable folder while everything they did
    /// print is right. A tool cut off by the timeout returns nil: what it
    /// printed is only part of the answer, and callers read a missing answer
    /// more carefully than a short one.
    nonisolated static func run(
        _ launchPath: String,
        _ arguments: [String],
        timeout: TimeInterval = 120
    ) -> String? {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: launchPath)
        process.arguments = arguments
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice

        do { try process.run() } catch { return nil }

        let watchdog = Watchdog(process: process, timeout: timeout)
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        watchdog.cancel()

        guard !watchdog.fired else { return nil }
        guard process.terminationStatus == 0 || !data.isEmpty else { return nil }
        return String(decoding: data, as: UTF8.self)
    }

    /// Exit status of a tool, or nil if it could not be launched or outlived
    /// `timeout`.
    nonisolated static func status(
        _ launchPath: String,
        _ arguments: [String],
        timeout: TimeInterval = 300
    ) -> Int32? {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: launchPath)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice

        do { try process.run() } catch { return nil }

        let watchdog = Watchdog(process: process, timeout: timeout)
        process.waitUntilExit()
        watchdog.cancel()
        return watchdog.fired ? nil : process.terminationStatus
    }

    /// Stops a tool that runs past its timeout, and remembers that it did.
    /// SIGTERM goes first; a tool that ignores it gets SIGKILL two seconds
    /// later, so the caller blocked on its output cannot wait forever.
    nonisolated private final class Watchdog: Sendable {
        /// A serial queue of its own. Serial queues get a fresh thread even when the
        /// shared pool is full, so a deadline still fires while every pooled thread
        /// is blocked waiting on some other tool. On the shared global queue it could
        /// not fire until one came free, which let a tool outlive its timeout.
        private static let queue = DispatchQueue(label: "com.tekcify.ballast.shell-watchdog", qos: .utility)

        private let state = OSAllocatedUnfairLock(initialState: State())

        private struct State: Sendable {
            var fired = false
            var cancelled = false
        }

        var fired: Bool { state.withLock { $0.fired } }

        init(process: Process, timeout: TimeInterval) {
            let state = state
            let escalate = DispatchWorkItem { [weak process] in
                // Still running means not yet reaped, so the pid is still this tool's.
                guard let process, process.isRunning else { return }
                kill(process.processIdentifier, SIGKILL)
            }
            let deadline = DispatchWorkItem { [weak process] in
                guard let process, process.isRunning else { return }
                let fire = state.withLock { current -> Bool in
                    guard !current.cancelled else { return false }
                    current.fired = true
                    return true
                }
                guard fire else { return }
                process.terminate()
                Watchdog.queue.asyncAfter(deadline: .now() + 2, execute: escalate)
            }
            Watchdog.queue.asyncAfter(deadline: .now() + timeout, execute: deadline)
        }

        func cancel() {
            state.withLock { $0.cancelled = true }
        }
    }
}
