import Foundation

/// The gate's limits as Ballast keeps them in gate.json, the file every
/// `ballast gate` call reads afresh. The mode picks this Mac's tuned limits;
/// a limit set here replaces that one value, and nil follows the mode again.
/// Mirrors `GateSettings` in windows/src/Ballast.Core/Gate.
nonisolated struct GateSettingsFile: Equatable, Sendable {
    var mode: TuningMode = .balanced
    var jobs: Int?
    var load: Double?
    var memoryFreePercent: Double?

    static var defaultPath: String {
        NSHomeDirectory() + "/Library/Application Support/Ballast/gate.json"
    }

    static func read(from path: String = defaultPath) -> GateSettingsFile {
        guard let data = FileManager.default.contents(atPath: path) else { return GateSettingsFile() }
        return parse(data)
    }

    static func parse(_ data: Data) -> GateSettingsFile {
        guard let root = (try? JSONSerialization.jsonObject(with: data, options: [.json5Allowed])) as? [String: Any] else {
            return GateSettingsFile()
        }
        func number(_ key: String, _ range: ClosedRange<Double>) -> Double? {
            guard let value = root[key] as? NSNumber, !(root[key] is Bool) else { return nil }
            return range.contains(value.doubleValue) ? value.doubleValue : nil
        }
        return GateSettingsFile(
            mode: (root["mode"] as? String).flatMap { TuningMode(rawValue: $0.lowercased()) } ?? .balanced,
            jobs: number("jobs", 1...64).map { Int($0.rounded()) },
            load: number("load", 0.1...10_000),
            memoryFreePercent: number("memoryFreePercent", 0...100)
        )
    }

    /// The same shape the CLI writes: mode first, then only the limits set by hand.
    var json: String {
        func n(_ value: Double) -> String {
            value == value.rounded() ? String(Int(value)) : String(value)
        }
        var lines = ["  \"mode\": \"\(mode.rawValue)\""]
        if let jobs { lines.append("  \"jobs\": \(jobs)") }
        if let load { lines.append("  \"load\": \(n(load))") }
        if let memoryFreePercent { lines.append("  \"memoryFreePercent\": \(n(memoryFreePercent))") }
        return "{\n" + lines.joined(separator: ",\n") + "\n}\n"
    }

    func write(to path: String = defaultPath) throws {
        let folder = (path as NSString).deletingLastPathComponent
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        try json.write(toFile: path, atomically: true, encoding: .utf8)
    }

    /// Reads, changes and writes back in one step.
    static func update(at path: String = defaultPath, _ change: (inout GateSettingsFile) -> Void) {
        var settings = read(from: path)
        let before = settings
        change(&settings)
        if settings != before { try? settings.write(to: path) }
    }

    /// The limits in effect: the mode's tuned values with any set here in their place.
    func limits(_ machine: MachineProfile) -> (jobs: Int, load: Double, memoryFreePercent: Double) {
        let tuned = Tuner.derive(machine, mode)
        func value(_ key: String) -> Double { tuned.first { $0.key == key }?.value ?? 0 }
        return (jobs ?? Int(value("heavyJobs")), load ?? value("loadLimit"), memoryFreePercent ?? value("gateMemoryFreePercent"))
    }
}

/// The ballast command-line tool inside the app, and the Claude Code setup it
/// does: `ballast gate setup` writes the hook and links ~/.local/bin/ballast to
/// this copy, so the hook updates with the app.
nonisolated enum GateTool {
    /// The bundled tool, when this build has one.
    static var helper: String? {
        let path = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/ballast").path
        return FileManager.default.isExecutableFile(atPath: path) ? path : nil
    }

    static var recordPath: String {
        NSHomeDirectory() + "/Library/Application Support/Ballast/claude-code-hook.json"
    }

    /// Whether the hook the setup wrote is still in Claude Code's settings.
    static func isSetUp(recordPath: String = recordPath) -> Bool {
        guard let data = FileManager.default.contents(atPath: recordPath),
              let record = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let file = record["settingsFile"] as? String,
              let command = record["command"] as? String,
              let settings = FileManager.default.contents(atPath: file) else { return false }
        return hookCommands(in: settings).contains(command)
    }

    /// Every command in a Claude Code settings file's PreToolUse hooks.
    static func hookCommands(in data: Data) -> [String] {
        guard let root = (try? JSONSerialization.jsonObject(with: data, options: [.json5Allowed])) as? [String: Any],
              let hooks = root["hooks"] as? [String: Any],
              let pre = hooks["PreToolUse"] as? [[String: Any]] else { return [] }
        return pre.flatMap { ($0["hooks"] as? [[String: Any]]) ?? [] }.compactMap { $0["command"] as? String }
    }

    struct Result: Sendable {
        var status: Int32
        var output: String
        var error: String
        var lines: [String] { output.split(separator: "\n").map(String.init) }
    }

    /// Runs the bundled tool with these arguments, off the main thread.
    static func run(_ arguments: [String]) async -> Result {
        guard let helper else { return Result(status: -1, output: "", error: "This build of Ballast has no ballast tool inside it.") }
        return await Task.detached {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: helper)
            process.arguments = arguments
            let out = Pipe(), err = Pipe()
            process.standardOutput = out
            process.standardError = err
            do {
                try process.run()
            } catch {
                return Result(status: -1, output: "", error: error.localizedDescription)
            }
            let output = out.fileHandleForReading.readDataToEndOfFile()
            let errors = err.fileHandleForReading.readDataToEndOfFile()
            process.waitUntilExit()
            return Result(
                status: process.terminationStatus,
                output: String(decoding: output, as: UTF8.self),
                error: String(decoding: errors, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            )
        }.value
    }

    /// After the app moves or a new copy replaces it, points the link the setup
    /// made back at this copy. Touches nothing when the setup hasn't been run,
    /// or when the link is someone else's.
    static func keepLinkCurrent(recordPath: String = recordPath) {
        guard let helper,
              let data = FileManager.default.contents(atPath: recordPath),
              let record = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let link = record["link"] as? String,
              let target = try? FileManager.default.destinationOfSymbolicLink(atPath: link),
              target != helper,
              !FileManager.default.fileExists(atPath: target) else { return }
        try? FileManager.default.removeItem(atPath: link)
        try? FileManager.default.createSymbolicLink(atPath: link, withDestinationPath: helper)
    }
}
