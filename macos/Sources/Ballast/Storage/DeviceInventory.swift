import Foundation

nonisolated enum DeviceInventory {
    struct SimulatorDevice: Sendable, Equatable {
        var udid: String
        var name: String
        var runtime: String
        var state: String
        var isAvailable: Bool
        var dataPath: String
        var sizeBytes: UInt64
        var lastUsedAt: Date?

        var folder: String { (dataPath as NSString).deletingLastPathComponent }
        var isBooted: Bool { state == "Booted" }
    }

    struct SimulatorRuntime: Sendable, Equatable {
        var identifier: String
        var runtimeIdentifier: String
        var version: String
        var build: String
        var sizeBytes: UInt64
        var deletable: Bool
        var lastUsedAt: Date?
        var path: String
    }

    struct VirtualDevice: Sendable, Equatable {
        var name: String
        var ini: String
        var folder: String
        var systemImage: String?
    }

    static func runtimeName(_ identifier: String) -> String {
        guard let range = identifier.range(of: "SimRuntime.") else { return identifier }
        let tail = identifier[range.upperBound...]
        guard let dash = tail.firstIndex(of: "-") else { return String(tail) }
        let platform = tail[..<dash]
        let version = tail[tail.index(after: dash)...].replacingOccurrences(of: "-", with: ".")
        return "\(platform) \(version)"
    }

    private static func date(_ value: Any?) -> Date? {
        guard let string = value as? String else { return nil }
        return ISO8601DateFormatter().date(from: string)
    }

    private static func bytes(_ value: Any?) -> UInt64 {
        if let number = value as? NSNumber { return number.uint64Value }
        return 0
    }

    static func parseDevices(_ data: Data) -> [SimulatorDevice] {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let devices = root["devices"] as? [String: [[String: Any]]]
        else { return [] }

        var out: [SimulatorDevice] = []
        for (runtime, list) in devices {
            for entry in list {
                guard let udid = entry["udid"] as? String,
                      let dataPath = entry["dataPath"] as? String
                else { continue }
                out.append(SimulatorDevice(
                    udid: udid,
                    name: entry["name"] as? String ?? udid,
                    runtime: runtime,
                    state: entry["state"] as? String ?? "",
                    isAvailable: entry["isAvailable"] as? Bool ?? true,
                    dataPath: dataPath,
                    sizeBytes: bytes(entry["dataPathSize"]),
                    lastUsedAt: date(entry["lastUsedAt"]) ?? date(entry["lastBootedAt"])
                ))
            }
        }
        return out.sorted { $0.sizeBytes > $1.sizeBytes }
    }

    static func parseRuntimes(_ data: Data) -> [SimulatorRuntime] {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: [String: Any]]
        else { return [] }
        return root.map { key, entry in
            SimulatorRuntime(
                identifier: entry["identifier"] as? String ?? key,
                runtimeIdentifier: entry["runtimeIdentifier"] as? String ?? "",
                version: entry["version"] as? String ?? "",
                build: entry["build"] as? String ?? "",
                sizeBytes: bytes(entry["sizeBytes"]),
                deletable: entry["deletable"] as? Bool ?? false,
                lastUsedAt: date(entry["lastUsedAt"]),
                path: entry["path"] as? String ?? entry["mountPath"] as? String ?? ""
            )
        }
        .sorted { $0.sizeBytes > $1.sizeBytes }
    }

    /// Two runtimes can share one runtime identifier (a release and a beta of the
    /// same version), and simctl lists devices by identifier, so only the most
    /// recently used of the pair is treated as the one the devices run on.
    static func runtimeUsers(
        _ runtimes: [SimulatorRuntime], devices: [SimulatorDevice]
    ) -> [String: [String]] {
        var users: [String: [String]] = [:]
        let byIdentifier = Dictionary(grouping: runtimes, by: \.runtimeIdentifier)
        for (identifier, sharing) in byIdentifier {
            let names = devices.filter { $0.runtime == identifier && $0.isAvailable }.map(\.name)
            guard !names.isEmpty else { continue }
            let owner = sharing.max { ($0.lastUsedAt ?? .distantPast) < ($1.lastUsedAt ?? .distantPast) }
            if let owner { users[owner.identifier] = names }
        }
        return users
    }

    static func parseConfig(_ text: String) -> [String: String] {
        var out: [String: String] = [:]
        for line in text.split(whereSeparator: \.isNewline) {
            guard let equals = line.firstIndex(of: "=") else { continue }
            let key = line[..<equals].trimmingCharacters(in: .whitespaces)
            let value = line[line.index(after: equals)...].trimmingCharacters(in: .whitespaces)
            out[key] = value
        }
        return out
    }

    static func virtualDevices(home: String, fileManager: FileManager = .default) -> [VirtualDevice] {
        let base = home + "/.android/avd"
        guard let names = try? fileManager.contentsOfDirectory(atPath: base) else { return [] }
        return names.filter { $0.hasSuffix(".ini") }.compactMap { name in
            let ini = base + "/" + name
            let deviceName = String(name.dropLast(4))
            let settings = (try? String(contentsOfFile: ini, encoding: .utf8)).map(parseConfig) ?? [:]
            let folder = settings["path"].flatMap { $0.isEmpty ? nil : $0 } ?? base + "/\(deviceName).avd"
            guard folder.hasPrefix(base + "/"), fileManager.fileExists(atPath: folder) else { return nil }
            let config = (try? String(contentsOfFile: folder + "/config.ini", encoding: .utf8)).map(parseConfig) ?? [:]
            let image = config["image.sysdir.1"].map { $0.hasSuffix("/") ? String($0.dropLast()) : $0 }
            return VirtualDevice(name: deviceName, ini: ini, folder: folder, systemImage: image)
        }
    }

    static func systemImages(sdk: String, fileManager: FileManager = .default) -> [String] {
        let base = sdk + "/system-images"
        var out: [String] = []
        for api in (try? fileManager.contentsOfDirectory(atPath: base)) ?? [] where !api.hasPrefix(".") {
            for tag in (try? fileManager.contentsOfDirectory(atPath: "\(base)/\(api)")) ?? [] where !tag.hasPrefix(".") {
                for abi in (try? fileManager.contentsOfDirectory(atPath: "\(base)/\(api)/\(tag)")) ?? [] where !abi.hasPrefix(".") {
                    out.append("system-images/\(api)/\(tag)/\(abi)")
                }
            }
        }
        return out
    }

    static func imageUsers(_ images: [String], devices: [VirtualDevice]) -> [String: [String]] {
        var users: [String: [String]] = [:]
        for image in images {
            let names = devices.filter { $0.systemImage == image }.map(\.name)
            if !names.isEmpty { users[image] = names }
        }
        return users
    }

    static func imageTitle(_ relative: String) -> String {
        let parts = relative.split(separator: "/").map(String.init)
        guard parts.count == 4 else { return relative }
        let api = parts[1].replacingOccurrences(of: "android-", with: "Android ")
        let tag = parts[2].replacingOccurrences(of: "_", with: " ")
        return "\(api) · \(tag) · \(parts[3])"
    }

    static func names(_ list: [String]) -> String {
        switch list.count {
        case 0: return ""
        case 1: return list[0]
        case 2: return "\(list[0]) and \(list[1])"
        default: return "\(list[0]), \(list[1]) and \(list.count - 2) more"
        }
    }
}
