import Foundation

nonisolated struct InstalledApp: Identifiable, Sendable, Hashable {
    struct Leftover: Sendable, Hashable {
        var path: String
        var bytes: UInt64
    }

    var path: String
    var name: String
    var bundleID: String
    var version: String
    var bytes: UInt64
    var leftovers: [Leftover]
    var lastUsed: Date?
    var isMenuBarApp: Bool
    var lockedReason: String?

    var id: String { path }
    var dataBytes: UInt64 { leftovers.reduce(0) { $0 + $1.bytes } }
    var totalBytes: UInt64 { bytes + dataBytes }

    func isUnused(since days: Int, now: Date = Date()) -> Bool {
        guard let lastUsed else { return false }
        return now.timeIntervalSince(lastUsed) > Double(days) * 86_400
    }
}

nonisolated enum AppCatalog {
    static let vendorManaged = [
        "crowdstrike", "sentinel", "jamf", "eset", "paloalto", "globalprotect",
        "cisco", "alibaba.security", "kandji", "mosyle", "addigy",
    ]

    static let protectedBundles: Set<String> = [
        "com.apple.Safari", "com.apple.finder", "com.apple.systempreferences",
    ]

    /// Names too generic to match a folder in ~/Library by name alone. The
    /// bundle identifier still matches those apps.
    static let genericNames: Set<String> = [
        "music", "notes", "helper", "agent", "sync", "cloud", "manager", "utility", "google",
        "microsoft", "adobe", "apple", "jetbrains", "mozilla", "electron", "chrome", "app",
        "update", "updater", "launcher", "data", "cache", "logs", "steam", "epic", "unity",
        "android", "code helper", "default",
    ]

    static func appFolders(home: String) -> [String] { ["/Applications", home + "/Applications"] }

    static func isValidBundleID(_ id: String) -> Bool {
        id.split(separator: ".").count >= 2
            && !id.contains("..")
            && id.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || "-._".contains($0)) }
    }

    // MARK: Discovery

    static func appBundles(home: String) -> [String] {
        let fm = FileManager.default
        var found: [String] = []
        for root in appFolders(home: home) {
            guard let entries = try? fm.contentsOfDirectory(atPath: root) else { continue }
            for entry in entries.sorted() {
                let full = root + "/" + entry
                var isDir: ObjCBool = false
                guard fm.fileExists(atPath: full, isDirectory: &isDir), isDir.boolValue else { continue }
                if entry.hasSuffix(".app") {
                    found.append(full)
                } else if entry != "Utilities", let inner = try? fm.contentsOfDirectory(atPath: full) {
                    found += inner.filter { $0.hasSuffix(".app") }.sorted().map { full + "/" + $0 }
                }
            }
        }
        return found
    }

    struct Info: Sendable {
        var bundleID: String
        var name: String
        var version: String
        var isMenuBarApp: Bool
    }

    static func info(at path: String) -> Info? {
        let url = URL(fileURLWithPath: path + "/Contents/Info.plist")
        guard let data = try? Data(contentsOf: url),
              let plist = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any],
              let id = plist["CFBundleIdentifier"] as? String
        else { return nil }
        let stem = ((path as NSString).lastPathComponent as NSString).deletingPathExtension
        let name = (plist["CFBundleDisplayName"] as? String)
            ?? (plist["CFBundleName"] as? String) ?? stem
        let version = (plist["CFBundleShortVersionString"] as? String)
            ?? (plist["CFBundleVersion"] as? String) ?? ""
        let agent = plist["LSUIElement"]
        let isMenuBar = (agent as? Bool) == true || (agent as? String) == "1" || (agent as? NSNumber)?.intValue == 1
        return Info(bundleID: id, name: name, version: version, isMenuBarApp: isMenuBar)
    }

    static func lockedReason(bundleID: String, path: String) -> String? {
        if protectedBundles.contains(bundleID) { return "Part of macOS" }
        let lowered = bundleID.lowercased()
        if vendorManaged.contains(where: { lowered.contains($0) }) { return "Use the vendor's own uninstaller" }
        if bundleID.hasPrefix("com.apple."), !path.hasPrefix("/Applications/") { return "Part of macOS" }
        if bundleID.hasPrefix("com.apple."), path.hasPrefix("/System/") { return "Part of macOS" }
        return nil
    }

    // MARK: Leftovers

    /// Exact locations an app is known to keep data in. Nothing here matches by
    /// substring, so an app can only claim a folder named after it.
    static func leftoverCandidates(bundleID id: String, names: [String], home: String) -> [String] {
        let lib = home + "/Library"
        var out: [String] = []
        for dir in ["Application Support", "Caches", "Logs", "WebKit", "HTTPStorages", "Containers", "Application Scripts"] {
            out.append("\(lib)/\(dir)/\(id)")
        }
        out.append("\(lib)/Preferences/\(id).plist")
        out.append("\(lib)/Saved Application State/\(id).savedState")
        out.append("\(lib)/HTTPStorages/\(id).binarycookies")
        out.append("\(lib)/Cookies/\(id).binarycookies")
        out.append("\(lib)/LaunchAgents/\(id).plist")
        if let byHost = try? FileManager.default.contentsOfDirectory(atPath: lib + "/Preferences/ByHost") {
            out += byHost.filter { $0.hasPrefix(id + ".") && $0.hasSuffix(".plist") }
                .map { "\(lib)/Preferences/ByHost/\($0)" }
        }
        for name in names {
            for dir in ["Application Support", "Caches", "Logs"] { out.append("\(lib)/\(dir)/\(name)") }
        }
        return out
    }

    static func matchableNames(name: String, path: String, bundleID: String) -> [String] {
        guard !bundleID.hasPrefix("com.apple.") else { return [] }
        let stem = ((path as NSString).lastPathComponent as NSString).deletingPathExtension
        var names = [name]
        if stem != name { names.append(stem) }
        return names.filter {
            $0.count >= 3 && !genericNames.contains($0.lowercased()) && !$0.contains("/") && !$0.hasPrefix(".")
        }
    }

    // MARK: Scan

    nonisolated static func scan(
        home: String = NSHomeDirectory(),
        progress: @escaping @Sendable (Int, Int, String) -> Void
    ) -> [InstalledApp] {
        let bundles = appBundles(home: home)
        var apps: [InstalledApp] = []
        for (index, path) in bundles.enumerated() {
            guard !Task.isCancelled else { return [] }
            guard let info = info(at: path) else { continue }
            progress(index, bundles.count, info.name)
            apps.append(InstalledApp(
                path: path, name: info.name, bundleID: info.bundleID, version: info.version,
                bytes: DiskSize.bytes(at: path), leftovers: [], lastUsed: nil,
                isMenuBarApp: info.isMenuBarApp,
                lockedReason: lockedReason(bundleID: info.bundleID, path: path)
            ))
        }

        let key: (String) -> String = { $0.lowercased() }
        let candidates: [[String]] = apps.map { app in
            guard isValidBundleID(app.bundleID) else { return [] }
            return leftoverCandidates(
                bundleID: app.bundleID,
                names: matchableNames(name: app.name, path: app.path, bundleID: app.bundleID),
                home: home
            )
        }
        var claims: [String: Int] = [:]
        for set in candidates { for path in Set(set.map(key)) { claims[path, default: 0] += 1 } }

        let fm = FileManager.default
        for index in apps.indices {
            var seen = Set<String>()
            apps[index].leftovers = candidates[index].compactMap { path in
                guard claims[key(path)] == 1, seen.insert(key(path)).inserted,
                      let attributes = try? fm.attributesOfItem(atPath: path),
                      (attributes[.type] as? FileAttributeType) != .typeSymbolicLink
                else { return nil }
                return InstalledApp.Leftover(path: path, bytes: DiskSize.bytes(at: path))
            }
        }

        let used = lastUsedDates(for: apps.map(\.path))
        for index in apps.indices {
            apps[index].lastUsed = used[index] ?? lastActivity(of: apps[index], home: home)
        }
        return apps.sorted { $0.totalBytes > $1.totalBytes }
    }

    /// Spotlight's last-used date, one `mdls` call for every app.
    static func lastUsedDates(for paths: [String]) -> [Date?] {
        guard !paths.isEmpty,
              let output = Shell.run("/usr/bin/mdls", ["-name", "kMDItemLastUsedDate", "-raw"] + paths, timeout: 30)
        else { return Array(repeating: nil, count: paths.count) }
        let values = output.split(separator: "\0", omittingEmptySubsequences: false).map { parseSpotlightDate(String($0)) }
        return values.count >= paths.count ? Array(values.prefix(paths.count)) : Array(repeating: nil, count: paths.count)
    }

    static func parseSpotlightDate(_ text: String) -> Date? {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss Z"
        return formatter.date(from: text.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    /// Spotlight can be off. Fall back to when the app last wrote its own data.
    private static func lastActivity(of app: InstalledApp, home: String) -> Date? {
        var paths = app.leftovers.map(\.path)
        paths.append("\(home)/Library/Saved Application State/\(app.bundleID).savedState")
        return paths.compactMap {
            (try? FileManager.default.attributesOfItem(atPath: $0))?[.modificationDate] as? Date
        }.max()
    }
}

nonisolated enum DiskSize {
    /// Allocated size on disk, not following symlinks.
    static func bytes(at path: String) -> UInt64 {
        let url = URL(fileURLWithPath: path)
        let keys: [URLResourceKey] = [.totalFileAllocatedSizeKey, .isRegularFileKey]
        if let values = try? url.resourceValues(forKeys: Set(keys)), values.isRegularFile == true {
            return UInt64(values.totalFileAllocatedSize ?? 0)
        }
        guard let walker = FileManager.default.enumerator(at: url, includingPropertiesForKeys: keys) else { return 0 }
        var total: UInt64 = 0
        for case let item as URL in walker {
            guard let values = try? item.resourceValues(forKeys: Set(keys)), values.isRegularFile == true else { continue }
            total += UInt64(values.totalFileAllocatedSize ?? 0)
        }
        return total
    }
}

// MARK: Uninstall

nonisolated enum AppRemoval {
    /// Why this app, or one of its leftovers, may not be moved to the Trash.
    /// Anything not matching a known location for this exact app is refused.
    static func refusal(for app: InstalledApp, home: String = NSHomeDirectory()) -> String? {
        if let reason = app.lockedReason { return reason }
        guard app.path.hasSuffix(".app"), app.path.hasPrefix("/Applications/") || app.path.hasPrefix(home + "/Applications/") else {
            return "Not in an Applications folder"
        }
        guard !app.path.contains("..") else { return "Unsafe path" }
        guard let current = AppCatalog.info(at: app.path), current.bundleID == app.bundleID else {
            return "\(app.name) changed since the scan. Rescan and try again."
        }
        return nil
    }

    static func allows(leftover path: String, of app: InstalledApp, home: String = NSHomeDirectory()) -> Bool {
        guard !path.contains(".."), path.hasPrefix(home + "/Library/"), AppCatalog.isValidBundleID(app.bundleID) else { return false }
        let known = AppCatalog.leftoverCandidates(
            bundleID: app.bundleID,
            names: AppCatalog.matchableNames(name: app.name, path: app.path, bundleID: app.bundleID),
            home: home
        )
        return known.contains { $0.caseInsensitiveCompare(path) == .orderedSame }
    }

    struct Outcome: Sendable {
        var freedBytes: UInt64 = 0
        var failures: [String] = []
        var removedApp = false
    }

    /// Moves the app, then its data, to the Trash so all of it can be put back.
    /// The data is left alone when the app itself could not be moved.
    nonisolated static func uninstall(_ app: InstalledApp, home: String = NSHomeDirectory()) -> Outcome {
        var outcome = Outcome()
        if let reason = refusal(for: app, home: home) {
            outcome.failures.append("\(app.name): \(reason)")
            return outcome
        }
        let fm = FileManager.default
        do {
            try fm.trashItem(at: URL(fileURLWithPath: app.path), resultingItemURL: nil)
            outcome.freedBytes += app.bytes
            outcome.removedApp = true
        } catch {
            outcome.failures.append("\(app.name) could not be moved to the Trash. Drag it there yourself if it was installed by an admin.")
            return outcome
        }
        for leftover in app.leftovers {
            guard allows(leftover: leftover.path, of: app, home: home) else {
                outcome.failures.append("\((leftover.path as NSString).lastPathComponent): not a known location for this app")
                continue
            }
            if leftover.path.hasPrefix(home + "/Library/LaunchAgents/") {
                _ = Shell.status("/bin/launchctl", ["bootout", "gui/\(getuid())", leftover.path], timeout: 10)
            }
            do {
                try fm.trashItem(at: URL(fileURLWithPath: leftover.path), resultingItemURL: nil)
                outcome.freedBytes += leftover.bytes
            } catch {
                outcome.failures.append("\((leftover.path as NSString).lastPathComponent) could not be moved")
            }
        }
        return outcome
    }
}
