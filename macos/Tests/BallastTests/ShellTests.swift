import Foundation
import Testing
@testable import Ballast

struct ShellTests {
    @Test func aFinishedToolReturnsItsOutput() {
        #expect(Shell.run("/bin/echo", ["hello"], timeout: 10) == "hello\n")
    }

    /// `du` and `find` exit 1 over one unreadable folder while the rest of what
    /// they printed is right, so that output is kept.
    @Test func aNonZeroExitWithOutputStillReturnsIt() {
        #expect(Shell.run("/bin/sh", ["-c", "echo partial; exit 1"], timeout: 10) == "partial\n")
    }

    @Test func aNonZeroExitWithNoOutputIsAFailure() {
        #expect(Shell.run("/bin/sh", ["-c", "exit 1"], timeout: 10) == nil)
    }

    @Test func aToolCutOffByTheTimeoutReturnsNothing() {
        let began = Date()
        let output = Shell.run("/bin/sh", ["-c", "echo early; exec /bin/sleep 5"], timeout: 0.5)
        #expect(output == nil)
        #expect(Date().timeIntervalSince(began) < 4)
    }

    /// The shell ignores SIGTERM and has no child holding the pipe, so only
    /// the SIGKILL that follows can end it.
    @Test func aToolThatIgnoresTheStopIsKilled() {
        let began = Date()
        let output = Shell.run("/bin/sh", ["-c", "trap '' TERM; while :; do :; done"], timeout: 0.5)
        #expect(output == nil)
        #expect(Date().timeIntervalSince(began) < 6)
    }

    @Test func statusReportsTimeoutsAsNil() {
        #expect(Shell.status("/bin/sh", ["-c", "exit 3"], timeout: 10) == 3)
        #expect(Shell.status("/bin/sleep", ["5"], timeout: 0.5) == nil)
    }

    /// The timeout must not depend on the shared thread pool. During a busy scan,
    /// or a parallel test run on a 3-CPU CI Mac, every pooled thread can be blocked
    /// waiting on some other tool; the deadline must still fire on time.
    @Test func theTimeoutFiresWhileThePoolIsFull() {
        let release = DispatchSemaphore(value: 0)
        let blockers = 96   // past the 64 threads the shared pool will start
        for _ in 0..<blockers { DispatchQueue.global().async { release.wait() } }
        defer { for _ in 0..<blockers { release.signal() } }
        Thread.sleep(forTimeInterval: 0.2)

        let began = Date()
        #expect(Shell.status("/bin/sleep", ["5"], timeout: 0.5) == nil)
        #expect(Date().timeIntervalSince(began) < 3)
    }

    // MARK: Process list

    @Test func aCompleteProcessListFindsHolders() {
        let running = RunningProcesses.parse(
            comm: "/Applications/Docker.app/Contents/MacOS/com.docker.backend\n/bin/zsh\n",
            args: "/bin/zsh\n/opt/qemu-system-aarch64 -avd Pixel_8 -netdelay none\n"
        )
        #expect(running.isComplete)
        #expect(running.holder(matching: ["/Docker.app/Contents/MacOS/"]) == "Docker")
        #expect(running.holder(matching: ["/LM Studio.app/"]) == nil)
        #expect(running.isEmulatorRunning("Pixel_8"))
        #expect(!running.isEmulatorRunning("Pixel_9"))
    }

    /// When `ps` fails or times out, nothing can be shown not to be running,
    /// so every item that depends on the check stays protected.
    @Test func anUnreadableProcessListProtectsEverything() {
        for running in [
            RunningProcesses.parse(comm: nil, args: "x\n"),
            RunningProcesses.parse(comm: "/bin/zsh\n", args: nil),
            RunningProcesses.parse(comm: "", args: ""),
        ] {
            #expect(!running.isComplete)
            #expect(running.holder(matching: ["/Docker.app/Contents/MacOS/"]) == RunningProcesses.unknownHolder)
            #expect(running.isEmulatorRunning("Pixel_8"))
            #expect(running.holder(matching: []) == nil)
        }
    }
}
