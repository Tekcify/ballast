import Foundation

/// A window an editor has open: a folder, or a .code-workspace with several.
nonisolated struct OpenWorkspace: Sendable, Equatable {
    var name: String
    var roots: [String]
    /// The .code-workspace file, for a window opened from one.
    var file: String? = nil
}

/// One editor window, or one terminal app, with the tools running in it.
/// `roots` are its project folders when Ballast can tell them.
nonisolated struct ToolWindow: Sendable, Identifiable {
    var host: String
    var hostProcess: pid_t?
    var title: String?
    var roots: [String]
    var tools: [ToolCopy]
    /// The .code-workspace file the window was opened from, if any.
    var workspaceFile: String? = nil

    var id: String { "\(host)|\(hostProcess ?? 0)" }
    var memoryBytes: UInt64 { tools.reduce(0) { $0 + $1.memoryBytes } }
}

/// A language server running for projects that have none of its files.
nonisolated struct LanguageGap: Sendable {
    var server: ToolCopy
    var window: ToolWindow
}

/// Groups tools by the editor window that runs them and works out which
/// projects each window has open. Mirrors `ToolWindows` in `windows/src/Ballast.Core`.
nonisolated enum ToolWindows {
    /// Turns a file URI from an editor's state into a path.
    static func path(of uri: String?) -> String? {
        guard let uri, uri.lowercased().hasPrefix("file://") else { return nil }
        guard let path = String(uri.dropFirst("file://".count)).removingPercentEncoding else { return nil }
        let chars = Array(path)
        if chars.count >= 3, chars[0] == "/", chars[1].isASCII, chars[1].isLetter, chars[2] == ":" {
            return String(path.dropFirst()).replacingOccurrences(of: "/", with: "\\")
        }
        return path
    }

    private static func parse(_ text: String) -> Any? {
        // Editors write JSON with comments and trailing commas.
        let decoder = JSONDecoder()
        decoder.allowsJSON5 = true
        guard let data = text.data(using: .utf8),
              let value = try? decoder.decode(JSONValue.self, from: data) else { return nil }
        return value.any
    }

    /// The windows listed in an editor's storage.json. A .code-workspace file is
    /// read through `readText` for its folders.
    static func openWorkspaces(_ storageJSON: String, readText: (String) -> String?) -> [OpenWorkspace] {
        guard let root = parse(storageJSON) as? [String: Any],
              let state = root["windowsState"] as? [String: Any] else { return [] }
        var windows: [[String: Any]] = []
        if let last = state["lastActiveWindow"] as? [String: Any] { windows.append(last) }
        if let opened = state["openedWindows"] as? [Any] { windows += opened.compactMap { $0 as? [String: Any] } }

        var result: [OpenWorkspace] = []
        for window in windows {
            if let folder = path(of: window["folder"] as? String) {
                result.append(OpenWorkspace(name: leaf(folder), roots: [folder]))
            } else if let file = workspaceFile(window), let text = readText(file) {
                let name = (leaf(file) as NSString).deletingPathExtension
                result.append(OpenWorkspace(name: name, roots: workspaceRoots(file: file, text: text), file: file))
            }
        }
        var seen: Set<String> = []
        return result.filter { !$0.roots.isEmpty && seen.insert($0.roots.joined(separator: "|")).inserted }
    }

    /// The folders a .code-workspace file lists, relative paths resolved against it.
    static func workspaceRoots(file: String, text: String) -> [String] {
        guard let root = parse(text) as? [String: Any], let folders = root["folders"] as? [Any] else { return [] }
        let separator: Character = file.contains("\\") ? "\\" : "/"
        let cut = file.lastIndex { $0 == "/" || $0 == "\\" }
        let base = cut.map { String(file[..<$0]) } ?? ""
        var roots: [String] = []
        for case let entry as [String: Any] in folders {
            if let fromURI = path(of: entry["uri"] as? String) {
                roots.append(fromURI)
            } else if let relative = entry["path"] as? String {
                let rooted = relative.hasPrefix("/") || (relative.count >= 2 && Array(relative)[1] == ":")
                roots.append(normalize(rooted ? relative : base + String(separator) + relative, separator: separator))
            }
        }
        return roots
    }

    /// Groups the tools by window. A window's projects come from the working
    /// folders of its tools and grow to every folder of the open workspace that
    /// contains one of them.
    static func build(_ report: ToolReport, workingDirectories: [pid_t: String], workspaces: [OpenWorkspace]) -> [ToolWindow] {
        var order: [String] = []
        var groups: [String: [ToolCopy]] = [:]
        for copy in report.copies {
            let key = "\(copy.host ?? "")|\(copy.hostProcess ?? 0)"
            if groups[key] == nil { order.append(key) }
            groups[key, default: []].append(copy)
        }
        let windows = order.map { key -> ToolWindow in
            let tools = groups[key]!
            var folders: [String] = []
            for copy in tools {
                if let folder = workingDirectories[copy.root.pid], isProjectFolder(folder), !folders.contains(folder) {
                    folders.append(folder)
                }
            }
            let workspace = workspaces.first { w in folders.contains { f in w.roots.contains { isInside(f, $0) } } }
            let roots = workspace?.roots ?? folders
            let host = tools[0].host ?? ""
            return ToolWindow(
                host: host.isEmpty ? "Other" : host,
                hostProcess: tools[0].hostProcess,
                title: workspace?.name ?? roots.first.map(leaf),
                roots: roots,
                tools: tools.sorted { $0.memoryBytes > $1.memoryBytes },
                workspaceFile: workspace?.file
            )
        }
        return windows.sorted { $0.memoryBytes > $1.memoryBytes }
    }

    /// Language servers whose window's projects have none of their files.
    /// `hasFiles` answers nil when it cannot tell, and then nothing is flagged.
    static func languageGaps(
        _ windows: [ToolWindow],
        hasFiles: (String, [String]) -> Bool?,
        spec: NamingSpec? = NamingSpec.standard
    ) -> [LanguageGap] {
        var gaps: [LanguageGap] = []
        for window in windows where !window.roots.isEmpty {
            for server in window.tools where server.kind == ToolKind.languageServer {
                let files = ToolKind.rule(for: server.label, spec: spec)?.workspaceFiles ?? []
                guard !files.isEmpty else { continue }
                if window.roots.allSatisfy({ hasFiles($0, files) == false }) {
                    gaps.append(LanguageGap(server: server, window: window))
                }
            }
        }
        return gaps
    }

    /// Looks for any file with one of the extensions (".py") or names in a
    /// project, a few folders deep, skipping hidden folders and node_modules.
    /// Nil when the folder cannot be read or is too big to finish.
    static func hasFiles(_ root: String, _ patterns: [String], maxDepth: Int = 4, maxEntries: Int = 20_000) -> Bool? {
        let manager = FileManager.default
        var isFolder: ObjCBool = false
        guard manager.fileExists(atPath: root, isDirectory: &isFolder), isFolder.boolValue else { return nil }
        var seen = 0
        var queue: [(String, Int)] = [(root, 0)]
        while !queue.isEmpty {
            let (folder, depth) = queue.removeFirst()
            guard let names = try? manager.contentsOfDirectory(atPath: folder) else {
                if depth == 0 { return nil }
                continue
            }
            for name in names {
                seen += 1
                if seen > maxEntries { return nil }
                let entry = folder + "/" + name
                var directory: ObjCBool = false
                manager.fileExists(atPath: entry, isDirectory: &directory)
                if directory.boolValue {
                    if depth + 1 < maxDepth, !name.hasPrefix("."), name != "node_modules" { queue.append((entry, depth + 1)) }
                    continue
                }
                let lower = name.lowercased()
                if patterns.contains(where: { $0.hasPrefix(".") ? lower.hasSuffix($0.lowercased()) : lower == $0.lowercased() }) {
                    return true
                }
            }
        }
        return false
    }

    private static func workspaceFile(_ window: [String: Any]) -> String? {
        for (outer, inner) in [("workspaceIdentifier", "configURIPath"), ("workspace", "configPath")] {
            if let id = window[outer] as? [String: Any], let file = path(of: id[inner] as? String) { return file }
        }
        return nil
    }

    /// A working folder that names a project: not the disk root and not inside an editor's own files.
    private static func isProjectFolder(_ folder: String) -> Bool {
        if folder.isEmpty || folder == "/" || (folder.count <= 3 && folder.contains(":")) { return false }
        let slashed = folder.replacingOccurrences(of: "\\", with: "/").lowercased()
        return !slashed.contains("/extensions/") && !slashed.contains(".app/") && !slashed.contains("/resources/app")
    }

    private static func isInside(_ path: String, _ root: String) -> Bool {
        func clean(_ s: String) -> String {
            var t = s.replacingOccurrences(of: "\\", with: "/").lowercased()
            while t.hasSuffix("/") { t.removeLast() }
            return t
        }
        let a = clean(path), b = clean(root)
        return a == b || a.hasPrefix(b + "/")
    }

    private static func leaf(_ path: String) -> String {
        var trimmed = Substring(path)
        while let last = trimmed.last, last == "/" || last == "\\" { trimmed = trimmed.dropLast() }
        guard let cut = trimmed.lastIndex(where: { $0 == "/" || $0 == "\\" }) else { return String(trimmed) }
        return String(trimmed[trimmed.index(after: cut)...])
    }

    private static func normalize(_ path: String, separator: Character) -> String {
        var parts: [Substring] = []
        for part in path.split(whereSeparator: { $0 == "/" || $0 == "\\" }) {
            if part == "." { continue }
            if part == "..", !parts.isEmpty { parts.removeLast() } else if part != ".." { parts.append(part) }
        }
        return (path.first == separator ? String(separator) : "") + parts.joined(separator: String(separator))
    }
}

