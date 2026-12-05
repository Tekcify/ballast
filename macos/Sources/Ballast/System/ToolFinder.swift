import Foundation

/// The kinds of tool the naming sheet knows. Mirrors `ToolKind` in
/// `windows/src/Ballast.Core`; both are checked against `shared/naming/samples.json`.
nonisolated enum ToolKind {
    static let agent = "agent"
    static let mcp = "mcp"
    static let languageServer = "languageServer"
    static let devServer = "devServer"

    /// The sheet rule a shown name came from, if any.
    static func rule(for name: String?, spec: NamingSpec? = NamingSpec.standard) -> NamingSpec.Rule? {
        guard let name, !name.isEmpty, let spec else { return nil }
        return spec.rules.first { $0.name == name }
    }

    /// What sort of tool a shown name is, or nil for anything else. MCP servers
    /// have no fixed names, so they are found by a whole word "mcp" in the name.
    static func of(_ name: String?, spec: NamingSpec? = NamingSpec.standard) -> String? {
        guard let name, !name.isEmpty, let spec else { return nil }
        if let kind = rule(for: name, spec: spec)?.kind { return kind }
        let words = name.split { "-_/@.: ".contains($0) }.map { $0.lowercased() }
        if words.contains(where: { word in spec.kinds.mcpWords.contains { $0.lowercased() == word } }) { return mcp }
        if spec.kinds.mcpContains.contains(where: { name.range(of: $0, options: .caseInsensitive) != nil }) { return mcp }
        return nil
    }
}

/// One running copy of a named tool, such as one chrome-devtools-mcp server or
/// one Claude Code session: the root process and the processes that are part of it.
nonisolated struct ToolCopy: Sendable, Identifiable {
    var label: String
    var kind: String
    var root: ProcessRef
    /// The root and its descendants with the same name; for an agent, also its
    /// MCP servers. Never anything else it started, such as a dev server.
    var processes: [ProcessRef]
    var memoryBytes: UInt64
    /// Cumulative CPU of those processes, for telling a busy session from an idle one.
    var cpuNanos: UInt64
    var startedAt: Date
    /// The app that started it has gone, and it kept running.
    var isOrphan: Bool
    /// The editor or terminal it runs under, such as VS Code. Nil when none is known.
    var host: String?
    /// The nearest host process above it. Each editor window has its own extension
    /// host, so copies with the same value share a window.
    var hostProcess: pid_t?

    var id: ProcessRef { root }
}

/// Several copies of one tool where one would do.
nonisolated struct DuplicateTools: Sendable {
    var label: String
    /// Oldest first.
    var copies: [ToolCopy]

    /// The newest copy is kept: it belongs to the session started last.
    var keep: ToolCopy { copies.max { $0.startedAt < $1.startedAt }! }

    var extra: [ToolCopy] { copies.filter { $0.root != keep.root } }

    var extraBytes: UInt64 { extra.reduce(0) { $0 + $1.memoryBytes } }
}

nonisolated struct ToolReport: Sendable {
    var copies: [ToolCopy] = []
    var duplicates: [DuplicateTools] = []
    var orphans: [ToolCopy] = []

    static let empty = ToolReport()
}

/// Finds the named tools in a process list: every copy, copies of the same MCP
/// server, and tools whose parent app has gone. Pure: it reads only the list.
/// Mirrors `ToolFinder` in `windows/src/Ballast.Core`.
nonisolated enum ToolFinder {
    private static let maxDepth = 64

    static func find(_ processes: [Probes.RawProcess], spec: NamingSpec? = NamingSpec.standard) -> ToolReport {
        guard let spec else { return .empty }
        var byPid: [pid_t: Probes.RawProcess] = [:]
        for process in processes where byPid[process.pid] == nil { byPid[process.pid] = process }

        // A parent counts only if it started first; otherwise the pid was reused.
        func parent(of child: Probes.RawProcess) -> Probes.RawProcess? {
            guard child.ppid != child.pid, let parent = byPid[child.ppid], parent.startMicros <= child.startMicros else { return nil }
            return parent
        }

        var children: [pid_t: [Probes.RawProcess]] = [:]
        for process in byPid.values {
            if let parent = parent(of: process) { children[parent.pid, default: []].append(process) }
        }

        var copies: [ToolCopy] = []
        for root in byPid.values {
            guard let label = root.label, let kind = ToolKind.of(label, spec: spec) else { continue }
            if parent(of: root)?.label == label { continue }

            var members = [root]
            var queue = [(root, 0)]
            var seen: Set<pid_t> = [root.pid]
            while !queue.isEmpty {
                let (process, depth) = queue.removeFirst()
                guard depth < maxDepth, let kids = children[process.pid] else { continue }
                for kid in kids where seen.insert(kid.pid).inserted {
                    let belongs = kid.label == label
                        || (kind == ToolKind.agent && ToolKind.of(kid.label, spec: spec) == ToolKind.mcp)
                    if belongs { members.append(kid) }
                    queue.append((kid, depth + 1))
                }
            }

            let orphan = spec.kinds.orphanKinds.contains(kind) && (root.ppid <= 1 || parent(of: root) == nil)
            let (host, hostProcess) = hostOf(root, parent: parent, spec: spec)
            copies.append(ToolCopy(
                label: label,
                kind: kind,
                root: ProcessRef(pid: root.pid, started: root.startMicros),
                processes: members.sorted { $0.pid < $1.pid }.map { ProcessRef(pid: $0.pid, started: $0.startMicros) },
                memoryBytes: members.reduce(0) { $0 + $1.memoryBytes },
                cpuNanos: members.reduce(0) { $0 + ($1.cpuNanos ?? 0) },
                startedAt: root.startedAt,
                isOrphan: orphan,
                host: host,
                hostProcess: hostProcess
            ))
        }

        let duplicates = Dictionary(grouping: copies.filter { !$0.isOrphan && spec.kinds.duplicateKinds.contains($0.kind) }, by: \.label)
            .filter { $0.value.count > 1 }
            .map { DuplicateTools(label: $0.key, copies: $0.value.sorted { $0.startedAt < $1.startedAt }) }
            .sorted { $0.extraBytes > $1.extraBytes }
        let orphans = copies.filter(\.isOrphan).sorted { $0.memoryBytes > $1.memoryBytes }
        return ToolReport(
            copies: copies.sorted { $0.memoryBytes > $1.memoryBytes },
            duplicates: duplicates,
            orphans: orphans
        )
    }

    private static func hostOf(
        _ root: Probes.RawProcess,
        parent: (Probes.RawProcess) -> Probes.RawProcess?,
        spec: NamingSpec
    ) -> (String?, pid_t?) {
        var current = parent(root)
        var depth = 0
        while let process = current, depth < maxDepth {
            if let host = spec.kinds.hosts.first(where: { $0.matches(process.execPath) }) {
                return (host.name, process.pid)
            }
            current = parent(process)
            depth += 1
        }
        return (nil, nil)
    }
}
