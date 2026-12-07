import Foundation

nonisolated final class ProjectActivity: @unchecked Sendable {
    static let quietFolders: [String] = [
        "node_modules", ".git", ".next", "build", "Pods", ".gradle", ".cxx", "dist", "target",
        ".turbo", ".expo", "DerivedData", ".openai", ".claude", ".codex", ".cursor", ".agents",
        ".pnpm-store", ".svelte-kit", ".nuxt", ".vite", ".angular", ".parcel-cache",
    ]
    static let ignoredFiles: [String] = [
        "AGENTS.md", "AGENT.md", "CLAUDE.md", "CODEX.md", ".DS_Store", "CLAUDE.local.md",
    ]
    static let platformFolders: Set<String> = ["ios", "android", "app", "apps", "packages"]

    let home: String
    let since: Date
    private let reference: URL
    private let lock = NSLock()
    private var roots: [String: String] = [:]
    private var activity: [String: Bool] = [:]

    init(home: String, activeDays: Double, now: Date = Date()) {
        self.home = home
        self.since = now.addingTimeInterval(-activeDays * 86_400)
        reference = FileManager.default.temporaryDirectory
            .appendingPathComponent("ballast-activity-\(UUID().uuidString)")
        FileManager.default.createFile(atPath: reference.path, contents: Data())
        try? FileManager.default.setAttributes([.modificationDate: since], ofItemAtPath: reference.path)
    }

    deinit {
        try? FileManager.default.removeItem(at: reference)
    }

    func root(for match: String) -> String {
        let start = (match as NSString).deletingLastPathComponent
        lock.lock()
        if let cached = roots[start] { lock.unlock(); return cached }
        lock.unlock()

        let found = Self.projectRoot(startingAt: start, home: home)
        lock.lock()
        roots[start] = found
        lock.unlock()
        return found
    }

    static func projectRoot(startingAt start: String, home: String, fileManager: FileManager = .default) -> String {
        var current = start
        while current.hasPrefix(home + "/") {
            if fileManager.fileExists(atPath: current + "/.git") { return current }
            current = (current as NSString).deletingLastPathComponent
        }
        var fallback = start
        while Self.platformFolders.contains((fallback as NSString).lastPathComponent),
              (fallback as NSString).deletingLastPathComponent.hasPrefix(home + "/") {
            fallback = (fallback as NSString).deletingLastPathComponent
        }
        return fallback
    }

    func isActive(_ root: String) -> Bool {
        lock.lock()
        if let cached = activity[root] { lock.unlock(); return cached }
        lock.unlock()

        let active = Self.hasRecentWork(in: root, newerThan: reference.path)
        lock.lock()
        activity[root] = active
        lock.unlock()
        return active
    }

    static func hasRecentWork(in root: String, newerThan reference: String) -> Bool {
        var args = [root, "("]
        for (index, name) in quietFolders.enumerated() {
            if index > 0 { args.append("-o") }
            args += ["-name", name]
        }
        args += [")", "-prune", "-o", "-type", "f", "-newer", reference]
        for name in ignoredFiles { args += ["!", "-name", name] }
        args += ["-print", "-quit"]
        guard let output = Shell.run("/usr/bin/find", args, timeout: 30) else { return true }
        return !output.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }
}

nonisolated struct RunningProcesses: Sendable {
    var executables: [String]
    var emulatorArguments: [String]
    /// False when the process list could not be read in full. Nothing can then
    /// be shown not to be running, so every check answers as if it were.
    var isComplete = true

    static let unknownHolder = "an app Ballast couldn't check"

    static func snapshot() -> RunningProcesses {
        let comm = Shell.run("/bin/ps", ["-axww", "-o", "comm="], timeout: 20)
        let args = Shell.run("/bin/ps", ["-axww", "-o", "args="], timeout: 20)
        return parse(comm: comm, args: args)
    }

    static func parse(comm: String?, args: String?) -> RunningProcesses {
        let executables = (comm ?? "").split(separator: "\n").map { $0.trimmingCharacters(in: .whitespaces) }
        let emulators = (args ?? "").split(separator: "\n")
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { line in
                let executable = line.split(separator: " ").first.map(String.init) ?? ""
                return (executable as NSString).lastPathComponent.hasPrefix("qemu-system")
            }
        return RunningProcesses(
            executables: executables,
            emulatorArguments: emulators,
            isComplete: comm != nil && args != nil && !executables.isEmpty
        )
    }

    func holder(matching patterns: [String]) -> String? {
        guard !patterns.isEmpty else { return nil }
        guard isComplete else { return Self.unknownHolder }
        guard let path = executables.first(where: { path in patterns.contains { path.contains($0) } })
        else { return nil }
        return Self.appName(from: path)
    }

    func isEmulatorRunning(_ name: String) -> Bool {
        guard isComplete else { return true }
        return emulatorArguments.contains { line in
            line.contains("-avd \(name) ") || line.hasSuffix("-avd \(name)") || line.contains("@\(name)")
        }
    }

    static func appName(from executable: String) -> String {
        let parts = executable.split(separator: "/").map(String.init)
        if let bundle = parts.first(where: { $0.hasSuffix(".app") }) {
            return String(bundle.dropLast(4))
        }
        return parts.last ?? executable
    }

    static func appPatterns(forSupportFolder folder: String) -> [String] {
        let aliases = ["Code": "Visual Studio Code", "Slack": "Slack", "discord": "Discord"]
        let name = aliases[folder] ?? folder
        return ["/\(name).app/"]
    }
}