/// A decoded JSON value, so JSON5 input can be read without JSONSerialization.
private nonisolated enum JSONValue: Decodable {
    case object([String: JSONValue]), array([JSONValue]), string(String), number(Double), bool(Bool), null

    init(from decoder: any Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { self = .null }
        else if let value = try? container.decode(Bool.self) { self = .bool(value) }
        else if let value = try? container.decode(Double.self) { self = .number(value) }
        else if let value = try? container.decode(String.self) { self = .string(value) }
        else if let value = try? container.decode([JSONValue].self) { self = .array(value) }
        else { self = .object(try container.decode([String: JSONValue].self)) }
    }

    var any: Any {
        switch self {
        case .object(let o): o.mapValues(\.any)
        case .array(let a): a.map(\.any)
        case .string(let s): s
        case .number(let n): n
        case .bool(let b): b
        case .null: NSNull()
        }
    }
}

/// How long each tool has sat idle. A tool counts as busy in a sample when it
/// used more than 1% of a core since the last one; idle time runs from its last
/// busy sample, or from when Ballast first saw it.
nonisolated struct ToolActivity: Sendable {
    private var seen: [ProcessRef: (firstSeen: Date, lastBusy: Date?, cpuNanos: UInt64, at: Date)] = [:]

    mutating func record(_ copies: [ToolCopy], at now: Date) {
        var next: [ProcessRef: (firstSeen: Date, lastBusy: Date?, cpuNanos: UInt64, at: Date)] = [:]
        for copy in copies {
            if var entry = seen[copy.root] {
                let elapsed = now.timeIntervalSince(entry.at)
                let used = Double(copy.cpuNanos &- min(entry.cpuNanos, copy.cpuNanos)) / 1e9
                if elapsed > 0, used / elapsed >= 0.01 { entry.lastBusy = now }
                entry.cpuNanos = copy.cpuNanos
                entry.at = now
                next[copy.root] = entry
            } else {
                next[copy.root] = (now, nil, copy.cpuNanos, now)
            }
        }
        seen = next
    }

    /// Idle time, or nil when the tool was busy in the last sample or is unknown.
    func idleFor(_ root: ProcessRef, at now: Date) -> TimeInterval? {
        guard let entry = seen[root] else { return nil }
        let since = entry.lastBusy ?? entry.firstSeen
        return since == now ? nil : now.timeIntervalSince(since)
    }
}

