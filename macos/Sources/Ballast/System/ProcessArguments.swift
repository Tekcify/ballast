import Darwin
import Foundation
import os

/// Reads command lines to name what runtimes such as node and python run.
/// The arguments go straight to `ProcessNamer` and are dropped; only the name
/// is kept, so a key passed on a command line is never stored or shown.
nonisolated enum ProcessArguments {
    private nonisolated struct Key: Hashable, Sendable {
        var pid: pid_t
        var started: TimeInterval
    }

    /// A process's command line never changes, so each name is worked out once
    /// per process, keyed by pid and start time so a reused pid starts fresh.
    private static let names = OSAllocatedUnfairLock(initialState: [Key: String?]())

    /// The name for one process, or nil to keep its executable's name.
    static func label(pid: pid_t, started: TimeInterval, executable: String) -> String? {
        let key = Key(pid: pid, started: started)
        if let cached = names.withLock({ $0[key] }) { return cached }
        let argv = ProcessNamer.wantsArguments(executable) ? (read(pid: pid) ?? []) : []
        let name = ProcessNamer.name(executable: executable, arguments: argv)
        names.withLock { _ = $0.updateValue(name, forKey: key) }
        return name
    }

    /// Drops names for processes that have exited.
    static func keep(only live: [(pid: pid_t, started: TimeInterval)]) {
        let alive = Set(live.map { Key(pid: $0.pid, started: $0.started) })
        names.withLock { cache in cache = cache.filter { alive.contains($0.key) } }
    }

    /// The command line of one of your own processes, one entry per argument.
    /// Other users' processes refuse, which leaves them with their own name.
    static func read(pid: pid_t) -> [String]? {
        var mib: [Int32] = [CTL_KERN, KERN_PROCARGS2, pid]
        var size = 0
        guard sysctl(&mib, 3, nil, &size, nil, 0) == 0, size > MemoryLayout<Int32>.size else { return nil }
        var buffer = [UInt8](repeating: 0, count: size)
        guard sysctl(&mib, 3, &buffer, &size, nil, 0) == 0, size > MemoryLayout<Int32>.size else { return nil }
        return parse(Array(buffer.prefix(size)))
    }

    /// The layout is argc, the executable path, padding, then argc strings.
    static func parse(_ buffer: [UInt8]) -> [String]? {
        guard buffer.count > MemoryLayout<Int32>.size else { return nil }
        let argc = buffer.withUnsafeBytes { $0.loadUnaligned(as: Int32.self) }
        guard argc > 0, argc < 4096 else { return nil }
        var index = MemoryLayout<Int32>.size
        while index < buffer.count, buffer[index] != 0 { index += 1 }
        while index < buffer.count, buffer[index] == 0 { index += 1 }
        var arguments: [String] = []
        while index < buffer.count, arguments.count < Int(argc) {
            let start = index
            while index < buffer.count, buffer[index] != 0 { index += 1 }
            arguments.append(String(decoding: buffer[start..<index], as: UTF8.self))
            index += 1
        }
        return arguments.isEmpty ? nil : arguments
    }
}
