import Foundation

/// One line of the setup checkup: a setting that decides how a developer's
/// Mac copes with memory, whether it is right, and how to fix it.
nonisolated struct CheckItem: Sendable, Identifiable, Equatable {
    enum Action: Sendable, Equatable {
        /// Adds an empty .metadata_never_index file to each folder. Creates files; deletes nothing.
        case keepSpotlightOut([String])
        /// Clears Docker's build cache and dangling images. Containers and volumes are kept.
        case clearDockerCache
    }

    var id: String
    var title: String
    /// Nil when the tool is not installed, so the line does not count.
    var passed: Bool?
    var detail: String
    var action: Action? = nil
    var actionTitle: String? = nil
}

/// Reads other apps' settings, never writes them. Every parser takes text so
/// it can be checked against real files.
nonisolated enum Checkup {
    // MARK: Docker

    struct DockerLimits: Equatable, Sendable {
        var memoryMiB: Int?
        var cpus: Int?
    }

    /// Docker Desktop's settings-store.json (MemoryMiB, Cpus).
    static func dockerLimits(settingsJSON: String) -> DockerLimits? {
        guard let data = settingsJSON.data(using: .utf8),
              let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return nil }
        return DockerLimits(memoryMiB: (object["MemoryMiB"] as? NSNumber)?.intValue, cpus: (object["Cpus"] as? NSNumber)?.intValue)
    }

    /// Docker is capped when its VM may use at most half the memory and leaves a core free.
    static func docker(_ limits: DockerLimits?, ramBytes: UInt64, cores: Int) -> CheckItem {
        let id = "docker"
        guard let limits else {
            return CheckItem(id: id, title: "Docker", passed: nil, detail: "Docker Desktop is not installed.")
        }
        let ramMiB = Int(ramBytes / 1_048_576)
        guard let memory = limits.memoryMiB else {
            return CheckItem(id: id, title: "Docker is capped", passed: false,
                             detail: "No memory limit is set, so Docker takes its default share. Set one in Docker Desktop, Settings, Resources.")
        }
        let memoryOK = memory <= ramMiB / 2
        let cpuOK = (limits.cpus ?? cores) < cores
        let cap = "\(Fmt.bytes(UInt64(memory) * 1_048_576)) and \(limits.cpus.map { "\($0) of \(cores)" } ?? "all \(cores)") CPUs"
        if memoryOK && cpuOK {
            return CheckItem(id: id, title: "Docker is capped", passed: true, detail: "Its VM may use \(cap).")
        }
        let advice = memoryOK
            ? "Leave at least one CPU for everything else"
            : "Keep it to half your memory or less (\(Fmt.bytes(UInt64(ramMiB / 2) * 1_048_576)))"
        return CheckItem(id: id, title: "Docker is capped", passed: false,
                         detail: "Its VM may use \(cap). \(advice), in Docker Desktop, Settings, Resources.")
    }

    /// The bytes `docker builder prune` and `docker image prune` report reclaiming,
    /// from their "Total reclaimed space: 1.2GB" lines.
    static func reclaimed(_ output: String) -> UInt64 {
        var total: UInt64 = 0
        for line in output.split(separator: "\n") where line.hasPrefix("Total reclaimed space:") {
            let value = line.dropFirst("Total reclaimed space:".count).trimmingCharacters(in: .whitespaces)
            total += parseSize(value) ?? 0
        }
        return total
    }

    /// Docker's sizes: "0B", "512kB", "1.25GB" (decimal units).
    static func parseSize(_ text: String) -> UInt64? {
        let units: [(String, Double)] = [("TB", 1e12), ("GB", 1e9), ("MB", 1e6), ("kB", 1e3), ("KB", 1e3), ("B", 1)]
        for (suffix, scale) in units where text.hasSuffix(suffix) {
            guard let number = Double(text.dropLast(suffix.count)) else { return nil }
            return UInt64(number * scale)
        }
        return nil
    }

    // MARK: Chrome

    /// Memory Saver from Chrome's Local State: performance_tuning.high_efficiency_mode.state,
    /// where 0 is off. Nil when the file says nothing about it.
    static func chromeMemorySaver(localStateJSON: String) -> Bool? {
        guard let data = localStateJSON.data(using: .utf8),
              let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let tuning = object["performance_tuning"] as? [String: Any] else { return nil }
        guard let mode = tuning["high_efficiency_mode"] as? [String: Any], let state = (mode["state"] as? NSNumber)?.intValue else {
            return false
        }
        return state != 0
    }

    static func chrome(_ memorySaver: Bool?, installed: Bool) -> CheckItem {
        guard installed else { return CheckItem(id: "chrome", title: "Chrome", passed: nil, detail: "Chrome is not installed.") }
        return memorySaver == true
            ? CheckItem(id: "chrome", title: "Chrome Memory Saver is on", passed: true, detail: "Tabs you are not using give their memory back.")
            : CheckItem(id: "chrome", title: "Chrome Memory Saver is on", passed: false,
                        detail: "Turn it on in Chrome, Settings, Performance, so tabs you are not using give their memory back.")
    }

    // MARK: Node

    /// The cap NODE_OPTIONS sets with --max-old-space-size, in MB, from shell startup files.
    static func nodeCap(shellFiles: [String]) -> Int? {
        for text in shellFiles {
            for line in text.split(separator: "\n") {
                let trimmed = line.trimmingCharacters(in: .whitespaces)
                guard !trimmed.hasPrefix("#"), trimmed.contains("NODE_OPTIONS"),
                      let range = trimmed.range(of: "--max-old-space-size=") else { continue }
                let digits = trimmed[range.upperBound...].prefix { $0.isNumber }
                if let value = Int(digits) { return value }
            }
        }
        return nil
    }

    static func node(_ cap: Int?, environment: String?, installed: Bool) -> CheckItem {
        guard installed else { return CheckItem(id: "node", title: "Node", passed: nil, detail: "Node is not installed.") }
        let fromEnvironment = environment.flatMap { nodeCap(shellFiles: ["NODE_OPTIONS=" + $0]) }
        if let mb = cap ?? fromEnvironment {
            return CheckItem(id: "node", title: "Node's memory is capped", passed: true,
                             detail: "NODE_OPTIONS stops each Node process at \(Fmt.bytes(UInt64(mb) * 1_048_576)).")
        }
        return CheckItem(id: "node", title: "Node's memory is capped", passed: false,
                         detail: "Add export NODE_OPTIONS=--max-old-space-size=4096 to ~/.zshrc so one dev server cannot grow past 4 GB.")
    }

    // MARK: Spotlight

    /// Project folders are kept out of Spotlight with an empty .metadata_never_index file,
    /// so indexing does not compete with builds for the disk and processor.
    static func spotlight(roots: [String], hasMarker: (String) -> Bool) -> CheckItem {
        guard !roots.isEmpty else {
            return CheckItem(id: "spotlight", title: "Spotlight skips your projects", passed: nil,
                             detail: "Open a project in your editor and Ballast can check it.")
        }
        let missing = roots.filter { !hasMarker($0) }
        if missing.isEmpty {
            return CheckItem(id: "spotlight", title: "Spotlight skips your projects", passed: true,
                             detail: "All \(roots.count) open project folders are kept out of the index.")
        }
        let names = missing.prefix(3).map { ($0 as NSString).lastPathComponent }.joined(separator: ", ")
        return CheckItem(
            id: "spotlight", title: "Spotlight skips your projects", passed: false,
            detail: "Spotlight indexes \(missing.count) of your \(roots.count) open project folders (\(names)\(missing.count > 3 ? "…" : "")), "
                + "and every build makes it read them again. Their files stay searchable in your editor.",
            action: .keepSpotlightOut(missing),
            actionTitle: "Keep Spotlight out"
        )
    }

    /// Files that make a folder a code project. A folder of documents an editor
    /// happens to have open is never kept out of Spotlight.
    static let projectMarkers = [".git", "package.json", "go.mod", "Cargo.toml", "pyproject.toml", "requirements.txt",
                                 "pom.xml", "build.gradle", "build.gradle.kts", "Package.swift", "composer.json", "Gemfile"]
    static let projectExtensions = [".sln", ".slnx", ".csproj", ".xcodeproj", ".xcworkspace"]

    static func isCodeProject(_ entries: [String]) -> Bool {
        entries.contains { name in projectMarkers.contains(name) || projectExtensions.contains { name.hasSuffix($0) } }
    }

    /// Code project roots under the home folder, never the home folder itself.
    static func projectRoots(_ workspaces: [OpenWorkspace], home: String, entries: (String) -> [String]) -> [String] {
        var roots: [String] = []
        for root in workspaces.flatMap(\.roots) where root.hasPrefix(home + "/") && !roots.contains(root) && isCodeProject(entries(root)) {
            roots.append(root)
        }
        return roots.sorted()
    }

    /// Creates the marker in each folder. Returns the folders it could write to.
    @discardableResult
    static func keepSpotlightOut(_ folders: [String]) -> [String] {
        folders.filter { folder in
            let marker = folder + "/.metadata_never_index"
            return FileManager.default.fileExists(atPath: marker) || FileManager.default.createFile(atPath: marker, contents: Data())
        }
    }

    // MARK: Score

    static func score(_ items: [CheckItem]) -> String {
        let counted = items.filter { $0.passed != nil }
        return "\(counted.filter { $0.passed == true }.count) of \(counted.count) set up"
    }

    // MARK: Gathering

    static func gather(home: String = NSHomeDirectory(), ramBytes: UInt64, cores: Int) -> [CheckItem] {
        func read(_ path: String) -> String? { try? String(contentsOfFile: home + "/" + path, encoding: .utf8) }
        let manager = FileManager.default

        let docker = read("Library/Group Containers/group.com.docker/settings-store.json").flatMap { dockerLimits(settingsJSON: $0) }
        let chromeState = read("Library/Application Support/Google/Chrome/Local State")
        let shells = [".zshrc", ".zprofile", ".zshenv", ".bash_profile", ".bashrc", ".profile"].compactMap(read)
        let nodeInstalled = ["/usr/local/bin/node", "/opt/homebrew/bin/node"].contains { manager.fileExists(atPath: $0) }
            || manager.fileExists(atPath: home + "/.nvm") || manager.fileExists(atPath: home + "/.volta")
        let roots = projectRoots(EditorState.read(settingsBase: home + "/Library/Application Support"), home: home) {
            (try? manager.contentsOfDirectory(atPath: $0)) ?? []
        }

        return [
            self.docker(docker, ramBytes: ramBytes, cores: cores),
            spotlight(roots: roots) { manager.fileExists(atPath: $0 + "/.metadata_never_index") },
            chrome(chromeState.flatMap { chromeMemorySaver(localStateJSON: $0) }, installed: chromeState != nil),
            node(nodeCap(shellFiles: shells), environment: ProcessInfo.processInfo.environment["NODE_OPTIONS"], installed: nodeInstalled),
        ]
    }

    // MARK: Docker cache

    static let dockerPaths = ["/usr/local/bin/docker", "/opt/homebrew/bin/docker", NSHomeDirectory() + "/.docker/bin/docker"]

    /// Clears Docker's build cache and dangling images, the two that only ever
    /// cost a rebuild. Containers, stopped or not, and volumes are left alone.
    /// Nil when Docker is not running.
    static func clearDockerCache() async -> UInt64? {
        guard let docker = dockerPaths.first(where: { FileManager.default.isExecutableFile(atPath: $0) }),
              run(docker, ["info", "--format", "{{.ServerVersion}}"]) != nil else { return nil }
        var total: UInt64 = 0
        for args in [["builder", "prune", "-f"], ["image", "prune", "-f"]] {
            if let output = run(docker, args) { total += reclaimed(output) }
        }
        await Cleaner().logExternal(path: "docker builder prune; docker image prune", bytes: total, method: "docker", category: "Docker")
        return total
    }

    private static func run(_ tool: String, _ args: [String]) -> String? {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: tool)
        process.arguments = args
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { return nil }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return process.terminationStatus == 0 ? String(decoding: data, as: UTF8.self) : nil
    }
}