/// One line in the tools view.
nonisolated struct ToolLine: Sendable, Identifiable {
    var name: String
    var detail: String
    var memoryBytes: UInt64
    var isWarning: Bool
    /// Where Ballast can turn this language server off, when it can: Pylance.
    var turnOff: PylanceSwitch? = nil
    var id: String { name + "|" + detail }
}

/// Where Pylance can be switched off for one window: a project folder, whose
/// .vscode/settings.json gets the line, or a .code-workspace file, whose
/// "settings" get it.
nonisolated struct PylanceSwitch: Sendable, Equatable {
    var path: String
    var isWorkspaceFile: Bool
    var name: String
}

/// Plain-words lines for the tools view. Mirrors `ToolSummary` and `ToolLines` in the Windows core.
nonisolated enum ToolLines {
    /// Such as "3 sessions, 2 idle for 40m or more"; the line's name says which agent.
    static func agents(_ label: String, idle: [TimeInterval?], idleAfter: TimeInterval) -> String {
        let count = idle.count
        let sleeping = idle.compactMap { $0 }.filter { $0 >= idleAfter }
        let head = count == 1 ? "1 session" : "\(count) sessions"
        guard let least = sleeping.min() else { return head }
        let tail = sleeping.count == count
            ? (count == 1 ? "idle for \(Fmt.duration(least))" : "all idle for \(Fmt.duration(least)) or more")
            : "\(sleeping.count) idle for \(Fmt.duration(least)) or more"
        return "\(head), \(tail)"
    }

    static func lines(
        for window: ToolWindow,
        gaps: [LanguageGap],
        idleFor: (ProcessRef) -> TimeInterval?,
        idleAfter: TimeInterval
    ) -> [ToolLine] {
        var lines: [ToolLine] = []
        func grouped(_ kind: String) -> [(String, [ToolCopy])] {
            var order: [String] = []
            var map: [String: [ToolCopy]] = [:]
            for tool in window.tools where tool.kind == kind {
                if map[tool.label] == nil { order.append(tool.label) }
                map[tool.label, default: []].append(tool)
            }
            return order.map { ($0, map[$0]!) }
        }
        for (label, agents) in grouped(ToolKind.agent) {
            lines.append(ToolLine(
                name: label,
                detail: Self.agents(label, idle: agents.map { idleFor($0.root) }, idleAfter: idleAfter),
                memoryBytes: agents.reduce(0) { $0 + $1.memoryBytes },
                isWarning: false
            ))
        }
        for (label, servers) in grouped(ToolKind.mcp) {
            lines.append(ToolLine(
                name: label,
                detail: servers.count == 1 ? "MCP server" : "MCP server, \(servers.count) copies",
                memoryBytes: servers.reduce(0) { $0 + $1.memoryBytes },
                isWarning: servers.count > 1
            ))
        }
        // Copies of one server, such as the two tsserver processes VS Code runs per
        // window, are one line, as MCP servers are.
        var others: [(key: String, tools: [ToolCopy])] = []
        for tool in window.tools where tool.kind != ToolKind.agent && tool.kind != ToolKind.mcp {
            let key = tool.kind + "|" + tool.label
            if let index = others.firstIndex(where: { $0.key == key }) { others[index].tools.append(tool) }
            else { others.append((key, [tool])) }
        }
        for (_, copies) in others {
            let tool = copies[0]
            let gap = copies.contains { copy in gaps.contains { $0.server.root == copy.root } }
            var plain = switch tool.kind {
            case ToolKind.languageServer: "Language server"
            case ToolKind.devServer: "Dev server"
            default: "Helper"
            }
            if copies.count > 1 { plain += ", \(copies.count) copies" }
            let detail = gap
                ? "Nothing in \(window.title ?? "this window") needs it. Turn its extension off for this workspace."
                : plain
            // Pylance has a documented off switch in the window's settings; others don't.
            let off = gap && tool.label == "Pylance" ? pylanceSwitch(window) : nil
            lines.append(ToolLine(name: tool.label, detail: detail, memoryBytes: copies.reduce(0) { $0 + $1.memoryBytes },
                                  isWarning: gap, turnOff: off))
        }
        return lines.sorted { $0.memoryBytes > $1.memoryBytes }
    }

    /// Where a window's settings live. A window opened from a .code-workspace file
    /// reads its settings from that file, and VS Code ignores this kind of setting
    /// in the folders' own settings there. Any other window reads its folder's
    /// .vscode/settings.json.
    static func pylanceSwitch(_ window: ToolWindow) -> PylanceSwitch? {
        if let file = window.workspaceFile {
            let name = window.title ?? ((file as NSString).lastPathComponent as NSString).deletingPathExtension
            return PylanceSwitch(path: file, isWorkspaceFile: true, name: name)
        }
        return projectRoot(window.roots).map {
            PylanceSwitch(path: $0, isWorkspaceFile: false, name: ($0 as NSString).lastPathComponent)
        }
    }

    /// The one project folder a window shows: its only folder, or the folder that
    /// holds all the others (tools often run in a project's subfolders). Nil for a
    /// window with unrelated folders, where one settings file can't cover them all.
    static func projectRoot(_ roots: [String]) -> String? {
        let cleaned = roots.map { $0.hasSuffix("/") && $0.count > 1 ? String($0.dropLast()) : $0 }
        return cleaned.first { candidate in
            cleaned.allSatisfy { $0 == candidate || $0.hasPrefix(candidate + "/") }
        }
    }

    /// "VS Code · shop", or the host alone when the project is unknown.
    static func title(_ window: ToolWindow) -> String {
        window.title.map { "\(window.host) · \($0)" } ?? window.host
    }
}

/// Reads the open windows of every editor the naming sheet knows.
nonisolated enum EditorState {
    static func read(
        settingsBase: String = NSHomeDirectory() + "/Library/Application Support",
        spec: NamingSpec? = NamingSpec.standard
    ) -> [OpenWorkspace] {
        guard let spec else { return [] }
        var all: [OpenWorkspace] = []
        for folder in spec.kinds.hosts.flatMap({ $0.settingsFolders ?? [] }) {
            let storage = "\(settingsBase)/\(folder)/User/globalStorage/storage.json"
            if let json = readText(storage) { all += ToolWindows.openWorkspaces(json, readText: readText) }
        }
        return all
    }

    private static func readText(_ path: String) -> String? {
        guard let size = (try? FileManager.default.attributesOfItem(atPath: path))?[.size] as? Int, size < 8_000_000 else { return nil }
        return try? String(contentsOfFile: path, encoding: .utf8)
    }
}
