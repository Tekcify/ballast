import Foundation

nonisolated struct CleanReport: Sendable {
    var freedBytes: UInt64
    var removed: Int
    var trashed: Int
    /// Bytes moved to the Trash. They still occupy the disk until it is emptied.
    var trashedBytes: UInt64 = 0
    var failures: [(path: String, reason: String)]
    var diskAvailableBefore: UInt64?
    var diskAvailableAfter: UInt64?

    /// What the volume actually gained, which can differ from the sum of item
    /// sizes because of snapshots, Trash and other activity during the run.
    var measuredGain: Int64? {
        guard let before = diskAvailableBefore, let after = diskAvailableAfter else { return nil }
        return Int64(after) - Int64(before)
    }

    var summary: String {
        var parts: [String] = []
        if removed > 0 { parts.append("\(removed) deleted") }
        if trashed > 0 { parts.append("\(trashed) in the Trash") }
        if !failures.isEmpty { parts.append("\(failures.count) skipped") }
        guard !parts.isEmpty else { return "Nothing to clear, you're good" }
        return "Freed \(Fmt.bytes(freedBytes - min(trashedBytes, freedBytes))) · \(parts.joined(separator: ", "))"
    }
}

actor Cleaner {
    private let home: String
    private let guardrail: DeletionGuard
    private let fileManager = FileManager.default

    init(home: String = NSHomeDirectory()) {
        self.home = home
        self.guardrail = DeletionGuard(
            home: home, targets: CleanupTarget.all(home: home, includeDependencies: true)
        )
    }

    /// Safe tier items are deleted outright because trashing them would keep the
    /// space occupied. Everything else goes to Trash so it can be put back.
    func clean(
        _ items: [CleanupItem],
        onProgress: @Sendable @escaping (ScanProgress) -> Void
    ) async -> CleanReport {
        let before = Probes.diskSample()?.available
        var freed: UInt64 = 0
        var removed = 0
        var trashed = 0
        var trashedBytes: UInt64 = 0
        var failures: [(path: String, reason: String)] = []
        var log: [LogEntry] = []
        // Results can be hours old, so a dev server started since the scan
        // still protects its project.
        let live = items.contains { $0.projectRoot != nil }
            ? Probes.liveWorkingDirectories(home: home) : [:]
        let running = RunningProcesses.snapshot()

        for (index, item) in items.enumerated() {
            if Task.isCancelled { break }
            onProgress(ScanProgress(stage: item.title, completed: index, total: items.count))

            guard item.risk.isSelectable else {
                failures.append((item.path, "report only"))
                continue
            }
            guard !item.isProtected else {
                failures.append((item.path, "in use by \(item.heldBy ?? "a running process")"))
                continue
            }
            if let root = item.projectRoot, let holder = Probes.holder(of: root, in: live) {
                failures.append((item.path, "in use by \(holder)"))
                continue
            }
            if let holder = running.holder(matching: item.holdPatterns) {
                failures.append((item.path, "in use by \(holder)"))
                continue
            }
            if let reason = rejection(for: item, running: running) {
                failures.append((item.path, reason))
                continue
            }

            let method: String
            do {
                switch item.action {
                case .simulatorDevice(let udid):
                    try simctl(["delete", udid])
                    method = "simctl delete"
                    removed += 1
                case .simulatorRuntime(let identifier):
                    try simctl(["runtime", "delete", identifier])
                    method = "simctl runtime delete"
                    removed += 1
                case .androidVirtualDevice(let ini):
                    if item.usesTrash {
                        try trash(item.path)
                        try trash(ini)
                        method = "trashed"
                        trashed += 1
                        trashedBytes += item.sizeBytes
                    } else {
                        try fileManager.removeItem(atPath: item.path)
                        try fileManager.removeItem(atPath: ini)
                        method = "deleted"
                        removed += 1
                    }
                case .removePath:
                    if item.isTrashFolder {
                        try emptyContents(of: item.path)
                        method = "emptied"
                        removed += 1
                    } else if item.usesTrash {
                        try trash(item.path)
                        method = "trashed"
                        trashed += 1
                        trashedBytes += item.sizeBytes
                    } else {
                        try fileManager.removeItem(atPath: item.path)
                        method = "deleted"
                        removed += 1
                    }
                }
                freed += item.sizeBytes
                log.append(LogEntry(
                    at: Date(), path: item.path, bytes: item.sizeBytes,
                    method: method, risk: item.risk.label, category: item.category
                ))
            } catch {
                failures.append((item.path, error.localizedDescription))
            }
        }

        append(log)
        onProgress(ScanProgress(stage: "Done", completed: items.count, total: items.count))

        return CleanReport(
            freedBytes: freed,
            removed: removed,
            trashed: trashed,
            trashedBytes: trashedBytes,
            failures: failures,
            diskAvailableBefore: before,
            diskAvailableAfter: Probes.diskSample()?.available
        )
    }

    struct CommandFailed: LocalizedError {
        var command: String
        var errorDescription: String? { "\(command) failed" }
    }

    private func rejection(for item: CleanupItem, running: RunningProcesses) -> String? {
        switch item.action {
        case .simulatorDevice(let udid), .simulatorRuntime(let udid):
            return UUID(uuidString: udid) == nil ? "not a simulator identifier" : nil
        case .androidVirtualDevice(let ini):
            let name = ((ini as NSString).lastPathComponent as NSString).deletingPathExtension
            if running.isEmulatorRunning(name) { return "in use by Emulator" }
            guard (ini as NSString).deletingLastPathComponent == (item.path as NSString).deletingLastPathComponent
            else { return "emulator settings sit somewhere unexpected" }
            return guardrail.rejection(for: item.path) ?? guardrail.rejection(for: ini)
        case .removePath:
            return guardrail.rejection(for: item.path)
        }
    }

    private func simctl(_ arguments: [String]) throws {
        let status = Shell.status("/usr/bin/xcrun", ["simctl"] + arguments, timeout: 600)
        guard status == 0 else { throw CommandFailed(command: "simctl \(arguments.first ?? "")") }
    }

    private func trash(_ path: String) throws {
        var resulting: NSURL?
        try fileManager.trashItem(at: URL(fileURLWithPath: path), resultingItemURL: &resulting)
    }

    private func emptyContents(of directory: String) throws {
        for name in try fileManager.contentsOfDirectory(atPath: directory) {
            try fileManager.removeItem(atPath: directory + "/" + name)
        }
    }

    // MARK: Audit log

    private struct LogEntry: Codable {
        var at: Date
        var path: String
        var bytes: UInt64
        var method: String
        var risk: String
        var category: String
    }

    static var logURL: URL {
        logURL(home: NSHomeDirectory())
    }

    static func logURL(home: String) -> URL {
        URL(fileURLWithPath: home)
            .appendingPathComponent("Library/Application Support/Ballast/cleanup-log.jsonl")
    }

    /// Logs a removal another tool made at Ballast's request, such as Docker
    /// clearing its build cache, so every removal is in one log.
    func logExternal(path: String, bytes: UInt64, method: String, category: String) {
        append([LogEntry(at: Date(), path: path, bytes: bytes, method: method, risk: "review", category: category)])
    }

    private func append(_ entries: [LogEntry]) {
        guard !entries.isEmpty else { return }
        let url = Self.logURL(home: home)
        try? fileManager.createDirectory(
            at: url.deletingLastPathComponent(), withIntermediateDirectories: true
        )

        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        var blob = Data()
        for entry in entries {
            guard let line = try? encoder.encode(entry) else { continue }
            blob.append(line)
            blob.append(0x0A)
        }

        if let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: blob)
        } else {
            try? blob.write(to: url)
        }
    }
}
